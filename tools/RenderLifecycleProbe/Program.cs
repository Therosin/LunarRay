using System.Diagnostics;
using System.Numerics;
using LunarRay.Core.Mesher;
using LunarRay.Core.Renderer;
using LunarRay.Core.World;
using LunarRay.Core.World.Streaming;
using LunarRay.Persistence;

static TerrainRenderWork<Resource> Work(List<Resource> uploads, Func<OctreeChunkCoord, MeshRegion, RenderQuality>? quality = null,
    Func<IReadOnlyList<FoliageRegion>, Vector3, float, IReadOnlyDictionary<string, FoliageMeshData>?>? foliage = null,
    Func<Resource, IReadOnlyDictionary<string, FoliageMeshData>, bool>? applyFoliage = null,
    TerrainRenderBudgets? budgets = null, Func<Resource, (long Cpu, long Gpu)>? measure = null, float foliageDensity = 0f,
    IPersistentTerrainProductStore? persistentStore = null, string? contentFingerprint = null,
    string? foliageContentFingerprint = null)
    => new(new Content(foliageDensity), (surface, _, _) =>
    {
        var resource = new Resource(surface.Stats.Triangles);
        uploads.Add(resource);
        return resource;
    }, _ => { }, quality, foliage, applyFoliage, budgets, measure, persistentStore, contentFingerprint, 1337,
        foliageContentFingerprint);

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
    d.Normals.Add(Vector3.UnitY);
    d.Normals.Add(Vector3.UnitY);
    d.Normals.Add(Vector3.UnitY);
    d.UVs.Add(Vector2.Zero);
    d.UVs.Add(Vector2.Zero);
    d.UVs.Add(Vector2.Zero);
    d.Indices.Add(0);
    d.Indices.Add(1);
    d.Indices.Add(2);
    return d;
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException("Probe assertion failed: " + message);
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
        for (int i = 0; i < 300; i++)
        {
            work.Tick(1, chunks, _ => 0f, workerLimit: 4, uploadLimit: 8, releaseLimit: 12);
            await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(10));
            if (work.PendingCount == 0 && work.Drawables.Count() == chunks.Count &&
                work.Drawables.All(d => d.Quality.EffectiveQuantizationLevel == level))
                break;
        }
        Require(work.PendingCount == 0 && work.Drawables.Count == chunks.Count
            && work.Drawables.All(d => d.Quality.EffectiveQuantizationLevel == level),
            $"LOD Q{level} did not settle: pending={work.PendingCount} drawn={work.Drawables.Count} matching={work.Drawables.Count(d => d.Quality.EffectiveQuantizationLevel == level)}");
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
    Require(r3.publishes >= chunks.Count, "Q1 return must count cached activations as publications");
    Console.WriteLine($"[baseline] lod_roundtrip phase=Q1back uploadsDelta={r3.uploadsDelta} quantMissesDelta={r3.missesDelta} quantHitsDelta={r3.hitsDelta} publishes={r3.publishes} ms={r3.ms:F1}");
}

// D) foliage_boundary
{
    var chunks = new List<TerrainReadChunk>(32);
    for (int i = 0; i < 32; i++) chunks.Add(SubdividedChunk(i));
    var uploads = new List<Resource>();
    var foliageApplied = new HashSet<Resource>();
    using var work = Work(uploads, foliage: (regions, origin, density) =>
    {
        return new Dictionary<string, FoliageMeshData> { ["leaf"] = MakeFoliage() };
    }, applyFoliage: (resource, data) =>
    {
        Require(data.Count > 0, "foliage scenario must produce geometry");
        foliageApplied.Add(resource);
        return true;
    }, foliageDensity: 1f);
    Func<Task> settle = async () =>
    {
        for (int i = 0; i < 30; i++)
        {
            work.Tick(1, chunks, _ => 0f, workerLimit: 4, uploadLimit: 8, releaseLimit: 12);
            await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(10));
            // WaitForBuildsAsync resolves the jobs; a following tick applies completed foliage and
            // drains their entries before the boundary phases start moving the camera.
            work.Tick(1, chunks, _ => 0f, workerLimit: 4, uploadLimit: 8, releaseLimit: 12);
            if (work.PendingCount == 0 && work.PendingFoliageCount == 0
                && work.Drawables.Count() == chunks.Count
                && work.Drawables.All(d => foliageApplied.Contains(d.Graphics))) return;
        }
        throw new InvalidOperationException("Foliage scenario did not settle");
    };
    work.SetFoliagePolicy(true, 1f, Vector3.Zero, 64f);
    await settle();
    int u1 = uploads.Count;
    long s0 = work.ScheduledBuilds;
    long f0 = work.FoliageBuilds;
    Require(f0 > 0 && foliageApplied.Count >= chunks.Count, "initial foliage must build and apply");
    // out
    work.SetFoliagePolicy(true, 1f, new Vector3(10000, 0, 0), 64f);
    await settle();
    int uOut = uploads.Count - u1;
    // back
    work.SetFoliagePolicy(true, 1f, Vector3.Zero, 64f);
    await settle();
    int uBack = uploads.Count - (u1 + uOut);
    Console.WriteLine($"[baseline] foliage_boundary uploads_U1={u1} out_delta={uOut} back_delta={uBack} scheduledBuildsDelta={work.ScheduledBuilds - s0} foliageBuilds={f0} foliageBuildsDelta={work.FoliageBuilds - f0} applied={foliageApplied.Count} pendingFoliage={work.PendingFoliageCount}");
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
    // Model a horizontal view cone plus a small always-demanded background radius.
    float? ViewPriority(TerrainReadChunk chunk, Vector3 position, Vector3 forward)
    {
        var offset = chunk.Region.Origin + new Vector3(chunk.Region.Size * 0.5f) - position;
        float distanceSquared = offset.LengthSquared();
        return distanceSquared <= 4f || Vector3.Dot(Vector3.Normalize(offset), forward) >= 0.5f
            ? -distanceSquared : null;
    }
    Func<Vector3, Vector3, int> settle = (position, forward) =>
    {
        int ticks = 0;
        for (; ticks < 40; ticks++)
        {
            work.Tick(1, chunks, chunk => ViewPriority(chunk, position, forward),
                workerLimit: 4, uploadLimit: 8, releaseLimit: 12);
            try { work.WaitForBuildsAsync().Wait(TimeSpan.FromSeconds(10)); } catch { }
            if (work.PendingCount == 0 && uploads.Count > 0) break;
        }
        return ticks;
    };
    settle(Vector3.Zero, Vector3.UnitZ);
    int uploads0 = uploads.Count;
    long sched0 = work.ScheduledBuilds;
    var demandSets = new HashSet<string>();
    // Rotate through a full turn at the same position, then walk a few world units back and forth.
    for (int i = 0; i < 36; i++)
    {
        float angle = i * MathF.PI / 18f;
        var forward = new Vector3(MathF.Sin(angle), 0, MathF.Cos(angle));
        work.Tick(1, chunks, chunk => ViewPriority(chunk, Vector3.Zero, forward),
            workerLimit: 4, uploadLimit: 8, releaseLimit: 12);
        demandSets.Add(string.Join(",", chunks.Where(c => work.IsDemanded(c.Coord)).Select(c => c.Coord.X)));
    }
    Require(demandSets.Count > 1, "rotation must change actual demanded coordinates");
    Console.WriteLine($"[baseline] rotation demand_sets={demandSets.Count}");
    for (int i = 0; i < 40; i++)
    {
        var position = new Vector3(i % 8, 0, i % 4);
        work.Tick(1, chunks, chunk => ViewPriority(chunk, position, Vector3.UnitX),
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
            Require(corpus[ni].Coord == new OctreeChunkCoord(d, 0, e),
                "corpus neighbor lookup must follow insertion order");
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
    Require(seg2 + seg4 + seg8 > 0, "warped corpus must emit tessellated patches");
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
            {
                node.AddCornerDisplacement(OctreeCorner.TopLeftFront, new Vector3(0, 0.18f, 0));
                Require(OctreeCellGeometry.Face(node, Vector3.Zero, 1f, OctreeFace.Top).Segments() > 1,
                    "warped top patch must be noncoplanar and subdivided");
            }
            if (((wx * 13) + (wz * 7)) % 5 == 0)
                node.AddCornerDisplacement(OctreeCorner.TopRightBack, new Vector3(0.12f, 0, 0));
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

// H) persistent_cache_cold_vs_warm
{
    // A fixed filename in the working directory let leftovers from an earlier (or interrupted)
    // run seed the "cold" stage, so every run now owns its own directory.
    string tempDir = Path.Combine(Path.GetTempPath(), "lunarray-probe-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDir);
    try
    {
        string cachePath = Path.Combine(tempDir, "cache.bin");
        const int tickBudget = 400;
        var buildTimeout = TimeSpan.FromSeconds(30);

        var chunks = new List<TerrainReadChunk>(48);
        for (int i = 0; i < 48; i++) chunks.Add(SubdividedChunk(i));

        string[] warmFoliageGets = [];
        long warmTerrainDecodes = 0;
        string[] warmFoliageHits = [];

        // A stage only counts as finished when it is genuinely idle: no pending work, every chunk
        // drawn, every chunk's foliage applied, and every currently drawn representation (not just
        // some retired one) carrying its foliage. The drawable check matters because a rebuild
        // replaces the representation that was applied, so a global counter alone could declare a
        // stage settled while its final representation still had no foliage.
        bool Settled(TerrainRenderWork<Resource> work, Func<long> foliageApplied, HashSet<Resource> applied) =>
            work.PendingCount == 0 && work.Drawables.Count() == chunks.Count
            && foliageApplied() >= chunks.Count
            && work.Drawables.All(d => applied.Contains(d.Graphics));

        void ReportUnsettled(string stage, int ticks, int pending, int drawables, long foliageApplied) =>
            Console.Error.WriteLine($"[baseline] persistent_cache stage={stage} FAILED unsettled ticks={ticks}/{tickBudget} pending={pending} drawables={drawables}/{chunks.Count} foliageApplied={foliageApplied}/{chunks.Count}");

        async Task<(bool Settled, int Ticks, double ElapsedMs, double P95TickMs, long Scheduled, long Representations,
            long CacheHits, long CacheMisses, long QuantMisses, long FoliageBuilds, long FoliageApplied,
            int Drawables, int Pending, long ManagedBytes, long WorkingSetBytes,
            long StoreHits, long StoreMisses, long StoreWrites)> Run(bool useWarmStore)
        {
            // await using disposes the store on any throw (a build timeout must not leave the cache
            // file locked); the explicit DisposeAsync below is what lets metrics be read after drain.
            await using PersistentFileStore? probeStore = useWarmStore ? new PersistentFileStore(cachePath) : null;
            // A store indexes asynchronously. Submitting the first tick before the index is
            // published turns every lookup into a miss and silently invalidates the warm run.
            if (probeStore is not null)
            {
                await probeStore.Ready.WaitAsync(buildTimeout);
                if (!probeStore.ReadyState)
                    throw new InvalidOperationException("warm store failed to initialize its index");
            }
            long foliageBuilderCalls = 0;
            long foliageApplied = 0;
            var appliedResources = new HashSet<Resource>();
            var uploads = new List<Resource>();
            using var work = Work(uploads,
                quality: (_, _) => new RenderQuality(2, 1f),
                foliage: (_, _, _) =>
                {
                    Interlocked.Increment(ref foliageBuilderCalls);
                    return new Dictionary<string, FoliageMeshData> { ["grass"] = MakeFoliage() };
                },
                applyFoliage: (resource, _) =>
                {
                    appliedResources.Add(resource);
                    Interlocked.Increment(ref foliageApplied);
                    return true;
                },
                foliageDensity: 1f,
                persistentStore: probeStore,
                contentFingerprint: "probe-content-v1",
                foliageContentFingerprint: "probe-foliage-v1");
            work.SetFoliagePolicy(true, 1f, Vector3.Zero, 1000f);
            var tickTimes = new List<double>(128);
            int ticks = 0;
            bool settled = false;
            var sw = Stopwatch.StartNew();
            while (ticks < tickBudget)
            {
                var tsw = Stopwatch.StartNew();
                work.Tick(1, chunks, _ => 0f, workerLimit: 4, uploadLimit: 8, releaseLimit: 12);
                // No catch: an aggregate build failure or a wait timeout is a probe failure, and a
                // thrown exception is a better outcome than a silently unsettled "successful" run.
                await work.WaitForBuildsAsync().WaitAsync(buildTimeout);
                tsw.Stop();
                tickTimes.Add(tsw.Elapsed.TotalMilliseconds);
                ticks++;
                if (Settled(work, () => Interlocked.Read(ref foliageApplied), appliedResources))
                {
                    settled = true;
                    break;
                }
            }
            sw.Stop();
            tickTimes.Sort();
            double p95 = tickTimes.Count == 0 ? 0 : tickTimes[Math.Min(tickTimes.Count - 1, (int)(tickTimes.Count * 0.95))];
            // Work-owned counters are snapshotted before Dispose() clears the draw list and caches.
            int drawables = work.Drawables.Count();
            int pending = work.PendingCount;
            long scheduled = work.ScheduledBuilds;
            long representations = work.RepresentationsBuilt;
            long cacheHits = work.CacheHits;
            long cacheMisses = work.CacheMisses;
            long quantMisses = work.DerivedCache.Misses;
            long builds = Interlocked.Read(ref foliageBuilderCalls);
            long applied = Interlocked.Read(ref foliageApplied);
            long managed = GC.GetTotalMemory(false);
            long workingSet = Process.GetCurrentProcess().WorkingSet64;
            // Stop the producers first so no store write is accepted after the store closes.
            work.Dispose();
            // DisposeAsync drains both store lanes (including fire-and-forget product writes that
            // were still queued when the work graph settled), so counters are read afterwards.
            (long Hits, long Misses, long Writes) storeMetrics = (0L, 0L, 0L);
            if (probeStore is not null)
            {
                await probeStore.DisposeAsync();
                storeMetrics = probeStore.Metrics;
                warmTerrainDecodes = work.PersistentTerrainDecodes;
                warmFoliageGets = probeStore.GetKeys.Keys.Where(k => k.StartsWith("463A")).ToArray();
                warmFoliageHits = probeStore.HitKeys.Keys.Where(k => k.StartsWith("463A")).ToArray();
            }
            return (settled, ticks, sw.Elapsed.TotalMilliseconds, p95, scheduled, representations, cacheHits,
                cacheMisses, quantMisses, builds, applied, drawables, pending, managed, workingSet,
                storeMetrics.Hits, storeMetrics.Misses, storeMetrics.Writes);
        }

        // Cold population run with no store: the baseline the warm run is compared against.
        var cold = await Run(false);
        if (!cold.Settled)
        {
            ReportUnsettled("cold", cold.Ticks, cold.Pending, cold.Drawables, cold.FoliageApplied);
            return 1;
        }

        // Seed cache by running once with a store.
        long seedFoliageApplied = 0;
        (long Hits, long Misses, long Writes) seedMetrics;
        string[] seedPutKeys;
        {
            await using var store = new PersistentFileStore(cachePath);
            var uploads = new List<Resource>();
            var seedAppliedResources = new HashSet<Resource>();
            using var work = Work(uploads,
                quality: (_, _) => new RenderQuality(2, 1f),
                foliage: (_, _, _) => new Dictionary<string, FoliageMeshData> { ["grass"] = MakeFoliage() },
                applyFoliage: (resource, _) =>
                {
                    seedAppliedResources.Add(resource);
                    Interlocked.Increment(ref seedFoliageApplied);
                    return true;
                },
                foliageDensity: 1f,
                persistentStore: store,
                contentFingerprint: "probe-content-v1",
                foliageContentFingerprint: "probe-foliage-v1");
            work.SetFoliagePolicy(true, 1f, Vector3.Zero, 1000f);
            int seedTicks = 0;
            bool seedSettled = false;
            while (seedTicks < tickBudget)
            {
                work.Tick(1, chunks, _ => 0f, workerLimit: 4, uploadLimit: 8, releaseLimit: 12);
                await work.WaitForBuildsAsync().WaitAsync(buildTimeout);
                seedTicks++;
                if (Settled(work, () => Interlocked.Read(ref seedFoliageApplied), seedAppliedResources))
                {
                    seedSettled = true;
                    break;
                }
            }
            int seedPending = work.PendingCount;
            int seedDrawables = work.Drawables.Count();
            long seedApplied = Interlocked.Read(ref seedFoliageApplied);
            work.Dispose();
            // The seed stage is only useful if its products actually committed to disk, and only
            // DisposeAsync drains the accepted writes, so both metrics and keys are read after it.
            await store.DisposeAsync();
            // Put bookkeeping runs in continuations that the async completion may not have run yet.
            await store.PendingObservers;
            seedMetrics = store.Metrics;
            seedPutKeys = store.PutKeys.Keys.ToArray();
            if (!seedSettled)
            {
                ReportUnsettled("seed", seedTicks, seedPending, seedDrawables, seedApplied);
                return 1;
            }
            if (seedMetrics.Writes <= 0 || seedPutKeys.Length == 0)
            {
                Console.Error.WriteLine($"[baseline] persistent_cache stage=seed FAILED committedWrites={seedMetrics.Writes} committedKeys={seedPutKeys.Length} (seed must commit products for the warm stage to hit)");
                return 1;
            }
        }
        long diskSize = File.Exists(cachePath) ? new FileInfo(cachePath).Length : 0;

        var warm = await Run(true);
        if (!warm.Settled)
        {
            ReportUnsettled("warm", warm.Ticks, warm.Pending, warm.Drawables, warm.FoliageApplied);
            return 1;
        }
        // Warm must be served from the seed file: a decoded terrain product plus no foliage rebuilds.
        // A foliage-only hit is not enough: the terrain can be rebuilt and still reuse foliage.
        if (warmTerrainDecodes <= 0 || warm.FoliageBuilds != 0)
        {
            var seedFoliageKeys = seedPutKeys.Where(k => k.StartsWith("463A")).ToHashSet();
            int matchedSeedFoliage = warmFoliageGets.Count(seedFoliageKeys.Contains);
            Console.Error.WriteLine($"[baseline] persistent_cache stage=warm FAILED terrainDecodes={warmTerrainDecodes} persistentStoreHits={warm.StoreHits} persistentStoreMisses={warm.StoreMisses} foliageBuilds={warm.FoliageBuilds} seedWrites={seedMetrics.Writes} seedFoliagePut={seedFoliageKeys.Count} warmFoliageGet={warmFoliageGets.Length} warmFoliageHit={warmFoliageHits.Length} matchedSeedPut={matchedSeedFoliage} (warm must reuse terrain products from the seed file and rebuild no foliage)");
            return 1;
        }
        long diskSizeAfter = File.Exists(cachePath) ? new FileInfo(cachePath).Length : 0;

        Console.WriteLine($"[baseline] persistent_cache cold elapsed_ms={cold.ElapsedMs:F1} p95_tick_ms={cold.P95TickMs:F3} ticks={cold.Ticks} scheduledBuilds={cold.Scheduled} representations={cold.Representations} cacheHits={cold.CacheHits} cacheMisses={cold.CacheMisses} quantMisses={cold.QuantMisses} foliageBuilds={cold.FoliageBuilds} foliageApplied={cold.FoliageApplied} drawables={cold.Drawables} pending={cold.Pending} managedMB={cold.ManagedBytes / 1048576.0:F1} workingSetMB={cold.WorkingSetBytes / 1048576.0:F1}");
        Console.WriteLine($"[baseline] persistent_cache warm elapsed_ms={warm.ElapsedMs:F1} terrainDecodes={warmTerrainDecodes} p95_tick_ms={warm.P95TickMs:F3} ticks={warm.Ticks} scheduledBuilds={warm.Scheduled} representations={warm.Representations} cacheHits={warm.CacheHits} cacheMisses={warm.CacheMisses} quantMisses={warm.QuantMisses} foliageBuilds={warm.FoliageBuilds} foliageApplied={warm.FoliageApplied} drawables={warm.Drawables} pending={warm.Pending} managedMB={warm.ManagedBytes / 1048576.0:F1} workingSetMB={warm.WorkingSetBytes / 1048576.0:F1}");
        Console.WriteLine($"[baseline] persistent_cache avoided scheduledBuilds={cold.Scheduled - warm.Scheduled} persistentStoreHits={warm.StoreHits} persistentStoreMisses={warm.StoreMisses} persistentStoreWrites={warm.StoreWrites} diskBytes={diskSizeAfter} (coldDiskBytes={diskSize})");
        Console.WriteLine($"[baseline] persistent_cache seed store hits={seedMetrics.Hits} misses={seedMetrics.Misses} writes={seedMetrics.Writes} foliageApplied={seedFoliageApplied}");
        {
            var seedFoliage = seedPutKeys.Where(k => k.StartsWith("463A")).ToHashSet();
            int matched = warmFoliageGets.Count(seedFoliage.Contains);
            Console.WriteLine($"[baseline] persistent_cache foliage keys seedPut={seedFoliage.Count} warmGet={warmFoliageGets.Length} warmHit={warmFoliageHits.Length} matchedSeedPut={matched}");
            Console.WriteLine($"[baseline] persistent_cache seed put total={seedPutKeys.Length} T={seedPutKeys.Count(k => k.StartsWith("543A"))} F={seedFoliage.Count} Q={seedPutKeys.Count(k => k.StartsWith("513A"))} other={seedPutKeys.Count(k => !k.StartsWith("543A") && !k.StartsWith("463A") && !k.StartsWith("513A"))}");
            if (matched == 0 && seedFoliage.Count > 0 && warmFoliageGets.Length > 0)
                Console.WriteLine($"[baseline] persistent_cache foliage key examples seed={seedFoliage.First()[..48]} warm={warmFoliageGets[0][..48]}");
        }
    }
    finally
    {
        try
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[baseline] persistent_cache cleanup failed dir={tempDir} error={ex.GetType().Name}: {ex.Message}");
        }
    }
}

// I) persistent_mixed_read_write: does a write backlog delay reads?
{
    // Own directory, deleted afterwards: the measured file must not linger next to a source tree
    // or be shared with the cold/warm cache file above.
    string tempDir = Path.Combine(Path.GetTempPath(), "lunarray-probe-mixed-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDir);
    try
    {
        string full = Path.Combine(tempDir, "mixed.bin");
        var store = new BinaryProductStore(full, 64L * 1024 * 1024);
        try
        {
            await store.Initialization;

            static byte[] Payload(int seed, int size)
            {
                var bytes = new byte[size];
                new Random(seed).NextBytes(bytes);
                return bytes;
            }
            static byte[] Key(string text) => System.Text.Encoding.UTF8.GetBytes(text);

            const int KeyCount = 256;
            for (int wave = 0; wave < KeyCount / 16; wave++)
            {
                var pending = new List<Task<bool>>(16);
                for (int i = 0; i < 16; i++)
                {
                    int id = (wave * 16) + i;
                    if (!store.TryPut(Key("mix/" + id), Payload(id, 8 * 1024), out var put))
                        throw new InvalidOperationException("preload write rejected");
                    pending.Add(put);
                }
                foreach (var put in pending)
                    if (!await put) throw new InvalidOperationException("preload write failed");
            }

            async Task<(double AvgUs, double P95Us, double P99Us, int Misses, long Commits)> Measure(
                int reads, Task? background, Task? writeAdmitted = null, Action? readsComplete = null)
            {
                // Admission, not Task.Run ordering, is what puts the reader under load: samples only
                // start once a write is already sitting in the store's write lane.
                var samples = new double[reads];
                Exception? primary = null;
                long commits = 0;
                try
                {
                    if (writeAdmitted is not null) await writeAdmitted;
                    long commitsBefore = store.WriteCommits;
                    for (int i = 0; i < reads; i++)
                    {
                        long start = Stopwatch.GetTimestamp();
                        if (!store.TryGet(Key("mix/" + (i % KeyCount)), out var get))
                            throw new InvalidOperationException("read rejected");
                        var value = await get;
                        samples[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                        // Every measured key was committed by the preload, so a miss means the
                        // measurement itself is invalid rather than a cache-population artefact.
                        if (value is null)
                            throw new InvalidOperationException($"mixed read miss at mix/{i % KeyCount} (preloaded, expected a hit)");
                    }
                    commits = store.WriteCommits - commitsBefore;
                }
                catch (Exception ex)
                {
                    primary = ex;
                    throw;
                }
                finally
                {
                    // Release the writer only after the last sample so it keeps overlapping writes
                    // with the whole sampling window, and join it here so a read failure can never
                    // leave the background writer submitting into a store that is about to close.
                    readsComplete?.Invoke();
                    if (background is not null)
                    {
                        try { await background.ConfigureAwait(false); }
                        catch when (primary is not null) { /* keep the read failure primary */ }
                    }
                }
                Array.Sort(samples);
                static double P(double[] values, double q) =>
                    values.Length == 0 ? 0 : values[Math.Min(values.Length - 1, (int)(values.Length * q))];
                return (samples.Average(), P(samples, 0.95), P(samples, 0.99), 0, commits);
            }

            var idle = await Measure(512, null);

            // Render workers finish in bursts, so issue writes in waves: this is what a batch can
            // coalesce. The writer signals after its first accepted TryPut so the read samples can
            // only start with a write already admitted to the same store, and it keeps submitting
            // while the reads are sampled so at least one commit overlaps the measured window.
            int sampling = 1;
            var firstWriteAdmitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var writer = Task.Run(async () =>
            {
                try
                {
                    bool signalled = false;
                    for (int wave = 0; wave < 12 || Volatile.Read(ref sampling) != 0; wave++)
                    {
                        var pending = new List<Task<bool>>(16);
                        for (int i = 0; i < 16; i++)
                        {
                            int id = (wave * 16) + i;
                            if (!store.TryPut(Key("mix/w" + id), Payload(5000 + id, 12 * 1024), out var put))
                                throw new InvalidOperationException("background write rejected");
                            if (!signalled)
                            {
                                signalled = true;
                                firstWriteAdmitted.TrySetResult();
                            }
                            pending.Add(put);
                        }
                        foreach (var put in pending)
                            if (!await put) throw new InvalidOperationException("background write failed");
                    }
                }
                catch (Exception ex)
                {
                    // Never leave the reader waiting for an admission that can no longer happen.
                    firstWriteAdmitted.TrySetException(ex);
                    throw;
                }
            });
            var mixed = await Measure(512, writer, firstWriteAdmitted.Task, () => Volatile.Write(ref sampling, 0));
            if (mixed.Commits == 0)
            {
                Console.Error.WriteLine("[baseline] persistent_mixed FAILED no write committed while reads were sampled (mixed phase would report idle latency as under_writes)");
                return 1;
            }

            // DisposeAsync drains both lanes. Reading metrics before that undercounts the commits
            // the background writer already had in flight.
            await store.DisposeAsync();
            var m = store.Metrics;
            static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
            static double PerOp(long ticks, long ops) => ops <= 0 ? 0 : Ms(ticks) / ops;
            double perRecordMs = m.WriteBatchRecords <= 0 ? 0 : Ms(m.WriteExecTicks) / m.WriteBatchRecords;
            Console.WriteLine($"[baseline] persistent_mixed idle avg_us={idle.AvgUs:F1} p95_us={idle.P95Us:F1} p99_us={idle.P99Us:F1} misses={idle.Misses}");
            Console.WriteLine($"[baseline] persistent_mixed under_writes avg_us={mixed.AvgUs:F1} p95_us={mixed.P95Us:F1} p99_us={mixed.P99Us:F1} misses={mixed.Misses} commits={mixed.Commits}");
            Console.WriteLine($"[baseline] persistent_mixed store read_wait_ms={PerOp(m.ReadWaitTicks, m.ReadOperations):F3} read_exec_ms={PerOp(m.ReadExecTicks, m.ReadOperations):F3}"
                + $" write_wait_ms={PerOp(m.WriteWaitTicks, m.WriteOperations):F3} write_exec_ms={PerOp(m.WriteExecTicks, m.WriteOperations):F3}"
                + $" commit_ms={PerOp(m.WriteCommitTicks, m.WriteBatches):F3} batches={m.WriteBatches}"
                + $" avg_batch={(m.WriteBatches <= 0 ? 0 : (double)m.WriteBatchRecords / m.WriteBatches):F1}"
                + $" per_record_ms={perRecordMs:F2} disk_kb={store.DiskUsageBytes / 1024}");
        }
        finally
        {
            await store.DisposeAsync();
        }
    }
    finally
    {
        try
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[baseline] persistent_mixed cleanup failed dir={tempDir} error={ex.GetType().Name}: {ex.Message}");
        }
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
