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
using LunarRay.Core.World.Editor;

namespace LunarRay.Core.World;

public static class OctreePhase5Validation
{
    public sealed record ValidationReport(
        bool Success,
        string? FailureReason,
        string InitialHash,
        string PostEditHash,
        string PostUndoHash,
        string PostRedoHash,
        string PostMultiDepthHash,
        int UndoCount,
        int RedoCount);

    public static ValidationReport RunEditorWorkflowScenario()
    {
        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        var editor = new OctreeEditorService(world, OctreeEditorSelection.RootAtDepth(0), historyCapacity: 32);

        var initialHash = world.ComputeDeterministicStateHash();

        var resultA = editor.ApplySelectionLeafState(OctreeCellState.Solid);
        if (!resultA.Success)
            return Fail("Initial leaf state edit failed", initialHash, editor);

        var resultB = editor.ApplySelectionFaceMaterial(OctreeFace.Top, "stone");
        if (!resultB.Success)
            return Fail("Material edit failed", initialHash, editor);

        var resultC = editor.ApplySelectionCornerDisplacement(OctreeCorner.TopRightFront, new Vector3(0.1f, 0.0f, -0.1f));
        if (!resultC.Success)
            return Fail("Corner displacement failed", initialHash, editor);

        var postEditHash = world.ComputeDeterministicStateHash();

        var undo1 = editor.Undo();
        if (!undo1.Success)
            return Fail("Undo failed", initialHash, editor);

        var undo2 = editor.Undo();
        if (!undo2.Success)
            return Fail("Second undo failed", initialHash, editor);

        var undo3 = editor.Undo();
        if (!undo3.Success)
            return Fail("Third undo failed", initialHash, editor);

        var postUndoHash = world.ComputeDeterministicStateHash();
        if (!string.Equals(initialHash, postUndoHash, StringComparison.Ordinal))
            return Fail("Undo hash mismatch", initialHash, editor, postEditHash, postUndoHash, string.Empty);

        if (editor.UndoCount != 0 || editor.RedoCount != 3)
            return Fail("Undo/redo counters invalid after undo sequence", initialHash, editor, postEditHash, postUndoHash, string.Empty);

        var redo1 = editor.Redo();
        if (!redo1.Success)
            return Fail("Redo failed", initialHash, editor);

        var redo2 = editor.Redo();
        if (!redo2.Success)
            return Fail("Second redo failed", initialHash, editor);

        var redo3 = editor.Redo();
        if (!redo3.Success)
            return Fail("Third redo failed", initialHash, editor);

        var postRedoHash = world.ComputeDeterministicStateHash();

        if (!string.Equals(postEditHash, postRedoHash, StringComparison.Ordinal))
            return Fail("Redo hash mismatch", initialHash, editor, postEditHash, postUndoHash, postRedoHash);

        if (editor.UndoCount != 3 || editor.RedoCount != 0)
            return Fail("Undo/redo counters invalid after redo sequence", initialHash, editor, postEditHash, postUndoHash, postRedoHash);

        var multiSelection = new OctreeEditorSelection(OctreeNodePath.Root, 2);
        editor.SetSelection(multiSelection);
        var multiDepth = editor.SubdivideSelectionToDepth(2);
        if (!multiDepth.Success)
            return Fail("Subdivide to depth failed", initialHash, editor, postEditHash, postUndoHash, postRedoHash);

        var path = editor.Selection.Path;
        var brush = editor.ApplyBrushFill(path, targetDepth: 2, OctreeCellState.Empty);
        if (!brush.Success)
            return Fail("Brush fill failed", initialHash, editor, postEditHash, postUndoHash, postRedoHash);

        var material = editor.ApplyBrushSetMaterial(path, targetDepth: 2, OctreeFace.Front, "dirt");
        if (!material.Success)
            return Fail("Brush material failed", initialHash, editor, postEditHash, postUndoHash, postRedoHash);

        var pushPull = editor.ApplySelectionFacePushPull(OctreeFace.Front, 0.25f);
        if (!pushPull.Success)
            return Fail("Push/pull failed", initialHash, editor, postEditHash, postUndoHash, postRedoHash);

        var postMultiHash = world.ComputeDeterministicStateHash();
        if (string.Equals(postMultiHash, postRedoHash, StringComparison.Ordinal))
            return Fail("Multi-depth operations did not modify state hash", initialHash, editor, postEditHash, postUndoHash, postRedoHash);

        return new ValidationReport(
            true,
            null,
            initialHash,
            postEditHash,
            postUndoHash,
            postRedoHash,
            postMultiHash,
            editor.UndoCount,
            editor.RedoCount);
    }

    private static ValidationReport Fail(
        string reason,
        string initialHash,
        OctreeEditorService editor,
        string? postEditHash = null,
        string? postUndoHash = null,
        string? postRedoHash = null)
        => new(
            false,
            reason,
            initialHash,
            postEditHash ?? string.Empty,
            postUndoHash ?? string.Empty,
            postRedoHash ?? string.Empty,
            string.Empty,
            editor.UndoCount,
            editor.RedoCount);
}

