using System.Diagnostics;
using System.Numerics;
using LunarRay.Core.Mesher;
using LunarRay.Core.World.Streaming;

namespace LunarRay.Core.Renderer;

/// <summary>Render interest and publication. The owner thread supplies resident world observations.</summary>
internal sealed class TerrainRenderWork<T> : IDisposable where T : IDisposable
{
    internal sealed record Published(OctreeChunkCoord Coord, MeshRegion Region, T Graphics, SurfaceBuildStats Stats,
        RenderQuality Quality, long Sequence);
    private sealed record Snapshot(TerrainReadChunk Source, SurfaceOctree Octree);
    private sealed record Stamp(long Epoch, TerrainReadChunk Target, TerrainReadChunk?[] Neighbors,
        RenderQuality Quality, RenderQuality[] NeighborQualities, bool FoliageEligible, bool SmoothNormals);
    private sealed record NeighborSource(MeshRegion Region, OctreeChunkCoord Coord, long Revision,
        SurfaceOctree? Source, RenderQuality Quality);
    private sealed record Ready(SurfaceMesh Surface, IReadOnlyList<SurfaceDrawBatch> Batches,
        IReadOnlyDictionary<string, FoliageMeshData>? Foliage, long BuildTicks);
    private sealed record Job(Stamp Stamp, CancellationTokenSource Cancellation, Task<Ready> Task);
    private sealed record Publication(Stamp Stamp, Published Value);

    private static readonly OctreeChunkCoord[] NeighborOffsets = (
        from x in Enumerable.Range(-1, 3)
        from y in Enumerable.Range(-1, 3)
        from z in Enumerable.Range(-1, 3)
        where x != 0 || y != 0 || z != 0
        select new OctreeChunkCoord(x, y, z)).ToArray();

    private const int SettleTicks = 2;
    private const int RebuildCooldownTicks = 4;
    private const int BoundaryRetentionTicks = 12;
    // Foliage eligibility uses a widened exit threshold so a chunk that is already foliaged does
    // not rebuild every time the camera jitters across the range boundary.
    private const float FoliageHysteresisFraction = 0.15f;
    private const float FoliageHysteresisMin = 8f;

    private static readonly Comparison<(TerrainReadChunk Chunk, float Score)> WantedComparison = static (a, b) =>
    {
        int c = a.Score.CompareTo(b.Score);
        if (c != 0) return c;
        c = a.Chunk.Coord.X.CompareTo(b.Chunk.Coord.X);
        if (c != 0) return c;
        c = a.Chunk.Coord.Y.CompareTo(b.Chunk.Coord.Y);
        if (c != 0) return c;
        return a.Chunk.Coord.Z.CompareTo(b.Chunk.Coord.Z);
    };

    private readonly Dictionary<OctreeChunkCoord, TerrainReadChunk> _resident = [];
    private readonly Dictionary<OctreeChunkCoord, Snapshot> _snapshots = [];
    private readonly Dictionary<OctreeChunkCoord, Job> _jobs = [];
    private readonly Dictionary<OctreeChunkCoord, Publication> _published = [];
    private readonly Dictionary<OctreeChunkCoord, DateTime> _retry = [];
    private readonly Queue<T> _retired = new();
    private readonly ISurfaceContent _content;
    private readonly Func<SurfaceMesh, IReadOnlyList<SurfaceDrawBatch>, IReadOnlyDictionary<string, FoliageMeshData>?, T> _upload;
    private readonly Action<Exception> _onError;
    private readonly Func<OctreeChunkCoord, MeshRegion, RenderQuality> _qualityFor;
    private readonly Func<SurfaceMesh, Vector3, float, IReadOnlyDictionary<string, FoliageMeshData>?>? _foliageBuilder;
    private readonly QuantizedSurfaceCache _derived;
    private bool _foliageEnabled;
    private float _foliageDensity;
    private Vector3 _foliageCamera;
    private float _foliageRange;
    private bool _smoothNormals = true;
    private readonly Dictionary<OctreeChunkCoord, int> _rank = [];
    private readonly List<(TerrainReadChunk Chunk, float Score)> _wanted = [];
    private readonly List<OctreeChunkCoord> _publishedCoords = [];
    private readonly List<OctreeChunkCoord> _snapshotCoords = [];
    private readonly List<OctreeChunkCoord> _retryCoords = [];
    private readonly List<OctreeChunkCoord> _jobCoords = [];
    private readonly List<OctreeChunkCoord> _completedCoords = [];
    private readonly List<OctreeChunkCoord> _staleCoords = [];
    private readonly Dictionary<OctreeChunkCoord, int> _staleSince = [];
    private readonly Dictionary<OctreeChunkCoord, int> _lastScheduled = [];
    private readonly List<OctreeChunkCoord> _cooldownCoords = [];
    private readonly Dictionary<OctreeChunkCoord, RenderQuality> _requested = [];
    private readonly Dictionary<OctreeChunkCoord, int> _boundaryRetention = [];
    private int _tick;
    private readonly Comparison<OctreeChunkCoord> _byRank;
    private long _epoch = long.MinValue;
private long _publishSequence;
    private long _lastBuildTicks;
    private long _totalBuildTicks;
    private long _buildSamples;
    private long _scheduledBuilds;
    private long _qualityRebuilds;
    private long _departureRebuilds;
    private long _settleRebuilds;
    private bool _disposed;

    internal TerrainRenderWork(ISurfaceContent content,
        Func<SurfaceMesh, IReadOnlyList<SurfaceDrawBatch>, IReadOnlyDictionary<string, FoliageMeshData>?, T> upload,
        Action<Exception> onError, Func<OctreeChunkCoord, MeshRegion, RenderQuality>? qualityFor = null,
        Func<SurfaceMesh, Vector3, float, IReadOnlyDictionary<string, FoliageMeshData>?>? foliageBuilder = null)
    {
        _content = content;
        _upload = upload;
        _onError = onError;
        _qualityFor = qualityFor ?? ((_, _) => RenderQuality.Default);
        _foliageBuilder = foliageBuilder;
        _derived = new QuantizedSurfaceCache(content);
        _byRank = (a, b) => _rank.GetValueOrDefault(a, int.MaxValue).CompareTo(_rank.GetValueOrDefault(b, int.MaxValue));
    }

    internal IEnumerable<Published> Drawables => _published.Values.Select(item => item.Value);

    /// <summary>Owner-thread foliage build policy for future jobs. In-flight jobs keep their capture.</summary>
    internal void SetFoliagePolicy(bool enabled, float density, Vector3 camera, float maxDistance)
    {
        _foliageEnabled = enabled;
        _foliageDensity = density;
        _foliageCamera = camera;
        _foliageRange = MathF.Max(0f, maxDistance);
    }

    internal void SetSmoothNormals(bool smoothNormals) => _smoothNormals = smoothNormals;

    /// <summary>
    /// Whether a chunk's published graphics should contain foliage. A chunk that already has foliage
    /// keeps it until it is clearly out of range (hysteresis), so boundary jitter does not rebuild it
    /// every frame; one that has none starts only once it is within range.
    /// </summary>
    private bool FoliageEligible(MeshRegion region, bool currentlyEligible)
    {
        if (_foliageBuilder is null || !_foliageEnabled || _foliageDensity <= 0.01f)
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
        if (!_published.ContainsKey(center))
            return false;
        for (int x = -1; x <= 1; x++)
        for (int z = -1; z <= 1; z++)
        {
            var coord = new OctreeChunkCoord(center.X + x, center.Y, center.Z + z);
            if (_resident.ContainsKey(coord) && !_published.ContainsKey(coord))
                return false;
        }
        return true;
    }
    internal int PendingCount => _jobs.Count;
    internal int SelectedCount { get; private set; }
    internal int UploadCount { get; private set; }
    internal long CancelledBuilds { get; private set; }
    internal bool IsPublished(OctreeChunkCoord coord) => _published.ContainsKey(coord);
    internal bool IsDemanded(OctreeChunkCoord coord) => _rank.ContainsKey(coord);
    internal bool HasPendingBuild(OctreeChunkCoord coord) => _jobs.ContainsKey(coord);
    internal bool HasSnapshot(OctreeChunkCoord coord) => _snapshots.ContainsKey(coord);
    internal bool TryGetPublishedStats(OctreeChunkCoord coord, out SurfaceBuildStats stats)
    {
        if (_published.TryGetValue(coord, out var publication))
        {
            stats = publication.Value.Stats;
            return true;
        }
        stats = default;
        return false;
    }
    internal long PublicationRevision { get; private set; }
    internal long IncrementalSnapshotCount { get; private set; }
    internal QuantizedSurfaceCache DerivedCache => _derived;
    internal double LastBuildMs => _lastBuildTicks * 1000.0 / Stopwatch.Frequency;
    internal double AverageBuildMs => _buildSamples == 0 ? 0
        : _totalBuildTicks * 1000.0 / Stopwatch.Frequency / _buildSamples;
    internal long ScheduledBuilds => _scheduledBuilds;
    internal long QualityRebuilds => _qualityRebuilds;
    internal long DepartureRebuilds => _departureRebuilds;
    internal long SettleRebuilds => _settleRebuilds;
    internal bool TryGetRequestedQuality(OctreeChunkCoord coord, out RenderQuality quality)
        => _requested.TryGetValue(coord, out quality);
    internal Task WaitForBuildsAsync() => Task.WhenAll(_jobs.Values.Select(job => job.Task));

    internal void Tick(long epoch, IReadOnlyList<TerrainReadChunk> resident, Func<TerrainReadChunk, float?> priority,
        int workerLimit, int uploadLimit, int releaseLimit, bool streamed = true,
        Func<TerrainReadChunk, bool>? retainPublished = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _tick++;
        if (epoch != _epoch)
        {
            foreach (var job in _jobs.Values)
                job.Cancellation.Cancel();
            foreach (var item in _published.Values)
                _retired.Enqueue(item.Value.Graphics);
            if (_published.Count != 0)
                PublicationRevision++;
            _published.Clear();
            _snapshots.Clear();
            _derived.Prune(static _ => false);
            _retry.Clear();
            _staleSince.Clear();
            _lastScheduled.Clear();
            _requested.Clear();
            _boundaryRetention.Clear();
            _epoch = epoch;
        }

        _resident.Clear();
        foreach (var chunk in resident)
            _resident.Add(chunk.Coord, chunk);

        _wanted.Clear();
        foreach (var chunk in resident)
        {
            var score = priority(chunk);
            if (score.HasValue)
                _wanted.Add((chunk, score.GetValueOrDefault()));
        }
        _wanted.Sort(WantedComparison);
        _rank.Clear();
        for (int i = 0; i < _wanted.Count; i++)
            _rank.Add(_wanted[i].Chunk.Coord, i);
        SelectedCount = _rank.Count;
        UploadCount = 0;

        _publishedCoords.Clear();
        foreach (var coord in _published.Keys)
            _publishedCoords.Add(coord);
        for (int i = 0; i < _publishedCoords.Count; i++)
        {
            var coord = _publishedCoords[i];
            if (_rank.ContainsKey(coord) || retainPublished is not null
                && _resident.TryGetValue(coord, out var chunk) && retainPublished(chunk))
            {
                _boundaryRetention.Remove(coord);
                continue;
            }
            // A departing chunk's mesh is still the only geometry covering its side of shared
            // boundaries. Keep it alive briefly while adjacent chunks rebuild; retire it only
            // after a bounded window, so a missing boundary is never exposed without a
            // replacement already in flight.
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
            _retired.Enqueue(_published[coord].Value.Graphics);
            _published.Remove(coord);
            PublicationRevision++;
        }
        _snapshotCoords.Clear();
        foreach (var coord in _snapshots.Keys)
            _snapshotCoords.Add(coord);
        for (int i = 0; i < _snapshotCoords.Count; i++)
        {
            var coord = _snapshotCoords[i];
            if (!_resident.ContainsKey(coord))
                _snapshots.Remove(coord);
        }
        _derived.Prune(_resident.ContainsKey);
        _retryCoords.Clear();
        foreach (var coord in _retry.Keys)
            _retryCoords.Add(coord);
        for (int i = 0; i < _retryCoords.Count; i++)
        {
            var coord = _retryCoords[i];
            if (!_rank.ContainsKey(coord))
                _retry.Remove(coord);
        }

        _jobCoords.Clear();
        foreach (var coord in _jobs.Keys)
            _jobCoords.Add(coord);
        for (int i = 0; i < _jobCoords.Count; i++)
        {
            var coord = _jobCoords[i];
            var job = _jobs[coord];
            bool cancel = job.Stamp.Epoch != _epoch
                || streamed != (job.Stamp.Neighbors.Length != 0)
                || !_rank.ContainsKey(coord)
                || !_resident.TryGetValue(coord, out var residentChunk)
                || !residentChunk.Equals(job.Stamp.Target)
                || !SameQuality(job.Stamp.Quality, Quality(coord, job.Stamp.Target.Region))
                || !NeighborQualitiesCurrent(job.Stamp);
            if (!cancel)
                continue;
            if (!job.Cancellation.IsCancellationRequested)
            {
                job.Cancellation.Cancel();
                CancelledBuilds++;
            }
        }

        _completedCoords.Clear();
        foreach (var (coord, job) in _jobs)
        {
            if (job.Task.IsCompleted)
                _completedCoords.Add(coord);
        }
        _completedCoords.Sort(_byRank);
        for (int i = 0; i < _completedCoords.Count; i++)
        {
            var coord = _completedCoords[i];
            var job = _jobs[coord];
            bool publish = _rank.ContainsKey(coord) && !job.Cancellation.IsCancellationRequested && job.Stamp.Epoch == _epoch;
            if (publish && UploadCount >= Math.Max(0, uploadLimit))
                continue;
            _jobs.Remove(coord);
            job.Cancellation.Dispose();
            try
            {
                var result = job.Task.GetAwaiter().GetResult();
                if (!publish)
                    continue;
                UploadCount++;
                var replacement = new Published(job.Stamp.Target.Coord, job.Stamp.Target.Region,
                    _upload(result.Surface, result.Batches, result.Foliage), result.Surface.Stats, job.Stamp.Quality, ++_publishSequence);
                _lastBuildTicks = result.BuildTicks;
                _totalBuildTicks += result.BuildTicks;
                _buildSamples++;
                if (_published.TryGetValue(coord, out var previous))
                    _retired.Enqueue(previous.Value.Graphics);
                _published[coord] = new Publication(job.Stamp, replacement);
                PublicationRevision++;
                _retry.Remove(coord);
            }
            catch (OperationCanceledException) when (!publish)
            {
            }
            catch (Exception error)
            {
                if (publish)
                    Fail(coord, error);
            }
        }

        for (int i = 0; i < Math.Max(0, releaseLimit) && _retired.TryDequeue(out var graphics); i++)
            graphics.Dispose();

        foreach (var (chunk, _) in _wanted)
        {
            if (_jobs.Count >= Math.Max(0, workerLimit))
                break;
            if (_jobs.ContainsKey(chunk.Coord) || _retry.TryGetValue(chunk.Coord, out var retry) && retry > DateTime.UtcNow)
                continue;
            var quality = Quality(chunk.Coord, chunk.Region);
            _requested[chunk.Coord] = quality;
            int rebuildReason = 0;
            if (_published.TryGetValue(chunk.Coord, out var previous))
            {
                if (IsCurrent(previous.Stamp, streamed))
                {
                    _staleSince.Remove(chunk.Coord);
                    continue;
                }
                bool targetChanged = !_resident.TryGetValue(chunk.Coord, out var residentChunk)
                    || !residentChunk.Equals(previous.Stamp.Target);
                // A quality change is a requested-representation change: rebuild promptly rather
                // than waiting for the neighbour settle window. Hysteresis already debounces the
                // band boundary, so this does not thrash on small movement.
                bool qualityChanged = !SameQuality(previous.Stamp.Quality, quality)
                    || !NeighborQualitiesCurrent(previous.Stamp);
                // Foliage eligibility changes when the camera enters range or the policy toggles.
                // Treat it like a requested-representation change so bare chunks fill in promptly.
                bool foliageChanged = previous.Stamp.FoliageEligible
                    != FoliageEligible(chunk.Region, previous.Stamp.FoliageEligible);
                bool smoothNormalsChanged = previous.Stamp.SmoothNormals != _smoothNormals;
                // Losing a participating neighbour is not symmetric with gaining one: the published
                // mesh culled its shared wall, so retaining it leaves a real hole. Rebuild now.
                bool lostNeighbour = false;
                for (int i = 0; i < previous.Stamp.Neighbors.Length; i++)
                {
                    if (previous.Stamp.Neighbors[i] is null || IsCornerOnly(i))
                        continue;
                    if (!_resident.ContainsKey(Neighbor(chunk.Coord, i)))
                    {
                        lostNeighbour = true;
                        break;
                    }
                }
                bool selfChanged = targetChanged || qualityChanged || foliageChanged || smoothNormalsChanged;
                if (selfChanged)
                {
                    rebuildReason = 1;
                    _staleSince.Remove(chunk.Coord);
                }
                else
                {
                    // Neighbour-only changes (arrival, departure, revision) are rate-limited. A
                    // departure is still scheduled ahead of a settle-only refinement, but cannot
                    // rebuild once per tick under continuous presence churn.
                    if (_lastScheduled.TryGetValue(chunk.Coord, out int lastScheduled)
                        && _tick - lastScheduled < RebuildCooldownTicks)
                        continue;
                    if (lostNeighbour)
                    {
                        rebuildReason = 2;
                        _staleSince.Remove(chunk.Coord);
                    }
                    else
                    {
                        // Coalesce neighbour-only refinements: start a settle episode the first
                        // time we notice the chunk is stale and keep it while it stays stale. Do
                        // NOT reset on every neighbour change -- a chunk whose neighbour set
                        // churns each tick would otherwise never reach the settle window.
                        if (!_staleSince.TryGetValue(chunk.Coord, out var since))
                        {
                            since = _tick;
                            _staleSince[chunk.Coord] = since;
                        }
                        if (_tick - since < SettleTicks)
                            continue;
                        rebuildReason = 3;
                    }
                }
            }
            try
            {
                Schedule(chunk, streamed, quality);
                _scheduledBuilds++;
                if (rebuildReason == 1) _qualityRebuilds++;
                else if (rebuildReason == 2) _departureRebuilds++;
                else if (rebuildReason == 3) _settleRebuilds++;
                _staleSince.Remove(chunk.Coord);
                _lastScheduled[chunk.Coord] = _tick;
            }
            catch (Exception error)
            {
                Fail(chunk.Coord, error);
            }
        }

        _staleCoords.Clear();
        foreach (var coord in _staleSince.Keys)
            _staleCoords.Add(coord);
        for (int i = 0; i < _staleCoords.Count; i++)
        {
            var coord = _staleCoords[i];
            if (!_rank.ContainsKey(coord))
            {
                _staleSince.Remove(coord);
                continue;
            }
            if (_published.TryGetValue(coord, out var current) && IsCurrent(current.Stamp, streamed))
            {
                _staleSince.Remove(coord);
            }
        }

        _cooldownCoords.Clear();
        foreach (var coord in _lastScheduled.Keys)
            _cooldownCoords.Add(coord);
        for (int i = 0; i < _cooldownCoords.Count; i++)
        {
            if (!_resident.ContainsKey(_cooldownCoords[i]))
                _lastScheduled.Remove(_cooldownCoords[i]);
        }

        _cooldownCoords.Clear();
        foreach (var coord in _requested.Keys)
            _cooldownCoords.Add(coord);
        for (int i = 0; i < _cooldownCoords.Count; i++)
        {
            if (!_rank.ContainsKey(_cooldownCoords[i]))
                _requested.Remove(_cooldownCoords[i]);
        }
    }

    private void Fail(OctreeChunkCoord coord, Exception error)
    {
        _retry[coord] = DateTime.UtcNow.AddSeconds(1);
        _onError(error);
    }

    private void Schedule(TerrainReadChunk target, bool streamed, RenderQuality quality)
    {
        var targetSnapshot = GetSnapshot(target);
        int count = streamed ? NeighborOffsets.Length : 0;
        var adjacent = streamed ? new TerrainReadChunk?[count] : [];
        var sources = new NeighborSource[count];
        var neighborQualities = new RenderQuality[count];
        for (int i = 0; i < count; i++)
        {
            var coord = Neighbor(target.Coord, i);
            if (_resident.TryGetValue(coord, out var chunk))
            {
                adjacent[i] = chunk;
                // Seam geometry must match what the neighbour is currently displaying, not what it
                // has merely requested. This avoids publishing a new mesh beside an old neighbour.
                var neighborQuality = SeamQuality(coord, chunk.Region);
                neighborQualities[i] = neighborQuality;
                sources[i] = new NeighborSource(chunk.Region, coord, chunk.Revision, GetSnapshot(chunk),
                    neighborQuality);
            }
            else
            {
                float size = target.Region.Size;
                var offset = NeighborOffsets[i];
                var origin = target.Region.Origin + size * new Vector3(offset.X, offset.Y, offset.Z);
                sources[i] = new NeighborSource(new MeshRegion(origin, size), coord, -1, null, default);
            }
        }

        bool foliageWasEligible = _published.TryGetValue(target.Coord, out var previousPublication)
            && previousPublication.Stamp.FoliageEligible;
        bool smoothNormals = _smoothNormals;
        var stamp = new Stamp(_epoch, target, adjacent, quality, neighborQualities,
            FoliageEligible(target.Region, foliageWasEligible), smoothNormals);
        var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        var coordTarget = target.Coord;
        var regionTarget = target.Region;
        long revisionTarget = target.Revision;
        bool buildFoliage = stamp.FoliageEligible;
        float foliageDensity = _foliageDensity;
        // Quality and the coherent source revision are captured here; every worker owns them.
        var task = Task.Run(() =>
        {
            var targetSurface = Resolve(targetSnapshot, coordTarget, revisionTarget, regionTarget, quality, token);
            var neighbors = new MeshNeighbor[sources.Length];
            for (int i = 0; i < sources.Length; i++)
            {
                var source = sources[i];
                var snapshot = source.Source is null
                    ? null
                    : Resolve(source.Source, source.Coord, source.Revision, source.Region, source.Quality, token);
                neighbors[i] = new MeshNeighbor(source.Region, snapshot,
                    TessellationScale: source.Source is null ? 1f : source.Quality.EffectiveTessellationScale);
            }
            long meshStart = Stopwatch.GetTimestamp();
            var surface = AdaptiveSurfaceMesher.Build(targetSurface, _content, quality, neighbors,
                cancellation: token, smoothNormals: smoothNormals);
            long meshTicks = Stopwatch.GetTimestamp() - meshStart;
            IReadOnlyDictionary<string, FoliageMeshData>? foliage = null;
            if (buildFoliage)
                foliage = _foliageBuilder!(surface, regionTarget.Origin, foliageDensity);
            token.ThrowIfCancellationRequested();
            return new Ready(surface, SurfaceDrawBatches.Convert(surface, regionTarget.Origin), foliage, meshTicks);
        }, token);
        _jobs.Add(target.Coord, new Job(stamp, cancellation, task));
    }

    private SurfaceOctree Resolve(SurfaceOctree source, OctreeChunkCoord coord, long revision, MeshRegion region,
        RenderQuality quality, CancellationToken token)
        => _derived.Get(coord, revision, region, source, quality.EffectiveQuantizationLevel, token);

    private RenderQuality Quality(OctreeChunkCoord coord, MeshRegion region) => Normalize(_qualityFor(coord, region));

    /// <summary>
    /// Quality whose boundary geometry the neighbour is currently displaying. Requested quality is
    /// used only until the neighbour has published once.
    /// </summary>
    private RenderQuality SeamQuality(OctreeChunkCoord coord, MeshRegion region)
        => _published.TryGetValue(coord, out var publication)
            ? Normalize(publication.Value.Quality)
            : Quality(coord, region);

    private static RenderQuality Normalize(RenderQuality quality)
        => new(quality.EffectiveQuantizationLevel, quality.EffectiveTessellationScale);

    private static bool SameQuality(RenderQuality a, RenderQuality b)
        => a.EffectiveQuantizationLevel == b.EffectiveQuantizationLevel
           && MathF.Abs(a.EffectiveTessellationScale - b.EffectiveTessellationScale) <= 1e-4f;

    private bool NeighborQualitiesCurrent(Stamp stamp)
    {
        for (int i = 0; i < stamp.NeighborQualities.Length; i++)
        {
            // Only neighbours that were part of the build and are still resident are a quality
            // dependency. Presence churn is coalesced by the settle logic instead of cancelling
            // every in-flight build; a neighbour's LOD change is not. Corner-only neighbours do
            // not share a face or edge, so their representation cannot alter seam geometry.
            if (stamp.Neighbors[i] is null || IsCornerOnly(i))
                continue;
            var coord = Neighbor(stamp.Target.Coord, i);
            if (!_resident.TryGetValue(coord, out var chunk))
                continue;
            if (!SameQuality(SeamQuality(coord, chunk.Region), stamp.NeighborQualities[i]))
                return false;
        }
        return true;
    }

    private static bool IsCornerOnly(int neighborIndex)
    {
        var offset = NeighborOffsets[neighborIndex];
        return offset.X != 0 && offset.Y != 0 && offset.Z != 0;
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

    private bool IsCurrent(Stamp stamp, bool streamed)
    {
        if (stamp.Epoch != _epoch || streamed != (stamp.Neighbors.Length != 0)
            || !_resident.TryGetValue(stamp.Target.Coord, out var target) || target != stamp.Target)
            return false;
        // The published representation must still match the requested quality; otherwise the
        // chunk is awaiting an LOD replacement even though its source is unchanged.
        if (!SameQuality(Quality(target.Coord, target.Region), stamp.Quality))
            return false;
        if (stamp.FoliageEligible != FoliageEligible(target.Region, stamp.FoliageEligible))
            return false;
        if (stamp.SmoothNormals != _smoothNormals)
            return false;
        for (int i = 0; i < stamp.Neighbors.Length; i++)
        {
            var coord = Neighbor(target.Coord, i);
            TerrainReadChunk? neighbor = _resident.TryGetValue(coord, out var source) ? source : null;
            if (stamp.Neighbors[i] != neighbor)
                return false;
            // Shared boundary geometry depends on the neighbour's render representation when that
            // neighbour was part of the build and is still resident.
            if (neighbor is { } present && stamp.Neighbors[i] is not null && !IsCornerOnly(i)
                && !SameQuality(SeamQuality(coord, present.Region), stamp.NeighborQualities[i]))
                return false;
        }
        return true;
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
        foreach (var job in _jobs.Values)
        {
            job.Cancellation.Cancel();
            _ = job.Task.ContinueWith(completed =>
            {
                _ = completed.Exception;
                job.Cancellation.Dispose();
            }, TaskScheduler.Default);
        }
        _jobs.Clear();
        foreach (var item in _published.Values)
            item.Value.Graphics.Dispose();
        _published.Clear();
        while (_retired.TryDequeue(out var graphics))
            graphics.Dispose();
        _snapshots.Clear();
    }
}
