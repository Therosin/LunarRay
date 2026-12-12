using System.Numerics;
using LunarRay.Core.Mesher;
using LunarRay.Core.World;

namespace LunarRay.Meshing.Tests;

[TestClass]
public sealed class SurfaceReviewRegressionTests
{
    [TestMethod]
    public void TinyIsolatedOpaqueRootRetainsAllExteriorFaces()
    {
        var content = new CountingContent(false);
        var target = Snapshot(Vector3.Zero, 0.00005f, content);
        var metrics = new SurfaceMeshMetrics();
        var mesh = AdaptiveSurfaceMesher.Build(target, content, metrics: metrics);

        Assert.AreEqual(12, mesh.Stats.Triangles);
        Assert.AreEqual(0, metrics.CoverageFastPath);
        Assert.HasCount(6, mesh.Sections);
    }

    [TestMethod]
    public void TinyAdjacentOpaqueRootStillCoversSharedFace()
    {
        const float size = 0.00005f;
        var content = new CountingContent(false);
        var target = Snapshot(Vector3.Zero, size, content);
        var neighbor = Snapshot(new Vector3(size, 0, 0), size, content);
        var metrics = new SurfaceMeshMetrics();
        var mesh = AdaptiveSurfaceMesher.Build(target, content,
            [new MeshNeighbor(neighbor.Region, neighbor)], metrics: metrics);

        Assert.IsFalse(mesh.Sections.Any(section => section.Material.Face == OctreeFace.Right));
        Assert.AreEqual(10, mesh.Stats.Triangles);
        Assert.AreEqual(1, metrics.CoverageFastPath);
    }

    [TestMethod]
    public void BiomeMetricCountsSuccessfulBoundarySamplesWithoutResamplingField()
    {
        var content = new CountingContent(true);
        var mesh = TopQuad(content, out var metrics);

        Assert.AreEqual(4, content.Calls.Count);
        Assert.AreEqual(content.Calls.Count, metrics.BiomeSamples);
        Assert.AreEqual(4, mesh.BiomeBlends.Count);
        Assert.AreEqual(4, content.Calls.Distinct().Count());
    }

    [TestMethod]
    public void BiomeMetricCountsNullBoundaryAndFieldAttempts()
    {
        var content = new CountingContent(false);
        var mesh = TopQuad(content, out var metrics);

        Assert.IsTrue(content.Calls.Count > 4, "The null corner must also be attempted by the field pass.");
        Assert.AreEqual(content.Calls.Count, metrics.BiomeSamples);
        Assert.AreEqual(0, mesh.BiomeBlends.Count);
    }

    private static SurfaceMesh TopQuad(CountingContent content, out SurfaceMeshMetrics metrics)
    {
        var material = new SurfaceMaterial("stone", null, null, null, OctreeFace.Top,
            SurfaceOpacity.Opaque, SurfaceFeather.None, true);
        AdaptiveSurfaceMesher.Fragment fragment = new(
            [Vector3.Zero, new(0, 0, 2), new(2, 0, 2), new(2, 0, 0)], Vector3.UnitY, material);
        metrics = new SurfaceMeshMetrics();
        return SurfaceAssembly.Build([fragment], Vector3.Zero, content, [], [], 2, 1,
            SurfaceTextureSpace.World, 0, 0, true, default, metrics);
    }

    private static SurfaceOctree Snapshot(Vector3 origin, float size, ISurfaceContent content)
    {
        var node = new EditableOctreeNode(OctreeCellState.Solid);
        node.SetLayeredState("stone");
        return new SurfaceOctree(node, new MeshRegion(origin, size), content);
    }

    private sealed class CountingContent(bool returnBlend) : ISurfaceContent
    {
        public List<Vector3> Calls { get; } = [];
        public BlockSurface Block(string? id) => new(SurfaceOpacity.Opaque, false);
        public SurfaceFeather Feather(string? block, string? resource, string? cover) => SurfaceFeather.None;
        public bool AllowsBiomeBlend(string? block, string? resource, string? cover) => true;
        public float FoliageDensity(string? cover) => 0;
        public BiomeSurfaceBlend? SampleBiome(Vector3 position)
        {
            Calls.Add(position);
            return returnBlend
                ? new BiomeSurfaceBlend(new SurfaceMaterial("dirt", null, null, null, OctreeFace.Top,
                    SurfaceOpacity.Opaque, SurfaceFeather.None, true), 0.5f)
                : null;
        }
    }
}
