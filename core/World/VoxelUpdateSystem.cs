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

using System.Diagnostics;
using System.Numerics;
using LunarRay.Core.World.Content;
using LunarRay.Core.World.Streaming;
using LunarRay.Core.Renderer;

namespace LunarRay.Core.World;

public readonly record struct VoxelCellCoord(int X, int Y, int Z);

public readonly record struct SimulationInterestRegion(
    Vector3 Position,
    float Radius,
    bool IsAnchorColumn = false,
    OctreeChunkCoord AnchorCoord = default,
    int AnchorRadiusChunks = 0);

/// <summary>
/// Generic, fluid-agnostic, deduplicated, budgeted cellular voxel update scheduler.
/// Dispatches <c>on_update</c> events to Lua scripts registered on Blocks, Resources,
/// Covers, and Effects via <see cref="WorldContentRegistry.DispatchVoxelEvent"/>.
/// Cells outside <see cref="SimulationRadius"/> are suspended per chunk rather than dropped,
/// and automatically resumed when the focus position moves within range.
/// </summary>
public sealed class VoxelUpdateSystem
{
    private readonly PriorityQueue<VoxelCellCoord, double> _queue = new();
    private readonly Dictionary<VoxelCellCoord, double> _scheduledAt = new();
    private readonly Dictionary<OctreeChunkCoord, HashSet<VoxelCellCoord>> _suspendedByChunk = new();
    private readonly List<OctreeChunkCoord> _resumeScratch = new();
    private readonly List<VoxelCellCoord> _resumeCellScratch = new();

    private OctreeChunkStreamer? _boundStreamer;
    private WorldContentRegistry? _boundRegistry;
    private double _simTime;

    public bool Enabled { get; set; } = true;
    public float SimulationRadius { get; set; } = 64f;
    public int MaxUpdatesPerTick { get; set; } = 64;
    public float BudgetMs { get; set; } = 2.0f;
    public double DefaultIntervalSeconds { get; set; } = 0.14;

    public double SimulationTime => _simTime;
    public int PendingCount => _scheduledAt.Count;
    public int SuspendedCount { get; private set; }
    public int LastProcessedCount { get; private set; }
    public int LastMutatedCount { get; private set; }

    internal void Bind(OctreeChunkStreamer streamer, WorldContentRegistry? registry)
    {
        _boundStreamer = streamer;
        _boundRegistry = registry;
    }

    public void Schedule(int x, int y, int z, double delaySec = -1)
    {
        double resolvedDelay = delaySec >= 0.0
            ? delaySec
            : ResolveCellInterval(x, y, z);

        ScheduleInternal(new VoxelCellCoord(x, y, z), _simTime + resolvedDelay);
    }

    public void ScheduleImmediate(int x, int y, int z)
        => ScheduleInternal(new VoxelCellCoord(x, y, z), _simTime);

    public void ScheduleCellAndNeighbors(Vector3 worldPos, double delaySec = -1)
    {
        int x = (int)MathF.Floor(worldPos.X);
        int y = (int)MathF.Floor(worldPos.Y);
        int z = (int)MathF.Floor(worldPos.Z);
        ScheduleCellAndNeighbors(x, y, z, delaySec);
    }

    public void ScheduleCellAndNeighbors(int x, int y, int z, double delaySec = -1)
    {
        ScheduleIfRelevant(x, y, z, delaySec, isCenter: true);
        ScheduleIfRelevant(x + 1, y, z, delaySec, isCenter: false);
        ScheduleIfRelevant(x - 1, y, z, delaySec, isCenter: false);
        ScheduleIfRelevant(x, y + 1, z, delaySec, isCenter: false);
        ScheduleIfRelevant(x, y - 1, z, delaySec, isCenter: false);
        ScheduleIfRelevant(x, y, z + 1, delaySec, isCenter: false);
        ScheduleIfRelevant(x, y, z - 1, delaySec, isCenter: false);
    }

    public void EnqueueDiscoveredCells(IReadOnlyList<VoxelCellCoord>? cells)
    {
        if (cells is null || cells.Count == 0)
            return;

        for (int i = 0; i < cells.Count; i++)
        {
            var c = cells[i];
            Schedule(c.X, c.Y, c.Z);
        }
    }

    public void ResumeChunksInRadius(Vector3 focusPos, float chunkWorldSize)
    {
        Span<SimulationInterestRegion> regions = [new SimulationInterestRegion(focusPos, SimulationRadius)];
        ResumeChunksInRegions(regions, chunkWorldSize);
    }

    public void ResumeChunksInRegions(ReadOnlySpan<SimulationInterestRegion> interestRegions, float chunkWorldSize)
    {
        if (_suspendedByChunk.Count == 0 || chunkWorldSize <= 0f || (SimulationRadius > 0f && interestRegions.IsEmpty))
            return;

        float halfChunk = chunkWorldSize * 0.5f;
        float chunkHalfDiag = chunkWorldSize * 0.87f;

        _resumeScratch.Clear();
        foreach (var kv in _suspendedByChunk)
        {
            var origin = kv.Key.ToWorldOrigin(chunkWorldSize);
            var center = new Vector3(origin.X + halfChunk, origin.Y + halfChunk, origin.Z + halfChunk);

            bool chunkInRange = SimulationRadius <= 0f;
            if (!chunkInRange)
            {
                for (int r = 0; r < interestRegions.Length; r++)
                {
                    var region = interestRegions[r];
                    if (region.IsAnchorColumn)
                    {
                        if (IsChunkInAnchorColumn(kv.Key, region.AnchorCoord, region.AnchorRadiusChunks))
                        {
                            chunkInRange = true;
                            break;
                        }
                        continue;
                    }

                    if (region.Radius <= 0f)
                    {
                        chunkInRange = true;
                        break;
                    }

                    float effectiveRadius = region.Radius + chunkHalfDiag;
                    if (Vector3.DistanceSquared(region.Position, center) <= effectiveRadius * effectiveRadius)
                    {
                        chunkInRange = true;
                        break;
                    }
                }
            }

            if (chunkInRange)
                _resumeScratch.Add(kv.Key);
        }

        for (int i = 0; i < _resumeScratch.Count; i++)
        {
            var coord = _resumeScratch[i];
            if (!_suspendedByChunk.TryGetValue(coord, out var bucket))
                continue;

            // Only resume cells that are actually within an active simulation region so boundary-chunk
            // cells do not ping-pong between resume and immediate re-suspend every frame.
            _resumeCellScratch.Clear();
            foreach (var cell in bucket)
            {
                var cellCenter = new Vector3(cell.X + 0.5f, cell.Y + 0.5f, cell.Z + 0.5f);
                if (SimulationRadius <= 0f || IsWithinAnyInterestRegion(cellCenter, chunkWorldSize, interestRegions))
                    _resumeCellScratch.Add(cell);
            }

            if (_resumeCellScratch.Count == 0)
                continue;

            for (int c = 0; c < _resumeCellScratch.Count; c++)
            {
                var cell = _resumeCellScratch[c];
                if (bucket.Remove(cell))
                {
                    SuspendedCount = Math.Max(0, SuspendedCount - 1);
                    ScheduleInternal(cell, _simTime);
                }
            }

            if (bucket.Count == 0)
                _suspendedByChunk.Remove(coord);
        }
    }

    private static bool IsChunkInAnchorColumn(OctreeChunkCoord coord, OctreeChunkCoord anchorCoord, int radiusChunks)
    {
        int r = Math.Clamp(radiusChunks, 0, 24);
        int dx = coord.X - anchorCoord.X;
        int dz = coord.Z - anchorCoord.Z;
        return Math.Abs(dx) <= r
            && Math.Abs(dz) <= r
            && ((dx * dx) + (dz * dz)) <= (r * r) + 1;
    }

    private static bool IsWithinAnyInterestRegion(Vector3 point, float chunkWorldSize, ReadOnlySpan<SimulationInterestRegion> regions)
    {
        for (int i = 0; i < regions.Length; i++)
        {
            var region = regions[i];
            if (region.IsAnchorColumn)
            {
                if (chunkWorldSize > 0f)
                {
                    var cellChunk = OctreeChunkCoord.FromWorldPosition(point, chunkWorldSize);
                    if (IsChunkInAnchorColumn(cellChunk, region.AnchorCoord, region.AnchorRadiusChunks))
                        return true;
                }
                continue;
            }

            if (region.Radius <= 0f)
                return true;

            if (Vector3.DistanceSquared(region.Position, point) <= region.Radius * region.Radius)
                return true;
        }
        return false;
    }

    public void OnChunkUnloaded(OctreeChunkCoord coord)
    {
        if (_suspendedByChunk.Remove(coord, out var bucket))
            SuspendedCount = Math.Max(0, SuspendedCount - bucket.Count);
    }

    public void Clear()
    {
        _queue.Clear();
        _scheduledAt.Clear();
        _suspendedByChunk.Clear();
        _resumeScratch.Clear();
        SuspendedCount = 0;
        _simTime = 0.0;
    }

    public int Tick(float dt, Vector3 focusPos, OctreeChunkStreamer streamer, WorldContentRegistry? registry)
    {
        Span<SimulationInterestRegion> regions = [new SimulationInterestRegion(focusPos, SimulationRadius)];
        return Tick(dt, regions, streamer, registry);
    }

    public int Tick(float dt, ReadOnlySpan<SimulationInterestRegion> interestRegions, OctreeChunkStreamer streamer, WorldContentRegistry? registry)
    {
        _boundStreamer = streamer;
        _boundRegistry = registry;

        LastProcessedCount = 0;
        LastMutatedCount = 0;

        if (!Enabled || registry is null)
            return 0;

        if (dt > 0f)
            _simTime += dt;

        float chunkSize = streamer.ChunkWorldSize;
        ResumeChunksInRegions(interestRegions, chunkSize);

        if (_queue.Count == 0)
            return 0;

        int maxUpdates = Math.Max(1, MaxUpdatesPerTick);
        double budgetTicks = Math.Max(0.1, BudgetMs) * (Stopwatch.Frequency / 1000.0);
        long startStamp = Stopwatch.GetTimestamp();

        int processed = 0;
        int mutated = 0;

        while (processed < maxUpdates && _queue.Count > 0)
        {
            if (processed > 0 && (Stopwatch.GetTimestamp() - startStamp) >= budgetTicks)
                break;

            if (!_queue.TryPeek(out _, out double nextDue) || nextDue > _simTime)
                break;

            _queue.TryDequeue(out var cell, out double dueTime);

            if (!_scheduledAt.TryGetValue(cell, out double expectedDue) || Math.Abs(expectedDue - dueTime) > 1e-9)
                continue;

            _scheduledAt.Remove(cell);

            var cellCenter = new Vector3(cell.X + 0.5f, cell.Y + 0.5f, cell.Z + 0.5f);
            if (SimulationRadius > 0f && !IsWithinAnyInterestRegion(cellCenter, chunkSize, interestRegions))
            {
                SuspendCell(cell, chunkSize, streamer.MultiChunkStreamingEnabled);
                continue;
            }

            if (!streamer.TryInspectVoxelLayersAt(
                    cell.X, cell.Y, cell.Z,
                    out bool isSolid,
                    out var blockId,
                    out var resourceId,
                    out var coverId,
                    out var effectId,
                    out var fluidLevel,
                    out var submergedFluidId))
            {
                continue;
            }

            if (!isSolid)
                continue;

            if (!registry.HasVoxelUpdateHandler(blockId, resourceId, coverId, effectId, out _, submergedFluidId))
                continue;

            processed++;

            var ctx = new ScriptEventContext(
                "on_update",
                blockId,
                resourceId,
                coverId,
                effectId,
                cellCenter,
                OctreeFace.Top,
                cell.X,
                cell.Y,
                cell.Z,
                fluidLevel,
                submergedFluidId,
                streamer,
                this,
                registry);

            bool invokedScript = registry.DispatchVoxelEvent("on_update", ctx);
            if (invokedScript)
            {
                mutated += ctx.MutationsApplied;
            }
            else
            {
                // Fallback for scriptless / headless registries where fluid blocks have no LuaState bound
                mutated += FluidSimulation.StepCell(
                    cell.X,
                    cell.Y,
                    cell.Z,
                    tickCounter: 0,
                    enforceViscosityTick: false,
                    streamer,
                    registry,
                    (sx, sy, sz) => ScheduleCellAndNeighbors(sx, sy, sz),
                    out _,
                    out _);
            }
        }

        LastProcessedCount = processed;
        LastMutatedCount = mutated;
        return mutated;
    }

    private void ScheduleIfRelevant(int x, int y, int z, double delaySec, bool isCenter)
    {
        if (_boundStreamer is not null && _boundRegistry is not null)
        {
            if (!_boundStreamer.TryInspectVoxelLayersAt(
                    x, y, z,
                    out bool isSolid,
                    out var blockId,
                    out var resourceId,
                    out var coverId,
                    out var effectId,
                    out _,
                    out var submergedFluidId))
            {
                return;
            }

            if (!isSolid)
                return;

            float interval = (float)DefaultIntervalSeconds;
            bool shouldWake = isCenter
                ? _boundRegistry.HasVoxelUpdateHandler(blockId, resourceId, coverId, effectId, out interval, submergedFluidId)
                : (_boundRegistry.HasNeighborActivation(blockId, resourceId, coverId, effectId, submergedFluidId)
                    && _boundRegistry.HasVoxelUpdateHandler(blockId, resourceId, coverId, effectId, out interval, submergedFluidId));

            if (!shouldWake)
                return;

            double resolvedDelay = delaySec >= 0.0 ? delaySec : interval;
            ScheduleInternal(new VoxelCellCoord(x, y, z), _simTime + resolvedDelay);
            return;
        }

        Schedule(x, y, z, delaySec);
    }

    private double ResolveCellInterval(int x, int y, int z)
    {
        if (_boundStreamer is not null
            && _boundRegistry is not null
            && _boundStreamer.TryInspectVoxelLayersAt(
                x, y, z,
                out bool isSolid,
                out var blockId,
                out var resourceId,
                out var coverId,
                out var effectId,
                out _,
                out var submergedFluidId)
            && isSolid
            && _boundRegistry.HasVoxelUpdateHandler(blockId, resourceId, coverId, effectId, out float interval, submergedFluidId))
        {
            return interval;
        }

        return DefaultIntervalSeconds;
    }

    private void ScheduleInternal(VoxelCellCoord cell, double dueTime)
    {
        if (_scheduledAt.TryGetValue(cell, out double existingDue) && existingDue <= dueTime)
            return;

        _scheduledAt[cell] = dueTime;
        _queue.Enqueue(cell, dueTime);
    }

    private void SuspendCell(VoxelCellCoord cell, float chunkWorldSize, bool multiChunk)
    {
        var coord = multiChunk
            ? OctreeChunkCoord.FromWorldPosition(new Vector3(cell.X + 0.5f, cell.Y + 0.5f, cell.Z + 0.5f), chunkWorldSize)
            : new OctreeChunkCoord(0, 0, 0);

        if (!_suspendedByChunk.TryGetValue(coord, out var bucket))
        {
            bucket = new HashSet<VoxelCellCoord>();
            _suspendedByChunk[coord] = bucket;
        }

        if (bucket.Add(cell))
            SuspendedCount++;
    }
}
