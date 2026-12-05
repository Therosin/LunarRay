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

using System.Globalization;
using System.Text;

namespace LunarRay.Core.World.Streaming;

public readonly record struct WorldJournalChunkSnapshot(
    OctreeChunkCoord Coord,
    string StateHash,
    int SequenceId,
    DateTime CapturedUtc);

public readonly record struct WorldJournalDelta(
    int SequenceId,
    OctreeChunkCoord Coord,
    string CommandName,
    string DeterministicHash);

public sealed record WorldJournalReplayReport(
    bool Success,
    string? FailureReason,
    string FinalHash,
    int AppliedDeltaCount);

public interface IWorldJournal
{
    string WorldId { get; }
    int CurrentSequence { get; }
    IReadOnlyList<WorldJournalChunkSnapshot> Snapshots { get; }
    IReadOnlyList<WorldJournalDelta> Deltas { get; }

    void AppendSnapshot(WorldJournalChunkSnapshot snapshot);
    void AppendDelta(WorldJournalDelta delta);
    WorldJournalReplayReport ReplayDeterministic(Func<WorldJournalDelta, bool> applyDelta, Func<string> computeFinalHash);
}

public sealed class InMemoryWorldJournalStub : IWorldJournal
{
    private readonly List<WorldJournalChunkSnapshot> _snapshots = new();
    private readonly List<WorldJournalDelta> _deltas = new();

    public InMemoryWorldJournalStub(string worldId)
    {
        WorldId = string.IsNullOrWhiteSpace(worldId) ? "default" : worldId;
    }

    public string WorldId { get; }
    public int CurrentSequence { get; private set; }
    public IReadOnlyList<WorldJournalChunkSnapshot> Snapshots => _snapshots;
    public IReadOnlyList<WorldJournalDelta> Deltas => _deltas;

    public void AppendSnapshot(WorldJournalChunkSnapshot snapshot)
    {
        _snapshots.Add(snapshot);
        CurrentSequence = Math.Max(CurrentSequence, snapshot.SequenceId);
    }

    public void AppendDelta(WorldJournalDelta delta)
    {
        _deltas.Add(delta);
        CurrentSequence = Math.Max(CurrentSequence, delta.SequenceId);
    }

    public WorldJournalReplayReport ReplayDeterministic(Func<WorldJournalDelta, bool> applyDelta, Func<string> computeFinalHash)
    {
        if (applyDelta is null) throw new ArgumentNullException(nameof(applyDelta));
        if (computeFinalHash is null) throw new ArgumentNullException(nameof(computeFinalHash));

        var ordered = _deltas.OrderBy(static d => d.SequenceId).ToArray();
        int applied = 0;
        foreach (var delta in ordered)
        {
            if (!applyDelta(delta))
            {
                return new WorldJournalReplayReport(false, $"Delta {delta.SequenceId} rejected.", computeFinalHash(), applied);
            }
            applied++;
        }

        return new WorldJournalReplayReport(true, null, computeFinalHash(), applied);
    }

    public string DescribeState()
    {
        var sb = new StringBuilder();
        sb.Append("WorldJournal.WorldId=").Append(WorldId).Append('\n');
        sb.Append("WorldJournal.Sequence=").Append(CurrentSequence.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("WorldJournal.Snapshots=").Append(_snapshots.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("WorldJournal.Deltas=").Append(_deltas.Count.ToString(CultureInfo.InvariantCulture));
        return sb.ToString();
    }
}

