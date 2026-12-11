using System.Diagnostics;
using System.Numerics;
using LunarRay.Core.Mesher;
using LunarRay.Core.Renderer;
using LunarRay.Core.World;
using LunarRay.Core.World.Streaming;

static TerrainRenderWork<Resource> Work(List<Resource> uploads, Func<OctreeChunkCoord, MeshRegion, RenderQuality>? quality = null,
    Func<IReadOnlyList<FoliageRegion>, Vector3, float, IReadOnlyDictionary<string, FoliageMeshData>?>? foliage = null,
    Func<Resource, IReadOnlyDictionary<string, FoliageMeshData>, bool>? applyFoliage = null,
    TerrainRenderBudgets? budgets = null, Func<Resource, (long Cpu, long Gpu)>? measure = null, float foliageDensity = 0f)
    => new(new Content(foliageDensity), (surface, _, _) =>
    {
        var resource = new Resource(surface.Stats.Triangles);
        uploads.Add(resource);
        return resource;
    }, _ => { }, quality, foliage, applyFoliage, budgets, measure);

static TerrainReadChunk Chunk(int x, EditableOctreeWorld world) =>
    new(new OctreeChunkCoord(x, 0, 0), new MeshRegion(new Vector3(x, 0, 0), 1), world, 0);

static TerrainReadChunk SubdividedChunk(int x)
{
    var world = new EditableOctreeWorld(OctreeCellState.Solid);
    world.Root.Subdivide();
    for (byte i = 0; i < 8; i++)
        world.Root.GetChildOrThrow(i).SetLayeredState("stone", coverId: "grass");
    return new TerrainReadChunk(new OctreeChunkCoord(x, 0, 0), new MeshRegion(new Vector3(x, 0, 0), 1), world, 0);
}

static FoliageMeshData MakeFoliage()
{
    var d = new FoliageMeshData();
    d.Vertices.Add(Vector3.Zero);
    d.Vertices.Add(new Vector3(1, 0, 0));
    d.Vertices.Add(new Vector3(0, 1, 0));
    d.Indices.Add(0);
    d.Indices.Add(1);
    d.Indices.Add(2);
    return d;
}

// A) prep_tick_us
{
    int[] Ns = [512, 1024, 2048, 4096];
    foreach (int N in Ns)
    {
        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        var chunks = new List<TerrainReadChunk>(N);
        for (int i = 0; i < N; i++)
            chunks.Add(new TerrainReadChunk(new OctreeChunkCoord(i, 0, 0), new MeshRegion(new Vector3(i, 0, 0), 1), world, 0));
        var uploads = new List<Resource>();
        using var work = Work(uploads);
        for (int w = 0; w < 5; w++)
            work.Tick(1, chunks, _ => 0f, workerLimit: 0, uploadLimit: 0, releaseLimit: 0);
        var times = new double[50];
        for (int t = 0; t < 50; t++)
        {
            var sw = Stopwatch.StartNew();
            work.Tick(1, chunks, _ => 0f, workerLimit: 0, uploadLimit: 0, releaseLimit: 0);
            sw.Stop();
            times[t] = sw.Elapsed.TotalMicroseconds;
        }
        Array.Sort(times);
        double avg = times.Average();
        double p95 = times[(int)Math.Ceiling(0.95 * 50) - 1];
        Console.WriteLine($"[baseline] prep_tick_us n={N} avg_us={avg:F2} p95_us={p95:F2}");

        // Change-driven steady state: unchanged residency + no forced demand refresh. Only
        // completions/retention(backstop)/draw-list rebuild work should remain.
        long fingerprint = TerrainReadChunk.Fingerprint(chunks);
        for (int w = 0; w < 5; w++)
            work.Tick(1, chunks, _ => 0f, workerLimit: 0, uploadLimit: 0, releaseLimit: 0,
                demandRefreshRequested: false, residencyFingerprint: fingerprint);
        var steady = new double[50];
        for (int t = 0; t < 50; t++)
        {
            var sw = Stopwatch.StartNew();
            work.Tick(1, chunks, _ => 0f, workerLimit: 0, uploadLimit: 0, releaseLimit: 0,
                demandRefreshRequested: false, residencyFingerprint: fingerprint);
            sw.Stop();
            steady[t] = sw.Elapsed.TotalMicroseconds;
        }
        Array.Sort(steady);
        Console.WriteLine($"[baseline] prep_tick_steady_us n={N} avg_us={steady.Average():F2} p95_us={steady[(int)Math.Ceiling(0.95 * 50) - 1]:F2}");
    }
}

// B) idle_settled
{
    var chunks = new List<TerrainReadChunk>(64);
    for (int i = 0; i < 64; i++)
    {
        var w = new EditableOctreeWorld(OctreeCellState.Solid);
        chunks.Add(new TerrainReadChunk(new OctreeChunkCoord(i, 0, 0), new MeshRegion(new Vector3(i, 0, 0), 1), w, 0));
    }
    var uploads = new List<Resource>();
    using var work = Work(uploads);
    // settle
    int ticks = 0;
    int lastUploads = 0;
    bool stable = false;
    while (ticks < 300 && !stable)
    {
        work.Tick(1, chunks, _ => 0f, workerLimit: 4, uploadLimit: 8, releaseLimit: 12);
        // await builds
        try { work.WaitForBuildsAsync().Wait(TimeSpan.FromSeconds(10)); } catch { }
        ticks++;
        if (work.PendingCount == 0 && uploads.Count == lastUploads)
            stable = true;
        lastUploads = uploads.Count;
    }
    int uploads0 = uploads.Count;
    long sched0 = work.ScheduledBuilds;
    long misses0 = work.DerivedCache.Misses;
    // 120 further ticks
    var sw = new Stopwatch();
    double totalMs = 0;
    for (int i = 0; i < 120; i++)
    {
        sw.Restart();
        work.Tick(1, chunks, _ => 0f, workerLimit: 4, uploadLimit: 8, releaseLimit: 12);
        sw.Stop();
        totalMs += sw.Elapsed.TotalMilliseconds;
    }
    Console.WriteLine($"[baseline] idle_settled settle_ticks={ticks} uploads={uploads0} scheduledBuilds={sched0}");
    Console.WriteLine($"[baseline] idle_settled uploadsDelta={uploads.Count - uploads0} scheduledBuildsDelta={work.ScheduledBuilds - sched0} quantMissesDelta={work.DerivedCache.Misses - misses0} avg_tick_ms={(totalMs / 120):F3}");
}

// C) lod_roundtrip
{
    var chunks = new List<TerrainReadChunk>(48);
    for (int i = 0; i < 48; i++) chunks.Add(SubdividedChunk(i));
    var quality = new RenderQuality(1, 1f);
    var uploads = new List<Resource>();
    using var work = Work(uploads, (_, _) => quality);
    Func<int, Task<(int uploadsDelta, long missesDelta, long hitsDelta, int publishes, double ms)>> settle = async (level) =>
    {
        int u0 = uploads.Count;
        long m0 = work.DerivedCache.Misses;
        long h0 = work.DerivedCache.Hits;
        long p0 = work.Publications;
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 30; i++)
        {
            work.Tick(1, chunks, _ => 0f, workerLimit: 4, uploadLimit: 8, releaseLimit: 12);
            try { await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            if (work.PendingCount == 0 && work.Drawables.Count() == chunks.Count &&
                work.Drawables.All(d => d.Quality.EffectiveQuantizationLevel == level))
                break;
        }
        sw.Stop();
        return (uploads.Count - u0, work.DerivedCache.Misses - m0, work.DerivedCache.Hits - h0, (int)(work.Publications - p0), sw.Elapsed.TotalMilliseconds);
    };
    // settle at Q1
    var r1 = await settle(1);
    Console.WriteLine($"[baseline] lod_roundtrip phase=Q1 uploadsDelta={r1.uploadsDelta} quantMissesDelta={r1.missesDelta} quantHitsDelta={r1.hitsDelta} publishes={r1.publishes} ms={r1.ms:F1}");
    // switch to Q3
    quality = new RenderQuality(3, 1f);
    var r2 = await settle(3);
    Console.WriteLine($"[baseline] lod_roundtrip phase=Q3 uploadsDelta={r2.uploadsDelta} quantMissesDelta={r2.missesDelta} quantHitsDelta={r2.hitsDelta} publishes={r2.publishes} ms={r2.ms:F1}");
    // back to Q1
    quality = new RenderQuality(1, 1f);
    var r3 = await settle(1);
    Console.WriteLine($"[baseline] lod_roundtrip phase=Q1back uploadsDelta={r3.uploadsDelta} quantMissesDelta={r3.missesDelta} quantHitsDelta={r3.hitsDelta} publishes={r3.publishes} ms={r3.ms:F1}");
}

// D) foliage_boundary
{
    var chunks = new List<TerrainReadChunk>(32);
    for (int i = 0; i < 32; i++) chunks.Add(SubdividedChunk(i));
    var uploads = new List<Resource>();
    using var work = Work(uploads, foliage: (regions, origin, density) =>
    {
        return new Dictionary<string, FoliageMeshData> { ["leaf"] = MakeFoliage() };
    }, applyFoliage: (resource, data) => data.Count > 0, foliageDensity: 1f);
    Func<Task> settle = async () =>
    {
        for (int i = 0; i < 30; i++)
        {
            work.Tick(1, chunks, _ => 0f, workerLimit: 4, uploadLimit: 8, releaseLimit: 12);
            try { await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            // WaitForBuildsAsync resolves the jobs; a following tick applies completed foliage and
            // drains their entries before the boundary phases start moving the camera.
            work.Tick(1, chunks, _ => 0f, workerLimit: 4, uploadLimit: 8, releaseLimit: 12);
            if (work.PendingCount == 0 && work.PendingFoliageCount == 0
                && work.Drawables.Count() == chunks.Count) break;
        }
    };
    work.SetFoliagePolicy(true, 1f, Vector3.Zero, 64f);
    await settle();
    int u1 = uploads.Count;
    long s0 = work.ScheduledBuilds;
    // out
    work.SetFoliagePolicy(true, 1f, new Vector3(10000, 0, 0), 64f);
    await settle();
    int uOut = uploads.Count - u1;
    // back
    work.SetFoliagePolicy(true, 1f, Vector3.Zero, 64f);
    await settle();
    int uBack = uploads.Count - (u1 + uOut);
    Console.WriteLine($"[baseline] foliage_boundary uploads_U1={u1} out_delta={uOut} back_delta={uBack} scheduledBuildsDelta={work.ScheduledBuilds - s0}");
}

// E) quant_sweep
{
    var content = new Content();
    var cache = new QuantizedSurfaceCache(content);
    var sources = new List<(OctreeChunkCoord coord, MeshRegion region, SurfaceOctree source)>(300);
    for (int i = 0; i < 300; i++)
    {
        var world = new EditableOctreeWorld(OctreeCellState.Solid);
        world.Root.Subdivide();
        for (byte c = 0; c < 8; c++) world.Root.GetChildOrThrow(c).SetLayeredState("stone");
        var coord = new OctreeChunkCoord(i, 0, 0);
        var region = new MeshRegion(new Vector3(i, 0, 0), 1);
        var src = new SurfaceOctree(world.Root, region, content);
        sources.Add((coord, region, src));
    }
    // pass1
    var sw = Stopwatch.StartNew();
    foreach (var (coord, region, source) in sources)
        cache.Get(coord, 0, region, source, 1);
    sw.Stop();
    Console.WriteLine($"[baseline] quant_sweep pass1 count={cache.Count} hits={cache.Hits} misses={cache.Misses} evictions={cache.Evictions} ms={sw.Elapsed.TotalMilliseconds:F1}");
    // pass2
    var sw2 = Stopwatch.StartNew();
    foreach (var (coord, region, source) in sources)
        cache.Get(coord, 0, region, source, 1);
    sw2.Stop();
    Console.WriteLine($"[baseline] quant_sweep pass2 count={cache.Count} hits={cache.Hits} misses={cache.Misses} evictions={cache.Evictions} ms={sw2.Elapsed.TotalMilliseconds:F1}");
    // prune
    var swp = Stopwatch.StartNew();
    cache.Prune(_ => true);
    swp.Stop();
    Console.WriteLine($"[baseline] quant_sweep prune_ms={swp.Elapsed.TotalMilliseconds:F3} count_after={cache.Count}");
}

// F) rotation_and_walking
{
    var chunks = new List<TerrainReadChunk>(64);
    for (int i = 0; i < 64; i++) chunks.Add(SubdividedChunk(i));
    var uploads = new List<Resource>();
    using var work = Work(uploads, (_, _) => new RenderQuality(1, 1f));
    Func<Vector3, Vector3, int> settle = (position, forward) =>
    {
        int ticks = 0;
        for (; ticks < 40; ticks++)
        {
            work.Tick(1, chunks, chunk => -Vector3.DistanceSquared(position, chunk.Region.Origin),
                workerLimit: 4, uploadLimit: 8, releaseLimit: 12);
            try { work.WaitForBuildsAsync().Wait(TimeSpan.FromSeconds(10)); } catch { }
            if (work.PendingCount == 0 && uploads.Count > 0) break;
        }
        return ticks;
    };
    settle(Vector3.Zero, Vector3.UnitZ);
    int uploads0 = uploads.Count;
    long sched0 = work.ScheduledBuilds;
    // Rotate through a full turn at the same position, then walk a few world units back and forth.
    for (int i = 0; i < 36; i++)
    {
        float angle = i * MathF.PI / 18f;
        var forward = new Vector3(MathF.Sin(angle), 0, MathF.Cos(angle));
        work.Tick(1, chunks, chunk => -Vector3.DistanceSquared(Vector3.Zero, chunk.Region.Origin),
            workerLimit: 4, uploadLimit: 8, releaseLimit: 12);
    }
    for (int i = 0; i < 40; i++)
    {
        var position = new Vector3(i % 8, 0, i % 4);
        work.Tick(1, chunks, chunk => -Vector3.DistanceSquared(position, chunk.Region.Origin),
            workerLimit: 4, uploadLimit: 8, releaseLimit: 12);
        try { work.WaitForBuildsAsync().Wait(TimeSpan.FromSeconds(10)); } catch { }
    }
    Console.WriteLine($"[baseline] rotation_walking uploadsDelta={uploads.Count - uploads0} scheduledDelta={work.ScheduledBuilds - sched0} cached={work.CachedRepresentations} hits={work.CacheHits}");
}

// G) memory_pressure
{
    var chunks = new List<TerrainReadChunk>(16);
    for (int i = 0; i < 16; i++) chunks.Add(SubdividedChunk(i));
    var quality = new RenderQuality(0, 1f);
    var uploads = new List<Resource>();
    var budgets = new TerrainRenderBudgets(
        QuantizedCacheBytes: 4L * 1024 * 1024,
        CacheCpuBytes: 3L * 1024 * 1024,
        CacheGpuBytes: 3L * 1024 * 1024,
        MaxRepresentationsPerChunk: 8,
        FoliageBuildsPerTick: 2,
        DemandRefreshTicks: 60);
    // Pretend every uploaded representation costs 1 MB so the byte budget actually binds.
    using var work = Work(uploads, (_, _) => quality, budgets: budgets,
        measure: _ => (1024 * 1024, 1024 * 1024));
    for (int pass = 0; pass < 4; pass++)
    {
        for (int level = 0; level < 4; level++)
        {
            quality = new RenderQuality(level, 1f);
            for (int i = 0; i < 20; i++)
            {
                work.Tick(1, chunks, _ => 0f, workerLimit: 8, uploadLimit: 16, releaseLimit: 16);
                try { work.WaitForBuildsAsync().Wait(TimeSpan.FromSeconds(10)); } catch { }
                if (work.PendingCount == 0) break;
            }
        }
    }
    Console.WriteLine($"[baseline] memory_pressure rep={work.CachedRepresentations} cpu={work.CachedCpuBytes / 1048576.0:F1}MB gpu={work.CachedGpuBytes / 1048576.0:F1}MB evictions={work.CacheEvictions} active={work.ActiveCpuBytes / 1048576.0:F1}MB pending={work.PendingDisposalCpuBytes / 1048576.0:F1}MB");
}

// --- Deterministic mesh corpus -------------------------------------------------------------
// Fixed coordinates and a fixed height/warp function: the same worlds are produced on every run
// and every machine, so before/after comparisons are controlled rather than scene-dependent.
{
    const int span = 3;
    var corpus = new List<(OctreeChunkCoord Coord, MeshRegion Region, EditableOctreeWorld World)>();
    for (int cz = 0; cz < span; cz++)
    for (int cx = 0; cx < span; cx++)
    {
        var origin = new Vector3(cx * 16f, 0f, cz * 16f);
        corpus.Add((new OctreeChunkCoord(cx, 0, cz), new MeshRegion(origin, 16f), BenchWorld(cx, cz)));
    }
    var content = new Content();
    var snaps = corpus.Select(c => new SurfaceOctree(c.World.Root, c.Region, content)).ToArray();
    var times = new List<double>();
    var converts = new List<double>();
    long allocBytes = 0;
    long triangles = 0;
    long seg1 = 0, seg2 = 0, seg4 = 0, seg8 = 0, warp = 0;
    for (int pass = 0; pass < 6; pass++)
    for (int i = 0; i < corpus.Count; i++)
    {
        var neighbors = new List<MeshNeighbor>();
        int cx = corpus[i].Coord.X, cz = corpus[i].Coord.Z;
        for (int d = 0; d < span; d++)
        for (int e = 0; e < span; e++)
        {
            if (Math.Abs(d - cx) + Math.Abs(e - cz) != 1)
                continue;
            int ni = (e * span) + d;
            neighbors.Add(new MeshNeighbor(corpus[ni].Region, snaps[ni]));
        }
        var metrics = new SurfaceMeshMetrics();
        long t0 = Stopwatch.GetTimestamp();
        var mesh = AdaptiveSurfaceMesher.Build(snaps[i], content, RenderQuality.Default, neighbors,
            metrics: metrics);
        long t1 = Stopwatch.GetTimestamp();
        var batches = SurfaceDrawBatches.Convert(mesh, corpus[i].Region.Origin, metrics: metrics);
        long t2 = Stopwatch.GetTimestamp();
        times.Add((t1 - t0) * 1000.0 / Stopwatch.Frequency);
        converts.Add((t2 - t1) * 1000.0 / Stopwatch.Frequency);
        allocBytes += mesh.Stats.AllocatedBytes + metrics.ConvertAllocatedBytes;
        seg1 += metrics.Seg1; seg2 += metrics.Seg2; seg4 += metrics.Seg4; seg8 += metrics.Seg8; warp += metrics.WarpErrorMilli;
        triangles += batches.Sum(b => b.Indices.Length / 3);
    }
    times.Sort();
    converts.Sort();
    Console.WriteLine($"[bench] mesh chunks={corpus.Count} iters={times.Count} " +
        $"avg_ms={times.Average():F2} p95_ms={times[(int)(times.Count * 0.95)]:F2} " +
        $"triangles={triangles / times.Count} alloc_mb={allocBytes / 1048576.0 / times.Count:F2}");
    Console.WriteLine($"[bench] segs 1/2/4/8={seg1 / times.Count}/{seg2 / times.Count}/{seg4 / times.Count}/{seg8 / times.Count} warpErr={(warp / 1000.0 / times.Count):F3}");
    Console.WriteLine($"[bench] convert avg_ms={converts.Average():F2} p95_ms={converts[(int)(converts.Count * 0.95)]:F2}");
}

static int BenchHeight(int wx, int wz)
{
    float wobble = MathF.Sin(wx * 0.37f) + MathF.Cos(wz * 0.29f) + MathF.Sin((wx + wz) * 0.11f);
    return Math.Clamp(8 + (int)MathF.Round(wobble * 2.2f), 1, 15);
}

static EditableOctreeWorld BenchWorld(int cx, int cz)
{
    var world = new EditableOctreeWorld(OctreeCellState.Solid);
    world.SetWorldBounds(new Vector3(cx * 16f, 0f, cz * 16f), 16f);
    BenchSubdivide(world.Root, 4);
    BenchFill(world.Root, 0, 0, 0, 4, cx, cz);
    return world;
}

static void BenchSubdivide(EditableOctreeNode node, int depth)
{
    if (depth == 0)
        return;
    node.Subdivide();
    for (byte i = 0; i < 8; i++)
        BenchSubdivide(node.GetChildOrThrow(i), depth - 1);
}

static void BenchFill(EditableOctreeNode node, int x, int y, int z, int depth, int cx, int cz)
{
    if (depth == 0)
    {
        int wx = (cx * 16) + x, wz = (cz * 16) + z;
        int height = BenchHeight(wx, wz);
        bool solid = y < height;
        node.ForceLeafState(solid ? OctreeCellState.Solid : OctreeCellState.Empty);
        if (!solid)
            return;
        node.SetLayeredState("stone", coverId: "grass");
        if (y == height - 1)
        {
            // A third of the surface cells are warped so the corpus exercises tessellated patches
            // as well as planar ones.
            if (((wx * 31) + (wz * 17)) % 3 == 0)
                node.AddFaceOffset(OctreeFace.Top, 0.18f);
            if (((wx * 13) + (wz * 7)) % 5 == 0)
                node.AddFaceOffset(OctreeFace.Right, 0.12f);
        }
        return;
    }
    int half = 1 << (depth - 1);
    for (byte i = 0; i < 8; i++)
    {
        BenchFill(node.GetChildOrThrow(i),
            x + ((i & 1) != 0 ? half : 0),
            y + ((i & 2) != 0 ? half : 0),
            z + ((i & 4) != 0 ? half : 0),
            depth - 1, cx, cz);
    }
}

Console.WriteLine("[baseline] done");
return 0;

sealed class Resource(int triangles) : IDisposable
{
    public int Triangles { get; } = triangles;
    public bool Disposed { get; private set; }
    public void Dispose() => Disposed = true;
}

sealed class Content(float foliageDensity = 0f) : ISurfaceContent
{
    public BlockSurface Block(string? id) => new(SurfaceOpacity.Opaque, false);
    public SurfaceFeather Feather(string? block, string? resource, string? cover) => SurfaceFeather.None;
    public bool AllowsBiomeBlend(string? block, string? resource, string? cover) => false;
    public float FoliageDensity(string? cover) => foliageDensity;
}