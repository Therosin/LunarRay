using System.Numerics;
using LunarRay.Core.Materials;
using LunarRay.Core.Mesher;
using LunarRay.Core.Persistence;
using LunarRay.Core.World;
using LunarRay.Core.World.Streaming;

namespace LunarRay.Meshing.Tests;

[TestClass]
public sealed class AdaptiveSurfaceTests
{
    private static readonly Content Materials = new();

    [TestMethod]
    public void CoarseCubeAndRefinedSlabUseTwelveTriangles()
    {
        var cube = Solid();
        Assert.AreEqual(12, Build(cube).Stats.Triangles);
        var slab = new EditableOctreeNode(OctreeCellState.Empty);
        slab.Subdivide();
        foreach (int i in new[] { 0, 1, 4, 5 })
        {
            var node = slab.GetChildOrThrow((byte)i);
            node.ForceLeafState(OctreeCellState.Solid);
            node.SetLayeredState("stone", coverId: "grass");
            node.Subdivide();
        }
        var result = Build(slab);
        Assert.AreEqual(12, result.Stats.Triangles);
        Assert.AreEqual(1f, Area(result, OctreeFace.Top), 0.00001f);
        Assert.HasCount(1, result.Foliage);
    }

    [TestMethod]
    public void RefinedPlanarSlopeMergesAndKeepsItsHeight()
    {
        var root = Solid();
        root.AddCornerDisplacement(OctreeCorner.TopRightFront, new Vector3(0, -0.5f, 0));
        root.AddCornerDisplacement(OctreeCorner.TopRightBack, new Vector3(0, -0.5f, 0));
        root.Subdivide();
        var surface = Build(root).Sections.Single(s => s.Material.Face == OctreeFace.Top);
        Assert.HasCount(6, surface.Indices);
        foreach (var vertex in surface.Vertices)
            Assert.AreEqual(1 - vertex.Position.X / 2, vertex.Position.Y, 0.00001f);
    }

    [TestMethod]
    public void NeighborClipsOnlyCoveredPartOfCoarseFace()
    {
        var next = new EditableOctreeNode(OctreeCellState.Empty);
        next.Subdivide();
        next.GetChildOrThrow(0).ForceLeafState(OctreeCellState.Solid);
        next.GetChildOrThrow(0).SetLayeredState("stone");
        var neighbor = new SurfaceOctree(next, new MeshRegion(Vector3.UnitX, 1), Materials);
        var first = new SurfaceOctree(Solid(), new MeshRegion(Vector3.Zero, 1), Materials);
        var a = AdaptiveSurfaceMesher.Build(first, Materials, [new MeshNeighbor(neighbor.Region, neighbor)]);
        var b = AdaptiveSurfaceMesher.Build(neighbor, Materials, [new MeshNeighbor(first.Region, first)]);
        Assert.AreEqual(0.75f, Area(a, OctreeFace.Right), 0.00001f);
        Assert.AreEqual(0, Area(b, OctreeFace.Left), 0.00001f);
    }

    [TestMethod]
    public void SubdivisionAndCollapsePreserveSharedCorners()
    {
        var node = Solid();
        node.AddFaceOffset(OctreeFace.Top, -0.25f);
        node.AddFaceOffset(OctreeFace.Front, 0.125f);
        var before = OctreeCellGeometry.Face(node, Vector3.Zero, 1, OctreeFace.Left);
        node.Subdivide();
        var lower = OctreeCellGeometry.Face(node.GetChildOrThrow(0), Vector3.Zero, 0.5f, OctreeFace.Left);
        Assert.AreEqual(before.Point(0.5f, 0.5f), lower.C);
        Assert.IsTrue(node.TryMergeUniformChildren());
        Assert.AreEqual(before, OctreeCellGeometry.Face(node, Vector3.Zero, 1, OctreeFace.Left));
    }

    [TestMethod]
    public void BuriedResourceDoesNotChangeSurfaceOrScaleExtractionWork()
    {
        var root = Solid();
        root.Subdivide();
        var branch = root.GetChildOrThrow(0);
        branch.Subdivide();
        var buried = branch.GetChildOrThrow(7);
        int shallow = Build(root).Stats.VisitedBranches;
        for (int i = 0; i < 5; i++)
        {
            buried.Subdivide();
            buried.GetChildOrThrow(0).SetLayeredState("stone", resourceId: "copper");
            buried = buried.GetChildOrThrow(7);
        }
        var result = Build(root);
        Assert.AreEqual(12, result.Stats.Triangles);
        Assert.IsFalse(result.Sections.Any(s => s.Material.ResourceId is not null));
        Assert.AreEqual(shallow, result.Stats.VisitedBranches);
    }

    [TestMethod]
    public void BuriedCavityContributesItsSixInnerFaces()
    {
        var root = Solid();
        root.Subdivide();
        var branch = root.GetChildOrThrow(0);
        branch.Subdivide();
        branch.GetChildOrThrow(7).ForceLeafState(OctreeCellState.Empty);
        var result = Build(root);
        Assert.AreEqual(24, result.Stats.Triangles);
        Assert.AreEqual(1.0625f, Area(result, OctreeFace.Top), 0.00001f);
    }

    [TestMethod]
    public void MixedOccupancyMatchesDenseAdjacencyOracle()
    {
        var random = new Random(422);
        const int side = 8;
        for (int sample = 0; sample < 12; sample++)
        {
            var cells = new bool[side, side, side];
            for (int x = 0; x < side; x++)
            for (int y = 0; y < side; y++)
            for (int z = 0; z < side; z++)
                cells[x, y, z] = random.NextDouble() < 0.67;
            var root = Make(0, 0, 0, side);
            var mesh = Build(root);
            (int X, int Y, int Z)[] directions = [(0, 1, 0), (0, -1, 0), (-1, 0, 0), (1, 0, 0), (0, 0, -1), (0, 0, 1)];
            for (int f = 0; f < directions.Length; f++)
            {
                var (dx, dy, dz) = directions[f];
                int exposed = 0;
                for (int x = 0; x < side; x++)
                for (int y = 0; y < side; y++)
                for (int z = 0; z < side; z++)
                    if (Occupied(x, y, z) && !Occupied(x + dx, y + dy, z + dz))
                        exposed++;
                Assert.AreEqual(exposed / 64f, Area(mesh, (OctreeFace)f), 0.00001f, $"Sample {sample}, face {f}");
            }

            bool Occupied(int x, int y, int z) => (uint)x < side && (uint)y < side && (uint)z < side && cells[x, y, z];
            EditableOctreeNode Make(int x, int y, int z, int size)
            {
                var node = new EditableOctreeNode(OctreeCellState.Empty);
                Fill(node, x, y, z, size);
                return node;
            }
            void Fill(EditableOctreeNode node, int x, int y, int z, int size)
            {
                if (size == 1)
                {
                    if (cells[x, y, z])
                    {
                        node.ForceLeafState(OctreeCellState.Solid);
                        node.SetLayeredState("stone");
                    }
                    return;
                }
                node.Subdivide();
                int half = size / 2;
                for (int i = 0; i < 8; i++)
                    Fill(node.GetChildOrThrow((byte)i), x + (i & 1) * half, y + ((i >> 1) & 1) * half,
                        z + ((i >> 2) & 1) * half, half);
                node.TryMergeUniformChildren();
            }
        }
    }

    [TestMethod]
    public void FluidHasRecessedTopAndNoBottomSheet()
    {
        var water = Solid("water");
        var result = Build(water);
        Assert.IsFalse(result.Sections.Any(section => section.Material.Face == OctreeFace.Bottom));
        var top = result.Sections.Single(section => section.Material.Face == OctreeFace.Top);
        Assert.AreEqual(SurfaceOpacity.Translucent, top.Material.Opacity);
        Assert.IsTrue(top.Vertices.All(vertex => MathF.Abs(vertex.Position.Y - 0.88f) < 0.00001f));
    }

    [TestMethod]
    public void SourceAndFlowingCornersMeetAcrossChunkBoundary()
    {
        var source = Solid("water");
        var flowing = Solid("water");
        flowing.SetFluidLevel(2);
        var left = new SurfaceOctree(source, new MeshRegion(Vector3.Zero, 1), Materials);
        var right = new SurfaceOctree(flowing, new MeshRegion(Vector3.UnitX, 1), Materials);
        var first = AdaptiveSurfaceMesher.Build(left, Materials, [new MeshNeighbor(right.Region, right)]);
        var second = AdaptiveSurfaceMesher.Build(right, Materials, [new MeshNeighbor(left.Region, left)]);
        Assert.AreEqual(0, Area(first, OctreeFace.Right), 0.00001f);
        Assert.AreEqual(0, Area(second, OctreeFace.Left), 0.00001f);
        var seam = second.Sections.Single(s => s.Material.Face == OctreeFace.Top).Vertices.Where(v => v.Position.X == 0).ToArray();
        Assert.IsNotEmpty(seam);
        Assert.IsTrue(seam.All(v => MathF.Abs(v.Position.Y - 0.88f) < 0.00001f));
    }

    [TestMethod]
    public void WaterloggedSlopeProducesOnlyUncoveredWater()
    {
        var slope = Solid();
        slope.SetSubmergedFluidId("water");
        slope.AddCornerDisplacement(OctreeCorner.TopRightFront, new Vector3(0, -0.6f, 0));
        slope.AddCornerDisplacement(OctreeCorner.TopRightBack, new Vector3(0, -0.6f, 0));
        var fluid = Build(slope).Sections.Single(s => s.Material.BaseId == "water" && s.Material.Face == OctreeFace.Top);
        Assert.IsTrue(fluid.Vertices.All(v => v.Position.X >= 0.19999f));
        Assert.IsTrue(fluid.Vertices.Any(v => MathF.Abs(v.Position.X - 0.2f) < 0.00001f));
    }

    [TestMethod]
    public void SavedFaceOffsetsAndPickingShareTheMeshGeometry()
    {
        var world = new EditableOctreeWorld(OctreeCellState.Solid);
        world.Root.SetLayeredState("stone");
        world.Root.AddFaceOffset(OctreeFace.Top, 0.25f);
        world.Root.AddFaceOffset(OctreeFace.Right, 0.25f);
        world.Root.Subdivide();
        var restored = OctreeBinaryCodec.Deserialize(OctreeBinaryCodec.Serialize(world));
        var mesh = Build(restored.Root);
        Assert.AreEqual(1.25f, mesh.Sections.SelectMany(s => s.Vertices).Max(v => v.Position.Y), 0.00001f);
        Assert.IsTrue(OctreeRaycaster.TryRaycastOctree(restored.Root, new OctreeChunkCoord(0, 0, 0), Vector3.Zero, 1,
            new Vector3(1.1f, 2, 0.4f), -Vector3.UnitY, 4, out var hit));
        Assert.AreEqual(OctreeFace.Top, hit.Face);
        Assert.AreEqual(1.25f, hit.HitPoint.Y, 0.00001f);
    }

    [TestMethod]
    public void TwistedTopStaysWithinTheSurfaceError()
    {
        var node = Solid();
        node.AddCornerDisplacement(OctreeCorner.TopRightBack, new Vector3(0, -0.3f, 0));
        var patch = OctreeCellGeometry.Face(node, Vector3.Zero, 1, OctreeFace.Top);
        var section = Build(node).Sections.Single(s => s.Material.Face == OctreeFace.Top);
        for (int i = 0; i < section.Indices.Count; i += 3)
        {
            var a = section.Vertices[section.Indices[i]].Position;
            var b = section.Vertices[section.Indices[i + 1]].Position;
            var c = section.Vertices[section.Indices[i + 2]].Position;
            var point = (a + b + c) / 3;
            Assert.IsLessThanOrEqualTo(OctreeCellGeometry.SurfaceTolerance(1f),
                MathF.Abs(patch.Point(point.Z, point.X).Y - point.Y));
            Assert.IsGreaterThan(0, Vector3.Cross(b - a, c - a).Y);
        }
    }

    [TestMethod]
    public void SteepVerticalSaddleCanOccludeAnAdjacentSurface()
    {
        var side = Solid();
        side.AddCornerDisplacement(OctreeCorner.TopLeftFront, -Vector3.UnitY);
        side.AddCornerDisplacement(OctreeCorner.TopRightBack, -Vector3.UnitY);
        var adjacent = new SurfaceOctree(side, new MeshRegion(Vector3.UnitX, 1), Materials);
        var solid = new SurfaceOctree(Solid(), new MeshRegion(Vector3.Zero, 1), Materials);
        var clipped = AdaptiveSurfaceMesher.Build(solid, Materials, [new MeshNeighbor(adjacent.Region, adjacent)]);
        Assert.AreEqual(0.5f, Area(clipped, OctreeFace.Right), 0.00001f);
    }

    [TestMethod]
    public void LocalSnapshotRefreshKeepsOldReadsAndExposesTheChangedMaterial()
    {
        var node = Solid();
        node.Subdivide();
        var snapshot = new SurfaceOctree(node, new MeshRegion(Vector3.Zero, 1), Materials);
        node.GetChildOrThrow(2).SetLayeredState("stone", resourceId: "copper");
        var updated = snapshot.Refresh(node, Materials, [new OctreeNodePath([2])]);
        Assert.AreSame(snapshot.Root.Children![0], updated.Root.Children![0]);
        Assert.IsFalse(AdaptiveSurfaceMesher.Build(snapshot, Materials).Sections.Any(s => s.Material.ResourceId is not null));
        var mesh = AdaptiveSurfaceMesher.Build(updated, Materials);
        var ore = mesh.Sections.Single(s => s.Material.Face == OctreeFace.Top && s.Material.ResourceId == "copper");
        Assert.AreEqual(SurfaceFeather.None, ore.Material.Feather);
        Assert.IsFalse(mesh.FeatherBoundaries.Any(f => f.First.ResourceId is not null || f.Second.ResourceId is not null));
        Assert.AreEqual(1, Area(mesh, OctreeFace.Top), 0.00001f);
    }

    [TestMethod]
    public void FoliageContourExcludesInternalHole()
    {
        var lower = Solid();
        lower.SetLayeredState("stone", coverId: "grass");
        var cap = new SurfaceOctree(Solid(), new MeshRegion(new Vector3(0.25f, 1, 0.25f), 0.5f), Materials);
        var source = new SurfaceOctree(lower, new MeshRegion(Vector3.Zero, 1), Materials);
        var mesh = AdaptiveSurfaceMesher.Build(source, Materials, [new MeshNeighbor(cap.Region, cap)]);
        Assert.AreEqual(0.75f, Area(mesh, OctreeFace.Top), 0.00001f);
        Assert.HasCount(1, mesh.Foliage);
        Assert.HasCount(2, mesh.Foliage[0].WorldContours);
    }

    [TestMethod]
    public void UnknownNeighborIsExplicitlyProvisional()
    {
        var region = new MeshRegion(Vector3.UnitX, 1);
        var source = new SurfaceOctree(Solid(), new MeshRegion(Vector3.Zero, 1), Materials);
        var mesh = AdaptiveSurfaceMesher.Build(source, Materials, [new MeshNeighbor(region, null)]);
        Assert.AreEqual(12, mesh.Stats.Triangles);
        Assert.AreEqual(region, mesh.UnresolvedNeighbors.Single());
    }

    [TestMethod]
    public void DifferentResolutionChunksUseTheSameTopSeamVertices()
    {
        var finer = Solid();
        finer.Subdivide();
        finer.GetChildOrThrow(2).SetLayeredState("sand");
        var a = new SurfaceOctree(Solid(), new MeshRegion(Vector3.Zero, 1), Materials);
        var b = new SurfaceOctree(finer, new MeshRegion(Vector3.UnitX, 1), Materials);
        var right = AdaptiveSurfaceMesher.Build(b, Materials, [new MeshNeighbor(a.Region, a)]);
        var left = AdaptiveSurfaceMesher.Build(a, Materials, [new MeshNeighbor(b.Region, b)]);
        CollectionAssert.AreEqual(new[] { 0f, 0.5f, 1f }, Seam(left, 1));
        CollectionAssert.AreEqual(Seam(left, 1), Seam(right, 0));

        static float[] Seam(SurfaceMesh mesh, float x) => mesh.Sections.Where(s => s.Material.Face == OctreeFace.Top)
            .SelectMany(s => s.Vertices).Where(v => v.Position.X == x).Select(v => v.Position.Z).Distinct().Order().ToArray();
    }

    [TestMethod]
    public void GeneratedGrassUsesDirtAsCompositorBaseAcrossSaveAndReload()
    {
        var world = CreateLegacyGrass();
        var loaded = OctreeBinaryCodec.Deserialize(OctreeBinaryCodec.Serialize(world));
        Assert.AreEqual("grass", loaded.Root.GetFaceMaterial(OctreeFace.Top));
        Assert.AreEqual(("dirt", "copper", "grass", "wet", OctreeFace.Top), ReadTopKey(loaded.Root));
    }

    [TestMethod]
    public void PaintedFacesKeepTheirOverrideEvenWhenAllSixMatch()
    {
        var world = CreateLegacyGrass();
        foreach (var face in Enum.GetValues<OctreeFace>())
            Assert.IsTrue(world.Execute(new SetFaceMaterialCommand(OctreeNodePath.Root, face, "stone")).Success);

        var loaded = OctreeBinaryCodec.Deserialize(OctreeBinaryCodec.Serialize(world));
        Assert.AreEqual(world.ComputeDeterministicStateHash(), loaded.ComputeDeterministicStateHash());
        Assert.AreEqual(("stone", "copper", "grass", "wet", OctreeFace.Top), ReadTopKey(loaded.Root));
        Assert.IsTrue(loaded.Execute(new SetFaceMaterialCommand(OctreeNodePath.Root, OctreeFace.Top, null)).Success);
        Assert.AreEqual(("dirt", "copper", "grass", "wet", OctreeFace.Top), ReadTopKey(loaded.Root));
    }

    [TestMethod]
    public void UntaggedLegacyPaintOnOneFaceIsPreserved()
    {
        var world = CreateLegacyGrass();
        world.Root.SetStoredFaceMaterial(OctreeFace.Top, "sand");
        Assert.AreEqual(("sand", "copper", "grass", "wet", OctreeFace.Top), ReadTopKey(world.Root));
        var side = Build(world.Root).Sections.Single(section => section.Material.Face == OctreeFace.Left);
        Assert.AreEqual("dirt", side.Material.BaseId);
    }

    [TestMethod]
    public void FaceOnlyLegacyVoxelWithoutBlockStillUsesItsFaceMaterial()
    {
        var root = new EditableOctreeNode(OctreeCellState.Solid);
        root.SetStoredFaceMaterial(OctreeFace.Top, "wood");
        Assert.AreEqual(("wood", "", "", "", OctreeFace.Top), ReadTopKey(root));
    }

    private static EditableOctreeWorld CreateLegacyGrass()
    {
        var world = new EditableOctreeWorld(OctreeCellState.Solid);
        world.Root.SetLayeredState("dirt", "copper", "grass", "wet");
        foreach (var face in Enum.GetValues<OctreeFace>())
            world.Root.SetStoredFaceMaterial(face, "grass");
        return world;
    }

    private static (string Base, string Resource, string Cover, string Effect, OctreeFace Face) ReadTopKey(EditableOctreeNode root)
    {
        var top = Build(root).Sections.Single(section => section.Material.Face == OctreeFace.Top);
        Assert.IsTrue(LayeredMaterialKey.TryParse(LayeredMaterialKey.Compose(top.Material),
            out var block, out var resource, out var cover, out var effect, out var face));
        return (block, resource, cover, effect, face);
    }

    private static EditableOctreeNode Solid(string id = "stone")
    {
        var node = new EditableOctreeNode(OctreeCellState.Solid);
        node.SetLayeredState(id);
        return node;
    }

    private static SurfaceMesh Build(EditableOctreeNode root) =>
        AdaptiveSurfaceMesher.Build(new SurfaceOctree(root, new MeshRegion(Vector3.Zero, 1), Materials), Materials);

    private static float Area(SurfaceMesh result, OctreeFace face) =>
        result.Sections.Where(s => s.Material.Face == face).Sum(section =>
        {
            float area = 0;
            for (int i = 0; i < section.Indices.Count; i += 3)
            {
                var a = section.Vertices[section.Indices[i]].Position;
                var b = section.Vertices[section.Indices[i + 1]].Position;
                var c = section.Vertices[section.Indices[i + 2]].Position;
                area += Vector3.Cross(b - a, c - a).Length() * 0.5f;
            }
            return area;
        });

    private sealed class Content : ISurfaceContent
    {
        public BlockSurface Block(string? id) => id == "water"
            ? new BlockSurface(SurfaceOpacity.Translucent, true) : new BlockSurface(SurfaceOpacity.Opaque, false);
        public SurfaceFeather Feather(string? block, string? resource, string? cover) =>
            resource is null ? SurfaceFeather.Short : SurfaceFeather.None;
        public bool AllowsBiomeBlend(string? block, string? resource, string? cover) => false;
        public float FoliageDensity(string? cover) => cover == "grass" ? 1 : 0;
    }
}
