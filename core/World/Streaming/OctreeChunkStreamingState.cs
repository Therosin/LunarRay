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
        public ChunkGenerationPayload? GenerationPayload { get; private set; }
        public ChunkMeshPayload? MeshPayload { get; private set; }
        public List<ChunkLifecycleTransition> StateTransitions { get; }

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

        public void ApplyMeshPayload(ChunkMeshPayload payload)
        {
            lock (_lock)
            {
                MeshPayload = payload;
            }
        }

        public void ClearMeshPayload()
        {
            lock (_lock)
                MeshPayload = null;
        }

        internal void ClearPayloads()
        {
            lock (_lock)
            {
                GenerationPayload = null;
                MeshPayload = null;
            }
        }

        private static bool IsAllowedTransition(ChunkLifecycleState from, ChunkLifecycleState to)
        {
            return from switch
            {
                ChunkLifecycleState.Unloaded => to == ChunkLifecycleState.QueuedForLoad,
                ChunkLifecycleState.QueuedForLoad => to == ChunkLifecycleState.Generating || to == ChunkLifecycleState.Unloaded,
                ChunkLifecycleState.Generating => to == ChunkLifecycleState.Meshing || to == ChunkLifecycleState.QueuedForUnload,
                ChunkLifecycleState.Meshing => to == ChunkLifecycleState.PendingGpuUpload || to == ChunkLifecycleState.QueuedForUnload,
                ChunkLifecycleState.PendingGpuUpload => to == ChunkLifecycleState.Active || to == ChunkLifecycleState.QueuedForUnload,
                ChunkLifecycleState.Active => to == ChunkLifecycleState.QueuedForUnload,
                ChunkLifecycleState.QueuedForUnload => to == ChunkLifecycleState.Unloading || to == ChunkLifecycleState.Active,
                ChunkLifecycleState.Unloading => to == ChunkLifecycleState.Unloaded,
                ChunkLifecycleState.Failed => to == ChunkLifecycleState.QueuedForLoad || to == ChunkLifecycleState.Unloaded,
                _ => false,
            };
        }
    }
}

