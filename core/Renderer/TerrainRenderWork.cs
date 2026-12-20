using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using LunarRay.Core.Mesher;
using LunarRay.Core.Persistence;
using LunarRay.Core.World;
using LunarRay.Core.World.Streaming;

namespace LunarRay.Core.Renderer;

/// <summary>
/// Render interest, representation selection and publication for terrain chunks.
///
/// <para>
/// Lifecycles are deliberately separate: residency, demand/ranking, requested quality, mesh
/// validity, the constructed-product cache, visibility and GPU ownership each change on their own
/// signal. Visibility and a requested-LOD change never invalidate a valid representation; they only
/// change which cached representation is selected. Only a real dependency change (source revision,
/// world/epoch, streamed mode, smooth normals) makes a product permanently invalid. A neighbour
/// change makes an incompatible seam representation temporarily unsuitable, not unusable: if the
/// previous neighbour configuration returns, the cached product is selected again.
/// </para>
///
/// <para>
/// Foliage is a separate product keyed to the representation it was built from. Foliage distance and
/// eligibility are scheduling/visibility concerns only; they never invalidate terrain geometry.
/// </para>
///
/// <para>
/// Owner-thread only. Workers receive immutable captures and may only touch the shared
/// <see cref="QuantizedSurfaceCache"/>; all publication, caching, eviction and GPU work happens in
/// <see cref="Tick"/> on the owner thread.
/// </para>
/// </summary>
internal sealed class TerrainRenderWork<T> : IDisposable where T : IDisposable
{
    /// <summary>One active representation as seen by draw/shadow consumers.</summary>
    internal sealed class Published
    {
        internal Published(OctreeChunkCoord coord, MeshRegion region, T graphics, SurfaceBuildStats stats,
            RenderQuality quality, long representationId)
        {
            Coord = coord;
            Region = region;
            Graphics = graphics;
            Stats = stats;
            Quality = quality;
            RepresentationId = representationId;
        }

        internal OctreeChunkCoord Coord { get; }
        internal MeshRegion Region { get; }
        internal T Graphics { get; }
        internal SurfaceBuildStats Stats { get; }
        internal RenderQuality Quality { get; }
        internal long RepresentationId { get; }

        /// <summary>
        /// Stable identity of the constructed surface. A foliage-only update does not change it, so
        /// consumers that hash representation identity (shadow maps) are not invalidated needlessly.
        /// </summary>
        internal long Sequence => RepresentationId;
    }

    private sealed record Snapshot(TerrainReadChunk Source, SurfaceOctree Octree);

    /// <summary>
    /// Exact geometry dependency of one constructed representation. Foliage eligibility, camera,
    /// visibility and requested rank are intentionally absent; neighbour presence, revision and the
    /// neighbour's displayed quality are present because they change the shared seam geometry.
    /// </summary>
    private sealed record Stamp(long Epoch, ChunkStamp Target, ChunkStamp?[] Neighbors,
        RenderQuality Quality, RenderQuality[] NeighborQualities, bool Streamed, bool SmoothNormals);

    /// <summary>
    /// Detached identity of a chunk observation. Cached entries keep this rather than the
    /// <see cref="TerrainReadChunk"/> so a departed world and its octree are not retained; the
    /// world incarnation id preserves the reference-identity check without the reference.
    /// </summary>
    private readonly record struct ChunkStamp(OctreeChunkCoord Coord, MeshRegion Region,
        long Revision, long WorldId)
    {
        internal static ChunkStamp Of(TerrainReadChunk chunk, long worldId)
            => new(chunk.Coord, chunk.Region, chunk.Revision, worldId);

        internal bool Matches(TerrainReadChunk chunk, long worldId)
            => Coord.Equals(chunk.Coord)
                && Region.Equals(chunk.Region)
                && Revision == chunk.Revision
                && WorldId == worldId;
    }

    private sealed record NeighborSource(MeshRegion Region, OctreeChunkCoord Coord, long Revision,
        SurfaceOctree? Source, RenderQuality Quality, EditableOctreeWorld? World = null);

    private sealed record SurfaceReady(SurfaceMesh Surface, IReadOnlyList<SurfaceDrawBatch> Batches,
        long BuildTicks, long QuantizeTicks, long QuantizeMisses, long ConvertTicks, SurfaceMeshMetrics? Metrics, Func<T>? Commit);

    private sealed record FoliageReady(IReadOnlyDictionary<string, FoliageMeshData>? Data);

    /// <summary>Density bucketed so a continuously dragged slider does not rebuild every frame.</summary>
    private sealed record FoliageStamp(int DensityBucket);

    private sealed class Job
    {
        internal Stamp? Stamp;
        internal CancellationTokenSource Cancellation = null!;
        internal Task<SurfaceReady>? SurfaceTask;
        internal Task<FoliageReady>? FoliageTask;
        internal long RepresentationId;
        internal IReadOnlyList<FoliageRegion>? Regions;
        internal Vector3 Origin;
        internal float Density;
        internal int DensityBucket;
        internal bool IsFoliage => Stamp is null;

        // Diagnostic timestamps (only meaningful while MeshDiagnostics.Enabled).
        internal long QueuedTicks;
        internal long StartTicks;
        internal long EndTicks;
        internal long SnapshotTicks;
    }

    /// <summary>A constructed representation. Exactly one owner: either active publication or the cache.</summary>
    private sealed class Entry
    {
        internal Stamp Stamp = null!;
        internal T Graphics = default!;
        internal Published View = null!;
        internal SurfaceBuildStats Stats;
        internal long RepresentationId;
        internal FoliageStamp? Foliage;
        internal IReadOnlyList<FoliageRegion> FoliageRegions = Array.Empty<FoliageRegion>();
        internal long CpuBytes;
        internal long GpuBytes;
        internal long LastUse;
        internal int DrawIndex = -1;
        internal bool Active;
        internal LinkedListNode<Entry>? LruNode;
    }

    private static readonly OctreeChunkCoord[] NeighborOffsets = (
        from x in Enumerable.Range(-1, 3)
        from y in Enumerable.Range(-1, 3)
        from z in Enumerable.Range(-1, 3)
        where x != 0 || y != 0 || z != 0
        select new OctreeChunkCoord(x, y, z)).ToArray();

    private const int SettleTicks = 2;
    private const int FirstBuildDeferTicks = 2;
    // ~2s at 60Hz during warmup: long enough for column discovery to settle, but far
    // short of the global warmup timeout so one stuck neighbour cannot hold its ring.
    private const int WarmupNeighborWaitTicks = 120;
    private const int RebuildCooldownTicks = 4;
    private const int BoundaryRetentionTicks = 12;
    private const int FoliageScanTicks = 8;
    // Foliage eligibility uses a widened exit threshold so a chunk that is already foliaged does
    // not rebuild every time the camera jitters across the range boundary.
    private const float FoliageHysteresisFraction = 0.15f;
    private const float FoliageHysteresisMin = 8f;

    private Dictionary<OctreeChunkCoord, TerrainReadChunk> _resident = [];
    private Dictionary<OctreeChunkCoord, TerrainReadChunk> _nextResident = [];
    private readonly Dictionary<OctreeChunkCoord, Snapshot> _snapshots = [];
    private readonly List<Job> _jobs = [];
    private readonly Dictionary<OctreeChunkCoord, List<Job>> _surfaceJobsByCoord = [];
    private readonly Dictionary<OctreeChunkCoord, Entry> _active = [];
    private readonly Dictionary<OctreeChunkCoord, List<Entry>> _cached = [];
    private readonly Dictionary<long, Entry> _entriesById = [];
    private readonly LinkedList<Entry> _lru = new();
    private readonly Dictionary<OctreeChunkCoord, DateTime> _retry = [];
    private readonly Queue<(T Graphics, long CpuBytes, long GpuBytes)> _retired = new();
    private readonly List<Published> _drawables = [];
    private readonly ISurfaceContent _content;
    private readonly IPersistentTerrainProductStore? _persistentStore;
    private static readonly ConditionalWeakTable<SurfaceOctree, Lazy<string>> _snapshotHashCache = new();
    private static string CachedSnapshotHash(SurfaceOctree snapshot)
        => _snapshotHashCache.GetValue(snapshot, s => new Lazy<string>(
            () => TerrainPersistentIdentity.HashSnapshot(s), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
    private readonly string? _contentFingerprint;
    private readonly int _worldSeed;
    private readonly string? _foliageContentFingerprint;
    private readonly Func<SurfaceMesh, IReadOnlyList<SurfaceDrawBatch>, IReadOnlyDictionary<string, FoliageMeshData>?, T> _upload;
    private readonly Func<T, IReadOnlyDictionary<string, FoliageMeshData>, bool>? _applyFoliage;
    private readonly Action<Exception> _onError;
    private readonly Func<OctreeChunkCoord, MeshRegion, RenderQuality> _qualityFor;
    private readonly Func<IReadOnlyList<FoliageRegion>, Vector3, float, IReadOnlyDictionary<string, FoliageMeshData>?>? _foliageBuilder;
    private readonly Func<T, (long Cpu, long Gpu)>? _measure;
    private readonly QuantizedSurfaceCache _derived;
    private TerrainRenderBudgets _budgets;
    private bool _foliageEnabled;
    private float _foliageDensity;
    private Vector3 _foliageCamera;
    private float _foliageRange;
    private bool _smoothNormals = true;
    private bool _streamed = true;
    // A score is only a scheduling hint. Changing it never invalidates a mesh.
    private readonly record struct Demand(float Score, RenderQuality Quality);
    private Dictionary<OctreeChunkCoord, Demand> _demand = [];
    private Dictionary<OctreeChunkCoord, Demand> _nextDemand = [];
    private readonly List<OctreeChunkCoord> _wanted = [];
    private readonly HashSet<OctreeChunkCoord> _dirty = [];
    private readonly Queue<OctreeChunkCoord> _reselect = new();
    private readonly HashSet<OctreeChunkCoord> _pendingBuild = [];
    private readonly PriorityQueue<OctreeChunkCoord, (float Score, int X, int Y, int Z)> _ready = new();
    private readonly List<OctreeChunkCoord> _deferred = [];
    private bool _reprioritize;
    private bool _policyChanged;
    private Func<TerrainReadChunk, float?>? _lastPriority;
    internal int LastSelectionCount { get; private set; }

    private readonly List<OctreeChunkCoord> _changedCoords = [];
    private readonly HashSet<OctreeChunkCoord> _arrivals = [];
    private readonly HashSet<OctreeChunkCoord> _retained = [];
    private readonly Dictionary<OctreeChunkCoord, int> _staleSince = [];
    private readonly Dictionary<OctreeChunkCoord, int> _firstBuildDeferredSince = [];
    private readonly HashSet<OctreeChunkCoord> _scheduledThisPass = [];
    private readonly Dictionary<OctreeChunkCoord, int> _lastScheduled = [];
    private readonly Dictionary<OctreeChunkCoord, int> _lastQualityNeighborMark = [];
    private readonly Dictionary<OctreeChunkCoord, int> _pendingQualityNeighborMarks = [];
    private readonly Dictionary<OctreeChunkCoord, int> _boundaryRetention = [];
    private long _residentFingerprint = long.MinValue;
    private int _tick;
    private int _lastRefreshTick = int.MinValue / 2;
    private int _foliageCursor;
    // Representations published (or re-activated) that still need foliage. Drained before the
    // periodic sweep so a newly visible chunk never waits for a full pass over the wanted list.
    private readonly List<long> _foliageQueue = [];
    private readonly HashSet<long> _foliageQueued = [];
    private int _lastFoliageScan = int.MinValue / 2;
    private long _epoch = long.MinValue;
    // Stable per-instance identity for worlds occupying a coordinate; used to keep derived-cache
    // entries from aliasing a previous world that happens to share coord/epoch/revision/level.
    // Weak keys: a departed world is not kept alive by its identity (the entry disappears with it),
    // and the owner thread is the only caller, so ids are assigned deterministically.
    private readonly ConditionalWeakTable<EditableOctreeWorld, StrongBox<long>> _worldIds = new();
    private long _nextWorldId = 1;
    private long WorldId(EditableOctreeWorld? world)
    {
        if (world is null) return 0;
        return _worldIds.GetValue(world, _ => new StrongBox<long>(_nextWorldId++)).Value;
    }
    private long _representationSequence;
    private long _useClock;
    private long _cacheCpuBytes;
    private long _cacheGpuBytes;
    private long _activeCpuBytes;
    private long _activeGpuBytes;
    private long _pendingDisposalCpuBytes;
    private long _pendingDisposalGpuBytes;
    private long _lastBuildTicks;
    private long _totalBuildTicks;
    private long _buildSamples;
    // Diagnostic-only accumulators (MeshDiagnostics.Enabled). Never read by scheduling.
    private readonly SurfaceMeshMetrics _meshTotals = new();
    private readonly SurfaceMeshMetrics _meshLast = new();
    private long _jobSamples;
    private long _sumQueueTicks;
    private long _sumSnapshotTicks;
    private long _sumQuantizeTicks;
    private long _sumConvertTicks;
    private long _sumMeshTicks;
    private long _sumJobTicks;
    private long _sumPublishWaitTicks;
    private long _newPublications;
    private long _replacementPublications;
    private long _cacheReactivations;
    private long _cachedCompletions;
    private long _deferredCompletions;
    private long _completedBuilds;
    // Recent per-build durations (ticks) for P95. Fixed ring, diagnostic only.
    private const int DurationWindow = 2048;
    private readonly long[] _jobDurations = new long[DurationWindow];
    private readonly long[] _meshDurations = new long[DurationWindow];
    private readonly long[] _convertDurations = new long[DurationWindow];
    private int _durationCount;
    private int _durationCursor;
    private long _scheduledBuilds;
    private long _qualityRebuilds;
    private long _departureRebuilds;
    private long _departureEvicted;
    private long _departureDemandOnly;
    private long _settleRebuilds;
    private long _settleArrivals;
    private long _meshAllocBytes;
    private long _foliageAllocBytes;
    private bool _disposed;

    internal TerrainRenderWork(ISurfaceContent content,
        Func<SurfaceMesh, IReadOnlyList<SurfaceDrawBatch>, IReadOnlyDictionary<string, FoliageMeshData>?, T> upload,
        Action<Exception> onError, Func<OctreeChunkCoord, MeshRegion, RenderQuality>? qualityFor = null,
        Func<IReadOnlyList<FoliageRegion>, Vector3, float, IReadOnlyDictionary<string, FoliageMeshData>?>? foliageBuilder = null,
        Func<T, IReadOnlyDictionary<string, FoliageMeshData>, bool>? applyFoliage = null,
        TerrainRenderBudgets? budgets = null,
        Func<T, (long Cpu, long Gpu)>? measure = null,
        IPersistentTerrainProductStore? persistentStore = null,
        string? contentFingerprint = null,
        int worldSeed = 183694,
        string? foliageContentFingerprint = null)
    {
        _content = content;
        _persistentStore = persistentStore;
        _contentFingerprint = string.IsNullOrWhiteSpace(contentFingerprint) ? null : contentFingerprint;
        _worldSeed = worldSeed;
        _foliageContentFingerprint = string.IsNullOrWhiteSpace(foliageContentFingerprint) ? null : foliageContentFingerprint;
        _upload = upload;
        _onError = onError;
        _qualityFor = qualityFor ?? ((_, _) => RenderQuality.Default);
        _foliageBuilder = foliageBuilder;
        _applyFoliage = applyFoliage;
        _measure = measure;
        _budgets = budgets ?? TerrainRenderBudgets.Default;
        _derived = new QuantizedSurfaceCache(content,
            memoryBudgetBytes: Math.Max(8L * 1024 * 1024, _budgets.QuantizedCacheBytes),
            persistentStore: persistentStore is not null && _contentFingerprint is not null
                ? new QuantizedProductStoreAdapter(persistentStore)
                : null,
            contentFingerprint: _contentFingerprint);
    }

    /// <summary>Adapts the renderer's bounded product store to the quantized surface lane.</summary>
    private sealed class QuantizedProductStoreAdapter(IPersistentTerrainProductStore store)
        : IQuantizedSurfaceProductStore
    {
        public bool TryGet(byte[] key, out Task<byte[]?> result) => store.TryGet(key, out result);
        public bool TryPut(byte[] key, byte[] value, out Task<bool> result) => store.TryPut(key, value, out result);
    }

    internal IReadOnlyList<Published> Drawables => _drawables;

    // Capture the staging function at dispatch. It runs on a worker and returns an owner-thread
    // commit, or null if the graphics thread needs to resolve new materials first.
    internal Func<IReadOnlyList<SurfaceDrawBatch>, Func<T>?>? StageUpload { get; set; }
    internal Action<Published, int>? PublicationChanged { get; set; }
    internal Action<RenderQuality, RenderQuality, int>? RequestedQualityChanged { get; set; }
    internal Func<OctreeChunkCoord, bool>? WaitForNeighbor { get; set; }

    internal void SeedSnapshot(long epoch, TerrainReadChunk source, SurfaceOctree snapshot)
    {
        if (epoch == _epoch && snapshot.Region == source.Region)
            _snapshots[source.Coord] = new Snapshot(source, snapshot);
    }

    /// <summary>
    /// Owner-thread budget refresh for a settings reload. Existing cached products are trimmed by
    /// the next tick; nothing active is destroyed, so coverage never drops on a settings change.
    /// </summary>
    internal void SetBudgets(TerrainRenderBudgets budgets)
    {
        _budgets = budgets;
        _derived.SetMemoryBudget(Math.Max(8L * 1024 * 1024, budgets.QuantizedCacheBytes));
        // A lowered budget must apply to a settled cache too, not only on the next insertion.
        _derived.TrimToBudget();
    }

    /// <summary>Owner-thread foliage policy for future jobs and eligibility. In-flight jobs keep their capture.</summary>
    internal void SetFoliagePolicy(bool enabled, float density, Vector3 camera, float maxDistance)
    {
        _foliageEnabled = enabled;
        _foliageDensity = density;
        _foliageCamera = camera;
        _foliageRange = MathF.Max(0f, maxDistance);
    }

    internal void SetSmoothNormals(bool smoothNormals)
    {
        _policyChanged |= _smoothNormals != smoothNormals;
        _smoothNormals = smoothNormals;
    }

    /// <summary>
    /// Scheduling/visibility-only foliage eligibility. It never participates in mesh validity: a
    /// chunk that leaves range keeps its valid foliage and the draw path simply stops drawing it.
    /// A chunk that already has foliage keeps it until it is clearly out of range (hysteresis).
    /// </summary>
    private bool FoliageEligible(MeshRegion region, bool currentlyEligible)
    {
        if (_applyFoliage is null || _foliageBuilder is null || !_foliageEnabled || _foliageDensity <= 0.01f)
            return false;
        if (_foliageRange <= 0f)
            return true;
        float distance = LodManager.DistanceToBounds(_foliageCamera, region.Origin, region.Size);
        float threshold = _foliageRange
            + (currentlyEligible ? MathF.Max(FoliageHysteresisMin, _foliageRange * FoliageHysteresisFraction) : 0f);
        return distance <= threshold;
    }

    internal bool IsNeighborhoodPublished(OctreeChunkCoord center)
    {
        if (!_active.ContainsKey(center))
            return false;
        for (int x = -1; x <= 1; x++)
        for (int z = -1; z <= 1; z++)
        {
            var coord = new OctreeChunkCoord(center.X + x, center.Y, center.Z + z);
            if (_resident.ContainsKey(coord) && !_active.ContainsKey(coord))
                return false;
        }
        return true;
    }

    internal int PendingCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _jobs.Count; i++)
                if (!_jobs[i].IsFoliage) count++;
            return count;
        }
    }

    internal int PendingFoliageCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _jobs.Count; i++)
                if (_jobs[i].IsFoliage) count++;
            return count;
        }
    }

    internal int SelectedCount { get; private set; }
    internal int UploadCount { get; private set; }
    internal long CancelledBuilds { get; private set; }
    internal long SupersededBuilds { get; private set; }
    internal bool IsPublished(OctreeChunkCoord coord) => _active.ContainsKey(coord);

    /// <summary>
    /// Warmup-ready geometry: published, not stale, not awaiting a rebuild, and not kept
    /// only as boundary retention. IsPublished alone counts all of those as prepared.
    /// </summary>
    internal bool IsPublishedFresh(OctreeChunkCoord coord) =>
        _active.ContainsKey(coord)
        && !_staleSince.ContainsKey(coord)
        && !_pendingBuild.Contains(coord)
        && !_surfaceJobsByCoord.ContainsKey(coord)
        && !_retained.Contains(coord);

    internal bool IsDemanded(OctreeChunkCoord coord) => _demand.ContainsKey(coord);
    internal bool HasPendingBuild(OctreeChunkCoord coord) => _surfaceJobsByCoord.ContainsKey(coord);
    internal bool HasSnapshot(OctreeChunkCoord coord) => _snapshots.ContainsKey(coord);

    internal bool TryGetPublishedStats(OctreeChunkCoord coord, out SurfaceBuildStats stats)
    {
        if (_active.TryGetValue(coord, out var entry))
        {
            stats = entry.Stats;
            return true;
        }
        stats = default;
        return false;
    }

    internal long PublicationRevision { get; private set; }
    // Counts activations (new publications and replacements) without the deactivation half of a
    // replacement that PublicationRevision also records.
    internal long Publications { get; private set; }
    internal long IncrementalSnapshotCount { get; private set; }
    internal QuantizedSurfaceCache DerivedCache => _derived;
    internal double LastBuildMs => _lastBuildTicks * 1000.0 / Stopwatch.Frequency;
    internal double AverageBuildMs => _buildSamples == 0 ? 0
        : _totalBuildTicks * 1000.0 / Stopwatch.Frequency / _buildSamples;
    internal long ScheduledBuilds => _scheduledBuilds;
    internal long QualityRebuilds => _qualityRebuilds;
    internal long DepartureRebuilds => _departureRebuilds;
    internal long DepartureEvicted => _departureEvicted;
    internal long DepartureDemandOnly => _departureDemandOnly;
    internal long SettleRebuilds => _settleRebuilds;
    internal long SettleArrivals => _settleArrivals;
    internal long NewPublications => _newPublications;
    internal long ReplacementPublications => _replacementPublications;
    internal long CacheReactivations => _cacheReactivations;
    internal long TotalMeshAllocBytes => Interlocked.Read(ref _meshAllocBytes);
    internal long TotalFoliageAllocBytes => Interlocked.Read(ref _foliageAllocBytes);
    internal bool LastActivationWasCacheHit { get; private set; }
    internal bool LastActivationWasReplacement { get; private set; }
    internal int NeighborWaitTicks { get; set; } = WarmupNeighborWaitTicks;

    /// <summary>
    /// Diagnostic attribution for completed builds. Empty unless the mesh diagnostics are compiled
    /// in and enabled, so nothing is ever formatted on the normal game path.
    /// </summary>
    internal string DescribeBuild()
    {
        if (!MeshDiagnostics.Enabled)
            return string.Empty;
        double ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
#pragma warning disable CS0162 // MeshDiagnostics.Enabled is constant false in shipping builds.
        long samples = Math.Max(1, _jobSamples);
#pragma warning restore CS0162
        string per(long ticks) => $"{ms(ticks / samples):0.0}";
        string p95(long[] ring) => $"{ms(Percentile95(ring)):0.0}";
        var m = _meshTotals;
        string avg(long value) => $"{value / (double)samples:0.#}";
        // Nested timers: Visit() encloses candidate/material/emission, and emission encloses the
        // occlusion solve. Report disjoint shares so the buckets add up to the mesh total.
        long occl = m.OcclusionTicks;
        long emit = Math.Max(0, m.EmissionTicks - occl);
        long traverse = Math.Max(0, m.TraversalTicks - m.CandidateTicks - m.MaterialTicks - m.EmissionTicks);
        return $"builds={_completedBuilds} new={_newPublications} repl={_replacementPublications}"
            + $" cached={_cachedCompletions} deferred={_deferredCompletions}"
            + $" cancelled={CancelledBuilds} superseded={SupersededBuilds}"
            + $" | ms queue={per(_sumQueueTicks)} snap={per(_sumSnapshotTicks)}"
            + $" quant={per(_sumQuantizeTicks)} mesh={per(_sumMeshTicks)}"
            + $" conv={per(_sumConvertTicks)} wait={per(_sumPublishWaitTicks)} job={per(_sumJobTicks)}"
            + $" | p95 job={p95(_jobDurations)} mesh={p95(_meshDurations)} conv={p95(_convertDurations)}"
            + $" | mesh traverse={per(traverse)} cand={per(m.CandidateTicks)}"
            + $" mat={per(m.MaterialTicks)} emit={per(emit)} occl={per(occl)}"
            + $" seam={per(m.SeamTicks)} asm={per(m.AssemblyTicks)}"
            + $" asmGroups={per(m.AssemblyGroupTicks)} asmTri={per(m.AssemblyTriangulateTicks)}"
            + $" asmUnion={per(m.AssemblyUnionTicks)} asmSeams={per(m.AssemblySeamIndexTicks)}"
            + $" coverFast={avg(m.CoverageFastPath)} coverSlow={avg(m.CoverageFallback)}"
            + $" clipsBox={avg(m.ClipsOpaqueBox)} clipsPieces={avg(m.ClipsPieces)}"
            + $" segs={avg(m.Seg1)}/{avg(m.Seg2)}/{avg(m.Seg4)}/{avg(m.Seg8)}"
            + $" warpErr={(m.WarpErrorMilli / (1000.0 * samples)):0.000}"
            + $" | conv validate={per(m.ConvertValidateTicks)} blends={per(m.ConvertBlendTicks)}"
            + $" feather={per(m.ConvertFeatherTicks)} biome={per(m.ConvertBiomeTicks)}"
            + $" build={per(m.ConvertBuildTicks)} keys={avg(m.ConvertMaterialKeyCalls)}"
            + $" bchecks={avg(m.ConvertBoundaryChecks)} biomeCand={avg(m.ConvertBiomeCandidates)}"
            + $" batches={avg(m.ConvertBatches)} allocKB={m.ConvertAllocatedBytes / (double)samples / 1024:0}"
            + $" | paths leaves={avg(m.Leaves)} faces={avg(m.FacesConsidered)} culled={avg(m.FacesCoveredCulled)}"
            + $" planar={avg(m.FacesPlanar)} tess={avg(m.FacesTessellated)} polys={avg(m.Polygons)}"
            + $" cands={avg(m.Candidates)} clips={avg(m.Clips)} convex={avg(m.ConvexFastPath)}"
            + $" tessCalls={avg(m.TessCalls)} unions={avg(m.UnionCalls)} seamSnaps={avg(m.SeamSnaps)}"
            + $" biome={avg(m.BiomeSamples)}";
    }

    private long Percentile95(long[] ring)
    {
        int count = _durationCount;
        if (count == 0)
            return 0;
        var copy = new long[count];
        Array.Copy(ring, copy, count);
        Array.Sort(copy);
        return copy[Math.Min(count - 1, (int)(count * 0.95))];
    }
    private long _persistentTerrainDecodes;
    internal long PersistentTerrainDecodes => Interlocked.Read(ref _persistentTerrainDecodes);
    internal long CacheHits { get; private set; }
    internal long CacheMisses { get; private set; }
    internal long CacheEvictions { get; private set; }
    internal long RevisionInvalidations { get; private set; }
    internal long FoliageBuilds { get; private set; }
    internal long FoliageSkips { get; private set; }
    internal int CachedRepresentations => _lru.Count;
    internal long CachedCpuBytes => _cacheCpuBytes;
    internal long CachedGpuBytes => _cacheGpuBytes;
    internal long ActiveCpuBytes => _activeCpuBytes;
    internal long ActiveGpuBytes => _activeGpuBytes;
    internal long PendingDisposalCpuBytes => _pendingDisposalCpuBytes;
    internal long PendingDisposalGpuBytes => _pendingDisposalGpuBytes;
    internal long RetainedCpuBytes => _cacheCpuBytes + _activeCpuBytes + _pendingDisposalCpuBytes;
    internal long RetainedGpuBytes => _cacheGpuBytes + _activeGpuBytes + _pendingDisposalGpuBytes;
    // Source snapshots are meshing inputs, not render products, so they are excluded from the
    // product budget; they are bounded to the resident set (pruned in RefreshResident). Exposed only
    // for diagnostics so the working set is visible rather than silently unbounded.
    internal int SnapshotCount => _snapshots.Count;
    internal long RepresentationsBuilt => _representationSequence;
    internal double LastDemandMs { get; private set; }
    internal double LastUploadMs { get; private set; }
    internal double LastDisposalMs { get; private set; }
    internal bool TryGetRequestedQuality(OctreeChunkCoord coord, out RenderQuality quality)
    {
        bool found = _demand.TryGetValue(coord, out var demand);
        quality = demand.Quality;
        return found;
    }

    internal Task WaitForBuildsAsync()
    {
        var tasks = new List<Task>(_jobs.Count);
        for (int i = 0; i < _jobs.Count; i++)
        {
            var job = _jobs[i];
            var task = (Task?)job.SurfaceTask ?? job.FoliageTask;
            if (task is not null)
                tasks.Add(task);
        }
        return Task.WhenAll(tasks);
    }

    /// <summary>
    /// One owner-thread frame. <paramref name="demandRefreshRequested"/> is supplied by the caller
    /// when the camera moved past its threshold, rotated significantly or the LOD policy changed;
    /// otherwise this method does only per-frame reconciliation (completions, budgeted GPU work,
    /// retention) and no global scans.
    /// </summary>
    internal void Tick(long epoch, IReadOnlyList<TerrainReadChunk> resident, Func<TerrainReadChunk, float?> priority,
        int workerLimit, int uploadLimit, int releaseLimit, bool streamed = true,
        Func<TerrainReadChunk, bool>? retainPublished = null, bool demandRefreshRequested = true,
        long residencyFingerprint = long.MinValue, double uploadBudgetMs = double.PositiveInfinity,
        IReadOnlyList<OctreeChunkCoord>? departures = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _tick++;
        UploadCount = 0;
        LastSelectionCount = 0;
        _policyChanged |= _streamed != streamed;
        _streamed = streamed;
        _lastPriority = priority;
        if (epoch != _epoch)
            ResetForEpoch(epoch);

        // Production passes deltas. A complete observation (initialization, reset or a
        // standalone caller) can supply a fingerprint or have one computed here.
        long fingerprint = residencyFingerprint;
        if (departures is null && fingerprint == long.MinValue)
            fingerprint = TerrainReadChunk.Fingerprint(resident);
        bool residencyChanged = departures is null
            ? fingerprint != _residentFingerprint
            : departures.Count != 0 || resident.Count != 0;
        // Residency changes (arrivals/departures at the ring edge) are processed every frame,
        // but they never trigger a full demand rebuild or neighbor invalidation. Presence changes
        // don't alter neighbor content: a missing boundary is closed, never a hole, and a departing
        // chunk's recorded boundary identity is kept until it returns with new content.
        if (residencyChanged)
        {
            _residentFingerprint = departures is null ? fingerprint : long.MinValue;
            if (departures is null)
                RefreshResident(resident);
            else
                ApplyChanges(resident, departures);
            ProcessResidencyChanges();
        }

        // Demand/rank/LOD selection only runs on cadence, camera, or policy changes —
        // not on every chunk arrival/departure while the player moves.
        bool cadenceRefresh = _tick - _lastRefreshTick >= Math.Max(1, _budgets.DemandRefreshTicks);
        bool refresh = demandRefreshRequested || _policyChanged || cadenceRefresh;
        if (refresh)
        {
            long demandStart = Stopwatch.GetTimestamp();
            RebuildDemand(priority, true);
            _policyChanged = false;
            _lastRefreshTick = _tick;
            LastDemandMs = Stopwatch.GetElapsedTime(demandStart).TotalMilliseconds;
        }
        else
        {
            LastDemandMs = 0;
        }

        ReconcileJobs();
        long uploadStart = Stopwatch.GetTimestamp();
        long deadline = double.IsFinite(uploadBudgetMs)
            ? uploadStart + (long)(Math.Max(0, uploadBudgetMs) * Stopwatch.Frequency / 1000)
            : long.MaxValue;
        ProcessSurfaceCompletions(uploadLimit, deadline);
        ProcessFoliageCompletions(uploadLimit, deadline);
        LastUploadMs = Stopwatch.GetElapsedTime(uploadStart).TotalMilliseconds;
        UpdateRetention(retainPublished, refresh);
        FlushPendingQualityNeighborMarks();
        SelectDirty();
        ScheduleBudget(workerLimit);
        ScheduleFoliage(refresh, workerLimit);
        TrimCache();
        long disposalStart = Stopwatch.GetTimestamp();
        ReleaseRetired(releaseLimit);
        LastDisposalMs = Stopwatch.GetElapsedTime(disposalStart).TotalMilliseconds;
    }

    private void ResetForEpoch(long epoch)
    {
        foreach (var job in _jobs)
        {
            job.Cancellation.Cancel();
            DisposeWhenComplete(job);
        }
        _jobs.Clear();
        _surfaceJobsByCoord.Clear();
        foreach (var entry in _active.Values)
        {
            PublicationChanged?.Invoke(entry.View, -1);
            entry.Graphics.Dispose();
        }
        _active.Clear();
        foreach (var list in _cached.Values)
        foreach (var entry in list)
            entry.Graphics.Dispose();
        _cached.Clear();
        _lru.Clear();
        _entriesById.Clear();
        while (_retired.TryDequeue(out var item))
            item.Graphics.Dispose();
        _cacheCpuBytes = 0;
        _cacheGpuBytes = 0;
        _activeCpuBytes = 0;
        _activeGpuBytes = 0;
        _pendingDisposalCpuBytes = 0;
        _pendingDisposalGpuBytes = 0;
        _snapshots.Clear();
        _derived.Prune(static _ => false);
        _retry.Clear();
        _staleSince.Clear();
        _firstBuildDeferredSince.Clear();
        _scheduledThisPass.Clear();
        _lastScheduled.Clear();
        _lastQualityNeighborMark.Clear();
        _pendingQualityNeighborMarks.Clear();
        _demand.Clear();
        _nextDemand.Clear();
        _nextResident.Clear();
        _reselect.Clear();
        _dirty.Clear();
        _ready.Clear();
        _deferred.Clear();
        _retained.Clear();
        _boundaryRetention.Clear();
        _resident.Clear();
        _pendingBuild.Clear();
        _wanted.Clear();
        _drawables.Clear();
        _residentFingerprint = long.MinValue;
        _foliageCursor = 0;
        _foliageQueue.Clear();
        _foliageQueued.Clear();
        _epoch = epoch;
    }

    /// <summary>Rebuilds the resident observation only when it actually changed, and invalidates
    /// cached products whose source revision (or a participating neighbour's revision) is stale.</summary>
    private void RefreshResident(IReadOnlyList<TerrainReadChunk> resident)
    {
        _nextResident.Clear();
        foreach (var chunk in resident)
            _nextResident[chunk.Coord] = chunk;

        _changedCoords.Clear();
        _arrivals.Clear();
        foreach (var (coord, chunk) in _nextResident)
        {
            if (!_resident.TryGetValue(coord, out var previous))
            {
                _changedCoords.Add(coord);
                _arrivals.Add(coord);
            }
            else if (previous != chunk)
                _changedCoords.Add(coord);
        }
        foreach (var coord in _resident.Keys)
        {
            if (!_nextResident.ContainsKey(coord))
                _changedCoords.Add(coord);
        }

        (_resident, _nextResident) = (_nextResident, _resident);
        _nextResident.Clear();
    }

    private void ApplyChanges(IReadOnlyList<TerrainReadChunk> changes, IReadOnlyList<OctreeChunkCoord> departures)
    {
        _changedCoords.Clear();
        _arrivals.Clear();
        foreach (var coord in departures)
            if (_resident.Remove(coord))
                _changedCoords.Add(coord);
        foreach (var chunk in changes)
        {
            if (!_resident.ContainsKey(chunk.Coord))
                _arrivals.Add(chunk.Coord);
            _resident[chunk.Coord] = chunk;
            _changedCoords.Add(chunk.Coord);
        }
    }

    private void ProcessResidencyChanges()
    {
        foreach (var coord in _changedCoords)
        {
            if (!_resident.TryGetValue(coord, out var chunk))
            {
                // Departed: drop cached/snapshot state and remove from demand. A missing
                // boundary is closed, never a hole, so neighbours are not marked dirty.
                _snapshots.Remove(coord);
                _interaction.Remove(coord);
                _retry.Remove(coord);
                _lastScheduled.Remove(coord);
                _lastQualityNeighborMark.Remove(coord);
                _pendingQualityNeighborMarks.Remove(coord);
                _firstBuildDeferredSince.Remove(coord);
                if (_demand.Remove(coord, out var oldDemand))
                {
                    _wanted.Remove(coord);
                    _pendingBuild.Remove(coord);
                    _staleSince.Remove(coord);
                    if (_active.TryGetValue(coord, out var activeEntry))
                    {
                        _retained.Add(coord);
                        var displayed = activeEntry.Stamp.Quality;
                        RequestedQualityChanged?.Invoke(displayed, oldDemand.Quality, -1);
                        RequestedQualityChanged?.Invoke(displayed, displayed, 1);
                    }
                }
                continue;
            }

            if (_arrivals.Contains(coord))
            {
                // Arrival: add to demand incrementally so it gets built promptly, but do not
                // touch neighbours — presence is not a terrain edit.
                if (_lastPriority is { } priority && priority(chunk) is { } score)
                {
                    var quality = Normalize(_qualityFor(coord, chunk.Region));
                    bool hadOld = _demand.TryGetValue(coord, out var oldDemand);
                    _demand[coord] = new Demand(score, quality);
                    if (!_wanted.Contains(coord))
                        _wanted.Add(coord);
                    MarkDirty(coord);
                    if (_active.TryGetValue(coord, out var activeEntry))
                    {
                        _retained.Remove(coord);
                        _boundaryRetention.Remove(coord);
                        var displayed = activeEntry.Stamp.Quality;
                        RequestedQualityChanged?.Invoke(displayed, hadOld ? oldDemand.Quality : displayed, -1);
                        RequestedQualityChanged?.Invoke(displayed, quality, 1);
                    }
                    else if (hadOld && !SameQuality(oldDemand.Quality, quality))
                        MarkQualityNeighbors(coord);
                }
                InvalidateCachedAt(coord);
                continue;
            }

            // Content change of a resident chunk (revision moved): invalidate and propagate
            // to neighbours, since a real edit changes shared seam geometry.
            MarkDirty(coord);
            InvalidateCachedAt(coord);
            if (_active.Count + _cached.Count + _jobs.Count == 0)
                continue;
            for (int i = 0; i < NeighborOffsets.Length; i++)
            {
                var neighbor = Neighbor(coord, i);
                MarkDirty(neighbor);
                InvalidateCachedAt(neighbor);
            }
        }
        _derived.Prune(_resident.ContainsKey);
    }

    private void MarkDirty(OctreeChunkCoord coord)
    {
        if (_dirty.Add(coord))
            _reselect.Enqueue(coord);
    }

    private void MarkNeighbors(OctreeChunkCoord coord)
    {
        if (!_streamed || _active.Count + _cached.Count + _jobs.Count == 0)
            return;
        for (int i = 0; i < NeighborOffsets.Length; i++)
            MarkDirty(Neighbor(coord, i));
    }

    /// <summary>Quality-only seam propagation. All 26 neighbours stay baked seam dependencies
    /// (edge/corner neighbours contribute shared seam vertices), but rapid repeated quality flips
    /// of the same chunk coalesce into one ring mark: within <see cref="RebuildCooldownTicks"/>
    /// the mark is deferred and flushed once at the cooldown boundary, so the final displayed
    /// quality always propagates while intermediate flips do not each rebuild the ring.</summary>
    private void MarkQualityNeighbors(OctreeChunkCoord coord)
    {
        if (!_streamed || _active.Count + _cached.Count + _jobs.Count == 0)
            return;
        if (_lastQualityNeighborMark.TryGetValue(coord, out int last)
            && _tick - last < RebuildCooldownTicks)
        {
            _pendingQualityNeighborMarks[coord] = last + RebuildCooldownTicks;
            return;
        }
        _lastQualityNeighborMark[coord] = _tick;
        _pendingQualityNeighborMarks.Remove(coord);
        MarkNeighbors(coord);
    }

    private void FlushPendingQualityNeighborMarks()
    {
        if (_pendingQualityNeighborMarks.Count == 0)
            return;
        List<OctreeChunkCoord>? due = null;
        foreach (var (coord, dueTick) in _pendingQualityNeighborMarks)
        {
            if (_tick >= dueTick)
                (due ??= []).Add(coord);
        }
        if (due is null)
            return;
        for (int i = 0; i < due.Count; i++)
        {
            var coord = due[i];
            _pendingQualityNeighborMarks.Remove(coord);
            if (!_resident.ContainsKey(coord))
                continue;
            _lastQualityNeighborMark[coord] = _tick;
            MarkNeighbors(coord);
        }
    }

    private void InvalidateCachedAt(OctreeChunkCoord coord)
    {
        if (!_cached.TryGetValue(coord, out var list))
            return;
        for (int i = list.Count - 1; i >= 0; i--)
        {
            var entry = list[i];
            if (IsSourceStale(entry) || HasStaleNeighborRevision(entry))
            {
                RemoveCached(entry, retire: true);
                RevisionInvalidations++;
            }
        }
    }

    /// <summary>A cached product can never match again once its own source revision moved on.
    /// Neighbour presence/quality mismatches are kept: the previous configuration may return.</summary>
    private bool IsSourceStale(Entry entry)
    {
        if (entry.Stamp.Epoch != _epoch)
            return true;
        var target = entry.Stamp.Target;
        if (!_resident.TryGetValue(target.Coord, out var current))
            return false; // departed; keep while the cache budget allows a return
        return !target.Matches(current, WorldId(current.World));
    }

    private bool HasStaleNeighborRevision(Entry entry)
    {
        var stamp = entry.Stamp;
        if (stamp.Streamed != _streamed)
            return true;
        for (int i = 0; i < stamp.Neighbors.Length; i++)
        {
            if (stamp.Neighbors[i] is not { } built)
                continue;
            var coord = Neighbor(stamp.Target.Coord, i);
            if (_resident.TryGetValue(coord, out var current)
                && !built.Matches(current, WorldId(current.World)))
                return true;
            // Presence is not monotonic: a returning neighbour with the same revision can make this
            // product suitable again, so a departure alone never invalidates it.
        }
        return false;
    }

    private void RebuildDemand(Func<TerrainReadChunk, float?> priority, bool full)
    {
        if (!full)
        {
            RebuildDemandIncremental(priority);
            return;
        }
        _wanted.Clear();
        foreach (var chunk in _resident.Values)
        {
            if (priority(chunk) is not { } score)
                continue;
            var coord = chunk.Coord;
            var quality = Normalize(_qualityFor(coord, chunk.Region));
            _wanted.Add(coord);
            _nextDemand.Add(coord, new Demand(score, quality));
            bool hadOld = _demand.TryGetValue(coord, out var old);
            if (!hadOld
                || old.Quality.EffectiveQuantizationLevel != quality.EffectiveQuantizationLevel
                || old.Quality.EffectiveTessellationScale != quality.EffectiveTessellationScale)
            {
                MarkDirty(coord);
                // A published neighbour keeps its old seam until its replacement is activated.
                if (_active.TryGetValue(coord, out var active))
                {
                    _retained.Remove(coord);
                    _boundaryRetention.Remove(coord);
                    var displayed = active.Stamp.Quality;
                    RequestedQualityChanged?.Invoke(displayed, hadOld ? old.Quality : displayed, -1);
                    RequestedQualityChanged?.Invoke(displayed, quality, 1);
                }
                else if (hadOld && !SameQuality(old.Quality, quality))
                    MarkQualityNeighbors(coord);
            }
            else if (_policyChanged)
                MarkDirty(coord);
        }

        foreach (var (coord, old) in _demand)
        {
            if (_nextDemand.ContainsKey(coord))
                continue;
            _pendingBuild.Remove(coord);
            _staleSince.Remove(coord);
            _firstBuildDeferredSince.Remove(coord);
            if (_active.TryGetValue(coord, out var active))
            {
                _retained.Add(coord);
                var displayed = active.Stamp.Quality;
                RequestedQualityChanged?.Invoke(displayed, old.Quality, -1);
                RequestedQualityChanged?.Invoke(displayed, displayed, 1);
            }
        }
        (_demand, _nextDemand) = (_nextDemand, _demand);
        _nextDemand.Clear();
        SelectedCount = _demand.Count;
        _reprioritize = true;
    }

    private void RebuildDemandIncremental(Func<TerrainReadChunk, float?> priority)
    {
        // Carry over demand for chunks that are still resident and unchanged; only arrivals and
        // departures are re-evaluated. A full refresh (quality/LOD/ranking) still happens on the
        // configured cadence or when the camera/policy actually changes.
        _nextDemand.Clear();
        _wanted.Clear();
        foreach (var (coord, old) in _demand)
        {
            if (!_resident.ContainsKey(coord))
                continue;
            _nextDemand[coord] = old;
            _wanted.Add(coord);
        }

        foreach (var coord in _arrivals)
        {
            if (!_resident.TryGetValue(coord, out var chunk))
                continue;
            if (priority(chunk) is not { } score)
            {
                _nextDemand.Remove(coord);
                _wanted.Remove(coord);
                continue;
            }
            var quality = Normalize(_qualityFor(coord, chunk.Region));
            bool hadOld = _demand.TryGetValue(coord, out var old);
            if (!hadOld
                || old.Quality.EffectiveQuantizationLevel != quality.EffectiveQuantizationLevel
                || old.Quality.EffectiveTessellationScale != quality.EffectiveTessellationScale)
            {
                MarkDirty(coord);
                if (_active.TryGetValue(coord, out var active))
                {
                    _retained.Remove(coord);
                    _boundaryRetention.Remove(coord);
                    var displayed = active.Stamp.Quality;
                    RequestedQualityChanged?.Invoke(displayed, hadOld ? old.Quality : displayed, -1);
                    RequestedQualityChanged?.Invoke(displayed, quality, 1);
                }
                else if (hadOld && !SameQuality(old.Quality, quality))
                    MarkQualityNeighbors(coord);
            }
            _wanted.Add(coord);
            _nextDemand[coord] = new Demand(score, quality);
        }

        foreach (var coord in _changedCoords)
        {
            if (_resident.ContainsKey(coord))
                continue;
            if (!_demand.ContainsKey(coord))
                continue;
            var old = _demand[coord];
            _pendingBuild.Remove(coord);
            _staleSince.Remove(coord);
            _firstBuildDeferredSince.Remove(coord);
            if (_active.TryGetValue(coord, out var active))
            {
                _retained.Add(coord);
                var displayed = active.Stamp.Quality;
                RequestedQualityChanged?.Invoke(displayed, old.Quality, -1);
                RequestedQualityChanged?.Invoke(displayed, displayed, 1);
            }
            _nextDemand.Remove(coord);
            _wanted.Remove(coord);
        }

        (_demand, _nextDemand) = (_nextDemand, _demand);
        _nextDemand.Clear();
        SelectedCount = _demand.Count;
        _reprioritize = true;
    }

    private void ReconcileJobs()
    {
        for (int i = 0; i < _jobs.Count; i++)
        {
            var job = _jobs[i];
            if (job.IsFoliage)
            {
                if (!job.Cancellation.IsCancellationRequested && _entriesById.ContainsKey(job.RepresentationId))
                    continue;
                if (!job.Cancellation.IsCancellationRequested)
                    job.Cancellation.Cancel();
                RemoveJobAt(i);
                i--;
                continue;
            }

            bool invalid = job.Stamp!.Epoch != _epoch || job.Stamp.Streamed != _streamed;
            if (!invalid)
            {
                var coord = job.Stamp.Target.Coord;
                if (_resident.TryGetValue(coord, out var current)
                    && !job.Stamp.Target.Matches(current, WorldId(current.World)))
                    invalid = true; // source revision/world changed: the build's input is gone
            }
            if (!invalid || job.Cancellation.IsCancellationRequested)
                continue;
            // Do not cancel for priority, visibility or rank changes: a completed valid
            // representation is still useful to the cache. Only invalid dependencies cancel.
            job.Cancellation.Cancel();
            CancelledBuilds++;
        }
    }

    private void ProcessSurfaceCompletions(int uploadLimit, long deadline)
    {
        int limit = Math.Max(0, uploadLimit);
        for (int i = 0; i < _jobs.Count; i++)
        {
            var job = _jobs[i];
            if (job.IsFoliage || job.SurfaceTask is not { IsCompleted: true })
                continue;
            var stamp = job.Stamp!;
            var coord = stamp.Target.Coord;
            bool cancelled = job.Cancellation.IsCancellationRequested || stamp.Epoch != _epoch;
            bool wanted = !cancelled && IsWanted(stamp);
            bool cacheable = !cancelled && !IsSourceStaleJob(stamp);
            if ((wanted || cacheable) && (UploadCount >= limit || (UploadCount > 0 && Stopwatch.GetTimestamp() >= deadline)))
            {
                _deferredCompletions++;
                continue;
            }

            RemoveJobAt(i);
            i--;
            if (!wanted && !cacheable)
                continue;

            SurfaceReady result;
            try
            {
                result = job.SurfaceTask.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                MarkDirty(coord);
                continue;
            }
            catch (Exception error)
            {
                Fail(coord, error);
                continue;
            }

            if (MeshDiagnostics.Enabled)
            {
#pragma warning disable CS0162 // Compiled out without LUNARRAY_DIAGNOSTICS.
                long drainedTicks = Stopwatch.GetTimestamp();
#pragma warning restore CS0162
                _completedBuilds++;
                _jobSamples++;
                _sumJobTicks += drainedTicks - job.StartTicks;
                _sumQueueTicks += job.StartTicks - job.QueuedTicks;
                _sumSnapshotTicks += job.SnapshotTicks;
                _sumQuantizeTicks += result.QuantizeTicks;
                _sumMeshTicks += result.BuildTicks;
                _sumConvertTicks += result.ConvertTicks;
                _sumPublishWaitTicks += drainedTicks - job.EndTicks;
                _jobDurations[_durationCursor] = drainedTicks - job.StartTicks;
                _meshDurations[_durationCursor] = result.BuildTicks;
                _convertDurations[_durationCursor] = result.ConvertTicks;
                if (++_durationCursor >= DurationWindow)
                    _durationCursor = 0;
                if (_durationCount < DurationWindow)
                    _durationCount++;
                if (!wanted)
                    _cachedCompletions++;
                if (result.Metrics is { } metrics)
                {
                    _meshTotals.Add(metrics);
                    _meshLast.CopyFrom(metrics);
                }
            }

            UploadCount++;
            _lastBuildTicks = result.BuildTicks;
            _totalBuildTicks += result.BuildTicks;
            _buildSamples++;

            T graphics;
            try
            {
                graphics = result.Commit is { } commit ? commit() : _upload(result.Surface, result.Batches, null);
            }
            catch (Exception error)
            {
                Fail(coord, error);
                continue;
            }

            var entry = new Entry
            {
                Stamp = stamp,
                Graphics = graphics,
                Stats = result.Surface.Stats,
                RepresentationId = ++_representationSequence,
                FoliageRegions = result.Surface.Foliage,
            };
            (entry.CpuBytes, entry.GpuBytes) = Measure(graphics);
            entry.CpuBytes += MeasureFoliageRegions(entry.FoliageRegions);
            entry.View = new Published(coord, stamp.Target.Region, graphics, entry.Stats, stamp.Quality,
                entry.RepresentationId);
            _entriesById[entry.RepresentationId] = entry;

            if (wanted)
                Activate(entry);
            else
                AddToCache(entry);

            if (wanted)
            {
                _pendingBuild.Remove(coord);
                _staleSince.Remove(coord);
                _retry.Remove(coord);
            }
        }
    }

    private void ProcessFoliageCompletions(int uploadLimit, long deadline)
    {
        for (int i = 0; i < _jobs.Count; i++)
        {
            var job = _jobs[i];
            if (!job.IsFoliage || job.FoliageTask is not { IsCompleted: true })
                continue;
            if (UploadCount >= Math.Max(0, uploadLimit) || (UploadCount > 0 && Stopwatch.GetTimestamp() >= deadline))
                break;
            RemoveJobAt(i);
            i--;
            if (!_entriesById.TryGetValue(job.RepresentationId, out var entry) || _applyFoliage is null)
                continue;

            FoliageReady result;
            try
            {
                result = job.FoliageTask.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                continue;
            }
            catch (Exception error)
            {
                _onError(error);
                continue;
            }
            if (result.Data is null)
                continue;

            long beforeCpu = entry.CpuBytes, beforeGpu = entry.GpuBytes;
            bool applied;
            try
            {
                UploadCount++;
                applied = _applyFoliage(entry.Graphics, result.Data);
            }
            catch (Exception error)
            {
                _onError(error);
                continue;
            }
            FoliageBuilds++;
            if (!applied)
            {
                FoliageSkips++;
                continue;
            }

            entry.Foliage = new FoliageStamp(job.DensityBucket);
            var (cpu, gpu) = Measure(entry.Graphics);
            cpu += MeasureFoliageRegions(entry.FoliageRegions);
            AdjustBytes(entry, cpu - beforeCpu, gpu - beforeGpu);
            entry.CpuBytes = cpu;
            entry.GpuBytes = gpu;
        }
    }

    // Drain to a fixed point: activating a cached LOD can change a displayed seam for
    // a coordinate visited earlier in this pass. Same-quality swaps do not propagate.
    private void SelectDirty()
    {
        while (_reselect.TryDequeue(out var coord))
        {
            _dirty.Remove(coord);
            if (!_demand.TryGetValue(coord, out var demand))
                continue;
            if (!_resident.TryGetValue(coord, out var chunk))
                continue;
            LastSelectionCount++;
            var quality = demand.Quality;
            if ((_active.TryGetValue(coord, out var active) && Matches(active.Stamp, chunk, _streamed, quality))
                || TryActivateCached(chunk, quality) || HasMatchingJob(chunk, quality))
            {
                _pendingBuild.Remove(coord);
                _staleSince.Remove(coord);
                continue;
            }
            // Keep old geometry visible while a replacement is built.
            if (_pendingBuild.Add(coord))
                _reprioritize = true;
        }
    }

    private bool TryActivateCached(TerrainReadChunk chunk, RenderQuality quality)
    {
        if (!_cached.TryGetValue(chunk.Coord, out var list))
        {
            CacheMisses++;
            return false;
        }
        Entry? best = null;
        int bestBoundary = -1;
        for (int i = 0; i < list.Count; i++)
        {
            var entry = list[i];
            if (!Matches(entry.Stamp, chunk, _streamed, quality))
                continue;
            int boundary = BoundaryStampCount(entry.Stamp);
            if (best is null || boundary > bestBoundary
                || (boundary == bestBoundary && entry.LastUse > best.LastUse))
            {
                best = entry;
                bestBoundary = boundary;
            }
        }
        if (best is not null)
        {
            CacheHits++;
            Activate(best);
            return true;
        }
        CacheMisses++;
        return false;
    }

    private static int BoundaryStampCount(Stamp stamp)
    {
        int count = 0;
        for (int i = 0; i < stamp.Neighbors.Length; i++)
            if (stamp.Neighbors[i] is not null)
                count++;
        return count;
    }

    private void ScheduleBudget(int workerLimit)
    {
        if (workerLimit <= 0 || _pendingBuild.Count == 0)
            return;
        int running = PendingCount;
        if (running >= workerLimit)
            return;
        if (_reprioritize)
        {
            _ready.Clear();
            foreach (var coord in _pendingBuild)
                Enqueue(coord);
            _reprioritize = false;
        }
        _scheduledThisPass.Clear();
        _deferred.Clear();
        while (running < workerLimit && _ready.TryDequeue(out var coord, out _))
        {
            if (!_pendingBuild.Contains(coord))
                continue;
            if (!_resident.TryGetValue(coord, out var chunk) || !_demand.TryGetValue(coord, out var demand))
            {
                _pendingBuild.Remove(coord);
                continue;
            }
            var quality = demand.Quality;
            if ((_retry.TryGetValue(coord, out var until) && until > DateTime.UtcNow)
                || !ShouldBuildNow(chunk, quality, out int reason))
            {
                _deferred.Add(coord);
                continue;
            }
            _pendingBuild.Remove(coord);
            try
            {
                Schedule(chunk, quality);
                _retry.Remove(coord);
                running++;
                _scheduledBuilds++;
                if (reason == 1) _qualityRebuilds++;
                else if (reason == 2)
                {
                    _departureRebuilds++;
                    if (_active.TryGetValue(coord, out var activeEntry) && AnyLostNeighborEvicted(activeEntry.Stamp, coord))
                        _departureEvicted++;
                    else
                        _departureDemandOnly++;
                }
                else if (reason == 3)
                {
                    _settleRebuilds++;
                    if (_active.TryGetValue(coord, out var activeEntry) && HasArrivedNeighbor(activeEntry.Stamp, coord))
                        _settleArrivals++;
                }
                _lastScheduled[coord] = _tick;
                _scheduledThisPass.Add(coord);
                _staleSince.Remove(coord);
            }
            catch (Exception error)
            {
                Fail(coord, error);
            }
        }
        foreach (var coord in _deferred)
            Enqueue(coord);

        void Enqueue(OctreeChunkCoord coord) =>
            _ready.Enqueue(coord, (_demand[coord].Score, coord.X, coord.Y, coord.Z));
    }

    private bool ShouldBuildNow(TerrainReadChunk chunk, RenderQuality quality, out int reason)
    {
        reason = 0;
        var coord = chunk.Coord;
        if (!_active.TryGetValue(coord, out var active))
        {
            // During loading the streamer knows which missing inputs are already requested.
            // Wait for their source data so the first build uses the final persistent cache key.
            // Without that gate, defer only on evidence of an imminent arrival: a merely
            // absent neighbour never defers.
            var waiting = WaitForNeighbor;
            bool defer = false;
            if (waiting is not null)
            {
                for (int i = 0; i < NeighborOffsets.Length; i++)
                    if (waiting(Neighbor(coord, i)))
                    {
                        defer = true;
                        break;
                    }
            }
            else
            {
                for (int i = 0; i < NeighborOffsets.Length; i++)
                {
                    var ncoord = Neighbor(coord, i);
                    if (!Participates(coord, i, out _))
                        continue;
                    if (_active.ContainsKey(ncoord))
                        continue;
                    // Evidence the neighbour will publish imminently: a surface job that was
                    // already in flight before this scheduling pass (not one scheduled earlier
                    // this same pass).
                    if (!(HasPendingBuild(ncoord) && !_scheduledThisPass.Contains(ncoord)))
                        continue;
                    defer = true;
                    break;
                }
            }

            // Bounded deferral: a neighbour that never arrives (a failed generation or an
            // undiscoverable column) must not hold a healthy chunk unmeshed until the global
            // warmup timeout expires.
            int waitTicks = waiting is null ? FirstBuildDeferTicks : Math.Max(1, NeighborWaitTicks);
            if (defer)
            {
                if (!_firstBuildDeferredSince.TryGetValue(coord, out int deferredSince))
                {
                    _firstBuildDeferredSince[coord] = _tick;
                    _staleSince.Remove(coord);
                    return false;
                }
                if (_tick - deferredSince < waitTicks)
                {
                    _staleSince.Remove(coord);
                    return false;
                }
                // Bounded window expired: build anyway so the chunk is never starved.
                _firstBuildDeferredSince.Remove(coord);
            }
            else
                _firstBuildDeferredSince.Remove(coord);
            _staleSince.Remove(coord);
            return true;
        }
        bool selfChanged = !active.Stamp.Target.Matches(chunk, WorldId(chunk.World))
            || !SameQuality(active.Stamp.Quality, quality)
            || active.Stamp.SmoothNormals != _smoothNormals
            || active.Stamp.Streamed != _streamed;
        if (selfChanged)
        {
            reason = 1;
            _staleSince.Remove(coord);
            return true;
        }
        // Neighbour-only changes are rate-limited so continuous presence churn cannot rebuild once
        // per tick; losing a participating neighbour leaves a real hole, so it is prioritised.
        if (_lastScheduled.TryGetValue(coord, out int last) && _tick - last < RebuildCooldownTicks)
            return false;
        if (LostNeighbour(active.Stamp, chunk))
        {
            reason = 2;
            _staleSince.Remove(coord);
            return true;
        }
        if (!_staleSince.TryGetValue(coord, out var since))
        {
            _staleSince[coord] = _tick;
            return false;
        }
        if (_tick - since < SettleTicks)
            return false;
        reason = 3;
        return true;
    }

    private bool LostNeighbour(Stamp stamp, TerrainReadChunk target)
    {
        for (int i = 0; i < stamp.Neighbors.Length; i++)
        {
            if (stamp.Neighbors[i] is null || IsCornerOnly(i))
                continue;
            var neighborCoord = Neighbor(target.Coord, i);
            // Eviction is not a terrain edit. Only a resident neighbour whose content actually
            // moved invalidates the seam; absence keeps the recorded boundary identity.
            if (!_resident.TryGetValue(neighborCoord, out var current))
                continue;
            if (!stamp.Neighbors[i]!.Value.Matches(current, WorldId(current.World))
                || !Participates(target.Coord, i, out _))
                return true;
        }
        return false;
    }

    private bool AnyLostNeighborEvicted(Stamp stamp, OctreeChunkCoord coord)
    {
        for (int i = 0; i < stamp.Neighbors.Length; i++)
        {
            if (stamp.Neighbors[i] is null || IsCornerOnly(i))
                continue;
            var neighbor = Neighbor(coord, i);
            if (!Participates(coord, i, out _) && !_resident.ContainsKey(neighbor))
                return true;
        }
        return false;
    }

    private bool HasArrivedNeighbor(Stamp stamp, OctreeChunkCoord coord)
    {
        for (int i = 0; i < stamp.Neighbors.Length; i++)
        {
            if (stamp.Neighbors[i] is not null)
                continue;
            if (Participates(coord, i, out _))
                return true;
        }
        return false;
    }

    private bool HasMatchingJob(TerrainReadChunk chunk, RenderQuality quality)
    {
        if (!_surfaceJobsByCoord.TryGetValue(chunk.Coord, out var jobs))
            return false;
        for (int i = 0; i < jobs.Count; i++)
        {
            if (!jobs[i].Cancellation.IsCancellationRequested
                && Matches(jobs[i].Stamp!, chunk, _streamed, quality))
                return true;
        }
        return false;
    }

    private bool IsWanted(Stamp stamp)
    {
        var coord = stamp.Target.Coord;
        if (!_demand.ContainsKey(coord))
            return false;
        if (!_resident.TryGetValue(coord, out var current) || !stamp.Target.Matches(current, WorldId(current.World)))
            return false;
        if (!TryGetRequestedQuality(coord, out var quality))
            return false;
        return Matches(stamp, current, _streamed, quality);
    }

    // A completed build stays useful to the cache even if its chunk is no longer resident when the
    // completion is drained: the same chunk routinely streams back in (local movement, leave/return),
    // and its representation is still valid. Mirror IsSourceStale: only a changed source is stale.
    // "Not resident" is not staleness -- discarding here throws away finished work and forces a
    // redundant rebuild on return.
    private bool IsSourceStaleJob(Stamp stamp)
    {
        if (stamp.Epoch != _epoch || stamp.Streamed != _streamed)
            return true;
        if (!_resident.TryGetValue(stamp.Target.Coord, out var current))
            return false;
        return !stamp.Target.Matches(current, WorldId(current.World));
    }

    private void UpdateRetention(Func<TerrainReadChunk, bool>? retainPublished, bool refresh)
    {
        // Only published coordinates that left demand need a grace period. Re-entering
        // demand removes them from this set before the next retention pass.
        if (_retained.Count == 0 || (!refresh && _tick % 15 != 0))
            return;
        foreach (var coord in _retained)
        {
            if (retainPublished is not null && _resident.TryGetValue(coord, out var chunk) && retainPublished(chunk))
            {
                _boundaryRetention.Remove(coord);
                continue;
            }
            // A published mesh whose seam was baked against this chunk is a presentation
            // dependency, not a content dependency. Keep the supporting mesh visible for as long
            // as a demanded neighbour still draws that seam. This is one level deep: support
            // meshes do not recursively retain their own neighbours.
            if (HasDemandedBoundaryDependent(coord))
            {
                _boundaryRetention.Remove(coord);
                continue;
            }
            // A departing chunk's mesh is still the only geometry covering its side of shared
            // boundaries. Keep it published briefly while adjacent chunks rebuild; it then moves
            // into the cache rather than being destroyed, so a return is a cache hit.
            if (_boundaryRetention.TryGetValue(coord, out int retainUntil))
            {
                if (_tick < retainUntil)
                    continue;
                _boundaryRetention.Remove(coord);
            }
            else
            {
                _boundaryRetention[coord] = _tick + BoundaryRetentionTicks;
                continue;
            }
            _retained.Remove(coord);
            if (_active.TryGetValue(coord, out var entry))
                Deactivate(entry);
        }
    }

    /// <summary>
    /// Whether a demanded, currently published chunk baked this coordinate into its seam. Such a
    /// mesh needs the supporting neighbour to remain drawn even after that neighbour leaves
    /// residency; otherwise the seam would expose a hole. Only demanded chunks anchor support,
    /// so retained boundary meshes cannot keep an ever-growing chain alive.
    /// </summary>
    private bool HasDemandedBoundaryDependent(OctreeChunkCoord coord)
    {
        for (int i = 0; i < NeighborOffsets.Length; i++)
        {
            var dependentCoord = Neighbor(coord, i);
            if (!_demand.ContainsKey(dependentCoord)
                || !_active.TryGetValue(dependentCoord, out var dependent))
                continue;
            for (int j = 0; j < dependent.Stamp.Neighbors.Length; j++)
            {
                if (dependent.Stamp.Neighbors[j] is not null
                    && Neighbor(dependentCoord, j).Equals(coord))
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Bounds an admitted persistent read. A slow or blocked store must not hold a worker slot or
    /// delay streaming, so a read that misses the deadline is observed as a cache miss and the
    /// job continues with its in-memory build. Cancellation still exits the job.
    /// </summary>
    private static async Task<byte[]?> AwaitPersistentProduct(Task<byte[]?> task, CancellationToken token)
    {
        const int DeadlineMs = 250;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        var timeout = Task.Delay(DeadlineMs, deadline.Token);
        var completed = await Task.WhenAny(task, timeout).ConfigureAwait(false);
        if (completed == task)
        {
            deadline.Cancel();
            return await task.ConfigureAwait(false);
        }
        // Observe the orphaned read before the cancellation throw: a cancelled job can still leave
        // this task to fault later, and an unobserved exception must not escape.
        ObserveOrphanedProduct(task);
        token.ThrowIfCancellationRequested();
        return null;
    }

    private static void ObserveOrphanedProduct(Task task) =>
        _ = task.ContinueWith(static t => { _ = t.Exception; },
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private void ScheduleFoliage(bool refresh, int workerLimit)
    {
        if (_applyFoliage is null || _foliageBuilder is null || !_foliageEnabled || _foliageDensity <= 0.01f)
            return;
        int budget = Math.Max(0, _budgets.FoliageBuildsPerTick);
        if (budget == 0)
            return;
        int maxInFlightFoliage = Math.Max(1, Math.Min(budget, Math.Max(2, workerLimit / 2)));
        int inFlightFoliage = PendingFoliageCount;
        if (inFlightFoliage >= maxInFlightFoliage)
            return;
        int remainingSlots = Math.Min(budget, maxInFlightFoliage - inFlightFoliage);
        if (!refresh && _tick - _lastFoliageScan < FoliageScanTicks)
            return;
        _lastFoliageScan = _tick;
        // The cursor advances monotonically and only wraps at the end. It must never be reset by a
        // demand refresh: refreshes happen every frame while the camera moves, and resetting would
        // re-inspect the same leading chunks forever, starving everything past the inspect window.
        if (_foliageCursor >= _wanted.Count)
            _foliageCursor = 0;

        int bucket = DensityBucket(_foliageDensity);
        int scheduled = 0;
        // Newly published/re-activated chunks first, so the chunk that just appeared on screen gets
        // its foliage without waiting for the sweep to come around.
        while (scheduled < remainingSlots && _foliageQueue.Count > 0)
        {
            int last = _foliageQueue.Count - 1;
            long id = _foliageQueue[last];
            _foliageQueue.RemoveAt(last);
            _foliageQueued.Remove(id);
            if (!_entriesById.TryGetValue(id, out var queued) || !queued.Active)
                continue;
            if (!NeedsFoliage(queued, bucket) || !FoliageEligible(queued.Stamp.Target.Region, queued.Foliage is not null))
                continue;
            if (HasFoliageJob(id))
                continue;
            ScheduleFoliageJob(queued, bucket);
            scheduled++;
        }

        int inspected = 0;
        int maxInspect = Math.Max(8, budget * 4);
        while (_foliageCursor < _wanted.Count && inspected < maxInspect && scheduled < remainingSlots)
        {
            var wantedCoord = _wanted[_foliageCursor++];
            inspected++;
            if (!_resident.TryGetValue(wantedCoord, out var chunk))
                continue;
            if (!_active.TryGetValue(chunk.Coord, out var entry))
                continue;
            if (!NeedsFoliage(entry, bucket))
                continue;
            if (!FoliageEligible(chunk.Region, entry.Foliage is not null))
                continue;
            if (HasFoliageJob(entry.RepresentationId))
                continue;
            ScheduleFoliageJob(entry, bucket);
            scheduled++;
        }
    }

    private static bool NeedsFoliage(Entry entry, int densityBucket)
        => entry.FoliageRegions.Count > 0
            && !(entry.Foliage is { } existing && existing.DensityBucket == densityBucket);

    /// <summary>
    /// Marks a representation as needing foliage. Cheap and idempotent; the periodic sweep is the
    /// backstop for chunks that were out of range when they became eligible.
    /// </summary>
    private void QueueFoliage(Entry entry)
    {
        if (_applyFoliage is null || _foliageBuilder is null || !_foliageEnabled || _foliageDensity <= 0.01f)
            return;
        if (entry.FoliageRegions.Count == 0)
            return;
        if (!NeedsFoliage(entry, DensityBucket(_foliageDensity)))
            return;
        if (_foliageQueued.Add(entry.RepresentationId))
            _foliageQueue.Add(entry.RepresentationId);
    }

    private bool HasFoliageJob(long representationId)
    {
        for (int i = 0; i < _jobs.Count; i++)
        {
            var job = _jobs[i];
            if (job.IsFoliage && job.RepresentationId == representationId)
                return true;
        }
        return false;
    }

    private static int DensityBucket(float density) => (int)MathF.Round(Math.Clamp(density, 0.05f, 3f) * 20f);

    private void ScheduleFoliageJob(Entry entry, int densityBucket)
    {
        var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        var regions = entry.FoliageRegions;
        var origin = entry.Stamp.Target.Region.Origin;
        float density = densityBucket / 20f;
        var job = new Job
        {
            Cancellation = cancellation,
            RepresentationId = entry.RepresentationId,
            Regions = regions,
            Origin = origin,
            Density = density,
            DensityBucket = densityBucket,
        };
        var builder = _foliageBuilder!;
        job.FoliageTask = Task.Factory.StartNew(async () =>
        {
            long segAllocStart = GC.GetAllocatedBytesForCurrentThread();
            try
            {
                byte[]? keyBytes = null;
                if (_persistentStore is { } persistentStore
                    && _foliageContentFingerprint is { } foliageFingerprint)
                {
                    try
                    {
                        string key = FoliagePersistentIdentity.BuildKey(regions, origin, densityBucket,
                            _worldSeed, foliageFingerprint, "v1");
                        keyBytes = Encoding.UTF8.GetBytes("F:" + key);
                        if (persistentStore.TryGet(keyBytes, out var getTask))
                        {
                            AddThreadAlloc(ref _foliageAllocBytes, segAllocStart);
                            segAllocStart = -1;
                            byte[]? cachedBytes = await AwaitPersistentProduct(getTask, token);
                            segAllocStart = GC.GetAllocatedBytesForCurrentThread();
                            if (cachedBytes is not null)
                            {
                                var cachedData = FoliageMeshDataCodec.Deserialize(cachedBytes);
                                token.ThrowIfCancellationRequested();
                                return new FoliageReady(cachedData);
                            }
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Cache failures, including malformed payloads, are misses.
                    }
                }

                var data = builder(regions, origin, density);
                token.ThrowIfCancellationRequested();

                if (data is not null && keyBytes is not null && _persistentStore is { } persistentStore2)
                {
                    try
                    {
                        byte[] payload = FoliageMeshDataCodec.Serialize(data);
                        if (persistentStore2.TryPut(keyBytes, payload, out var putTask))
                        {
                            _ = putTask.ContinueWith(t =>
                            {
                                if (t.IsFaulted && t.Exception is not null)
                                {
                                    var ignored = t.Exception;
                                }
                            }, TaskContinuationOptions.OnlyOnFaulted);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Persistence is best-effort; publication must not depend on it.
                    }
                }

                return new FoliageReady(data);
            }
            finally
            {
                if (segAllocStart >= 0)
                    AddThreadAlloc(ref _foliageAllocBytes, segAllocStart);
            }
        }, token, TaskCreationOptions.DenyChildAttach, LowPriorityTaskScheduler.Shared).Unwrap();
        _jobs.Add(job);
    }

    private void Schedule(TerrainReadChunk target, RenderQuality quality)
    {
        var coord = target.Coord;
        if (_surfaceJobsByCoord.TryGetValue(coord, out var existing) && existing.Count >= 2)
        {
            // Cancel the oldest still-live job (not a fixed slot that may already be cancelled), so
            // obsolete builds cannot accumulate and hold worker slots.
            for (int i = 0; i < existing.Count; i++)
            {
                if (existing[i].Cancellation.IsCancellationRequested)
                    continue;
                existing[i].Cancellation.Cancel();
                SupersededBuilds++;
                break;
            }
        }

        long snapshotStart = MeshDiagnostics.Enabled ? Stopwatch.GetTimestamp() : 0;
        var targetSnapshot = GetSnapshot(target);
        int count = _streamed ? NeighborOffsets.Length : 0;
        var adjacent = _streamed ? new ChunkStamp?[count] : [];
        var sources = new NeighborSource[count];
        var neighborQualities = new RenderQuality[count];
        for (int i = 0; i < count; i++)
        {
            var neighborCoord = Neighbor(coord, i);
            // A neighbour only participates in this chunk's seam if it will actually be drawn:
            // demanded (ranked) or already published. A resident-but-undemanded chunk draws
            // nothing, so culling a facing wall against it would leave an uncovered hole.
            if (Participates(coord, i, out var chunk))
            {
                adjacent[i] = ChunkStamp.Of(chunk, WorldId(chunk.World));
                // Seam geometry must match what the neighbour is currently displaying, not what it
                // has merely requested. This avoids publishing a new mesh beside an old neighbour.
                var neighborQuality = SeamQuality(neighborCoord);
                neighborQualities[i] = neighborQuality;
                sources[i] = new NeighborSource(chunk.Region, neighborCoord, chunk.Revision, GetSnapshot(chunk),
                    neighborQuality, chunk.World);
            }
            else
            {
                float size = target.Region.Size;
                var offset = NeighborOffsets[i];
                var origin = target.Region.Origin + (size * new Vector3(offset.X, offset.Y, offset.Z));
                sources[i] = new NeighborSource(new MeshRegion(origin, size), neighborCoord, -1, null, default);
            }
        }
        long snapshotTicks = MeshDiagnostics.Enabled ? Stopwatch.GetTimestamp() - snapshotStart : 0;

        // World incarnation ids are resolved on the owner thread: workers must not touch the
        // identity map, and a job keeps the ids of the worlds it was scheduled against.
        long targetWorldId = WorldId(target.World);
        var sourceWorldIds = new long[sources.Length];
        for (int i = 0; i < sources.Length; i++)
            sourceWorldIds[i] = WorldId(sources[i].World);

        bool smoothNormals = _smoothNormals;
        bool streamedMode = _streamed;
        var stamp = new Stamp(_epoch, ChunkStamp.Of(target, targetWorldId), adjacent, quality, neighborQualities, _streamed, smoothNormals);
        var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        var regionTarget = target.Region;
        long revisionTarget = target.Revision;
        var derived = _derived;
        var content = _content;
        long generation = _epoch;
        var metrics = MeshDiagnostics.Enabled ? new SurfaceMeshMetrics() : null;
        long queuedTicks = MeshDiagnostics.Enabled ? Stopwatch.GetTimestamp() : 0;
        var job = new Job
        {
            Stamp = stamp,
            Cancellation = cancellation,
            QueuedTicks = queuedTicks,
            SnapshotTicks = snapshotTicks,
        };
        var stage = StageUpload;
        job.SurfaceTask = Task.Factory.StartNew(async () =>
        {
            long segAllocStart = GC.GetAllocatedBytesForCurrentThread();
            try
            {
                if (MeshDiagnostics.Enabled)
#pragma warning disable CS0162 // Compiled out without LUNARRAY_DIAGNOSTICS.
                    job.StartTicks = Stopwatch.GetTimestamp();
#pragma warning restore CS0162

            string? persistentKey = null;
            byte[]? persistentKeyBytes = null;
            if (_persistentStore is { } persistentStore && _contentFingerprint is { } persistentFingerprint)
            {
                try
                {
                    string sourceHash = CachedSnapshotHash(targetSnapshot);
                    var identityNeighbors = new List<TerrainIdentityNeighbor>(sources.Length);
                    for (int i = 0; i < sources.Length; i++)
                    {
                        var source = sources[i];
                        string? neighborHash = source.Source is null ? null : CachedSnapshotHash(source.Source);
                        identityNeighbors.Add(new TerrainIdentityNeighbor(NeighborOffsets[i], neighborHash, source.Region,
                            source.Quality, false));
                    }
                    // v2: the surface culling algorithm changed (self-cell and normal checks).
                    // Keep old cached products from bypassing the corrected geometry.
                    persistentKey = TerrainPersistentIdentity.BuildKey(coord, regionTarget, sourceHash, identityNeighbors,
                        quality, smoothNormals, streamedMode, persistentFingerprint, "v2",
                        TerrainIdentityQuantization.FromOptions(new OctreeQuantizationOptions()));
                    persistentKeyBytes = Encoding.UTF8.GetBytes("T:" + persistentKey);
                    if (persistentStore.TryGet(persistentKeyBytes, out var getTask))
                    {
                        AddThreadAlloc(ref _meshAllocBytes, segAllocStart);
                        segAllocStart = -1;
                        byte[]? cachedBytes = await AwaitPersistentProduct(getTask, token);
                        segAllocStart = GC.GetAllocatedBytesForCurrentThread();
                        if (cachedBytes is not null)
                        {
                            var product = SurfaceDrawBatchCodec.DeserializeProduct(cachedBytes);
                            token.ThrowIfCancellationRequested();
                            var cachedSurface = new SurfaceMesh(Array.Empty<SurfaceSection>(),
                                product.Foliage.ToList(), Array.Empty<FeatherBoundary>(),
                                Array.Empty<BiomeBlendPoint>(), Array.Empty<MeshRegion>(), product.Stats);
                            if (MeshDiagnostics.Enabled)
#pragma warning disable CS0162 // Compiled out without LUNARRAY_DIAGNOSTICS.
                                job.EndTicks = Stopwatch.GetTimestamp();
#pragma warning restore CS0162
                            Interlocked.Increment(ref _persistentTerrainDecodes);
                            return new SurfaceReady(cachedSurface, product.Batches, 0, 0, 0, 0, metrics, stage?.Invoke(product.Batches));
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                }
            }

            long quantizeBefore = MeshDiagnostics.Enabled ? derived.Quantizations : 0;
            long quantizeStart = MeshDiagnostics.Enabled ? Stopwatch.GetTimestamp() : 0;
            // One deadline covers every persistent quantized lookup in this job, so a slow or
            // contended store can delay a worker by at most this long before it builds in memory.
            var quantizedReadBudget = _persistentStore is not null && _contentFingerprint is not null
                ? new QuantizedSurfaceReadBudget(TimeSpan.FromMilliseconds(100))
                : null;
            var targetSurface = derived.Get(coord, generation, revisionTarget, regionTarget, targetSnapshot,
                quality.EffectiveQuantizationLevel, targetWorldId, token, quantizedReadBudget);
            var neighbors = new MeshNeighbor[sources.Length];
            for (int i = 0; i < sources.Length; i++)
            {
                var source = sources[i];
                var snapshot = source.Source is null
                    ? null
                    : derived.Get(source.Coord, generation, source.Revision, source.Region, source.Source,
                        source.Quality.EffectiveQuantizationLevel, sourceWorldIds[i], token, quantizedReadBudget);
                neighbors[i] = new MeshNeighbor(source.Region, snapshot,
                    TessellationScale: source.Source is null ? 1f : source.Quality.EffectiveTessellationScale);
            }
            long quantizeTicks = MeshDiagnostics.Enabled ? Stopwatch.GetTimestamp() - quantizeStart : 0;
            long quantizeMisses = MeshDiagnostics.Enabled ? derived.Quantizations - quantizeBefore : 0;
            long meshStart = Stopwatch.GetTimestamp();
            var surface = AdaptiveSurfaceMesher.Build(targetSurface, content, quality, neighbors,
                cancellation: token, smoothNormals: smoothNormals, metrics: metrics);
            long meshTicks = Stopwatch.GetTimestamp() - meshStart;
            token.ThrowIfCancellationRequested();
            long convertStart = MeshDiagnostics.Enabled ? Stopwatch.GetTimestamp() : 0;
            var batches = SurfaceDrawBatches.Convert(surface, regionTarget.Origin, metrics: metrics);
            long convertTicks = MeshDiagnostics.Enabled ? Stopwatch.GetTimestamp() - convertStart : 0;
            if (persistentKeyBytes is not null && _persistentStore is { } persistentStore2)
            {
                try
                {
                    var product = new SurfaceBatchProduct(batches.ToArray(), surface.Foliage.ToArray(), surface.Stats);
                    byte[] payload = SurfaceDrawBatchCodec.SerializeProduct(product);
                    if (persistentStore2.TryPut(persistentKeyBytes, payload, out var putTask))
                    {
                        _ = putTask.ContinueWith(t =>
                        {
                            if (t.IsFaulted && t.Exception is not null)
                                _ = t.Exception;
                        }, TaskContinuationOptions.OnlyOnFaulted);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                }
            }
            if (MeshDiagnostics.Enabled)
#pragma warning disable CS0162 // Compiled out without LUNARRAY_DIAGNOSTICS.
                job.EndTicks = Stopwatch.GetTimestamp();
#pragma warning restore CS0162
            return new SurfaceReady(surface, batches, meshTicks, quantizeTicks, quantizeMisses, convertTicks, metrics, stage?.Invoke(batches));
            }
            finally
            {
                if (segAllocStart >= 0)
                    AddThreadAlloc(ref _meshAllocBytes, segAllocStart);
            }
        }, token, TaskCreationOptions.DenyChildAttach, LowPriorityTaskScheduler.Shared).Unwrap();

        _jobs.Add(job);
        if (!_surfaceJobsByCoord.TryGetValue(coord, out var list))
        {
            list = [];
            _surfaceJobsByCoord[coord] = list;
        }
        list.Add(job);
    }

    private static void AddThreadAlloc(ref long counter, long segStart)
    {
        long delta = GC.GetAllocatedBytesForCurrentThread() - segStart;
        if (delta > 0)
            Interlocked.Add(ref counter, delta);
    }

    private void RemoveJobAt(int index)
    {
        var job = _jobs[index];
        _jobs.RemoveAt(index);
        if (job.Stamp is { } stamp && _surfaceJobsByCoord.TryGetValue(stamp.Target.Coord, out var list))
        {
            list.Remove(job);
            if (list.Count == 0)
                _surfaceJobsByCoord.Remove(stamp.Target.Coord);
        }
        DisposeWhenComplete(job);
    }

    private static void DisposeWhenComplete(Job job)
    {
        var cancellation = job.Cancellation;
        var task = (Task?)job.SurfaceTask ?? job.FoliageTask;
        if (task is null || task.IsCompleted)
        {
            cancellation.Dispose();
            return;
        }
        _ = task.ContinueWith(static (_, state) => ((CancellationTokenSource)state!).Dispose(),
            cancellation, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void Activate(Entry entry)
    {
        var coord = entry.Stamp.Target.Coord;
        bool replacing = _active.TryGetValue(coord, out var previous) && !ReferenceEquals(previous, entry);
        bool cacheHit = entry.LruNode is not null;
        if (replacing)
            _replacementPublications++;
        else
            _newPublications++;
        if (cacheHit)
            _cacheReactivations++;
        if (cacheHit)
            RemoveFromCache(entry);
        if (replacing)
            Deactivate(previous!, replacing: true);
        if (replacing && !SameQuality(previous!.Stamp.Quality, entry.Stamp.Quality))
            MarkQualityNeighbors(coord);
        entry.DrawIndex = _drawables.Count;
        _drawables.Add(entry.View);
        entry.Active = true;
        entry.LastUse = ++_useClock;
        _active[coord] = entry;
        _activeCpuBytes += entry.CpuBytes;
        _activeGpuBytes += entry.GpuBytes;
        PublicationRevision++;
        Publications++;
        LastActivationWasCacheHit = cacheHit;
        LastActivationWasReplacement = replacing;
        PublicationChanged?.Invoke(entry.View, 1);
        QueueFoliage(entry);
    }

    private void Deactivate(Entry entry, bool replacing = false)
    {
        var coord = entry.Stamp.Target.Coord;
        if (_active.TryGetValue(coord, out var current) && ReferenceEquals(current, entry))
        {
            PublicationChanged?.Invoke(entry.View, -1);
            _active.Remove(coord);
            _activeCpuBytes = Math.Max(0, _activeCpuBytes - entry.CpuBytes);
            _activeGpuBytes = Math.Max(0, _activeGpuBytes - entry.GpuBytes);
            int last = _drawables.Count - 1;
            if (entry.DrawIndex != last)
            {
                var moved = _drawables[last];
                _drawables[entry.DrawIndex] = moved;
                _active[moved.Coord].DrawIndex = entry.DrawIndex;
            }
            _drawables.RemoveAt(last);
            entry.DrawIndex = -1;
            if (!replacing && _resident.ContainsKey(coord)
                && !SameQuality(entry.Stamp.Quality, SeamQuality(coord)))
                MarkNeighbors(coord);
        }
        entry.Active = false;
        PublicationRevision++;
        if (IsSourceStale(entry))
        {
            Retire(entry);
            return;
        }
        AddToCache(entry);
    }

    private void AddToCache(Entry entry)
    {
        var coord = entry.Stamp.Target.Coord;
        if (!_cached.TryGetValue(coord, out var list))
        {
            list = [];
            _cached[coord] = list;
        }
        else if (list.Contains(entry))
        {
            return;
        }
        list.Add(entry);
        entry.LastUse = ++_useClock;
        entry.LruNode = _lru.AddLast(entry);
        _entriesById[entry.RepresentationId] = entry;
        _cacheCpuBytes += entry.CpuBytes;
        _cacheGpuBytes += entry.GpuBytes;
        while (list.Count > Math.Max(1, _budgets.MaxRepresentationsPerChunk))
        {
            Entry? victim = null;
            for (int i = 0; i < list.Count; i++)
            {
                if (ReferenceEquals(list[i], entry))
                    continue;
                if (victim is null || list[i].LastUse < victim.LastUse)
                    victim = list[i];
            }
            if (victim is null)
                break;
            RemoveCached(victim, retire: true);
        }
    }

    private void RemoveFromCache(Entry entry)
    {
        var coord = entry.Stamp.Target.Coord;
        if (_cached.TryGetValue(coord, out var list))
        {
            list.Remove(entry);
            if (list.Count == 0)
                _cached.Remove(coord);
        }
        if (entry.LruNode is not null)
        {
            _lru.Remove(entry.LruNode);
            entry.LruNode = null;
        }
        _cacheCpuBytes = Math.Max(0, _cacheCpuBytes - entry.CpuBytes);
        _cacheGpuBytes = Math.Max(0, _cacheGpuBytes - entry.GpuBytes);
    }

    private void RemoveCached(Entry entry, bool retire)
    {
        RemoveFromCache(entry);
        _entriesById.Remove(entry.RepresentationId);
        if (retire)
            Retire(entry);
    }

    private void Retire(Entry entry)
    {
        _foliageQueued.Remove(entry.RepresentationId);
        _foliageQueue.Remove(entry.RepresentationId);
        _entriesById.Remove(entry.RepresentationId);
        Retire(entry.Graphics, entry.CpuBytes, entry.GpuBytes);
    }

    private void Retire(T graphics, long cpuBytes, long gpuBytes)
    {
        _retired.Enqueue((graphics, cpuBytes, gpuBytes));
        _pendingDisposalCpuBytes += cpuBytes;
        _pendingDisposalGpuBytes += gpuBytes;
    }

    private void ReleaseRetired(int releaseLimit)
    {
        for (int i = 0; i < Math.Max(0, releaseLimit) && _retired.TryDequeue(out var item); i++)
        {
            item.Graphics.Dispose();
            _pendingDisposalCpuBytes = Math.Max(0, _pendingDisposalCpuBytes - item.CpuBytes);
            _pendingDisposalGpuBytes = Math.Max(0, _pendingDisposalGpuBytes - item.GpuBytes);
        }
    }

    private void TrimCache()
    {
        // Reloaded per-coordinate limits also apply to settled caches, without another insertion.
        foreach (var list in _cached.Values.ToArray())
        {
            while (list.Count > Math.Max(1, _budgets.MaxRepresentationsPerChunk))
            {
                RemoveCached(list.MinBy(entry => entry.LastUse)!, retire: true);
                CacheEvictions++;
            }
        }
        while (_cacheCpuBytes > _budgets.CacheCpuBytes || _cacheGpuBytes > _budgets.CacheGpuBytes)
        {
            var node = _lru.First;
            if (node is null)
                break;
            RemoveCached(node.Value, retire: true);
            CacheEvictions++;
        }
    }

    private void AdjustBytes(Entry entry, long cpuDelta, long gpuDelta)
    {
        if (entry.Active)
        {
            _activeCpuBytes = Math.Max(0, _activeCpuBytes + cpuDelta);
            _activeGpuBytes = Math.Max(0, _activeGpuBytes + gpuDelta);
        }
        else
        {
            _cacheCpuBytes = Math.Max(0, _cacheCpuBytes + cpuDelta);
            _cacheGpuBytes = Math.Max(0, _cacheGpuBytes + gpuDelta);
        }
    }

    private void Fail(OctreeChunkCoord coord, Exception error)
    {
        if (_resident.ContainsKey(coord))
            _retry[coord] = DateTime.UtcNow.AddSeconds(1);
        MarkDirty(coord);
        _onError(error);
    }

    private (long Cpu, long Gpu) Measure(T graphics)
    {
        if (_measure is null)
            return (0, 0);
        var (cpu, gpu) = _measure(graphics);
        return (Math.Max(0, cpu), Math.Max(0, gpu));
    }

    internal static long MeasureMeshBuffers(int vertices, int triangles, bool atlas)
        => ((long)vertices * (atlas ? 52 : 36)) + ((long)triangles * 6);

    internal static long MeasureFoliageRegions(IReadOnlyList<FoliageRegion> regions)
    {
        long bytes = regions.Count == 0 ? 0 : 24 + (regions.Count * 8L);
        foreach (var region in regions)
        {
            bytes += 48 + 24 + (region.WorldContours.Count * 8L);
            foreach (var contour in region.WorldContours)
                bytes += 24 + (contour.Count * 12L);
        }
        return bytes;
    }

    private SurfaceOctree GetSnapshot(TerrainReadChunk chunk)
    {
        if (_snapshots.TryGetValue(chunk.Coord, out var snapshot))
        {
            if (snapshot.Source == chunk)
                return snapshot.Octree;
            // Incremental refresh: reuse the previous copy's untouched subtrees when the edit
            // delta starts exactly at the revision we last snapshotted. The streamer only
            // attaches a delta for a single revision step, so a stale or multi-step mismatch
            // falls through to a full copy (always correct, just less cheap).
            if (chunk.ChangedPaths is { Count: > 0 } changed
                && ReferenceEquals(snapshot.Source.World, chunk.World)
                && snapshot.Source.Revision == chunk.ChangedFromRevision
                && chunk.Revision > snapshot.Source.Revision)
            {
                var refreshed = snapshot.Octree.Refresh(chunk.World.Root, _content, changed);
                _snapshots[chunk.Coord] = new Snapshot(chunk, refreshed);
                IncrementalSnapshotCount++;
                return refreshed;
            }
        }
        var copied = new SurfaceOctree(chunk.World.Root, chunk.Region, _content);
        _snapshots[chunk.Coord] = new Snapshot(chunk, copied);
        return copied;
    }

    /// <summary>
    /// Quality a neighbour's boundary geometry is built against: displayed quality first, then
    /// requested quality for a neighbour that has not published yet.
    /// </summary>
    private RenderQuality SeamQuality(OctreeChunkCoord coord)
    {
        if (_active.TryGetValue(coord, out var entry))
            return Normalize(entry.Stamp.Quality);
        if (_demand.TryGetValue(coord, out var demand))
            return demand.Quality;
        if (_resident.TryGetValue(coord, out var chunk))
            return Normalize(_qualityFor(coord, chunk.Region));
        return RenderQuality.Default;
    }

    private static RenderQuality Normalize(RenderQuality quality)
        => new(quality.EffectiveQuantizationLevel, quality.EffectiveTessellationScale);

    private static bool SameQuality(RenderQuality a, RenderQuality b)
        => a.EffectiveQuantizationLevel == b.EffectiveQuantizationLevel
           && MathF.Abs(a.EffectiveTessellationScale - b.EffectiveTessellationScale) <= 1e-4f;

    /// <summary>Exact dependency comparison: source revision/world, requested quality, smooth
    /// normals, streamed mode and every participating neighbour's presence, revision and displayed
    /// quality. A mismatch means "not suitable now"; it does not invalidate a cached product.</summary>
    private bool Matches(Stamp stamp, TerrainReadChunk target, bool streamed, RenderQuality quality)
    {
        if (stamp.Epoch != _epoch || stamp.Streamed != streamed)
            return false;
        if (!stamp.Target.Matches(target, WorldId(target.World)) || !SameQuality(stamp.Quality, quality))
            return false;
        if (stamp.SmoothNormals != _smoothNormals)
            return false;
        for (int i = 0; i < stamp.Neighbors.Length; i++)
        {
            var neighborCoord = Neighbor(target.Coord, i);
            // Residency is presentation state, not content identity. An absent neighbour has not
            // changed the deterministic terrain it contains, so its recorded stamp stays valid.
            if (!_resident.TryGetValue(neighborCoord, out var current))
                continue;
            bool participates = Participates(target.Coord, i, out _);
            if (stamp.Neighbors[i] is { } recorded)
            {
                if (!recorded.Matches(current, WorldId(current.World)))
                    return false;
                if (!participates)
                    return false;
                // A participating neighbour's displayed quality (including corner-only neighbours,
                // whose vertices are welded into this mesh) is a baked dependency.
                if (!SameQuality(SeamQuality(neighborCoord), stamp.NeighborQualities[i]))
                    return false;
            }
            // An already-built representation never becomes invalid because a neighbour later
            // became resident. Its boundary was closed without that neighbour, and the newer chunk
            // conforms to it when built. Rebuilding here made residency part of geometry identity.
            else if (participates)
                continue;
        }
        return true;
    }

    /// <summary>
    /// Whether a neighbour participates in this chunk's boundary. Participation depends strictly
    /// on world residency (<c>_resident</c>), never on render demand or active publication state,
    /// so camera translation and demand changes cannot invalidate unchanged geometry.
    /// </summary>
    private bool Participates(OctreeChunkCoord coord, out TerrainReadChunk chunk)
        => _resident.TryGetValue(coord, out chunk);

    private sealed class InteractionCache
    {
        public TerrainReadChunk? Target;
        public readonly TerrainReadChunk?[] Sources = new TerrainReadChunk?[26];
        public readonly bool[] Result = new bool[26];
    }

    private readonly Dictionary<OctreeChunkCoord, InteractionCache> _interaction = [];

    /// <summary>
    /// Whether resident neighbour <paramref name="i"/> of <paramref name="target"/> is a geometry
    /// dependency: it must be resident AND mutually reach the target's volume. Empty chunks and
    /// neighbours that do not touch the shared boundary cannot alter the mesh, so their arrival
    /// or eviction must not invalidate it. Purely data-driven (never demand or display state).
    /// </summary>
    private bool Participates(OctreeChunkCoord target, int i, out TerrainReadChunk chunk)
    {
        if (!_resident.TryGetValue(Neighbor(target, i), out chunk))
            return false;
        if (!_resident.TryGetValue(target, out var targetChunk))
            return true;
        if (!_interaction.TryGetValue(target, out var cache))
            _interaction[target] = cache = new InteractionCache();
        if (cache.Target is not { } cachedTarget || cachedTarget != targetChunk)
        {
            cache.Target = targetChunk;
            Array.Clear(cache.Sources);
        }
        if (cache.Sources[i] is { } known && known == chunk)
        {
            if (cache.Result[i])
                return true;
            chunk = default;
            return false;
        }
        bool interacts = GetSnapshot(targetChunk).InteractsWith(GetSnapshot(chunk));
        cache.Sources[i] = chunk;
        cache.Result[i] = interacts;
        if (interacts)
            return true;
        chunk = default;
        return false;
    }

    private static bool IsCornerOnly(int neighborIndex)
    {
        var offset = NeighborOffsets[neighborIndex];
        return offset.X != 0 && offset.Y != 0 && offset.Z != 0;
    }

    private static OctreeChunkCoord Neighbor(OctreeChunkCoord coord, int i)
    {
        var offset = NeighborOffsets[i];
        return new OctreeChunkCoord(coord.X + offset.X, coord.Y + offset.Y, coord.Z + offset.Z);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (var job in _jobs)
        {
            job.Cancellation.Cancel();
            DisposeWhenComplete(job);
        }
        _jobs.Clear();
        foreach (var entry in _active.Values)
        {
            PublicationChanged?.Invoke(entry.View, -1);
            entry.Graphics.Dispose();
        }
        _active.Clear();
        foreach (var list in _cached.Values)
        foreach (var entry in list)
            entry.Graphics.Dispose();
        _cached.Clear();
        _lru.Clear();
        _entriesById.Clear();
        while (_retired.TryDequeue(out var item))
            item.Graphics.Dispose();
        _drawables.Clear();
        _snapshots.Clear();
        _derived.Prune(static _ => false);
    }
}
