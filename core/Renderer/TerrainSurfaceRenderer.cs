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
    private long _cachedStatsEpoch = long.MinValue;
    private long _cachedStatsRevision = long.MinValue;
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

    /// <summary>Owner-thread preparation time for scheduling/publication work only.</summary>
    internal double LastSchedulerMs { get; private set; }
    /// <summary>Owner-thread time spent walking published chunks for draw lists.</summary>
    internal double LastVisibilityMs { get; private set; }
    /// <summary>Owner-thread time spent rebuilding cached published stats.</summary>
    internal double LastStatsMs { get; private set; }
    /// <summary>Owner-thread time spent flushing deferred atlas uploads.</summary>
    internal double LastAtlasMs { get; private set; }

    internal TerrainSurfaceRenderer(ISurfaceContent content, TerrainMaterialCache materials, TerrainLightingShader shader,
        LayeredTextureCompositor compositor, RenderQuality? baseQuality = null, int worldSeed = 1337,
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

    internal long ComputeTerrainShadowToken(ShadowMapRenderer shadow)
    {
        long hash = 0;
        foreach (var chunk in _work.Drawables)
        {
            var min = chunk.Region.Origin;
            var max = min + new Vector3(chunk.Region.Size);
            if (!shadow.IntersectsLightVolume(min, max)) continue;
            long coordHash = (long)chunk.Coord.X * 73856093L ^ (long)chunk.Coord.Y * 19349663L ^ (long)chunk.Coord.Z * 83492791L;
            hash ^= (long)((ulong)(coordHash ^ chunk.Sequence) * 0x9E3779B97F4A7C15UL);
        }
        return hash;
    }
    internal int PendingBuilds => _work.PendingCount;
    internal int UploadedThisFrame => _work.UploadCount;
    internal long CancelledBuilds => _work.CancelledBuilds;
    internal bool IsPublished(LunarRay.Core.World.Streaming.OctreeChunkCoord coord) => _work.IsPublished(coord);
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
            + $" | rebuild {_work.ScheduledBuilds} q{_work.QualityRebuilds}/s{_work.SettleRebuilds}/d{_work.DepartureRebuilds}"
            + $" | quant {cache.LastQuantizationMs:0.00}ms {cache.LastQuantizationAllocatedBytes / 1024}KB"
            + $" | mesh {_work.LastBuildMs:0.0}/{_work.AverageBuildMs:0.0}ms"
            + $" | vis {visible}";
    }

    /// <summary>Owner-thread cost attribution for the debug HUD, in milliseconds.</summary>
    internal string DescribePipeline()
        => $"prep {LastSchedulerMs:0.00} lod {_work.LastDemandMs:0.00} vis {LastVisibilityMs:0.00}"
         + $" stats {LastStatsMs:0.00} atlas {LastAtlasMs:0.00}"
         + $" | up {_work.LastUploadMs:0.00} rel {_work.LastDisposalMs:0.00}";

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

    internal void Prepare(long epoch, IReadOnlyList<TerrainReadChunk> chunks, Vector3 cameraPosition,
        ViewFrustum? frustum, float distance, int workers, int uploadBudget, int releaseBudget, bool streamed,
        Func<TerrainReadChunk, bool> surfaceBand, long demandSignature, long residencyFingerprint = long.MinValue)
    {
        long tStart = System.Diagnostics.Stopwatch.GetTimestamp();
        _cameraPosition = cameraPosition;
        _drawnThisFrame.Clear();
        _work.SetFoliagePolicy(_foliageEnabled && _foliageDistance > 0f, _foliageDensity,
            cameraPosition, _foliageDistance);
        _work.SetSmoothNormals(_smoothNormals);
        // Demand/rank/LOD selection only needs to change with residency, camera motion, significant
        // rotation or a policy change; visibility, drawing and completions stay per-frame.
        bool demandRefresh = _demandDirty || demandSignature != _lastDemandSignature;
        _demandDirty = false;
        _lastDemandSignature = demandSignature;
        _work.Tick(epoch, chunks, Score, workers, uploadBudget, releaseBudget, streamed, Retain,
            demandRefreshRequested: demandRefresh, residencyFingerprint: residencyFingerprint);
        LastSchedulerMs = System.Diagnostics.Stopwatch.GetElapsedTime(tStart).TotalMilliseconds;

        long tAtlas = System.Diagnostics.Stopwatch.GetTimestamp();
        FlushAtlas();
        LastAtlasMs = System.Diagnostics.Stopwatch.GetElapsedTime(tAtlas).TotalMilliseconds;

        long tStats = System.Diagnostics.Stopwatch.GetTimestamp();
        if (epoch != _cachedStatsEpoch || _work.PublicationRevision != _cachedStatsRevision)
        {
            int publishedChunks = 0;
            int publishedVertices = 0;
            int publishedTriangles = 0;
            int extractionBranches = 0;
            int extractionClips = 0;
            long extractionAllocations = 0;
            _publishedByLevel.Clear();
            foreach (var chunk in _work.Drawables)
            {
                publishedChunks++;
                int level = chunk.Quality.EffectiveQuantizationLevel;
                _publishedByLevel[level] = _publishedByLevel.GetValueOrDefault(level) + 1;
                foreach (var batch in chunk.Graphics.Surface.Batches)
                {
                    publishedVertices += batch.Mesh.VertexCount;
                    publishedTriangles += batch.Mesh.TriangleCount;
                }
                extractionBranches += chunk.Stats.VisitedBranches;
                extractionClips += chunk.Stats.ClipOperations;
                extractionAllocations += chunk.Stats.AllocatedBytes;
            }
            _cachedPublishedChunks = publishedChunks;
            _cachedPublishedVertices = publishedVertices;
            _cachedPublishedTriangles = publishedTriangles;
            _cachedExtractionBranches = extractionBranches;
            _cachedExtractionClips = extractionClips;
            _cachedExtractionAllocations = extractionAllocations;
            _cachedStatsEpoch = epoch;
            _cachedStatsRevision = _work.PublicationRevision;
        }
        LastStatsMs = System.Diagnostics.Stopwatch.GetElapsedTime(tStats).TotalMilliseconds;

        long tVisibility = System.Diagnostics.Stopwatch.GetTimestamp();
        _opaque.Clear();
        _cutout.Clear();
        _translucent.Clear();
        _foliageDraw.Clear();
        VisibleChunks = VisibleTriangles = DrawCalls = 0;
        _pendingLodReplacements = 0;
        _visibleTrianglesByLevel.Clear();
        _requestedByLevel.Clear();
        foreach (var chunk in _work.Drawables)
        {
            int level = chunk.Quality.EffectiveQuantizationLevel;
            var requested = _work.TryGetRequestedQuality(chunk.Coord, out var requestedQuality)
                ? requestedQuality
                : chunk.Quality;
            int requestedLevel = requested.EffectiveQuantizationLevel;
            _requestedByLevel[requestedLevel] = _requestedByLevel.GetValueOrDefault(requestedLevel) + 1;
            if (!SameQuality(requested, chunk.Quality))
                _pendingLodReplacements++;
            bool anyVisible = false;
            var origin = chunk.Region.Origin;
            foreach (var batch in chunk.Graphics.Surface.Batches)
            {
                if (frustum is { } view && !view.IntersectsAabb(batch.Bounds.Min + origin, batch.Bounds.Max + origin))
                    continue;
                var item = new DrawItem(batch, origin);
                (batch.Material.Opacity switch
                {
                    SurfaceOpacity.Opaque => _opaque,
                    SurfaceOpacity.Cutout => _cutout,
                    _ => _translucent,
                }).Add(item);
                VisibleTriangles += batch.Mesh.TriangleCount;
                _visibleTrianglesByLevel[level] = _visibleTrianglesByLevel.GetValueOrDefault(level) + batch.Mesh.TriangleCount;
                anyVisible = true;
            }
            if (_foliageEnabled && _foliageDistance > 0f)
            {
                foreach (var foliage in chunk.Graphics.Foliage)
                {
                    var min = foliage.Min + origin;
                    var max = foliage.Max + origin;
                    if (frustum is { } view && !view.IntersectsAabb(min, max))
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
                _drawnThisFrame.Add(chunk.Coord);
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
        LastVisibilityMs = System.Diagnostics.Stopwatch.GetElapsedTime(tVisibility).TotalMilliseconds;

        float? Score(TerrainReadChunk chunk)
        {
            if (!streamed)
                return 0;
            var min = chunk.Region.Origin;
            var max = min + new Vector3(chunk.Region.Size);
            float squared = Vector3.DistanceSquared(cameraPosition, Vector3.Clamp(cameraPosition, min, max));
            bool visible = frustum is not { } view || view.IntersectsAabb(min, max);
            // The resident set is a cube (+/-LoadRadius chunks), so its corners/edges sit beyond
            // LoadRadius*ChunkWorldSize in Euclidean distance while still inside the frustum.
            // Those chunks are visible but would otherwise never be scored/meshed -> holes that
            // only fill once you get closer. Mesh every visible chunk; only skip unseen far ones.
            if (!visible)
            {
                // Mesh the whole within-radius ring in the background, not just what's in view,
                // so turning the camera doesn't expose unmeshed chunks. Only resident chunks
                // beyond the mesh radius wait until they are actually visible.
                if (squared > distance * distance)
                    return null;
                return (distance * distance * 3) + squared;
            }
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
            float horizon = distance + chunk.Region.Size;
            return !streamed || Vector3.DistanceSquared(cameraPosition, Vector3.Clamp(cameraPosition, min, max)) <= horizon * horizon;
        }
    }

    private float DistanceSquared(DrawItem item) => Vector3.DistanceSquared(_cameraPosition,
        item.Origin + ((item.Batch.Bounds.Min + item.Batch.Bounds.Max) * 0.5f));

    internal void SetTime(float elapsed) => _elapsed = elapsed;

    private TerrainChunkGraphics Upload(SurfaceMesh surface, IReadOnlyList<SurfaceDrawBatch> batches,
        IReadOnlyDictionary<string, FoliageMeshData>? foliage)
    {
        if (_atlasEnabled && _materials.EnableLightingShader && _shader.TryInitialize())
        {
            batches = SurfaceDrawBatches.PackAtlas(batches, ResolvePlacement);
            // Several chunks can publish in one tick; defer a single atlas flush to the end of
            // Prepare instead of re-uploading and regenerating mipmaps per published chunk.
            _atlasDirty = true;
        }

        var terrain = SurfaceUpload<RaylibSurfaceBatch>.Create(batches,
            batch => RaylibSurfaceBatch.Upload(batch, _graphicsThread));
        var foliageMeshes = new List<FoliageDrawMesh>();
        try
        {
            if (foliage is { Count: > 0 })
            {
                foreach (var (texture, data) in foliage)
                {
                    if (FoliageDrawMesh.Create(texture, data, _materials) is { } mesh)
                        foliageMeshes.Add(mesh);
                }
            }
            return new TerrainChunkGraphics(terrain, foliageMeshes);
        }
        catch
        {
            foreach (var mesh in foliageMeshes)
                mesh.Dispose();
            terrain.Dispose();
            throw;
        }
    }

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

    internal void DrawOpaque()
    {
        try
        {
            _shader.SetAlphaCutoff(0);
            foreach (var item in _opaque)
                Draw(item);
            _shader.SetAlphaCutoff(0.45f);
            foreach (var item in _cutout)
                Draw(item);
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
            _shader.SetAlphaCutoff(0.02f);
            foreach (var item in _translucent)
            {
                if (!showWater && IsWaterBatch(item.Batch))
                    continue;
                Draw(item);
            }
        }
        finally
        {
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

    private unsafe void Draw(DrawItem item)
    {
        if (item.Batch.AtlasPage >= 0)
        {
            var page = _pages[item.Batch.AtlasPage];
            _shader.SetFluidPass(false, _elapsed);
            _shader.SetAtlasChannels(page.Tiles.NormalTexture, page.Tiles.SpecularTexture, page.Tiles.EmissiveTexture);
            Raylib.DrawMesh(item.Batch.Mesh, AtlasMaterial(page), RaylibSurfaceBatch.Translate(item.Origin));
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
        _shader.SetFluidPass(fluid, _elapsed);
        MaterialChannelBinder.Bind(ref material);
        var albedo = &material.Maps[(int)MaterialMapIndex.Albedo];
        Color prior = albedo->Color;
        albedo->Color = tint;
        try { Raylib.DrawMesh(item.Batch.Mesh, material, RaylibSurfaceBatch.Translate(item.Origin)); }
        finally { albedo->Color = prior; }
        DrawCalls++;
    }

    internal unsafe int DrawShadows(ShadowMapRenderer shadowMap)
    {
        int count = 0;
        try
        {
            foreach (var chunk in _work.Drawables)
            foreach (var batch in chunk.Graphics.Surface.Batches)
            {
                if (batch.Material.Opacity == SurfaceOpacity.Translucent
                    || !shadowMap.IntersectsLightVolume(batch.Bounds.Min + chunk.Region.Origin, batch.Bounds.Max + chunk.Region.Origin))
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
                Raylib.DrawMesh(batch.Mesh, material, RaylibSurfaceBatch.Translate(chunk.Region.Origin));
                count++;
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
