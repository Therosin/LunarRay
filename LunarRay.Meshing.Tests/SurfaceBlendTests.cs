using System.Numerics;
using LunarRay.Core.Mesher;
using LunarRay.Core.Renderer;
using LunarRay.Core.World;
using Raylib_cs;

namespace LunarRay.Meshing.Tests;

[TestClass]
public sealed class SurfaceBlendTests
{
    private static readonly SurfaceMaterial Grass = new("grass", null, null, null, OctreeFace.Top,
        SurfaceOpacity.Opaque, SurfaceFeather.Short, true);
    private static readonly SurfaceMaterial Dirt = Grass with { BaseId = "dirt", BiomeBlend = true };

    [TestMethod]
    public void FeatherBoundaryProducesPerVertexBlendMetadata()
    {
        var mesh = Mesh(new FeatherBoundary(new Vector3(0f, 0f, 0f), new Vector3(0f, 0f, 4f), Grass, Dirt));
        var batches = SurfaceDrawBatches.Convert(mesh);
        var batch = batches[0];

        Assert.IsNotNull(batch.BlendMaterials);
        Assert.IsNotNull(batch.BlendWeights);
        // Vertex 0 sits on the boundary (weight 0.5); vertex 1 is 4 units away (beyond the 2m Short feather).
        Assert.AreEqual(0.5f, batch.BlendWeights![0], 0.01f);
        Assert.AreEqual(0f, batch.BlendWeights[1], 0.01f);
        Assert.AreEqual("dirt", batch.BlendMaterials![0]!.Value.BaseId);
    }

    [TestMethod]
    public void BiomeBlendPointProducesPerVertexBlendMetadata()
    {
        var mesh = Mesh(biome: new BiomeBlendPoint(new Vector3(0f, 0f, 0f), Grass,
            new BiomeSurfaceBlend(Dirt, 0.35f)));
        var batch = SurfaceDrawBatches.Convert(mesh)[0];

        Assert.IsNotNull(batch.BlendWeights);
        Assert.AreEqual(0.35f, batch.BlendWeights![0], 0.01f);
        Assert.AreEqual("dirt", batch.BlendMaterials![0]!.Value.BaseId);
    }

    [TestMethod]
    public void AtlasPackingWritesSecondaryTileAndWeight()
    {
        var mesh = Mesh(new FeatherBoundary(new Vector3(0f, 0f, 0f), new Vector3(0f, 0f, 4f), Grass, Dirt));
        var batches = SurfaceDrawBatches.Convert(mesh);
        var packed = SurfaceDrawBatches.PackAtlas(batches,
            material => material.BaseId == "grass"
                ? new SurfaceAtlasPlacement(0, 0, Color.White)
                : new SurfaceAtlasPlacement(0, 1, Color.White));

        var metadata = packed[0].AtlasMetadata;
        Assert.IsNotNull(metadata);
        Assert.AreEqual(0f, metadata![0].X);
        Assert.AreEqual(1f, metadata[0].Y);
        Assert.AreEqual(0.5f, metadata[0].Z, 0.01f);
        Assert.AreEqual(2f, metadata[0].W);
        Assert.AreEqual(0f, metadata[1].Z);
    }

    [TestMethod]
    public void AtlasPackingKeepsSecondaryTileConstantPerSourceSection()
    {
        SurfaceVertex[] vertices =
        [
            new(Vector3.Zero, Vector3.UnitY, Vector2.Zero),
            new(Vector3.UnitZ, Vector3.UnitY, Vector2.UnitY),
            new(Vector3.UnitX, Vector3.UnitY, Vector2.UnitX),
        ];
        var grass = new SurfaceMaterial("grass", null, null, null, OctreeFace.Top, SurfaceOpacity.Opaque, SurfaceFeather.None, true);
        var dirt = grass with { BaseId = "dirt", BiomeBlend = true };
        var rock = grass with { BaseId = "rock", BiomeBlend = true };
        var inputs = new[]
        {
            new SurfaceDrawBatch(grass, vertices, [0, 1, 2],
                BlendMaterials: [dirt, dirt, dirt], BlendWeights: [0.5f, 0.2f, 0.1f]),
            new SurfaceDrawBatch(grass, vertices, [0, 1, 2],
                BlendMaterials: [rock, rock, rock], BlendWeights: [0.4f, 0.4f, 0.05f]),
        };
        var packed = SurfaceDrawBatches.PackAtlas(inputs, material =>
            material.BaseId == "grass" ? new SurfaceAtlasPlacement(0, 0, Color.White)
            : material.BaseId == "dirt" ? new SurfaceAtlasPlacement(0, 1, Color.White)
            : new SurfaceAtlasPlacement(0, 2, Color.White));

        Assert.HasCount(1, packed);
        var metadata = packed[0].AtlasMetadata!;
        // Each source section keeps its own secondary identity...
        Assert.AreEqual(1f, metadata[0].Y);
        Assert.AreEqual(1f, metadata[1].Y);
        Assert.AreEqual(1f, metadata[2].Y);
        Assert.AreEqual(2f, metadata[3].Y);
        Assert.AreEqual(2f, metadata[4].Y);
        Assert.AreEqual(2f, metadata[5].Y);
        // ...while blend weights remain per vertex.
        Assert.AreEqual(0.5f, metadata[0].Z, 0.01f);
        Assert.AreEqual(0.2f, metadata[1].Z, 0.01f);
        Assert.AreEqual(0.1f, metadata[2].Z, 0.01f);
        Assert.AreEqual(0.4f, metadata[3].Z, 0.01f);
        Assert.AreEqual(0.4f, metadata[4].Z, 0.01f);
        Assert.AreEqual(0.05f, metadata[5].Z, 0.01f);
    }

    private static SurfaceMesh Mesh(FeatherBoundary? feather = null, BiomeBlendPoint? biome = null)
    {
        var vertices = new[]
        {
            new SurfaceVertex(new Vector3(0f, 0f, 0f), Vector3.UnitY, Vector2.Zero),
            new SurfaceVertex(new Vector3(4f, 0f, 0f), Vector3.UnitY, Vector2.UnitX),
            new SurfaceVertex(new Vector3(4f, 0f, 4f), Vector3.UnitY, Vector2.One),
            new SurfaceVertex(new Vector3(0f, 0f, 4f), Vector3.UnitY, Vector2.UnitY),
        };
        var section = new SurfaceSection(Grass, null, vertices, [0, 1, 2, 0, 2, 3]);
        return new SurfaceMesh([section], [], feather is null ? [] : [feather], biome is null ? [] : [biome],
            [], default);
    }
}
