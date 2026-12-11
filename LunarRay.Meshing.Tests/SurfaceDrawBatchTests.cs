using System.Numerics;
using LunarRay.Core.Mesher;
using LunarRay.Core.Renderer;
using LunarRay.Core.World;

namespace LunarRay.Meshing.Tests;

[TestClass]
public sealed class SurfaceDrawBatchTests
{
    private static readonly SurfaceMaterial Glass = new("glass", null, null, null, OctreeFace.Top,
        SurfaceOpacity.Translucent, SurfaceFeather.None, false);

    [TestMethod]
    public void SplitsAtTheActualRaylibIndexLimitWithoutDroppingTriangles()
    {
        const int count = SurfaceDrawBatches.MaxVertices + 2;
        var vertices = Enumerable.Range(0, count)
            .Select(i => new SurfaceVertex(new Vector3(i, 0, 0), Vector3.UnitY, Vector2.Zero)).ToArray();
        var indices = Enumerable.Range(0, SurfaceDrawBatches.MaxVertices - 1)
            .Concat([0, SurfaceDrawBatches.MaxVertices - 1, 1, 0, SurfaceDrawBatches.MaxVertices, SurfaceDrawBatches.MaxVertices + 1])
            .ToArray();
        var batches = SurfaceDrawBatches.Convert(Mesh(new SurfaceSection(Glass, null, vertices, indices)));
        Assert.HasCount(2, batches);
        Assert.HasCount(SurfaceDrawBatches.MaxVertices, batches[0].Vertices);
        Assert.AreEqual(ushort.MaxValue, batches[0].Indices.Max());
        Assert.HasCount(3, batches[1].Vertices);
        CollectionAssert.AreEqual(indices, batches.SelectMany(b => b.Indices.Select(i => (int)b.Vertices[i].Position.X)).ToArray());
    }

    [TestMethod]
    public void TwoSidedInterfaceKeepsEachMaterialAndReversesTheBack()
    {
        SurfaceVertex[] vertices =
        [
            new(Vector3.Zero, Vector3.UnitY, Vector2.Zero),
            new(Vector3.UnitZ, Vector3.UnitY, Vector2.UnitY),
            new(Vector3.UnitX, Vector3.UnitY, Vector2.UnitX),
        ];
        var water = Glass with { BaseId = "water" };
        var batches = SurfaceDrawBatches.Convert(Mesh(new SurfaceSection(Glass, water, vertices, [0, 1, 2])));
        Assert.HasCount(2, batches);
        Assert.AreEqual(Glass, batches[0].Material);
        Assert.AreEqual(water, batches[1].Material);
        var back = batches[1].Indices.Select(index => batches[1].Vertices[index]).ToArray();
        CollectionAssert.AreEqual(new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitZ }, back.Select(v => v.Position).ToArray());
        Assert.IsTrue(back.All(v => v.Normal == -Vector3.UnitY));
    }

    [TestMethod]
    public void BadIndicesAreRejectedBeforeTheyReachTheUploader()
    {
        Assert.ThrowsExactly<ArgumentException>(() =>
            SurfaceDrawBatches.Convert(Mesh(new SurfaceSection(Glass, null, [], [0, 1, 2]))));
    }

    [TestMethod]
    public void FailedReplacementReleasesOnlyItsPartialUpload()
    {
        var token = new SurfaceDrawBatch(Glass, [], []);
        var live = new Resource();
        using var previous = SurfaceUpload<Resource>.Create([token], _ => live);
        var staged = new Resource();
        int calls = 0;
        Assert.ThrowsExactly<InvalidOperationException>(() => SurfaceUpload<Resource>.Create([token, token],
            _ => calls++ == 0 ? staged : throw new InvalidOperationException("Upload failed.")));
        Assert.AreEqual(1, staged.Disposals);
        Assert.AreEqual(0, live.Disposals);
        Assert.AreSame(live, previous.Batches.Single());
    }

    [TestMethod]
    public void GraphicsThreadGuardRunsBeforeCallingRaylib()
    {
        var token = new SurfaceDrawBatch(Glass, [], []);
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            RaylibSurfaceBatch.Upload(token, Environment.CurrentManagedThreadId + 1));
    }

    [TestMethod]
    public void AtlasPackingKeepsTileIdentityAndSeparatesPasses()
    {
        SurfaceVertex[] vertices =
        [
            new(Vector3.Zero, Vector3.UnitY, Vector2.Zero),
            new(Vector3.UnitZ, Vector3.UnitY, Vector2.UnitY),
            new(Vector3.UnitX, Vector3.UnitY, Vector2.UnitX),
        ];
        var grass = Glass with { BaseId = "grass", Opacity = SurfaceOpacity.Opaque };
        var rock = grass with { BaseId = "rock" };
        var leaves = grass with { BaseId = "leaves", Opacity = SurfaceOpacity.Cutout };
        var inputs = new[] { grass, rock, leaves, Glass }
            .Select(material => new SurfaceDrawBatch(material, vertices, [0, 1, 2])).ToArray();
        var packed = SurfaceDrawBatches.PackAtlas(inputs, material => new SurfaceAtlasPlacement(0,
            material.BaseId == "rock" ? 61 : 17, Raylib_cs.Color.White));

        Assert.HasCount(4, packed);
        var opaque = packed.Where(batch => batch.Material.Opacity == SurfaceOpacity.Opaque).ToArray();
        Assert.HasCount(2, opaque);
        CollectionAssert.AreEquivalent(new[] { 17, 61 }, opaque.Select(batch => batch.PrimaryTile).ToArray());
        Assert.AreEqual(17, opaque.Single(batch => batch.Material.BaseId == "grass").PrimaryTile);
        Assert.AreEqual(61, opaque.Single(batch => batch.Material.BaseId == "rock").PrimaryTile);
        foreach (var batch in opaque)
            CollectionAssert.AreEqual(new ushort[] { 0, 1, 2 }, batch.Indices);
        Assert.AreEqual(0, packed.Single(batch => batch.Material.Opacity == SurfaceOpacity.Cutout).AtlasPage);
        Assert.AreEqual(-1, packed.Single(batch => batch.Material.Opacity == SurfaceOpacity.Translucent).AtlasPage);
    }

    private sealed class Resource : IDisposable
    {
        public int Disposals { get; private set; }
        public void Dispose() => Disposals++;
    }

    private static SurfaceMesh Mesh(SurfaceSection section) => new([section], [], [], [], [], default);
}
