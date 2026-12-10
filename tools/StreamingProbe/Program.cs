using System.Diagnostics;
using System.Numerics;
using LunarRay.Assets;
using LunarRay.Core;
using LunarRay.Core.Renderer;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.Core.World.Streaming;
using LunarRay.FileSystem;
using Raylib_cs;

var current = new DirectoryInfo(AppContext.BaseDirectory);
while (current is not null)
{
    var packageAssets = Path.Combine(current.FullName, "package", "Assets");
    if (Directory.Exists(packageAssets))
    {
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", packageAssets));
        break;
    }
    current = current.Parent!;
}

var registry = WorldContentRegistry.LoadFromAssetsVfs();
var catalog = BiomeAssetCatalog.LoadFromAssetsVfs();
var templates = TemplateAssetCatalog.LoadFromAssetsVfs();
var stamps = StampAssetCatalog.LoadFromAssetsVfs();
OctreeBiomeTerrainGenerator.ConfigureWorldScale(256, 85f);
var provider = new OrganicBiomeProvider(catalog.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray(), cellSize: 256, seed: 1337);

int radius = args.Length > 0 && int.TryParse(args[0], out var r) ? Math.Clamp(r, 1, 24) : 6;
int flightFrames = args.Length > 1 && int.TryParse(args[1], out var ff) ? Math.Clamp(ff, 0, 600) : 120;
int phaseMax = args.Length > 2 && int.TryParse(args[2], out var pm) ? Math.Clamp(pm, 60, 36000) : 5400;
bool withGpu = args.Contains("--gpu");
bool initialOnly = args.Contains("--initial-only");
bool coverage = args.Contains("--coverage");
const float chunkSize = 16f;
var initialFocus = new Vector3(0f, 100f, 0f);
var camera = new Camera3D
{
    Position = initialFocus,
    Target = initialFocus + new Vector3(1f, -0.3f, 0f),
    Up = Vector3.UnitY,
    FovY = 60f,
    Projection = CameraProjection.Perspective,
};
if (withGpu)
{
    Raylib.SetConfigFlags(ConfigFlags.HiddenWindow);
    Raylib.InitWindow(960, 540, "LunarRay streaming probe");
}
TaskManager.Start(60, 0);
Console.WriteLine($"Workers={TaskManager.BackgroundWorkerCount} radius={radius}");

var streamer = new OctreeChunkStreamer
{
    ChunkResolution = 16,
    CellSize = 1f,
    LoadRadius = radius,
    MinStreamChunkY = 0,
    MaxStreamChunkY = 15,
    BiomeProvider = provider,
    ContentRegistry = registry,
    SmoothTerrainNormals = true,
    FoliageEnabled = true,
    ShowWater = true,
    EnableFluidSimulation = false,
    TerrainLodEnabled = args.Contains("--lod"),
};
streamer.ConfigureStreamingWorld(catalog, templates, 1337, 4, stamps);
if (coverage)
{
    initialFocus = new Vector3(24f, streamer.SampleTerrainHeightAt(24f, 24f) + 2f, 24f);
    camera.Position = initialFocus;
    camera.Target = initialFocus + new Vector3(1f, -0.06f, 0f);
}

var clock = Stopwatch.StartNew();
double nextFrame = 0;
double lastUpdateMs;
void Frame()
{
    var updateStart = Stopwatch.GetTimestamp();
    streamer.Update(1f / 60f);
    lastUpdateMs = Stopwatch.GetElapsedTime(updateStart).TotalMilliseconds;
    if (withGpu)
    {
        streamer.UpdateFrustumVisibility(camera, 16f / 9f);
        Raylib.BeginDrawing();
        Raylib.ClearBackground(Color.Black);
        Raylib.BeginMode3D(camera);
        streamer.Draw(1f / 60f);
        Raylib.EndMode3D();
        Raylib.EndDrawing();
    }
    nextFrame += 1.0 / 60.0;
    double wait = nextFrame - clock.Elapsed.TotalSeconds;
    if (wait > 0)
        Thread.Sleep(TimeSpan.FromMilliseconds(wait * 1000.0));
}

int CountState(IReadOnlyList<OctreeChunkStreamingState.ChunkRecord> snap, ChunkLifecycleState state)
    => snap.Count(r => r.State == state);

bool AnyUnfinished(IReadOnlyList<OctreeChunkStreamingState.ChunkRecord> snap)
    => snap.Any(r => r.State is ChunkLifecycleState.QueuedForLoad or ChunkLifecycleState.Generating
        or ChunkLifecycleState.Meshing or ChunkLifecycleState.PendingGpuUpload);

(double Median, double P95, double Max, int Count) Latency(DateTime since)
{
    var values = new List<double>();
    var snap = streamer.GetStreamingSnapshot();
    foreach (var r in snap)
    {
        if (r.State != ChunkLifecycleState.Active || r.FirstDemandedUtc is null || r.FirstPublishedUtc is null)
            continue;
        if (r.FirstDemandedUtc < since)
            continue;
        double ms = (r.FirstPublishedUtc.Value - r.FirstDemandedUtc.Value).TotalMilliseconds;
        if (ms >= 0) values.Add(ms);
    }
    values.Sort();
    if (values.Count == 0) return (0, 0, 0, 0);
    double pct(double p) => values[Math.Clamp((int)MathF.Floor((float)(values.Count * p)), 0, values.Count - 1)];
    return (pct(0.5), pct(0.95), values[^1], values.Count);
}

(double Median, double P95, double Max, int Count) NearLatency(DateTime since, Vector3 focus, int radiusChunks)
{
    var focusChunk = OctreeChunkCoord.FromWorldPosition(focus, chunkSize);
    var values = new List<double>();
    foreach (var r in streamer.GetStreamingSnapshot())
    {
        if (r.State != ChunkLifecycleState.Active || r.FirstDemandedUtc is null || r.FirstPublishedUtc is null)
            continue;
        if (r.FirstDemandedUtc < since)
            continue;
        int dx = Math.Abs(r.Coord.X - focusChunk.X), dy = Math.Abs(r.Coord.Y - focusChunk.Y), dz = Math.Abs(r.Coord.Z - focusChunk.Z);
        if (Math.Max(dx, Math.Max(dy, dz)) > radiusChunks)
            continue;
        double ms = (r.FirstPublishedUtc.Value - r.FirstDemandedUtc.Value).TotalMilliseconds;
        if (ms >= 0) values.Add(ms);
    }
    values.Sort();
    if (values.Count == 0) return (0, 0, 0, 0);
    double pct(double p) => values[Math.Clamp((int)MathF.Floor((float)(values.Count * p)), 0, values.Count - 1)];
    return (pct(0.5), pct(0.95), values[^1], values.Count);
}

(double GenMedian, double MeshMedian, int Count) QueueWaits(DateTime since)
{
    var gen = new List<double>();
    var mesh = new List<double>();
    foreach (var r in streamer.GetStreamingSnapshot())
    {
        if (r.FirstDemandedUtc is null || r.FirstDemandedUtc < since)
            continue;
        DateTime? generatedAt = null;
        foreach (var t in r.StateTransitions)
        {
            if (t.UtcTimestamp < r.FirstDemandedUtc)
                continue;
            if (t.To == ChunkLifecycleState.Generating && gen.Count >= 0)
            {
                // Only the first generating transition of this demand period.
            }
            if (t.To == ChunkLifecycleState.Generated)
                generatedAt ??= t.UtcTimestamp;
            if (t.To == ChunkLifecycleState.Meshing)
            {
                DateTime from = generatedAt ?? r.FirstDemandedUtc.Value;
                mesh.Add(Math.Max(0, (t.UtcTimestamp - from).TotalMilliseconds));
                break;
            }
        }
        foreach (var t in r.StateTransitions)
        {
            if (t.UtcTimestamp < r.FirstDemandedUtc)
                continue;
            if (t.To == ChunkLifecycleState.Generating)
            {
                gen.Add(Math.Max(0, (t.UtcTimestamp - r.FirstDemandedUtc.Value).TotalMilliseconds));
                break;
            }
        }
    }
    gen.Sort();
    mesh.Sort();
    static double Med(List<double> v) => v.Count == 0 ? 0 : v[v.Count / 2];
    return (Med(gen), Med(mesh), gen.Count + mesh.Count);
}

(double Median, int Count) DirectionalLatency(DateTime since, Vector3 focus, bool front)
{
    var focusChunk = OctreeChunkCoord.FromWorldPosition(focus, chunkSize);
    var values = new List<double>();
    foreach (var r in streamer.GetStreamingSnapshot())
    {
        if (r.State != ChunkLifecycleState.Active || r.FirstDemandedUtc is null || r.FirstPublishedUtc is null)
            continue;
        if (r.FirstDemandedUtc < since)
            continue;
        int dx = r.Coord.X - focusChunk.X;
        if ((front && dx < 2) || (!front && dx > -2))
            continue;
        double ms = (r.FirstPublishedUtc.Value - r.FirstDemandedUtc.Value).TotalMilliseconds;
        if (ms >= 0) values.Add(ms);
    }
    values.Sort();
    if (values.Count == 0) return (0, 0);
    return (values[values.Count / 2], values.Count);
}

void Phase(string name, DateTime since, int maxFrames, out int framesRun, Vector3? focusHint = null)
{
    int stable = 0;
    int frame = 0;
    int maxQueue = 0;
    int maxPendingLoads = 0;
    int maxInFlightStates = 0;
    long genActiveSum = 0;
    long meshActiveSum = 0;
    int genActiveMax = 0;
    int meshActiveMax = 0;
    double updateSum = 0;
    double updateMax = 0;
    int updateMaxFrame = 0;
    int genDoneBefore = streamer.GenerationCompletionCount;
    int meshDoneBefore = streamer.MeshCompletionCount;
    long genTicksBefore = streamer.GenerationExecutionTicks;
    long meshTicksBefore = streamer.MeshExecutionTicks;
    var phaseClock = Stopwatch.StartNew();
    while (frame < maxFrames)
    {
        Frame();
        frame++;
        var snap = streamer.GetStreamingSnapshot();
        int genActive = streamer.ActiveGenerationTaskCount;
        int meshActive = streamer.ActiveMeshTaskCount;
        genActiveSum += genActive;
        meshActiveSum += meshActive;
        updateSum += lastUpdateMs;
        if (lastUpdateMs > updateMax) { updateMax = lastUpdateMs; updateMaxFrame = frame; }
        genActiveMax = Math.Max(genActiveMax, genActive);
        meshActiveMax = Math.Max(meshActiveMax, meshActive);
        maxQueue = Math.Max(maxQueue, TaskManager.PendingBackgroundCount);
        maxPendingLoads = Math.Max(maxPendingLoads, streamer.PendingLoadCount);
        maxInFlightStates = Math.Max(maxInFlightStates, snap.Count(r => r.State is ChunkLifecycleState.Generating or ChunkLifecycleState.Meshing or ChunkLifecycleState.PendingGpuUpload));
        if (coverage && (frame == 1 || frame % 120 == 0))
        {
            var visible = streamer.GetVisiblePipelineStats();
            Console.WriteLine($"[coverage] t={phaseClock.Elapsed.TotalSeconds:F1}s drawn={visible.Drawn} " +
                $"generation={visible.AwaitingGeneration}+{visible.Generating} mesh={visible.AwaitingMesh}+{visible.Meshing} " +
                $"upload={visible.AwaitingUpload} culled={visible.PublishedNotDrawn} inBandNotRequested={visible.NotDemandedInBand} " +
                $"discovery={streamer.DemandDiscoveryPending} totalWaiting={streamer.PendingGenerationDemandCount}");
        }
        bool quiet = !streamer.DemandDiscoveryPending && streamer.PendingLoadCount == 0
            && TaskManager.PendingBackgroundCount == 0 && !AnyUnfinished(snap);
        stable = quiet ? stable + 1 : 0;
        if (stable >= 20)
            break;
    }
    double phaseSeconds = Math.Max(0.001, phaseClock.Elapsed.TotalSeconds);
    int genDone = streamer.GenerationCompletionCount - genDoneBefore;
    int meshDone = streamer.MeshCompletionCount - meshDoneBefore;
    framesRun = frame;
    var s = streamer.GetStreamingSnapshot();
    var lat = Latency(since);
    var frontLat = focusHint is { } fl ? DirectionalLatency(since, fl, front: true) : (0, 0);
    var behindLat = focusHint is { } bl ? DirectionalLatency(since, bl, front: false) : (0, 0);
    Console.WriteLine($"[{name}] frames={frame} active={CountState(s, ChunkLifecycleState.Active)} worlds={streamer.LoadedChunkWorldCount} " +
        $"queueMax={maxQueue} queueNow={TaskManager.PendingBackgroundCount} pendingLoadMax={maxPendingLoads} " +
        $"genMeshUploadMax={maxInFlightStates}");
    Console.WriteLine($"[{name}] stages genActive={streamer.ActiveGenerationTaskCount} meshActive={streamer.ActiveMeshTaskCount} " +
        $"pendingUploads={streamer.PendingUploadCount} publishedMeshes={streamer.PublishedMeshChunkCount} " +
        $"pendingGen={streamer.PendingGenerationDemandCount} relevantWorld={streamer.RelevantWorldChunkCount} relevantMesh={streamer.RelevantMeshChunkCount} " +
        $"states g={CountState(s, ChunkLifecycleState.Generating)} gen={CountState(s, ChunkLifecycleState.Generated)} m={CountState(s, ChunkLifecycleState.Meshing)} p={CountState(s, ChunkLifecycleState.PendingGpuUpload)} a={CountState(s, ChunkLifecycleState.Active)} u={CountState(s, ChunkLifecycleState.Unloaded)} f={CountState(s, ChunkLifecycleState.Failed)}");
    Console.WriteLine($"[{name}] latency ms median={lat.Median:F1} p95={lat.P95:F1} max={lat.Max:F1} n={lat.Count}");
    if (frontLat.Item2 > 0 || behindLat.Item2 > 0)
        Console.WriteLine($"[{name}] directionLatencyMs +X median={frontLat.Item1:F1} n={frontLat.Item2} -X median={behindLat.Item1:F1} n={behindLat.Item2}");
    double workSeconds = (streamer.GenerationExecutionTicks - genTicksBefore) / (double)Stopwatch.Frequency
        + (streamer.MeshExecutionTicks - meshTicksBefore) / (double)Stopwatch.Frequency;
    double terrainCapacitySeconds = phaseSeconds * Math.Max(1, streamer.MaxConcurrentTerrainTasks);
    var waits = QueueWaits(since);
    Console.WriteLine($"[{name}] queueWaitMedMs gen={waits.GenMedian:F1} mesh={waits.MeshMedian:F1} samples={waits.Count} " +
        $"workSeconds={workSeconds:F1} terrainCapacitySeconds={terrainCapacitySeconds:F1} utilization={(workSeconds / terrainCapacitySeconds * 100.0):F0}%");
    Console.WriteLine($"[{name}] wall={phaseSeconds:F1}s genDone={genDone} ({genDone / phaseSeconds:F1}/s) meshDone={meshDone} ({meshDone / phaseSeconds:F1}/s) " +
        $"genAvgMs={streamer.AverageGenerationExecutionMs:F1} meshAvgMs={streamer.AverageMeshExecutionMs:F1} " +
        $"genActive avg={genActiveSum / (double)Math.Max(1, frame):F2} max={genActiveMax} meshActive avg={meshActiveSum / (double)Math.Max(1, frame):F2} max={meshActiveMax} " +
        $"workers={TaskManager.BackgroundWorkerCount} updateAvgMs={(updateSum / Math.Max(1, frame)):F2} updateMaxMs={updateMax:F1}@f{updateMaxFrame} gcMB={GC.GetTotalMemory(false) / (1024.0 * 1024.0):F0} dispatchedGen={streamer.GenerationDispatchedCount} dispatchedMesh={streamer.MeshDispatchedCount} " +
        $"cancelled={streamer.CancelledChunkWorkCount} superseded={streamer.SupersededChunkWorkCount}");
    if (focusHint is { } fh)
    {
        foreach (int rc in new[] { 1, 2, 4 })
        {
            var nearLat = NearLatency(since, fh, rc);
            if (nearLat.Count == 0)
                Console.WriteLine($"[{name}] near<={rc} n=0 (already resident; no new publication sampled)");
            else
                Console.WriteLine($"[{name}] near<={rc} median={nearLat.Median:F1} p95={nearLat.P95:F1} n={nearLat.Count}");
        }
    }
}

streamer.SetFocusPositions([initialFocus]);
streamer.SetDemandView(initialFocus, Vector3.Normalize(camera.Target - camera.Position), 60f, 16f / 9f, chunkSize * 16f);
var initialStart = DateTime.UtcNow;
Phase("initial", initialStart, phaseMax, out _, initialFocus);
if (withGpu)
    Console.WriteLine($"[initial] drawCalls={streamer.VisibleDrawCallCount} visible={streamer.GetVisiblePipelineStats()} timeToScreen={streamer.GetVisibleTimeToScreen()}");
if (initialOnly)
{
    TaskManager.Stop();
    if (withGpu) Raylib.CloseWindow();
    return;
}

// Retention hop: move five chunks away (outside load range, inside world retention), then return.
var hopAway = initialFocus + new Vector3(chunkSize * 5f, 0f, 0f);
streamer.SetFocusPositions([hopAway]);
Phase("hop-out", DateTime.UtcNow, 1800, out _);
var originChunkForHop = OctreeChunkCoord.FromWorldPosition(initialFocus, chunkSize);
var hopSnapshot = streamer.GetStreamingSnapshot();
int NearOrigin(OctreeChunkCoord c) => Math.Max(Math.Abs(c.X - originChunkForHop.X), Math.Max(Math.Abs(c.Y - originChunkForHop.Y), Math.Abs(c.Z - originChunkForHop.Z)));
int retainedWorldsNearOrigin = streamer.GetReplicationChunks().Count(c => NearOrigin(c.Coord) <= 2);
int activeNearOriginWhileAway = hopSnapshot.Count(r => r.State == ChunkLifecycleState.Active && NearOrigin(r.Coord) <= 2);
streamer.SetFocusPositions([initialFocus]);
Frame();
var returnSnapshot = streamer.GetStreamingSnapshot();
int activeNearOriginAfterReturnFrame = returnSnapshot.Count(r => r.State == ChunkLifecycleState.Active && NearOrigin(r.Coord) <= 2);
Console.WriteLine($"[hop] retainedWorldsNearOrigin={retainedWorldsNearOrigin} activeNearOriginWhileAway={activeNearOriginWhileAway} activeNearOriginAfterReturnFrame={activeNearOriginAfterReturnFrame}");
Phase("hop-back", DateTime.UtcNow, 1800, out _, initialFocus);

// Rapid flight: one chunk per frame along +X for 120 frames.
var flightStart = DateTime.UtcNow;
var focus = initialFocus;
for (int i = 0; i < flightFrames; i++)
{
    focus += new Vector3(chunkSize, 0f, 0f);
    streamer.SetFocusPositions([focus]);
    Frame();
}
var flightQueueMax = TaskManager.PendingBackgroundCount;
var flightPendingMax = streamer.PendingLoadCount;
Phase("flight-drain", flightStart, phaseMax, out var drainFrames, focus);
var finalSnap = streamer.GetStreamingSnapshot();
var finalFocusChunk = OctreeChunkCoord.FromWorldPosition(focus, chunkSize);
int obsoletePublished = finalSnap.Count(r =>
{
    if (r.State != ChunkLifecycleState.Active || r.FirstPublishedUtc is null || r.FirstPublishedUtc < flightStart) return false;
    int dx = r.Coord.X - finalFocusChunk.X;
    int dz = r.Coord.Z - finalFocusChunk.Z;
    return (dx * dx) + (dz * dz) > (radius + streamer.UnloadHysteresisChunks) * (radius + streamer.UnloadHysteresisChunks) + 1;
});
Console.WriteLine($"[flight] queueAtStop={flightQueueMax} pendingLoadsAtStop={flightPendingMax} drainFrames={drainFrames} obsoletePublished={obsoletePublished}");

// Revisit the start: retained chunks should not need regeneration.
var revisitStart = DateTime.UtcNow;
int retainedAtReturn = streamer.GetStreamingSnapshot().Count(r => r.Coord.X == 0 && r.Coord.Z == 0 && r.State == ChunkLifecycleState.Active);
streamer.SetFocusPositions([initialFocus]);
Phase("revisit", revisitStart, phaseMax, out _, initialFocus);
Console.WriteLine($"[revisit] retainedChunksAtStartColumn={retainedAtReturn}");

// Diagnostic-mode scenario: mark every resident chunk dirty, then dispatch 4/frame without waiting.
foreach (var coord in streamer.GetReplicationChunks().Select(c => c.Coord).ToArray())
    streamer.MarkChunkDirty(coord);
int dirtyAtStart = streamer.DirtyChunkCount;
int maxInflight = 0, maxQueue2 = 0;
for (int i = 0; i < 120; i++)
{
    Frame();
    maxInflight = Math.Max(maxInflight, streamer.PendingRemeshInFlightCount);
    maxQueue2 = Math.Max(maxQueue2, TaskManager.PendingBackgroundCount);
    if (i is 29 or 59 or 119)
        Console.WriteLine($"[diag-remesh] frame={i + 1} dirty={streamer.DirtyChunkCount} inFlight={streamer.PendingRemeshInFlightCount} queue={TaskManager.PendingBackgroundCount}");
}
Console.WriteLine($"[diag-remesh] dirtyStart={dirtyAtStart} dirtyEnd={streamer.DirtyChunkCount} maxInFlight={maxInflight} queueMax={maxQueue2}");

TaskManager.Stop();
if (withGpu) Raylib.CloseWindow();
Console.WriteLine("done");
