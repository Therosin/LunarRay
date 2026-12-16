using System.Numerics;
using System.Threading;
using System.Text;
using LunarRay.Core.Materials;
using LunarRay.Core.Mesher;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.Core.World.Streaming;
using Raylib_cs;

namespace LunarRay.Core.Renderer;

// The client frame loop explicitly invokes presentation. Streamer.Update only advances the world.
public sealed partial class OctreeChunkStreamer
{
    private TerrainSurfaceRenderer? _surfaceRenderer;
    private LodManager? _lodManager;
    private int _lodPruneTick;
    private bool _lodRuntimeOverride;
    // Bumped by the developer LOD controls; folded into DemandSignature so a policy change is not
    // invisible until the periodic backstop refresh.
    private long _lodPolicyRevision;
    private WorldContentRegistry? _surfaceRendererRegistry;
    private IPersistentTerrainProductStore? _surfaceRendererPersistentStore;
    private volatile SurfaceContentContext? _surfaceContentContext;
    private int _surfaceContentValidationTick;
    private IBiomeProvider? _surfaceContentBiomeProvider;
    private IReadOnlyDictionary<string, BiomeAssetDefinition>? _surfaceContentCatalog;
    private int _surfaceContentWorldSeed;
    private readonly Vector4[] _lightPositions = new Vector4[AtmosphereManager.AbsoluteMaxPointLights];
    private readonly Vector4[] _lightColors = new Vector4[AtmosphereManager.AbsoluteMaxPointLights];
    private (Vector3 Eye, long Epoch, OctreeChunkCoord Ground)? _warmupGround;
    private float _cameraSkyExposure = 1f;
    private float _lastAtmoElapsedTime;

    public int PendingUploadCount => _surfaceRenderer?.PendingBuilds ?? 0;
    public long TotalMeshAllocBytes => _surfaceRenderer?.TotalMeshAllocBytes ?? 0;
    public long TotalFoliageAllocBytes => _surfaceRenderer?.TotalFoliageAllocBytes ?? 0;

    private void EnsureLodManager()
    {
        if (_lodManager is not null)
            return;
        _lodManager = LodManager.CreateDefault(TerrainLodEnabled, _baseTessellationScale);
        _surfaceRenderer?.SetQualityProvider(_lodManager.Resolve);
    }

    /// <summary>Whether the distance-based render LOD policy is currently applied.</summary>
    public bool TerrainLodActive => _lodManager?.Enabled ?? false;
    public string TerrainLodMode => _lodManager?.DebugModeLabel ?? "off";

    /// <summary>Compact LOD/pipeline metrics for the debug HUD.</summary>
    public string LodSummary
    {
        get
        {
            if (_lodManager is null)
                return "LOD n/a";
            string state = _lodManager.Enabled ? "on" : "off";
            string mode = _lodManager.DebugMode == LodDebugMode.Normal ? string.Empty : $" {_lodManager.DebugModeLabel}";
            return $"LOD {state}{mode} | {_surfaceRenderer?.DescribeLod() ?? "-"}";
        }
    }

    /// <summary>Full configured LOD policy (bands/thresholds/hysteresis) for logs and diagnostics.</summary>
    public string DescribeLodConfig() => _lodManager?.Describe() ?? "LOD n/a";

    /// <summary>Developer toggle for A/B comparison; uses the live render pipeline.</summary>
    public void ToggleTerrainLod()
    {
        EnsureLodManager();
        _lodRuntimeOverride = true;
        if (_lodManager is { } lod)
            lod.Enabled = !lod.Enabled;
        _lodPolicyRevision++;
    }

    /// <summary>Cycles raw / quantization-only / tessellation-only / combined fixed-quality presets.</summary>
    public void CycleTerrainLodOverride()
    {
        EnsureLodManager();
        _lodRuntimeOverride = true;
        _lodManager?.CycleDebugMode();
        _lodPolicyRevision++;
    }

    /// <summary>Pins an explicit quality (level, tessellation) or clears it with null.</summary>
    public void SetTerrainLodFixedQuality(RenderQuality? quality)
    {
        EnsureLodManager();
        _lodRuntimeOverride = true;
        _lodManager?.SetFixedQuality(quality);
        _lodPolicyRevision++;
    }

    internal string DescribeTerrainCoverage(Camera3D camera, float aspect)
    {
        float size = ChunkWorldSize;
        var focus = OctreeChunkCoord.FromWorldPosition(camera.Position, size);
        var view = ViewFrustum.FromCamera(camera, aspect, farDist: size * (LoadRadius + 1));
        var coverage = new (int Wanted, int Resident, int Published)[5, 2];
        foreach (var (coord, entry) in _chunkDemand)
        {
            if (!entry.WorldDemand)
                continue;
            int radius = Math.Max(Math.Abs(coord.X - focus.X), Math.Abs(coord.Z - focus.Z));
            int band = radius <= 3 ? 0 : radius <= 8 ? 1 : radius <= 14 ? 2 : 3;
            var origin = coord.ToWorldOrigin(size);
            if (!view.IntersectsAabb(origin, origin + new Vector3(size)))
                band = 4;
            bool surface = _columnSurfaceChunkYCache.TryGetValue((coord.X, coord.Z), out var elevationExt)
                && coord.Y >= elevationExt.MinChunkY && coord.Y <= elevationExt.MaxChunkY;
            ref var tally = ref coverage[band, surface ? 0 : 1];
            tally.Wanted++;
            if (_chunkWorlds.ContainsKey(coord))
                tally.Resident++;
            if (_surfaceRenderer?.IsPublished(coord) == true)
                tally.Published++;
        }
        string[] labels = ["0-3", "4-8", "9-14", "15+", "outside-view"];
        return string.Join(" ", labels.Select((label, i) =>
            $"{label} surface:{Format(coverage[i, 0])} other:{Format(coverage[i, 1])}"))
            + $" cancelledRender={_surfaceRenderer?.CancelledBuilds ?? 0}";

        static string Format((int Wanted, int Resident, int Published) counts)
            => $"{counts.Wanted}/{counts.Resident}/{counts.Published}";
    }

    /// <summary>Chunk-grid cells the camera ray passes through, including cells with no resident world.</summary>
    public IReadOnlyList<OctreeChunkCoord> ChunksAlongCameraRay(Camera3D camera, int maxChunks = 10)
    {
        var result = new List<OctreeChunkCoord>(Math.Max(0, maxChunks));
        var forward = camera.Target - camera.Position;
        float size = ChunkWorldSize;
        if (maxChunks <= 0 || forward.LengthSquared() < 1e-8f || size <= 0f)
            return result;
        forward = Vector3.Normalize(forward);

        var coord = OctreeChunkCoord.FromWorldPosition(camera.Position, size);
        result.Add(coord);
        var origin = coord.ToWorldOrigin(size);

        int stepX = forward.X > 0 ? 1 : forward.X < 0 ? -1 : 0;
        int stepY = forward.Y > 0 ? 1 : forward.Y < 0 ? -1 : 0;
        int stepZ = forward.Z > 0 ? 1 : forward.Z < 0 ? -1 : 0;

        double tMaxX = stepX == 0 ? double.PositiveInfinity : ((stepX > 0 ? origin.X + size : origin.X) - camera.Position.X) / forward.X;
        double tMaxY = stepY == 0 ? double.PositiveInfinity : ((stepY > 0 ? origin.Y + size : origin.Y) - camera.Position.Y) / forward.Y;
        double tMaxZ = stepZ == 0 ? double.PositiveInfinity : ((stepZ > 0 ? origin.Z + size : origin.Z) - camera.Position.Z) / forward.Z;
        double tDeltaX = stepX == 0 ? double.PositiveInfinity : size / Math.Abs(forward.X);
        double tDeltaY = stepY == 0 ? double.PositiveInfinity : size / Math.Abs(forward.Y);
        double tDeltaZ = stepZ == 0 ? double.PositiveInfinity : size / Math.Abs(forward.Z);

        double limit = (double)size * (LoadRadius + 2);
        for (int guard = 0; result.Count < maxChunks && guard < 4096; guard++)
        {
            if (tMaxX <= tMaxY && tMaxX <= tMaxZ)
            {
                if (tMaxX > limit) break;
                coord = new OctreeChunkCoord(coord.X + stepX, coord.Y, coord.Z);
                tMaxX += tDeltaX;
            }
            else if (tMaxY <= tMaxZ)
            {
                if (tMaxY > limit) break;
                coord = new OctreeChunkCoord(coord.X, coord.Y + stepY, coord.Z);
                tMaxY += tDeltaY;
            }
            else
            {
                if (tMaxZ > limit) break;
                coord = new OctreeChunkCoord(coord.X, coord.Y, coord.Z + stepZ);
                tMaxZ += tDeltaZ;
            }
            result.Add(coord);
        }
        return result;
    }

    public bool ChunkDiagnosticsEnabled { get; set; } = false;
    public OctreeChunkCoord? LockedDiagnosticChunk { get; set; }
    public int DiagnosticFocusIndex { get; set; }

    private readonly record struct ChunkDiag(
        bool WorldDemand, bool Retention, bool Resident, bool Solid, ChunkLifecycleState? State, long Revision,
        bool Snapshot, bool Pending, bool Published, int Triangles, bool Drawn, bool InView,
        DateTime? FirstDemand, DateTime? FirstPublish, string? LastError);

    private ChunkDiag QueryChunk(OctreeChunkCoord coord)
    {
        bool hasDemand = _chunkDemand.TryGetValue(coord, out var demand);
        bool worldDemand = hasDemand && demand!.WorldDemand;
        bool retention = hasDemand && (demand!.WorldDemand || demand.WorldRetention);
        bool resident = _chunkWorlds.ContainsKey(coord);
        bool solid = _chunkHasSolid.TryGetValue(coord, out var hasSolid) && hasSolid;
        bool hasRecord = _streamingState.TryGetChunk(coord, out var rec);
        ChunkLifecycleState? state = hasRecord ? rec.State : null;
        long revision = GetChunkRevision(coord);
        var renderer = _surfaceRenderer;
        bool snapshot = renderer?.HasSnapshot(coord) ?? false;
        bool pending = renderer?.HasPendingBuild(coord) ?? false;
        bool published = renderer?.IsPublished(coord) ?? false;
        int triangles = renderer is not null && renderer.TryGetPublishedStats(coord, out var stats) ? stats.Triangles : -1;
        bool drawn = renderer?.WasDrawn(coord) ?? false;
        bool inView = EntityRenderFrustum is not { } frustum
            || frustum.IntersectsAabb(coord.ToWorldOrigin(ChunkWorldSize),
                coord.ToWorldOrigin(ChunkWorldSize) + new Vector3(ChunkWorldSize));
        return new ChunkDiag(worldDemand, retention, resident, solid, state, revision, snapshot, pending, published,
            triangles, drawn, inView, rec?.FirstDemandedUtc, rec?.FirstPublishedUtc, rec?.LastError);
    }

    public string DescribeChunkStateCompact(OctreeChunkCoord coord)
    {
        var d = QueryChunk(coord);
        var sb = new StringBuilder(96);
        sb.Append($"{coord.X,3},{coord.Y,3},{coord.Z,3} ");
        sb.Append(d.WorldDemand ? 'D' : d.Retention ? 'r' : '-');
        sb.Append(d.Resident ? 'R' : '-');
        sb.Append(d.Solid ? 'S' : '-');
        sb.Append($" {(d.State?.ToString() ?? "-"),-13}");
        sb.Append($" pub={(d.Published ? "Y" : "n")} tris={(d.Triangles < 0 ? "-" : d.Triangles.ToString()),-6}");
        sb.Append($" draw={(d.Drawn ? "Y" : "n")} view={(d.InView ? "Y" : "n")}");
        sb.Append(ColumnDemandSuffix(coord));
        return sb.ToString();
    }

    public string DescribeChunkLifecycle(OctreeChunkCoord coord, Vector3 eye)
    {
        var d = QueryChunk(coord);
        var center = coord.ToWorldOrigin(ChunkWorldSize) + new Vector3(ChunkWorldSize * 0.5f);
        var sb = new StringBuilder(320);
        sb.Append($"chunk {coord.X},{coord.Y},{coord.Z} dist={Vector3.Distance(eye, center):0.0}");
        sb.Append($"\n  demand={(d.WorldDemand ? "Y" : d.Retention ? "retain" : "N")} resident={(d.Resident ? "Y" : "N")} solid={(d.Solid ? "Y" : "N")} state={(d.State?.ToString() ?? "-")} rev={d.Revision} view={(d.InView ? "Y" : "N")}");
        sb.Append($"\n  snapshot={(d.Snapshot ? "Y" : "N")} build={(d.Pending ? "PENDING" : "-")} published={(d.Published ? "Y" : "N")} tris={(d.Triangles < 0 ? "-" : d.Triangles.ToString())} DRAWN={(d.Drawn ? "Y" : "N")}");
        sb.Append($"\n  firstDemand={(d.FirstDemand?.ToString("HH:mm:ss.fff") ?? "-")} firstPublish={(d.FirstPublish?.ToString("HH:mm:ss.fff") ?? "-")} err={d.LastError ?? "-"}");
        sb.Append("\n  ").Append(ColumnDemandSuffix(coord).TrimStart());
        return sb.ToString();
    }

    private string ColumnDemandSuffix(OctreeChunkCoord coord)
    {
        var key = (coord.X, coord.Z);
        bool surfaceKnown = _columnSurfaceChunkYCache.TryGetValue(key, out var cachedExt);
        bool surfacePending = _columnSurfaceRequests.ContainsKey(key);
        bool scanRunning = Volatile.Read(ref _columnScanRunning) != 0;
        bool columnInDemand = false;
        foreach (var (c, entry) in _chunkDemand)
        {
            if (c.X == coord.X && c.Z == coord.Z && entry.WorldDemand)
            {
                columnInDemand = true;
                break;
            }
        }
        // Effective demand = UNION of two independent bands (never one min..max span):
        //   surface extent, and player-local camera-Y band within PlayerResidencyRadius.
        bool haveSurface = false;
        int sLo = 0, sHi = 0;
        if (surfaceKnown)
        {
            haveSurface = true;
            sLo = Math.Clamp(cachedExt.MinChunkY, MinStreamChunkY, MaxStreamChunkY);
            sHi = Math.Clamp(cachedExt.MaxChunkY, MinStreamChunkY, MaxStreamChunkY);
        }
        bool havePlayer = false;
        int pLo = 0, pHi = 0;
        var focus = OctreeChunkCoord.FromWorldPosition(FocusPosition, ChunkWorldSize);
        int rdx = coord.X - focus.X, rdz = coord.Z - focus.Z;
        int residency = Math.Max(1, PlayerResidencyRadius);
        if (rdx * rdx + rdz * rdz <= residency * residency)
        {
            havePlayer = true;
            pLo = Math.Clamp(focus.Y - 2, MinStreamChunkY, MaxStreamChunkY);
            pHi = Math.Clamp(focus.Y + 2, MinStreamChunkY, MaxStreamChunkY);
        }
        bool inSurface = haveSurface && coord.Y >= sLo && coord.Y <= sHi;
        bool inPlayer = havePlayer && coord.Y >= pLo && coord.Y <= pHi;
        string band = !haveSurface && !havePlayer ? "[?,?]"
            : haveSurface && havePlayer ? $"[{sLo},{sHi}]u[{pLo},{pHi}]"
            : haveSurface ? $"[{sLo},{sHi}]{(cachedExt.Flooded ? "F" : "")}"
            : $"[{pLo},{pHi}]p";
        bool known = haveSurface || havePlayer;
        bool inBand = inSurface || inPlayer;
        var sb = new StringBuilder(96);
        sb.Append($"colDemand={(columnInDemand ? "Y" : "n")} surf={(surfaceKnown ? $"{cachedExt.MinChunkY}..{cachedExt.MaxChunkY}" : "?")} pend={(surfacePending ? "Y" : "n")} scan={(scanRunning ? "Y" : "n")} band={band} inBand={(known ? (inBand ? "Y" : "n") : "?")}");
        return sb.ToString();
    }

    private int _diagLogTick;

    /// <summary>Periodically writes the crosshair chunk lifecycle to the log for headless diagnosis.</summary>
    public void LogCrosshairDiagnostics(Camera3D camera)
    {
        if (!ChunkDiagnosticsEnabled || ++_diagLogTick % 60 != 0)
            return;
        var sb = new StringBuilder("ChunkDiag ray:");
        foreach (var coord in ChunksAlongCameraRay(camera, 8))
            sb.Append("\n  ").Append(DescribeChunkStateCompact(coord));
        if (LockedDiagnosticChunk is { } locked)
            sb.Append("\n  LOCKED ").Append(DescribeChunkLifecycle(locked, camera.Position).Replace("\n", "\n  "));
        var forward = camera.Target - camera.Position;
        if (forward.LengthSquared() > 1e-8f
            && TryRaycast(camera.Position, Vector3.Normalize(forward), ChunkWorldSize * (LoadRadius + 2), out var hit))
            sb.Append($"\n  rayHit {hit.ChunkCoord.X},{hit.ChunkCoord.Y},{hit.ChunkCoord.Z} at {hit.HitPoint.X:0.#},{hit.HitPoint.Y:0.#},{hit.HitPoint.Z:0.#}");
        _logger.LogInfo(sb.ToString());
    }

    private bool IsGenerationInFlight(OctreeChunkCoord coord) => _generationInFlight.ContainsKey(coord);

    /// <summary>
    /// Live-gameplay neighbour gate. Wait for neighbours that are scheduled in the residency ring
    /// or whose column discovery is still pending, so an edge chunk is meshed with real boundary
    /// content instead of being rebuilt as soon as the neighbour streams in.
    /// </summary>
    private bool IsNeighborResidencyPending(OctreeChunkCoord coord)
    {
        if (_chunkWorlds.ContainsKey(coord))
            return false;
        if (_generationInFlight.ContainsKey(coord))
            return true;
        if (_streamingState.TryGetChunk(coord, out var record) && record.State == ChunkLifecycleState.Failed)
            return false;
        if (_chunkDemand.TryGetValue(coord, out var entry) && (entry.WorldDemand || entry.WorldRetention))
            return true;
        // Newly reached columns may not have demand entries until discovery runs. Treat a missing
        // neighbour inside the geometry radius as pending; the bounded wait prevents a stall if a
        // column is genuinely empty.
        var focus = OctreeChunkCoord.FromWorldPosition(FocusPosition, ChunkWorldSize);
        long dx = (long)coord.X - focus.X;
        long dz = (long)coord.Z - focus.Z;
        int radius = Math.Max(1, LoadRadius) + GeometryBoundaryChunks;
        int minY = ClampVerticalStreaming ? MinStreamChunkY : focus.Y - radius;
        int maxY = ClampVerticalStreaming ? MaxStreamChunkY : focus.Y + radius;
        return coord.Y >= minY && coord.Y <= maxY
            && Math.Abs(dx) <= radius && Math.Abs(dz) <= radius
            && ((dx * dx) + (dz * dz)) <= ((long)radius * radius) + 1;
    }

    private bool IsAwaitingGeneration(OctreeChunkCoord coord)
    {
        if (_chunkWorlds.ContainsKey(coord))
            return false;
        // A generation that failed (or was cancelled) will not produce the neighbour this
        // chunk is waiting for; do not let it defer the rest of the ring.
        if (_streamingState.TryGetChunk(coord, out var record) && record.State == ChunkLifecycleState.Failed)
            return false;
        if (_chunkDemand.TryGetValue(coord, out var entry))
            return entry.WorldDemand;

        // A column whose surface extent has not been scanned yet has no demand entry at all,
        // yet the provisional player band beside it is already demanded during warmup. Treat
        // that coordinate as pending while discovery is in flight, bounded to the demand ring
        // so an out-of-range neighbour never defers a boundary chunk. Once discovery settles,
        // an absent coordinate is genuinely empty and no longer pending.
        if (!DemandDiscoveryPending)
            return false;
        var focus = OctreeChunkCoord.FromWorldPosition(FocusPosition, ChunkWorldSize);
        long dx = (long)coord.X - focus.X;
        long dz = (long)coord.Z - focus.Z;
        int radius = Math.Max(1, LoadRadius);
        int minY = ClampVerticalStreaming ? MinStreamChunkY : focus.Y - radius;
        int maxY = ClampVerticalStreaming ? MaxStreamChunkY : focus.Y + radius;
        return coord.Y >= minY && coord.Y <= maxY
            && Math.Abs(dx) <= radius && Math.Abs(dz) <= radius
            && ((dx * dx) + (dz * dz)) <= ((long)radius * radius) + 1;
    }

    internal bool IsSpawnTerrainPresented(Vector3 eye)
    {
        if (_surfaceRenderer is null || VisibleTriangleCount == 0)
            return false;
        if (_warmupGround is not { } cached || cached.Epoch != StreamEpoch
            || Vector3.DistanceSquared(cached.Eye, eye) > 0.0625f)
        {
            if (!TryRaycast(eye, -Vector3.UnitY, ChunkWorldSize * 2, out var ground, ignoreFlowingFluids: false))
                return false;
            _warmupGround = cached = (eye, StreamEpoch, ground.ChunkCoord);
        }
        return _surfaceRenderer.IsNeighborhoodPublished(cached.Ground);
    }

    public void UpdateFrustumVisibility(Camera3D camera, float aspect, float nearClip = 0.1f, float farClip = 1000f)
    {
        EntityRenderFrustum = EnableFrustumCulling ? ViewFrustum.FromCamera(camera, aspect, nearClip, farClip) : null;
        SetDemandFrustum(EntityRenderFrustum.GetValueOrDefault(), EntityRenderFrustum.HasValue);
        if (!Raylib.IsWindowReady() || ContentRegistry is not { } registry)
            return;

        EnsureLodManager();
        if (_lodManager is { } lod)
            lod.CameraPosition = camera.Position;

        bool contextChanged = _surfaceRenderer is null
            || !ReferenceEquals(registry, _surfaceRendererRegistry)
            || !ReferenceEquals(PersistentProductStore, _surfaceRendererPersistentStore)
            || !ReferenceEquals(_biomeProvider, _surfaceContentBiomeProvider)
            || !ReferenceEquals(_streamBiomeCatalog, _surfaceContentCatalog)
            || StreamWorldSeed != _surfaceContentWorldSeed
            // Content fingerprints walk the whole registry/catalog, so validate them on a slow
            // cadence rather than every frame. Reference checks above still catch replacements
            // immediately; in-place mutation is picked up within this window and the captured
            // fingerprint always describes exactly the content the workers consume.
            || (_surfaceContentContext is not null
                && ++_surfaceContentValidationTick % 30 == 0
                && !_surfaceContentContext.IsCurrent());
        if (contextChanged)
        {
            _surfaceRenderer?.Dispose();
            _surfaceRendererRegistry = registry;
            _surfaceRendererPersistentStore = PersistentProductStore;
            _surfaceContentBiomeProvider = _biomeProvider;
            _surfaceContentCatalog = _streamBiomeCatalog;
            _surfaceContentWorldSeed = StreamWorldSeed;
            SurfaceContentContext? captured = null;
            if (registry is not null)
            {
                try { captured = SurfaceContentContext.Capture(registry, _biomeProvider, _streamBiomeCatalog, StreamWorldSeed); }
                catch (ArgumentException) { captured = null; }
            }
            _surfaceContentContext = captured;
            _surfaceRenderer = new TerrainSurfaceRenderer(
                captured is null ? new RegistrySurfaceContent(registry, SampleBiomeSurface) : captured.Content,
                _materials, _terrainShader, _textureCompositor, BaseRenderQuality, StreamWorldSeed, registry, RenderBudgets,
                // Persistent products are only enabled when the immutable content capture succeeded:
                // workers then see exactly the content described by the fingerprint in the cache key.
                captured is null ? null : PersistentProductStore,
                captured?.ContentFingerprint);
            _surfaceRenderer.SetQualityProvider(_lodManager is { } providerLod ? providerLod.Resolve : null);
            _surfaceRenderer.SetFoliageOptions(FoliageEnabled, FoliageDensity, FoliageFadeEnd);
            _surfaceRenderer.SetSmoothNormals(SmoothTerrainNormals);
            _surfaceRenderer.SetLightEngine(LightEngine);
        }
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        var observation = ReadTerrainChanges(contextChanged);
        LastReadChunksMs = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (_lodManager is { } lodPolicy && ++_lodPruneTick % 120 == 0)
        {
            var pruneKeys = _chunkWorlds.Keys.ToList();
            if (!_multiChunkStreamingEnabled)
                pruneKeys.Add(new OctreeChunkCoord(0, 0, 0));
            lodPolicy.Prune(pruneKeys);
        }
        long prepareStart = System.Diagnostics.Stopwatch.GetTimestamp();
        int workers = WarmingTerrain
            ? Math.Clamp(Environment.ProcessorCount - 2, 2, 12)
            : TerrainMeshWorkers;
        _surfaceRenderer!.WaitForNeighbor = WarmingTerrain ? IsAwaitingGeneration : IsNeighborResidencyPending;
        _surfaceRenderer.NeighborWaitTicks = 120;
        _surfaceRenderer.Prepare(StreamEpoch, observation, camera.Position, EntityRenderFrustum,
            MathF.Max(1, LoadRadius) * ChunkWorldSize, workers,
            WarmingTerrain ? Math.Max(24, MaxGpuUploadsPerTick) : MaxGpuUploadsPerTick, MaxGpuUnloadsPerTick, _multiChunkStreamingEnabled, chunk =>
            {
                bool terrain = _columnSurfaceChunkYCache.TryGetValue((chunk.Coord.X, chunk.Coord.Z), out var surfaceExt)
                    && chunk.Coord.Y >= surfaceExt.MinChunkY && chunk.Coord.Y <= surfaceExt.MaxChunkY;
                int waterY = (int)MathF.Floor(OctreeBiomeTerrainGenerator.SeaLevel / chunk.Region.Size);
                return terrain || ShowWater && chunk.Coord.Y == waterY;
            }, DemandSignature(camera, aspect, nearClip, farClip),
            OctreeChunkCoord.FromWorldPosition(FocusPosition, ChunkWorldSize), LoadRadius, UnloadHysteresisChunks, WarmingTerrain);
        LastPrepareMs = System.Diagnostics.Stopwatch.GetElapsedTime(prepareStart).TotalMilliseconds;
        LastGpuUploadCount = _surfaceRenderer.UploadedThisFrame;
        LastGpuUploadMs = _surfaceRenderer.LastUploadMs;
        LastGpuUnloadMs = _surfaceRenderer.LastDisposalMs;
        VisibleChunkCount = _surfaceRenderer.VisibleChunks;
        VisibleTriangleCount = _surfaceRenderer.VisibleTriangles;
        ShadowGeometryRevision = _surfaceRenderer.ShadowRevision;
    }

    /// <summary>
    /// Quantized camera/view signature. Demand, ranking and LOD selection refresh only when the
    /// position moves past a few world units, the view rotates by a fraction of a degree, the
    /// projection changes, or the LOD policy is mutated. An unchanged frame never re-ranks.
    /// </summary>
    private long DemandSignature(Camera3D camera, float aspect, float nearClip, float farClip)
    {
        const float positionQuantum = 4f;
        const float directionQuantum = 128f;
        var forward = camera.Target - camera.Position;
        float length = forward.Length();
        if (length > 1e-6f)
            forward /= length;
        long hash = (long)MathF.Round(camera.Position.X / positionQuantum);
        hash = hash * 0x100000001B3L ^ (long)MathF.Round(camera.Position.Y / positionQuantum);
        hash = hash * 0x100000001B3L ^ (long)MathF.Round(camera.Position.Z / positionQuantum);
        hash = hash * 0x100000001B3L ^ (long)MathF.Round(forward.X * directionQuantum);
        hash = hash * 0x100000001B3L ^ (long)MathF.Round(forward.Y * directionQuantum);
        hash = hash * 0x100000001B3L ^ (long)MathF.Round(forward.Z * directionQuantum);
        hash = hash * 0x100000001B3L ^ (long)MathF.Round(camera.Up.X * directionQuantum);
        hash = hash * 0x100000001B3L ^ (long)MathF.Round(camera.Up.Y * directionQuantum);
        hash = hash * 0x100000001B3L ^ (long)MathF.Round(camera.Up.Z * directionQuantum);
        hash = hash * 0x100000001B3L ^ (long)MathF.Round(camera.FovY * 16f);
        // Projection and culling policy bound which chunks are creditable, so a window resize or
        // clip change must re-rank even when the camera has not moved.
        hash = hash * 0x100000001B3L ^ aspect.GetHashCode();
        hash = hash * 0x100000001B3L ^ nearClip.GetHashCode();
        hash = hash * 0x100000001B3L ^ farClip.GetHashCode();
        hash = hash * 0x100000001B3L ^ (EnableFrustumCulling ? 1L : 0L);
        // F7/F8 and fixed-quality mutations happen outside the camera; this counter makes them
        // visible to the demand refresh without rebuilding every tick.
        hash = hash * 0x100000001B3L ^ _lodPolicyRevision;
        return hash * 0x100000001B3L ^ LoadRadius;
    }

    private readonly TerrainLightingShader _boxShader = new() { ImmediateBox = true };
    internal TerrainLightingShader? BoxShader => EnableLightingShader && _boxShader.IsReady ? _boxShader : null;

    public void UpdateAtmosphere(Vector3 position, in AtmosphereSnapshot atmo, ShadowMapRenderer? shadows, PointLightManager? lights)
    {
        FogEnabled = atmo.FogEnabled;
        if (!Raylib.IsWindowReady() || !EnableLightingShader || !_terrainShader.TryInitialize())
            return;
        float distance = MathF.Max(48, ChunkWorldSize * Math.Max(2, LoadRadius));
        // Guaranteed horizontal terrain coverage boundary, less one chunk for camera-in-chunk
        // offset + chunk extent. Render-distance fog must reach full strength inside this.
        float coverage = MathF.Max(ChunkWorldSize, distance - ChunkWorldSize);
        float fogStart = atmo.FogEnabled ? coverage * atmo.FogStartRatio : 1e6f;
        float fogEnd = atmo.FogEnabled ? MathF.Min(coverage, coverage * atmo.FogEndRatio) : 1.1e6f;
        if (fogEnd <= fogStart) fogEnd = fogStart + 1f;
        int count = lights?.CollectNearest(position, atmo.MaxPointLights, atmo.PointLightDistance, _lightPositions, _lightColors) ?? 0;
        float atmoDt = Math.Clamp(_elapsedTime - _lastAtmoElapsedTime, 0.001f, 0.25f);
        _lastAtmoElapsedTime = _elapsedTime;
        var (sky01, _) = LightEngine.SampleLightAt(position);
        float lerpT = Math.Clamp(atmoDt * 6f, 0.05f, 1f);
        _cameraSkyExposure += (sky01 - _cameraSkyExposure) * lerpT;

        _terrainShader.UpdateAtmosphereUniforms(position, atmo, fogStart, fogEnd, shadows, count, _lightPositions, _lightColors);
        _terrainShader.SetCameraSkyExposure(_cameraSkyExposure);
        if (_boxShader.TryInitialize())
        {
            _boxShader.UpdateAtmosphereUniforms(position, atmo, fogStart, fogEnd, shadows, count, _lightPositions, _lightColors);
            _boxShader.SetCameraSkyExposure(_cameraSkyExposure);
        }
        if (_instancedTerrainShader.IsReady)
        {
            _instancedTerrainShader.UpdateAtmosphereUniforms(position, atmo, fogStart, fogEnd, shadows, count, _lightPositions, _lightColors);
            _instancedTerrainShader.SetCameraSkyExposure(_cameraSkyExposure);
        }
        if (FoliageEnabled)
        {
            if (!_foliageShader.IsReady)
                _foliageShader.TryInitialize();
            float foliageMax = MathF.Max(ChunkWorldSize * Math.Max(1, FoliageDistanceChunks), 24f);
            _foliageShader.UpdateAtmosphereUniforms(position, atmo, fogStart, fogEnd, _elapsedTime,
                foliageMax * 0.65f, FoliageFadeEnd, shadows, count, _lightPositions, _lightColors);
            _foliageShader.SetCameraSkyExposure(_cameraSkyExposure);
        }
        _surfaceRenderer?.SetTime(_elapsedTime);
    }

    internal void DrawTerrainOpaque()
    {
        _surfaceRenderer?.DrawOpaque();
        VisibleDrawCallCount = _surfaceRenderer?.DrawCalls ?? 0;
    }

    internal void DrawTerrainTranslucent()
    {
        _surfaceRenderer?.DrawTranslucent(ShowWater);
        VisibleDrawCallCount = _surfaceRenderer?.DrawCalls ?? 0;
    }

    public int DrawShadowPass(ShadowMapRenderer shadowMap, Vector3 shadowCenter, float shadowDistance)
        => _surfaceRenderer?.DrawShadows(shadowMap) ?? 0;

    internal long ComputeTerrainShadowToken(ShadowMapRenderer shadow)
        => _surfaceRenderer?.ComputeTerrainShadowToken(shadow) ?? 0;

    public void SetTerrainAlphaCutoff(float cutoff) => _terrainShader.SetAlphaCutoff(cutoff);
    internal Vector2 SampleVoxelLight(Vector3 worldPos)
    {
        var (sky01, block01) = LightEngine.SampleLightAt(worldPos);
        return new Vector2(sky01, block01);
    }
    internal void SetFallbackVoxelLight(Vector2 light)
    {
        _terrainShader.SetVoxelLightMode(false, light);
        _boxShader.SetVoxelLightMode(false, light);
    }
    internal void SetTerrainFluidPass(bool enabled, float elapsed) => _terrainShader.SetFluidPass(enabled, elapsed);
    internal void SetPropAlphaCutoff(float cutoff)
    {
        _terrainShader.SetAlphaCutoff(cutoff);
        _instancedTerrainShader.SetAlphaCutoff(cutoff);
    }

    internal bool TryGetInstancedMaterial(Material original, out Material material)
    {
        material = original;
        if (!_terrainShader.IsReady || original.Shader.Id != _terrainShader.Shader.Id || !_instancedTerrainShader.IsReady)
            return false;
        material.Shader = _instancedTerrainShader.Shader;
        return true;
    }

    internal bool TryGetVertexColorLitMaterial(out Material material)
    {
        material = default;
        if (!Raylib.IsWindowReady() || !EnableLightingShader || !_terrainShader.TryInitialize())
            return false;
        if (!_vertexColorLitMaterialInitialized)
        {
            _vertexColorLitMaterial = Raylib.LoadMaterialDefault();
            _vertexColorLitMaterial.Shader = _terrainShader.Shader;
            _vertexColorLitMaterialInitialized = true;
        }
        material = _vertexColorLitMaterial;
        return true;
    }

    private BiomeSurfaceBlend? SampleBiomeSurface(Vector3 world)
    {
        var sample = OctreeBiomeTerrainGenerator.SampleSecondaryBiomeSurface(
            _biomeProvider, _streamBiomeCatalog, world.X, world.Y, world.Z, 0f, _streamWorldSeed);
        if (sample.BlendWeight <= 0.004f || string.IsNullOrWhiteSpace(sample.SecondaryTopMaterialKey))
            return null;
        if (!LayeredMaterialKey.TryParse(sample.SecondaryTopMaterialKey, out var block, out var resource,
                out var cover, out var effect, out var face))
            return null;

        static string? Clean(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
        string? blockId = Clean(block);
        string? resourceId = Clean(resource);
        string? coverId = Clean(cover);
        var opacity = (SurfaceOpacity)(ContentRegistry?.ResolveOpacity(blockId) ?? VoxelOpacity.Opaque);
        var feather = (SurfaceFeather)(ContentRegistry?.ResolveSurfaceFeather(blockId, resourceId, coverId)
            ?? SurfaceFeatherMode.None);
        bool biomeBlend = ContentRegistry?.AllowsBiomeBlend(blockId, resourceId, coverId) == true;
        return new BiomeSurfaceBlend(
            new SurfaceMaterial(blockId ?? string.Empty, resourceId, coverId, Clean(effect), face, opacity, feather, biomeBlend),
            sample.BlendWeight);
    }

    internal bool TryGetAtlasMaterial(out Material material)
    {
        material = default;
        if (!_terrainAtlas.IsReady || !TryGetVertexColorLitMaterial(out _))
            return false;
        if (!_atlasMaterialInitialized)
        {
            _atlasMaterial = Raylib.LoadMaterialDefault();
            _atlasMaterial.Shader = _terrainShader.Shader;
            _atlasMaterialInitialized = true;
        }
        Raylib.SetMaterialTexture(ref _atlasMaterial, MaterialMapIndex.Albedo, _terrainAtlas.Texture);
        material = _atlasMaterial;
        return true;
    }

    /// <summary>
    /// Binds the atlas companion sheets and their channel modes on the shared lighting
    /// shader. Call before every atlas DrawMesh: the modes are shader state, so a
    /// standalone material drawn in between would otherwise leave its own channels bound.
    /// </summary>
    internal void BindAtlasChannels()
    {
        if (!_terrainAtlas.IsReady || !_terrainShader.IsReady)
            return;
        _terrainShader.SetAtlasChannels(_terrainAtlas.NormalTexture, _terrainAtlas.SpecularTexture,
            _terrainAtlas.EmissiveTexture);
    }

    public void SetMaterialVertexColorOverride(string materialId, Color color)
    {
        long revision = _materials.VertexColorRevision;
        _materials.SetVertexColorOverride(materialId, color);
        if (_materials.VertexColorRevision != revision)
            InvalidateTerrainForMaterialTint();
    }

    public void ClearMaterialVertexColorOverride(string materialId)
    {
        if (_materials.RemoveVertexColorOverride(materialId))
            InvalidateTerrainForMaterialTint();
    }

    /// <summary>
    /// Atlas-backed terrain bakes the vertex tint at upload, so an override change must make
    /// resident chunks republish instead of waiting for an unrelated edit to invalidate them.
    /// </summary>
    private void InvalidateTerrainForMaterialTint()
    {
        if (!_multiChunkStreamingEnabled)
        {
            _replicationRootRevision++;
            return;
        }

        foreach (var coord in _chunkWorlds.Keys)
        {
            _chunkRevisions.AddOrUpdate(coord, 1, static (_, previous) => previous + 1);
            RecordTerrainChange(coord);
        }
    }

    /// <summary>
    /// Changes whenever a material vertex-colour override changes. Standalone entity/prop meshes
    /// bake their tint at upload, so they use this to know when to re-upload.
    /// </summary>
    public long MaterialVertexColorRevision => _materials.VertexColorRevision;

    internal static SurfaceMesh BuildStandaloneSurface(EditableOctreeNode root, float size, WorldContentRegistry? registry)
    {
        var content = new RegistrySurfaceContent(registry);
        var snapshot = new SurfaceOctree(root, new MeshRegion(Vector3.Zero, size), content);
        return AdaptiveSurfaceMesher.Build(snapshot, content, textureSpace: SurfaceTextureSpace.Local);
    }

    internal IReadOnlyList<VoxelDrawMesh> UploadStandaloneSurface(SurfaceMesh surface)
    {
        int graphicsThread = Environment.CurrentManagedThreadId;
        var result = new List<VoxelDrawMesh>();
        try
        {
            foreach (var original in SurfaceDrawBatches.Convert(surface))
            {
                var opacity = (VoxelOpacity)original.Material.Opacity;
                string key = original.MaterialKey ?? LayeredMaterialKey.Compose(original.Material);
                // Create the material first: it registers textured keys, which the tint resolver
                // consults. Resolving before creation would treat a textured block as untextured.
                var material = _materials.GetOrCreateMaterial(key);
                // Standalone callers draw the cached material directly and never apply the terrain
                // renderer's per-draw tint, so bake the resolved colour/alpha into vertex colours.
                var tint = _materials.IsTexturedMaterial(key)
                    ? _materials.ResolveAtlasVertexTint(key, opacity)
                    : _materials.ResolveMaterialVertexColor(key, opacity);
                var colors = new Color[original.Vertices.Length];
                Array.Fill(colors, tint);
                var batch = original with { VertexColors = colors };
                var owner = RaylibSurfaceBatch.Upload(batch, graphicsThread);
                result.Add(new VoxelDrawMesh(owner.Mesh, material, false, opacity, owner));
            }
            return result;
        }
        catch
        {
            foreach (var entry in result)
                entry.Dispose();
            throw;
        }
    }

    public void UnloadAllGpuResources()
    {
        _surfaceRenderer?.Dispose();
        _surfaceRenderer = null;
        _terrainChanges.Clear();
        _terrainReadChunks.Clear();
        _surfaceRendererRegistry = null;
        _surfaceContentContext = null;
        _warmupGround = null;
        if (!Raylib.IsWindowReady())
            return;
        _materials.ClearCachedGpuResources();
        _terrainAtlas.Dispose();
        _textureCompositor.Dispose();
        _foliageShader.Dispose();
        _boxShader.Dispose();
        _terrainShader.Dispose();
        _instancedTerrainShader.Dispose();
    }
}
