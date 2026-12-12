using System.Numerics;
using System.Text;
using LunarRay.Core.Mesher;
using LunarRay.Core.World;

namespace LunarRay.Meshing.Tests;

[TestClass]
public sealed class OctreeQuantizationTests
{
    private static readonly QuantizationBounds Bounds4 = new(Vector3.Zero, 4f);
    private static readonly QuantizationBounds Bounds16 = new(Vector3.Zero, 16f);

    [TestMethod]
    public void LevelZeroIsExactAndIndependent()
    {
        var source = BuildTunnel(4f);
        string before = Hash(source);

        var result = OctreeQuantizer.Quantize(source, Bounds4, 0);

        Assert.AreEqual(before, Hash(source), "Quantization must not mutate the source tree.");
        Assert.AreEqual(before, Hash(result.Root), "Level 0 must be a structurally exact copy.");
        Assert.AreEqual(CountLeaves(source), CountLeaves(result.Root));
    }

    [TestMethod]
    public void QuantizationNeverMutatesSourceAcrossLevels()
    {
        var source = BuildHeightfieldTree(16f, 3, "stone");
        string before = Hash(source);
        for (int level = 0; level <= 4; level++)
            OctreeQuantizer.Quantize(source, Bounds16, level);
        Assert.AreEqual(before, Hash(source));
    }

    [TestMethod]
    public void EmptyAndHomogeneousSolidBranchesCollapseExactly()
    {
        var solid = Solid("stone");
        Refine(solid, 3);
        var solidResult = OctreeQuantizer.Quantize(solid, Bounds4, 1);
        Assert.IsFalse(solidResult.Root.IsInternal, "All-full-cube solid branch should collapse to one leaf.");
        Assert.AreEqual(OctreeCellState.Solid, solidResult.Root.LeafState);

        var empty = new EditableOctreeNode(OctreeCellState.Empty);
        empty.Subdivide();
        for (byte i = 0; i < 8; i++)
            Refine(empty.GetChildOrThrow(i), 2);
        var emptyResult = OctreeQuantizer.Quantize(empty, Bounds4, 1);
        Assert.IsFalse(emptyResult.Root.IsInternal, "All-empty branch should collapse to one empty leaf.");
        Assert.AreEqual(OctreeCellState.Empty, emptyResult.Root.LeafState);
    }

    [TestMethod]
    public void PlanarSlopeCollapsesToSingleLeafPreservingHeight()
    {
        var slope = Solid("stone");
        slope.AddCornerDisplacement(OctreeCorner.TopRightFront, new Vector3(0, -0.25f, 0));
        slope.AddCornerDisplacement(OctreeCorner.TopRightBack, new Vector3(0, -0.25f, 0));
        Refine(slope, 3);

        var result = OctreeQuantizer.Quantize(slope, Bounds4, 1);

        Assert.IsFalse(result.Root.IsInternal, "A planar slope is exactly representable by one leaf.");
        Assert.AreEqual(-0.25f, result.Root.GetEffectiveCornerDisplacement(OctreeCorner.TopRightFront).Y, 2e-3f);
        Assert.AreEqual(0f, result.Root.GetEffectiveCornerDisplacement(OctreeCorner.TopLeftFront).Y, 2e-3f);
        Assert.AreEqual(OctreeCellState.Solid, result.Root.LeafState);
        Assert.AreEqual("stone", result.Root.BlockId);
    }

    [TestMethod]
    public void CurvedHeightfieldCoarsensMonotonicallyAndReducesLeaves()
    {
        var tree = BuildHeightfieldTree(16f, 4, "stone");
        int sourceLeaves = CountLeaves(tree);
        int previous = sourceLeaves;

        for (int level = 1; level <= 4; level++)
        {
            var result = OctreeQuantizer.Quantize(tree, Bounds16, level);
            int leaves = CountLeaves(result.Root);
            Assert.IsTrue(leaves <= previous,
                $"Leaf count must be non-increasing with level (level {level}: {leaves} vs {previous}).");
            previous = leaves;
        }

        var level1 = OctreeQuantizer.Quantize(tree, Bounds16, 1);
        Assert.IsTrue(CountLeaves(level1.Root) < sourceLeaves, "Level 1 should coarsen a curved heightfield.");
        Assert.IsTrue(level1.Stats.ResultLeaves > 0);
    }

    [TestMethod]
    public void TunnelIsNotFilledByCoarseCandidate()
    {
        var tunnel = BuildTunnel(4f);
        var result = OctreeQuantizer.Quantize(tunnel, Bounds4, 4);

        Assert.IsTrue(result.Root.IsInternal, "A tunnel is multi-interval; the root must retain subdivision.");
        Assert.IsTrue(CountLeaves(result.Root) >= 2);
        Assert.IsFalse(AnySolidLeafFillsTunnel(result.Root, Bounds4.Origin, Bounds4.Size, 1.0f, 3.0f),
            "Quantization must not fill the tunnel with solid.");
    }

    [TestMethod]
    public void FluidIsNeverCollapsed()
    {
        var water = Solid("water");
        Refine(water, 2);
        int sourceLeaves = CountLeaves(water);

        var result = OctreeQuantizer.Quantize(water, Bounds4, 4, content: new WaterContent());

        Assert.AreEqual(sourceLeaves, CountLeaves(result.Root), "Fluid subtrees are retained in v1.");
        Assert.IsTrue(AllLeavesAre(result.Root, "water"));
        Assert.IsTrue(result.Stats.Rejections.ContainsKey(QuantizationRejection.FluidPresent));
    }

    [TestMethod]
    public void UniformPayloadAtLevel1AndDominantPayloadAtLevel2()
    {
        var tree = Solid("stone");
        Refine(tree, 1);
        tree.GetChildOrThrow(7).SetLayeredState("copper");

        var level1 = OctreeQuantizer.Quantize(tree, Bounds4, 1);
        Assert.AreEqual(8, CountLeaves(level1.Root), "Level 1 must preserve mixed material boundaries.");

        var level2 = OctreeQuantizer.Quantize(tree, Bounds4, 2);
        Assert.IsFalse(level2.Root.IsInternal, "Level 2 may pick the dominant material and collapse.");
        Assert.AreEqual("stone", level2.Root.BlockId);
    }

    [TestMethod]
    public void QuantizedSnapshotMeshesWithoutError()
    {
        var tree = BuildHeightfieldTree(16f, 4, "stone");
        var content = new SurfaceContent();

        var sourceMesh = AdaptiveSurfaceMesher.Build(
            new SurfaceOctree(tree, new MeshRegion(Vector3.Zero, 16f), content), content);
        var quantized = OctreeQuantizer.Quantize(tree, Bounds16, 3);
        var quantizedMesh = AdaptiveSurfaceMesher.Build(
            new SurfaceOctree(quantized.Root, new MeshRegion(Vector3.Zero, 16f), content), content);

        Assert.IsTrue(sourceMesh.Stats.Triangles > 0);
        Assert.IsTrue(quantizedMesh.Stats.Triangles > 0);
        Console.WriteLine($"TRIANGLES source={sourceMesh.Stats.Triangles} quantized={quantizedMesh.Stats.Triangles} " +
            $"leaves={quantized.Stats.ResultLeaves}/{quantized.Stats.SourceLeaves} " +
            $"maxError={quantized.Stats.MaxError:F4} tol={quantized.Stats.Tolerance:F4}");
    }

    [TestMethod]
    public void IsDeterministic()
    {
        var tree = BuildHeightfieldTree(16f, 4, "stone");
        var a = OctreeQuantizer.Quantize(tree, Bounds16, 3);
        var b = OctreeQuantizer.Quantize(tree, Bounds16, 3);
        Assert.AreEqual(Hash(a.Root), Hash(b.Root));
        Assert.AreEqual(a.Stats.ResultLeaves, b.Stats.ResultLeaves);
    }

    [TestMethod]
    public void WorkIsBoundedBySourceSize()
    {
        var tree = BuildHeightfieldTree(16f, 4, "stone");
        var result = OctreeQuantizer.Quantize(tree, Bounds16, 2);
        Assert.IsTrue(result.Stats.NodeVisits <= result.Stats.SourceNodes + 8,
            $"NodeVisits {result.Stats.NodeVisits} should not exceed source nodes {result.Stats.SourceNodes} (no rescans).");
        Assert.IsTrue(result.Stats.CandidateAttempts <= 3 * result.Stats.SourceNodes,
            "Candidate attempts should stay within a small constant factor of the tree size.");
    }

    [TestMethod]
    public void BoundaryInfoIsPresentAndEnumeratesGeometry()
    {
        var tree = Solid("stone");
        Refine(tree, 2);
        var result = OctreeQuantizer.Quantize(tree, Bounds4, 2);

        Assert.AreEqual(6, result.Boundary.Faces.Count);
        Assert.IsTrue(result.Boundary.Faces.All(f => f.LeafCount > 0), "Every face of a solid cube has boundary leaves.");
        Assert.IsTrue(result.Boundary.Faces.All(f => f.HasSolidLeaves));

        foreach (var face in Enum.GetValues<OctreeFace>())
        {
            var leaves = result.EnumerateBoundaryLeaves(face).ToList();
            Assert.IsTrue(leaves.Count > 0, $"Face {face} should expose leaves");
        }
    }

    [TestMethod]
    public void ConcurrentQuantizationIsSafeAndDeterministic()
    {
        var tree = BuildHeightfieldTree(16f, 3, "stone");
        var hashes = new System.Collections.Concurrent.ConcurrentBag<string>();
        System.Threading.Tasks.Parallel.For(0, 6, _ =>
        {
            var result = OctreeQuantizer.Quantize(tree, Bounds16, 3);
            hashes.Add(Hash(result.Root));
        });
        Assert.AreEqual(1, hashes.Distinct().Count(), "Concurrent quantization must be deterministic and read-only.");
    }

    [TestMethod]
    public void LevelZeroMeshMatchesSource()
    {
        var tree = BuildHeightfieldTree(16f, 3, "stone");
        var content = new SurfaceContent();
        var sourceMesh = AdaptiveSurfaceMesher.Build(
            new SurfaceOctree(tree, new MeshRegion(Vector3.Zero, 16f), content), content);
        var exact = OctreeQuantizer.Quantize(tree, Bounds16, 0);
        var exactMesh = AdaptiveSurfaceMesher.Build(
            new SurfaceOctree(exact.Root, new MeshRegion(Vector3.Zero, 16f), content), content);
        Assert.AreEqual(sourceMesh.Stats.Triangles, exactMesh.Stats.Triangles);
    }

    [TestMethod]
    public void VerticalWallsCollapseAlongXAndZ()
    {
        var xWall = Solid("stone");
        xWall.Subdivide();
        for (byte i = 0; i < 8; i++)
            if ((i & 1) != 0) xWall.GetChildOrThrow(i).ForceLeafState(OctreeCellState.Empty);
        var xResult = OctreeQuantizer.Quantize(xWall, Bounds4, 1);
        Assert.IsFalse(xResult.Root.IsInternal, "A half-space wall is representable along X.");
        for (int c = 0; c < 8; c++)
        {
            var unit = EditableOctreeWorld.CornerUnitOffset((OctreeCorner)c);
            var p = OctreeCellGeometry.Corner(xResult.Root, Vector3.Zero, 4f, (OctreeCorner)c);
            Assert.AreEqual(unit.X == 0 ? 0f : 2f, p.X, 2e-3f, $"corner {c} X");
            Assert.AreEqual(unit.Y * 4f, p.Y, 2e-3f, $"corner {c} Y");
            Assert.AreEqual(unit.Z * 4f, p.Z, 2e-3f, $"corner {c} Z");
        }

        var zWall = Solid("stone");
        zWall.Subdivide();
        for (byte i = 0; i < 8; i++)
            if ((i & 4) != 0) zWall.GetChildOrThrow(i).ForceLeafState(OctreeCellState.Empty);
        var zResult = OctreeQuantizer.Quantize(zWall, Bounds4, 1);
        Assert.IsFalse(zResult.Root.IsInternal, "A half-space wall is representable along Z.");
        for (int c = 0; c < 8; c++)
        {
            var unit = EditableOctreeWorld.CornerUnitOffset((OctreeCorner)c);
            var p = OctreeCellGeometry.Corner(zResult.Root, Vector3.Zero, 4f, (OctreeCorner)c);
            Assert.AreEqual(unit.Z == 0 ? 0f : 2f, p.Z, 2e-3f, $"corner {c} Z");
        }
    }

    [TestMethod]
    public void CaveCeilingCollapsesAlongYWithLowerSurface()
    {
        var root = Solid("stone");
        root.Subdivide();
        for (byte i = 0; i < 8; i++)
            if ((i & 2) == 0) root.GetChildOrThrow(i).ForceLeafState(OctreeCellState.Empty);

        var result = OctreeQuantizer.Quantize(root, Bounds4, 1);
        Assert.IsFalse(result.Root.IsInternal, "A ceiling slab is representable along Y.");
        for (int c = 0; c < 8; c++)
        {
            var unit = EditableOctreeWorld.CornerUnitOffset((OctreeCorner)c);
            var p = OctreeCellGeometry.Corner(result.Root, Vector3.Zero, 4f, (OctreeCorner)c);
            Assert.AreEqual(unit.Y == 0 ? 2f : 4f, p.Y, 2e-3f, $"corner {c} Y");
            Assert.AreEqual(unit.X * 4f, p.X, 2e-3f);
            Assert.AreEqual(unit.Z * 4f, p.Z, 2e-3f);
        }
    }

    [TestMethod]
    public void SteepSingleValuedHeightfieldStillCoarsens()
    {
        var tree = BuildHeightfieldTree(16f, 4, "stone", amplitude: 0.3f);
        int source = CountLeaves(tree);

        var result = OctreeQuantizer.Quantize(tree, Bounds16, 3);

        Assert.IsTrue(CountLeaves(result.Root) < source,
            "A steep but single-valued heightfield must still coarsen; it is not laterally partial.");
        Assert.IsTrue(result.Stats.CandidatesAccepted > 0,
            "The Y axis can represent a single-valued heightfield even though the X/Z attempts are not representable.");
        // X/Z attempts legitimately report LateralPartial here: a Y-heightfield is not an X/Z slab.
        // What matters is that the valid Y axis still coarsens, which the assertions above check.
    }

    // ------------------------------------------------------------------ builders

    private static EditableOctreeNode Solid(string block)
    {
        var node = new EditableOctreeNode(OctreeCellState.Solid);
        node.SetLayeredState(block);
        return node;
    }

    private static void Refine(EditableOctreeNode node, int depth)
    {
        if (depth == 0)
            return;
        node.Subdivide();
        for (byte i = 0; i < 8; i++)
            Refine(node.GetChildOrThrow(i), depth - 1);
    }

    /// <summary>Solid root refined to <paramref name="depth"/> with a smooth top heightfield.</summary>
    private static EditableOctreeNode BuildHeightfieldTree(float rootSize, int depth, string block, float amplitude = 0.12f)
    {
        var root = Solid(block);
        Refine(root, depth);
        ConfigureHeightfield(root, Vector3.Zero, rootSize, depth, rootSize, amplitude);
        return root;
    }

    private static void ConfigureHeightfield(EditableOctreeNode node, Vector3 min, float size, int remaining,
        float rootSize, float amplitude)
    {
        if (remaining == 0)
        {
            float h = HeightAt(min.X + (size * 0.5f), min.Z + (size * 0.5f), rootSize, amplitude);
            float bottom = min.Y;
            float top = min.Y + size;
            if (top <= h)
                return; // fully below the surface: leave the solid cube as-is
            if (bottom >= h)
            {
                node.ForceLeafState(OctreeCellState.Empty);
                return;
            }

            float target = MathF.Max(bottom + (size * 0.05f), MathF.Min(top, h));
            float displacement = (target - top) / size;
            for (int c = 0; c < 8; c++)
            {
                var unit = EditableOctreeWorld.CornerUnitOffset((OctreeCorner)c);
                if (unit.Y == 0)
                    continue;
                node.AddCornerDisplacement((OctreeCorner)c, new Vector3(0, displacement, 0));
            }
            return;
        }

        float half = size * 0.5f;
        for (byte i = 0; i < 8; i++)
        {
            var offset = new Vector3(i & 1, (i >> 1) & 1, (i >> 2) & 1) * half;
            ConfigureHeightfield(node.GetChildOrThrow(i), min + offset, half, remaining - 1, rootSize, amplitude);
        }
    }

    private static float HeightAt(float x, float z, float rootSize, float amplitude) =>
        (0.55f * rootSize) + (amplitude * rootSize * MathF.Sin(x * 0.55f) * MathF.Cos(z * 0.47f));

    /// <summary>
    /// Solid at y in [0,1] and y in [3,4] with an empty tunnel between (root size 4).
    /// </summary>
    private static EditableOctreeNode BuildTunnel(float rootSize)
    {
        var root = Solid("stone");
        root.Subdivide();
        for (byte i = 0; i < 8; i++)
        {
            var child = root.GetChildOrThrow(i);
            child.Subdivide();
            for (byte j = 0; j < 8; j++)
            {
                var grand = child.GetChildOrThrow(j);
                int yIndex = (((i >> 1) & 1) * 2) + ((j >> 1) & 1);
                if (yIndex is 1 or 2)
                {
                    grand.ForceLeafState(OctreeCellState.Empty);
                }
                else
                {
                    grand.SetLayeredState("stone");
                }
            }
        }
        return root;
    }

    // ------------------------------------------------------------------ mesh content

    private sealed class WaterContent : IQuantizationContent
    {
        public bool IsFluid(string? blockId) => blockId == "water";
        public string PersistentContentId => "test-water-v1";
    }

    private sealed class SurfaceContent : ISurfaceContent
    {
        public BlockSurface Block(string? id) => id == "water"
            ? new BlockSurface(SurfaceOpacity.Translucent, true)
            : new BlockSurface(SurfaceOpacity.Opaque, false);
        public SurfaceFeather Feather(string? block, string? resource, string? cover) => SurfaceFeather.None;
        public bool AllowsBiomeBlend(string? block, string? resource, string? cover) => false;
        public float FoliageDensity(string? cover) => 0;
    }

    // ------------------------------------------------------------------ helpers

    private static int CountLeaves(EditableOctreeNode root)
    {
        int count = 0;
        var stack = new Stack<EditableOctreeNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (!node.IsInternal)
            {
                count++;
                continue;
            }
            for (byte i = 0; i < 8; i++)
                stack.Push(node.GetChildOrThrow(i));
        }
        return count;
    }

    private static bool AllLeavesAre(EditableOctreeNode root, string block)
    {
        var stack = new Stack<EditableOctreeNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node.IsInternal)
            {
                for (byte i = 0; i < 8; i++)
                    stack.Push(node.GetChildOrThrow(i));
                continue;
            }
            if (node.LeafState == OctreeCellState.Solid && node.BlockId != block)
                return false;
        }
        return true;
    }

    private static bool AnySolidLeafFillsTunnel(EditableOctreeNode root, Vector3 origin, float size,
        float tunnelLow, float tunnelHigh)
    {
        var stack = new Stack<(EditableOctreeNode Node, Vector3 Min, float Size)>();
        stack.Push((root, origin, size));
        while (stack.Count > 0)
        {
            var (node, min, cellSize) = stack.Pop();
            if (!node.IsInternal)
            {
                if (node.LeafState != OctreeCellState.Solid)
                    continue;
                float lo = float.PositiveInfinity;
                float hi = float.NegativeInfinity;
                for (int c = 0; c < 8; c++)
                {
                    var p = OctreeCellGeometry.Corner(node, min, cellSize, (OctreeCorner)c);
                    if (p.Y < lo) lo = p.Y;
                    if (p.Y > hi) hi = p.Y;
                }
                if (lo < tunnelHigh && hi > tunnelLow && hi - lo > tunnelHigh - tunnelLow - 1e-3f)
                    return true;
                continue;
            }
            float half = cellSize * 0.5f;
            for (byte i = 0; i < 8; i++)
            {
                var offset = new Vector3(i & 1, (i >> 1) & 1, (i >> 2) & 1) * half;
                stack.Push((node.GetChildOrThrow(i), min + offset, half));
            }
        }
        return false;
    }

    private static string Hash(EditableOctreeNode root)    {
        var sb = new StringBuilder(4096);
        Append(root, sb);
        return sb.ToString();
    }

    private static void Append(EditableOctreeNode node, StringBuilder sb)
    {
        sb.Append(node.IsInternal ? 'I' : 'L').Append((int)node.Kind).Append('|');
        if (!node.IsInternal)
        {
            sb.Append(node.BlockId).Append('|').Append(node.ResourceId).Append('|')
              .Append(node.CoverId).Append('|').Append(node.EffectId).Append('|')
              .Append(node.FluidLevel).Append('|').Append(node.SubmergedFluidId).Append('|');
            for (int f = 0; f < 6; f++)
            {
                sb.Append(BitConverter.SingleToInt32Bits(node.GetFaceOffset((OctreeFace)f))).Append(',');
                sb.Append(node.GetStoredFaceMaterial((OctreeFace)f)).Append(',');
            }
            for (int c = 0; c < 8; c++)
            {
                var d = node.GetCornerDisplacement((OctreeCorner)c);
                sb.Append(BitConverter.SingleToInt32Bits(d.X)).Append(',')
                  .Append(BitConverter.SingleToInt32Bits(d.Y)).Append(',')
                  .Append(BitConverter.SingleToInt32Bits(d.Z)).Append(';');
            }
            return;
        }
        for (byte i = 0; i < 8; i++)
            Append(node.GetChildOrThrow(i), sb);
    }
}
