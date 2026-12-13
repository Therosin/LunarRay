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

        var brushes = new BrushRegistry();
        var model = VoxelModelLoader.ParseYaml(representableYaml);
        var built = VoxelModelLoader.BuildOctree(model, brushes);

        // Navigate root (size 4) -> octant 0 ([0..2]^3) -> child 1 (x:[1..2], y:[0..1], z:[0..1]).
        var x1Node = built.World.Root.GetChildOrThrow(0).GetChildOrThrow(1);
        Assert.IsTrue(x1Node.IsInternal, "subFactor=2 should subdivide x=[1..2] into 0.5-unit leaves.");

        // Child 2 = x:[1.0..1.5], y:[0.5..1.0], z:[0..0.5] belongs solely to cell (0,0) (top Y=1.2 => dispY=(1.2-1.0)/0.5=0.4).
        var leftHalfLeaf = x1Node.GetChildOrThrow(2);
        Assert.AreEqual(OctreeNodeKind.Solid, leftHalfLeaf.Kind);
        Assert.AreEqual(0.4f, leftHalfLeaf.GetCornerDisplacement(OctreeCorner.TopLeftFront).Y, 1e-5f);

        // Child 3 = x:[1.5..2.0], y:[0.5..1.0], z:[0..0.5] belongs solely to cell (1,0) (top Y=1.3 => dispY=(1.3-1.0)/0.5=0.6).
        var rightHalfLeaf = x1Node.GetChildOrThrow(3);
        Assert.AreEqual(OctreeNodeKind.Solid, rightHalfLeaf.Kind);
        Assert.AreEqual(0.6f, rightHalfLeaf.GetCornerDisplacement(OctreeCorner.TopLeftFront).Y, 1e-5f);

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
                    - [0, 1.2, 0]
                    - [1, 1.2, 0]
                    - [0, 0, 1]
                    - [1, 0, 1]
                    - [0, 1.2, 1]
                    - [1, 1.2, 1]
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
    public void VoxelGridComponent_TryRaycast_ProtrudingDeformedLeaf_ReportsOwningHitCell()
    {
        const string protrudingYaml = """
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
                    - [0, 1.5, 0]
                    - [1, 1, 0]
                    - [0, 0, 1]
                    - [1, 0, 1]
                    - [0, 1.5, 1]
                    - [1, 1, 1]
            """;

        var model = VoxelModelLoader.ParseYaml(protrudingYaml);
        var built = VoxelModelLoader.BuildOctree(model, new BrushRegistry());
        var grid = VoxelGridComponent.CreateFromBuiltOctree(built, voxelScale: 1f, enforceConnectivity: false);

        // Model origin offset is (-0.5, 0, -0.5), so octree x=0.1 maps to world x=-0.4.
        // Ray hitting the protruding wedge horizontally at Y=1.25 must resolve to owning cell (0, 0, 0).
        bool hitSide = grid.TryRaycastLocal(
            Vector3.Zero,
            0f,
            new Vector3(-5f, 1.25f, 0f),
            Vector3.UnitX,
            20f,
            out var sideHit);

        Assert.IsTrue(hitSide);
        Assert.AreEqual(new VoxelGridCell(0, 0, 0), sideHit.HitCell);

        // Ray hitting the sloped top at world x=-0.4 (octree u=0.1 => Y=1.45) must also resolve to (0, 0, 0).
        bool hitTop = grid.TryRaycastLocal(
            Vector3.Zero,
            0f,
            new Vector3(-0.4f, 5f, 0f),
            -Vector3.UnitY,
            20f,
            out var topHit);

        Assert.IsTrue(hitTop);
        Assert.AreEqual(new VoxelGridCell(0, 0, 0), topHit.HitCell);
    }
}
