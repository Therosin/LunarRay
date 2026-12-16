using System.Collections.Concurrent;
using System.Numerics;
using LunarRay.Core.Materials;
using LunarRay.Core.Mesher;

using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.Core.World.Streaming;
using Raylib_cs;

namespace LunarRay.Core.Renderer;

/// <summary>Owns terrain presentation and graphics publication for one client world.</summary>
internal sealed class TerrainSurfaceRenderer : IDisposable
{
    private readonly record struct DrawItem(RaylibSurfaceBatch Batch, Vector3 Origin);
    private readonly record struct DrawBatch(DrawItem Item, Vector3 Min, Vector3 Max, int Triangles);
    private readonly record struct DrawChunk(Vector3 Origin, int Level, DrawBatch[] Batches, TerrainChunkGraphics Graphics,
        Vector3 Min, Vector3 Max, bool HasBounds);
    private readonly Dictionary<OctreeChunkCoord, DrawChunk> _scene = [];
    private readonly Dictionary<TerrainChunkGraphics, OctreeChunkCoord> _sceneCoords = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<OctreeChunkCoord, long> _appliedLightRevisions = [];
    private readonly HashSet<OctreeChunkCoord> _pendingLightRefresh = [];
    private readonly List<OctreeChunkCoord> _lightRefreshScratch = [];
    private VoxelLightEngine? _lightEngine;
    private struct TranslucentSortEntry : IComparable<TranslucentSortEntry>
    {
        public float Key;
        public DrawItem Item;
        public TranslucentSortEntry(float key, DrawItem item) { Key = key; Item = item; }
        public int CompareTo(TranslucentSortEntry other) => other.Key.CompareTo(Key);
    }
    private sealed class AtlasPage
    {
        internal readonly TerrainTextureAtlas Tiles = new();
        internal Material Material;
    }

    private sealed class RegistryFoliageContent : IFoliageContent
    {
        private readonly Dictionary<string, IReadOnlyList<FoliageScatterSpec>> _cache =
            new(StringComparer.OrdinalIgnoreCase);

        internal RegistryFoliageContent(WorldContentRegistry registry)
        {
            foreach (var cover in registry.Covers)
            {
                var list = new List<FoliageScatterSpec>();
                foreach (var entry in cover.Value.Foliage)
                    if (entry.ResolveTexture() is { Length: > 0 } texture)
                        list.Add(new FoliageScatterSpec(texture, entry.Weight, entry.MinScale, entry.MaxScale));
                _cache.Add(cover.Key, Array.AsReadOnly(list.ToArray()));
            }
        }

        internal string Fingerprint()
        {
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
            {
                writer.Write("LunarRay.FoliageContent.v2");
                writer.Write(_cache.Count);
                foreach (var cover in _cache.OrderBy(c => c.Key, StringComparer.Ordinal))
                {
                    writer.Write(cover.Key);
                    writer.Write(cover.Value.Count);
                    foreach (var entry in cover.Value)
                    {
                        writer.Write(entry.Texture);
                        writer.Write(entry.Weight);
                        writer.Write(entry.MinScale);
                        writer.Write(entry.MaxScale);
                    }
                }
            }
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream.ToArray()));
        }

        public bool TryGetScatter(string? coverId, out IReadOnlyList<FoliageScatterSpec> entries)
        {
            if (!string.IsNullOrWhiteSpace(coverId) && _cache.TryGetValue(coverId.Trim(), out entries!))
                return entries.Count > 0;
            entries = [];
            return false;
        }
    }

    private readonly TerrainRenderWork<TerrainChunkGraphics> _work;
    private readonly TerrainMaterialCache _materials;
    private readonly TerrainLightingShader _shader;
    private readonly LayeredTextureCompositor _compositor;
    private readonly int _worldSeed;
    private readonly IFoliageContent? _foliageContent;
    private RenderQuality _baseQuality = RenderQuality.Default;
    private Func<OctreeChunkCoord, MeshRegion, RenderQuality>? _qualityProvider;
    private bool _foliageEnabled;
    private float _foliageDensity = 1f;
    private float _foliageDistance;
    private bool _smoothNormals = true;
    private readonly List<(FoliageDrawMesh Mesh, Vector3 Origin)> _foliageDraw = [];
    private readonly Dictionary<int, int> _publishedByLevel = [];
    private readonly Dictionary<int, int> _requestedByLevel = [];
    private readonly Dictionary<int, int> _visibleTrianglesByLevel = [];
    private int _pendingLodReplacements;
    private readonly List<AtlasPage> _pages = [];
    private readonly Dictionary<string, (int Page, int Tile)?> _atlasSlots = new(StringComparer.Ordinal);
    private readonly bool _atlasEnabled = Environment.GetEnvironmentVariable("LUNARRAY_DISABLE_TERRAIN_ATLAS") != "1";
    private readonly Logger _logger = new("TerrainSurfaceRenderer");
    private readonly HashSet<string> _missingMaterials = new(StringComparer.Ordinal);
    private readonly List<DrawItem> _opaque = [];
    private readonly List<DrawItem> _cutout = [];
    private readonly List<DrawItem> _translucent = [];
    private readonly HashSet<OctreeChunkCoord> _drawnThisFrame = [];
    private readonly int _graphicsThread = Environment.CurrentManagedThreadId;
    private TranslucentSortEntry[] _translucentSort = [];
    private long _tintRevision = -1;
    private ConcurrentDictionary<SurfaceMaterial, SurfaceAtlasPlacement?> _placements = new();
    private int _cachedPublishedChunks;
    private int _cachedPublishedVertices;
    private int _cachedPublishedTriangles;
    private int _cachedExtractionBranches;
    private int _cachedExtractionClips;
    private long _cachedExtractionAllocations;
    private bool _atlasDirty;
    private Vector3 _cameraPosition;
    private float _elapsed;
    private long _lastDemandSignature = long.MinValue;
    private bool _demandDirty = true;
    private long _sceneRevision;
    private long _visibilitySignature = long.MinValue;
    private long _visibilitySceneRevision = long.MinValue;
    private static int s_nonWarmingMeshWorkers = EngineSettings.Default.EffectiveTerrainMeshWorkers;
    private static double s_uploadBudgetMs = EngineSettings.Default.EffectiveChunkGpuUploadBudgetMs;
    private int _nonWarmingMeshWorkers = s_nonWarmingMeshWorkers;
    private double _uploadBudgetMs = s_uploadBudgetMs;
    private long _relightNewCount;
    private long _relightReplaceCount;
    private long _relightCacheCount;
    private long _relightDirtyCount;
    private long _relightSkippedCount;
    private double _lastRelightMs;

    private static readonly OctreeChunkCoord[] LightNeighborOffsets =
    [
        new(1, 0, 0), new(-1, 0, 0),
        new(0, 1, 0), new(0, -1, 0),
        new(0, 0, 1), new(0, 0, -1),
    ];

    /// <summary>Applies the preset-scaled throughput defaults for renderers created afterwards.</summary>
    internal static void ConfigureThroughput(int meshWorkers, double uploadBudgetMs)
    {
        s_nonWarmingMeshWorkers = Math.Clamp(meshWorkers, 1, 32);
        s_uploadBudgetMs = Math.Clamp(uploadBudgetMs, 0.25, 60.0);
    }

    /// <summary>Owner-thread update for an existing renderer on a settings reload.</summary>
    internal void SetThroughputLimits(int meshWorkers, double uploadBudgetMs)
    {
        _nonWarmingMeshWorkers = Math.Clamp(meshWorkers, 1, 32);
        _uploadBudgetMs = Math.Clamp(uploadBudgetMs, 0.25, 60.0);
    }

    /// <summary>Owner-thread preparation time for scheduling/publication work only.</summary>
    internal double LastSchedulerMs { get; private set; }
    /// <summary>Owner-thread time spent walking published chunks for draw lists.</summary>
    internal double LastVisibilityMs { get; private set; }
    /// <summary>Owner-thread time spent flushing deferred atlas uploads.</summary>
    internal double LastAtlasMs { get; private set; }

    internal TerrainSurfaceRenderer(ISurfaceContent content, TerrainMaterialCache materials, TerrainLightingShader shader,
        LayeredTextureCompositor compositor, RenderQuality? baseQuality = null, int worldSeed = 183694,
        WorldContentRegistry? registry = null, TerrainRenderBudgets? budgets = null,
        IPersistentTerrainProductStore? persistentStore = null, string? contentFingerprint = null)
    {
        _materials = materials;
        _shader = shader;
        _compositor = compositor;
        _baseQuality = baseQuality ?? RenderQuality.Default;
        _worldSeed = worldSeed;
        var foliageCapture = registry is null ? null : new RegistryFoliageContent(registry);
        _foliageContent = foliageCapture;
        string? foliageContentFingerprint = foliageCapture?.Fingerprint();
        _work = new(content, Upload,
            error => _logger.LogError($"Terrain render work failed: {error.Message}"), ResolveQuality,
            BuildFoliage, ApplyFoliage, budgets, MeasureGraphics, persistentStore, contentFingerprint,
            worldSeed, foliageContentFingerprint);
        _work.PublicationChanged = OnPublication;
        _work.RequestedQualityChanged = CountRequested;
    }

    internal void SeedSnapshot(long epoch, TerrainReadChunk source, SurfaceOctree snapshot)
        => _work.SeedSnapshot(epoch, source, snapshot);

    // Keep the renderable set and its totals up to date at publication. Empty terrain counts
    // toward coverage, but has no batches to cull. Bounds are already in world coordinates.
    private void OnPublication(TerrainRenderWork<TerrainChunkGraphics>.Published chunk, int delta)
    {
        _sceneRevision++;
        int level = chunk.Quality.EffectiveQuantizationLevel;
        int count = _publishedByLevel.GetValueOrDefault(level) + delta;
        if (count == 0) _publishedByLevel.Remove(level);
        else _publishedByLevel[level] = count;
        CountRequested(chunk.Quality, _work.TryGetRequestedQuality(chunk.Coord, out var requested)
            ? requested : chunk.Quality, delta);
        _cachedPublishedChunks += delta;
        _cachedExtractionBranches += delta * chunk.Stats.VisitedBranches;
        _cachedExtractionClips += delta * chunk.Stats.ClipOperations;
        _cachedExtractionAllocations += delta * chunk.Stats.AllocatedBytes;

        var batches = chunk.Graphics.Surface.Batches;
        var origin = chunk.Region.Origin;
        var draws = delta > 0 ? new DrawBatch[batches.Count] : null;
        for (int i = 0; i < batches.Count; i++)
        {
            var batch = batches[i];
            var mesh = batch.Mesh;
            _cachedPublishedVertices += delta * mesh.VertexCount;
            _cachedPublishedTriangles += delta * mesh.TriangleCount;
            if (draws is not null)
                draws[i] = new DrawBatch(new DrawItem(batch, origin), batch.Bounds.Min + origin,
                    batch.Bounds.Max + origin, mesh.TriangleCount);
        }
        if (draws is null)
        {
            _scene.Remove(chunk.Coord);
            if (_sceneCoords.TryGetValue(chunk.Graphics, out var mapped) && mapped.Equals(chunk.Coord))
                _sceneCoords.Remove(chunk.Graphics);
            _appliedLightRevisions.Remove(chunk.Coord);
            _pendingLightRefresh.Remove(chunk.Coord);
        }
        else
        {
            var bounds = ComputeChunkBounds(draws, chunk.Graphics, origin);
            var drawChunk = new DrawChunk(origin, level, draws, chunk.Graphics,
                bounds.Min, bounds.Max, bounds.HasBounds);
            _scene.Add(chunk.Coord, drawChunk);
            _sceneCoords[chunk.Graphics] = chunk.Coord;
            if (_lightEngine is { } le && le.TryGetVolume(chunk.Coord, out var vol) && vol.IsLit)
            {
                long lightStamp = le.ComputeNeighborhoodRevisionHash(chunk.Coord);
                if (drawChunk.Graphics.MatchesAppliedLighting(le, lightStamp))
                {
                    _relightSkippedCount++;
                    _appliedLightRevisions[chunk.Coord] = vol.Revision;
                    _pendingLightRefresh.Remove(chunk.Coord);
                }
                else
                {
                    ApplyChunkLighting(chunk.Coord, drawChunk, le, vol, lightStamp);
                    if (_work.LastActivationWasCacheHit)
                        _relightCacheCount++;
                    else if (_work.LastActivationWasReplacement)
                        _relightReplaceCount++;
                    else
                        _relightNewCount++;
                }
            }
            else
            {
                _pendingLightRefresh.Add(chunk.Coord);
            }
        }
    }

    private static (Vector3 Min, Vector3 Max, bool HasBounds) ComputeChunkBounds(
        DrawBatch[] batches, TerrainChunkGraphics graphics, Vector3 origin)
    {
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        bool has = false;
        for (int i = 0; i < batches.Length; i++)
        {
            min = Vector3.Min(min, batches[i].Min);
            max = Vector3.Max(max, batches[i].Max);
            has = true;
        }
        var foliage = graphics.Foliage;
        for (int i = 0; i < foliage.Count; i++)
        {
            var mesh = foliage[i];
            min = Vector3.Min(min, mesh.Min + origin);
            max = Vector3.Max(max, mesh.Max + origin);
            has = true;
        }
        return (min, max, has);
    }

    internal void SetLightEngine(VoxelLightEngine? engine)
    {
        if (ReferenceEquals(_lightEngine, engine))
            return;
        _lightEngine = engine;
        _appliedLightRevisions.Clear();
        _pendingLightRefresh.Clear();
        if (_lightEngine is not null)
        {
            foreach (var coord in _scene.Keys)
                _pendingLightRefresh.Add(coord);
        }
    }

    internal void NotifyLightChanged(IReadOnlyList<OctreeChunkCoord> coords)
    {
        if (_lightEngine is null || coords.Count == 0)
            return;
        for (int i = 0; i < coords.Count; i++)
        {
            var coord = coords[i];
            if (_scene.ContainsKey(coord))
                _pendingLightRefresh.Add(coord);
            for (int n = 0; n < LightNeighborOffsets.Length; n++)
            {
                var nCoord = new OctreeChunkCoord(
                    coord.X + LightNeighborOffsets[n].X,
                    coord.Y + LightNeighborOffsets[n].Y,
                    coord.Z + LightNeighborOffsets[n].Z);
                if (_scene.ContainsKey(nCoord))
                    _pendingLightRefresh.Add(nCoord);
            }
        }
    }

    private void ApplyChunkLighting(
        OctreeChunkCoord coord, DrawChunk drawChunk, VoxelLightEngine le, ChunkLightVolume vol, long lightStamp)
    {
        long tStart = System.Diagnostics.Stopwatch.GetTimestamp();
        var surfaceBatches = drawChunk.Graphics.Surface.Batches;
        for (int i = 0; i < surfaceBatches.Count; i++)
            surfaceBatches[i].UpdateVoxelLighting(drawChunk.Origin, le);
        _lastRelightMs += System.Diagnostics.Stopwatch.GetElapsedTime(tStart).TotalMilliseconds;
        drawChunk.Graphics.SetAppliedLighting(le, lightStamp);
        _appliedLightRevisions[coord] = vol.Revision;
        _pendingLightRefresh.Remove(coord);
    }

    /// <summary>
    /// Re-applies vertex lighting to published chunks whose light volumes changed. Each chunk costs
    /// a full vertex resample plus two GPU buffer updates, so during gameplay the work is bounded
    /// by wall time (not just chunk count) and ordered nearest-first: far chunks catch up over the
    /// following frames instead of stalling one frame for tens of milliseconds.
    /// </summary>
    private void RefreshPendingLighting(int budget, double budgetMs)
    {
        if (_lightEngine is not { } le || _pendingLightRefresh.Count == 0 || budget <= 0)
            return;

        _lightRefreshScratch.Clear();
        foreach (var coord in _pendingLightRefresh)
            _lightRefreshScratch.Add(coord);
        if (_lightRefreshScratch.Count > 1 && double.IsFinite(budgetMs))
        {
            var camera = _cameraPosition;
            _lightRefreshScratch.Sort((a, b) => LightRefreshDistance(a, camera).CompareTo(LightRefreshDistance(b, camera)));
        }

        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        int updated = 0;
        for (int i = 0; i < _lightRefreshScratch.Count && updated < budget; i++)
        {
            if (updated > 0 && double.IsFinite(budgetMs)
                && System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds >= budgetMs)
                break;
            var coord = _lightRefreshScratch[i];
            if (!_scene.TryGetValue(coord, out var drawChunk))
            {
                _pendingLightRefresh.Remove(coord);
                continue;
            }
            // Defer relighting for chunks that are not visible this frame; they catch up
            // when they enter the view, avoiding multi-millisecond stalls while streaming.
            if (!_drawnThisFrame.Contains(coord))
                continue;
            if (!le.TryGetVolume(coord, out var vol) || !vol.IsLit)
                continue;
            long lightStamp = le.ComputeNeighborhoodRevisionHash(coord);
            if (drawChunk.Graphics.MatchesAppliedLighting(le, lightStamp))
            {
                if (!(_appliedLightRevisions.TryGetValue(coord, out long rev) && rev == vol.Revision))
                    _relightSkippedCount++;
                _appliedLightRevisions[coord] = vol.Revision;
                _pendingLightRefresh.Remove(coord);
                continue;
            }
            ApplyChunkLighting(coord, drawChunk, le, vol, lightStamp);
            _relightDirtyCount++;
            updated++;
        }
    }

    private float LightRefreshDistance(OctreeChunkCoord coord, Vector3 camera)
        => _scene.TryGetValue(coord, out var chunk) ? Vector3.DistanceSquared(chunk.Origin, camera) : float.MaxValue;

    private void CountRequested(RenderQuality displayed, RenderQuality requested, int delta)
    {
        int level = requested.EffectiveQuantizationLevel;
        int count = _requestedByLevel.GetValueOrDefault(level) + delta;
        if (count == 0) _requestedByLevel.Remove(level);
        else _requestedByLevel[level] = count;
        if (!SameQuality(displayed, requested))
            _pendingLodReplacements += delta;
    }

    /// <summary>Applies a settings reload to the bounded render-product budgets.</summary>
    internal void SetBudgets(TerrainRenderBudgets budgets) => _work.SetBudgets(budgets);

    /// <summary>Owner-thread foliage policy for future jobs and drawing.</summary>
    internal void SetFoliageOptions(bool enabled, float density, float maxDistance)
    {
        _foliageEnabled = enabled;
        _foliageDensity = MathF.Max(0f, density);
        _foliageDistance = MathF.Max(0f, maxDistance);
        _demandDirty = true;
    }

    internal void SetSmoothNormals(bool smoothNormals)
    {
        if (_smoothNormals == smoothNormals)
            return;
        _smoothNormals = smoothNormals;
        _demandDirty = true;
    }

    /// <summary>Updates the baseline quality for future jobs; in-flight jobs keep their capture.</summary>
    internal void SetBaseRenderQuality(RenderQuality quality)
    {
        if (SameQuality(_baseQuality, quality))
            return;
        _baseQuality = quality;
        _demandDirty = true;
    }

    /// <summary>Installs the per-chunk LOD policy. Null restores the baseline quality.</summary>
    internal void SetQualityProvider(Func<OctreeChunkCoord, MeshRegion, RenderQuality>? provider)
    {
        _qualityProvider = provider;
        _demandDirty = true;
    }

    private RenderQuality ResolveQuality(OctreeChunkCoord coord, MeshRegion region)
        => _qualityProvider?.Invoke(coord, region) ?? _baseQuality;

    private static bool SameQuality(RenderQuality a, RenderQuality b)
        => a.EffectiveQuantizationLevel == b.EffectiveQuantizationLevel
           && MathF.Abs(a.EffectiveTessellationScale - b.EffectiveTessellationScale) <= 1e-4f;

    internal int AtlasTileCount => _pages.Sum(page => page.Tiles.TileCount);
    internal long ShadowRevision => _work.PublicationRevision;

    private long _cachedShadowPublicationRevision = long.MinValue;
    private long _cachedTerrainShadowToken;
    internal long ComputeTerrainShadowToken(ShadowMapRenderer shadow)
    {
        long revision = _work.PublicationRevision;
        if (revision == _cachedShadowPublicationRevision)
            return _cachedTerrainShadowToken;
        _cachedShadowPublicationRevision = revision;
        long hash = 0;
        foreach (var chunk in _work.Drawables)
        {
            var min = chunk.Region.Origin;
            var max = min + new Vector3(chunk.Region.Size);
            if (!shadow.IntersectsLightVolume(min, max)) continue;
            long coordHash = (long)chunk.Coord.X * 73856093L ^ (long)chunk.Coord.Y * 19349663L ^ (long)chunk.Coord.Z * 83492791L;
            hash ^= (long)((ulong)(coordHash ^ chunk.Sequence) * 0x9E3779B97F4A7C15UL);
        }
        _cachedTerrainShadowToken = hash;
        return hash;
    }
    internal int PendingBuilds => _work.PendingCount;
    internal int UploadedThisFrame => _work.UploadCount;
    internal long CancelledBuilds => _work.CancelledBuilds;
    internal long TotalMeshAllocBytes => _work.TotalMeshAllocBytes;
    internal long TotalFoliageAllocBytes => _work.TotalFoliageAllocBytes;
    internal bool IsPublished(LunarRay.Core.World.Streaming.OctreeChunkCoord coord) => _work.IsPublished(coord);
    internal bool IsPublishedFresh(LunarRay.Core.World.Streaming.OctreeChunkCoord coord) => _work.IsPublishedFresh(coord);
    internal int PublishedChunks => _cachedPublishedChunks;
    internal bool IsNeighborhoodPublished(LunarRay.Core.World.Streaming.OctreeChunkCoord center) =>
        _work.IsNeighborhoodPublished(center);
    internal int VisibleChunks { get; private set; }
    internal int VisibleTriangles { get; private set; }
    internal int DrawCalls { get; private set; }
    internal int PublishedVertices => _cachedPublishedVertices;
    internal int PublishedTriangles => _cachedPublishedTriangles;
    internal int ExtractionBranches => _cachedExtractionBranches;
    internal int ExtractionClips => _cachedExtractionClips;
    internal long ExtractionAllocations => _cachedExtractionAllocations;

    internal bool IsDemanded(OctreeChunkCoord coord) => _work.IsDemanded(coord);
    internal bool HasPendingBuild(OctreeChunkCoord coord) => _work.HasPendingBuild(coord);
    internal bool HasSnapshot(OctreeChunkCoord coord) => _work.HasSnapshot(coord);
    internal bool TryGetPublishedStats(OctreeChunkCoord coord, out SurfaceBuildStats stats)
        => _work.TryGetPublishedStats(coord, out stats);
    internal bool TryGetRequestedQuality(OctreeChunkCoord coord, out RenderQuality quality)
        => _work.TryGetRequestedQuality(coord, out quality);

    /// <summary>Owner-thread GPU upload cost of the last preparation (milliseconds).</summary>
    internal double LastUploadMs => _work.LastUploadMs;
    /// <summary>Owner-thread vertex relight cost of the last preparation (milliseconds).</summary>
    internal double LastRelightMs => _lastRelightMs;
    internal double LastWorkDemandMs => _work.LastDemandMs;
    internal double LastWorkDisposalMs => _work.LastDisposalMs;
    internal int LastWorkSelectionCount => _work.LastSelectionCount;
    /// <summary>Owner-thread GPU disposal cost of the last preparation (milliseconds).</summary>
    internal double LastDisposalMs => _work.LastDisposalMs;
    internal bool WasDrawn(OctreeChunkCoord coord) => _drawnThisFrame.Contains(coord);

    /// <summary>Compact LOD/pipeline metrics for the debug HUD.</summary>
    internal string DescribeLod()
    {
        string published = FormatLevels(_publishedByLevel, triangles: false);
        string requested = FormatLevels(_requestedByLevel, triangles: false);
        string visible = FormatLevels(_visibleTrianglesByLevel, triangles: true);
        var cache = _work.DerivedCache;
        return $"req {requested} | pub {published} | pend {_pendingLodReplacements}"
            + $" | cache {cache.Hits}/{cache.Misses} q{cache.BypassCount} n{cache.Count}"
            + $" | rebuild {_work.ScheduledBuilds} q{_work.QualityRebuilds}/s{_work.SettleRebuilds}(a{_work.SettleArrivals})/d{_work.DepartureRebuilds}(ev{_work.DepartureEvicted}/dm{_work.DepartureDemandOnly}) pubN/R {_work.NewPublications}/{_work.ReplacementPublications}(c{_work.CacheReactivations})"
            + $" | quant {cache.LastQuantizationMs:0.00}ms {cache.LastQuantizationAllocatedBytes / 1024}KB"
            + $" | mesh {_work.LastBuildMs:0.0}/{_work.AverageBuildMs:0.0}ms"
            + $" | vis {visible}";
    }

    /// <summary>Owner-thread cost attribution for the debug HUD, in milliseconds.</summary>
    internal string DescribePipeline()
        => $"prep {LastSchedulerMs:0.00} lod {_work.LastDemandMs:0.00} vis {LastVisibilityMs:0.00}"
         + $" selected {_work.LastSelectionCount} atlas {LastAtlasMs:0.00}"
         + $" | up {_work.LastUploadMs:0.00} rel {_work.LastDisposalMs:0.00}"
         + $" | relight N{_relightNewCount}/R{_relightReplaceCount}/C{_relightCacheCount}/D{_relightDirtyCount} skip {_relightSkippedCount} {_lastRelightMs:0.00}ms";

    /// <summary>Cache/product counters for the debug HUD.</summary>
    internal string DescribeCache()
    {
        var quant = _work.DerivedCache;
        string mb(long bytes) => $"{bytes / 1048576.0:0.0}MB";
        return $"rep {_work.CachedRepresentations} hit {_work.CacheHits} miss {_work.CacheMisses}"
            + $" ev {_work.CacheEvictions} inv {_work.RevisionInvalidations}"
            + $" | cpu {mb(_work.RetainedCpuBytes)} gpu {mb(_work.RetainedGpuBytes)}"
            + $" (act {mb(_work.ActiveGpuBytes)} cache {mb(_work.CachedGpuBytes)} rel {mb(_work.PendingDisposalGpuBytes)})"
            + $" | quant {quant.Quantizations} {mb(quant.RetainedBytes)}"
            + $" | snap {_work.SnapshotCount}"
            + $" | fol {_work.FoliageBuilds} skip {_work.FoliageSkips}";
    }

    /// <summary>Per-build attribution; empty unless mesh diagnostics are compiled in and enabled.</summary>
    internal string DescribeBuild() => _work.DescribeBuild();

    private static string FormatLevels(Dictionary<int, int> map, bool triangles)
    {
        if (map.Count == 0)
            return "-";
        var keys = new List<int>(map.Keys);
        keys.Sort();
        var parts = new string[keys.Count];
        for (int i = 0; i < keys.Count; i++)
        {
            int value = map[keys[i]];
            parts[i] = $"Q{keys[i]}:{(triangles ? FormatCount(value) : value.ToString())}";
        }
        return string.Join(" ", parts);
    }

    private static string FormatCount(int value) => value >= 1_000_000
        ? $"{value / 1_000_000.0:0.0}M"
        : value >= 1_000 ? $"{value / 1_000.0:0.0}k" : value.ToString();

    internal Func<OctreeChunkCoord, bool>? WaitForNeighbor { set => _work.WaitForNeighbor = value; }
    internal int NeighborWaitTicks { set => _work.NeighborWaitTicks = value; }

    internal void Prepare(long epoch, TerrainObservation observation, Vector3 cameraPosition,
        ViewFrustum? frustum, float distance, int workers, int uploadBudget, int releaseBudget, bool streamed,
        Func<TerrainReadChunk, bool> surfaceBand, long demandSignature,
        OctreeChunkCoord focus, int loadRadius, int unloadHysteresis, bool warming)
    {
        long tStart = System.Diagnostics.Stopwatch.GetTimestamp();
        _lastRelightMs = 0;
        _cameraPosition = cameraPosition;
        _work.SetFoliagePolicy(_foliageEnabled && _foliageDistance > 0f, _foliageDensity,
            cameraPosition, _foliageDistance);
        _work.SetSmoothNormals(_smoothNormals);
        if (_tintRevision != _materials.VertexColorRevision)
        {
            _tintRevision = _materials.VertexColorRevision;
            _placements = new();
            var placements = _placements;
            _work.StageUpload = _atlasEnabled ? batches => StageAtlas(batches, placements) : null;
        }
        // Demand/rank/LOD selection only needs to change with residency, camera motion, significant
        // rotation or a policy change; visibility, drawing and completions stay per-frame.
        bool demandRefresh = _demandDirty || demandSignature != _lastDemandSignature;
        _demandDirty = false;
        _lastDemandSignature = demandSignature;
        int effectiveWorkers = warming ? workers : (workers > 0 ? workers : _nonWarmingMeshWorkers);
        _work.Tick(epoch, observation.Chunks, Score, effectiveWorkers, uploadBudget, releaseBudget, streamed, Retain,
            demandRefreshRequested: demandRefresh, departures: observation.Departures,
            uploadBudgetMs: warming ? double.PositiveInfinity : _uploadBudgetMs);
        RefreshPendingLighting(2, warming ? double.PositiveInfinity : 0.5);
        LastSchedulerMs = System.Diagnostics.Stopwatch.GetElapsedTime(tStart).TotalMilliseconds;

        long tAtlas = System.Diagnostics.Stopwatch.GetTimestamp();
        FlushAtlas();
        LastAtlasMs = System.Diagnostics.Stopwatch.GetElapsedTime(tAtlas).TotalMilliseconds;

        long tVisibility = System.Diagnostics.Stopwatch.GetTimestamp();
        DrawCalls = 0;
        long visibilitySignature = ComputeVisibilitySignature(
            cameraPosition, demandSignature, streamed, frustum, _foliageEnabled, _foliageDistance);
        if (visibilitySignature != _visibilitySignature || _sceneRevision != _visibilitySceneRevision)
        {
            _visibilitySignature = visibilitySignature;
            _visibilitySceneRevision = _sceneRevision;
            _drawnThisFrame.Clear();
            _opaque.Clear();
            _cutout.Clear();
            _translucent.Clear();
            _foliageDraw.Clear();
            VisibleChunks = VisibleTriangles = 0;
            _visibleTrianglesByLevel.Clear();
            foreach (var (coord, chunk) in _scene)
            {
                // Combined terrain+foliage AABB: reject the whole chunk before touching its batches.
                if (frustum is { } chunkView && chunk.HasBounds && !chunkView.IntersectsAabb(chunk.Min, chunk.Max))
                    continue;
                int level = chunk.Level;
                bool anyVisible = false;
                bool terrainVisible = false;
                var origin = chunk.Origin;
                foreach (var batch in chunk.Batches)
                {
                    if (frustum is { } batchView && !batchView.IntersectsAabb(batch.Min, batch.Max))
                        continue;
                    var item = batch.Item;
                    (item.Batch.Material.Opacity switch
                    {
                        SurfaceOpacity.Opaque => _opaque,
                        SurfaceOpacity.Cutout => _cutout,
                        _ => _translucent,
                    }).Add(item);
                    VisibleTriangles += batch.Triangles;
                    _visibleTrianglesByLevel[level] = _visibleTrianglesByLevel.GetValueOrDefault(level) + batch.Triangles;
                    anyVisible = true;
                    terrainVisible = true;
                }
                // Foliage belongs to the chunk's terrain surface: when every terrain batch is
                // culled, skip the per-mesh foliage tests as well.
                bool skipFoliage = chunk.Batches.Length > 0 && !terrainVisible;
                if (_foliageEnabled && _foliageDistance > 0f && !skipFoliage)
                {
                    var meshes = chunk.Graphics.Foliage;
                    for (int i = 0; i < meshes.Count; i++)
                    {
                        var foliage = meshes[i];
                        var min = foliage.Min + origin;
                        var max = foliage.Max + origin;
                        if (frustum is { } foliageView && !foliageView.IntersectsAabb(min, max))
                            continue;
                        float squared = Vector3.DistanceSquared(cameraPosition, Vector3.Clamp(cameraPosition, min, max));
                        if (squared > _foliageDistance * _foliageDistance)
                            continue;
                        _foliageDraw.Add((foliage, origin));
                        VisibleTriangles += foliage.TriangleCount;
                        _visibleTrianglesByLevel[level] =
                            _visibleTrianglesByLevel.GetValueOrDefault(level) + foliage.TriangleCount;
                        anyVisible = true;
                    }
                }
                if (anyVisible)
                {
                    VisibleChunks++;
                    _drawnThisFrame.Add(coord);
                }
            }
            int translucentCount = _translucent.Count;
            if (translucentCount > 1)
            {
                if (_translucentSort.Length < translucentCount)
                    _translucentSort = new TranslucentSortEntry[Math.Max(translucentCount, _translucentSort.Length == 0 ? 16 : _translucentSort.Length * 2)];
                for (int i = 0; i < translucentCount; i++)
                    _translucentSort[i] = new TranslucentSortEntry(DistanceSquared(_translucent[i]), _translucent[i]);
                Array.Sort(_translucentSort, 0, translucentCount);
                _translucent.Clear();
                for (int i = 0; i < translucentCount; i++)
                    _translucent.Add(_translucentSort[i].Item);
            }
        }
        LastVisibilityMs = System.Diagnostics.Stopwatch.GetElapsedTime(tVisibility).TotalMilliseconds;

        float? Score(TerrainReadChunk chunk)
        {
            if (!streamed)
                return 0;
            var min = chunk.Region.Origin;
            var max = min + new Vector3(chunk.Region.Size);
            float squared = Vector3.DistanceSquared(cameraPosition, Vector3.Clamp(cameraPosition, min, max));
            // Demand membership is orientation-independent within the load ring so rotating the
            // camera never flips retention-ring chunks out of _demand and triggers neighbour rebuilds.
            long dx = (long)chunk.Coord.X - focus.X;
            long dz = (long)chunk.Coord.Z - focus.Z;
            long horizontalLimit = ((long)loadRadius * loadRadius) + 1;
            // Presentation stays inside the configured render ring. Residency extends one chunk
            // farther to supply boundary content without silently extending visible distance.
            if (Math.Abs(dx) > loadRadius || Math.Abs(dz) > loadRadius
                || ((dx * dx) + (dz * dz)) > horizontalLimit)
                return null;
            bool visible = frustum is not { } view || view.IntersectsAabb(min, max);
            if (!visible)
                return (distance * distance * 3) + squared;
            if (squared <= chunk.Region.Size * chunk.Region.Size)
                return squared;
            // Interleave near and mid-distance surface columns before spending work on
            // buried or empty vertical neighbors. Near-player chunks remain urgent.
            if (surfaceBand(chunk))
                return (chunk.Region.Size * chunk.Region.Size) + (squared * 0.25f);
            return (distance * distance) + squared;
        }

        bool Retain(TerrainReadChunk chunk)
        {
            var min = chunk.Region.Origin;
            var max = min + new Vector3(chunk.Region.Size);
            // A retained world is still useful on a turn back. Keep its published seam stable
            // through the unload hysteresis instead of tearing down the trailing edge each turn.
            float horizon = distance + ((1 + unloadHysteresis) * chunk.Region.Size);
            return !streamed || Vector3.DistanceSquared(cameraPosition, Vector3.Clamp(cameraPosition, min, max)) <= horizon * horizon;
        }
    }

    private static long ComputeVisibilitySignature(Vector3 cameraPosition, long demandSignature,
        bool streamed, ViewFrustum? frustum, bool foliageEnabled, float foliageDistance)
    {
        var hash = new HashCode();
        hash.Add(cameraPosition.X);
        hash.Add(cameraPosition.Y);
        hash.Add(cameraPosition.Z);
        hash.Add(demandSignature);
        hash.Add(streamed);
        hash.Add(frustum.HasValue);
        if (frustum is { } view)
            hash.Add(view.GetHashCode());
        hash.Add(foliageEnabled);
        hash.Add(foliageDistance);
        return hash.ToHashCode();
    }

    private float DistanceSquared(DrawItem item) => Vector3.DistanceSquared(_cameraPosition,
        item.Origin + ((item.Batch.Bounds.Min + item.Batch.Bounds.Max) * 0.5f));

    internal void SetTime(float elapsed) => _elapsed = elapsed;

    // Workers only see immutable placements that were resolved on the graphics thread. A new
    // material takes the normal discovery path once. No Raylib or live registry calls here.
    private Func<TerrainChunkGraphics>? StageAtlas(IReadOnlyList<SurfaceDrawBatch> batches,
        ConcurrentDictionary<SurfaceMaterial, SurfaceAtlasPlacement?> placements)
    {
        if (batches.Count == 0 || placements.IsEmpty)
            return null;
        bool missing = false;
        var packed = SurfaceDrawBatches.PackAtlas(batches, material =>
        {
            if (placements.TryGetValue(material, out var placement))
                return placement;
            missing = true;
            return null;
        });
        if (missing)
            return null;
        // This closure only runs after the owner has revalidated the job's exact dependencies.
        return () => ReferenceEquals(_placements, placements) && _materials.EnableLightingShader && _shader.TryInitialize()
            ? UploadBatches(packed) : UploadTerrain(batches);
    }

    private TerrainChunkGraphics Upload(SurfaceMesh surface, IReadOnlyList<SurfaceDrawBatch> batches,
        IReadOnlyDictionary<string, FoliageMeshData>? foliage) => UploadTerrain(batches);

    private TerrainChunkGraphics UploadTerrain(IReadOnlyList<SurfaceDrawBatch> batches)
    {
        if (_atlasEnabled && _materials.EnableLightingShader && _shader.TryInitialize())
        {
            batches = SurfaceDrawBatches.PackAtlas(batches, material => _placements.GetOrAdd(material, ResolvePlacement));
            _atlasDirty = true;
        }
        return UploadBatches(batches);
    }

    private TerrainChunkGraphics UploadBatches(IReadOnlyList<SurfaceDrawBatch> batches)
        => new(SurfaceUpload<RaylibSurfaceBatch>.Create(batches,
            batch => RaylibSurfaceBatch.Upload(batch, _graphicsThread)), Array.Empty<FoliageDrawMesh>());

    private IReadOnlyDictionary<string, FoliageMeshData>? BuildFoliage(IReadOnlyList<FoliageRegion> regions,
        Vector3 origin, float density)
    {
        if (_foliageContent is null || regions.Count == 0 || density <= 0.01f)
            return null;
        return ChunkFoliageBuilder.BuildFromRegions(regions, _foliageContent, _worldSeed, origin, density);
    }

    /// <summary>
    /// Composes foliage onto the representation it was built from. Foliage never replaces terrain
    /// geometry, so this updates only the foliage meshes of the existing published product.
    /// </summary>
    private bool ApplyFoliage(TerrainChunkGraphics graphics, IReadOnlyDictionary<string, FoliageMeshData> data)
    {
        var meshes = new List<FoliageDrawMesh>(data.Count);
        try
        {
            foreach (var (texture, meshData) in data)
            {
                if (FoliageDrawMesh.Create(texture, meshData, _materials) is { } mesh)
                    meshes.Add(mesh);
            }
        }
        catch
        {
            foreach (var mesh in meshes)
                mesh.Dispose();
            throw;
        }
        // A successful scatter with no geometry is still a completed density bucket; adopting the
        // empty set also drops foliage left over from the previous density. Only a non-empty request
        // that produced nothing is a material-creation failure and stays on the retry path.
        if (data.Count > 0 && meshes.Count == 0)
            return false;
        graphics.AdoptFoliage(meshes);
        if (_sceneCoords.TryGetValue(graphics, out var coord)
            && _scene.TryGetValue(coord, out var sceneChunk)
            && ReferenceEquals(sceneChunk.Graphics, graphics))
        {
            var bounds = ComputeChunkBounds(sceneChunk.Batches, graphics, sceneChunk.Origin);
            _scene[coord] = sceneChunk with { Min = bounds.Min, Max = bounds.Max, HasBounds = bounds.HasBounds };
            _sceneRevision++;
        }
        return true;
    }

    /// <summary>
    /// Byte accounting for the product cache. Uploaded Raylib meshes are the retained GPU footprint;
    /// the retained CPU footprint is bookkeeping plus the foliage region used to refresh foliage.
    /// </summary>
    private static (long Cpu, long Gpu) MeasureGraphics(TerrainChunkGraphics graphics)
    {
        long cpu = 0;
        // GPU buffers mirror the uploaded attributes: 36 B per vertex for position/normal/UV/colour
        // plus 2 B per index, and atlas batches also upload the 16 B tangent attribute.
        long gpu = 0;
        foreach (var batch in graphics.Surface.Batches)
        {
            bool atlas = batch.AtlasPage >= 0;
            cpu += TerrainRenderWork<TerrainChunkGraphics>.MeasureMeshBuffers(
                batch.Mesh.VertexCount, batch.Mesh.TriangleCount, atlas);
            gpu += ((long)batch.Mesh.VertexCount * (atlas ? 52 : 36))
                + ((long)batch.Mesh.TriangleCount * 6);
        }
        long foliageTriangles = 0;
        foreach (var foliage in graphics.Foliage)
            foliageTriangles += foliage.TriangleCount;
        gpu += foliageTriangles * ((FoliageTriangleVertices * 36) + 6);
        // Retained native mesh buffers (positions, normals, UVs, colours, indices) stay allocated
        // until UnloadMesh, so charge them against the CPU cache instead of a constant.
        cpu += graphics.Foliage.Count * 192L;
        // Even a representation with no geometry retains an Entry, stamp/dependency arrays and
        // cache/LRU nodes, and empty chunks are numerous across a large streaming radius. Charge a
        // fixed bookkeeping cost so the byte budgets can evict them; the per-chunk cap alone does
        // not bound distinct coordinates.
        cpu += RepresentationBookkeepingBytes;
        return (cpu, gpu);
    }

    private const long RepresentationBookkeepingBytes = 512;

    private const int FoliageTriangleVertices = 3;

    private void FlushAtlas()
    {
        if (!_atlasDirty)
            return;
        _atlasDirty = false;
        foreach (var page in _pages)
            page.Tiles.FlushToGpu(_materials.GenerateMipmaps, _materials.TextureFilterMode);
        if (!Raylib.IsWindowReady())
            return;
        foreach (var page in _pages)
            if (page.Tiles.TileCount > 0 && !page.Tiles.IsReady)
                throw new InvalidOperationException("Terrain atlas upload did not produce a texture.");
    }

    private SurfaceAtlasPlacement? ResolvePlacement(SurfaceMaterial descriptor)
    {
        var key = LayeredMaterialKey.Compose(descriptor);
        if (!_atlasSlots.TryGetValue(key, out var slot))
        {
            int pageIndex = _pages.FindIndex(page => page.Tiles.TileCount < TerrainTextureAtlas.MaxTiles);
            if (pageIndex < 0 && _pages.Count < 4)
            {
                pageIndex = _pages.Count;
                _pages.Add(new AtlasPage());
            }
            if (pageIndex >= 0 && _pages[pageIndex].Tiles.TryGetOrAddTile(key, _compositor, _materials.ContentRegistry, out int tile))
                slot = (pageIndex, tile);
            _atlasSlots.Add(key, slot);
        }
        return slot is { } found ? new SurfaceAtlasPlacement(found.Page, found.Tile,
            _materials.ResolveAtlasVertexTint(key, (VoxelOpacity)descriptor.Opacity)) : null;
    }

    private unsafe Material AtlasMaterial(AtlasPage page)
    {
        if (page.Material.Maps is null)
        {
            page.Material = Raylib.LoadMaterialDefault();
            page.Material.Shader = _shader.Shader;
        }
        Raylib.SetMaterialTexture(ref page.Material, MaterialMapIndex.Albedo, page.Tiles.Texture);
        return page.Material;
    }

    private struct DrawState
    {
        public int AtlasPage;
        public int MaterialPage;
        public int Fluid;
        public bool OriginValid;
        public Vector3 Origin;
        public Matrix4x4 Transform;
        public Material AtlasMaterial;

        public static DrawState Create() => new() { AtlasPage = -1, MaterialPage = -1, Fluid = -1 };
    }

    private static Matrix4x4 TransformFor(ref DrawState state, Vector3 origin)
    {
        if (state.OriginValid && state.Origin == origin)
            return state.Transform;
        state.Origin = origin;
        state.OriginValid = true;
        state.Transform = RaylibSurfaceBatch.Translate(origin);
        return state.Transform;
    }

    internal void DrawOpaque()
    {
        try
        {
            _shader.SetVoxelLightMode(true);
            _shader.SetAlphaCutoff(0);
            var state = DrawState.Create();
            foreach (var item in _opaque)
                Draw(item, ref state);
            _shader.SetAlphaCutoff(0.45f);
            foreach (var item in _cutout)
                Draw(item, ref state);
            _shader.SetVoxelLightMode(false);
            if (_foliageDraw.Count > 0)
            {
                Rlgl.DisableBackfaceCulling();
                try
                {
                    foreach (var (foliage, origin) in _foliageDraw)
                    {
                        var transform = RaylibSurfaceBatch.Translate(origin);
                        foreach (var mesh in foliage.Meshes)
                        {
                            Raylib.DrawMesh(mesh, foliage.Material, transform);
                            DrawCalls++;
                        }
                    }
                }
                finally
                {
                    Rlgl.EnableBackfaceCulling();
                }
            }
        }
        finally
        {
            _shader.SetVoxelLightMode(false);
            _shader.SetAlphaCutoff(0);
            _shader.ClearSurfaceMaps();
        }
    }

    internal void DrawTranslucent(bool showWater = true)
    {
        if (_translucent.Count == 0)
            return;
        Rlgl.DisableDepthMask();
        try
        {
            _shader.SetVoxelLightMode(true);
            _shader.SetAlphaCutoff(0.02f);
            var state = DrawState.Create();
            foreach (var item in _translucent)
            {
                if (!showWater && IsWaterBatch(item.Batch))
                    continue;
                Draw(item, ref state);
            }
        }
        finally
        {
            _shader.SetVoxelLightMode(false);
            _shader.SetAlphaCutoff(0);
            _shader.SetFluidPass(false, _elapsed);
            _shader.ClearSurfaceMaps();
            Rlgl.EnableDepthMask();
        }
    }

    /// <summary>
    /// True when a translucent batch is the water block. <c>ShowWater</c> hides water that is already
    /// resident or persisted; other translucent fluids such as lava stay visible.
    /// </summary>
    private bool IsWaterBatch(RaylibSurfaceBatch batch)
    {
        if (batch.Material.Opacity != SurfaceOpacity.Translucent)
            return false;
        string? id = batch.Material.BaseId;
        if (string.Equals(id, "water", StringComparison.OrdinalIgnoreCase))
            return true;
        // Registry aliases that resolve to the canonical water block.
        return _materials.ContentRegistry is { } registry
               && registry.TryGetBlock(id, out var block)
               && block.IsFluid
               && string.Equals(block.Id, "water", StringComparison.OrdinalIgnoreCase);
    }

    private unsafe void Draw(DrawItem item, ref DrawState state)
    {
        var transform = TransformFor(ref state, item.Origin);
        if (item.Batch.AtlasPage >= 0)
        {
            int pageIndex = item.Batch.AtlasPage;
            var page = _pages[pageIndex];
            if (state.Fluid != 0)
            {
                _shader.SetFluidPass(false, _elapsed);
                state.Fluid = 0;
            }
            if (state.AtlasPage != pageIndex)
            {
                _shader.SetAtlasChannels(page.Tiles.NormalTexture, page.Tiles.SpecularTexture, page.Tiles.EmissiveTexture);
                state.AtlasPage = pageIndex;
            }
            if (state.MaterialPage != pageIndex)
            {
                state.AtlasMaterial = AtlasMaterial(page);
                state.MaterialPage = pageIndex;
            }
            Raylib.DrawMesh(item.Batch.Mesh, state.AtlasMaterial, transform);
            DrawCalls++;
            return;
        }
        var descriptor = item.Batch.Material;
        string key = item.Batch.MaterialKey ?? LayeredMaterialKey.Compose(descriptor);
        var material = _materials.GetOrCreateMaterial(key);
        bool textured = _materials.IsTexturedMaterial(key);
        if (!textured && _missingMaterials.Add(key))
            _logger.LogWarning($"Texture not available for terrain material '{key}'. Using its fallback color.");
        var tint = _materials.ResolveAtlasVertexTint(key, (VoxelOpacity)descriptor.Opacity);
        if (!textured)
            tint = _materials.ResolveMaterialVertexColor(key, (VoxelOpacity)descriptor.Opacity);
        bool fluid = descriptor.Opacity == SurfaceOpacity.Translucent
            && _materials.ContentRegistry?.TryGetBlock(descriptor.BaseId, out var block) == true && block.IsFluid;
        int fluidFlag = fluid ? 1 : 0;
        if (state.Fluid != fluidFlag)
        {
            _shader.SetFluidPass(fluid, _elapsed);
            state.Fluid = fluidFlag;
        }
        MaterialChannelBinder.Bind(ref material);
        state.AtlasPage = -1;
        var albedo = &material.Maps[(int)MaterialMapIndex.Albedo];
        Color prior = albedo->Color;
        albedo->Color = tint;
        try { Raylib.DrawMesh(item.Batch.Mesh, material, transform); }
        finally { albedo->Color = prior; }
        DrawCalls++;
    }

    internal unsafe int DrawShadows(ShadowMapRenderer shadowMap)
    {
        int count = 0;
        try
        {
            foreach (var chunk in _scene.Values)
            {
                var transform = RaylibSurfaceBatch.Translate(chunk.Origin);
                foreach (var draw in chunk.Batches)
                {
                    var batch = draw.Item.Batch;
                    if (batch.Material.Opacity == SurfaceOpacity.Translucent
                        || !shadowMap.IntersectsShadowFrustum(draw.Min, draw.Max))
                        continue;
                    var material = shadowMap.OpaqueDepthMaterial;
                    bool cutout = batch.Material.Opacity == SurfaceOpacity.Cutout;
                    if (cutout)
                    {
                        if (batch.AtlasPage >= 0)
                            material = shadowMap.PrepareCutoutDepthMaterial(_pages[batch.AtlasPage].Tiles.Texture);
                        else
                        {
                            string key = batch.MaterialKey ?? LayeredMaterialKey.Compose(batch.Material);
                            var colorMaterial = _materials.GetOrCreateMaterial(key);
                            if (_materials.IsTexturedMaterial(key))
                                material = shadowMap.PrepareCutoutDepthMaterial(colorMaterial.Maps[(int)MaterialMapIndex.Albedo].Texture);
                        }
                    }
                    shadowMap.SetAlphaCutoff(cutout ? 0.45f : 0);
                    Raylib.DrawMesh(batch.Mesh, material, transform);
                    count++;
                }
            }
        }
        finally { shadowMap.SetAlphaCutoff(0); }
        return count;
    }

    public unsafe void Dispose()
    {
        _work.Dispose();
        foreach (var page in _pages)
        {
            // Texture and shader ownership stay with the page and shared lighting shader.
            if (page.Material.Maps is not null)
                Raylib.MemFree(page.Material.Maps);
            page.Tiles.Dispose();
        }
        _pages.Clear();
        _atlasSlots.Clear();
    }
}
