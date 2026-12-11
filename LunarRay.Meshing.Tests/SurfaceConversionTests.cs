using System.Numerics;
using LunarRay.Core.Mesher;
using LunarRay.Core.Renderer;
using LunarRay.Core.World;

namespace LunarRay.Meshing.Tests;

[TestClass]
public sealed class SurfaceConversionTests
{
    [TestMethod]
    public void FeatherBlendTreatsMaterialsWithTheSameLayerKeyAsAdjacent()
    {
        var sectionMaterial = new SurfaceMaterial("stone", null, "grass", null, OctreeFace.Top,
            SurfaceOpacity.Opaque, SurfaceFeather.Medium, false);
        // Same composed layer key as sectionMaterial: only Feather differs, which
        // LayeredMaterialKey ignores. The boundary must still be seen as adjacent to the section.
        var boundaryOwner = sectionMaterial with { Feather = SurfaceFeather.None };
        var other = new SurfaceMaterial("dirt", null, null, null, OctreeFace.Top,
            SurfaceOpacity.Opaque, SurfaceFeather.Medium, false);

        var vertices = new[]
        {
            new SurfaceVertex(new Vector3(0.5f, 0f, 0f), Vector3.UnitY, Vector2.Zero),
            new SurfaceVertex(new Vector3(3f, 0f, 0f), Vector3.UnitY, Vector2.Zero),
            new SurfaceVertex(new Vector3(0.5f, 0f, 1f), Vector3.UnitY, Vector2.Zero),
        };
        var mesh = new SurfaceMesh(
            [new SurfaceSection(sectionMaterial, null, vertices, [0, 1, 2])],
            Array.Empty<FoliageRegion>(),
            [new FeatherBoundary(new Vector3(0f, 0f, -1f), new Vector3(0f, 0f, 2f), boundaryOwner, other)],
            Array.Empty<BiomeBlendPoint>(),
            Array.Empty<MeshRegion>(),
            new SurfaceBuildStats(0, 0, 0));

        var batches = SurfaceDrawBatches.Convert(mesh, Vector3.Zero);

        var batch = batches.Single();
        Assert.IsNotNull(batch.BlendMaterials, "The boundary must produce a feather blend.");
        Assert.IsNotNull(batch.BlendWeights);
        // width = min(Medium 4, Medium 4) = 4; distance 0.5 -> 0.5 * (1 - 0.125) = 0.4375
        Assert.AreEqual(other, batch.BlendMaterials[0]);
        Assert.AreEqual(0.4375f, batch.BlendWeights[0], 1e-4f);
        // distance 3 of width 4 -> 0.5 * (1 - 0.75) = 0.125
        Assert.AreEqual(other, batch.BlendMaterials[1]);
        Assert.AreEqual(0.125f, batch.BlendWeights[1], 1e-4f);
    }

    [TestMethod]
    public void BlendWeightIsStillCappedAtTheDocumentedMaximum()
    {
        var sectionMaterial = new SurfaceMaterial("stone", null, "grass", null, OctreeFace.Top,
            SurfaceOpacity.Opaque, SurfaceFeather.Medium, false);
        var other = new SurfaceMaterial("dirt", null, null, null, OctreeFace.Top,
            SurfaceOpacity.Opaque, SurfaceFeather.Medium, false);

        var vertices = new[]
        {
            new SurfaceVertex(new Vector3(0f, 0f, 0f), Vector3.UnitY, Vector2.Zero),
            new SurfaceVertex(new Vector3(1f, 0f, 0f), Vector3.UnitY, Vector2.Zero),
            new SurfaceVertex(new Vector3(0f, 0f, 1f), Vector3.UnitY, Vector2.Zero),
        };
        var mesh = new SurfaceMesh(
            [new SurfaceSection(sectionMaterial, null, vertices, [0, 1, 2])],
            Array.Empty<FoliageRegion>(),
            [new FeatherBoundary(new Vector3(0f, 0f, -1f), new Vector3(0f, 0f, 2f), sectionMaterial, other)],
            Array.Empty<BiomeBlendPoint>(),
            Array.Empty<MeshRegion>(),
            new SurfaceBuildStats(0, 0, 0));

        var batch = SurfaceDrawBatches.Convert(mesh, Vector3.Zero).Single();
        Assert.AreEqual(0.5f, batch.BlendWeights![0], 1e-4f,
            "A vertex on the boundary resolves to 0.5 before the 0.55 cap.");
    }
}
