using System.Numerics;
using System.Threading.Tasks;
using LunarRay.Core.Mesher;
using LunarRay.Core.World;

namespace LunarRay.Meshing.Tests;

[TestClass]
public sealed class RenderQualityTests
{
    private static readonly Content Materials = new();

    [TestMethod]
    public void ExplicitTessellationScaleChangesTriangleCount()
    {
        var snapshot = BuildWarpedSnapshot();

        int coarse = AdaptiveSurfaceMesher.Build(snapshot, Materials, new RenderQuality(0, 0.1f)).Stats.Triangles;
        int fine = AdaptiveSurfaceMesher.Build(snapshot, Materials, new RenderQuality(0, 2.0f)).Stats.Triangles;

        Assert.IsGreaterThan(coarse, fine, "Fine tessellation must produce more triangles than coarse.");
    }

    [TestMethod]
    public void DefaultQualityMatchesTheLegacyOverload()
    {
        var snapshot = BuildWarpedSnapshot();

        int legacy = AdaptiveSurfaceMesher.Build(snapshot, Materials).Stats.Triangles;
        int explicitDefault = AdaptiveSurfaceMesher.Build(snapshot, Materials, RenderQuality.Default).Stats.Triangles;

        Assert.AreEqual(legacy, explicitDefault,
            "The baseline overload must be equivalent to RenderQuality.Default (scale 1.0).");
    }

    [TestMethod]
    public void ConcurrentMeshesWithDifferentQualityDoNotInterfere()
    {
        var snapshot = BuildWarpedSnapshot();
        int serialCoarse = Build(snapshot, 0.1f);
        int serialFine = Build(snapshot, 2.0f);
        Assert.AreNotEqual(serialCoarse, serialFine, "The fixture must exercise different tessellation results.");

        var results = new int[24];
        Parallel.For(0, results.Length, i =>
        {
            float scale = (i & 1) == 0 ? 0.1f : 2.0f;
            results[i] = Build(snapshot, scale);
        });

        for (int i = 0; i < results.Length; i++)
        {
            int expected = (i & 1) == 0 ? serialCoarse : serialFine;
            Assert.AreEqual(expected, results[i], $"Concurrent job {i} interfered with another quality.");
        }
    }

    [TestMethod]
    public void RenderQualityClampsAndDefaults()
    {
        Assert.AreEqual(1.0f, RenderQuality.Default.EffectiveTessellationScale, 1e-6f);
        Assert.AreEqual(0.1f, new RenderQuality(0, -5f).EffectiveTessellationScale, 1e-6f);
        Assert.AreEqual(2.0f, new RenderQuality(0, 99f).EffectiveTessellationScale, 1e-6f);
        Assert.AreEqual(1.0f, new RenderQuality(0, float.NaN).EffectiveTessellationScale, 1e-6f);
        Assert.AreEqual(OctreeQuantizer.MinSupportedLevel, new RenderQuality(-99, 1f).EffectiveQuantizationLevel);
        Assert.AreEqual(OctreeQuantizer.MaxSupportedLevel, new RenderQuality(999, 1f).EffectiveQuantizationLevel);
    }

    private static int Build(SurfaceOctree snapshot, float scale)
        => AdaptiveSurfaceMesher.Build(snapshot, Materials, new RenderQuality(0, scale)).Stats.Triangles;

    private static SurfaceOctree BuildWarpedSnapshot()
    {
        var root = new EditableOctreeNode(OctreeCellState.Solid);
        root.SetLayeredState("stone");
        // One displaced top corner gives the top patch a non-zero bilinear twist, so the
        // tessellation scale materially changes the segment count.
        root.AddCornerDisplacement(OctreeCorner.TopRightFront, new Vector3(0f, -0.45f, 0f));
        return new SurfaceOctree(root, new MeshRegion(Vector3.Zero, 16f), Materials);
    }

    private sealed class Content : ISurfaceContent
    {
        public BlockSurface Block(string? id) => new(SurfaceOpacity.Opaque, false);
        public SurfaceFeather Feather(string? block, string? resource, string? cover) => SurfaceFeather.None;
        public bool AllowsBiomeBlend(string? block, string? resource, string? cover) => false;
        public float FoliageDensity(string? cover) => 0f;
    }
}
