using System.Numerics;
using LunarRay.Core.Mesher;
using LunarRay.Core.Renderer;
using LunarRay.Core.World;
using LunarRay.Core.World.Streaming;

namespace LunarRay.Meshing.Tests;

[TestClass]
public sealed class TerrainRenderWorkTests
{
    [TestMethod]
    public async Task DiscardsCompletedWorkAfterAnEditBeforeUploading()
    {
        var uploads = new List<Resource>();
        using var renderer = Work(uploads);
        var chunk = Chunk(0);
        Tick(renderer, [chunk]);
        await renderer.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        chunk.World.Root.ForceLeafState(OctreeCellState.Empty);
        chunk = chunk with { Revision = 1 };
        Tick(renderer, [chunk]);
        Assert.IsEmpty(uploads);
        await renderer.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Tick(renderer, [chunk]);
        Assert.AreEqual(0, uploads.Single().Triangles);
        Tick(renderer, [chunk]);
        Assert.AreEqual(1, uploads.Count);
    }

    [TestMethod]
    public async Task NeighborArrivalAndDepartureReplaceTheChunkWithoutAnEmptyFrame()
    {
        var uploads = new List<Resource>();
        using var renderer = Work(uploads);
        var first = Chunk(0);
        var neighbor = Chunk(1);
        Tick(renderer, [first]);
        await renderer.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Tick(renderer, [first]);
        var provisional = renderer.Drawables.Single().Graphics;
        Assert.AreEqual(12, provisional.Triangles);

        Tick(renderer, [first, neighbor]);
        Assert.AreSame(provisional, renderer.Drawables.Single().Graphics);
        await Settle(renderer, [first, neighbor]);
        var joined = renderer.Drawables.Single().Graphics;
        Assert.AreEqual(10, joined.Triangles);
        Assert.IsTrue(provisional.Disposed);

        Tick(renderer, [first]);
        Assert.AreSame(joined, renderer.Drawables.Single().Graphics);
        await Settle(renderer, [first]);
        Assert.AreEqual(12, renderer.Drawables.Single().Graphics.Triangles);
        Assert.IsTrue(joined.Disposed);
    }

    [TestMethod]
    public async Task CoalescesNeighborTriggeredRebuilds()
    {
        var uploads = new List<Resource>();
        using var renderer = Work(uploads);
        var first = Chunk(0);
        var neighbor = Chunk(1);
        Tick(renderer, [first]);
        await renderer.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Tick(renderer, [first]);
        Assert.AreEqual(1, uploads.Count);

        Tick(renderer, [first, neighbor]);
        Assert.AreEqual(1, uploads.Count);
        Tick(renderer, [first, neighbor]);
        Assert.AreEqual(1, uploads.Count);
        await Settle(renderer, [first, neighbor]);
        Assert.AreEqual(2, uploads.Count);
    }

    [TestMethod]
    public async Task PrioritizesUploadsWithinTheBudget()
    {
        var uploads = new List<Resource>();
        using var renderer = Work(uploads);
        var first = Chunk(0);
        var second = Chunk(1);
        void Frame() => renderer.Tick(1, [first, second], chunk => -chunk.Coord.X, 2, 1, 1);
        Frame();
        await renderer.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Frame();
        Assert.AreEqual(Vector3.UnitX, renderer.Drawables.Single().Region.Origin);
        Frame();
        Assert.AreEqual(2, renderer.Drawables.Count());
    }

    [TestMethod]
    public async Task RefreshesSnapshotInPlaceAfterSingleRevisionEdit()
    {
        var uploads = new List<Resource>();
        using var renderer = Work(uploads);
        var world = new EditableOctreeWorld(OctreeCellState.Solid);
        var coord = new OctreeChunkCoord(0, 0, 0);
        var region = new MeshRegion(Vector3.Zero, 1);
        var first = new TerrainReadChunk(coord, region, world, 0);
        Tick(renderer, [first]);
        await renderer.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Tick(renderer, [first]);
        Assert.AreEqual(1, uploads.Count);
        Assert.AreEqual(0, renderer.IncrementalSnapshotCount);

        // Same world instance, one new revision, delta covering exactly (0 -> 1].
        world.Root.Subdivide();
        var path = new OctreeNodePath(new byte[] { 0 });
        world.Root.GetChildOrThrow(0).SetLayeredState("stone", resourceId: "copper");
        var edited = first with { Revision = 1, ChangedFromRevision = 0, ChangedPaths = new[] { path } };
        Tick(renderer, [edited]);
        await renderer.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Tick(renderer, [edited]);

        Assert.AreEqual(1, renderer.IncrementalSnapshotCount);
        Assert.AreEqual(2, uploads.Count);
        // Incremental snapshot must agree with a from-scratch one for the same world.
        var expected = AdaptiveSurfaceMesher.Build(
            new SurfaceOctree(world.Root, region, new Content()), new Content()).Stats.Triangles;
        Assert.AreEqual(expected, uploads[1].Triangles);
    }

    [TestMethod]
    public void ReadChunkEqualityIgnoresEditDeltaButTracksRevision()
    {
        var world = new EditableOctreeWorld(OctreeCellState.Solid);
        var baseline = new TerrainReadChunk(new OctreeChunkCoord(0, 0, 0), new MeshRegion(Vector3.Zero, 1), world, 0);
        var withDelta = baseline with
        {
            ChangedFromRevision = 0,
            ChangedPaths = new[] { new OctreeNodePath(new byte[] { 3 }) },
        };
        Assert.AreEqual(baseline, withDelta);
        Assert.AreNotEqual(baseline, baseline with { Revision = 1 });
    }

    [TestMethod]
    public async Task RebuildsChunkWhoseNeighborSetKeepsChurning()
    {
        var uploads = new List<Resource>();
        using var renderer = Work(uploads);
        var first = Chunk(0);
        var east = Chunk(1);
        var west = Chunk(-1);
        Tick(renderer, [first]);
        await renderer.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Tick(renderer, [first]);
        Assert.AreEqual(1, uploads.Count);

        // Neighbour presence flips every tick, so the resident set never matches the published
        // stamp and the old "reset the settle timer on every change" logic would never rebuild.
        for (int i = 0; i < 6; i++)
        {
            Tick(renderer, i % 2 == 0 ? [first, east] : [first, west]);
            await renderer.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.IsGreaterThanOrEqualTo(2, uploads.Count);
    }

    [TestMethod]
    public async Task PublishedQualityMatchesTheRequestedLodQuality()
    {
        var uploads = new List<Resource>();
        using var work = Work(uploads, (_, _) => new RenderQuality(1, 1f));
        var chunk = SubdividedChunk(0);
        Tick(work, [chunk]);
        await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Tick(work, [chunk]);
        var published = work.Drawables.Single();
        Assert.AreEqual(1, published.Quality.EffectiveQuantizationLevel);
        Assert.AreEqual(1.0f, published.Quality.EffectiveTessellationScale, 1e-6f);
        Assert.IsTrue(work.DerivedCache.Misses > 0, "Level 1 must derive a quantized snapshot.");
        Assert.AreEqual(0L, work.DerivedCache.BypassCount);

        var baselineUploads = new List<Resource>();
        using var baseline = Work(baselineUploads);
        Tick(baseline, [chunk]);
        await baseline.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Tick(baseline, [chunk]);
        Assert.AreEqual(0, baseline.Drawables.Single().Quality.EffectiveQuantizationLevel);
        Assert.IsTrue(baseline.DerivedCache.BypassCount > 0, "Q0 must bypass quantization.");
        Assert.IsTrue(published.Stats.Triangles <= baseline.Drawables.Single().Stats.Triangles,
            "The quantized representation must not add triangles for this fixture.");
    }

    [TestMethod]
    public async Task RequestsAndPublishesANewQualityWhenTheLodPolicyChanges()
    {
        var uploads = new List<Resource>();
        var quality = new RenderQuality(0, 1f);
        using var work = Work(uploads, (_, _) => quality);
        var chunk = SubdividedChunk(0);
        Tick(work, [chunk]);
        await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Tick(work, [chunk]);
        Assert.AreEqual(0, work.Drawables.Single().Quality.EffectiveQuantizationLevel);

        quality = new RenderQuality(2, 0.75f);
        Tick(work, [chunk]);
        await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Tick(work, [chunk]);

        var published = work.Drawables.Single();
        Assert.AreEqual(2, published.Quality.EffectiveQuantizationLevel);
        Assert.AreEqual(0.75f, published.Quality.EffectiveTessellationScale, 1e-6f);
        Assert.AreEqual(2, uploads.Count, "The quality change must produce one replacement.");
    }

    [TestMethod]
    public async Task NeighbourQualityChangeRebuildsTheDependentChunk()
    {
        var uploads = new List<Resource>();
        var levels = new Dictionary<int, int> { [0] = 1, [1] = 1 };
        using var work = Work(uploads, (coord, _) => new RenderQuality(levels[coord.X], 1f));
        var first = SubdividedChunk(0);
        var neighbour = SubdividedChunk(1);

        TickAll(work, [first, neighbour]);
        await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        TickAll(work, [first, neighbour]);
        Assert.AreEqual(2, work.Drawables.Count());
        int before = uploads.Count;

        // Let the per-chunk rebuild cooldown elapse, then change only the neighbour's quality.
        for (int i = 0; i < RebuildCooldown; i++)
        {
            TickAll(work, [first, neighbour]);
            await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        levels[1] = 2;
        TickAll(work, [first, neighbour]);
        await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        TickAll(work, [first, neighbour]);

        Assert.AreEqual(2, work.Drawables.Single(c => c.Coord.X == 1).Quality.EffectiveQuantizationLevel);
        Assert.AreEqual(1, work.Drawables.Single(c => c.Coord.X == 0).Quality.EffectiveQuantizationLevel);
        Assert.IsTrue(uploads.Count > before,
            "A neighbour's quality change must republish the dependent chunk.");
    }

    [TestMethod]
    public async Task NeighbourChurnRebuildAmplificationIsBounded()
    {
        var uploads = new List<Resource>();
        using var work = Work(uploads);
        var first = Chunk(0);
        var east = Chunk(1);
        var west = Chunk(-1);
        Tick(work, [first]);
        await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Tick(work, [first]);
        Assert.AreEqual(1, uploads.Count);

        for (int i = 0; i < 40; i++)
        {
            Tick(work, i % 2 == 0 ? [first, east] : [first, west]);
            await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.IsGreaterThanOrEqualTo(2, uploads.Count);
        Assert.IsTrue(uploads.Count <= 14,
            $"Cooldown + settle window must cap rebuild amplification under continuous churn. uploads={uploads.Count} scheduled={work.ScheduledBuilds} settle={work.SettleRebuilds} quality={work.QualityRebuilds} departure={work.DepartureRebuilds}");
        Assert.IsTrue(work.ScheduledBuilds <= 14,
            "Scheduling itself must stay bounded, not just successful uploads.");
    }

    [TestMethod]
    public async Task DepartedNeighbourGeometryIsRetainedUntilBoundaryReplacement()
    {
        var uploads = new List<Resource>();
        using var work = Work(uploads);
        var first = SubdividedChunk(0);
        var neighbour = SubdividedChunk(1);
        TickAll(work, [first, neighbour]);
        await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        TickAll(work, [first, neighbour]);
        Assert.AreEqual(2, work.Drawables.Count());

        for (int i = 0; i < 3; i++)
        {
            TickAll(work, [first]);
            await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.AreEqual(2, work.Drawables.Count(),
            "A departed neighbour's geometry must stay published while its boundary is replaced.");
    }

    private const int RebuildCooldown = 5;

    private static void TickAll(TerrainRenderWork<Resource> work, IReadOnlyList<TerrainReadChunk> chunks)
        => work.Tick(1, chunks, _ => 0f, workerLimit: 2, uploadLimit: 2, releaseLimit: 2);

    private static void Tick(TerrainRenderWork<Resource> work, IReadOnlyList<TerrainReadChunk> chunks)
        => work.Tick(1, chunks, c => c.Coord.X == 0 ? 0f : null, workerLimit: 1, uploadLimit: 1, releaseLimit: 1);

    private static async Task Settle(TerrainRenderWork<Resource> work, IReadOnlyList<TerrainReadChunk> chunks)
    {
        for (int i = 0; i < 6; i++)
        {
            Tick(work, chunks);
            await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static TerrainRenderWork<Resource> Work(List<Resource> uploads,
        Func<OctreeChunkCoord, MeshRegion, RenderQuality>? quality = null)
        => new(new Content(), (surface, _, _) =>
        {
            var resource = new Resource(surface.Stats.Triangles);
            uploads.Add(resource);
            return resource;
        }, error => Assert.Fail(error.ToString()), quality);

    private static TerrainReadChunk Chunk(int x) => new(new OctreeChunkCoord(x, 0, 0),
        new MeshRegion(new Vector3(x, 0, 0), 1), new EditableOctreeWorld(OctreeCellState.Solid), 0);

    private static TerrainReadChunk SubdividedChunk(int x)
    {
        var world = new EditableOctreeWorld(OctreeCellState.Solid);
        world.Root.Subdivide();
        for (byte i = 0; i < 8; i++)
            world.Root.GetChildOrThrow(i).SetLayeredState("stone");
        return new TerrainReadChunk(new OctreeChunkCoord(x, 0, 0),
            new MeshRegion(new Vector3(x, 0, 0), 1), world, 0);
    }

    private sealed class Resource(int triangles) : IDisposable
    {
        public int Triangles { get; } = triangles;
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private sealed class Content : ISurfaceContent
    {
        public BlockSurface Block(string? id) => new(SurfaceOpacity.Opaque, false);
        public SurfaceFeather Feather(string? block, string? resource, string? cover) => SurfaceFeather.None;
        public bool AllowsBiomeBlend(string? block, string? resource, string? cover) => false;
        public float FoliageDensity(string? cover) => 0;
    }
}
