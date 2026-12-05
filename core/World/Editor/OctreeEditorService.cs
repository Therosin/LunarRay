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

namespace LunarRay.Core.World.Editor;

public sealed record OctreeEditorOperationResult(
    bool Success,
    string? Failure,
    OctreeEditCommandResult? CommandResult,
    string? StateHashAfter)
{
    public static OctreeEditorOperationResult FromCommand(OctreeEditCommandResult result)
        => new(result.Success, result.Failure, result, result.StateHashAfter);
}

public sealed class OctreeEditorService
{
    private readonly EditableOctreeWorld _world;
    private readonly OctreeEditorCommandHistory _history;

    public OctreeEditorSelection Selection { get; private set; }

    public int UndoCount => _history.UndoCount;
    public int RedoCount => _history.RedoCount;

    public OctreeEditorService(EditableOctreeWorld world, OctreeEditorSelection selection, int historyCapacity = 256)
    {
        _world = world ?? throw new ArgumentNullException(nameof(world));
        Selection = selection ?? throw new ArgumentNullException(nameof(selection));
        _history = new OctreeEditorCommandHistory(historyCapacity);
    }

    public void SetSelection(OctreeEditorSelection selection)
    {
        Selection = selection ?? throw new ArgumentNullException(nameof(selection));
    }

    public OctreeEditorOperationResult ApplySelectionLeafState(OctreeCellState state)
        => ApplyCommand(new SetLeafStateCommand(Selection.Path, state));

    public OctreeEditorOperationResult ApplySelectionFacePushPull(OctreeFace face, float delta)
        => ApplyCommand(new PushPullFaceCommand(Selection.Path, face, delta));

    public OctreeEditorOperationResult ApplySelectionCornerDisplacement(OctreeCorner corner, Vector3 delta)
        => ApplyCommand(new CornerDisplacementCommand(Selection.Path, corner, delta));

    public OctreeEditorOperationResult ApplySelectionFaceMaterial(OctreeFace face, string? materialId)
        => ApplyCommand(new SetFaceMaterialCommand(Selection.Path, face, materialId));

    public OctreeEditorOperationResult ApplySelectionSubdivide()
        => ApplyCommand(new SubdivideNodeCommand(Selection.Path));

    public OctreeEditorOperationResult ApplySelectionMerge()
        => ApplyCommand(new MergeNodeCommand(Selection.Path));

    public OctreeEditorOperationResult ApplyBrushFill(OctreeNodePath path, int targetDepth, OctreeCellState state)
    {
        var result = EnsurePathDepth(path, targetDepth, allowMerge: false);
        if (!result.Success)
            return result;

        return ApplyCommand(new SetLeafStateCommand(path, state));
    }

    public OctreeEditorOperationResult ApplyBrushSetMaterial(OctreeNodePath path, int targetDepth, OctreeFace face, string? materialId)
    {
        var result = EnsurePathDepth(path, targetDepth, allowMerge: false);
        if (!result.Success)
            return result;

        return ApplyCommand(new SetFaceMaterialCommand(path, face, materialId));
    }

    public OctreeEditorOperationResult ApplyCommand(IOctreeEditCommand command)
    {
        if (command is null) throw new ArgumentNullException(nameof(command));

        var result = _world.Execute(command);
        if (!result.Success || result.Inverse is null)
        {
            return OctreeEditorOperationResult.FromCommand(result);
        }

        _history.Push(new OctreeEditorHistoryEntry(command, result.Inverse, result.StateHashAfter));
        return OctreeEditorOperationResult.FromCommand(result);
    }

    public OctreeEditorOperationResult Undo()
    {
        if (!_history.TryUndo(_world.Execute, out var result, out var failure))
        {
            return new OctreeEditorOperationResult(false, failure, result, null);
        }

        return OctreeEditorOperationResult.FromCommand(result);
    }

    public OctreeEditorOperationResult Redo()
    {
        if (!_history.TryRedo(_world.Execute, out var result, out var failure))
        {
            return new OctreeEditorOperationResult(false, failure, result, null);
        }

        return OctreeEditorOperationResult.FromCommand(result);
    }

    public OctreeEditorOperationResult EnsureSelectionDepth(bool allowMerge)
        => EnsurePathDepth(Selection.Path, Selection.TargetDepth, allowMerge);

    public OctreeEditorOperationResult EnsurePathDepth(OctreeNodePath path, int targetDepth, bool allowMerge)
    {
        if (targetDepth < 0)
            return new OctreeEditorOperationResult(false, "Target depth must be non-negative.", null, null);

        if (path.Depth != targetDepth)
            return new OctreeEditorOperationResult(false, "Path depth must equal target depth for depth alignment.", null, null);

        var parentPath = OctreeNodePath.Root;
        var segments = path.Segments.ToArray();
        for (int i = 0; i < segments.Length; i++)
        {
            if (!_world.TryGetNode(parentPath, out var node, out var failure) || node is null)
                return new OctreeEditorOperationResult(false, failure ?? "Node not found.", null, null);

            if (!node.IsInternal && i < segments.Length)
            {
                var subdivideResult = ApplyCommand(new SubdivideNodeCommand(parentPath));
                if (!subdivideResult.Success)
                    return subdivideResult;
            }

            var nextSegments = new byte[i + 1];
            Array.Copy(segments, nextSegments, i + 1);
            parentPath = new OctreeNodePath(nextSegments);
        }

        if (!_world.TryGetNode(path, out var targetNode, out var targetFailure) || targetNode is null)
            return new OctreeEditorOperationResult(false, targetFailure ?? "Node not found.", null, null);

        if (targetNode.IsInternal)
        {
            if (!allowMerge)
                return new OctreeEditorOperationResult(false, "Node is internal; merge not permitted for this operation.", null, null);

            return ApplyCommand(new MergeNodeCommand(path));
        }

        return new OctreeEditorOperationResult(true, null, null, _world.ComputeDeterministicStateHash());
    }

    public OctreeEditorOperationResult SubdivideSelectionToDepth(int depth)
    {
        if (depth < Selection.Path.Depth)
            return new OctreeEditorOperationResult(false, "Target depth is above selection path.", null, null);

        var current = Selection.Path;
        var result = EnsurePathDepth(current, current.Depth, allowMerge: false);
        if (!result.Success)
            return result;

        if (current.Depth == depth)
            return new OctreeEditorOperationResult(true, null, null, _world.ComputeDeterministicStateHash());

        while (current.Depth < depth)
        {
            var subdivideResult = ApplyCommand(new SubdivideNodeCommand(current));
            if (!subdivideResult.Success)
                return subdivideResult;

            var segments = current.Segments.ToArray();
            var nextSegments = new byte[segments.Length + 1];
            Array.Copy(segments, nextSegments, segments.Length);
            nextSegments[^1] = 0;
            current = new OctreeNodePath(nextSegments);
        }

        Selection = new OctreeEditorSelection(current, depth);
        return new OctreeEditorOperationResult(true, null, null, _world.ComputeDeterministicStateHash());
    }

    public OctreeEditorOperationResult MergeSelectionIfUniform()
    {
        if (!_world.TryGetNode(Selection.Path, out var node, out var failure) || node is null)
            return new OctreeEditorOperationResult(false, failure ?? "Node not found.", null, null);

        if (!node.IsInternal)
            return new OctreeEditorOperationResult(false, "Selection is already a leaf.", null, null);

        return ApplyCommand(new MergeNodeCommand(Selection.Path));
    }
}

