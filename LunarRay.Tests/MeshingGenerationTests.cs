using System.Numerics;
using LunarRay.Core.World;

namespace LunarRay.Tests;

[TestClass]
public sealed class MeshingGenerationTests
{
    [TestMethod]
    public void Mesher_EmitsFaceVariantMaterialKeys()
    {
        var world = new EditableOctreeWorld(OctreeCellState.Solid);
        for (int f = 0; f < 6; f++)
        {
            world.Root.SetFaceMaterial((OctreeFace)f, "grass");
        }

        var mesh = OctreeMesher.GenerateMesh(
            world.Root,
            origin: Vector3.Zero,
            size: 1f,
            depth: 0,
            smoothFacePredicate: static _ => false);

        Assert.IsTrue(mesh.VerticesByMaterial.Keys.Any(k => k == "grass::top"));
        Assert.IsTrue(mesh.VerticesByMaterial.Keys.Any(k => k == "grass::sides"));
        Assert.IsTrue(mesh.VerticesByMaterial.Keys.Any(k => k == "grass::bottom"));
    }

    [TestMethod]
    public void Mesher_UsesWorldSpaceUv_ForTopFace()
    {
        var world = new EditableOctreeWorld(OctreeCellState.Solid);
        world.Root.SetFaceMaterial(OctreeFace.Top, "grass");

        var mesh = OctreeMesher.GenerateMesh(
            world.Root,
            origin: Vector3.Zero,
            size: 4f,
            depth: 0,
            smoothFacePredicate: static _ => false);

        Assert.IsTrue(mesh.UVsByMaterial.TryGetValue("grass::top", out var uvs));
        Assert.IsNotNull(uvs);
        Assert.IsTrue(uvs!.Any(uv => MathF.Abs(uv.X - 4f) < 0.001f || MathF.Abs(uv.Y - 4f) < 0.001f),
            "Expected world-space UVs to scale with world coordinates.");
    }

    [TestMethod]
    public void Generation_AdaptiveSubdivision_ReducesCommandCount()
    {
        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        var catalog = new Dictionary<string, BiomeAssetDefinition>(StringComparer.Ordinal)
        {
            ["Plains"] = new()
            {
                Name = "Plains",
                Category = "Temperate",
                Material = "grass",
                MacroGridSize = 64,
                BiomeRegionWorldSize = 128,
                TemplateScatterCount = 0,
                SymbolHeights = new Dictionary<string, float>(StringComparer.Ordinal)
                {
                    ["."] = 2f,
                    ["0"] = 8f,
                    ["1"] = 10f,
                    ["2"] = 12f,
                    ["3"] = 14f,
                },
            },
        };
        var provider = new RegionGridBiomeProvider(["Plains"], regionSize: 128, seed: 1337);
        var settings = new OctreeBiomeGenerationSettings
        {
            Seed = 1337,
            TargetDepth = 5,
            OriginX = 0,
            OriginY = 0,
            OriginZ = 0,
        };

        var result = OctreeBiomeTerrainGenerator.GenerateIntoWorld(world, provider, catalog, settings);
        const int priorFullSubdivisionBaseline = 83311;

        Assert.IsLessThan(priorFullSubdivisionBaseline, result.AppliedCommandCount,
            $"Expected adaptive subdivision to reduce command count below {priorFullSubdivisionBaseline}, got {result.AppliedCommandCount}.");
    }

    [TestMethod]
    public void Mesher_TwistedTopQuad_ProducesFrontFacingTriangles()
    {
        var world = new EditableOctreeWorld(OctreeCellState.Solid);
        world.Root.SetFaceMaterial(OctreeFace.Top, "grass");
        world.Root.AddCornerDisplacement(OctreeCorner.TopLeftFront, new Vector3(0f, 0.25f, 0f));
        world.Root.AddCornerDisplacement(OctreeCorner.TopRightFront, new Vector3(0f, -0.25f, 0f));
        world.Root.AddCornerDisplacement(OctreeCorner.TopLeftBack, new Vector3(0f, -0.2f, 0f));
        world.Root.AddCornerDisplacement(OctreeCorner.TopRightBack, new Vector3(0f, 0.2f, 0f));

        var mesh = OctreeMesher.GenerateMesh(
            world.Root,
            origin: Vector3.Zero,
            size: 1f,
            depth: 0,
            smoothFacePredicate: static f => f == OctreeFace.Top);

        Assert.IsTrue(mesh.VerticesByMaterial.TryGetValue("grass::top", out var verts));
        Assert.IsTrue(mesh.IndicesByMaterial.TryGetValue("grass::top", out var indices));
        Assert.IsNotNull(verts);
        Assert.IsNotNull(indices);
        Assert.IsGreaterThanOrEqualTo(6, indices!.Count, "Expected at least two triangles for top quad.");

        for (int i = 0; i + 2 < indices.Count; i += 3)
        {
            var a = verts![indices[i]];
            var b = verts![indices[i + 1]];
            var c = verts![indices[i + 2]];
            var n = Vector3.Cross(b - a, c - a);
            Assert.IsGreaterThan(1e-10f, n.LengthSquared(), "Triangle is degenerate.");
            Assert.IsGreaterThan(0f, Vector3.Dot(Vector3.Normalize(n), Vector3.UnitY), "Top triangle wound away from expected normal.");
        }
    }
}
