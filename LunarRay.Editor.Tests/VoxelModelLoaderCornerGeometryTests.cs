using System.Numerics;
using LunarRay.Core.Renderer;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class VoxelModelLoaderCornerGeometryTests
{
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
        // 1x1 cell with AssetStudio top corner index 2 ([0,1,0] -> [0,1.5,0]) and bottom corner index 0 ([0,0,0] -> [-0.25,0,0])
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
                    - [-0.25, 0, 0]
                    - [1, 0, 0]
                    - [0, 1.5, 0]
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
        Assert.AreEqual(0.5f, topLeftFrontDisp.Y, 1e-5f);
        Assert.AreEqual(0f, topLeftFrontDisp.Z, 1e-5f);

        // AssetStudio corner 0 (x=0, y=0, z=0) -> OctreeCorner.BottomLeftFront (2)
        var bottomLeftFrontDisp = leaf.GetCornerDisplacement(OctreeCorner.BottomLeftFront);
        Assert.AreEqual(-0.25f, bottomLeftFrontDisp.X, 1e-5f);
        Assert.AreEqual(0f, bottomLeftFrontDisp.Y, 1e-5f);
        Assert.AreEqual(0f, bottomLeftFrontDisp.Z, 1e-5f);

        Assert.AreEqual(-0.25f, built.ContentMin.X, 1e-5f);
        Assert.AreEqual(0f, built.ContentMin.Y, 1e-5f);
        Assert.AreEqual(0f, built.ContentMin.Z, 1e-5f);
        Assert.AreEqual(1f, built.ContentMax.X, 1e-5f);
        Assert.AreEqual(1.5f, built.ContentMax.Y, 1e-5f);
        Assert.AreEqual(1f, built.ContentMax.Z, 1e-5f);

        var contentRegistry = new WorldContentRegistry();
        contentRegistry.RegisterBlock(new BlockDefinition { Id = "stone" });
        var mesh = OctreeChunkStreamer.BuildStandaloneSurface(built.World.Root, built.RootSize, contentRegistry);
        Assert.IsGreaterThan(0, mesh.Stats.Triangles, "Deformed 1x1 cell should mesh into triangles.");
    }

    [TestMethod]
    public void VoxelModelLoader_CornerGeometryOnSubdividedLayer_TrilinearlySlicesAndMeshesCleanly()
    {
        // Base 1x1, layer 2x2 (subFactor=2): each cell is 0.5 x 1.0 x 0.5 stacked vertically as 2 sub-voxels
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
        Assert.AreEqual(2, built.FilledCellCount);

        var contentRegistry = new WorldContentRegistry();
        contentRegistry.RegisterBlock(new BlockDefinition { Id = "stone" });
        var mesh = OctreeChunkStreamer.BuildStandaloneSurface(built.World.Root, built.RootSize, contentRegistry);
        Assert.IsGreaterThan(0, mesh.Stats.Triangles, "Subdivided deformed layer should mesh cleanly without fold errors.");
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
}
