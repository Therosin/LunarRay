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
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using LunarRay.Assets;
using LunarRay.Core;
using LunarRay.Core.World.Content;
using LunarRay.Core.World.Streaming;
using LunarRay;
using Raylib_cs;
using LunarRay.Core.World;
using LunarRay.Core.Mesher;

namespace LunarRay.Core.Renderer;

public sealed partial class OctreeChunkStreamer : Node
{
    // ==================== Interactive Sauerbraten Editing & Undo/Redo ====================

    public OctreeEditCommandResult ApplyEditCommand(IOctreeEditCommand command)
    {
        if (command is null) throw new ArgumentNullException(nameof(command));
        var result = EditableWorld.Execute(command);
        if (result.Success)
        {
            long previous = _replicationRootRevision;
            _replicationRootRevision = previous + 1;
            RecordChunkChange(new OctreeChunkCoord(0, 0, 0), previous, previous + 1, [command.Path]);
        }
        return result;
    }

    public string ComputeEditorStateHash()
        => EditableWorld.ComputeDeterministicStateHash();

    public bool TryGetGridSelection(OctreeRaycastHit hit, int targetDepth, bool stepOutward, out GridEditSelection selection)
    {
        return OctreeRaycaster.TryComputeGridSelection(
            hit,
            ChunkWorldSize,
            targetDepth,
            stepOutward,
            _multiChunkStreamingEnabled,
            out selection);
    }

    public bool TryCarveAtGrid(OctreeRaycastHit hit, int targetDepth)
    {
        if (!TryGetGridSelection(hit, targetDepth, stepOutward: false, out var sel))
            return false;

        if (!TryGetChunkWorld(sel.ChunkCoord, out var world))
            return false;

        // Capture existing voxel layers for Lua before/after destroy hooks
        var leafBefore = FindDeepestLeafAlongPath(world.Root, sel.Path);
        string? prevBlock = leafBefore?.BlockId;
        string? prevRes = leafBefore?.ResourceId;
        string? prevCov = leafBefore?.CoverId;
        string? prevFx = leafBefore?.EffectId;
        var worldCenter = sel.CellMin + new Vector3(sel.CellSize * 0.5f);

        if (ContentRegistry is not null && prevBlock is not null)
        {
            var preCtx = new ScriptEventContext("on_before_destroy", prevBlock, prevRes, prevCov, prevFx, worldCenter, sel.Face);
            ContentRegistry.DispatchVoxelEvent("on_before_destroy", preCtx);
            if (preCtx.Cancel)
                return false;
        }

        var commands = new List<IOctreeEditCommand>(10);
        EnsurePathSubdividedCommands(world, sel.Path, commands);
        commands.Add(new SetLeafStateCommand(sel.Path, OctreeCellState.Empty));
        bool ok = ExecuteChunkCommandBatch(sel.ChunkCoord, commands, sel.CellMin, sel.CellSize);
        if (!ok)
            return false;

        if (ContentRegistry is not null && prevBlock is not null)
        {
            var postCtx = new ScriptEventContext("on_destroy", prevBlock, prevRes, prevCov, prevFx, worldCenter, sel.Face);
            ContentRegistry.DispatchVoxelEvent("on_destroy", postCtx);
        }

        NotifyVoxelSimulationChanged(worldCenter);

        return true;
    }

    public bool TryPlaceAtGrid(OctreeRaycastHit hit, int targetDepth, string materialId)
        => TryPlaceBlockAtGrid(hit, targetDepth, blockId: materialId, resourceId: null, coverId: null, effectId: null);

    public bool TryPlaceBlockAtGrid(
        OctreeRaycastHit hit,
        int targetDepth,
        string blockId,
        string? resourceId = null,
        string? coverId = null,
        string? effectId = null)
    {
        if (!TryGetGridSelection(hit, targetDepth, stepOutward: true, out var sel))
            return false;

        string block = string.IsNullOrWhiteSpace(blockId) ? "stone" : blockId.Trim();
        var worldCenter = sel.CellMin + new Vector3(sel.CellSize * 0.5f);

        if (ContentRegistry is not null)
        {
            var preCtx = new ScriptEventContext("on_before_place", block, resourceId, coverId, effectId, worldCenter, sel.Face);
            ContentRegistry.DispatchVoxelEvent("on_before_place", preCtx);
            if (preCtx.Cancel)
                return false;
        }

        if (!TryGetOrCreateEditableChunk(sel.ChunkCoord, out var world))
            return false;

        var commands = new List<IOctreeEditCommand>(18);
        EnsurePathSubdividedCommands(world, sel.Path, commands);
        commands.Add(new SetLeafStateCommand(sel.Path, OctreeCellState.Solid));
        commands.Add(new SetBlockLayersCommand(sel.Path, block, resourceId, coverId, effectId, fluidLevel: 0));

        bool ok = ExecuteChunkCommandBatch(sel.ChunkCoord, commands, sel.CellMin, sel.CellSize);
        if (!ok)
            return false;

        if (ContentRegistry is not null)
        {
            var postCtx = new ScriptEventContext("on_place", block, resourceId, coverId, effectId, worldCenter, sel.Face);
            ContentRegistry.DispatchVoxelEvent("on_place", postCtx);
        }

        // Always wake adjacent simulated cells on placement (placing fluid spreads it; placing solid dams/drains downstream fluid!)
        NotifyVoxelSimulationChanged(worldCenter);

        return true;
    }

    public bool TryCycleCoverAtGrid(OctreeRaycastHit hit, int targetDepth)
    {
        if (!TryGetGridSelection(hit, targetDepth, stepOutward: false, out var sel))
            return false;

        if (!TryGetChunkWorld(sel.ChunkCoord, out var world))
            return false;

        var commands = new List<IOctreeEditCommand>(14);
        EnsureLeafAtTargetPath(world, sel.Path, "stone", commands, out var existing);

        string?[] cycle = [null, "grass", "snow", "dry_grass"];
        int idx = 0;
        if (existing?.CoverId is not null)
        {
            for (int i = 1; i < cycle.Length; i++)
            {
                if (string.Equals(cycle[i], existing.CoverId, StringComparison.OrdinalIgnoreCase))
                {
                    idx = i;
                    break;
                }
            }
        }
        string? nextCover = cycle[(idx + 1) % cycle.Length];
        commands.Add(new SetCoverCommand(sel.Path, nextCover));
        return ExecuteChunkCommandBatch(sel.ChunkCoord, commands, sel.CellMin, sel.CellSize);
    }

    public bool TryCycleEffectAtGrid(OctreeRaycastHit hit, int targetDepth)
    {
        if (!TryGetGridSelection(hit, targetDepth, stepOutward: false, out var sel))
            return false;

        if (!TryGetChunkWorld(sel.ChunkCoord, out var world))
            return false;

        var commands = new List<IOctreeEditCommand>(14);
        EnsureLeafAtTargetPath(world, sel.Path, "stone", commands, out var existing);

        string?[] cycle = [null, "wet", "crack"];
        int idx = 0;
        if (existing?.EffectId is not null)
        {
            for (int i = 1; i < cycle.Length; i++)
            {
                if (string.Equals(cycle[i], existing.EffectId, StringComparison.OrdinalIgnoreCase))
                {
                    idx = i;
                    break;
                }
            }
        }
        string? nextFx = cycle[(idx + 1) % cycle.Length];
        commands.Add(new SetEffectCommand(sel.Path, nextFx));
        return ExecuteChunkCommandBatch(sel.ChunkCoord, commands, sel.CellMin, sel.CellSize);
    }

    public bool TryPushPullFaceAtGrid(OctreeRaycastHit hit, int targetDepth, float delta, string fallbackMaterial = "stone")
    {
        if (!TryGetGridSelection(hit, targetDepth, stepOutward: false, out var sel))
            return false;

        if (!TryGetChunkWorld(sel.ChunkCoord, out var world))
            return false;

        var commands = new List<IOctreeEditCommand>(16);
        EnsureLeafAtTargetPath(world, sel.Path, fallbackMaterial, commands, out var existingLeaf);

        float currentOffset = existingLeaf?.GetFaceOffset(sel.Face) ?? 0f;
        float clampedTarget = Math.Clamp(currentOffset + delta, -0.875f, 0.875f);
        float actualDelta = clampedTarget - currentOffset;
        if (MathF.Abs(actualDelta) < 1e-4f)
            return false;

        commands.Add(new PushPullFaceCommand(sel.Path, sel.Face, actualDelta));
        bool ok = ExecuteChunkCommandBatch(sel.ChunkCoord, commands, sel.CellMin, sel.CellSize);
        if (ok)
            NotifyVoxelSimulationChanged(sel.CellMin + new Vector3(sel.CellSize * 0.5f));
        return ok;
    }

    public bool TryPushPullCornerAtGrid(
        OctreeRaycastHit hit,
        int targetDepth,
        OctreeCorner corner,
        Vector3 delta,
        string fallbackMaterial = "stone")
    {
        if (!TryGetGridSelection(hit, targetDepth, stepOutward: false, out var sel))
            return false;

        if (!TryGetChunkWorld(sel.ChunkCoord, out var world))
            return false;

        var commands = new List<IOctreeEditCommand>(16);
        EnsureLeafAtTargetPath(world, sel.Path, fallbackMaterial, commands, out var existingLeaf);

        var current = existingLeaf?.GetCornerDisplacement(corner) ?? Vector3.Zero;
        var clamped = new Vector3(
            Math.Clamp(current.X + delta.X, -0.875f, 0.875f),
            Math.Clamp(current.Y + delta.Y, -0.875f, 0.875f),
            Math.Clamp(current.Z + delta.Z, -0.875f, 0.875f));
        var actualDelta = clamped - current;
        if (actualDelta.LengthSquared() < 1e-8f)
            return false;

        commands.Add(new CornerDisplacementCommand(sel.Path, corner, actualDelta));
        bool ok = ExecuteChunkCommandBatch(sel.ChunkCoord, commands, sel.CellMin, sel.CellSize);
        if (ok)
            NotifyVoxelSimulationChanged(sel.CellMin + new Vector3(sel.CellSize * 0.5f));
        return ok;
    }

    public bool TryPaintAtGrid(
        OctreeRaycastHit hit,
        int targetDepth,
        string blockId,
        bool singleFaceOnly,
        string? resourceId = null,
        string? coverId = null)
    {
        if (!TryGetGridSelection(hit, targetDepth, stepOutward: false, out var sel))
            return false;

        if (!TryGetChunkWorld(sel.ChunkCoord, out var world))
            return false;

        string mat = string.IsNullOrWhiteSpace(blockId) ? "stone" : blockId.Trim();
        var commands = new List<IOctreeEditCommand>(16);
        EnsureLeafAtTargetPath(world, sel.Path, mat, commands, out _);

        if (singleFaceOnly)
        {
            commands.Add(new SetFaceMaterialCommand(sel.Path, sel.Face, mat));
        }
        else
        {
            commands.Add(new SetBlockLayersCommand(sel.Path, mat, resourceId, coverId, null, fluidLevel: 0));
        }

        bool ok = ExecuteChunkCommandBatch(sel.ChunkCoord, commands, sel.CellMin, sel.CellSize);
        if (ok)
            NotifyVoxelSimulationChanged(sel.CellMin + new Vector3(sel.CellSize * 0.5f));
        return ok;
    }

    public bool TryCarveAtHit(OctreeRaycastHit hit)
    {
        bool ok = ExecuteChunkCommand(hit.ChunkCoord, new SetLeafStateCommand(hit.Path, OctreeCellState.Empty), hit.LeafMin, hit.LeafSize);
        if (ok)
            NotifyVoxelSimulationChanged(hit.LeafMin + new Vector3(hit.LeafSize * 0.5f));
        return ok;
    }

    public bool TryPlaceAtHit(OctreeRaycastHit hit, string materialId)
        => TryPlaceBlockAtGrid(hit, hit.Path.Depth, materialId);

    public bool TrySubdivideAtHit(OctreeRaycastHit hit)
        => hit.Path.Depth < 6 && ExecuteChunkCommand(hit.ChunkCoord, new SubdivideNodeCommand(hit.Path), hit.LeafMin, hit.LeafSize);

    public bool TryPushPullAtHit(OctreeRaycastHit hit, float delta)
    {
        bool ok = ExecuteChunkCommand(hit.ChunkCoord, new PushPullFaceCommand(hit.Path, hit.Face, delta), hit.LeafMin, hit.LeafSize);
        if (ok)
            NotifyVoxelSimulationChanged(hit.LeafMin + new Vector3(hit.LeafSize * 0.5f));
        return ok;
    }

    public bool TryPaintAtHit(OctreeRaycastHit hit, string materialId)
        => TryPaintAtGrid(hit, hit.Path.Depth, materialId, singleFaceOnly: false);

    public bool UndoEdit()
    {
        if (_undoStack.Count == 0)
            return false;

        var entry = _undoStack.Pop();
        if (!TryGetChunkWorld(entry.Coord, out var world))
            return false;

        var redoInverses = new List<IOctreeEditCommand>(entry.Inverses.Count);
        for (int i = entry.Inverses.Count - 1; i >= 0; i--)
        {
            var res = world.Execute(entry.Inverses[i]);
            if (res.Success && res.Inverse is not null)
                redoInverses.Add(res.Inverse);
        }

        _redoStack.Push(new ChunkEditHistoryEntry(entry.Coord, entry.ForwardCommands, redoInverses, entry.EditMin, entry.EditSize));
        _editedChunks.Add(entry.Coord);
        _unsavedChunks[entry.Coord] = 1;
        MarkEditedRegionDirty(entry.Coord, entry.EditMin, entry.EditSize, ChangedPathsOf(entry.Inverses));
        NotifyVoxelSimulationChanged(entry.EditMin + new Vector3(entry.EditSize * 0.5f));
        return true;
    }

    public bool RedoEdit()
    {
        if (_redoStack.Count == 0)
            return false;

        var entry = _redoStack.Pop();
        if (!TryGetChunkWorld(entry.Coord, out var world))
            return false;

        var inverses = new List<IOctreeEditCommand>(entry.ForwardCommands.Count);
        for (int i = 0; i < entry.ForwardCommands.Count; i++)
        {
            var res = world.Execute(entry.ForwardCommands[i]);
            if (res.Success && res.Inverse is not null)
                inverses.Add(res.Inverse);
        }

        _undoStack.Push(new ChunkEditHistoryEntry(entry.Coord, entry.ForwardCommands, inverses, entry.EditMin, entry.EditSize));
        _editedChunks.Add(entry.Coord);
        _unsavedChunks[entry.Coord] = 1;
        MarkEditedRegionDirty(entry.Coord, entry.EditMin, entry.EditSize, ChangedPathsOf(entry.ForwardCommands));
        NotifyVoxelSimulationChanged(entry.EditMin + new Vector3(entry.EditSize * 0.5f));
        return true;
    }

    private void EnsureLeafAtTargetPath(
        EditableOctreeWorld world,
        OctreeNodePath targetPath,
        string fallbackBlock,
        List<IOctreeEditCommand> commands,
        out EditableOctreeNode? existingLeaf)
    {
        existingLeaf = null;
        EnsurePathSubdividedCommands(world, targetPath, commands);

        if (commands.Count == 0 && world.TryGetNode(targetPath, out var existing, out _) && existing is not null)
        {
            if (existing.IsInternal)
            {
                string mat = FindFirstLeafBlock(existing) ?? fallbackBlock;
                commands.Add(new SetLeafStateCommand(targetPath, OctreeCellState.Solid));
                commands.Add(new SetBlockLayersCommand(targetPath, mat));
            }
            else if (existing.LeafState == OctreeCellState.Solid)
            {
                existingLeaf = existing;
            }
            else
            {
                commands.Add(new SetLeafStateCommand(targetPath, OctreeCellState.Solid));
                commands.Add(new SetBlockLayersCommand(targetPath, fallbackBlock));
            }
        }
        else
        {
            var parent = FindDeepestLeafAlongPath(world.Root, targetPath);
            if (parent is not null && parent.LeafState == OctreeCellState.Solid)
            {
                existingLeaf = parent;
            }
            else
            {
                commands.Add(new SetLeafStateCommand(targetPath, OctreeCellState.Solid));
                commands.Add(new SetBlockLayersCommand(targetPath, fallbackBlock));
            }
        }
    }

    private static EditableOctreeNode? FindDeepestLeafAlongPath(EditableOctreeNode root, OctreeNodePath path)
    {
        var cur = root;
        var seg = path.Segments;
        for (int i = 0; i < seg.Length; i++)
        {
            if (!cur.IsInternal)
                return cur;
            cur = cur.GetChildOrThrow(seg[i]);
        }
        return cur.IsInternal ? null : cur;
    }

    private static string? FindFirstLeafBlock(EditableOctreeNode node)
    {
        if (!node.IsInternal)
        {
            if (node.LeafState != OctreeCellState.Solid)
                return null;
            if (!string.IsNullOrWhiteSpace(node.BlockId))
                return node.BlockId;
            for (int f = 0; f < 6; f++)
            {
                var m = node.GetFaceMaterial((OctreeFace)f);
                if (!string.IsNullOrWhiteSpace(m))
                    return m;
            }
            return null;
        }

        for (byte i = 0; i < 8; i++)
        {
            var found = FindFirstLeafBlock(node.GetChildOrThrow(i));
            if (found is not null)
                return found;
        }
        return null;
    }

    private bool ExecuteChunkCommand(OctreeChunkCoord coord, IOctreeEditCommand command, Vector3 editMin, float editSize)
        => ExecuteChunkCommandBatch(coord, [command], editMin, editSize);

    private bool ExecuteChunkCommandBatch(
        OctreeChunkCoord coord,
        List<IOctreeEditCommand> commands,
        Vector3 editMin,
        float editSize)
    {
        if (commands.Count == 0 || !TryGetChunkWorld(coord, out var world))
            return false;

        var inverses = new List<IOctreeEditCommand>(commands.Count);
        var applied = new List<IOctreeEditCommand>(commands.Count);

        for (int i = 0; i < commands.Count; i++)
        {
            var res = world.Execute(commands[i]);
            if (!res.Success)
            {
                for (int r = inverses.Count - 1; r >= 0; r--)
                    world.Execute(inverses[r]);
                return false;
            }

            applied.Add(commands[i]);
            if (res.Inverse is not null)
                inverses.Add(res.Inverse);
        }

        if (_undoStack.Count >= MaxUndoHistory)
        {
            var keep = _undoStack.Take(MaxUndoHistory - 1).Reverse().ToArray();
            _undoStack.Clear();
            for (int i = 0; i < keep.Length; i++)
                _undoStack.Push(keep[i]);
        }

        _undoStack.Push(new ChunkEditHistoryEntry(coord, applied, inverses, editMin, editSize));
        _redoStack.Clear();
        _editedChunks.Add(coord);
        _unsavedChunks[coord] = 1;
        MarkEditedRegionDirty(coord, editMin, editSize, ChangedPathsOf(applied));
        return true;
    }

    private static void EnsurePathSubdividedCommands(
        EditableOctreeWorld world,
        OctreeNodePath targetPath,
        List<IOctreeEditCommand> commands)
    {
        var seg = targetPath.Segments;
        var cur = world.Root;
        var prefix = new List<byte>(seg.Length);
        bool alreadySubdividing = false;

        for (int i = 0; i < seg.Length; i++)
        {
            if (alreadySubdividing || !cur.IsInternal)
            {
                commands.Add(new SubdivideNodeCommand(new OctreeNodePath(prefix)));
                alreadySubdividing = true;
            }
            else
            {
                cur = cur.GetChildOrThrow(seg[i]);
            }

            prefix.Add(seg[i]);
        }
    }

    private void MarkEditedRegionDirty(OctreeChunkCoord coord, Vector3 editMin, float editSize,
        IReadOnlyList<OctreeNodePath>? changed = null)
    {
        if (!_multiChunkStreamingEnabled)
        {
            long previous = _replicationRootRevision;
            _replicationRootRevision = previous + 1;
            RecordChunkChange(new OctreeChunkCoord(0, 0, 0), previous, previous + 1, changed);
            LightEngine.OnChunkEdited(default);
            return;
        }

        long from = _chunkRevisions.AddOrUpdate(coord, 1, static (_, previous) => previous + 1) - 1;
        _chunkContentRevisions.AddOrUpdate(coord, 1, static (_, previous) => previous + 1);
        RecordChunkChange(coord, from, from + 1, changed);
        LightEngine.OnChunkEdited(coord);
        RecordTerrainChange(coord);
    }

    /// <summary>
    /// Records the exact node paths modified by one edit so the renderer can reuse its snapshot
    /// instead of copying the whole chunk. Keeps only the latest revision step; if the delta is
    /// unknown or too large, the entry is dropped and the renderer falls back to a full rebuild.
    /// </summary>
    private void RecordChunkChange(OctreeChunkCoord coord, long fromRevision, long toRevision,
        IReadOnlyList<OctreeNodePath>? changed)
    {
        if (changed is null || changed.Count == 0 || changed.Count > MaxTrackedChangePaths)
        {
            _chunkChanges.TryRemove(coord, out _);
            return;
        }

        var distinct = new HashSet<OctreeNodePath>();
        foreach (var path in changed)
            distinct.Add(path);
        if (distinct.Count == 0 || distinct.Count > MaxTrackedChangePaths)
        {
            _chunkChanges.TryRemove(coord, out _);
            return;
        }
        _chunkChanges[coord] = new ChunkChange(fromRevision, toRevision, distinct.ToArray());
    }

    private static OctreeNodePath[]? ChangedPathsOf(IEnumerable<IOctreeEditCommand> commands)
    {
        var paths = new List<OctreeNodePath>();
        foreach (var command in commands)
            paths.Add(command.Path);
        return paths.Count == 0 ? null : paths.ToArray();
    }

    private sealed record ChunkEditHistoryEntry(
        OctreeChunkCoord Coord,
        List<IOctreeEditCommand> ForwardCommands,
        List<IOctreeEditCommand> Inverses,
        Vector3 EditMin,
        float EditSize);
}
