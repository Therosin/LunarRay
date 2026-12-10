/**
 * Copyright (C) 2026 Theros <https://github.com/therosin>
 *
 * This file is part of LunarRay.
 *
 * LunarRay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * LunarRay is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with LunarRay.  If not, see <https://www.gnu.org/licenses/>.
 */

using System.Collections.Concurrent;

namespace LunarRay.Core.World.Streaming;

public sealed class OctreeChunkStreamingState
{
    private readonly ConcurrentDictionary<OctreeChunkCoord, ChunkRecord> _chunks = new();

    public IEnumerable<ChunkRecord> EnumerateChunks()
        => OrderByCoordinate(_chunks.Values);

    internal static IEnumerable<ChunkRecord> OrderByCoordinate(IEnumerable<ChunkRecord> records)
        => records.OrderBy(static c => c.Coord.X).ThenBy(static c => c.Coord.Y).ThenBy(static c => c.Coord.Z);

    public bool TryGetChunk(OctreeChunkCoord coord, out ChunkRecord record)
        => _chunks.TryGetValue(coord, out record!);

    public ChunkRecord GetOrCreate(OctreeChunkCoord coord)
        => _chunks.GetOrAdd(coord, c => new ChunkRecord(c));

    public bool TryRemove(OctreeChunkCoord coord, out ChunkRecord record)
        => _chunks.TryRemove(coord, out record!);

    public int Count => _chunks.Count;

    /// <summary>
    /// Drops terminal (Unloaded) records that no longer participate in demand, residency or work.
    /// Bounds lifecycle diagnostics memory during long movement without touching active chunks.
    /// </summary>
    public int PruneTerminal(Func<OctreeChunkCoord, bool> isInUse, DateTime olderThan, int maxRemove)
    {
        if (maxRemove <= 0)
            return 0;
        int removed = 0;
        foreach (var pair in _chunks)
        {
            var record = pair.Value;
            if (record.State != ChunkLifecycleState.Unloaded)
                continue;
            if (record.LastTransitionUtc > olderThan)
                continue;
            if (isInUse(pair.Key))
                continue;
            if (_chunks.TryRemove(pair.Key, out _) && ++removed >= maxRemove)
                break;
        }
        return removed;
    }

    public void Clear() => _chunks.Clear();

    public sealed class ChunkRecord
    {
        private readonly object _lock = new();
        private ChunkLifecycleState _state = ChunkLifecycleState.Unloaded;

        public ChunkRecord(OctreeChunkCoord coord)
        {
            Coord = coord;
            LastTransitionUtc = DateTime.UtcNow;
            StateTransitions = new List<ChunkLifecycleTransition>();
        }

        public OctreeChunkCoord Coord { get; }
        public ChunkLifecycleState State
        {
            get { lock (_lock) return _state; }
        }

        public string? LastError { get; private set; }
        public DateTime LastTransitionUtc { get; private set; }
        public DateTime? FirstDemandedUtc { get; private set; }
        public DateTime? FirstPublishedUtc { get; private set; }
        public ChunkGenerationPayload? GenerationPayload { get; private set; }
        public List<ChunkLifecycleTransition> StateTransitions { get; }

        public void MarkDemanded()
        {
            lock (_lock)
                FirstDemandedUtc ??= DateTime.UtcNow;
        }

        public bool TryTransition(ChunkLifecycleState next, string reason, out ChunkLifecycleTransition transition)
        {
            lock (_lock)
            {
                if (!IsAllowedTransition(_state, next))
                {
                    transition = new ChunkLifecycleTransition(Coord, _state, _state, $"Invalid transition to {next}: {reason}", DateTime.UtcNow);
                    return false;
                }

                var prior = _state;
                _state = next;
                transition = new ChunkLifecycleTransition(Coord, prior, next, reason, DateTime.UtcNow);
                LastTransitionUtc = transition.UtcTimestamp;
                if (next == ChunkLifecycleState.Active)
                    FirstPublishedUtc ??= transition.UtcTimestamp;
                else if (next == ChunkLifecycleState.Unloaded)
                {
                    FirstDemandedUtc = null;
                    FirstPublishedUtc = null;
                }
                StateTransitions.Add(transition);
                return true;
            }
        }

        public void MarkFailure(string reason)
        {
            lock (_lock)
            {
                LastError = reason;
                var prior = _state;
                _state = ChunkLifecycleState.Failed;
                var transition = new ChunkLifecycleTransition(Coord, prior, ChunkLifecycleState.Failed, reason, DateTime.UtcNow);
                LastTransitionUtc = transition.UtcTimestamp;
                StateTransitions.Add(transition);
            }
        }

        public void ApplyGenerationPayload(ChunkGenerationPayload payload)
        {
            lock (_lock)
            {
                GenerationPayload = payload;
            }
        }

        internal void ClearPayloads()
        {
            lock (_lock)
            {
                GenerationPayload = null;
            }
        }

        private static bool IsAllowedTransition(ChunkLifecycleState from, ChunkLifecycleState to)
        {
            return from switch
            {
                ChunkLifecycleState.Unloaded => to is ChunkLifecycleState.QueuedForLoad or ChunkLifecycleState.Generating,
                ChunkLifecycleState.QueuedForLoad => to is ChunkLifecycleState.Generating or ChunkLifecycleState.Unloaded,
                ChunkLifecycleState.Generating => to is ChunkLifecycleState.Generated or ChunkLifecycleState.Active or ChunkLifecycleState.QueuedForUnload,
                ChunkLifecycleState.Generated => to is ChunkLifecycleState.Active or ChunkLifecycleState.QueuedForUnload,
                ChunkLifecycleState.Active => to is ChunkLifecycleState.QueuedForUnload or ChunkLifecycleState.Generated,
                ChunkLifecycleState.QueuedForUnload => to is ChunkLifecycleState.Unloading or ChunkLifecycleState.Active,
                ChunkLifecycleState.Unloading => to == ChunkLifecycleState.Unloaded,
                ChunkLifecycleState.Failed => to is ChunkLifecycleState.QueuedForLoad or ChunkLifecycleState.Generating or ChunkLifecycleState.Unloaded,
                _ => false,
            };
        }
    }
}

