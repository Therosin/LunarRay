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

    [TestMethod]
    public void Mesher_DisplacedFlatSurface_HasUniformUnoccludedTopAo()
    {
        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        world.Root.Subdivide();

        // Bottom 4 children (cy == 0 -> child indices 0, 1, 4, 5) form a 2x2 flat displaced surface
        byte[] bottomChildren = [0, 1, 4, 5];
        foreach (byte idx in bottomChildren)
        {
            var child = world.Root.GetChildOrThrow(idx);
            child.ForceLeafState(OctreeCellState.Solid);
            child.SetFaceMaterial(OctreeFace.Top, "sand");
            child.AddCornerDisplacement(OctreeCorner.TopLeftFront, new Vector3(0f, -0.5f, 0f));
            child.AddCornerDisplacement(OctreeCorner.TopRightFront, new Vector3(0f, -0.5f, 0f));
            child.AddCornerDisplacement(OctreeCorner.TopLeftBack, new Vector3(0f, -0.5f, 0f));
            child.AddCornerDisplacement(OctreeCorner.TopRightBack, new Vector3(0f, -0.5f, 0f));
        }

        var mesh = OctreeMesher.GenerateMesh(
            world.Root,
            origin: Vector3.Zero,
            size: 2f,
            depth: 0,
            smoothFacePredicate: static f => f == OctreeFace.Top);

        Assert.IsTrue(mesh.VertexAoByMaterial.TryGetValue("sand::top", out var aoValues));
        Assert.IsNotNull(aoValues);
        Assert.IsNotEmpty(aoValues!);
        foreach (float ao in aoValues!)
            Assert.IsLessThan(1e-4f, MathF.Abs(ao - 1.0f), $"Expected unoccluded AO=1.0 on flat displaced terrain, got {ao}.");
    }

    [TestMethod]
    public void Mesher_SourceAndFlowingWater_ShareIdenticalCornerHeights()
    {
        var registry = new LunarRay.Core.World.Content.WorldContentRegistry();
        registry.RegisterBlock(new LunarRay.Core.World.Content.BlockDefinition
        {
            Id = "water",
            Name = "Water",
            Opacity = "translucent",
            Collision = "fluid",
            Fluid = new LunarRay.Core.World.Content.FluidProperties { MaxLevel = 7, SpreadRange = 7 },
        });

        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        world.Root.Subdivide();
        // Child 0 = (0,0,0) water source (level 0), Child 1 = (1,0,0) flowing water (level 5)
        var source = world.Root.GetChildOrThrow(0);
        source.ForceLeafState(OctreeCellState.Solid);
        source.SetLayeredState("water", fluidLevel: 0);

        var flowing = world.Root.GetChildOrThrow(1);
        flowing.ForceLeafState(OctreeCellState.Solid);
        flowing.SetLayeredState("water", fluidLevel: 5);

        var mesh = OctreeMesher.GenerateMesh(
            world.Root,
            origin: Vector3.Zero,
            size: 2f,
            depth: 0,
            smoothFacePredicate: static f => f == OctreeFace.Top,
            contentRegistry: registry);

        // Collect all top-surface vertices along the shared boundary x == 1.0 (y > 0.05)
        var seamYs = new List<float>();
        foreach (var verts in mesh.VerticesByMaterial.Values)
        {
            foreach (var v in verts)
            {
                if (MathF.Abs(v.X - 1f) < 1e-3f && v.Y > 0.05f)
                    seamYs.Add(v.Y);
            }
        }

        Assert.IsGreaterThanOrEqualTo(2, seamYs.Count, "Expected shared fluid vertices along x=1.");
        float expectedY = seamYs[0];
        foreach (float y in seamYs)
            Assert.IsLessThan(1e-4f, MathF.Abs(y - expectedY), $"Watertight seam violated: expected {expectedY}, got {y}.");
    }

    [TestMethod]
    public void Mesher_SolidTerrainMicroHeightMismatch_SnapsWatertight()
    {
        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        world.Root.Subdivide();

        // Two adjacent solid cells at y=0 with a tiny 0.08 height mismatch on their shared interior corner (1, y, 0.5..1)
        var left = world.Root.GetChildOrThrow(0);
        left.ForceLeafState(OctreeCellState.Solid);
        left.SetFaceMaterial(OctreeFace.Top, "stone");

        var right = world.Root.GetChildOrThrow(1);
        right.ForceLeafState(OctreeCellState.Solid);
        right.SetFaceMaterial(OctreeFace.Top, "stone");
        right.AddCornerDisplacement(OctreeCorner.TopLeftBack, new Vector3(0f, -0.08f, 0f));

        var mesh = OctreeMesher.GenerateMesh(
            world.Root,
            origin: Vector3.Zero,
            size: 2f,
            depth: 0,
            smoothFacePredicate: static f => f == OctreeFace.Top);

        // Interior shared column at (x=1, z=1) should have all top vertices snapped to one identical Y
        var colYs = new List<float>();
        foreach (var verts in mesh.VerticesByMaterial.Values)
        {
            foreach (var v in verts)
            {
                if (MathF.Abs(v.X - 1f) < 1e-3f && MathF.Abs(v.Z - 1f) < 1e-3f && v.Y > 0.5f)
                    colYs.Add(v.Y);
            }
        }

        Assert.IsGreaterThanOrEqualTo(2, colYs.Count);
        float targetY = colYs[0];
        foreach (float y in colYs)
            Assert.IsLessThan(1e-4f, MathF.Abs(y - targetY), $"Expected micro-height snap at (1,1), got {y} vs {targetY}.");
    }
}
