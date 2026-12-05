using LunarRay.Core.World;
using LunarRay.Core.World.Editor;

namespace LunarRay.Tests;

[TestClass]
public sealed class OctreeEditorServiceTests
{
    [TestMethod]
    public void EnsurePathDepth_MismatchedDepth_Fails()
    {
        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        var editor = new OctreeEditorService(world, OctreeEditorSelection.RootAtDepth(0));
        var path = new OctreeNodePath([0]);

        var result = editor.EnsurePathDepth(path, targetDepth: 0, allowMerge: false);

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Failure ?? string.Empty, "Path depth must equal target depth");
    }

    [TestMethod]
    public void SubdivideSelectionToDepth_UpdatesSelectionAndHistory()
    {
        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        var editor = new OctreeEditorService(world, OctreeEditorSelection.RootAtDepth(0));

        var result = editor.SubdivideSelectionToDepth(2);

        Assert.IsTrue(result.Success, result.Failure);
        Assert.AreEqual(2, editor.Selection.Path.Depth);
        Assert.AreEqual(2, editor.Selection.TargetDepth);
        Assert.IsGreaterThanOrEqualTo(2, editor.UndoCount, "Expected subdivide operations to be recorded in history.");
    }

    [TestMethod]
    public void UndoRedo_TrackCountsAndWorldHash()
    {
        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        var editor = new OctreeEditorService(world, OctreeEditorSelection.RootAtDepth(0));
        var initial = world.ComputeDeterministicStateHash();

        var edit = editor.ApplySelectionLeafState(OctreeCellState.Solid);
        Assert.IsTrue(edit.Success, edit.Failure);
        var postEdit = world.ComputeDeterministicStateHash();
        Assert.AreNotEqual(initial, postEdit);
        Assert.AreEqual(1, editor.UndoCount);
        Assert.AreEqual(0, editor.RedoCount);

        var undo = editor.Undo();
        Assert.IsTrue(undo.Success, undo.Failure);
        Assert.AreEqual(initial, world.ComputeDeterministicStateHash());
        Assert.AreEqual(0, editor.UndoCount);
        Assert.AreEqual(1, editor.RedoCount);

        var redo = editor.Redo();
        Assert.IsTrue(redo.Success, redo.Failure);
        Assert.AreEqual(postEdit, world.ComputeDeterministicStateHash());
        Assert.AreEqual(1, editor.UndoCount);
        Assert.AreEqual(0, editor.RedoCount);
    }

    [TestMethod]
    public void ApplyBrushSetMaterial_CreatesPathAndAppliesMaterial()
    {
        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        var editor = new OctreeEditorService(world, OctreeEditorSelection.RootAtDepth(0));
        var target = new OctreeNodePath([0, 0]);

        var result = editor.ApplyBrushSetMaterial(target, targetDepth: 2, OctreeFace.Front, "stone");
        Assert.IsTrue(result.Success, result.Failure);
        Assert.IsTrue(world.TryGetNode(target, out var node, out _));
        Assert.IsNotNull(node);
        Assert.AreEqual("stone", node!.GetFaceMaterial(OctreeFace.Front));
    }
}
