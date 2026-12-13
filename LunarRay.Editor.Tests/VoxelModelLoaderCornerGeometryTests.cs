using System.Numerics;
using LunarRay.Core.Entities;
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

    [TestMethod]
    public void VoxelGridComponent_CreateFromBuiltOctree_PreservesDeformedBounds()
    {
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
        var built = VoxelModelLoader.BuildOctree(model, new BrushRegistry());
        var grid = VoxelGridComponent.CreateFromBuiltOctree(built, voxelScale: 1f, enforceConnectivity: false);

        Assert.AreEqual(-0.25f, grid.ContentMinVoxel.X, 1e-5f);
        Assert.AreEqual(0f, grid.ContentMinVoxel.Y, 1e-5f);
        Assert.AreEqual(0f, grid.ContentMinVoxel.Z, 1e-5f);
        Assert.AreEqual(1f, grid.ContentMaxVoxel.X, 1e-5f);
        Assert.AreEqual(1.5f, grid.ContentMaxVoxel.Y, 1e-5f);
        Assert.AreEqual(1f, grid.ContentMaxVoxel.Z, 1e-5f);

        var (localSize, _) = grid.ComputeEntityLocalBounds();
        Assert.AreEqual(1.25f, localSize.X, 1e-5f);
        Assert.AreEqual(1.5f, localSize.Y, 1e-5f);
        Assert.AreEqual(1f, localSize.Z, 1e-5f);
    }

    [TestMethod]
    public void VoxelModelLoader_InvalidOrOversizedCornerGeometry_ThrowsFormatException()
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
                    - [0, 0, 0]
                    - [1, 0, 0]
                    - [0, -0.5, 0]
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
                    - [1.5, 1, 0.5]
                    - [1, 1, 0]
                    - [0, 0, 1]
                    - [1, 0, 1]
                    - [0, 1, 1]
                    - [1, 1, 1]
            """;

        const string oversizedCoordinate = """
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
                    - [1000001, 0, 0]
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

        Assert.ThrowsExactly<FormatException>(() => VoxelModelLoader.ParseYaml(oversizedCoordinate));
    }

    [TestMethod]
    public void VoxelModelLoader_NonPowerOfTwoCoarseLayer_DoesNotDoubleAccumulateSharedLeaf()
    {
        // baseWidth=3, layerWidth=2 => cellSpanX=1.5, step=1.
        // Cell (0,0) spans [0..1.5] and cell (1,0) spans [1.5..3.0], so both stamp leaf X=[1..2].
        const string sharedLeafYaml = """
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
                    - [0, 1.2, 0]
                    - [1, 1.2, 0]
                    - [0, 0, 1]
                    - [1, 0, 1]
                    - [0, 1.2, 1]
                    - [1, 1.2, 1]
                "1,0":
                  corners:
                    - [0, 0, 0]
                    - [1, 0, 0]
                    - [0, 1.3, 0]
                    - [1, 1.3, 0]
                    - [0, 0, 1]
                    - [1, 0, 1]
                    - [0, 1.3, 1]
                    - [1, 1.3, 1]
            """;

        var model = VoxelModelLoader.ParseYaml(sharedLeafYaml);
        var built = VoxelModelLoader.BuildOctree(model, new BrushRegistry());

        // Navigate root (size 4) -> child 0 (x:[0..2], y:[0..2], z:[0..2]) -> child 1 (x:[1..2], y:[0..1], z:[0..1]).
        var octant0 = built.World.Root.GetChildOrThrow(0);
        var sharedLeaf = octant0.GetChildOrThrow(1);
        Assert.AreEqual(OctreeNodeKind.Solid, sharedLeaf.Kind);
        // Should reflect cell (1,0)'s top Y=1.3 (displacement +0.3), NOT 0.2 + 0.3 = 0.5.
        Assert.AreEqual(0.3f, sharedLeaf.GetCornerDisplacement(OctreeCorner.TopLeftFront).Y, 1e-5f);
    }
}
