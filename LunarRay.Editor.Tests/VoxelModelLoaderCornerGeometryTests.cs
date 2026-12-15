using System.Numerics;
using LunarRay.Core.Entities;
using LunarRay.Core.Renderer;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class VoxelModelLoaderCornerGeometryTests
{
    private const string DeformedModelYaml = """
        gridsize: [1, 1]
        brushes:
          3: "stone"
        Layers:
          layer_0:
            gridsize: [1, 1]
            content: |
              03
        CornerGeometry:
          layer_0:
            "0,0":
              corners:
                - [0, 0, 0]
                - [1, 0, 0]
                - [0, 0.5, 0]
                - [1, 1, 0]
                - [0, 0, 1]
                - [1, 0, 1]
                - [0, 1, 1]
                - [1, 1, 1]
        """;

    [TestMethod]
    public void BuildOctree_RejectsDeformedLayerWithSpanThatRoundsToZero()
    {
        var model = VoxelModelLoader.ParseYaml(DeformedModelYaml
            .Replace("    gridsize: [1, 1]", "    gridsize: [16384, 1]")
            .Replace("      03", "      03" + string.Concat(Enumerable.Repeat(":00", 16383))));

        Assert.AreEqual(16384, model.Layers[0].Width);
        var error = Assert.ThrowsExactly<FormatException>(() => VoxelModelLoader.BuildOctree(model, new BrushRegistry()));
        StringAssert.Contains(error.Message, "unsupported grid ratio");
    }

    [TestMethod]
    [DataRow("water")]
    [DataRow("LAVA+wet")]
    [DataRow("custom-fluid-alias")]
    public void BuildOctree_RejectsFluidDeformation_ButAcceptsUndeformedFluid(string brushName)
    {
        var content = new WorldContentRegistry();
        content.RegisterBlock(new BlockDefinition { Id = "custom-fluid", Collision = "fluid" });
        var brushes = new BrushRegistry(content);
        brushes.Register("custom-fluid-alias", "custom-fluid");

        string yaml = DeformedModelYaml.Replace("stone", brushName);
        var model = VoxelModelLoader.ParseYaml(yaml);
        var error = Assert.ThrowsExactly<FormatException>(() => VoxelModelLoader.BuildOctree(model, brushes));
        StringAssert.Contains(error.Message, "fluid cell '0,0'");

        var undeformed = VoxelModelLoader.ParseYaml(yaml[..yaml.IndexOf("CornerGeometry:", StringComparison.Ordinal)]);
        Assert.AreEqual(1, VoxelModelLoader.BuildOctree(undeformed, brushes).FilledCellCount);
    }

    [TestMethod]
    public void VoxelModelLoader_WithoutCornerGeometry_BuildsUndeformedLeaves()
    {
        const string v1Yaml = """
            gridsize: [1, 1]
            brushes:
              0: null
              3: "stone"
            Layers:
              layer_0:
                gridsize: [1, 1]
                content: |
                  03
            """;

        var model = VoxelModelLoader.ParseYaml(v1Yaml);
        Assert.IsNull(model.Layers[0].CornerGeometry);

        var built = VoxelModelLoader.BuildOctree(model, new BrushRegistry());
        Assert.AreEqual(OctreeNodeKind.Solid, built.World.Root.Kind);
        Assert.IsFalse(built.World.Root.HasAnyGeometryDeformation);
        Assert.AreEqual(Vector3.Zero, built.ContentMin);
        Assert.AreEqual(Vector3.One, built.ContentMax);
    }

    [TestMethod]
    public void VoxelModelLoader_CornerGeometry_MapsCornersCorrectly_UpdatesBounds_AndMeshesCleanly()
    {
        // 1x1 cell with AssetStudio top corner index 2 ([0,1,0] -> [0,0.5,0]) and bottom corner index 0 ([0,0,0] -> [0.25,0,0])
        const string v2Yaml = """
            gridsize: [1, 1]
            brushes:
              0: null
              3: "stone"
            Layers:
              layer_0:
                gridsize: [1, 1]
                content: |
                  03
            CornerGeometry:
              layer_0:
                "0,0":
                  corners:
                    - [0.25, 0, 0]
                    - [1, 0, 0]
                    - [0, 0.5, 0]
                    - [1, 1, 0]
                    - [0, 0, 1]
                    - [1, 0, 1]
                    - [0, 1, 1]
                    - [1, 1, 1]
            """;

        var model = VoxelModelLoader.ParseYaml(v2Yaml);
        Assert.IsNotNull(model.Layers[0].CornerGeometry);

        var built = VoxelModelLoader.BuildOctree(model, new BrushRegistry());
        var leaf = built.World.Root;
        Assert.AreEqual(OctreeNodeKind.Solid, leaf.Kind);
        Assert.IsTrue(leaf.HasAnyGeometryDeformation);

        // AssetStudio corner 2 (x=0, y=1, z=0) -> OctreeCorner.TopLeftFront (0)
        var topLeftFrontDisp = leaf.GetCornerDisplacement(OctreeCorner.TopLeftFront);
        Assert.AreEqual(0f, topLeftFrontDisp.X, 1e-5f);
        Assert.AreEqual(-0.5f, topLeftFrontDisp.Y, 1e-5f);
        Assert.AreEqual(0f, topLeftFrontDisp.Z, 1e-5f);

        // AssetStudio corner 0 (x=0, y=0, z=0) -> OctreeCorner.BottomLeftFront (2)
        var bottomLeftFrontDisp = leaf.GetCornerDisplacement(OctreeCorner.BottomLeftFront);
        Assert.AreEqual(0.25f, bottomLeftFrontDisp.X, 1e-5f);
        Assert.AreEqual(0f, bottomLeftFrontDisp.Y, 1e-5f);
        Assert.AreEqual(0f, bottomLeftFrontDisp.Z, 1e-5f);

        Assert.AreEqual(Vector3.Zero, built.ContentMin);
        Assert.AreEqual(Vector3.One, built.ContentMax);

        var contentRegistry = new WorldContentRegistry();
        contentRegistry.RegisterBlock(new BlockDefinition { Id = "stone" });
        var mesh = OctreeChunkStreamer.BuildStandaloneSurface(built.World.Root, built.RootSize, contentRegistry);
        Assert.IsGreaterThan(0, mesh.Stats.Triangles, "Deformed 1x1 cell should mesh into triangles.");
    }

    [TestMethod]
    public void VoxelModelLoader_CornerGeometryOnSubdividedLayer_IsCubicAndMeshesCleanly()
    {
        // Base 1x1, layer 2x2 (subFactor=2): each cell is a single 0.5 x 0.5 x 0.5 cubic octree leaf.
        const string subdividedV2Yaml = """
            gridsize: [1, 1]
            brushes:
              0: null
              3: "stone"
            Layers:
              layer_0:
                gridsize: [2, 2]
                content: |
                  03:00
                  00:00
            CornerGeometry:
              layer_0:
                "0,0":
                  corners:
                    - [0, 0, 0]
                    - [1, 0, 0]
                    - [0, 0.75, 0]
                    - [1, 0.5, 0]
                    - [0, 0, 1]
                    - [1, 0, 1]
                    - [0, 1, 1]
                    - [1, 0.75, 1]
            """;

        var model = VoxelModelLoader.ParseYaml(subdividedV2Yaml);
        var built = VoxelModelLoader.BuildOctree(model, new BrushRegistry());
        Assert.AreEqual(1, built.FilledCellCount, "2x2 subdivided cell should stamp a single 0.5x0.5x0.5 cubic leaf.");
        Assert.AreEqual(0f, built.ContentMin.Y, 1e-5f);
        Assert.AreEqual(0.5f, built.ContentMax.X, 1e-5f);
        Assert.AreEqual(0.5f, built.ContentMax.Y, 1e-5f);
        Assert.AreEqual(0.5f, built.ContentMax.Z, 1e-5f);

        var contentRegistry = new WorldContentRegistry();
        contentRegistry.RegisterBlock(new BlockDefinition { Id = "stone" });
        var mesh = OctreeChunkStreamer.BuildStandaloneSurface(built.World.Root, built.RootSize, contentRegistry);
        Assert.IsGreaterThan(0, mesh.Stats.Triangles, "Subdivided deformed cubic layer should mesh cleanly.");
    }

    [TestMethod]
    public void VoxelModelLoader_MixedResolutionLayers_StackAtCubicLayerHeights()
    {
        // Layer 0 (1x1): height=1.0 -> y=[0..1.0]
        // Layer 1 (2x2): height=0.5 -> y=[1.0..1.5]
        // Layer 2 (2x2): height=0.5 -> y=[1.5..2.0]
        const string mixedYaml = """
            gridsize: [1, 1]
            brushes:
              0: null
              3: "stone"
            Layers:
              layer_0:
                gridsize: [1, 1]
                content: |
                  03
              layer_1:
                gridsize: [2, 2]
                content: |
                  03:00
                  00:00
              layer_2:
                gridsize: [2, 2]
                content: |
                  03:00
                  00:00
            CornerGeometry:
              layer_2:
                "0,0":
                  corners:
                    - [0, 0, 0]
                    - [1, 0, 0]
                    - [0, 1, 0]
                    - [1, 0.5, 0]
                    - [0, 0, 1]
                    - [1, 0, 1]
                    - [0, 1, 1]
                    - [1, 0.5, 1]
            """;

        var model = VoxelModelLoader.ParseYaml(mixedYaml);
        var built = VoxelModelLoader.BuildOctree(model, new BrushRegistry());
        Assert.AreEqual(0f, built.ContentMin.Y, 1e-5f);
        Assert.AreEqual(2f, built.ContentMax.Y, 1e-5f);

        var contentRegistry = new WorldContentRegistry();
        contentRegistry.RegisterBlock(new BlockDefinition { Id = "stone" });
        var mesh = OctreeChunkStreamer.BuildStandaloneSurface(built.World.Root, built.RootSize, contentRegistry);
        Assert.IsGreaterThan(0, mesh.Stats.Triangles);
    }

    [TestMethod]
    public void VoxelModelLoader_MalformedCornerGeometry_ThrowsFormatException()
    {
        const string wrongCornerCount = """
            gridsize: [1, 1]
            brushes:
              0: null
              3: "stone"
            Layers:
              layer_0:
                gridsize: [1, 1]
                content: |
                  03
            CornerGeometry:
              layer_0:
                "0,0":
                  corners:
                    - [0, 0, 0]
                    - [1, 0, 0]
            """;

        const string unknownLayer = """
            gridsize: [1, 1]
            brushes:
              0: null
              3: "stone"
            Layers:
              layer_0:
                gridsize: [1, 1]
                content: |
                  03
            CornerGeometry:
              missing_layer:
                "0,0":
                  corners:
                    - [0, 0, 0]
                    - [1, 0, 0]
                    - [0, 1, 0]
                    - [1, 1, 0]
                    - [0, 0, 1]
                    - [1, 0, 1]
                    - [0, 1, 1]
                    - [1, 1, 1]
            """;

        const string emptyCell = """
            gridsize: [2, 1]
            brushes:
              0: null
              3: "stone"
            Layers:
              layer_0:
                gridsize: [2, 1]
                content: |
                  03:00
            CornerGeometry:
              layer_0:
                "1,0":
                  corners:
                    - [0, 0, 0]
                    - [1, 0, 0]
                    - [0, 1, 0]
                    - [1, 1, 0]
                    - [0, 0, 1]
                    - [1, 0, 1]
                    - [0, 1, 1]
                    - [1, 1, 1]
            """;

        Assert.ThrowsExactly<FormatException>(() => VoxelModelLoader.ParseYaml(wrongCornerCount));
        Assert.ThrowsExactly<FormatException>(() => VoxelModelLoader.ParseYaml(unknownLayer));
        Assert.ThrowsExactly<FormatException>(() => VoxelModelLoader.ParseYaml(emptyCell));
    }

    [TestMethod]
    public void VoxelGridComponent_CreateFromBuiltOctree_PreservesDeformedBounds()
    {
        // All left corners shifted to X=0.25 and all top corners lowered to Y=0.75 (strictly within [0,1]^3).
        const string v2Yaml = """
            gridsize: [1, 1]
            brushes:
              0: null
              3: "stone"
            Layers:
              layer_0:
                gridsize: [1, 1]
                content: |
                  03
            CornerGeometry:
              layer_0:
                "0,0":
                  corners:
                    - [0.25, 0, 0]
                    - [1, 0, 0]
                    - [0.25, 0.75, 0]
                    - [1, 0.75, 0]
                    - [0.25, 0, 1]
                    - [1, 0, 1]
                    - [0.25, 0.75, 1]
                    - [1, 0.75, 1]
            """;

        var model = VoxelModelLoader.ParseYaml(v2Yaml);
        var built = VoxelModelLoader.BuildOctree(model, new BrushRegistry());
        var grid = VoxelGridComponent.CreateFromBuiltOctree(built, voxelScale: 1f, enforceConnectivity: false);

        Assert.AreEqual(0.25f, grid.ContentMinVoxel.X, 1e-5f);
        Assert.AreEqual(0f, grid.ContentMinVoxel.Y, 1e-5f);
        Assert.AreEqual(0f, grid.ContentMinVoxel.Z, 1e-5f);
        Assert.AreEqual(1f, grid.ContentMaxVoxel.X, 1e-5f);
        Assert.AreEqual(0.75f, grid.ContentMaxVoxel.Y, 1e-5f);
        Assert.AreEqual(1f, grid.ContentMaxVoxel.Z, 1e-5f);

        var (localSize, _) = grid.ComputeEntityLocalBounds();
        Assert.AreEqual(0.75f, localSize.X, 1e-5f);
        Assert.AreEqual(0.75f, localSize.Y, 1e-5f);
        Assert.AreEqual(1f, localSize.Z, 1e-5f);
    }

    [TestMethod]
    public void VoxelModelLoader_InvalidOrOutOfBoundsCornerGeometry_ThrowsFormatException()
    {
        const string crossedHeightfield = """
            gridsize: [1, 1]
            brushes:
              0: null
              3: "stone"
            Layers:
              layer_0:
                gridsize: [1, 1]
                content: |
                  03
            CornerGeometry:
              layer_0:
                "0,0":
                  corners:
                    - [0, 0.8, 0]
                    - [1, 0, 0]
                    - [0, 0.2, 0]
                    - [1, 1, 0]
                    - [0, 0, 1]
                    - [1, 0, 1]
                    - [0, 1, 1]
                    - [1, 1, 1]
            """;

        const string foldedNonVertical = """
            gridsize: [1, 1]
            brushes:
              0: null
              3: "stone"
            Layers:
              layer_0:
                gridsize: [1, 1]
                content: |
                  03
            CornerGeometry:
              layer_0:
                "0,0":
                  corners:
                    - [0, 0, 0]
                    - [1, 0, 0]
                    - [0.9, 0.9, 0.9]
                    - [0.1, 0.9, 0.9]
                    - [0, 0, 1]
                    - [1, 0, 1]
                    - [0, 1, 1]
                    - [1, 1, 1]
            """;

        const string aboveOneCoordinate = """
            gridsize: [1, 1]
            brushes:
              0: null
              3: "stone"
            Layers:
              layer_0:
                gridsize: [1, 1]
                content: |
                  03
            CornerGeometry:
              layer_0:
                "0,0":
                  corners:
                    - [0, 0, 0]
                    - [1, 0, 0]
                    - [0, 1.25, 0]
                    - [1, 1, 0]
                    - [0, 0, 1]
                    - [1, 0, 1]
                    - [0, 1, 1]
                    - [1, 1, 1]
            """;

        const string belowZeroCoordinate = """
            gridsize: [1, 1]
            brushes:
              0: null
              3: "stone"
            Layers:
              layer_0:
                gridsize: [1, 1]
                content: |
                  03
            CornerGeometry:
              layer_0:
                "0,0":
                  corners:
                    - [-0.1, 0, 0]
                    - [1, 0, 0]
                    - [0, 1, 0]
                    - [1, 1, 0]
                    - [0, 0, 1]
                    - [1, 0, 1]
                    - [0, 1, 1]
                    - [1, 1, 1]
            """;

        var brushes = new BrushRegistry();
        var crossedModel = VoxelModelLoader.ParseYaml(crossedHeightfield);
        Assert.ThrowsExactly<FormatException>(() => VoxelModelLoader.BuildOctree(crossedModel, brushes));

        var foldedModel = VoxelModelLoader.ParseYaml(foldedNonVertical);
        Assert.ThrowsExactly<FormatException>(() => VoxelModelLoader.BuildOctree(foldedModel, brushes));

        Assert.ThrowsExactly<FormatException>(() => VoxelModelLoader.ParseYaml(aboveOneCoordinate));
        Assert.ThrowsExactly<FormatException>(() => VoxelModelLoader.ParseYaml(belowZeroCoordinate));
    }

    [TestMethod]
    public void VoxelModelLoader_RepresentableCoarseRatio_AlignsWithoutSharing_AndRejectsUnrepresentableRatio()
    {
        // baseWidth=3, layerWidth=2 => cellSpanX=1.5, aligned at subFactor=2 (step=0.5) so zero leaves are shared.
        const string representableYaml = """
            gridsize: [3, 1]
            brushes:
              0: null
              3: "stone"
            Layers:
              layer_0:
                gridsize: [2, 1]
                content: |
                  03:03
            CornerGeometry:
              layer_0:
                "0,0":
                  corners:
                    - [0, 0, 0]
                    - [1, 0, 0]
                    - [0, 0.7, 0]
                    - [1, 0.7, 0]
                    - [0, 0, 1]
                    - [1, 0, 1]
                    - [0, 0.7, 1]
                    - [1, 0.7, 1]
                "1,0":
                  corners:
                    - [0, 0, 0]
                    - [1, 0, 0]
                    - [0, 0.8, 0]
                    - [1, 0.8, 0]
                    - [0, 0, 1]
                    - [1, 0, 1]
                    - [0, 0.8, 1]
                    - [1, 0.8, 1]
            """;

        var brushes = new BrushRegistry();
        var model = VoxelModelLoader.ParseYaml(representableYaml);
        var built = VoxelModelLoader.BuildOctree(model, brushes);

        // Navigate root (size 4) -> octant 0 ([0..2]^3) -> child 1 (x:[1..2], y:[0..1], z:[0..1]).
        var x1Node = built.World.Root.GetChildOrThrow(0).GetChildOrThrow(1);
        Assert.IsTrue(x1Node.IsInternal, "subFactor=2 should subdivide x=[1..2] into 0.5-unit leaves.");

        // Child 2 = x:[1.0..1.5], y:[0.5..1.0], z:[0..0.5] belongs solely to cell (0,0) (top Y=0.7 => dispY=(0.7-1.0)/0.5=-0.6).
        var leftHalfLeaf = x1Node.GetChildOrThrow(2);
        Assert.AreEqual(OctreeNodeKind.Solid, leftHalfLeaf.Kind);
        Assert.AreEqual(-0.6f, leftHalfLeaf.GetCornerDisplacement(OctreeCorner.TopLeftFront).Y, 1e-5f);

        // Child 3 = x:[1.5..2.0], y:[0.5..1.0], z:[0..0.5] belongs solely to cell (1,0) (top Y=0.8 => dispY=(0.8-1.0)/0.5=-0.4).
        var rightHalfLeaf = x1Node.GetChildOrThrow(3);
        Assert.AreEqual(OctreeNodeKind.Solid, rightHalfLeaf.Kind);
        Assert.AreEqual(-0.4f, rightHalfLeaf.GetCornerDisplacement(OctreeCorner.TopLeftFront).Y, 1e-5f);

        var contentRegistry = new WorldContentRegistry();
        contentRegistry.RegisterBlock(new BlockDefinition { Id = "stone" });
        var mesh = OctreeChunkStreamer.BuildStandaloneSurface(built.World.Root, built.RootSize, contentRegistry);
        Assert.IsGreaterThan(0, mesh.Stats.Triangles);

        // Unrepresentable ratio baseWidth=2, layerWidth=3 (cellSpan=2/3): rejected with CornerGeometry, allowed without.
        const string unrepresentableDeformed = """
            gridsize: [2, 1]
            brushes:
              0: null
              3: "stone"
            Layers:
              layer_0:
                gridsize: [3, 1]
                content: |
                  03:03:03
            CornerGeometry:
              layer_0:
                "0,0":
                  corners:
                    - [0, 0, 0]
                    - [1, 0, 0]
                    - [0, 0.8, 0]
                    - [1, 0.8, 0]
                    - [0, 0, 1]
                    - [1, 0, 1]
                    - [0, 0.8, 1]
                    - [1, 0.8, 1]
            """;

        const string unrepresentableUndeformed = """
            gridsize: [2, 1]
            brushes:
              0: null
              3: "stone"
            Layers:
              layer_0:
                gridsize: [3, 1]
                content: |
                  03:03:03
            """;

        var badModel = VoxelModelLoader.ParseYaml(unrepresentableDeformed);
        Assert.ThrowsExactly<FormatException>(() => VoxelModelLoader.BuildOctree(badModel, brushes));

        var legacyModel = VoxelModelLoader.ParseYaml(unrepresentableUndeformed);
        var legacyBuilt = VoxelModelLoader.BuildOctree(legacyModel, brushes);
        Assert.IsGreaterThan(0, legacyBuilt.FilledCellCount);
    }

    [TestMethod]
    public void VoxelGridComponent_TryRaycast_SlopedDeformedLeaf_ReportsOwningHitCell()
    {
        const string slopedYaml = """
            gridsize: [1, 1]
            brushes:
              0: null
              3: "stone"
            Layers:
              layer_0:
                gridsize: [1, 1]
                content: |
                  03
            CornerGeometry:
              layer_0:
                "0,0":
                  corners:
                    - [0, 0, 0]
                    - [1, 0, 0]
                    - [0, 0.5, 0]
                    - [1, 1, 0]
                    - [0, 0, 1]
                    - [1, 0, 1]
                    - [0, 0.5, 1]
                    - [1, 1, 1]
            """;

        var model = VoxelModelLoader.ParseYaml(slopedYaml);
        var built = VoxelModelLoader.BuildOctree(model, new BrushRegistry());
        var grid = VoxelGridComponent.CreateFromBuiltOctree(built, voxelScale: 1f, enforceConnectivity: false);

        // Model origin offset is (-0.5, 0, -0.5), so octree x=0.2 maps to world x=-0.3.
        bool hitSide = grid.TryRaycastLocal(
            Vector3.Zero,
            Vector3.Zero,
            new Vector3(-5f, 0.25f, 0f),
            Vector3.UnitX,
            20f,
            out var sideHit);

        Assert.IsTrue(hitSide);
        Assert.AreEqual(new VoxelGridCell(0, 0, 0), sideHit.HitCell);

        bool hitTop = grid.TryRaycastLocal(
            Vector3.Zero,
            Vector3.Zero,
            new Vector3(-0.3f, 5f, 0f),
            -Vector3.UnitY,
            20f,
            out var topHit);

        Assert.IsTrue(hitTop);
        Assert.AreEqual(new VoxelGridCell(0, 0, 0), topHit.HitCell);
    }

    [TestMethod]
    public void VoxelModelLoader_AllBundledPropModels_ParseBuildAndMeshAtExpectedHeights()
    {
        string? dir = AppContext.BaseDirectory;
        string? propsDir = null;
        while (!string.IsNullOrEmpty(dir))
        {
            string candidate = Path.Combine(dir, "package", "Assets", "Prefabs", "Props");
            if (Directory.Exists(candidate))
            {
                propsDir = candidate;
                break;
            }
            dir = Path.GetDirectoryName(dir);
        }

        Assert.IsNotNull(propsDir, "Could not locate package/Assets/Prefabs/Props from test base directory.");

        var expectedHeights = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
        {
            ["boulder.yml"] = 3f,
            ["mossy_boulder.yml"] = 3f,
            ["reed_clump.yml"] = 3f,
            ["shrub.yml"] = 3f,
            ["cactus.yml"] = 5f,
            ["dead_tree.yml"] = 5f,
            ["oak_tree.yml"] = 7f,
            ["pine_tree.yml"] = 8f,
        };

        var brushes = new BrushRegistry();
        var files = Directory.GetFiles(propsDir, "*.yml");
        Assert.HasCount(expectedHeights.Count, files);

        foreach (string file in files)
        {
            string name = Path.GetFileName(file);
            float expectedY = expectedHeights[name];
            var model = VoxelModelLoader.ParseYaml(File.ReadAllText(file));
            var built = VoxelModelLoader.BuildOctree(model, brushes);

            Assert.AreEqual(0f, built.ContentMin.Y, 1e-5f, $"{name} should start at Y=0.");
            Assert.AreEqual(expectedY, built.ContentMax.Y, 1e-5f, $"{name} height mismatch after cubic layer migration.");

            var mesh = OctreeChunkStreamer.BuildStandaloneSurface(built.World.Root, built.RootSize, null);
            Assert.IsGreaterThan(0, mesh.Stats.Triangles, $"{name} should mesh into triangles.");
        }
    }

    [TestMethod]
    public void VoxelModelLoader_CoarseCubicLayers_StampSingleLargeOctreeLeaves()
    {
        const string coarseCubicYaml = """
            gridsize: [16, 16]
            brushes:
              0: null
              3: "stone"
            Layers:
              layer_0:
                gridsize: [4, 4]
                content: |
                  03:00:00:00
                  00:00:00:00
                  00:00:00:00
                  00:00:00:00
              layer_1:
                gridsize: [8, 8]
                content: |
                  03:00:00:00:00:00:00:00
                  00:00:00:00:00:00:00:00
                  00:00:00:00:00:00:00:00
                  00:00:00:00:00:00:00:00
                  00:00:00:00:00:00:00:00
                  00:00:00:00:00:00:00:00
                  00:00:00:00:00:00:00:00
                  00:00:00:00:00:00:00:00
            CornerGeometry:
              layer_0:
                "0,0":
                  corners:
                    - [0, 0, 0]
                    - [1, 0, 0]
                    - [0, 0.5, 0]
                    - [1, 1, 0]
                    - [0, 0, 1]
                    - [1, 0, 1]
                    - [0, 1, 1]
                    - [1, 1, 1]
            """;

        var model = VoxelModelLoader.ParseYaml(coarseCubicYaml);
        var built = VoxelModelLoader.BuildOctree(model, new BrushRegistry());

        Assert.AreEqual(2, built.FilledCellCount, "4u cell + 2u cell should stamp 2 single octree leaves.");
        Assert.AreEqual(Vector3.Zero, built.ContentMin);
        Assert.AreEqual(new Vector3(4f, 6f, 4f), built.ContentMax);

        var contentRegistry = new WorldContentRegistry();
        contentRegistry.RegisterBlock(new BlockDefinition { Id = "stone" });
        var mesh = OctreeChunkStreamer.BuildStandaloneSurface(built.World.Root, built.RootSize, contentRegistry);
        Assert.IsGreaterThan(0, mesh.Stats.Triangles, "Coarse 4u and 2u cubic leaves should mesh cleanly.");
    }
}
