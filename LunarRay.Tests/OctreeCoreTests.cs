using System.Numerics;
using LunarRay.Core.World;

namespace LunarRay.Tests;

[TestClass]
public sealed class OctreeCoreTests
{
    [TestMethod]
    public void OctreeNodePath_ParseRoundTrips()
    {
        var path = OctreeNodePath.Parse("1/2/7/0");
        Assert.AreEqual("1/2/7/0", path.ToString());
        Assert.AreEqual(4, path.Depth);
    }

    [TestMethod]
    public void OctreeNodePath_ParseInvalidSegment_Throws()
    {
        Assert.Throws<FormatException>(() => OctreeNodePath.Parse("1/x/2"));
        Assert.Throws<FormatException>(() => OctreeNodePath.Parse("9"));
    }

    [TestMethod]
    public void Execute_SubdivideThenMergeUniformChildren_Succeeds()
    {
        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        var subdivide = world.Execute(new SubdivideNodeCommand(OctreeNodePath.Root));
        Assert.IsTrue(subdivide.Success, subdivide.Failure);

        for (byte i = 0; i < 8; i++)
        {
            var set = world.Execute(new SetLeafStateCommand(new OctreeNodePath([i]), OctreeCellState.Solid));
            Assert.IsTrue(set.Success, set.Failure);
        }

        var merge = world.Execute(new MergeNodeCommand(OctreeNodePath.Root));
        Assert.IsTrue(merge.Success, merge.Failure);
        Assert.AreEqual(OctreeNodeKind.Solid, world.Root.Kind);
    }

    [TestMethod]
    public void Merge_WithNonUniformChildren_Fails()
    {
        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        Assert.IsTrue(world.Execute(new SubdivideNodeCommand(OctreeNodePath.Root)).Success);
        Assert.IsTrue(world.Execute(new SetLeafStateCommand(new OctreeNodePath([0]), OctreeCellState.Solid)).Success);

        var merge = world.Execute(new MergeNodeCommand(OctreeNodePath.Root));

        Assert.IsFalse(merge.Success);
        StringAssert.Contains(merge.Failure ?? string.Empty, "Merge requires");
        Assert.AreEqual(OctreeNodeKind.Internal, world.Root.Kind);
    }

    [TestMethod]
    public void PushPull_OnInternalNode_Fails()
    {
        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        Assert.IsTrue(world.Execute(new SubdivideNodeCommand(OctreeNodePath.Root)).Success);

        var result = world.Execute(new PushPullFaceCommand(OctreeNodePath.Root, OctreeFace.Top, 0.5f));

        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Failure ?? string.Empty, "requires a leaf");
    }

    [TestMethod]
    public void StateHash_ChangesWhenLeafPayloadChanges()
    {
        var world = new EditableOctreeWorld(OctreeCellState.Solid);
        string before = world.ComputeDeterministicStateHash();

        var result = world.Execute(new CornerDisplacementCommand(OctreeNodePath.Root, OctreeCorner.TopRightFront, new Vector3(0.1f, 0f, 0f)));
        Assert.IsTrue(result.Success, result.Failure);
        string after = world.ComputeDeterministicStateHash();

        Assert.AreNotEqual(before, after);
    }
}
