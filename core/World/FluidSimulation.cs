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

using System.Numerics;
using LunarRay.Core.World.Content;
using LunarRay.Core.Renderer;

namespace LunarRay.Core.World;

/// <summary>
/// Frontier-driven generic cellular fluid simulator supporting any fluid BlockDefinition
/// (water, lava, oil, etc.) with gravity waterfalls, downhill slope seeking, viscosity ticks,
/// horizontal spread range, renewable-source formation, drainage/receding when cut off,
/// submerged-shoreline feeding, and opposing-fluid reactions (e.g. water + lava -> stone/cobble).
/// </summary>
public sealed class FluidSimulation
{
    public readonly record struct FluidCellCoord(int X, int Y, int Z);

    private readonly Queue<FluidCellCoord> _frontier = new();
    private readonly HashSet<FluidCellCoord> _queued = new();
    private float _accumulator;
    private int _tickCounter;

    public float BaseTickIntervalSeconds { get; set; } = 0.14f;
    public int MaxCellsPerTick { get; set; } = 48;
    public int PendingCellCount => _frontier.Count;

    public void ScheduleCellAndNeighbors(Vector3 worldPos)
    {
        int x = (int)MathF.Floor(worldPos.X);
        int y = (int)MathF.Floor(worldPos.Y);
        int z = (int)MathF.Floor(worldPos.Z);
        ScheduleCellAndNeighbors(x, y, z);
    }

    public void ScheduleCellAndNeighbors(int x, int y, int z)
    {
        Enqueue(new FluidCellCoord(x, y, z));
        Enqueue(new FluidCellCoord(x + 1, y, z));
        Enqueue(new FluidCellCoord(x - 1, y, z));
        Enqueue(new FluidCellCoord(x, y + 1, z));
        Enqueue(new FluidCellCoord(x, y - 1, z));
        Enqueue(new FluidCellCoord(x, y, z + 1));
        Enqueue(new FluidCellCoord(x, y, z - 1));
    }

    public void Enqueue(FluidCellCoord cell)
    {
        if (_queued.Add(cell))
            _frontier.Enqueue(cell);
    }

    public void Clear()
    {
        _frontier.Clear();
        _queued.Clear();
    }

    public int Tick(float dt, OctreeChunkStreamer streamer, WorldContentRegistry? registry)
    {
        if (registry is null || _frontier.Count == 0)
            return 0;

        _accumulator += dt;
        if (_accumulator < BaseTickIntervalSeconds)
            return 0;

        _accumulator = MathF.Min(_accumulator - BaseTickIntervalSeconds, BaseTickIntervalSeconds * 2f);
        _tickCounter++;

        int processed = 0;
        int mutated = 0;
        int deferBudget = _frontier.Count;

        while (processed < MaxCellsPerTick && deferBudget-- > 0 && _frontier.Count > 0)
        {
            var cell = _frontier.Dequeue();
            _queued.Remove(cell);

            int cellMutated = StepCell(
                cell.X,
                cell.Y,
                cell.Z,
                _tickCounter,
                enforceViscosityTick: true,
                streamer,
                registry,
                (sx, sy, sz) => ScheduleCellAndNeighbors(sx, sy, sz),
                out bool wasFluidCell,
                out bool deferredForViscosity);

            if (deferredForViscosity)
            {
                Enqueue(cell);
                continue;
            }

            if (!wasFluidCell)
                continue;

            processed++;
            mutated += cellMutated;
        }

        return mutated;
    }

    /// <summary>
    /// Native cellular fluid step for a single voxel coordinate.
    /// Shared by both the legacy <see cref="FluidSimulation"/> tick loop and Lua <c>ctx:StepFluid()</c>
    /// handlers dispatched through <see cref="VoxelUpdateSystem"/>.
    /// </summary>
    internal static int StepCell(
        int cellX,
        int cellY,
        int cellZ,
        int tickCounter,
        bool enforceViscosityTick,
        OctreeChunkStreamer streamer,
        WorldContentRegistry registry,
        Action<int, int, int> scheduleCellAndNeighbors,
        out bool wasFluidCell,
        out bool deferredForViscosity)
    {
        wasFluidCell = false;
        deferredForViscosity = false;

        if (!streamer.TryInspectVoxelAt(cellX, cellY, cellZ, out var isSolid, out var blockId, out var fluidLevel, out var submergedFluidId))
            return 0;

        BlockDefinition? pureDef = null;
        BlockDefinition? subDef = null;
        bool isPureFluid = isSolid && registry.TryGetBlock(blockId, out pureDef) && pureDef.IsFluid;
        bool isSubmergedFeeder = !isPureFluid
            && isSolid
            && !string.IsNullOrWhiteSpace(submergedFluidId)
            && registry.TryGetBlock(submergedFluidId, out subDef)
            && subDef.IsFluid;

        if (!isPureFluid && !isSubmergedFeeder)
            return 0;

        wasFluidCell = true;
        BlockDefinition blockDef = isPureFluid ? pureDef! : subDef!;
        var fluid = blockDef.Fluid ?? new FluidProperties();
        if (enforceViscosityTick)
        {
            int viscosity = Math.Max(1, fluid.Viscosity);
            if ((tickCounter % viscosity) != 0)
            {
                deferredForViscosity = true;
                return 0;
            }
        }

        int mutated = 0;
        int maxLevel = Math.Clamp(fluid.MaxLevel, 1, 7);
        int spreadRange = Math.Clamp(fluid.SpreadRange, 1, 7);
        int stepDrop = Math.Max(1, (int)MathF.Ceiling((float)maxLevel / spreadRange));
        Span<bool> hasDrop = stackalloc bool[4];

        // 0. Drainage / level recomputation for flowing (non-source) fluid cells
        if (isPureFluid && fluidLevel > 0)
        {
            int expectedLevel = ComputeExpectedFlowingLevel(streamer, registry, cellX, cellY, cellZ, blockDef.Id, fluid, maxLevel, stepDrop, out bool promoteToSource);
            if (promoteToSource)
            {
                if (streamer.TrySetFluidVoxelAt(cellX, cellY, cellZ, blockDef.Id, 0))
                {
                    mutated++;
                    fluidLevel = 0;
                    scheduleCellAndNeighbors(cellX, cellY, cellZ);
                }
            }
            else if (expectedLevel <= 0)
            {
                // Feeder is gone -> drain this flowing cell back to air and cascade to neighbors
                if (streamer.TryClearVoxelAt(cellX, cellY, cellZ))
                {
                    mutated++;
                    scheduleCellAndNeighbors(cellX, cellY, cellZ);
                }
                return mutated;
            }
            else if (expectedLevel != fluidLevel)
            {
                if (streamer.TrySetFluidVoxelAt(cellX, cellY, cellZ, blockDef.Id, (byte)expectedLevel))
                {
                    mutated++;
                    fluidLevel = (byte)expectedLevel;
                    scheduleCellAndNeighbors(cellX, cellY, cellZ);
                }
            }
        }

        bool isSource = isSubmergedFeeder || fluidLevel == 0;
        int effectiveLevel = isSource ? maxLevel : Math.Clamp((int)fluidLevel, 1, maxLevel);

        // 1. Gravity flow straight downward into air (or opposing fluid) below
        bool fellIntoAir = false;
        if (!isSubmergedFeeder && cellY > 0 && streamer.TryInspectVoxelAt(cellX, cellY - 1, cellZ, out bool belowSolid, out var belowBlock, out var belowLevel, out _))
        {
            if (!belowSolid)
            {
                fellIntoAir = true;
                if (streamer.TrySetFluidVoxelAt(cellX, cellY - 1, cellZ, blockDef.Id, (byte)maxLevel))
                {
                    mutated++;
                    scheduleCellAndNeighbors(cellX, cellY - 1, cellZ);
                }
                // Falling non-source streams drop straight down until they hit a floor
                if (!isSource)
                    return mutated;
            }
            else if (string.Equals(belowBlock, blockDef.Id, StringComparison.OrdinalIgnoreCase))
            {
                if (belowLevel > 0 && belowLevel < maxLevel)
                {
                    if (streamer.TrySetFluidVoxelAt(cellX, cellY - 1, cellZ, blockDef.Id, (byte)maxLevel))
                    {
                        mutated++;
                        scheduleCellAndNeighbors(cellX, cellY - 1, cellZ);
                    }
                }
                // Flowing waterfall into fluid below doesn't fan out midair
                if (!isSource)
                    return mutated;
            }
            else if (registry.TryGetBlock(belowBlock, out var belowDef) && belowDef.IsFluid)
            {
                // Opposing fluid reaction (e.g. water meeting lava -> stone/cobble)
                string reactionBlock = belowLevel == 0 ? "stone" : "cobble";
                if (streamer.TrySetSolidBlockAt(cellX, cellY - 1, cellZ, reactionBlock))
                {
                    mutated++;
                    scheduleCellAndNeighbors(cellX, cellY - 1, cellZ);
                }
            }
        }

        // 2. Horizontal spread across the 4 cardinal neighbors
        int nextLevel = effectiveLevel - stepDrop;
        if (nextLevel <= 0)
            return mutated;

        // Check if any cardinal neighbor leads to a nearby downhill drop (Minecraft/Minetest slope seeking)
        hasDrop.Clear();
        bool anyDownhillDrop = false;
        ReadOnlySpan<(int Dx, int Dz)> dirs = [(1, 0), (-1, 0), (0, 1), (0, -1)];
        if (!fellIntoAir && !isSubmergedFeeder)
        {
            for (int d = 0; d < 4; d++)
            {
                int nx = cellX + dirs[d].Dx;
                int nz = cellZ + dirs[d].Dz;
                if (HasNearbyDownhillDrop(streamer, registry, nx, cellY, nz, blockDef.Id, maxSearchSteps: 2))
                {
                    hasDrop[d] = true;
                    anyDownhillDrop = true;
                }
            }
        }

        for (int d = 0; d < 4; d++)
        {
            // Flowing streams (non-source) prefer pouring toward downhill drops when one exists nearby
            if (anyDownhillDrop && !isSource && !hasDrop[d])
                continue;

            int nx = cellX + dirs[d].Dx;
            int nz = cellZ + dirs[d].Dz;

            if (!streamer.TryInspectVoxelAt(nx, cellY, nz, out bool nSolid, out var nBlock, out var nLevel, out _))
                continue;

            if (!nSolid)
            {
                byte targetLevel = (byte)nextLevel;
                if (fluid.Renewable && IsSupportedForSource(streamer, registry, nx, cellY, nz, blockDef.Id)
                    && CountAdjacentSources(streamer, nx, cellY, nz, blockDef.Id) >= 2)
                {
                    targetLevel = 0; // Renewable source promotion!
                }

                if (streamer.TrySetFluidVoxelAt(nx, cellY, nz, blockDef.Id, targetLevel))
                {
                    mutated++;
                    scheduleCellAndNeighbors(nx, cellY, nz);
                }
            }
            else if (string.Equals(nBlock, blockDef.Id, StringComparison.OrdinalIgnoreCase))
            {
                if (nLevel > 0)
                {
                    bool canRenew = fluid.Renewable
                        && IsSupportedForSource(streamer, registry, nx, cellY, nz, blockDef.Id)
                        && CountAdjacentSources(streamer, nx, cellY, nz, blockDef.Id) >= 2;
                    if (canRenew)
                    {
                        if (streamer.TrySetFluidVoxelAt(nx, cellY, nz, blockDef.Id, 0))
                        {
                            mutated++;
                            scheduleCellAndNeighbors(nx, cellY, nz);
                        }
                    }
                    else if (nLevel < nextLevel)
                    {
                        if (streamer.TrySetFluidVoxelAt(nx, cellY, nz, blockDef.Id, (byte)nextLevel))
                        {
                            mutated++;
                            scheduleCellAndNeighbors(nx, cellY, nz);
                        }
                    }
                }
            }
            else if (registry.TryGetBlock(nBlock, out var nDef) && nDef.IsFluid)
            {
                // Horizontal opposing-fluid collision (e.g. water meets lava -> cobble/stone)
                string reactionBlock = nLevel == 0 ? "stone" : "cobble";
                if (streamer.TrySetSolidBlockAt(nx, cellY, nz, reactionBlock))
                {
                    mutated++;
                    scheduleCellAndNeighbors(nx, cellY, nz);
                }
            }
        }

        return mutated;
    }

    private static int ComputeExpectedFlowingLevel(
        OctreeChunkStreamer streamer,
        WorldContentRegistry registry,
        int x,
        int y,
        int z,
        string fluidBlockId,
        FluidProperties fluid,
        int maxLevel,
        int stepDrop,
        out bool promoteToSource)
    {
        promoteToSource = false;

        // Fed from directly above -> full flowing column
        if (streamer.TryInspectVoxelAt(x, y + 1, z, out bool aboveSolid, out var aboveBlock, out _, out var aboveSub)
            && aboveSolid
            && (string.Equals(aboveBlock, fluidBlockId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(aboveSub, fluidBlockId, StringComparison.OrdinalIgnoreCase)))
        {
            return maxLevel;
        }

        int bestNeighborEffective = 0;
        int adjacentSources = 0;
        ReadOnlySpan<(int Dx, int Dz)> dirs = [(1, 0), (-1, 0), (0, 1), (0, -1)];
        for (int i = 0; i < 4; i++)
        {
            if (!streamer.TryInspectVoxelAt(x + dirs[i].Dx, y, z + dirs[i].Dz, out bool s, out var bid, out var lvl, out var sub) || !s)
                continue;

            bool isSameFluid = string.Equals(bid, fluidBlockId, StringComparison.OrdinalIgnoreCase);
            bool isSameSubmerged = !isSameFluid && string.Equals(sub, fluidBlockId, StringComparison.OrdinalIgnoreCase);
            if (!isSameFluid && !isSameSubmerged)
                continue;

            if (isSameSubmerged || lvl == 0)
            {
                adjacentSources++;
                bestNeighborEffective = maxLevel;
            }
            else if (lvl > bestNeighborEffective)
            {
                bestNeighborEffective = lvl;
            }
        }

        if (fluid.Renewable && adjacentSources >= 2 && IsSupportedForSource(streamer, registry, x, y, z, fluidBlockId))
        {
            promoteToSource = true;
            return 0;
        }

        return bestNeighborEffective - stepDrop;
    }

    private static bool IsSupportedForSource(
        OctreeChunkStreamer streamer,
        WorldContentRegistry registry,
        int x,
        int y,
        int z,
        string fluidBlockId)
    {
        if (y <= 0)
            return true;

        if (!streamer.TryInspectVoxelAt(x, y - 1, z, out bool belowSolid, out var belowBlock, out var belowLevel, out _))
            return false;

        if (!belowSolid)
            return false;

        if (string.Equals(belowBlock, fluidBlockId, StringComparison.OrdinalIgnoreCase))
            return belowLevel == 0;

        return !registry.TryGetBlock(belowBlock, out var def) || !def.IsFluid;
    }

    private static bool HasNearbyDownhillDrop(
        OctreeChunkStreamer streamer,
        WorldContentRegistry registry,
        int nx,
        int y,
        int nz,
        string fluidBlockId,
        int maxSearchSteps)
    {
        if (y <= 0)
            return false;

        // Immediate cell must be passable (empty or same flowing fluid)
        if (!streamer.TryInspectVoxelAt(nx, y, nz, out bool solid, out var bid, out var lvl, out _))
            return false;
        if (solid && !(string.Equals(bid, fluidBlockId, StringComparison.OrdinalIgnoreCase) && lvl > 0))
            return false;

        // Direct drop right below (nx, y-1, nz)
        if (streamer.TryInspectVoxelAt(nx, y - 1, nz, out bool belowSolid, out var belowBid, out _, out _)
            && (!belowSolid || (registry.TryGetBlock(belowBid, out var bDef) && bDef.IsFluid && string.Equals(belowBid, fluidBlockId, StringComparison.OrdinalIgnoreCase))))
        {
            return true;
        }

        if (maxSearchSteps <= 1)
            return false;

        ReadOnlySpan<(int Dx, int Dz)> dirs = [(1, 0), (-1, 0), (0, 1), (0, -1)];
        for (int i = 0; i < 4; i++)
        {
            int sx = nx + dirs[i].Dx;
            int sz = nz + dirs[i].Dz;
            if (!streamer.TryInspectVoxelAt(sx, y, sz, out bool sSolid, out _, out _, out _) || sSolid)
                continue;
            if (streamer.TryInspectVoxelAt(sx, y - 1, sz, out bool sBelow, out _, out _, out _) && !sBelow)
                return true;
        }

        return false;
    }

    private static int CountAdjacentSources(OctreeChunkStreamer streamer, int x, int y, int z, string fluidBlockId)
    {
        int sources = 0;
        ReadOnlySpan<(int Dx, int Dz)> dirs = [(1, 0), (-1, 0), (0, 1), (0, -1)];
        for (int i = 0; i < dirs.Length; i++)
        {
            if (streamer.TryInspectVoxelAt(x + dirs[i].Dx, y, z + dirs[i].Dz, out bool s, out var bid, out var lvl, out var sub)
                && s
                && ((lvl == 0 && string.Equals(bid, fluidBlockId, StringComparison.OrdinalIgnoreCase))
                    || string.Equals(sub, fluidBlockId, StringComparison.OrdinalIgnoreCase)))
            {
                sources++;
            }
        }
        return sources;
    }
}
