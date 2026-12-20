using System.Numerics;
using System.Reflection;
using LunarRay.Core.Mesher;
using LunarRay.Core.Renderer;
using LunarRay.Core.World;
using LunarRay.Core.World.Streaming;

namespace LunarRay.Meshing.Tests;

[TestClass]
public sealed class TerrainRenderWorkTests
{
    [TestMethod]
    public void ExplicitDemandRefreshRescoresResidentsWhileArrivalsOnlyScoreNewChunks()
    {
        using var work = Work(new List<Resource>());
        var first = Chunk(0);
        var arriving = Chunk(1);
        var scored = new List<OctreeChunkCoord>();
        float? Score(TerrainReadChunk chunk)
        {
            scored.Add(chunk.Coord);
            return 0f;
        }

        work.Tick(1, [first], Score, 0, 0, 0, demandRefreshRequested: true);
        scored.Clear();
        work.Tick(1, [arriving], Score, 0, 0, 0, demandRefreshRequested: false, departures: []);
        CollectionAssert.AreEqual(new[] { arriving.Coord }, scored);

        scored.Clear();
        work.Tick(1, [], Score, 0, 0, 0, demandRefreshRequested: false, departures: []);
        Assert.AreEqual(0, scored.Count);
        work.Tick(1, [], Score, 0, 0, 0, demandRefreshRequested: true, departures: []);
        CollectionAssert.AreEquivalent(new[] { first.Coord, arriving.Coord }, scored);
    }

    [TestMethod]
    public async Task TurningAndPublishingDoNotRevalidateSettledTerrain()
    {
        var uploads = new List<Resource>();
        using var work = Work(uploads);
        var chunks = Enumerable.Range(0, 96).Select(Chunk).ToArray();
        var scene = new Dictionary<OctreeChunkCoord, long>();
        work.PublicationChanged = (chunk, delta) =>
        {
            if (delta == 1) scene.Add(chunk.Coord, chunk.Sequence);
            else Assert.IsTrue(scene.Remove(chunk.Coord));
        };
        work.Tick(1, chunks, c => c.Coord.X, 4, 4, 4);
        for (int i = 0; i < 24; i++)
        {
            await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
            work.Tick(1, [], c => (i % 2 == 0 ? -1 : 1) * c.Coord.X, 4, 4, 4, departures: []);
            Assert.AreEqual(0, work.LastSelectionCount, "A rank change or first publication cannot change a seam.");
            Assert.AreEqual(4 * (i + 1), scene.Count);
        }
        Assert.AreEqual(96L, work.ScheduledBuilds);
        Assert.AreEqual(96, work.Drawables.Count);
        // One revision change involves only its two immediate neighbours in this row.
        work.Tick(1, [chunks[50] with { Revision = 1 }], _ => 0, 4, 4, 4, departures: []);
        Assert.AreEqual(3, work.LastSelectionCount);
        await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        work.Tick(1, [], _ => 0, 0, 4, 4, departures: []);
        Assert.AreEqual(0, work.LastSelectionCount);
        Assert.AreEqual(96, scene.Count);
        foreach (var drawable in work.Drawables)
            Assert.AreEqual(drawable.Sequence, scene[drawable.Coord]);

        work.Tick(1, [], _ => 0, 0, 4, 4, departures: [chunks[50].Coord]);
        // A departure is a presence change: it closes no seam and invalidates no neighbour, so the
        // trailing edge of the ring must not rebuild the ring around every unloaded chunk.
        Assert.AreEqual(0, work.LastSelectionCount);
        Assert.IsFalse(work.IsDemanded(chunks[50].Coord));
        Assert.IsFalse(work.HasSnapshot(chunks[50].Coord));
        work.Tick(2, [], _ => 0, 0, 0, 0);
        Assert.AreEqual(0, scene.Count);
        Assert.AreEqual(0, work.Drawables.Count);
    }

    [TestMethod]
    public async Task WarmupWaitsForGenerationAndPrioritizesReadyChunks()
    {
        var uploads = new List<Resource>();
        using var work = Work(uploads);
        var first = Chunk(0);
        var next = Chunk(1);
        var far = Chunk(8);
        work.WaitForNeighbor = c => c == next.Coord;
        work.Tick(1, [first, far], c => c.Coord.X, 2, 2, 2);
        Assert.AreEqual(1L, work.ScheduledBuilds);
        Assert.IsTrue(work.HasPendingBuild(far.Coord));
        await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));

        work.WaitForNeighbor = _ => false;
        work.Tick(1, [next], c => c.Coord.X, 2, 2, 2, departures: []);
        Assert.IsTrue(work.IsPublished(far.Coord));
        await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        work.Tick(1, [], c => c.Coord.X, 2, 2, 2, departures: []);
        Assert.AreEqual(3, work.Drawables.Count);
        Assert.AreEqual(3L, work.ScheduledBuilds);
    }

    [TestMethod]
    public async Task StuckWarmupNeighbourCannotHoldItsRingPastTheDeferWindow()
    {
        var uploads = new List<Resource>();
        using var work = Work(uploads);
        var chunks = new[] { Chunk(0), Chunk(1) };
        work.WaitForNeighbor = _ => true; // generation never arrives for any neighbour
        work.Tick(1, chunks, _ => 0f, 2, 2, 2);
        Assert.AreEqual(0L, work.ScheduledBuilds, "Warmup gate must defer while a neighbour is pending.");

        for (int i = 0; i < 130; i++)
            work.Tick(1, [], _ => 0f, 2, 2, 2, departures: []);

        Assert.IsTrue(work.ScheduledBuilds >= 2,
            "A permanently stuck neighbour must not hold healthy chunks until the global warmup timeout.");
        await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public async Task StalePublishedGeometryIsNotWarmupFresh()
    {
        var uploads = new List<Resource>();
        using var work = Work(uploads);
        var chunk = Chunk(0);
        work.Tick(1, [chunk], _ => 0f, 1, 1, 1);
        await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        work.Tick(1, [], _ => 0f, 1, 1, 1, departures: []);
        Assert.IsTrue(work.IsPublished(chunk.Coord));
        Assert.IsTrue(work.IsPublishedFresh(chunk.Coord));

        // A neighbour-only change marks published geometry stale while its rebuild settles.
        var stale = (Dictionary<OctreeChunkCoord, int>)typeof(TerrainRenderWork<Resource>)
            .GetField("_staleSince", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(work)!;
        stale[chunk.Coord] = 1;
        Assert.IsTrue(work.IsPublished(chunk.Coord), "Stale geometry is still published.");
        Assert.IsFalse(work.IsPublishedFresh(chunk.Coord),
            "Warmup must not count geometry that is awaiting a rebuild as prepared.");
    }

    [TestMethod]
    public async Task UploadStagingCannotCommitStaleGeometryOrExceedTheFrameBudget()
    {
        var uploads = new List<Resource>();
        using var work = Work(uploads);
        int staged = 0, commits = 0;
        work.StageUpload = _ =>
        {
            Interlocked.Increment(ref staged);
            return () => { commits++; return new Resource(0); };
        };
        var chunks = new[] { Chunk(0), Chunk(2), Chunk(4) };
        work.Tick(1, chunks, _ => 0, 3, 3, 3);
        await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(3, staged);
        Assert.AreEqual(0, commits);
        chunks[0] = chunks[0] with { Revision = 1 };
        work.Tick(1, chunks, _ => 0, 0, 3, 3, uploadBudgetMs: 0);
        Assert.AreEqual(1, commits, "A zero time budget still admits one upload to guarantee progress.");
        Assert.AreEqual(1, work.PendingCount);
        work.Tick(1, chunks, _ => 0, 0, 3, 3);
        Assert.AreEqual(2, commits);
        Assert.IsFalse(work.IsPublished(chunks[0].Coord));
        Assert.AreEqual(0, uploads.Count);
    }

    [TestMethod]
    public async Task PersistentProductsAreReusedOnlyForMatchingContent()
    {
        var store = new MemoryProductStore();
        var chunk = Chunk(0);
        async Task<SurfaceDrawBatch[]> Build(string fingerprint)
        {
            SurfaceDrawBatch[]? uploaded = null;
            using var work = new TerrainRenderWork<Resource>(new Content(), (surface, batches, _) =>
            {
                uploaded = batches.ToArray();
                return new Resource(surface.Stats.Triangles);
            }, error => Assert.Fail(error.ToString()), persistentStore: store, contentFingerprint: fingerprint);
            await Settle(work, [chunk]);
            Assert.IsNotNull(uploaded);
            return uploaded;
        }

        var cold = await Build("content-a");
        Assert.IsTrue(store.Writes > 0);
        int hits = store.Hits;
        var warm = await Build("content-a");
        Assert.IsTrue(store.Hits > hits, "A new renderer must read the previously written product.");
        CollectionAssert.AreEqual(SurfaceDrawBatchCodec.Serialize(cold), SurfaceDrawBatchCodec.Serialize(warm));

        hits = store.Hits;
        await Build("content-b");
        Assert.AreEqual(hits, store.Hits, "A changed content fingerprint must miss.");

        chunk.World.Root.ForceLeafState(OctreeCellState.Empty);
        hits = store.Hits;
        await Build("content-a");
        Assert.AreEqual(hits, store.Hits, "Changed source content must miss even when revision is unchanged.");
    }

    private sealed class MemoryProductStore : IPersistentTerrainProductStore
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> _entries = new();
        private int _hits, _writes;
        internal int Hits => Volatile.Read(ref _hits);
        internal int Writes => Volatile.Read(ref _writes);
        public bool TryGet(byte[] key, out Task<byte[]?> result)
        {
            _entries.TryGetValue(Convert.ToHexString(key), out var value);
            if (value is not null) Interlocked.Increment(ref _hits);
            result = Task.FromResult(value);
            return true;
        }
        public bool TryPut(byte[] key, byte[] value, out Task<bool> result)
        {
            _entries[Convert.ToHexString(key)] = value;
            Interlocked.Increment(ref _writes);
            result = Task.FromResult(true);
            return true;
        }
    }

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
    public async Task NeighborArrivalAndDepartureKeepTheExistingRepresentation()
    {
        var uploads = new List<Resource>();
        using var renderer = Work(uploads);
        var first = Chunk(0);
        var neighbor = Chunk(1);
        // Both chunks are demanded whenever they are resident: a resident-but-undemanded neighbour
        // draws nothing and therefore does not cull a shared wall.
        renderer.Tick(1, [first], _ => 0f, workerLimit: 1, uploadLimit: 1, releaseLimit: 1);
        await renderer.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        renderer.Tick(1, [first], _ => 0f, workerLimit: 1, uploadLimit: 1, releaseLimit: 1);
        var firstGraphics = GraphicsOf(renderer, first.Coord);
        Assert.AreEqual(12, firstGraphics!.Triangles);
        int uploadsBeforeArrival = uploads.Count;

        // Residency is not geometry identity: the new chunk builds against the existing boundary
        // convention, while the already-published neighbour is left untouched.
        renderer.Tick(1, [first, neighbor], _ => 0f, workerLimit: 1, uploadLimit: 1, releaseLimit: 1);
        Assert.AreSame(firstGraphics, GraphicsOf(renderer, first.Coord));
        await SettleAll(renderer, [first, neighbor]);
        renderer.Tick(1, [first, neighbor], _ => 0f, workerLimit: 1, uploadLimit: 1, releaseLimit: 1);
        Assert.AreSame(firstGraphics, GraphicsOf(renderer, first.Coord),
            "A neighbour arrival must not replace the existing chunk representation.");
        Assert.AreEqual(12, GraphicsOf(renderer, first.Coord)!.Triangles);
        Assert.IsFalse(firstGraphics.Disposed);
        Assert.AreEqual(1, uploads.Count - uploadsBeforeArrival,
            "Only the arriving chunk may build and upload; the neighbour stays untouched.");
        Assert.AreEqual(0L, renderer.SettleRebuilds);

        int uploadsBeforeDeparture = uploads.Count;
        renderer.Tick(1, [first], _ => 0f, workerLimit: 1, uploadLimit: 1, releaseLimit: 1);
        Assert.AreSame(firstGraphics, GraphicsOf(renderer, first.Coord),
            "A neighbour departure is residency state, not a terrain change; keep the mesh.");
        await SettleAll(renderer, [first]);
        Assert.AreSame(firstGraphics, GraphicsOf(renderer, first.Coord));
        Assert.AreEqual(12, GraphicsOf(renderer, first.Coord)!.Triangles);
        Assert.AreEqual(uploadsBeforeDeparture, uploads.Count,
            "Neighbour eviction must not trigger a rebuild or upload.");
    }

    [TestMethod]
    public async Task NeighborArrivalNeverRebuildsDependentChunk()
    {
        var uploads = new List<Resource>();
        using var renderer = Work(uploads);
        var first = Chunk(0);
        var neighbor = Chunk(1);
        var demand = new HashSet<OctreeChunkCoord> { first.Coord };
        void Frame(IReadOnlyList<TerrainReadChunk> chunks)
            => renderer.Tick(1, chunks, c => demand.Contains(c.Coord) ? 0f : null, 2, 2, 2);

        for (int i = 0; i < 4; i++)
        {
            Frame([first]);
            await renderer.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        var before = GraphicsOf(renderer, first.Coord);
        Assert.IsNotNull(before);

        demand.Add(neighbor.Coord);
        for (int i = 0; i < 10; i++)
        {
            Frame([first, neighbor]);
            await renderer.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreSame(before, GraphicsOf(renderer, first.Coord),
                "A neighbour arriving later must never invalidate a published representation.");
        }
        Assert.AreEqual(0L, renderer.SettleRebuilds);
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
    public async Task NeighborPresenceChurnNeverRebuildsDependentChunk()
    {
        var uploads = new List<Resource>();
        using var renderer = Work(uploads);
        var first = Chunk(0);
        var east = Chunk(1);
        var west = Chunk(-1);
        var demand = new HashSet<OctreeChunkCoord> { first.Coord, east.Coord, west.Coord };
        void Frame(IReadOnlyList<TerrainReadChunk> chunks)
            => renderer.Tick(1, chunks, c => demand.Contains(c.Coord) ? 0f : null, 2, 2, 2);

        for (int i = 0; i < 4; i++)
        {
            Frame([first]);
            await renderer.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        var before = GraphicsOf(renderer, first.Coord);
        Assert.IsNotNull(before);

        for (int i = 0; i < 10; i++)
        {
            Frame(i % 2 == 0 ? [first, east] : [first, west]);
            await renderer.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.AreSame(before, GraphicsOf(renderer, first.Coord),
            "Neighbour residency churn must not republish the dependent chunk.");
        Assert.AreEqual(0L, renderer.SettleRebuilds);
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
    public async Task NeighbourChurnNeverRebuildsTheDependentChunk()
    {
        var uploads = new List<Resource>();
        using var work = Work(uploads);
        var first = Chunk(0);
        var east = Chunk(1);
        var west = Chunk(-1);
        var demand = new HashSet<OctreeChunkCoord> { first.Coord, east.Coord, west.Coord };
        void Frame(IReadOnlyList<TerrainReadChunk> chunks)
            => work.Tick(1, chunks, c => demand.Contains(c.Coord) ? 0f : null, 2, 2, 2);

        for (int i = 0; i < 4; i++)
        {
            Frame([first]);
            await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        var before = GraphicsOf(work, first.Coord);
        long schedBefore = work.ScheduledBuilds;

        for (int i = 0; i < 40; i++)
        {
            Frame(i % 2 == 0 ? [first, east] : [first, west]);
            await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.AreSame(before, GraphicsOf(work, first.Coord),
            "Continuous residency churn must leave the dependent chunk untouched.");
        Assert.AreEqual(0L, work.SettleRebuilds);
        Assert.AreEqual(0L, work.DepartureRebuilds);
        Assert.IsTrue(work.ScheduledBuilds - schedBefore <= 2,
            $"Only the arriving neighbours may build. delta={work.ScheduledBuilds - schedBefore} total={work.ScheduledBuilds} quality={work.QualityRebuilds} departure={work.DepartureRebuilds} settle={work.SettleRebuilds} hits={work.CacheHits} misses={work.CacheMisses} cached={work.CachedRepresentations}");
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

    [TestMethod]
    public async Task ReturningToAPreviousLodQualityReusesTheCachedRepresentation()
    {
        var uploads = new List<Resource>();
        var quality = new RenderQuality(0, 1f);
        using var work = Work(uploads, (_, _) => quality);
        var chunk = SubdividedChunk(0);

        Tick(work, [chunk]);
        await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Tick(work, [chunk]);
        var original = work.Drawables.Single().Graphics;

        quality = new RenderQuality(2, 1f);
        Tick(work, [chunk]);
        await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Tick(work, [chunk]);
        var quantized = work.Drawables.Single().Graphics;
        Assert.AreNotSame(original, quantized);
        int afterQuantized = uploads.Count;

        quality = new RenderQuality(0, 1f);
        Tick(work, [chunk]);
        Assert.AreSame(original, work.Drawables.Single().Graphics,
            "Returning to a previously built LOD must reselect the cached representation.");
        Assert.IsTrue(work.CacheHits > 0);
        await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Tick(work, [chunk]);
        Assert.AreSame(original, work.Drawables.Single().Graphics);
        Assert.AreEqual(afterQuantized, uploads.Count,
            "A cached LOD round-trip must not rebuild terrain.");
        Assert.IsFalse(original.Disposed);
        Assert.IsFalse(quantized.Disposed);
    }

    [TestMethod]
    public async Task FoliageBoundaryChangesNeverRebuildTerrain()
    {
        var uploads = new List<Resource>();
        var applications = new Dictionary<Resource, int>();
        using var work = Work(uploads,
            foliage: (regions, _, _) => regions.Count == 0
                ? null
                : new Dictionary<string, FoliageMeshData> { ["grass"] = MakeFoliage() },
            applyFoliage: (resource, data) =>
            {
                if (data.Count == 0) return false;
                applications[resource] = applications.GetValueOrDefault(resource) + 1;
                return true;
            },
            foliageDensity: 0.5f);
        var first = GrassChunk(0);
        var second = GrassChunk(1);

        work.SetFoliagePolicy(true, 1f, Vector3.Zero, 16f);
        for (int i = 0; i < 8; i++)
        {
            TickAll(work, [first, second]);
            await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        int settledUploads = uploads.Count;
        var settledGraphics = work.Drawables.Select(d => d.Graphics).ToHashSet();
        Assert.AreEqual(2, applications.Count, "The fixture must compose foliage onto each representation.");
        Assert.AreEqual(2, settledGraphics.Count);
        Assert.IsTrue(applications.Values.All(count => count == 1),
            "Each representation composes its foliage exactly once.");
        Assert.AreEqual(2, work.Drawables.Count());

        // Move the foliage range away and back. Eligibility is a scheduling concern only: terrain
        // geometry must never be rebuilt, no representation may be replaced, and existing foliage
        // must stay attached without being re-applied.
        work.SetFoliagePolicy(true, 1f, new Vector3(10000, 0, 0), 16f);
        for (int i = 0; i < 4; i++)
        {
            TickAll(work, [first, second]);
            await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.AreEqual(settledUploads, uploads.Count, "Leaving foliage range must not rebuild terrain.");
        Assert.IsTrue(settledGraphics.SetEquals(work.Drawables.Select(d => d.Graphics)),
            "Leaving foliage range must not replace the representation or its attached foliage.");

        work.SetFoliagePolicy(true, 1f, Vector3.Zero, 16f);
        for (int i = 0; i < 4; i++)
        {
            TickAll(work, [first, second]);
            await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.AreEqual(settledUploads, uploads.Count, "Returning to foliage range must not rebuild terrain.");
        Assert.IsTrue(settledGraphics.SetEquals(work.Drawables.Select(d => d.Graphics)));
        Assert.IsTrue(applications.Values.All(count => count == 1),
            "Foliage must not be re-composed for a representation that already carries it.");
        Assert.AreEqual(2, work.Drawables.Count());
    }

    [TestMethod]
    public void RevisionFingerprintDetectsSimultaneousEqualBumps()
    {
        var world = new EditableOctreeWorld(OctreeCellState.Solid);
        TerrainReadChunk At(int x, long revision) => new(new OctreeChunkCoord(x, 0, 0),
            new MeshRegion(new Vector3(x, 0, 0), 1), world, revision);

        // Two chunks edited in the same frame both move by the same revision delta. An XOR fold
        // cancels that delta and hides the change; the fingerprint must not.
        var before = TerrainReadChunk.Fingerprint([At(0, 5), At(1, 5)]);
        var after = TerrainReadChunk.Fingerprint([At(0, 6), At(1, 6)]);
        Assert.AreNotEqual(before, after,
            "Two chunks bumping revision by the same delta must still change the fingerprint.");

        // Order independence is part of the contract: the streamer may enumerate in any order.
        Assert.AreEqual(TerrainReadChunk.Fingerprint([At(0, 6), At(1, 6)]),
            TerrainReadChunk.Fingerprint([At(1, 6), At(0, 6)]));

        // A single bump, and a bump on only one chunk, must also register.
        Assert.AreNotEqual(TerrainReadChunk.Fingerprint([At(0, 6), At(1, 6)]),
            TerrainReadChunk.Fingerprint([At(0, 7), At(1, 6)]));
    }

    [TestMethod]
    public async Task FoliageSchedulingCoversEveryChunkDespiteContinuousDemandRefresh()
    {
        var applications = new Dictionary<Resource, int>();
        var uploads = new List<Resource>();
        using var work = Work(uploads,
            foliage: (regions, _, _) => regions.Count == 0
                ? null
                : new Dictionary<string, FoliageMeshData> { ["grass"] = MakeFoliage() },
            applyFoliage: (resource, data) =>
            {
                if (data.Count == 0) return false;
                applications[resource] = applications.GetValueOrDefault(resource) + 1;
                return true;
            },
            foliageDensity: 0.5f);

        // More chunks than one scan inspects (budget * 4 with a budget of 2 = 8), which is exactly
        // the case a per-refresh cursor reset starves. TickAll requests a demand refresh every frame.
        var chunks = Enumerable.Range(0, 12).Select(GrassChunk).ToArray();
        // Settle with foliage disabled so publishing cannot seed the activation queue; coverage then
        // depends on the periodic scan advancing its cursor past the first inspect window.
        work.SetFoliagePolicy(false, 0f, Vector3.Zero, 0f);
        for (int i = 0; i < 10; i++)
        {
            TickAll(work, chunks);
            await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.AreEqual(12, work.Drawables.Count(), "Terrain must be settled before foliage is enabled.");
        Assert.AreEqual(0, applications.Count, "No foliage may compose while the policy is disabled.");

        work.SetFoliagePolicy(true, 1f, Vector3.Zero, 64f);

        for (int i = 0; i < 60; i++)
        {
            TickAll(work, chunks);
            await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.AreEqual(12, applications.Count,
            $"Frequent demand refreshes must not starve foliage for chunks past the inspect window " +
            $"(composed {applications.Count}/12).");
        Assert.IsTrue(applications.Values.All(count => count == 1),
            "Each representation must compose foliage exactly once.");
        Assert.AreEqual(12, work.Drawables.Count());
    }

    private static FoliageMeshData MakeFoliage()
    {
        var data = new FoliageMeshData();
        data.Vertices.Add(Vector3.Zero);
        data.Vertices.Add(new Vector3(1, 0, 0));
        data.Vertices.Add(new Vector3(0, 1, 0));
        data.Indices.Add(0);
        data.Indices.Add(1);
        data.Indices.Add(2);
        return data;
    }

    [TestMethod]
    public async Task CachedRepresentationsPerChunkStayBoundedUnderLodChurn()
    {
        var uploads = new List<Resource>();
        var quality = new RenderQuality(0, 1f);
        using var work = Work(uploads, (_, _) => quality,
            budgets: TerrainRenderBudgets.Default with { MaxRepresentationsPerChunk = 1 });
        var chunk = SubdividedChunk(0);

        async Task Build(RenderQuality next)
        {
            quality = next;
            Tick(work, [chunk]);
            await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Tick(work, [chunk]);
        }

        var q0 = new RenderQuality(0, 1f);
        var q1 = new RenderQuality(1, 1f);
        var q2 = new RenderQuality(2, 1f);
        await Build(q0);
        await Build(q1);
        await Build(q2);

        Assert.AreEqual(1, work.CachedRepresentations,
            "A per-chunk cap of one must keep exactly one inactive variant.");
        Assert.IsTrue(uploads[0].Disposed,
            "The variant evicted by the cap must be retired.");
        Assert.IsFalse(uploads[1].Disposed,
            "The cached variant that survived the cap must stay alive.");

        int uploadsBeforeRevisit = uploads.Count;
        quality = q1; // the surviving cached variant
        Tick(work, [chunk]);
        await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Tick(work, [chunk]);

        Assert.AreEqual(uploadsBeforeRevisit, uploads.Count,
            "Revisiting the surviving cached variant must be drawable without uploading again.");
    }

    [TestMethod]
    public async Task DefersFirstBuildWhilePredictableNeighbourIsInFlight()
    {
        var uploads = new List<Resource>();
        using var work = Work(uploads);
        var first = Chunk(0);
        var neighbor = Chunk(1);
        var demand = new HashSet<OctreeChunkCoord> { first.Coord, neighbor.Coord };
        void Frame() => work.Tick(1, [first, neighbor], c => demand.Contains(c.Coord) ? (c.Coord.Equals(neighbor.Coord) ? -1f : 0f) : null, 1, 1, 1);

        Frame();
        Assert.IsNull(GraphicsOf(work, first.Coord),
            "first must not publish a provisional representation while neighbour is in flight");

        await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        for (int i = 0; i < 4; i++)
        {
            Frame();
            await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.IsNotNull(GraphicsOf(work, first.Coord),
            "first must publish once the neighbour has published");
    }
    private static void TickAll(TerrainRenderWork<Resource> work, IReadOnlyList<TerrainReadChunk> chunks)
        => work.Tick(1, chunks, _ => 0f, workerLimit: 2, uploadLimit: 2, releaseLimit: 2);

    private static Resource? GraphicsOf(TerrainRenderWork<Resource> work, OctreeChunkCoord coord)
    {
        Resource? result = null;
        foreach (var drawable in work.Drawables)
            if (drawable.Coord.Equals(coord))
                result = drawable.Graphics;
        return result;
    }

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

    [TestMethod]
    public async Task StationaryCameraRotationDoesNotTriggerRebuildsOrDepartures()
    {
        var uploads = new List<Resource>();
        using var work = Work(uploads);

        // Chunks at x = -4..4: x in -2..2 are inside the load ring; x = +/-3..4 are in the
        // retention ring outside loadRadius, matching what OctreeChunkStreamer keeps resident.
        var chunks = Enumerable.Range(-4, 9).Select(Chunk).ToArray();
        const int loadRadius = 2;
        const float distance = 2.0f;
        var cameraPos = new Vector3(0.5f, 0.5f, 0.5f);
        var forward = Vector3.UnitX;

        float? Score(TerrainReadChunk chunk)
        {
            float squared = Vector3.DistanceSquared(cameraPos,
                Vector3.Clamp(cameraPos, chunk.Region.Origin, chunk.Region.Origin + new Vector3(chunk.Region.Size)));
            long dx = chunk.Coord.X;
            bool outsideRing = Math.Abs(dx) > loadRadius + 1 || (dx * dx) > (loadRadius * loadRadius) + 1;
            if (outsideRing && squared > distance * distance)
                return null;
            var center = chunk.Region.Origin + new Vector3(chunk.Region.Size * 0.5f);
            bool visible = Vector3.Dot(Vector3.Normalize(center - cameraPos), forward) >= 0f || squared <= 1f;
            return visible ? squared : (distance * distance * 3f) + squared;
        }

        for (int i = 0; i < 12; i++)
        {
            work.Tick(1, chunks, Score, workerLimit: 4, uploadLimit: 8, releaseLimit: 8,
                streamed: true, demandRefreshRequested: true);
            await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        long scheduledBeforeTurn = work.ScheduledBuilds;
        long departuresBeforeTurn = work.DepartureRebuilds;
        long settlesBeforeTurn = work.SettleRebuilds;
        int uploadsBeforeTurn = uploads.Count;

        Vector3[] directions = [-Vector3.UnitX, Vector3.UnitZ, -Vector3.UnitZ, Vector3.UnitX];
        foreach (var dir in directions)
        {
            forward = dir;
            for (int tick = 0; tick < 6; tick++)
            {
                work.Tick(1, chunks, Score, workerLimit: 4, uploadLimit: 8, releaseLimit: 8,
                    streamed: true, demandRefreshRequested: true);
                await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }

        Assert.AreEqual(scheduledBeforeTurn, work.ScheduledBuilds,
            "Stationary camera rotation must not schedule terrain rebuilds.");
        Assert.AreEqual(departuresBeforeTurn, work.DepartureRebuilds,
            "Stationary camera rotation must not trigger departure rebuilds.");
        Assert.AreEqual(settlesBeforeTurn, work.SettleRebuilds,
            "Stationary camera rotation must not trigger neighbour-settling rebuilds.");
        Assert.AreEqual(uploadsBeforeTurn, uploads.Count,
            "Stationary camera rotation must not upload replacement meshes.");
    }

    [TestMethod]
    public async Task ResidentUndemandedNeighbourDoesNotInvalidateOrRebuildAdjacentChunk()
    {
        var uploads = new List<Resource>();
        using var work = Work(uploads);
        var first = Chunk(0);
        var neighbor = Chunk(1);
        var demand = new HashSet<OctreeChunkCoord> { first.Coord, neighbor.Coord };

        for (int i = 0; i < 6; i++)
        {
            work.Tick(1, [first, neighbor], c => demand.Contains(c.Coord) ? 0f : null,
                workerLimit: 2, uploadLimit: 2, releaseLimit: 2, streamed: true, retainPublished: _ => false);
            await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        var firstGraphics = GraphicsOf(work, first.Coord);
        var neighborGraphics = GraphicsOf(work, neighbor.Coord);
        Assert.IsNotNull(firstGraphics);
        Assert.IsNotNull(neighborGraphics);

        long scheduledBefore = work.ScheduledBuilds;
        long departuresBefore = work.DepartureRebuilds;
        long demandOnlyBefore = work.DepartureDemandOnly;
        int uploadsBefore = uploads.Count;

        // Drop neighbor from render demand while keeping both resident, and tick past boundary retention.
        demand.Remove(neighbor.Coord);
        for (int i = 0; i < 30; i++)
        {
            work.Tick(1, [first, neighbor], c => demand.Contains(c.Coord) ? 0f : null,
                workerLimit: 2, uploadLimit: 2, releaseLimit: 2, streamed: true,
                retainPublished: _ => false, demandRefreshRequested: true);
            await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.IsTrue(work.IsPublished(neighbor.Coord),
            "Undemanded neighbour stays published while the demanded chunk draws its baked seam.");
        Assert.AreSame(firstGraphics, GraphicsOf(work, first.Coord),
            "Adjacent chunk must keep its existing mesh when a resident neighbour leaves render demand.");
        Assert.AreEqual(scheduledBefore, work.ScheduledBuilds);
        Assert.AreEqual(departuresBefore, work.DepartureRebuilds);
        Assert.AreEqual(demandOnlyBefore, work.DepartureDemandOnly);
        Assert.AreEqual(uploadsBefore, uploads.Count);

        // Once the dependent chunk also leaves demand, both deactivate into cache.
        demand.Remove(first.Coord);
        for (int i = 0; i < 30; i++)
        {
            work.Tick(1, [first, neighbor], c => demand.Contains(c.Coord) ? 0f : null,
                workerLimit: 2, uploadLimit: 2, releaseLimit: 2, streamed: true,
                retainPublished: _ => false, demandRefreshRequested: true);
            await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.IsFalse(work.IsPublished(neighbor.Coord));
        Assert.IsFalse(work.IsPublished(first.Coord));

        // Re-entering demand reactivates both from cache without rebuilding either chunk.
        demand.Add(first.Coord);
        demand.Add(neighbor.Coord);
        for (int i = 0; i < 6; i++)
        {
            work.Tick(1, [first, neighbor], c => demand.Contains(c.Coord) ? 0f : null,
                workerLimit: 2, uploadLimit: 2, releaseLimit: 2, streamed: true,
                retainPublished: _ => false, demandRefreshRequested: true);
            await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.IsTrue(work.IsPublished(neighbor.Coord));
        Assert.AreSame(neighborGraphics, GraphicsOf(work, neighbor.Coord));
        Assert.AreSame(firstGraphics, GraphicsOf(work, first.Coord));
        Assert.AreEqual(scheduledBefore, work.ScheduledBuilds);
        Assert.AreEqual(uploadsBefore, uploads.Count);
    }

    private static async Task SettleAll(TerrainRenderWork<Resource> work, IReadOnlyList<TerrainReadChunk> chunks)
    {
        for (int i = 0; i < 6; i++)
        {
            work.Tick(1, chunks, _ => 0f, workerLimit: 2, uploadLimit: 2, releaseLimit: 2);
            await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private static TerrainRenderWork<Resource> Work(List<Resource> uploads,
        Func<OctreeChunkCoord, MeshRegion, RenderQuality>? quality = null,
        Func<IReadOnlyList<FoliageRegion>, Vector3, float, IReadOnlyDictionary<string, FoliageMeshData>?>? foliage = null,
        Func<Resource, IReadOnlyDictionary<string, FoliageMeshData>, bool>? applyFoliage = null,
        float foliageDensity = 0f,
        TerrainRenderBudgets? budgets = null)
        => new(new Content(foliageDensity), (surface, _, _) =>
        {
            var resource = new Resource(surface.Stats.Triangles);
            uploads.Add(resource);
            return resource;
        }, error => Assert.Fail(error.ToString()), quality, foliage, applyFoliage, budgets);

    [TestMethod]
    public async Task EmptyNeighbourArrivalAndEvictionNeverRebuildsAdjacentChunk()
    {
        var uploads = new List<Resource>();
        using var work = Work(uploads);
        var first = Chunk(0);
        for (int i = 0; i < 6; i++)
        {
            work.Tick(1, [first], _ => 0f, workerLimit: 2, uploadLimit: 2, releaseLimit: 2,
                streamed: true, retainPublished: _ => false);
            await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        var graphics = GraphicsOf(work, first.Coord);
        Assert.IsNotNull(graphics);
        long scheduled = work.ScheduledBuilds;

        var air = new TerrainReadChunk(new OctreeChunkCoord(1, 0, 0),
            new MeshRegion(new Vector3(1, 0, 0), 1), new EditableOctreeWorld(OctreeCellState.Empty), 0);
        for (int i = 0; i < 40; i++)
        {
            work.Tick(1, [first, air], c => c.Coord == first.Coord ? 0f : null, workerLimit: 2, uploadLimit: 2,
                releaseLimit: 2, streamed: true, retainPublished: _ => false);
            await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        for (int i = 0; i < 40; i++)
        {
            work.Tick(1, [first], c => c.Coord == first.Coord ? 0f : null, workerLimit: 2, uploadLimit: 2,
                releaseLimit: 2, streamed: true, retainPublished: _ => false);
            await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.AreSame(graphics, GraphicsOf(work, first.Coord));
        Assert.AreEqual(scheduled, work.ScheduledBuilds);
    }

    private static TerrainReadChunk Chunk(int x) => new(new OctreeChunkCoord(x, 0, 0),
        new MeshRegion(new Vector3(x, 0, 0), 1), new EditableOctreeWorld(OctreeCellState.Solid), 0);

    private static TerrainReadChunk GrassChunk(int x)
    {
        var world = new EditableOctreeWorld(OctreeCellState.Solid);
        world.Root.Subdivide();
        for (byte i = 0; i < 8; i++)
            world.Root.GetChildOrThrow(i).SetLayeredState("stone", coverId: "grass");
        return new TerrainReadChunk(new OctreeChunkCoord(x, 0, 0),
            new MeshRegion(new Vector3(x, 0, 0), 1), world, 0);
    }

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

    private sealed class Content(float foliageDensity = 0f) : ISurfaceContent
    {
        public BlockSurface Block(string? id) => new(SurfaceOpacity.Opaque, false);
        public SurfaceFeather Feather(string? block, string? resource, string? cover) => SurfaceFeather.None;
        public bool AllowsBiomeBlend(string? block, string? resource, string? cover) => false;
        public float FoliageDensity(string? cover) => foliageDensity;
    }
}
