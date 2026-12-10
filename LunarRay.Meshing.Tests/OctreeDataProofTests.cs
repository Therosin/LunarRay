using System.Numerics;
using LunarRay.Core.World;

namespace LunarRay.Meshing.Tests;

[TestClass]
public sealed class OctreeDataProofTests
{
    [TestMethod]
    public void LocalOreInFullyRefinedRockCollapsesAroundTheDeposit()
    {
        var root = Stone();
        Refine(root, 4);
        var ore = root;
        foreach (byte child in new byte[] { 0, 7, 0, 7 })
            ore = ore.GetChildOrThrow(child);
        ore.SetResourceId("copper");
        var before = Count(root);
        Collapse(root);
        var after = Count(root);
        Console.WriteLine($"ORE before={Format(before)} after={Format(after)}");
        Assert.AreEqual(4096, before.Values.Sum());
        Assert.AreEqual(29, after.Values.Sum());
        Assert.AreEqual(7, after[8]);
        Assert.AreEqual(7, after[4]);
        Assert.AreEqual(7, after[2]);
        Assert.AreEqual(8, after[1]);
        Assert.AreEqual(1, CountOre(root));
    }

    [TestMethod]
    public void PlanarSlopeCollapsesToOneLeafAndDetailStaysLocal()
    {
        var root = Slope();
        Refine(root, 4);
        var before = Count(root);
        Collapse(root);
        var after = Count(root);
        Console.WriteLine($"SLOPE exact before={Format(before)} after={Format(after)}");
        Assert.IsFalse(root.IsInternal);
        Assert.AreEqual(1, after[16]);
        Assert.AreEqual(-0.25f, root.GetEffectiveCornerDisplacement(OctreeCorner.TopRightFront).Y, 0.000001f);

        root = Slope();
        Refine(root, 4);
        var leaf = root.GetChildOrThrow(2).GetChildOrThrow(0).GetChildOrThrow(0).GetChildOrThrow(0);
        leaf.AddCornerDisplacement(OctreeCorner.TopRightBack, new Vector3(0, 0.02f, 0));
        Collapse(root);
        Console.WriteLine($"SLOPE local 0.02m detail after={Format(Count(root))}");
        Assert.IsTrue(root.IsInternal);
        Assert.IsTrue(Count(root).ContainsKey(8));
    }

    [TestMethod]
    public void MeasureMergeThresholdForInteriorSurfaceDeviation()
    {
        foreach (float difference in new[] { 0f, 0.0001f, 0.001f, 0.004f, 0.007f, 0.009f, 0.01f, 0.03125f })
        {
            var root = Slope();
            root.Subdivide();
            // Root is 16m, so each child is 8m. Change an interior top vertex
            // while keeping the parent's eight reconstructing corners unchanged.
            root.GetChildOrThrow(2).AddCornerDisplacement(OctreeCorner.TopRightBack, new Vector3(0, difference / 8, 0));
            bool merged = root.TryMergeUniformChildren();
            Console.WriteLine($"SLOPE_DEVIATION {difference:F8}m merged={merged}");
            if (difference <= 0.007f) Assert.IsTrue(merged);
            if (difference >= 0.009f) Assert.IsFalse(merged);
        }
    }

    private static EditableOctreeNode Stone()
    {
        var node = new EditableOctreeNode(OctreeCellState.Solid);
        node.SetLayeredState("stone");
        return node;
    }

    private static EditableOctreeNode Slope()
    {
        var node = Stone();
        node.AddCornerDisplacement(OctreeCorner.TopRightFront, new Vector3(0, -0.25f, 0));
        node.AddCornerDisplacement(OctreeCorner.TopRightBack, new Vector3(0, -0.25f, 0));
        return node;
    }

    private static void Refine(EditableOctreeNode node, int depth)
    {
        if (depth == 0) return;
        node.Subdivide();
        for (byte i = 0; i < 8; i++) Refine(node.GetChildOrThrow(i), depth - 1);
    }

    private static void Collapse(EditableOctreeNode node)
    {
        if (!node.IsInternal) return;
        for (byte i = 0; i < 8; i++) Collapse(node.GetChildOrThrow(i));
        node.TryMergeUniformChildren();
    }

    private static SortedDictionary<int, int> Count(EditableOctreeNode root)
    {
        var counts = new SortedDictionary<int, int>();
        Visit(root, 16);
        return counts;
        void Visit(EditableOctreeNode node, int size)
        {
            if (!node.IsInternal)
            {
                counts[size] = counts.GetValueOrDefault(size) + 1;
                return;
            }
            for (byte i = 0; i < 8; i++) Visit(node.GetChildOrThrow(i), size / 2);
        }
    }

    private static int CountOre(EditableOctreeNode node)
    {
        if (!node.IsInternal) return node.ResourceId == "copper" ? 1 : 0;
        int sum = 0;
        for (byte i = 0; i < 8; i++) sum += CountOre(node.GetChildOrThrow(i));
        return sum;
    }

    private static string Format(SortedDictionary<int, int> counts) =>
        string.Join(", ", counts.Select(pair => $"{pair.Key}m:{pair.Value}"));
}
