/**
 * Copyright (C) 2026 Theros <https://github.com/therosin>
 *
 * This file is part of LunarRay.
 *
 * LunarRay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * LunarRay is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with LunarRay.  If not, see <https://www.gnu.org/licenses/>.
 */

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using LunarRay.Assets;
using LunarRay.Core;
using LunarRay.Core.World.Content;
using LunarRay.Core.World.Streaming;
using LunarRay;
using Raylib_cs;

namespace LunarRay.Core.World;

/// <summary>
/// Named streaming interest anchor keeping chunks loaded around non-player regions
/// (machinery, NPC villages, Lua-controlled simulation zones), optionally persisted with the world.
/// </summary>
public sealed record StreamingAnchor(
    string Id,
    Vector3 Position,
    int RadiusChunks,
    string Owner = "script",
    bool Persist = false);

/// <summary>
/// Asynchronous octree chunk streamer, multi-pass renderer (Opaque / Cutout+Foliage / Translucent Fluids),
/// layered texture compositor host, fluid simulator, and live Sauerbraten editor runtime.
/// </summary>
public sealed class OctreeChunkStreamer : Node
{
    private const float ChunkWorldSizeMultiplier = 1f;

    // Standalone single-octree rendering (Phase 1-3 / RequestGenerateBiomeTerrainAsync path)
    private Node? _meshRootNode;
    private OctreeMesher.MeshResult? _lastMesh;
    private bool _meshDirty = true;
    private readonly Dictionary<string, List<Node3D>> _materialMeshNodes = new(StringComparer.Ordinal);

    // Multi-chunk streaming runtime
    private readonly ConcurrentDictionary<OctreeChunkCoord, EditableOctreeWorld> _chunkWorlds = new();
    private readonly Dictionary<OctreeChunkCoord, ChunkRenderBucket> _chunkRenderBuckets = new();
    private readonly List<ChunkRenderBucket> _shadowBuckets = [];
    private readonly ConcurrentQueue<OctreeChunkCoord> _pendingGpuUnloads = new();
    private readonly HashSet<OctreeChunkCoord> _dirtyChunks = new();
    private readonly Dictionary<OctreeChunkCoord, long> _remeshInFlight = new();
    private readonly ConcurrentQueue<(OctreeChunkCoord Coord, long JobId)> _failedRemeshes = new();
    private long _nextRemeshJobId;
    private readonly ConcurrentDictionary<OctreeChunkCoord, long> _chunkRevisions = new();
    private readonly ConcurrentDictionary<OctreeChunkCoord, long> _chunkContentRevisions = new();
    private readonly ConcurrentDictionary<OctreeChunkCoord, (byte OpenMask, byte SimMask)> _chunkBoundaryMasks = new();
    private readonly HashSet<OctreeChunkCoord> _editedChunks = new();
    private readonly ConcurrentDictionary<OctreeChunkCoord, byte> _unsavedChunks = new();

    /// <summary>Optional thread-safe persistence hook invoked before procedural terrain generation when loading a chunk.</summary>
    public Func<OctreeChunkCoord, EditableOctreeWorld?>? ChunkPersistenceLoader { get; set; }

    /// <summary>Optional persistence hook invoked when flushing a modified chunk (on unload or explicit SaveWorld).</summary>
    public Action<OctreeChunkCoord, EditableOctreeWorld>? ChunkPersistenceSaver { get; set; }

    public int UnsavedChunkCount => _unsavedChunks.Count;

    private IReadOnlyDictionary<string, BiomeAssetDefinition>? _streamBiomeCatalog;
    private TemplateCatalog? _streamTemplateCatalog;
    private StampCatalog? _streamStampCatalog;
    private int _streamWorldSeed = 1337;
    private int _streamChunkDepth = 4;
    private bool _multiChunkStreamingEnabled;

    // Shared GPU resources owned strictly by the streamer
    private readonly TerrainLightingShader _terrainShader = new();
    private readonly TerrainLightingShader _instancedTerrainShader = new(instanced: true);
    private readonly FoliageShader _foliageShader = new();
    private readonly LayeredTextureCompositor _textureCompositor = new();
    private readonly TerrainTextureAtlas _terrainAtlas = new();
    private readonly FluidSimulation _fluidSim = new();
    private readonly VoxelUpdateSystem _voxelSim = new();

    private Material _atlasMaterial;
    private bool _atlasMaterialInitialized;
    private Material _vertexColorLitMaterial;
    private bool _vertexColorLitMaterialInitialized;

    // Cached streaming state to avoid redundant per-frame Voronoi/WFC column scans
    private readonly Dictionary<(int ChunkX, int ChunkZ), int> _columnSurfaceChunkYCache = new();
    private OctreeBiomeTerrainGenerator.TerrainColumnCache _terrainColumns = new();
    private readonly List<Vector3> _multiFocusPositions = [];
    private readonly Dictionary<string, StreamingAnchor> _anchors = new(StringComparer.Ordinal);
    private readonly List<SimulationInterestRegion> _voxelSimInterests = [];
    private readonly HashSet<(OctreeChunkCoord Coord, int Radius, int AnchorRadius)> _lastStreamInterest = [];
    private bool _anchorsDirty;
    private int _lastStreamLoadRadius = -1;
    private bool _streamHasPendingWork = true;
    private float _streamRescanCooldown;

    private readonly Dictionary<string, Material> _materialCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Material> _foliageMaterialCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Texture2D> _legacyTextureCache = new(StringComparer.Ordinal);
    private readonly HashSet<string> _texturedMaterials = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Color> _materialVertexColorOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MaterialAssetManifest?> _materialManifestCache = new(StringComparer.OrdinalIgnoreCase);

    // Chunk streaming queues & state machine
    private readonly OctreeChunkStreamingState _streamingState = new();
    private readonly HashSet<OctreeChunkStreamingState.ChunkRecord> _streamingUnloadCandidates = new();
    private readonly ConcurrentQueue<OctreeStreamRequest> _pendingLoads = new();
    private readonly ConcurrentQueue<OctreeStreamRequest> _pendingUnloads = new();
    private readonly ConcurrentQueue<ChunkMeshPayload> _meshPayloads = new();
    private readonly ConcurrentQueue<PendingGenerationResult> _pendingGenerationResults = new();

    // Live edit undo/redo stacks across streamed chunks
    private readonly Stack<ChunkEditHistoryEntry> _undoStack = new();
    private readonly Stack<ChunkEditHistoryEntry> _redoStack = new();
    private const int MaxUndoHistory = 256;

    private readonly Logger _logger = new("OctreeChunkStreamer");
    private readonly object _streamEpochLock = new();
    private long _streamEpoch;
    private int _generationJobQueued;
    private bool _debugColorByLeafDepth;
    private float _elapsedTime;

    public long StreamEpoch => Interlocked.Read(ref _streamEpoch);
    public int StreamWorldSeed => _streamWorldSeed;
    public IReadOnlyDictionary<string, BiomeAssetDefinition>? StreamBiomeCatalog => _streamBiomeCatalog;
    public int StreamChunkDepth => _streamChunkDepth;

    public EditableOctreeWorld EditableWorld { get; } = new(OctreeCellState.Empty);
    public WorldContentRegistry? ContentRegistry { get; set; }
    public FluidSimulation FluidSim => _fluidSim;
    public VoxelUpdateSystem VoxelSim => _voxelSim;
    internal bool MultiChunkStreamingEnabled => _multiChunkStreamingEnabled;
    public long GetChunkRevision(OctreeChunkCoord coord) => _chunkRevisions.TryGetValue(coord, out var rev) ? rev : 0;
    public int PendingRemeshInFlightCount => _remeshInFlight.Count;
    public long ReserveRemeshJobForTest(OctreeChunkCoord coord) => _remeshInFlight[coord] = ++_nextRemeshJobId;
    public void DispatchDirtyRemeshesForTest() => PumpDirtyChunkRemeshes(hasGpu: true);
    public int DirtyChunkCount => _dirtyChunks.Count;

    // Lightweight per-frame CPU phase timings (milliseconds) for Dev HUD profiling
    public double LastSimTickMs { get; private set; }
    public double LastRemeshDispatchMs { get; private set; }
    public double LastStreamEnqueueMs { get; private set; }
    public double LastGpuUploadMs { get; private set; }
    public double LastGpuUnloadMs { get; private set; }
    public int LastGpuUploadCount { get; private set; }

    public int ChunkResolution { get; set; } = 16;
    public float CellSize { get; set; } = 1f;
    public int LoadRadius { get; set; } = 10;
    public int MinStreamChunkY { get; set; } = 0;
    public int MaxStreamChunkY { get; set; } = 3;
    public bool ClampVerticalStreaming { get; set; } = true;
    public bool AllowEmptyFocusIdle { get; set; }
    public double WorldTimeSeconds { get; set; }
    public double OfflineElapsedSeconds { get; internal set; }
    public double AppliedOfflineCatchupSeconds { get; internal set; }
    public Vector3 FocusPosition { get; set; } = Vector3.Zero;

    public event Action<OctreeChunkCoord>? OnChunkLoaded;
    public event Action<OctreeChunkCoord>? OnChunkUnloaded;

    public void SetFocusPositions(IEnumerable<Vector3>? positions)
    {
        _multiFocusPositions.Clear();
        if (positions is not null)
        {
            foreach (var pos in positions)
            {
                if (float.IsFinite(pos.X) && float.IsFinite(pos.Y) && float.IsFinite(pos.Z))
                    _multiFocusPositions.Add(pos);
            }
        }
        if (_multiFocusPositions.Count > 0)
            FocusPosition = _multiFocusPositions[0];
    }

    public StreamingAnchor SetAnchor(string id, Vector3 position, int radiusChunks = 1, string owner = "script", bool persist = false)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("Anchor ID cannot be empty.", nameof(id));
        if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z))
            throw new ArgumentException("Anchor position must be finite.", nameof(position));

        string cleanId = id.Trim();
        string cleanOwner = string.IsNullOrWhiteSpace(owner) ? "script" : owner.Trim();
        var anchor = new StreamingAnchor(cleanId, position, Math.Clamp(radiusChunks, 0, 24), cleanOwner, persist);
        _anchors[cleanId] = anchor;
        _anchorsDirty = true;
        _streamHasPendingWork = true;
        return anchor;
    }

    public bool RemoveAnchor(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;
        if (!_anchors.Remove(id.Trim()))
            return false;
        _anchorsDirty = true;
        _streamHasPendingWork = true;
        return true;
    }

    public int ClearAnchors(string? owner = null)
    {
        if (_anchors.Count == 0)
            return 0;

        int removed = 0;
        if (string.IsNullOrWhiteSpace(owner))
        {
            removed = _anchors.Count;
            _anchors.Clear();
        }
        else
        {
            string targetOwner = owner.Trim();
            foreach (string key in _anchors.Where(kv => string.Equals(kv.Value.Owner, targetOwner, StringComparison.Ordinal)).Select(kv => kv.Key).ToArray())
            {
                if (_anchors.Remove(key))
                    removed++;
            }
        }

        if (removed > 0)
        {
            _anchorsDirty = true;
            _streamHasPendingWork = true;
        }
        return removed;
    }

    public bool TryGetAnchor(string id, out StreamingAnchor anchor)
    {
        if (!string.IsNullOrWhiteSpace(id) && _anchors.TryGetValue(id.Trim(), out var found))
        {
            anchor = found;
            return true;
        }
        anchor = default!;
        return false;
    }

    public IReadOnlyList<StreamingAnchor> GetAnchors()
        => _anchors.Values.OrderBy(static a => a.Id, StringComparer.Ordinal).ToArray();

    public IReadOnlyList<StreamingAnchor> GetPersistentAnchors()
        => _anchors.Values.Where(static a => a.Persist).OrderBy(static a => a.Id, StringComparer.Ordinal).ToArray();

    public int MaxChunkLoadsPerTick { get; set; } = 12;
    public int MaxChunkUnloadsPerTick { get; set; } = 8;
    public int MaxGpuUploadsPerTick { get; set; } = 8;
    public int MaxGpuUnloadsPerTick { get; set; } = 12;
    public int MaxBackgroundLoadSchedulesPerTick { get; set; } = 16;
    public int MaxBackgroundUnloadSchedulesPerTick { get; set; } = 16;
    public int UnloadHysteresisChunks { get; set; } = 2;
    public int MaxDirtyRemeshesPerFrame { get; set; } = 4;
    public float RemeshDispatchBudgetMs { get; set; } = 1.5f;

    // Rendering & optimization settings (driven by engine.toml [graphics] & [performance])
    public bool SmoothTerrainNormals { get; set; } = true;
    public TextureFilter TextureFilterMode { get; set; } = TextureFilter.Anisotropic4X;
    public bool GenerateMipmaps { get; set; } = true;
    public bool EnableLightingShader { get; set; } = true;
    public bool FogEnabled { get; set; } = true;
    public float FogStartRatio { get; set; } = 0.68f;
    public float FogEndRatio { get; set; } = 0.98f;
    public bool EnableFrustumCulling { get; set; } = true;
    public bool ShowWater { get; set; } = true;
    public bool FoliageEnabled { get; set; } = true;
    public int FoliageDistanceChunks { get; set; } = 5;
    public float FoliageDensity { get; set; } = 1.0f;
    public bool EnableFluidSimulation { get; set; } = true;

    public float ChunkWorldSize => ChunkResolution * CellSize * ChunkWorldSizeMultiplier;
    public bool IsMultiChunkStreamingEnabled => _multiChunkStreamingEnabled;
    public bool IsTerrainShaderActive => EnableLightingShader && _terrainShader.IsReady;
    internal ViewFrustum? EntityRenderFrustum { get; private set; }
    internal long ShadowGeometryRevision { get; private set; }
    private float FoliageFadeEnd => MathF.Max(ChunkWorldSize * Math.Max(1, FoliageDistanceChunks), 24f) * 0.98f;
    public bool HasVoxelWaterEnabled => ShowWater && ContentRegistry is not null && ContentRegistry.TryGetBlock("water", out _);

    public int ActiveChunkCount => _chunkRenderBuckets.Count;
    public int VisibleChunkCount { get; private set; }
    public int VisibleTriangleCount { get; private set; }
    public int VisibleDrawCallCount { get; private set; }
    internal int VoxelEntityDrawCalls { get; set; }
    public int AtlasTileCount => _terrainAtlas.TileCount;
    public int LoadedChunkWorldCount => _chunkWorlds.Count;
    public int PendingLoadCount => _pendingLoads.Count;
    public int PendingUploadCount => _meshPayloads.Count;
    public int UndoCount => _undoStack.Count;
    public int RedoCount => _redoStack.Count;

    public readonly record struct WorldWarmupProgress(
        bool PlayerChunkLoaded,
        int LoadedChunks,
        int TargetChunks,
        int PendingLoads,
        int PendingUploads,
        float Progress01,
        bool IsReady);

    public WorldWarmupProgress GetWarmupProgress(Vector3 focusPos, int maxRadius = 8)
    {
        if (!_multiChunkStreamingEnabled)
            return new WorldWarmupProgress(true, 1, 1, 0, 0, 1f, true);

        float chunkSize = ChunkWorldSize;
        var focusCoord = OctreeChunkCoord.FromWorldPosition(focusPos, chunkSize);
        int radius = Math.Clamp(Math.Min(LoadRadius, maxRadius), 1, Math.Max(1, LoadRadius));
        int minY = ClampVerticalStreaming ? MinStreamChunkY : focusCoord.Y - radius;
        int maxY = ClampVerticalStreaming ? MaxStreamChunkY : focusCoord.Y + radius;
        bool smartVerticalBand = _multiChunkStreamingEnabled && (maxY - minY) > 5 && _streamBiomeCatalog is not null;

        int focusBandMin = Math.Clamp(focusCoord.Y - 2, minY, maxY);
        int focusBandMax = Math.Clamp(focusCoord.Y + 2, minY, maxY);
        int seaChunkY = Math.Clamp((int)MathF.Floor(OctreeBiomeTerrainGenerator.SeaLevel / chunkSize), minY, maxY);

        int targetChunks = 0;
        int loadedChunks = 0;
        for (int x = -radius; x <= radius; x++)
        {
            for (int z = -radius; z <= radius; z++)
            {
                if ((x * x) + (z * z) > (radius * radius) + 1)
                    continue;

                int colMinY = minY;
                int colMaxY = maxY;
                if (smartVerticalBand)
                {
                    int colChunkX = focusCoord.X + x;
                    int colChunkZ = focusCoord.Z + z;
                    int surfaceChunkY = GetCachedColumnSurfaceChunkY(colChunkX, colChunkZ, chunkSize, minY, maxY);
                    int waterOrSurfMin = Math.Min(surfaceChunkY, seaChunkY) - 1;
                    int waterOrSurfMax = Math.Max(surfaceChunkY, seaChunkY) + 1;
                    bool nearPlayer = (x * x) + (z * z) <= 9;
                    colMinY = Math.Clamp(nearPlayer ? Math.Min(waterOrSurfMin, focusBandMin) : waterOrSurfMin, minY, maxY);
                    colMaxY = Math.Clamp(nearPlayer ? Math.Max(waterOrSurfMax, focusBandMax) : waterOrSurfMax, minY, maxY);
                }

                for (int y = colMinY; y <= colMaxY; y++)
                {
                    targetChunks++;
                    var coord = new OctreeChunkCoord(focusCoord.X + x, y, focusCoord.Z + z);
                    if (_streamingState.TryGetChunk(coord, out var rec) && rec.State == ChunkLifecycleState.Active)
                        loadedChunks++;
                }
            }
        }

        bool realGen = _multiChunkStreamingEnabled
            && _streamBiomeCatalog is not null
            && _streamTemplateCatalog is not null;
        var playerCoord = new OctreeChunkCoord(focusCoord.X, Math.Clamp(focusCoord.Y, minY, maxY), focusCoord.Z);
        bool playerStateActive = _streamingState.TryGetChunk(playerCoord, out var playerRec)
            && playerRec.State == ChunkLifecycleState.Active;
        bool playerChunkLoaded = !realGen
            ? playerStateActive
            : (_chunkWorlds.ContainsKey(playerCoord) && playerStateActive);

        float progress01 = targetChunks > 0 ? Math.Clamp((float)loadedChunks / targetChunks, 0f, 1f) : 1f;
        bool isReady = playerChunkLoaded && (targetChunks == 0 || loadedChunks >= targetChunks);
        return new WorldWarmupProgress(playerChunkLoaded, loadedChunks, targetChunks, PendingLoadCount, PendingUploadCount, progress01, isReady);
    }

    public int LoadedVertexCount
    {
        get
        {
            int total = 0;
            foreach (var b in _chunkRenderBuckets.Values)
                total += b.VertexCount;
            if (total == 0 && _lastMesh is not null)
                total = _lastMesh.TotalVertexCount;
            return total;
        }
    }

    public int LoadedTriangleCount
    {
        get
        {
            int total = 0;
            foreach (var b in _chunkRenderBuckets.Values)
                total += b.TriangleCount;
            if (total == 0 && _lastMesh is not null)
                total = _lastMesh.TotalTriangleCount;
            return total;
        }
    }

    public bool DebugColorByLeafDepth
    {
        get => _debugColorByLeafDepth;
        set
        {
            if (_debugColorByLeafDepth == value)
                return;
            _debugColorByLeafDepth = value;
            MarkMeshDirty();
            MarkAllLoadedChunksDirty();
        }
    }

    private IBiomeProvider _biomeProvider = NoOpBiomeProvider.Instance;
    public IBiomeProvider BiomeProvider
    {
        get => _biomeProvider;
        set
        {
            if (_biomeProvider == value) return;
            _biomeProvider = value;
            _terrainColumns = new();
            _columnSurfaceChunkYCache.Clear();
        }
    }
    public string CurrentBiome { get; private set; } = "Plains";
    public string LastGenerationHash { get; private set; } = string.Empty;
    public int LastGenerationAppliedCommandCount { get; private set; }

    public void ApplyEngineSettings(EngineSettings settings)
    {
        if (settings is null) return;
        LoadRadius = settings.RenderDistance;
        SmoothTerrainNormals = settings.SmoothTerrainNormals;
        TextureFilterMode = settings.TextureFilter;
        GenerateMipmaps = settings.GenerateMipmaps;
        EnableLightingShader = settings.EnableLightingShader;
        _terrainShader.ConfigureQuality(settings.TerrainShadowTaps, settings.TerrainMacroVariation);
        _instancedTerrainShader.ConfigureQuality(settings.TerrainShadowTaps, settings.TerrainMacroVariation);
        FogEnabled = settings.FogEnabled;
        FogStartRatio = settings.FogStartRatio;
        FogEndRatio = settings.FogEndRatio;
        EnableFrustumCulling = settings.FrustumCulling;
        ShowWater = settings.ShowWater;
        FoliageEnabled = settings.FoliageEnabled;
        FoliageDistanceChunks = settings.FoliageDistance;
        FoliageDensity = settings.FoliageDensity;
        EnableFluidSimulation = !_remoteAuthority && settings.SimulationEnabled;
        _voxelSim.Enabled = EnableFluidSimulation;
        _voxelSim.SimulationRadius = settings.SimulationRadius;
        _voxelSim.MaxUpdatesPerTick = settings.SimulationMaxUpdatesPerTick;
        _voxelSim.BudgetMs = settings.SimulationBudgetMs;
        MaxChunkLoadsPerTick = settings.ChunkLoadsPerTick;
        MaxChunkUnloadsPerTick = settings.ChunkUnloadsPerTick;
        MaxGpuUploadsPerTick = settings.ChunkGpuUploadsPerTick;
        MaxGpuUnloadsPerTick = settings.ChunkGpuUnloadsPerTick;
        MaxBackgroundLoadSchedulesPerTick = settings.ChunkBackgroundSchedulesPerTick;
        MaxBackgroundUnloadSchedulesPerTick = settings.ChunkBackgroundSchedulesPerTick;
        UnloadHysteresisChunks = settings.UnloadHysteresisChunks;
        MaxDirtyRemeshesPerFrame = settings.MaxDirtyRemeshesPerFrame;
    }

    public void ConfigureStreamingWorld(
        IReadOnlyDictionary<string, BiomeAssetDefinition> biomeCatalog,
        TemplateCatalog templateCatalog,
        int worldSeed,
        int chunkDepth = 4,
        StampCatalog? stampCatalog = null)
    {
        if (biomeCatalog is null || biomeCatalog.Count == 0)
            return;

        _streamBiomeCatalog = CloneBiomeCatalog(biomeCatalog);
        _streamTemplateCatalog = templateCatalog ?? new TemplateCatalog();
        _streamStampCatalog = stampCatalog ?? StampCatalog.Empty;
        _streamWorldSeed = worldSeed;
        _streamChunkDepth = Math.Clamp(chunkDepth, 2, 6);
        ChunkResolution = 1 << _streamChunkDepth;
        _columnSurfaceChunkYCache.Clear();
        _terrainColumns = new();
        _lastStreamInterest.Clear();
        _streamHasPendingWork = true;
        _multiChunkStreamingEnabled = true;
        _meshDirty = false;
    }

    public float SampleTerrainHeightAt(float worldX, float worldZ)
    {
        if (_streamBiomeCatalog is not null && _streamTemplateCatalog is not null)
        {
            return BiomeMacroWorld.SampleTerrain(
                worldX,
                worldZ,
                _streamWorldSeed,
                BiomeProvider,
                _streamBiomeCatalog,
                _streamTemplateCatalog,
                _streamStampCatalog).Height;
        }

        return OctreeBiomeTerrainGenerator.SeaLevel + 2f;
    }

    public void SampleTerrainSurfaceAt(float worldX, float worldZ, out float height, out float slope, out string biomeName)
    {
        biomeName = BiomeProvider.GetBiomeAt(worldX, worldZ);
        height = SampleTerrainHeightAt(worldX, worldZ);
        slope = SampleTerrainSlopeAt(worldX, worldZ);
    }

    internal float SampleTerrainSlopeAt(float worldX, float worldZ)
    {
        float hx = SampleTerrainHeightAt(worldX + 1f, worldZ) - SampleTerrainHeightAt(worldX - 1f, worldZ);
        float hz = SampleTerrainHeightAt(worldX, worldZ + 1f) - SampleTerrainHeightAt(worldX, worldZ - 1f);
        return MathF.Sqrt((hx * hx) + (hz * hz)) * 0.5f;
    }

    private readonly Vector4[] _lightPosRadiusScratch = new Vector4[AtmosphereManager.AbsoluteMaxPointLights];
    private readonly Vector4[] _lightColorIntensityScratch = new Vector4[AtmosphereManager.AbsoluteMaxPointLights];

    public void SetTerrainAlphaCutoff(float cutoff)
    {
        if (EnableLightingShader && _terrainShader.IsReady)
            _terrainShader.SetAlphaCutoff(cutoff);
    }

    internal void SetTerrainFluidPass(bool enabled, float elapsedTime)
    {
        if (EnableLightingShader && _terrainShader.IsReady)
            _terrainShader.SetFluidPass(enabled, elapsedTime);
    }

    internal void SetPropAlphaCutoff(float cutoff)
    {
        SetTerrainAlphaCutoff(cutoff);
        _instancedTerrainShader.SetAlphaCutoff(cutoff);
    }

    internal bool TryGetInstancedMaterial(Material original, out Material material)
    {
        material = original;
        if (!_instancedTerrainShader.IsReady || original.Shader.Id != _terrainShader.Shader.Id)
            return false;
        material.Shader = _instancedTerrainShader.Shader;
        return true;
    }

    public void UpdateLighting(Vector3 cameraPosition, Vector3 sunDirection, Color fogColor)
    {
        var fallback = new AtmosphereManager().Evaluate() with
        {
            SunDirection = sunDirection.LengthSquared() > 1e-6f ? Vector3.Normalize(sunDirection) : Vector3.Normalize(new Vector3(0.48f, 0.78f, 0.40f)),
            FogColor = new Vector3(fogColor.R / 255f, fogColor.G / 255f, fogColor.B / 255f),
            FogEnabled = FogEnabled,
            FogStartRatio = FogStartRatio,
            FogEndRatio = FogEndRatio,
            ShadowsEnabled = false,
        };
        UpdateAtmosphere(cameraPosition, fallback, null, null);
    }

    public void UpdateAtmosphere(
        Vector3 cameraPosition,
        in AtmosphereSnapshot atmo,
        ShadowMapRenderer? shadowMap,
        PointLightManager? pointLights)
    {
        // Always sync the streamer's FogEnabled flag to the resolved atmosphere state so runtime
        // `fog on` / Atmosphere.SetFog overrides startup `fog_enabled = false` cleanly.
        FogEnabled = atmo.FogEnabled;

        if (!Raylib.IsWindowReady())
            return;

        float viewDist = MathF.Max(ChunkWorldSize * Math.Max(2, LoadRadius), 48f);
        bool fogOn = atmo.FogEnabled;
        float fogStart = fogOn ? viewDist * atmo.FogStartRatio : 100000f;
        float fogEnd = fogOn ? viewDist * atmo.FogEndRatio : 200000f;

        int lightCount = pointLights is not null
            ? pointLights.CollectNearest(
                cameraPosition,
                atmo.MaxPointLights,
                atmo.PointLightDistance,
                _lightPosRadiusScratch,
                _lightColorIntensityScratch)
            : 0;

        if (EnableLightingShader)
        {
            if (!_terrainShader.IsReady)
                _terrainShader.TryInitialize();
            _terrainShader.UpdateAtmosphereUniforms(
                cameraPosition,
                atmo,
                fogStart,
                fogEnd,
                shadowMap,
                lightCount,
                _lightPosRadiusScratch,
                _lightColorIntensityScratch);
            if (_instancedTerrainShader.TryInitialize())
                _instancedTerrainShader.UpdateAtmosphereUniforms(cameraPosition, atmo, fogStart, fogEnd,
                    shadowMap, lightCount, _lightPosRadiusScratch, _lightColorIntensityScratch);
        }

        if (FoliageEnabled)
        {
            if (!_foliageShader.IsReady)
                _foliageShader.TryInitialize();
            float foliageMaxDist = MathF.Max(ChunkWorldSize * Math.Max(1, FoliageDistanceChunks), 24f);
            _foliageShader.UpdateAtmosphereUniforms(
                cameraPosition,
                atmo,
                fogStart,
                fogEnd,
                _elapsedTime,
                fadeStart: foliageMaxDist * 0.65f,
                fadeEnd: FoliageFadeEnd,
                shadowMap,
                lightCount,
                _lightPosRadiusScratch,
                _lightColorIntensityScratch);
        }
    }

    /// <summary>
    /// Renders only chunks within <paramref name="shadowDistance"/> of <paramref name="shadowCenter"/>
    /// into the directional shadow depth map (decoupled from terrain <see cref="LoadRadius"/>).
    /// Opaque geometry runs depth-only; cutout geometry runs double-sided alpha-tested depth so
    /// grates, fences, and canopies cast accurate dappled shadows.
    /// </summary>
    public int DrawShadowPass(ShadowMapRenderer shadowMap, Vector3 shadowCenter, float shadowDistance)
    {
        if (!_multiChunkStreamingEnabled || _chunkRenderBuckets.Count == 0)
            return 0;

        int drawCalls = 0;
        float size = ChunkWorldSize;
        float halfSize = size * 0.5f;
        float maxReach = shadowDistance + (size * 0.9f);
        float maxReachSq = maxReach * maxReach;

        var opaqueMat = shadowMap.OpaqueDepthMaterial;
        bool hasAtlas = EnsureAtlasMaterialReady();
        var atlasTex = hasAtlas ? _terrainAtlas.Texture : default;

        _shadowBuckets.Clear();
        foreach (var kv in _chunkRenderBuckets)
        {
            var origin = kv.Key.ToWorldOrigin(size);
            float dx = (origin.X + halfSize) - shadowCenter.X;
            float dz = (origin.Z + halfSize) - shadowCenter.Z;
            if ((dx * dx) + (dz * dz) > maxReachSq)
                continue;

            if (kv.Value.HasShadowGeometry && shadowMap.IntersectsLightVolume(kv.Value.ShadowMin, kv.Value.ShadowMax))
                _shadowBuckets.Add(kv.Value);
        }

        // Pass 1: Opaque terrain meshes (fast depth-only, no texture fetch)
        shadowMap.SetAlphaCutoff(0.0f);
        foreach (var bucket in _shadowBuckets)
            drawCalls += bucket.DrawOpaqueShadowDepth(opaqueMat);

        // Pass 2: Cutout meshes (double-sided alpha-tested depth)
        Rlgl.DisableBackfaceCulling();
        shadowMap.SetAlphaCutoff(0.45f);
        foreach (var bucket in _shadowBuckets)
            drawCalls += bucket.DrawCutoutShadowDepth(shadowMap, hasAtlas, atlasTex);
        _shadowBuckets.Clear();
        Rlgl.EnableBackfaceCulling();
        shadowMap.SetAlphaCutoff(0.0f);

        return drawCalls;
    }

    public void UpdateFrustumVisibility(Camera3D camera, float aspect, float entityNearClip = 0.1f, float entityFarClip = 1000f)
    {
        int visibleChunks = 0;
        int visibleTris = 0;

        float farClip = MathF.Max(ChunkWorldSize * (LoadRadius + 4), 256f);
        ViewFrustum frustum = EnableFrustumCulling
            ? ViewFrustum.FromCamera(camera, aspect, nearDist: 0.1f, farDist: farClip)
            : default;
        EntityRenderFrustum = EnableFrustumCulling
            ? ViewFrustum.FromCamera(camera, aspect, entityNearClip, entityFarClip)
            : null;

        float size = ChunkWorldSize;
        var pad = new Vector3(1.25f);
        float foliageMaxDistSq = FoliageFadeEnd * FoliageFadeEnd;
        float fallbackFoliageDistSq = MathF.Pow(size * (Math.Max(1, FoliageDistanceChunks) + 0.75f), 2f);

        foreach (var kv in _chunkRenderBuckets)
        {
            var bucket = kv.Value;
            var origin = kv.Key.ToWorldOrigin(size);
            var min = origin - pad;
            var max = origin + new Vector3(size) + pad;

            bool vis = !EnableFrustumCulling || frustum.IntersectsAabb(min, max);
            bucket.IsVisibleThisFrame = vis;
            if (vis)
            {
                bucket.FoliageVisibleThisFrame = FoliageEnabled && bucket.FoliageTriangleCount > 0
                    && (_foliageShader.IsReady
                        ? Vector3.DistanceSquared(camera.Position, Vector3.Clamp(camera.Position, bucket.FoliageMin, bucket.FoliageMax)) <= foliageMaxDistSq
                        : Vector2.DistanceSquared(new(camera.Position.X, camera.Position.Z), new(origin.X + (size * 0.5f), origin.Z + (size * 0.5f)))
                            <= fallbackFoliageDistSq);
                visibleChunks++;
                visibleTris += bucket.TriangleCount + (bucket.FoliageVisibleThisFrame ? bucket.FoliageTriangleCount : 0);
            }
            else
            {
                bucket.FoliageVisibleThisFrame = false;
            }
        }

        VisibleChunkCount = visibleChunks;
        VisibleTriangleCount = visibleTris;
    }

    public override void Update(float dt)
    {
        float safeWorldDt = Math.Clamp(dt, 0f, 5f);
        _elapsedTime += safeWorldDt;
        WorldTimeSeconds += safeWorldDt;
        PumpGenerationApply();
        CurrentBiome = BiomeProvider.GetBiomeAt(FocusPosition.X, FocusPosition.Z);

        if (!_multiChunkStreamingEnabled)
        {
            RemeshAndAttach(CellSize);
        }

        long tSim = System.Diagnostics.Stopwatch.GetTimestamp();
        if (EnableFluidSimulation && _voxelSim.Enabled && ContentRegistry is not null)
        {
            CollectVoxelSimulationInterests(_voxelSimInterests);
            _voxelSim.Tick(dt, CollectionsMarshal.AsSpan(_voxelSimInterests), this, ContentRegistry);
        }
        long tRemesh = System.Diagnostics.Stopwatch.GetTimestamp();
        LastSimTickMs = System.Diagnostics.Stopwatch.GetElapsedTime(tSim, tRemesh).TotalMilliseconds;

        PumpDirtyChunkRemeshes();
        long tStream = System.Diagnostics.Stopwatch.GetTimestamp();
        LastRemeshDispatchMs = System.Diagnostics.Stopwatch.GetElapsedTime(tRemesh, tStream).TotalMilliseconds;

        EnqueueStreamingRequests(dt);
        long tGpuUp = System.Diagnostics.Stopwatch.GetTimestamp();
        LastStreamEnqueueMs = System.Diagnostics.Stopwatch.GetElapsedTime(tStream, tGpuUp).TotalMilliseconds;

        PumpGpuUploads();
        long tGpuUn = System.Diagnostics.Stopwatch.GetTimestamp();
        LastGpuUploadMs = System.Diagnostics.Stopwatch.GetElapsedTime(tGpuUp, tGpuUn).TotalMilliseconds;

        PumpGpuUnloads();
        LastGpuUnloadMs = System.Diagnostics.Stopwatch.GetElapsedTime(tGpuUn).TotalMilliseconds;
        base.Update(dt);
    }

    protected override void OnDrawInternal(float dt)
    {
        int drawCalls = 0;

        if (_multiChunkStreamingEnabled && _chunkRenderBuckets.Count > 0)
        {
            bool useAtlas = EnsureAtlasMaterialReady();

            // Pass 1: Opaque terrain & layered blocks (1 batched atlas draw call per chunk!)
            SetTerrainAlphaCutoff(0.0f);
            foreach (var bucket in _chunkRenderBuckets.Values)
            {
                if (!bucket.IsVisibleThisFrame) continue;
                if (useAtlas)
                    drawCalls += bucket.DrawAtlasOpaque(_atlasMaterial);
                drawCalls += bucket.DrawOpaque();
            }

            // Pass 2: Cutout blocks (leaves/glass) & Wind-swaying billboard foliage (double-sided alpha-cutout)
            Rlgl.DisableBackfaceCulling();
            SetTerrainAlphaCutoff(0.45f);
            foreach (var bucket in _chunkRenderBuckets.Values)
            {
                if (!bucket.IsVisibleThisFrame) continue;
                if (useAtlas)
                    drawCalls += bucket.DrawAtlasCutout(_atlasMaterial);
                drawCalls += bucket.DrawCutout();
                if (bucket.FoliageVisibleThisFrame)
                    drawCalls += bucket.DrawFoliage();
            }
            Rlgl.EnableBackfaceCulling();

            // Pass 3: Translucent voxel fluids (water/lava) blended cleanly over opaque seabed & foliage
            if (ShowWater)
            {
                Rlgl.DisableBackfaceCulling();
                Rlgl.DisableDepthMask();
                SetTerrainAlphaCutoff(0.02f);
                SetTerrainFluidPass(true, _elapsedTime);
                foreach (var bucket in _chunkRenderBuckets.Values)
                {
                    if (!bucket.IsVisibleThisFrame) continue;
                    if (useAtlas)
                        drawCalls += bucket.DrawAtlasTranslucent(_atlasMaterial);
                    drawCalls += bucket.DrawTranslucent();
                }
                SetTerrainFluidPass(false, _elapsedTime);
                Rlgl.EnableDepthMask();
                Rlgl.EnableBackfaceCulling();
            }

            SetTerrainAlphaCutoff(0.0f);
        }

        VisibleDrawCallCount = drawCalls;
        base.OnDrawInternal(dt);
    }

    private unsafe bool EnsureAtlasMaterialReady()
    {
        if (!Raylib.IsWindowReady() || _terrainAtlas.TileCount == 0 || !EnableLightingShader || !_terrainShader.IsReady)
            return false;

        _terrainAtlas.FlushToGpu(GenerateMipmaps, TextureFilterMode);
        if (!_terrainAtlas.IsReady)
            return false;

        if (!_atlasMaterialInitialized)
        {
            _atlasMaterial = Raylib.LoadMaterialDefault();
            _atlasMaterialInitialized = true;
        }

        _atlasMaterial.Shader = _terrainShader.Shader;
        if (_atlasMaterial.Maps != null)
        {
            _atlasMaterial.Maps[(int)MaterialMapIndex.Albedo].Texture = _terrainAtlas.Texture;
            _atlasMaterial.Maps[(int)MaterialMapIndex.Albedo].Color = Color.White;
        }

        return true;
    }

    public readonly record struct VoxelGpuMeshEntry(
        Mesh Mesh,
        Material Material,
        bool UsesAtlas,
        VoxelOpacity Opacity = VoxelOpacity.Opaque);

    /// <summary>
    /// Ensures the shared terrain atlas texture & lighting shader material are current and returns it for drawing.
    /// </summary>
    public bool TryGetAtlasMaterial(out Material material)
    {
        if (EnsureAtlasMaterialReady())
        {
            material = _atlasMaterial;
            return true;
        }
        material = default;
        return false;
    }

    /// <summary>
    /// Ensures a single shared lit material for vertex-colored 3D models (.obj/.gltf/.glb)
    /// using the engine's TerrainLightingShader (directional sun, shadow map, atmospheric fog).
    /// </summary>
    public unsafe bool TryGetVertexColorLitMaterial(out Material material)
    {
        if (!Raylib.IsWindowReady())
        {
            material = default;
            return false;
        }

        if (!_vertexColorLitMaterialInitialized)
        {
            _vertexColorLitMaterial = Raylib.LoadMaterialDefault();
            _vertexColorLitMaterialInitialized = true;
        }

        if (EnableLightingShader && !_terrainShader.IsReady)
            _terrainShader.TryInitialize();

        if (EnableLightingShader && _terrainShader.IsReady)
            _vertexColorLitMaterial.Shader = _terrainShader.Shader;

        if (_vertexColorLitMaterial.Maps != null)
            _vertexColorLitMaterial.Maps[(int)MaterialMapIndex.Albedo].Color = Color.White;

        material = _vertexColorLitMaterial;
        return true;
    }

    /// <summary>
    /// Uploads an arbitrary local octree MeshResult (e.g., from a voxel-backed EntityNode or VoxelGrid)
    /// into GPU meshes sharing this streamer's TerrainTextureAtlas and TerrainLightingShader.
    /// </summary>
    public List<VoxelGpuMeshEntry> BuildGpuMeshesForOctree(OctreeMesher.MeshResult meshResult)
    {
        var results = new List<VoxelGpuMeshEntry>();
        if (meshResult is null || meshResult.VerticesByMaterial.Count == 0 || !Raylib.IsWindowReady())
            return results;

        if (EnableLightingShader && !_terrainShader.IsReady)
            _terrainShader.TryInitialize();

        bool canUseAtlasBatching = EnableLightingShader && _terrainShader.IsReady && ContentRegistry is not null;
        if (canUseAtlasBatching)
        {
            var opaquePassMats = new List<(string Key, int TileId, Color Tint)>();
            var cutoutPassMats = new List<(string Key, int TileId, Color Tint)>();
            var translucentPassMats = new List<(string Key, int TileId, Color Tint)>();
            var fallbackMats = new List<string>();

            foreach (var material in meshResult.VerticesByMaterial.Keys.OrderBy(static m => m, StringComparer.Ordinal))
            {
                var opacity = meshResult.OpacityByMaterial.TryGetValue(material, out var op) ? op : VoxelOpacity.Opaque;
                if (_terrainAtlas.TryGetOrAddTile(material, _textureCompositor, ContentRegistry, out int tileId))
                {
                    if (meshResult.BlendMaterialsByMaterial.TryGetValue(material, out var blendMats))
                    {
                        for (int i = 0; i < blendMats.Count; i++)
                        {
                            var bm = blendMats[i];
                            if (!string.IsNullOrWhiteSpace(bm) && !_terrainAtlas.TryGetTileIndex(bm, out _))
                                _terrainAtlas.TryGetOrAddTile(bm, _textureCompositor, ContentRegistry, out _);
                        }
                    }

                    var tint = ResolveAtlasVertexTint(material, opacity);
                    if (opacity == VoxelOpacity.Cutout) cutoutPassMats.Add((material, tileId, tint));
                    else if (opacity == VoxelOpacity.Translucent) translucentPassMats.Add((material, tileId, tint));
                    else opaquePassMats.Add((material, tileId, tint));
                }
                else
                {
                    fallbackMats.Add(material);
                }
            }

            if (opaquePassMats.Count > 0 && TryBuildBatchedAtlasMeshes(meshResult, opaquePassMats, null, out var opaqueMeshes))
                foreach (var m in opaqueMeshes) results.Add(new VoxelGpuMeshEntry(m, default, UsesAtlas: true, VoxelOpacity.Opaque));
            if (cutoutPassMats.Count > 0 && TryBuildBatchedAtlasMeshes(meshResult, cutoutPassMats, null, out var cutoutMeshes))
                foreach (var m in cutoutMeshes) results.Add(new VoxelGpuMeshEntry(m, default, UsesAtlas: true, VoxelOpacity.Cutout));
            if (translucentPassMats.Count > 0 && TryBuildBatchedAtlasMeshes(meshResult, translucentPassMats, null, out var translucentMeshes))
                foreach (var m in translucentMeshes) results.Add(new VoxelGpuMeshEntry(m, default, UsesAtlas: true, VoxelOpacity.Translucent));

            for (int f = 0; f < fallbackMats.Count; f++)
            {
                var material = fallbackMats[f];
                var opacity = meshResult.OpacityByMaterial.TryGetValue(material, out var op) ? op : VoxelOpacity.Opaque;
                var gpuMat = GetOrCreateMaterial(material);
                var tint = ResolveMaterialVertexColor(material, opacity);
                if (TryBuildRaylibMeshesForMaterial(meshResult, material, tint, null, out var meshes))
                    foreach (var m in meshes) results.Add(new VoxelGpuMeshEntry(m, gpuMat, UsesAtlas: false, opacity));
            }
        }
        else
        {
            foreach (var material in meshResult.VerticesByMaterial.Keys.OrderBy(static m => m, StringComparer.Ordinal))
            {
                var opacity = meshResult.OpacityByMaterial.TryGetValue(material, out var op) ? op : VoxelOpacity.Opaque;
                var gpuMat = GetOrCreateMaterial(material);
                var tint = ResolveMaterialVertexColor(material, opacity);
                if (TryBuildRaylibMeshesForMaterial(meshResult, material, tint, null, out var meshes))
                    foreach (var m in meshes) results.Add(new VoxelGpuMeshEntry(m, gpuMat, UsesAtlas: false, opacity));
            }
        }

        return results;
    }

    public void RemeshAndAttach(float cellSize = 1f)
    {
        if (!_meshDirty) return;
        _meshDirty = false;

        if (!Raylib.IsWindowReady())
            return;

        bool smoothNormals = SmoothTerrainNormals;
        _lastMesh = OctreeMesher.GenerateMesh(
            EditableWorld.Root,
            origin: Vector3.Zero,
            size: cellSize * ChunkResolution,
            depth: 0,
            smoothFacePredicate: face => smoothNormals && face == OctreeFace.Top,
            contentRegistry: ContentRegistry);

        if (_meshRootNode == null)
        {
            _meshRootNode = new Node { Name = "OctreeMeshRoot" };
            AddChild(_meshRootNode);
        }

        if (_lastMesh is null)
            return;

        Func<Vector3, Color>? vertexColorResolver = null;
        if (DebugColorByLeafDepth)
        {
            int maxLeafDepth = Math.Max(1, ComputeMaxLeafDepth(EditableWorld.Root, depth: 0));
            float worldSize = cellSize * ChunkResolution;
            vertexColorResolver = p => ResolveDepthDebugColor(EditableWorld.Root, Vector3.Zero, worldSize, p, maxLeafDepth);
        }

        UploadMeshResultToSingleMap(_lastMesh, _meshRootNode, _materialMeshNodes, "OctreeMesh", vertexColorResolver);
    }

    private long _replicationRootRevision;
    public void MarkMeshDirty() { _meshDirty = true; _replicationRootRevision++; }

    public void MarkAllLoadedChunksDirty()
    {
        foreach (var coord in _chunkRenderBuckets.Keys)
            MarkChunkDirty(coord, contentChanged: false);
    }

    public void RegisterChunkWorldForStreaming(OctreeChunkCoord coord, EditableOctreeWorld world)
    {
        if (world is null) return;
        _chunkWorlds[coord] = world;
    }

    /// <summary>Main-thread view for authoritative snapshots; worlds must not be mutated by the caller.</summary>
    public IReadOnlyList<(OctreeChunkCoord Coord, EditableOctreeWorld World, long Revision)> GetReplicationChunks()
        => _multiChunkStreamingEnabled
            ? _chunkWorlds.Select(p => (p.Key, p.Value, _chunkContentRevisions.GetValueOrDefault(p.Key))).ToArray()
            : [(new OctreeChunkCoord(0, 0, 0), EditableWorld, _replicationRootRevision)];

    /// <summary>Install authoritative data without content callbacks or local save mutations.</summary>
    public void ApplyReplicatedChunk(OctreeChunkCoord coord, EditableOctreeWorld world)
    {
        if (!_multiChunkStreamingEnabled)
        {
            EditableWorld.TryRestoreNode(new OctreeNodePath([]), world.Root, out _);
            MarkMeshDirty();
            return;
        }
        if (!_chunkWorlds.ContainsKey(coord)) return;
        _remeshInFlight.Remove(coord);
        _chunkWorlds[coord] = world;
        MarkEditedRegionDirty(coord, coord.ToWorldOrigin(ChunkWorldSize), ChunkWorldSize);
    }

    public void MarkChunkDirty(OctreeChunkCoord coord, bool contentChanged = true)
    {
        if (_chunkWorlds.ContainsKey(coord))
        {
            _chunkRevisions.AddOrUpdate(coord, 1, static (_, prev) => prev + 1);
            if (contentChanged) _chunkContentRevisions.AddOrUpdate(coord, 1, static (_, prev) => prev + 1);
            _dirtyChunks.Add(coord);
        }
    }

    public OctreeEditCommandResult ApplyEditCommand(IOctreeEditCommand command)
    {
        if (command is null) throw new ArgumentNullException(nameof(command));
        var result = EditableWorld.Execute(command);
        if (result.Success)
            MarkMeshDirty();
        return result;
    }

    public string ComputeEditorStateHash()
        => EditableWorld.ComputeDeterministicStateHash();

    // ==================== Voxel Inspection, Collider Queries & Generic Fluid Simulation Helpers ====================

    public bool IsChunkLoadedAt(Vector3 worldPoint)
    {
        if (!_multiChunkStreamingEnabled)
            return true;

        var coord = OctreeChunkCoord.FromWorldPosition(worldPoint, ChunkWorldSize);
        return _chunkWorlds.ContainsKey(coord);
    }

    public bool IsChunkActiveAt(Vector3 worldPoint)
    {
        if (!_multiChunkStreamingEnabled)
            return true;

        var coord = OctreeChunkCoord.FromWorldPosition(worldPoint, ChunkWorldSize);
        return _streamingState.TryGetChunk(coord, out var record)
            && record.State == ChunkLifecycleState.Active;
    }

    /// <summary>
    /// Verifies that every chunk intersecting the collider body box plus 1.5m beneath feet
    /// is present in <see cref="_chunkWorlds"/> before player gravity or movement steps run.
    /// </summary>
    public bool AreCollisionChunksLoadedAt(Vector3 feetPosition, float radius, float height)
    {
        if (!_multiChunkStreamingEnabled)
            return true;

        if (!float.IsFinite(feetPosition.X) || !float.IsFinite(feetPosition.Y) || !float.IsFinite(feetPosition.Z))
            return false;

        float chunkSize = ChunkWorldSize;
        if (chunkSize <= 0f)
            return false;

        float padXZ = MathF.Max(0.25f, radius) + 0.5f;
        float safeHeight = MathF.Max(0.5f, height);

        var minCorner = new Vector3(feetPosition.X - padXZ, feetPosition.Y - 1.5f, feetPosition.Z - padXZ);
        var maxCorner = new Vector3(feetPosition.X + padXZ, feetPosition.Y + safeHeight + 0.25f, feetPosition.Z + padXZ);

        var minCoord = OctreeChunkCoord.FromWorldPosition(minCorner, chunkSize);
        var maxCoord = OctreeChunkCoord.FromWorldPosition(maxCorner, chunkSize);

        int minY = ClampVerticalStreaming ? Math.Clamp(minCoord.Y, MinStreamChunkY, MaxStreamChunkY) : minCoord.Y;
        int maxY = ClampVerticalStreaming ? Math.Clamp(maxCoord.Y, MinStreamChunkY, MaxStreamChunkY) : maxCoord.Y;

        for (int cx = minCoord.X; cx <= maxCoord.X; cx++)
        {
            for (int cz = minCoord.Z; cz <= maxCoord.Z; cz++)
            {
                for (int cy = minY; cy <= maxY; cy++)
                {
                    if (!_chunkWorlds.ContainsKey(new OctreeChunkCoord(cx, cy, cz)))
                        return false;
                }
            }
        }

        return true;
    }

    private void CollectVoxelSimulationInterests(List<SimulationInterestRegion> target)
    {
        target.Clear();
        float simRadius = _voxelSim.SimulationRadius;
        if (_multiFocusPositions.Count > 0)
        {
            for (int i = 0; i < _multiFocusPositions.Count; i++)
                target.Add(new SimulationInterestRegion(_multiFocusPositions[i], simRadius));
        }
        else if (!AllowEmptyFocusIdle)
        {
            target.Add(new SimulationInterestRegion(FocusPosition, simRadius));
        }

        float chunkSize = ChunkWorldSize;
        foreach (var anchor in _anchors.Values)
        {
            var anchorCoord = OctreeChunkCoord.FromWorldPosition(anchor.Position, chunkSize);
            target.Add(new SimulationInterestRegion(
                anchor.Position,
                0f,
                IsAnchorColumn: true,
                AnchorCoord: anchorCoord,
                AnchorRadiusChunks: Math.Clamp(anchor.RadiusChunks, 0, 24)));
        }
    }

    public bool TryGetLeafAtWorldPoint(Vector3 worldPoint, out EditableOctreeNode? leaf, out Vector3 leafMin, out float leafSize)
    {
        leaf = null;
        leafMin = Vector3.Zero;
        leafSize = 1f;

        float chunkSize = ChunkWorldSize;
        var coord = _multiChunkStreamingEnabled
            ? OctreeChunkCoord.FromWorldPosition(worldPoint, chunkSize)
            : new OctreeChunkCoord(0, 0, 0);

        if (!TryGetChunkWorld(coord, out var world))
            return false;

        var origin = coord.ToWorldOrigin(chunkSize);
        leaf = FindLeafNodeWithBounds(world.Root, origin, chunkSize, worldPoint, out leafMin, out leafSize);
        return leaf is not null;
    }

    public bool TryInspectVoxelAt(int wx, int wy, int wz, out bool isSolid, out string? blockId, out byte fluidLevel)
        => TryInspectVoxelLayersAt(wx, wy, wz, out isSolid, out blockId, out _, out _, out _, out fluidLevel, out _);

    public bool TryInspectVoxelAt(int wx, int wy, int wz, out bool isSolid, out string? blockId, out byte fluidLevel, out string? submergedFluidId)
        => TryInspectVoxelLayersAt(wx, wy, wz, out isSolid, out blockId, out _, out _, out _, out fluidLevel, out submergedFluidId);

    public bool TryInspectVoxelLayersAt(
        int wx,
        int wy,
        int wz,
        out bool isSolid,
        out string? blockId,
        out string? resourceId,
        out string? coverId,
        out string? effectId,
        out byte fluidLevel,
        out string? submergedFluidId)
    {
        isSolid = false;
        blockId = null;
        resourceId = null;
        coverId = null;
        effectId = null;
        fluidLevel = 0;
        submergedFluidId = null;

        float chunkSize = ChunkWorldSize;
        var point = new Vector3(wx + 0.5f, wy + 0.5f, wz + 0.5f);
        var coord = _multiChunkStreamingEnabled
            ? OctreeChunkCoord.FromWorldPosition(point, chunkSize)
            : new OctreeChunkCoord(0, 0, 0);

        if (!TryGetChunkWorld(coord, out var world))
            return false;

        var origin = coord.ToWorldOrigin(chunkSize);
        if (point.X < origin.X || point.Y < origin.Y || point.Z < origin.Z ||
            point.X >= origin.X + chunkSize || point.Y >= origin.Y + chunkSize || point.Z >= origin.Z + chunkSize)
            return false;

        int cellDepth = _multiChunkStreamingEnabled
            ? _streamChunkDepth
            : Math.Clamp((int)MathF.Round(MathF.Log2(MathF.Max(2, ChunkResolution))), 2, 6);

        var node = world.Root;
        var min = origin;
        float currentSize = chunkSize;
        int depth = 0;

        while (node.IsInternal)
        {
            if (depth == cellDepth && HasAnyEmptyDescendant(node))
                return true;

            currentSize *= 0.5f;
            float midX = min.X + currentSize;
            float midY = min.Y + currentSize;
            float midZ = min.Z + currentSize;

            byte child = 0;
            if (point.X >= midX) { child |= 1; min.X = midX; }
            if (point.Y >= midY) { child |= 2; min.Y = midY; }
            if (point.Z >= midZ) { child |= 4; min.Z = midZ; }

            node = node.GetChildOrThrow(child);
            depth++;
        }

        isSolid = node.LeafState == OctreeCellState.Solid;
        blockId = node.BlockId;
        resourceId = node.ResourceId;
        coverId = node.CoverId;
        effectId = node.EffectId;
        fluidLevel = node.FluidLevel;
        submergedFluidId = node.SubmergedFluidId;
        return true;
    }

    private static bool HasAnyEmptyDescendant(EditableOctreeNode node)
    {
        if (!node.IsInternal)
            return node.LeafState == OctreeCellState.Empty;

        for (byte i = 0; i < 8; i++)
        {
            if (HasAnyEmptyDescendant(node.GetChildOrThrow(i)))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Fast, zero-allocation in-place traversal/subdivision to a target voxel leaf at <c>cellDepth</c>.
    /// Used by high-frequency cellular simulation mutations (which do not push to the player undo stack
    /// and must never trigger full-chunk SHA-256 hashing via <see cref="IOctreeEditCommand"/>).
    /// </summary>
    private bool TryResolveAndSubdivideVoxelLeaf(
        int wx,
        int wy,
        int wz,
        out OctreeChunkCoord coord,
        out EditableOctreeNode leaf)
    {
        leaf = null!;
        float chunkSize = ChunkWorldSize;
        var point = new Vector3(wx + 0.5f, wy + 0.5f, wz + 0.5f);
        coord = _multiChunkStreamingEnabled
            ? OctreeChunkCoord.FromWorldPosition(point, chunkSize)
            : new OctreeChunkCoord(0, 0, 0);

        if (!TryGetChunkWorld(coord, out var world))
            return false;

        var origin = coord.ToWorldOrigin(chunkSize);
        if (point.X < origin.X || point.Y < origin.Y || point.Z < origin.Z ||
            point.X >= origin.X + chunkSize || point.Y >= origin.Y + chunkSize || point.Z >= origin.Z + chunkSize)
            return false;

        int cellDepth = _multiChunkStreamingEnabled
            ? _streamChunkDepth
            : Math.Clamp((int)MathF.Round(MathF.Log2(MathF.Max(2, ChunkResolution))), 2, 6);

        var node = world.Root;
        var min = origin;
        float currentSize = chunkSize;
        for (int d = 0; d < cellDepth; d++)
        {
            if (!node.IsInternal)
                node.Subdivide();

            currentSize *= 0.5f;
            float midX = min.X + currentSize;
            float midY = min.Y + currentSize;
            float midZ = min.Z + currentSize;

            byte child = 0;
            if (point.X >= midX) { child |= 1; min.X = midX; }
            if (point.Y >= midY) { child |= 2; min.Y = midY; }
            if (point.Z >= midZ) { child |= 4; min.Z = midZ; }

            node = node.GetChildOrThrow(child);
        }

        leaf = node;
        return true;
    }

    public bool TrySetFluidVoxelAt(int wx, int wy, int wz, string fluidBlockId, byte fluidLevel)
    {
        if (!TryResolveAndSubdivideVoxelLeaf(wx, wy, wz, out var coord, out var leaf))
            return false;

        leaf.ForceLeafState(OctreeCellState.Solid);
        leaf.SetLayeredState(fluidBlockId, null, null, null, fluidLevel);

        _editedChunks.Add(coord);
        _unsavedChunks[coord] = 1;
        MarkEditedRegionDirty(coord, new Vector3(wx, wy, wz), 1f);
        return true;
    }

    public bool TrySetSolidBlockAt(int wx, int wy, int wz, string blockId)
    {
        if (!TryResolveAndSubdivideVoxelLeaf(wx, wy, wz, out var coord, out var leaf))
            return false;

        leaf.ForceLeafState(OctreeCellState.Solid);
        leaf.SetLayeredState(blockId, null, null, null, fluidLevel: 0);

        _editedChunks.Add(coord);
        _unsavedChunks[coord] = 1;
        MarkEditedRegionDirty(coord, new Vector3(wx, wy, wz), 1f);
        return true;
    }

    public bool TryClearVoxelAt(int wx, int wy, int wz)
    {
        if (!TryResolveAndSubdivideVoxelLeaf(wx, wy, wz, out var coord, out var leaf))
            return false;

        leaf.ForceLeafState(OctreeCellState.Empty);

        _editedChunks.Add(coord);
        _unsavedChunks[coord] = 1;
        MarkEditedRegionDirty(coord, new Vector3(wx, wy, wz), 1f);
        return true;
    }

    public bool TrySetVoxelCoverAt(int wx, int wy, int wz, string? coverId)
    {
        if (!TryResolveAndSubdivideVoxelLeaf(wx, wy, wz, out var coord, out var leaf))
            return false;

        leaf.SetCoverId(coverId);

        _editedChunks.Add(coord);
        _unsavedChunks[coord] = 1;
        MarkEditedRegionDirty(coord, new Vector3(wx, wy, wz), 1f);
        return true;
    }

    public bool TrySetVoxelEffectAt(int wx, int wy, int wz, string? effectId)
    {
        if (!TryResolveAndSubdivideVoxelLeaf(wx, wy, wz, out var coord, out var leaf))
            return false;

        leaf.SetEffectId(effectId);

        _editedChunks.Add(coord);
        _unsavedChunks[coord] = 1;
        MarkEditedRegionDirty(coord, new Vector3(wx, wy, wz), 1f);
        return true;
    }

    private void NotifyVoxelSimulationChanged(Vector3 worldPos)
    {
        if (!EnableFluidSimulation || !_voxelSim.Enabled)
            return;
        _voxelSim.Bind(this, ContentRegistry);
        // Schedule direct player edits immediately (delaySec: 0) so they never wait behind background updates.
        _voxelSim.ScheduleCellAndNeighbors(worldPos, delaySec: 0);
    }

    // ==================== Interactive Raycasting & Sauerbraten Layered Editing ====================

    public bool TryRaycast(
        Vector3 rayOrigin,
        Vector3 rayDirection,
        float maxDistance,
        out OctreeRaycastHit hit,
        bool ignoreFluids = false,
        bool ignoreFlowingFluids = true)
    {
        hit = default;
        float bestDist = maxDistance;
        bool found = false;

        Func<EditableOctreeNode, bool>? filter = null;
        if (ContentRegistry is not null && (ignoreFluids || ignoreFlowingFluids))
        {
            var reg = ContentRegistry;
            filter = node =>
            {
                if (!reg.TryGetBlock(node.BlockId, out var def) || !def.IsFluid)
                    return true;
                if (ignoreFluids)
                    return false;
                return node.FluidLevel == 0; // Keep fluid sources selectable/carvable, pass through thin flowing water
            };
        }

        if (_multiChunkStreamingEnabled)
        {
            float chunkSize = ChunkWorldSize;
            foreach (var kv in _chunkWorlds)
            {
                var coord = kv.Key;
                var world = kv.Value;
                var origin = coord.ToWorldOrigin(chunkSize);

                var center = origin + new Vector3(chunkSize * 0.5f);
                float maxRadius = chunkSize * 0.87f;
                if (Vector3.DistanceSquared(rayOrigin, center) > (bestDist + maxRadius) * (bestDist + maxRadius))
                    continue;

                if (OctreeRaycaster.TryRaycastOctree(world.Root, coord, origin, chunkSize, rayOrigin, rayDirection, bestDist, out var candidate, filter)
                    && candidate.Distance < bestDist)
                {
                    bestDist = candidate.Distance;
                    hit = candidate;
                    found = true;
                }
            }

            return found;
        }

        return OctreeRaycaster.TryRaycastOctree(
            EditableWorld.Root,
            new OctreeChunkCoord(0, 0, 0),
            Vector3.Zero,
            ChunkWorldSize,
            rayOrigin,
            rayDirection,
            maxDistance,
            out hit,
            filter);
    }

    public bool TryInspectHitLeaf(OctreeRaycastHit hit, out string? blockId, out string? resourceId, out string? coverId, out string? effectId)
    {
        blockId = resourceId = coverId = effectId = null;
        if (!TryGetChunkWorld(hit.ChunkCoord, out var world))
            return false;

        if (!world.TryGetNode(hit.Path, out var node, out _) || node is null || node.IsInternal)
            return false;

        blockId = node.BlockId;
        resourceId = node.ResourceId;
        coverId = node.CoverId;
        effectId = node.EffectId;
        return true;
    }

    public bool TryGetGridSelection(OctreeRaycastHit hit, int targetDepth, bool stepOutward, out GridEditSelection selection)
    {
        return OctreeRaycaster.TryComputeGridSelection(
            hit,
            ChunkWorldSize,
            targetDepth,
            stepOutward,
            _multiChunkStreamingEnabled,
            out selection);
    }

    public bool TryCarveAtGrid(OctreeRaycastHit hit, int targetDepth)
    {
        if (!TryGetGridSelection(hit, targetDepth, stepOutward: false, out var sel))
            return false;

        if (!TryGetChunkWorld(sel.ChunkCoord, out var world))
            return false;

        // Capture existing voxel layers for Lua before/after destroy hooks
        var leafBefore = FindDeepestLeafAlongPath(world.Root, sel.Path);
        string? prevBlock = leafBefore?.BlockId;
        string? prevRes = leafBefore?.ResourceId;
        string? prevCov = leafBefore?.CoverId;
        string? prevFx = leafBefore?.EffectId;
        var worldCenter = sel.CellMin + new Vector3(sel.CellSize * 0.5f);

        if (ContentRegistry is not null && prevBlock is not null)
        {
            var preCtx = new ScriptEventContext("on_before_destroy", prevBlock, prevRes, prevCov, prevFx, worldCenter, sel.Face);
            ContentRegistry.DispatchVoxelEvent("on_before_destroy", preCtx);
            if (preCtx.Cancel)
                return false;
        }

        var commands = new List<IOctreeEditCommand>(10);
        EnsurePathSubdividedCommands(world, sel.Path, commands);
        commands.Add(new SetLeafStateCommand(sel.Path, OctreeCellState.Empty));
        bool ok = ExecuteChunkCommandBatch(sel.ChunkCoord, commands, sel.CellMin, sel.CellSize);
        if (!ok)
            return false;

        if (ContentRegistry is not null && prevBlock is not null)
        {
            var postCtx = new ScriptEventContext("on_destroy", prevBlock, prevRes, prevCov, prevFx, worldCenter, sel.Face);
            ContentRegistry.DispatchVoxelEvent("on_destroy", postCtx);
        }

        NotifyVoxelSimulationChanged(worldCenter);

        return true;
    }

    public bool TryPlaceAtGrid(OctreeRaycastHit hit, int targetDepth, string materialId)
        => TryPlaceBlockAtGrid(hit, targetDepth, blockId: materialId, resourceId: null, coverId: null, effectId: null);

    public bool TryPlaceBlockAtGrid(
        OctreeRaycastHit hit,
        int targetDepth,
        string blockId,
        string? resourceId = null,
        string? coverId = null,
        string? effectId = null)
    {
        if (!TryGetGridSelection(hit, targetDepth, stepOutward: true, out var sel))
            return false;

        if (!TryGetOrCreateEditableChunk(sel.ChunkCoord, out var world))
            return false;

        string block = string.IsNullOrWhiteSpace(blockId) ? "stone" : blockId.Trim();
        var worldCenter = sel.CellMin + new Vector3(sel.CellSize * 0.5f);

        if (ContentRegistry is not null)
        {
            var preCtx = new ScriptEventContext("on_before_place", block, resourceId, coverId, effectId, worldCenter, sel.Face);
            ContentRegistry.DispatchVoxelEvent("on_before_place", preCtx);
            if (preCtx.Cancel)
                return false;
        }

        var commands = new List<IOctreeEditCommand>(18);
        EnsurePathSubdividedCommands(world, sel.Path, commands);
        commands.Add(new SetLeafStateCommand(sel.Path, OctreeCellState.Solid));
        commands.Add(new SetBlockLayersCommand(sel.Path, block, resourceId, coverId, effectId, fluidLevel: 0));

        bool ok = ExecuteChunkCommandBatch(sel.ChunkCoord, commands, sel.CellMin, sel.CellSize);
        if (!ok)
            return false;

        if (ContentRegistry is not null)
        {
            var postCtx = new ScriptEventContext("on_place", block, resourceId, coverId, effectId, worldCenter, sel.Face);
            ContentRegistry.DispatchVoxelEvent("on_place", postCtx);
        }

        // Always wake adjacent simulated cells on placement (placing fluid spreads it; placing solid dams/drains downstream fluid!)
        NotifyVoxelSimulationChanged(worldCenter);

        return true;
    }

    public bool TryCycleCoverAtGrid(OctreeRaycastHit hit, int targetDepth)
    {
        if (!TryGetGridSelection(hit, targetDepth, stepOutward: false, out var sel))
            return false;

        if (!TryGetChunkWorld(sel.ChunkCoord, out var world))
            return false;

        var commands = new List<IOctreeEditCommand>(14);
        EnsureLeafAtTargetPath(world, sel.Path, "stone", commands, out var existing);

        string?[] cycle = [null, "grass", "snow", "dry_grass"];
        int idx = 0;
        if (existing?.CoverId is not null)
        {
            for (int i = 1; i < cycle.Length; i++)
            {
                if (string.Equals(cycle[i], existing.CoverId, StringComparison.OrdinalIgnoreCase))
                {
                    idx = i;
                    break;
                }
            }
        }
        string? nextCover = cycle[(idx + 1) % cycle.Length];
        commands.Add(new SetCoverCommand(sel.Path, nextCover));
        return ExecuteChunkCommandBatch(sel.ChunkCoord, commands, sel.CellMin, sel.CellSize);
    }

    public bool TryCycleEffectAtGrid(OctreeRaycastHit hit, int targetDepth)
    {
        if (!TryGetGridSelection(hit, targetDepth, stepOutward: false, out var sel))
            return false;

        if (!TryGetChunkWorld(sel.ChunkCoord, out var world))
            return false;

        var commands = new List<IOctreeEditCommand>(14);
        EnsureLeafAtTargetPath(world, sel.Path, "stone", commands, out var existing);

        string?[] cycle = [null, "wet", "crack"];
        int idx = 0;
        if (existing?.EffectId is not null)
        {
            for (int i = 1; i < cycle.Length; i++)
            {
                if (string.Equals(cycle[i], existing.EffectId, StringComparison.OrdinalIgnoreCase))
                {
                    idx = i;
                    break;
                }
            }
        }
        string? nextFx = cycle[(idx + 1) % cycle.Length];
        commands.Add(new SetEffectCommand(sel.Path, nextFx));
        return ExecuteChunkCommandBatch(sel.ChunkCoord, commands, sel.CellMin, sel.CellSize);
    }

    public bool TryPushPullFaceAtGrid(OctreeRaycastHit hit, int targetDepth, float delta, string fallbackMaterial = "stone")
    {
        if (!TryGetGridSelection(hit, targetDepth, stepOutward: false, out var sel))
            return false;

        if (!TryGetChunkWorld(sel.ChunkCoord, out var world))
            return false;

        var commands = new List<IOctreeEditCommand>(16);
        EnsureLeafAtTargetPath(world, sel.Path, fallbackMaterial, commands, out var existingLeaf);

        float currentOffset = existingLeaf?.GetFaceOffset(sel.Face) ?? 0f;
        float clampedTarget = Math.Clamp(currentOffset + delta, -0.875f, 0.875f);
        float actualDelta = clampedTarget - currentOffset;
        if (MathF.Abs(actualDelta) < 1e-4f)
            return false;

        commands.Add(new PushPullFaceCommand(sel.Path, sel.Face, actualDelta));
        bool ok = ExecuteChunkCommandBatch(sel.ChunkCoord, commands, sel.CellMin, sel.CellSize);
        if (ok)
            NotifyVoxelSimulationChanged(sel.CellMin + new Vector3(sel.CellSize * 0.5f));
        return ok;
    }

    public bool TryPushPullCornerAtGrid(
        OctreeRaycastHit hit,
        int targetDepth,
        OctreeCorner corner,
        Vector3 delta,
        string fallbackMaterial = "stone")
    {
        if (!TryGetGridSelection(hit, targetDepth, stepOutward: false, out var sel))
            return false;

        if (!TryGetChunkWorld(sel.ChunkCoord, out var world))
            return false;

        var commands = new List<IOctreeEditCommand>(16);
        EnsureLeafAtTargetPath(world, sel.Path, fallbackMaterial, commands, out var existingLeaf);

        var current = existingLeaf?.GetCornerDisplacement(corner) ?? Vector3.Zero;
        var clamped = new Vector3(
            Math.Clamp(current.X + delta.X, -0.875f, 0.875f),
            Math.Clamp(current.Y + delta.Y, -0.875f, 0.875f),
            Math.Clamp(current.Z + delta.Z, -0.875f, 0.875f));
        var actualDelta = clamped - current;
        if (actualDelta.LengthSquared() < 1e-8f)
            return false;

        commands.Add(new CornerDisplacementCommand(sel.Path, corner, actualDelta));
        bool ok = ExecuteChunkCommandBatch(sel.ChunkCoord, commands, sel.CellMin, sel.CellSize);
        if (ok)
            NotifyVoxelSimulationChanged(sel.CellMin + new Vector3(sel.CellSize * 0.5f));
        return ok;
    }

    public bool TryPaintAtGrid(
        OctreeRaycastHit hit,
        int targetDepth,
        string blockId,
        bool singleFaceOnly,
        string? resourceId = null,
        string? coverId = null)
    {
        if (!TryGetGridSelection(hit, targetDepth, stepOutward: false, out var sel))
            return false;

        if (!TryGetChunkWorld(sel.ChunkCoord, out var world))
            return false;

        string mat = string.IsNullOrWhiteSpace(blockId) ? "stone" : blockId.Trim();
        var commands = new List<IOctreeEditCommand>(16);
        EnsureLeafAtTargetPath(world, sel.Path, mat, commands, out _);

        if (singleFaceOnly)
        {
            commands.Add(new SetFaceMaterialCommand(sel.Path, sel.Face, mat));
        }
        else
        {
            commands.Add(new SetBlockLayersCommand(sel.Path, mat, resourceId, coverId, null, fluidLevel: 0));
        }

        bool ok = ExecuteChunkCommandBatch(sel.ChunkCoord, commands, sel.CellMin, sel.CellSize);
        if (ok)
            NotifyVoxelSimulationChanged(sel.CellMin + new Vector3(sel.CellSize * 0.5f));
        return ok;
    }

    public bool TryCarveAtHit(OctreeRaycastHit hit)
    {
        bool ok = ExecuteChunkCommand(hit.ChunkCoord, new SetLeafStateCommand(hit.Path, OctreeCellState.Empty), hit.LeafMin, hit.LeafSize);
        if (ok)
            NotifyVoxelSimulationChanged(hit.LeafMin + new Vector3(hit.LeafSize * 0.5f));
        return ok;
    }

    public bool TryPlaceAtHit(OctreeRaycastHit hit, string materialId)
        => TryPlaceBlockAtGrid(hit, hit.Path.Depth, materialId);

    public bool TrySubdivideAtHit(OctreeRaycastHit hit)
        => hit.Path.Depth < 6 && ExecuteChunkCommand(hit.ChunkCoord, new SubdivideNodeCommand(hit.Path), hit.LeafMin, hit.LeafSize);

    public bool TryPushPullAtHit(OctreeRaycastHit hit, float delta)
    {
        bool ok = ExecuteChunkCommand(hit.ChunkCoord, new PushPullFaceCommand(hit.Path, hit.Face, delta), hit.LeafMin, hit.LeafSize);
        if (ok)
            NotifyVoxelSimulationChanged(hit.LeafMin + new Vector3(hit.LeafSize * 0.5f));
        return ok;
    }

    public bool TryPaintAtHit(OctreeRaycastHit hit, string materialId)
        => TryPaintAtGrid(hit, hit.Path.Depth, materialId, singleFaceOnly: false);

    public bool UndoEdit()
    {
        if (_undoStack.Count == 0)
            return false;

        var entry = _undoStack.Pop();
        if (!TryGetChunkWorld(entry.Coord, out var world))
            return false;

        var redoInverses = new List<IOctreeEditCommand>(entry.Inverses.Count);
        for (int i = entry.Inverses.Count - 1; i >= 0; i--)
        {
            var res = world.Execute(entry.Inverses[i]);
            if (res.Success && res.Inverse is not null)
                redoInverses.Add(res.Inverse);
        }

        _redoStack.Push(new ChunkEditHistoryEntry(entry.Coord, entry.ForwardCommands, redoInverses, entry.EditMin, entry.EditSize));
        _editedChunks.Add(entry.Coord);
        _unsavedChunks[entry.Coord] = 1;
        MarkEditedRegionDirty(entry.Coord, entry.EditMin, entry.EditSize);
        NotifyVoxelSimulationChanged(entry.EditMin + new Vector3(entry.EditSize * 0.5f));
        return true;
    }

    public bool RedoEdit()
    {
        if (_redoStack.Count == 0)
            return false;

        var entry = _redoStack.Pop();
        if (!TryGetChunkWorld(entry.Coord, out var world))
            return false;

        var inverses = new List<IOctreeEditCommand>(entry.ForwardCommands.Count);
        for (int i = 0; i < entry.ForwardCommands.Count; i++)
        {
            var res = world.Execute(entry.ForwardCommands[i]);
            if (res.Success && res.Inverse is not null)
                inverses.Add(res.Inverse);
        }

        _undoStack.Push(new ChunkEditHistoryEntry(entry.Coord, entry.ForwardCommands, inverses, entry.EditMin, entry.EditSize));
        _editedChunks.Add(entry.Coord);
        _unsavedChunks[entry.Coord] = 1;
        MarkEditedRegionDirty(entry.Coord, entry.EditMin, entry.EditSize);
        NotifyVoxelSimulationChanged(entry.EditMin + new Vector3(entry.EditSize * 0.5f));
        return true;
    }

    private void EnsureLeafAtTargetPath(
        EditableOctreeWorld world,
        OctreeNodePath targetPath,
        string fallbackBlock,
        List<IOctreeEditCommand> commands,
        out EditableOctreeNode? existingLeaf)
    {
        existingLeaf = null;
        EnsurePathSubdividedCommands(world, targetPath, commands);

        if (commands.Count == 0 && world.TryGetNode(targetPath, out var existing, out _) && existing is not null)
        {
            if (existing.IsInternal)
            {
                string mat = FindFirstLeafBlock(existing) ?? fallbackBlock;
                commands.Add(new SetLeafStateCommand(targetPath, OctreeCellState.Solid));
                commands.Add(new SetBlockLayersCommand(targetPath, mat));
            }
            else if (existing.LeafState == OctreeCellState.Solid)
            {
                existingLeaf = existing;
            }
            else
            {
                commands.Add(new SetLeafStateCommand(targetPath, OctreeCellState.Solid));
                commands.Add(new SetBlockLayersCommand(targetPath, fallbackBlock));
            }
        }
        else
        {
            var parent = FindDeepestLeafAlongPath(world.Root, targetPath);
            if (parent is not null && parent.LeafState == OctreeCellState.Solid)
            {
                existingLeaf = parent;
            }
            else
            {
                commands.Add(new SetLeafStateCommand(targetPath, OctreeCellState.Solid));
                commands.Add(new SetBlockLayersCommand(targetPath, fallbackBlock));
            }
        }
    }

    private static EditableOctreeNode? FindDeepestLeafAlongPath(EditableOctreeNode root, OctreeNodePath path)
    {
        var cur = root;
        var seg = path.Segments;
        for (int i = 0; i < seg.Length; i++)
        {
            if (!cur.IsInternal)
                return cur;
            cur = cur.GetChildOrThrow(seg[i]);
        }
        return cur.IsInternal ? null : cur;
    }

    private static string? FindFirstLeafBlock(EditableOctreeNode node)
    {
        if (!node.IsInternal)
        {
            if (node.LeafState != OctreeCellState.Solid)
                return null;
            if (!string.IsNullOrWhiteSpace(node.BlockId))
                return node.BlockId;
            for (int f = 0; f < 6; f++)
            {
                var m = node.GetFaceMaterial((OctreeFace)f);
                if (!string.IsNullOrWhiteSpace(m))
                    return m;
            }
            return null;
        }

        for (byte i = 0; i < 8; i++)
        {
            var found = FindFirstLeafBlock(node.GetChildOrThrow(i));
            if (found is not null)
                return found;
        }
        return null;
    }

    private bool ExecuteChunkCommand(OctreeChunkCoord coord, IOctreeEditCommand command, Vector3 editMin, float editSize)
        => ExecuteChunkCommandBatch(coord, [command], editMin, editSize);

    private bool ExecuteChunkCommandBatch(
        OctreeChunkCoord coord,
        List<IOctreeEditCommand> commands,
        Vector3 editMin,
        float editSize)
    {
        if (commands.Count == 0 || !TryGetChunkWorld(coord, out var world))
            return false;

        var inverses = new List<IOctreeEditCommand>(commands.Count);
        var applied = new List<IOctreeEditCommand>(commands.Count);

        for (int i = 0; i < commands.Count; i++)
        {
            var res = world.Execute(commands[i]);
            if (!res.Success)
            {
                for (int r = inverses.Count - 1; r >= 0; r--)
                    world.Execute(inverses[r]);
                return false;
            }

            applied.Add(commands[i]);
            if (res.Inverse is not null)
                inverses.Add(res.Inverse);
        }

        if (_undoStack.Count >= MaxUndoHistory)
        {
            var keep = _undoStack.Take(MaxUndoHistory - 1).Reverse().ToArray();
            _undoStack.Clear();
            for (int i = 0; i < keep.Length; i++)
                _undoStack.Push(keep[i]);
        }

        _undoStack.Push(new ChunkEditHistoryEntry(coord, applied, inverses, editMin, editSize));
        _redoStack.Clear();
        _editedChunks.Add(coord);
        _unsavedChunks[coord] = 1;
        MarkEditedRegionDirty(coord, editMin, editSize);
        return true;
    }

    /// <summary>Flushes all unsaved edited chunks through <paramref name="saver"/> (or <see cref="ChunkPersistenceSaver"/>).</summary>
    public int FlushUnsavedChunks(Action<OctreeChunkCoord, EditableOctreeWorld>? saver = null)
    {
        var handler = saver ?? ChunkPersistenceSaver;
        if (handler is null)
            return 0;

        int saved = 0;
        var coords = _unsavedChunks.Keys.ToArray();
        for (int i = 0; i < coords.Length; i++)
        {
            var coord = coords[i];
            if (!TryGetChunkWorld(coord, out var world))
            {
                _unsavedChunks.TryRemove(coord, out _);
                continue;
            }

            handler(coord, world);
            _unsavedChunks.TryRemove(coord, out _);
            saved++;
        }

        return saved;
    }

    /// <summary>
    /// Clears all loaded chunks, edit history, and GPU buckets, invalidates any in-flight background
    /// generation jobs via an atomic stream epoch bump, and optionally applies a new world's complete
    /// generation configuration (seed, height, sea level, chunk depth, biome provider) before reloading.
    /// </summary>
    public void ReloadAllChunksFromPersistence(WorldStartupOptions? updatedOptions = null)
    {
        lock (_streamEpochLock)
        {
            Interlocked.Increment(ref _streamEpoch);

            if (updatedOptions is not null)
                ApplyWorldGenerationConfigLocked(updatedOptions);

            foreach (var bucket in _chunkRenderBuckets.Values)
                bucket.Destroy();
            _chunkRenderBuckets.Clear();
            ShadowGeometryRevision++;

            while (_pendingLoads.TryDequeue(out _)) { }
            while (_pendingUnloads.TryDequeue(out _)) { }
            while (_pendingGpuUnloads.TryDequeue(out _)) { }
            while (_meshPayloads.TryDequeue(out _)) { }

            _chunkWorlds.Clear();
            _dirtyChunks.Clear();
            _remeshInFlight.Clear();
            _chunkRevisions.Clear();
            _chunkContentRevisions.Clear();
            _chunkBoundaryMasks.Clear();
            _voxelSim.Clear();
            _fluidSim.Clear();
            _editedChunks.Clear();
            _unsavedChunks.Clear();
            _undoStack.Clear();
            _redoStack.Clear();
            _streamingState.Clear();
            _streamingUnloadCandidates.Clear();
            _columnSurfaceChunkYCache.Clear();
            _terrainColumns = new();
            _multiFocusPositions.Clear();
            _lastStreamInterest.Clear();
            _streamHasPendingWork = true;
        }
    }

    private void ApplyWorldGenerationConfigLocked(WorldStartupOptions options)
    {
        int chunkDepth = Math.Clamp(options.ChunkDepth, 2, 6);
        int chunkRes = 1 << chunkDepth;
        int normalizedHeight = GameBootConfig.NormalizeWorldHeight(options.WorldHeight, chunkRes);
        float seaLevel = Math.Clamp(
            options.SeaLevel ?? GameBootConfig.ComputeDefaultSeaLevel(normalizedHeight),
            4f,
            normalizedHeight - 32f);

        OctreeBiomeTerrainGenerator.ConfigureWorldScale(normalizedHeight, seaLevel);

        string[] activeBiomes = options.Biomes is { Length: > 0 }
            ? options.Biomes
            : (_streamBiomeCatalog is { Count: > 0 }
                ? _streamBiomeCatalog.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray()
                : ["Plains", "Highlands", "Islands"]);

        IBiomeProvider newProvider = options.UseOrganicBiomeBlending
            ? new OrganicBiomeProvider(
                activeBiomes,
                cellSize: Math.Clamp(options.BiomeRegionSize, 64, 1024),
                seed: options.BiomeSeed)
            : new RegionGridBiomeProvider(
                activeBiomes,
                regionSize: Math.Clamp(options.BiomeRegionSize, 64, 1024),
                seed: options.BiomeSeed);

        BiomeProvider = newProvider;
        BiomeLuaBinder.SetProvider(newProvider);

        _streamWorldSeed = options.BiomeSeed;
        _streamChunkDepth = chunkDepth;
        ChunkResolution = chunkRes;
        MaxStreamChunkY = Math.Max(3, (normalizedHeight / chunkRes) - 1);
    }

    private static void EnsurePathSubdividedCommands(
        EditableOctreeWorld world,
        OctreeNodePath targetPath,
        List<IOctreeEditCommand> commands)
    {
        var seg = targetPath.Segments;
        var cur = world.Root;
        var prefix = new List<byte>(seg.Length);
        bool alreadySubdividing = false;

        for (int i = 0; i < seg.Length; i++)
        {
            if (alreadySubdividing || !cur.IsInternal)
            {
                commands.Add(new SubdivideNodeCommand(new OctreeNodePath(prefix)));
                alreadySubdividing = true;
            }
            else
            {
                cur = cur.GetChildOrThrow(seg[i]);
            }

            prefix.Add(seg[i]);
        }
    }

    private bool TryGetChunkWorld(OctreeChunkCoord coord, out EditableOctreeWorld world)
    {
        if (!_multiChunkStreamingEnabled)
        {
            world = EditableWorld;
            return true;
        }

        return _chunkWorlds.TryGetValue(coord, out world!);
    }

    private bool TryGetOrCreateEditableChunk(OctreeChunkCoord coord, out EditableOctreeWorld world)
    {
        if (!_multiChunkStreamingEnabled)
        {
            world = EditableWorld;
            return true;
        }

        world = _chunkWorlds.GetOrAdd(coord, _ => new EditableOctreeWorld(OctreeCellState.Empty));
        return true;
    }

    private void MarkEditedRegionDirty(OctreeChunkCoord coord, Vector3 editMin, float editSize)
    {
        if (!_multiChunkStreamingEnabled)
        {
            MarkMeshDirty();
            return;
        }

        _chunkRevisions.AddOrUpdate(coord, 1, static (_, previous) => previous + 1);
        _chunkContentRevisions.AddOrUpdate(coord, 1, static (_, previous) => previous + 1);
        _dirtyChunks.Add(coord);

        float chunkSize = ChunkWorldSize;
        var origin = coord.ToWorldOrigin(chunkSize);
        const float eps = 0.05f;

        if (editMin.X <= origin.X + eps) MarkChunkDirty(new OctreeChunkCoord(coord.X - 1, coord.Y, coord.Z), contentChanged: false);
        if (editMin.X + editSize >= origin.X + chunkSize - eps) MarkChunkDirty(new OctreeChunkCoord(coord.X + 1, coord.Y, coord.Z), contentChanged: false);
        if (editMin.Y <= origin.Y + eps) MarkChunkDirty(new OctreeChunkCoord(coord.X, coord.Y - 1, coord.Z), contentChanged: false);
        if (editMin.Y + editSize >= origin.Y + chunkSize - eps) MarkChunkDirty(new OctreeChunkCoord(coord.X, coord.Y + 1, coord.Z), contentChanged: false);
        if (editMin.Z <= origin.Z + eps) MarkChunkDirty(new OctreeChunkCoord(coord.X, coord.Y, coord.Z - 1), contentChanged: false);
        if (editMin.Z + editSize >= origin.Z + chunkSize - eps) MarkChunkDirty(new OctreeChunkCoord(coord.X, coord.Y, coord.Z + 1), contentChanged: false);
    }

    // ==================== Standalone Generation API (Phase 2 compatibility) ====================

    public OctreeBiomeGenerationResult GenerateBiomeTerrain(
        IReadOnlyDictionary<string, BiomeAssetDefinition> biomeCatalog,
        OctreeBiomeGenerationSettings settings)
    {
        var result = OctreeBiomeTerrainGenerator.GenerateIntoWorld(
            EditableWorld,
            BiomeProvider,
            biomeCatalog,
            settings);

        LastGenerationHash = result.StateHash;
        LastGenerationAppliedCommandCount = result.AppliedCommandCount;
        MarkMeshDirty();
        return result;
    }

    public bool RequestGenerateBiomeTerrainAsync(
        IReadOnlyDictionary<string, BiomeAssetDefinition> biomeCatalog,
        OctreeBiomeGenerationSettings settings)
    {
        if (biomeCatalog is null || biomeCatalog.Count == 0)
            return false;

        if (Interlocked.CompareExchange(ref _generationJobQueued, 1, 0) != 0)
            return false;

        var catalogCopy = CloneBiomeCatalog(biomeCatalog);
        var templates = TemplateAssetCatalog.LoadFromAssetsVfs();
        var settingsCopy = new OctreeBiomeGenerationSettings
        {
            Seed = settings.Seed,
            TargetDepth = settings.TargetDepth,
            OriginX = settings.OriginX,
            OriginY = settings.OriginY,
            OriginZ = settings.OriginZ,
        };

        var provider = BiomeProvider;
        TaskManager.EnqueueBackground(() =>
        {
            try
            {
                var tempWorld = new EditableOctreeWorld(OctreeCellState.Empty);
                var result = OctreeBiomeTerrainGenerator.GenerateIntoWorld(
                    tempWorld,
                    provider,
                    catalogCopy,
                    settingsCopy,
                    includeCommands: false,
                    preloadedTemplates: templates);
                _pendingGenerationResults.Enqueue(new PendingGenerationResult(
                    tempWorld.Root.CloneDeep(),
                    result.StateHash,
                    result.AppliedCommandCount));
            }
            catch (Exception ex)
            {
                _logger.LogError($"Async biome generation failed: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _generationJobQueued, 0);
            }
        });

        return true;
    }

    public IReadOnlyList<OctreeChunkStreamingState.ChunkRecord> GetStreamingSnapshot()
        => _streamingState.EnumerateChunks().ToList();

    // ==================== Async Multi-Chunk Streaming Pipeline ====================

    private void EnqueueStreamingRequests(float dt)
    {
        float chunkSize = ChunkWorldSize;
        var interestByCoord = new Dictionary<OctreeChunkCoord, (int Radius, int AnchorRadius)>();

        void AddInterest(Vector3 pos, int radius, bool isAnchor)
        {
            var coord = OctreeChunkCoord.FromWorldPosition(pos, chunkSize);
            int clamped = Math.Clamp(radius, 0, 24);
            int anchorRad = isAnchor ? clamped : -1;
            if (!interestByCoord.TryGetValue(coord, out var existing))
                interestByCoord[coord] = (clamped, anchorRad);
            else
                interestByCoord[coord] = (Math.Max(existing.Radius, clamped), Math.Max(existing.AnchorRadius, anchorRad));
        }

        if (_multiFocusPositions.Count > 0)
        {
            for (int i = 0; i < _multiFocusPositions.Count; i++)
                AddInterest(_multiFocusPositions[i], LoadRadius, isAnchor: false);
        }
        else if (!AllowEmptyFocusIdle)
        {
            AddInterest(FocusPosition, LoadRadius, isAnchor: false);
        }

        foreach (var anchor in _anchors.Values)
            AddInterest(anchor.Position, anchor.RadiusChunks, isAnchor: true);

        bool interestChanged = _anchorsDirty || interestByCoord.Count != _lastStreamInterest.Count;
        if (!interestChanged)
        {
            foreach (var kv in interestByCoord)
            {
                if (!_lastStreamInterest.Contains((kv.Key, kv.Value.Radius, kv.Value.AnchorRadius)))
                {
                    interestChanged = true;
                    break;
                }
            }
        }
        bool radiusChanged = LoadRadius != _lastStreamLoadRadius;
        _streamRescanCooldown = MathF.Max(0f, _streamRescanCooldown - dt);

        // Skip redundant O(R^2) ring scans & terrain queries when interest set hasn't changed
        // and all desired chunks inside the ring(s) are already loaded!
        if (!interestChanged && !radiusChanged)
        {
            if (!_streamHasPendingWork)
                return;

            if (_streamRescanCooldown > 0f)
            {
                ScheduleBackgroundLoads();
                ScheduleBackgroundUnloads();
                return;
            }
        }

        _anchorsDirty = false;
        _lastStreamInterest.Clear();
        var interestEntries = new List<(OctreeChunkCoord Coord, int Radius, int AnchorRadius)>(interestByCoord.Count);
        foreach (var kv in interestByCoord)
        {
            _lastStreamInterest.Add((kv.Key, kv.Value.Radius, kv.Value.AnchorRadius));
            interestEntries.Add((kv.Key, kv.Value.Radius, kv.Value.AnchorRadius));
        }
        _lastStreamLoadRadius = LoadRadius;
        _streamRescanCooldown = 0.08f;

        var desired = new HashSet<OctreeChunkCoord>();
        var minDistByCoord = new Dictionary<OctreeChunkCoord, int>();

        for (int fi = 0; fi < interestEntries.Count; fi++)
        {
            var (focusCoord, focusRadius, anchorRadius) = interestEntries[fi];
            int minY = ClampVerticalStreaming ? MinStreamChunkY : focusCoord.Y - focusRadius;
            int maxY = ClampVerticalStreaming ? MaxStreamChunkY : focusCoord.Y + focusRadius;
            bool smartVerticalBand = _multiChunkStreamingEnabled && (maxY - minY) > 5 && _streamBiomeCatalog is not null;

            int focusBandMin = Math.Clamp(focusCoord.Y - 2, minY, maxY);
            int focusBandMax = Math.Clamp(focusCoord.Y + 2, minY, maxY);
            int seaChunkY = Math.Clamp((int)MathF.Floor(OctreeBiomeTerrainGenerator.SeaLevel / chunkSize), minY, maxY);

            for (int x = -focusRadius; x <= focusRadius; x++)
            {
                for (int z = -focusRadius; z <= focusRadius; z++)
                {
                    if (_multiChunkStreamingEnabled && (x * x) + (z * z) > (focusRadius * focusRadius) + 1)
                        continue;

                    int colMinY = minY;
                    int colMaxY = maxY;
                    if (smartVerticalBand)
                    {
                        int colChunkX = focusCoord.X + x;
                        int colChunkZ = focusCoord.Z + z;
                        int surfaceChunkY = GetCachedColumnSurfaceChunkY(colChunkX, colChunkZ, chunkSize, minY, maxY);
                        int waterOrSurfMin = Math.Min(surfaceChunkY, seaChunkY) - 1;
                        int waterOrSurfMax = Math.Max(surfaceChunkY, seaChunkY) + 1;

                        // Near player focuses, include both surface & player vertical band (for digging/flying).
                        // For streaming anchors, preserve the anchor vertical band across the full anchor radius so
                        // underground or skyward bases inside wider anchors (radius > 3) remain loaded after restarts.
                        bool withinAnchorRadius = anchorRadius >= 0
                            && Math.Abs(x) <= anchorRadius
                            && Math.Abs(z) <= anchorRadius
                            && ((x * x) + (z * z)) <= (anchorRadius * anchorRadius) + 1;
                        bool nearFocus = withinAnchorRadius || ((x * x) + (z * z)) <= Math.Min(9, (focusRadius * focusRadius) + 1);
                        colMinY = Math.Clamp(nearFocus ? Math.Min(waterOrSurfMin, focusBandMin) : waterOrSurfMin, minY, maxY);
                        colMaxY = Math.Clamp(nearFocus ? Math.Max(waterOrSurfMax, focusBandMax) : waterOrSurfMax, minY, maxY);
                    }

                    for (int y = colMinY; y <= colMaxY; y++)
                    {
                        var coord = new OctreeChunkCoord(focusCoord.X + x, y, focusCoord.Z + z);
                        desired.Add(coord);

                        int dy = y - Math.Clamp(focusCoord.Y, colMinY, colMaxY);
                        int distSq = (x * x) + (z * z) + (dy * dy * 2);
                        if (!minDistByCoord.TryGetValue(coord, out int existingDist) || distSq < existingDist)
                            minDistByCoord[coord] = distSq;
                    }
                }
            }
        }

        var candidates = new List<(OctreeChunkCoord Coord, int DistSq)>(minDistByCoord.Count);
        foreach (var kv in minDistByCoord)
            candidates.Add((kv.Key, kv.Value));
        candidates.Sort(static (a, b) => a.DistSq.CompareTo(b.DistSq));

        int loadsQueued = 0;
        bool remainingUnloaded = false;
        for (int i = 0; i < candidates.Count; i++)
        {
            var coord = candidates[i].Coord;
            var record = _streamingState.GetOrCreate(coord);
            var state = record.State;
            if (state == ChunkLifecycleState.Unloading)
                remainingUnloaded = true;
            if (state is ChunkLifecycleState.Unloaded or ChunkLifecycleState.Failed)
            {
                if (loadsQueued < MaxChunkLoadsPerTick)
                {
                    if (record.TryTransition(ChunkLifecycleState.QueuedForLoad, "focus in range", out var transition))
                    {
                        _streamingUnloadCandidates.Add(record);
                        _pendingLoads.Enqueue(new OctreeStreamRequest(coord, candidates[i].DistSq, transition.Reason));
                        loadsQueued++;
                    }
                }
                else
                {
                    remainingUnloaded = true;
                    break;
                }
            }
        }

        int unloadsQueued = 0;
        bool remainingOutOfRange = false;
        _streamingUnloadCandidates.RemoveWhere(static record => record.State is ChunkLifecycleState.Unloaded or ChunkLifecycleState.Failed);
        foreach (var record in OctreeChunkStreamingState.OrderByCoordinate(_streamingUnloadCandidates))
        {
            if (desired.Contains(record.Coord))
                continue;

            if (_multiChunkStreamingEnabled)
            {
                bool keepForAnyInterest = false;
                for (int fi = 0; fi < interestEntries.Count; fi++)
                {
                    var (fc, fr, _) = interestEntries[fi];
                    int ur = fr + Math.Max(0, UnloadHysteresisChunks);
                    int minY = ClampVerticalStreaming ? MinStreamChunkY : fc.Y - fr;
                    int maxY = ClampVerticalStreaming ? MaxStreamChunkY : fc.Y + fr;
                    int dx = record.Coord.X - fc.X;
                    int dz = record.Coord.Z - fc.Z;
                    if ((dx * dx) + (dz * dz) <= (ur * ur) + 1
                        && record.Coord.Y >= minY && record.Coord.Y <= maxY)
                    {
                        keepForAnyInterest = true;
                        break;
                    }
                }
                if (keepForAnyInterest)
                    continue;
            }

            if (record.State == ChunkLifecycleState.Active || record.State == ChunkLifecycleState.PendingGpuUpload)
            {
                if (unloadsQueued < MaxChunkUnloadsPerTick)
                {
                    if (record.TryTransition(ChunkLifecycleState.QueuedForUnload, "focus out of range", out var transition))
                    {
                        _pendingUnloads.Enqueue(new OctreeStreamRequest(record.Coord, 0, transition.Reason));
                        unloadsQueued++;
                    }
                    else
                    {
                        remainingOutOfRange = true;
                    }
                }
                else
                {
                    remainingOutOfRange = true;
                    break;
                }
            }
            else if (record.State is ChunkLifecycleState.QueuedForLoad
                or ChunkLifecycleState.Generating
                or ChunkLifecycleState.Meshing)
            {
                // Keep streaming work active until in-flight background loads settle and can be unloaded.
                remainingOutOfRange = true;
            }
        }

        ScheduleBackgroundLoads();
        ScheduleBackgroundUnloads();

        _streamHasPendingWork = remainingUnloaded
            || remainingOutOfRange
            || !_pendingLoads.IsEmpty
            || !_pendingUnloads.IsEmpty;
    }

    private int GetCachedColumnSurfaceChunkY(int chunkX, int chunkZ, float chunkSize, int minY, int maxY)
    {
        var colKey = (chunkX, chunkZ);
        if (_columnSurfaceChunkYCache.TryGetValue(colKey, out int cached))
            return Math.Clamp(cached, minY, maxY);

        // Cap cache size cleanly for long exploration sessions
        if (_columnSurfaceChunkYCache.Count > 16384)
            _columnSurfaceChunkYCache.Clear();

        float colWorldX = (chunkX + 0.5f) * chunkSize;
        float colWorldZ = (chunkZ + 0.5f) * chunkSize;
        float surfaceH = SampleTerrainHeightAt(colWorldX, colWorldZ);
        int surfaceChunkY = Math.Clamp((int)MathF.Floor(surfaceH / chunkSize), minY, maxY);
        _columnSurfaceChunkYCache[colKey] = surfaceChunkY;
        return surfaceChunkY;
    }

    private void ScheduleBackgroundLoads()
    {
        int scheduled = 0;
        int budget = Math.Max(1, MaxBackgroundLoadSchedulesPerTick);
        while (scheduled < budget && _pendingLoads.TryDequeue(out var request))
        {
            var record = _streamingState.GetOrCreate(request.Coord);
            if (!record.TryTransition(ChunkLifecycleState.Generating, "scheduled generation", out _))
                continue;

            bool realGen = _multiChunkStreamingEnabled
                && _streamBiomeCatalog is not null
                && _streamTemplateCatalog is not null;

            var catalog = _streamBiomeCatalog;
            var templates = _streamTemplateCatalog;
            var stamps = _streamStampCatalog;
            var provider = BiomeProvider;
            var registry = ContentRegistry;
            int seed = _streamWorldSeed;
            int depth = _streamChunkDepth;
            float chunkSize = ChunkWorldSize;
            bool smoothNormals = SmoothTerrainNormals;
            bool genWater = HasVoxelWaterEnabled;
            bool buildFoliage = FoliageEnabled && registry is not null;
            float foliageDensity = FoliageDensity;
            long jobEpoch = Interlocked.Read(ref _streamEpoch);
            var chunkLoader = ChunkPersistenceLoader;
            var terrainColumns = _terrainColumns;

            TaskManager.EnqueueBackground(() =>
            {
                try
                {
                    if (Interlocked.Read(ref _streamEpoch) != jobEpoch)
                        return;

                    if (!realGen || catalog is null || templates is null)
                    {
                        var stubPayload = new ChunkGenerationPayload(request.Coord, DeterministicChunkHash(request.Coord));
                        var stubMesh = new ChunkMeshPayload(request.Coord, stubPayload.DeterministicHash, 0);
                        lock (_streamEpochLock)
                        {
                            if (Interlocked.Read(ref _streamEpoch) != jobEpoch)
                                return;
                            record.ApplyGenerationPayload(stubPayload);
                            record.TryTransition(ChunkLifecycleState.Meshing, "generation complete", out _);
                            record.ApplyMeshPayload(stubMesh);
                            record.TryTransition(ChunkLifecycleState.PendingGpuUpload, "meshing complete", out _);
                            _meshPayloads.Enqueue(stubMesh);
                        }
                        return;
                    }

                    EditableOctreeWorld chunkWorld;
                    if (!_chunkWorlds.TryGetValue(request.Coord, out chunkWorld!))
                    {
                        EditableOctreeWorld? loaded = chunkLoader is not null ? chunkLoader(request.Coord) : null;
                        if (Interlocked.Read(ref _streamEpoch) != jobEpoch)
                            return;

                        if (loaded is null)
                        {
                            loaded = new EditableOctreeWorld(OctreeCellState.Empty);
                            var origin = request.Coord.ToWorldOrigin(chunkSize);
                            OctreeBiomeTerrainGenerator.GenerateIntoWorld(
                                loaded,
                                provider,
                                catalog,
                                new OctreeBiomeGenerationSettings
                                {
                                    Seed = seed,
                                    TargetDepth = depth,
                                    OriginX = (int)MathF.Round(origin.X),
                                    OriginY = (int)MathF.Round(origin.Y),
                                    OriginZ = (int)MathF.Round(origin.Z),
                                },
                                includeCommands: false,
                                preloadedTemplates: templates,
                                generateVoxelWater: genWater,
                                preloadedStamps: stamps,
                                sharedColumns: terrainColumns);
                        }

                        lock (_streamEpochLock)
                        {
                            if (Interlocked.Read(ref _streamEpoch) != jobEpoch)
                                return;
                            chunkWorld = _chunkWorlds.GetOrAdd(request.Coord, loaded);
                        }
                    }

                    if (Interlocked.Read(ref _streamEpoch) != jobEpoch)
                        return;

                    var hash = DeterministicChunkHash(request.Coord);
                    record.ApplyGenerationPayload(new ChunkGenerationPayload(request.Coord, hash, chunkWorld));
                    if (!record.TryTransition(ChunkLifecycleState.Meshing, "generation complete", out _))
                        return;

                    var worldOrigin = request.Coord.ToWorldOrigin(chunkSize);
                    var weightScratch = new List<BiomeWeight>(4);
                    var meshResult = OctreeMesher.GenerateMesh(
                        chunkWorld.Root,
                        origin: worldOrigin,
                        size: chunkSize,
                        depth: 0,
                        smoothFacePredicate: face => smoothNormals && face == OctreeFace.Top,
                        contentRegistry: registry,
                        externalNeighborSampler: p => SampleExternalNeighbor(p, chunkSize, seed, provider, catalog, templates, stamps, registry, genWater),
                        biomeBlendSampler: (pos, slope) => OctreeBiomeTerrainGenerator.SampleSecondaryBiomeSurface(provider, catalog, pos.X, pos.Y, pos.Z, slope, seed, weightScratch));

                    if (Interlocked.Read(ref _streamEpoch) != jobEpoch)
                        return;

                    Dictionary<string, FoliageMeshData>? foliageData = null;
                    if (buildFoliage && registry is not null && meshResult.FoliageSurfaces.Count > 0)
                    {
                        foliageData = ChunkFoliageBuilder.BuildFromSurfaces(
                            meshResult.FoliageSurfaces,
                            registry,
                            seed,
                            foliageDensity);
                    }

                    List<VoxelCellCoord>? initialSimCells = null;
                    byte boundaryOpenMask = 0;
                    byte boundarySimMask = 0;
                    if (registry is not null)
                    {
                        initialSimCells = DiscoverChunkSimulationCells(
                            request.Coord,
                            chunkWorld,
                            chunkSize,
                            depth,
                            registry,
                            out boundaryOpenMask,
                            out boundarySimMask);
                    }

                    var meshPayload = new ChunkMeshPayload(
                        request.Coord,
                        hash,
                        meshResult.TotalVertexCount,
                        meshResult,
                        chunkWorld,
                        foliageData,
                        Revision: 0,
                        InitialSimCells: initialSimCells,
                        BoundaryOpenMask: boundaryOpenMask,
                        BoundarySimMask: boundarySimMask,
                        IsDirtyRemesh: false);

                    lock (_streamEpochLock)
                    {
                        if (Interlocked.Read(ref _streamEpoch) != jobEpoch)
                            return;

                        record.ApplyMeshPayload(meshPayload);
                        if (record.TryTransition(ChunkLifecycleState.PendingGpuUpload, "meshing complete", out _))
                        {
                            _meshPayloads.Enqueue(meshPayload);
                        }
                    }
                }
                catch (Exception ex)
                {
                    record.MarkFailure(ex.Message);
                    _logger.LogError($"Chunk {request.Coord} load failed: {ex.Message}");
                }
            });
            scheduled++;
        }
    }

    internal bool IsSurfaceCarvedByCave(float worldX, float surfaceY, float worldZ)
    {
        if (_streamBiomeCatalog is null || _streamBiomeCatalog.Count == 0 || _streamTemplateCatalog is null)
            return false;

        float sampleX = MathF.Floor(worldX) + 0.5f;
        float sampleY = MathF.Max(0.5f, MathF.Floor(surfaceY) - 0.5f);
        float sampleZ = MathF.Floor(worldZ) + 0.5f;
        return CaveMacroWorld.EvaluateCave(
            sampleX,
            sampleY,
            sampleZ,
            surfaceY,
            _streamWorldSeed,
            BiomeProvider,
            _streamBiomeCatalog,
            _streamTemplateCatalog,
            _streamStampCatalog).IsCarved;
    }

    private OctreeMesher.ExternalNeighborSample SampleExternalNeighbor(
        Vector3 worldPoint,
        float chunkSize,
        int seed,
        IBiomeProvider provider,
        IReadOnlyDictionary<string, BiomeAssetDefinition> catalog,
        TemplateCatalog templates,
        StampCatalog? stamps,
        WorldContentRegistry? registry,
        bool hasVoxelWater)
    {
        var neighborCoord = OctreeChunkCoord.FromWorldPosition(worldPoint, chunkSize);
        if (_chunkWorlds.TryGetValue(neighborCoord, out var neighborWorld))
        {
            var leaf = FindLeafNodeAtPoint(neighborWorld.Root, neighborCoord.ToWorldOrigin(chunkSize), chunkSize, worldPoint);
            if (leaf is null || leaf.LeafState != OctreeCellState.Solid)
                return new OctreeMesher.ExternalNeighborSample(false, null);

            bool opaqueFlush = leaf.IsFullOpaqueCube && (registry is null || registry.IsOpaqueBlock(leaf.BlockId));
            string? topKey = null;
            if (registry is not null && !string.IsNullOrWhiteSpace(leaf.BlockId) && registry.IsOpaqueBlock(leaf.BlockId))
                topKey = LayeredTextureCompositor.ComposeKey(leaf.BlockId, leaf.ResourceId, leaf.CoverId, leaf.EffectId, OctreeFace.Top);
            return new OctreeMesher.ExternalNeighborSample(opaqueFlush, leaf.BlockId, leaf.SubmergedFluidId, topKey, leaf.FluidLevel);
        }

        // Unloaded chunk fallback: snap to exact voxel column center used by OctreeBiomeTerrainGenerator
        float voxelCenterX = MathF.Floor(worldPoint.X) + 0.5f;
        float voxelCenterZ = MathF.Floor(worldPoint.Z) + 0.5f;
        float voxelBottomY = MathF.Floor(worldPoint.Y);
        float voxelTopY = voxelBottomY + 1.0f;
        float centerHeight = BiomeMacroWorld.SampleTerrain(voxelCenterX, voxelCenterZ, seed, provider, catalog, templates, stamps).Height;

        if (voxelTopY <= centerHeight)
        {
            var cave = CaveMacroWorld.EvaluateCave(
                voxelCenterX,
                voxelBottomY + 0.5f,
                voxelCenterZ,
                centerHeight,
                seed,
                provider,
                catalog,
                templates,
                stamps);
            if (!cave.IsCarved)
                return new OctreeMesher.ExternalNeighborSample(true, "stone");

            if (hasVoxelWater)
            {
                string? fluidId = cave.FluidId ?? (cave.IsSurfaceOpening && voxelBottomY < OctreeBiomeTerrainGenerator.SeaLevel && centerHeight < OctreeBiomeTerrainGenerator.SeaLevel ? "water" : null);
                if (fluidId is not null)
                    return new OctreeMesher.ExternalNeighborSample(false, fluidId);
            }

            return new OctreeMesher.ExternalNeighborSample(false, null);
        }
        if (hasVoxelWater && voxelBottomY < OctreeBiomeTerrainGenerator.SeaLevel)
        {
            if (voxelBottomY >= centerHeight)
                return new OctreeMesher.ExternalNeighborSample(false, "water");
            if (centerHeight < OctreeBiomeTerrainGenerator.WaterSurfaceY)
                return new OctreeMesher.ExternalNeighborSample(false, "sand", "water");
        }

        return new OctreeMesher.ExternalNeighborSample(false, null);
    }

    private static EditableOctreeNode? FindLeafNodeAtPoint(EditableOctreeNode root, Vector3 origin, float size, Vector3 p)
        => FindLeafNodeWithBounds(root, origin, size, p, out _, out _);

    private static EditableOctreeNode? FindLeafNodeWithBounds(
        EditableOctreeNode root,
        Vector3 origin,
        float size,
        Vector3 p,
        out Vector3 leafMin,
        out float leafSize)
    {
        leafMin = origin;
        leafSize = size;

        if (p.X < origin.X || p.Y < origin.Y || p.Z < origin.Z ||
            p.X >= origin.X + size || p.Y >= origin.Y + size || p.Z >= origin.Z + size)
            return null;

        var node = root;
        var min = origin;
        float currentSize = size;

        while (node.IsInternal)
        {
            currentSize *= 0.5f;
            float midX = min.X + currentSize;
            float midY = min.Y + currentSize;
            float midZ = min.Z + currentSize;

            byte child = 0;
            if (p.X >= midX) { child |= 1; min.X = midX; }
            if (p.Y >= midY) { child |= 2; min.Y = midY; }
            if (p.Z >= midZ) { child |= 4; min.Z = midZ; }
            node = node.GetChildOrThrow(child);
        }

        leafMin = min;
        leafSize = currentSize;
        return node;
    }

    private void ScheduleBackgroundUnloads()
    {
        int scheduled = 0;
        int budget = Math.Max(1, MaxBackgroundUnloadSchedulesPerTick);
        while (scheduled < budget && _pendingUnloads.TryDequeue(out var request))
        {
            var record = _streamingState.GetOrCreate(request.Coord);
            if (!record.TryTransition(ChunkLifecycleState.Unloading, "scheduled unload", out _))
                continue;

            record.ClearPayloads();
            _pendingGpuUnloads.Enqueue(request.Coord);
            scheduled++;
        }
    }

    private const byte BoundaryBitNegX = 1 << 0;
    private const byte BoundaryBitPosX = 1 << 1;
    private const byte BoundaryBitNegY = 1 << 2;
    private const byte BoundaryBitPosY = 1 << 3;
    private const byte BoundaryBitNegZ = 1 << 4;
    private const byte BoundaryBitPosZ = 1 << 5;

    private void PumpGpuUploads()
    {
        int gpuUploads = 0;
        int emptyTransitions = 0;
        bool hasGpu = Raylib.IsWindowReady();

        while (gpuUploads < MaxGpuUploadsPerTick && emptyTransitions < 64 && _meshPayloads.TryDequeue(out var payload))
        {
            TryApplyMeshPayload(payload, hasGpu, ref gpuUploads, ref emptyTransitions);
        }
        LastGpuUploadCount = gpuUploads;
    }

    /// <summary>
    /// Applies a single completed <see cref="ChunkMeshPayload"/> (either an initial chunk load or
    /// a background dirty-chunk remesh). Stale remesh payloads whose <see cref="ChunkMeshPayload.Revision"/>
    /// is older than the chunk's current revision are discarded and re-queued for remeshing.
    /// </summary>
    public bool TryApplyMeshPayload(ChunkMeshPayload payload, bool hasGpu)
    {
        int gpuUploads = 0;
        int emptyTransitions = 0;
        return TryApplyMeshPayload(payload, hasGpu, ref gpuUploads, ref emptyTransitions);
    }

    private bool TryApplyMeshPayload(ChunkMeshPayload payload, bool hasGpu, ref int gpuUploads, ref int emptyTransitions)
    {
        if (payload.IsDirtyRemesh)
        {
            if (_remeshInFlight.TryGetValue(payload.Coord, out long activeJobId) && activeJobId == payload.RemeshJobId)
                _remeshInFlight.Remove(payload.Coord);
            if (!_chunkWorlds.TryGetValue(payload.Coord, out var currentWorld) || !ReferenceEquals(currentWorld, payload.RemeshSource)) return false;
            long currentRev = GetChunkRevision(payload.Coord);
            if (payload.Revision < currentRev)
            {
                // Chunk was modified again while the worker was meshing -> discard stale mesh and re-queue
                if (_chunkWorlds.ContainsKey(payload.Coord))
                    _dirtyChunks.Add(payload.Coord);
                return false;
            }

            if (hasGpu && payload.MeshData is not null)
            {
                UploadChunkMeshToScene(payload.Coord, payload.MeshData, null, payload.FoliageData);
                gpuUploads++;
            }
            else
            {
                emptyTransitions++;
            }
            return true;
        }

        var record = _streamingState.GetOrCreate(payload.Coord);
        if (record.State != ChunkLifecycleState.PendingGpuUpload)
            return false;

        bool hasGeometry = payload.MeshData is not null && payload.MeshData.TotalTriangleCount > 0;
        if (hasGpu && hasGeometry)
        {
            UploadChunkMeshToScene(payload.Coord, payload.MeshData!, payload.WorldData, payload.FoliageData);
            gpuUploads++;
        }
        else
        {
            emptyTransitions++;
        }

        if (record.TryTransition(ChunkLifecycleState.Active, "gpu upload complete", out _))
            OnChunkLoaded?.Invoke(payload.Coord);

        _chunkBoundaryMasks[payload.Coord] = (payload.BoundaryOpenMask, payload.BoundarySimMask);
        if (EnableFluidSimulation && _voxelSim.Enabled && ContentRegistry is not null)
        {
            _voxelSim.Bind(this, ContentRegistry);
            _voxelSim.EnqueueDiscoveredCells(payload.InitialSimCells);
            if (_multiChunkStreamingEnabled)
                WakeCrossChunkBoundarySimCells(payload.Coord, payload.BoundaryOpenMask, payload.BoundarySimMask);
        }

        return true;
    }

    /// <summary>
    /// Worker-safe discovery of initially active cellular simulation cells inside a single chunk,
    /// using only the chunk's own octree (zero cross-chunk lookups or main-thread work).
    /// Also computes 6-bit face masks (<paramref name="boundaryOpenMask"/> and <paramref name="boundarySimMask"/>)
    /// so cross-chunk boundary wake-ups are O(1)-gated when adjacent chunks become active.
    /// </summary>
    public static List<VoxelCellCoord>? DiscoverChunkSimulationCells(
        OctreeChunkCoord coord,
        EditableOctreeWorld world,
        float chunkWorldSize,
        int cellDepth,
        WorldContentRegistry? registry,
        out byte boundaryOpenMask,
        out byte boundarySimMask)
    {
        boundaryOpenMask = 0;
        boundarySimMask = 0;

        if (registry is null || world is null)
            return null;

        // O(1) fast-path for completely empty air chunks
        if (!world.Root.IsInternal && world.Root.LeafState == OctreeCellState.Empty)
        {
            boundaryOpenMask = 0x3F;
            return null;
        }

        int size = (int)MathF.Round(chunkWorldSize);
        if (size <= 0)
            return null;

        var origin = coord.ToWorldOrigin(chunkWorldSize);
        int ox = (int)MathF.Round(origin.X);
        int oy = (int)MathF.Round(origin.Y);
        int oz = (int)MathF.Round(origin.Z);

        List<VoxelCellCoord>? discovered = null;
        byte openMask = 0;
        byte simMask = 0;

        bool InspectLocal(int lx, int ly, int lz, out bool isSolid, out string? blockId)
        {
            isSolid = false;
            blockId = null;
            if ((uint)lx >= (uint)size || (uint)ly >= (uint)size || (uint)lz >= (uint)size)
                return false;

            var n = world.Root;
            int minX = 0, minY = 0, minZ = 0;
            int curSize = size;
            int d = 0;
            while (n.IsInternal)
            {
                if (d == cellDepth && HasAnyEmptyDescendant(n))
                    return true; // sub-voxel opening behaves as passable/empty

                curSize >>= 1;
                int midX = minX + curSize;
                int midY = minY + curSize;
                int midZ = minZ + curSize;
                byte child = 0;
                if (lx >= midX) { child |= 1; minX = midX; }
                if (ly >= midY) { child |= 2; minY = midY; }
                if (lz >= midZ) { child |= 4; minZ = midZ; }
                n = n.GetChildOrThrow(child);
                d++;
            }

            isSolid = n.LeafState == OctreeCellState.Solid;
            blockId = n.BlockId;
            return true;
        }

        bool IsLocalOpenFor(int lx, int ly, int lz, string? sourceBlockId, bool sourceIsFluid)
        {
            if (!InspectLocal(lx, ly, lz, out bool nSolid, out var nBlock))
                return false;
            if (!nSolid)
                return true;
            if (sourceIsFluid && registry.TryGetBlock(nBlock, out var nDef) && nDef.IsFluid
                && !string.Equals(nBlock, sourceBlockId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        }

        void MarkFaceBits(int lx, int ly, int lz, int nodeSize, ref byte mask)
        {
            if (lx == 0) mask |= BoundaryBitNegX;
            if (lx + nodeSize >= size) mask |= BoundaryBitPosX;
            if (ly == 0) mask |= BoundaryBitNegY;
            if (ly + nodeSize >= size) mask |= BoundaryBitPosY;
            if (lz == 0) mask |= BoundaryBitNegZ;
            if (lz + nodeSize >= size) mask |= BoundaryBitPosZ;
        }

        void Walk(EditableOctreeNode node, int lx, int ly, int lz, int nodeSize, int depth)
        {
            if (!node.IsInternal)
            {
                if (node.LeafState == OctreeCellState.Empty)
                {
                    MarkFaceBits(lx, ly, lz, nodeSize, ref openMask);
                    return;
                }

                if (depth < cellDepth)
                    return;

                // Submerged shoreline terrain blocks stay dormant on chunk load and only wake on_neighbor_changed.
                if (!registry.HasOnLoadDiscovery(node.BlockId, node.ResourceId, node.CoverId, node.EffectId, out bool requireExposed, submergedFluidId: null))
                    return;

                MarkFaceBits(lx, ly, lz, nodeSize, ref simMask);

                int wx = ox + lx;
                int wy = oy + ly;
                int wz = oz + lz;

                if (!requireExposed)
                {
                    discovered ??= [];
                    discovered.Add(new VoxelCellCoord(wx, wy, wz));
                    return;
                }

                bool isPureFluid = registry.TryGetBlock(node.BlockId, out var bDef) && bDef.IsFluid;
                bool isSubmergedFeeder = !isPureFluid && !string.IsNullOrWhiteSpace(node.SubmergedFluidId);
                string? fluidId = isPureFluid ? bDef!.Id : node.SubmergedFluidId;

                // Never check y+1 (air above a settled ocean surface must NOT wake the ocean).
                bool exposed = (!isSubmergedFeeder && ly > 0 && IsLocalOpenFor(lx, ly - 1, lz, fluidId, isPureFluid || isSubmergedFeeder))
                    || IsLocalOpenFor(lx + 1, ly, lz, fluidId, isPureFluid || isSubmergedFeeder)
                    || IsLocalOpenFor(lx - 1, ly, lz, fluidId, isPureFluid || isSubmergedFeeder)
                    || IsLocalOpenFor(lx, ly, lz + 1, fluidId, isPureFluid || isSubmergedFeeder)
                    || IsLocalOpenFor(lx, ly, lz - 1, fluidId, isPureFluid || isSubmergedFeeder);

                if (exposed)
                {
                    discovered ??= [];
                    discovered.Add(new VoxelCellCoord(wx, wy, wz));
                }
                return;
            }

            if (depth >= cellDepth)
            {
                if (HasAnyEmptyDescendant(node))
                    MarkFaceBits(lx, ly, lz, nodeSize, ref openMask);
                return;
            }

            int childSize = nodeSize >> 1;
            for (byte c = 0; c < 8; c++)
            {
                int cx = lx + (((c & 1) != 0) ? childSize : 0);
                int cy = ly + (((c & 2) != 0) ? childSize : 0);
                int cz = lz + (((c & 4) != 0) ? childSize : 0);
                Walk(node.GetChildOrThrow(c), cx, cy, cz, childSize, depth + 1);
            }
        }

        Walk(world.Root, 0, 0, 0, size, 0);
        boundaryOpenMask = openMask;
        boundarySimMask = simMask;
        return discovered;
    }

    private void WakeCrossChunkBoundarySimCells(OctreeChunkCoord coord, byte myOpenMask, byte mySimMask)
    {
        if (ContentRegistry is null || (myOpenMask == 0 && mySimMask == 0))
            return;

        int size = (int)MathF.Round(ChunkWorldSize);
        if (size <= 0)
            return;

        var origin = coord.ToWorldOrigin(ChunkWorldSize);
        int ox = (int)MathF.Round(origin.X);
        int oy = (int)MathF.Round(origin.Y);
        int oz = (int)MathF.Round(origin.Z);

        void TryWakePair(int openX, int openY, int openZ, int simX, int simY, int simZ)
        {
            if (!TryInspectVoxelLayersAt(openX, openY, openZ, out bool openSolid, out _, out _, out _, out _, out _, out _) || openSolid)
                return;
            if (!TryInspectVoxelLayersAt(simX, simY, simZ, out bool simSolid, out var bId, out var rId, out var cId, out var eId, out _, out var subId) || !simSolid)
                return;
            if (ContentRegistry.HasOnLoadDiscovery(bId, rId, cId, eId, out _, subId))
                _voxelSim.Schedule(simX, simY, simZ);
        }

        // -X face (neighbor at coord.X - 1)
        if (_chunkBoundaryMasks.TryGetValue(new OctreeChunkCoord(coord.X - 1, coord.Y, coord.Z), out var negX))
        {
            bool wakeNeighbor = (myOpenMask & BoundaryBitNegX) != 0 && (negX.SimMask & BoundaryBitPosX) != 0;
            bool wakeSelf = (mySimMask & BoundaryBitNegX) != 0 && (negX.OpenMask & BoundaryBitPosX) != 0;
            if (wakeNeighbor || wakeSelf)
            {
                for (int dy = 0; dy < size; dy++)
                {
                    for (int dz = 0; dz < size; dz++)
                    {
                        if (wakeNeighbor) TryWakePair(ox, oy + dy, oz + dz, ox - 1, oy + dy, oz + dz);
                        if (wakeSelf) TryWakePair(ox - 1, oy + dy, oz + dz, ox, oy + dy, oz + dz);
                    }
                }
            }
        }

        // +X face (neighbor at coord.X + 1)
        if (_chunkBoundaryMasks.TryGetValue(new OctreeChunkCoord(coord.X + 1, coord.Y, coord.Z), out var posX))
        {
            bool wakeNeighbor = (myOpenMask & BoundaryBitPosX) != 0 && (posX.SimMask & BoundaryBitNegX) != 0;
            bool wakeSelf = (mySimMask & BoundaryBitPosX) != 0 && (posX.OpenMask & BoundaryBitNegX) != 0;
            if (wakeNeighbor || wakeSelf)
            {
                for (int dy = 0; dy < size; dy++)
                {
                    for (int dz = 0; dz < size; dz++)
                    {
                        if (wakeNeighbor) TryWakePair(ox + size - 1, oy + dy, oz + dz, ox + size, oy + dy, oz + dz);
                        if (wakeSelf) TryWakePair(ox + size, oy + dy, oz + dz, ox + size - 1, oy + dy, oz + dz);
                    }
                }
            }
        }

        // -Z face (neighbor at coord.Z - 1)
        if (_chunkBoundaryMasks.TryGetValue(new OctreeChunkCoord(coord.X, coord.Y, coord.Z - 1), out var negZ))
        {
            bool wakeNeighbor = (myOpenMask & BoundaryBitNegZ) != 0 && (negZ.SimMask & BoundaryBitPosZ) != 0;
            bool wakeSelf = (mySimMask & BoundaryBitNegZ) != 0 && (negZ.OpenMask & BoundaryBitPosZ) != 0;
            if (wakeNeighbor || wakeSelf)
            {
                for (int dy = 0; dy < size; dy++)
                {
                    for (int dx = 0; dx < size; dx++)
                    {
                        if (wakeNeighbor) TryWakePair(ox + dx, oy + dy, oz, ox + dx, oy + dy, oz - 1);
                        if (wakeSelf) TryWakePair(ox + dx, oy + dy, oz - 1, ox + dx, oy + dy, oz);
                    }
                }
            }
        }

        // +Z face (neighbor at coord.Z + 1)
        if (_chunkBoundaryMasks.TryGetValue(new OctreeChunkCoord(coord.X, coord.Y, coord.Z + 1), out var posZ))
        {
            bool wakeNeighbor = (myOpenMask & BoundaryBitPosZ) != 0 && (posZ.SimMask & BoundaryBitNegZ) != 0;
            bool wakeSelf = (mySimMask & BoundaryBitPosZ) != 0 && (posZ.OpenMask & BoundaryBitNegZ) != 0;
            if (wakeNeighbor || wakeSelf)
            {
                for (int dy = 0; dy < size; dy++)
                {
                    for (int dx = 0; dx < size; dx++)
                    {
                        if (wakeNeighbor) TryWakePair(ox + dx, oy + dy, oz + size - 1, ox + dx, oy + dy, oz + size);
                        if (wakeSelf) TryWakePair(ox + dx, oy + dy, oz + size, ox + dx, oy + dy, oz + size - 1);
                    }
                }
            }
        }

        // +Y neighbor (above us): if our top face is open and neighbor's bottom face has sim cells, wake neighbor's bottom cells
        if ((myOpenMask & BoundaryBitPosY) != 0
            && _chunkBoundaryMasks.TryGetValue(new OctreeChunkCoord(coord.X, coord.Y + 1, coord.Z), out var posY)
            && (posY.SimMask & BoundaryBitNegY) != 0)
        {
            int topY = oy + size - 1;
            for (int dz = 0; dz < size; dz++)
            {
                for (int dx = 0; dx < size; dx++)
                    TryWakePair(ox + dx, topY, oz + dz, ox + dx, topY + 1, oz + dz);
            }
        }

        // -Y neighbor (below us): if our bottom face has sim cells and neighbor's top face is open, wake our bottom cells
        if ((mySimMask & BoundaryBitNegY) != 0
            && _chunkBoundaryMasks.TryGetValue(new OctreeChunkCoord(coord.X, coord.Y - 1, coord.Z), out var negY)
            && (negY.OpenMask & BoundaryBitPosY) != 0)
        {
            for (int dz = 0; dz < size; dz++)
            {
                for (int dx = 0; dx < size; dx++)
                    TryWakePair(ox + dx, oy - 1, oz + dz, ox + dx, oy, oz + dz);
            }
        }
    }

    public int SeedExposedFluidsInChunk(OctreeChunkCoord coord, EditableOctreeWorld world)
    {
        if (!EnableFluidSimulation || ContentRegistry is null)
            return 0;

        int cellDepth = _multiChunkStreamingEnabled
            ? _streamChunkDepth
            : Math.Clamp((int)MathF.Round(MathF.Log2(MathF.Max(2, ChunkResolution))), 2, 6);

        var origin = coord.ToWorldOrigin(ChunkWorldSize);
        int ox = (int)MathF.Round(origin.X);
        int oy = (int)MathF.Round(origin.Y);
        int oz = (int)MathF.Round(origin.Z);
        int size = (int)MathF.Round(ChunkWorldSize);
        if (size <= 0)
            return 0;

        int seeded = 0;

        bool CanAcceptFluid(int tx, int ty, int tz, string sourceFluidId)
        {
            if (!TryInspectVoxelAt(tx, ty, tz, out bool nSolid, out var nBlock, out _, out _))
                return false;
            if (!nSolid)
                return true;
            return ContentRegistry.TryGetBlock(nBlock, out var nDef)
                && nDef.IsFluid
                && !string.Equals(nBlock, sourceFluidId, StringComparison.OrdinalIgnoreCase);
        }

        void Walk(EditableOctreeNode node, int minX, int minY, int minZ, int nodeSize, int depth)
        {
            if (!node.IsInternal)
            {
                if (node.LeafState != OctreeCellState.Solid || depth < cellDepth)
                    return;

                BlockDefinition? sDef = null;
                bool isPureFluid = ContentRegistry.TryGetBlock(node.BlockId, out var fDef) && fDef.IsFluid;
                bool isSubmerged = !isPureFluid
                    && !string.IsNullOrWhiteSpace(node.SubmergedFluidId)
                    && ContentRegistry.TryGetBlock(node.SubmergedFluidId, out sDef)
                    && sDef.IsFluid;

                if (!isPureFluid && !isSubmerged)
                    return;

                string fluidId = isPureFluid ? fDef!.Id : sDef!.Id;
                bool openBelow = isPureFluid && minY > 0 && CanAcceptFluid(minX, minY - 1, minZ, fluidId);
                bool openSide = openBelow
                    || CanAcceptFluid(minX + 1, minY, minZ, fluidId)
                    || CanAcceptFluid(minX - 1, minY, minZ, fluidId)
                    || CanAcceptFluid(minX, minY, minZ + 1, fluidId)
                    || CanAcceptFluid(minX, minY, minZ - 1, fluidId);

                if (openSide)
                {
                    _fluidSim.Enqueue(new FluidSimulation.FluidCellCoord(minX, minY, minZ));
                    seeded++;
                }
                return;
            }

            if (depth >= cellDepth)
                return;

            int childSize = nodeSize / 2;
            for (byte c = 0; c < 8; c++)
            {
                int cx = minX + (((c & 1) != 0) ? childSize : 0);
                int cy = minY + (((c & 2) != 0) ? childSize : 0);
                int cz = minZ + (((c & 4) != 0) ? childSize : 0);
                Walk(node.GetChildOrThrow(c), cx, cy, cz, childSize, depth + 1);
            }
        }

        if (world.Root.IsInternal || world.Root.LeafState == OctreeCellState.Solid)
            Walk(world.Root, ox, oy, oz, size, 0);

        // Wake adjacent fluid cells in already-loaded neighboring chunks when this chunk
        // introduces a new open flow path across a shared chunk boundary.
        void CheckNeighborFluidInto(int openX, int openY, int openZ, int adjX, int adjY, int adjZ, bool allowSubmergedFeeder)
        {
            if (!TryInspectVoxelAt(openX, openY, openZ, out bool openSolid, out _, out _, out _) || openSolid)
                return;
            if (!TryInspectVoxelAt(adjX, adjY, adjZ, out bool adjSolid, out var adjBlock, out _, out var adjSub) || !adjSolid)
                return;

            bool wake = (ContentRegistry.TryGetBlock(adjBlock, out var adjDef) && adjDef.IsFluid)
                || (allowSubmergedFeeder && !string.IsNullOrWhiteSpace(adjSub) && ContentRegistry.TryGetBlock(adjSub, out var subDef) && subDef.IsFluid);
            if (wake)
            {
                _fluidSim.Enqueue(new FluidSimulation.FluidCellCoord(adjX, adjY, adjZ));
                seeded++;
            }
        }

        if (_multiChunkStreamingEnabled)
        {
            for (int dy = 0; dy < size; dy++)
            {
                int wy = oy + dy;
                for (int d = 0; d < size; d++)
                {
                    CheckNeighborFluidInto(ox, wy, oz + d, ox - 1, wy, oz + d, allowSubmergedFeeder: true);
                    CheckNeighborFluidInto(ox + size - 1, wy, oz + d, ox + size, wy, oz + d, allowSubmergedFeeder: true);
                    CheckNeighborFluidInto(ox + d, wy, oz, ox + d, wy, oz - 1, allowSubmergedFeeder: true);
                    CheckNeighborFluidInto(ox + d, wy, oz + size - 1, ox + d, wy, oz + size, allowSubmergedFeeder: true);
                }
            }

            int topY = oy + size - 1;
            for (int dz = 0; dz < size; dz++)
            {
                for (int dx = 0; dx < size; dx++)
                    CheckNeighborFluidInto(ox + dx, topY, oz + dz, ox + dx, topY + 1, oz + dz, allowSubmergedFeeder: false);
            }
        }

        return seeded;
    }

    private void PumpGpuUnloads()
    {
        int unloads = 0;
        int limit = Math.Max(1, MaxGpuUnloadsPerTick);
        while (unloads < limit && _pendingGpuUnloads.TryDequeue(out var coord))
        {
            if (_chunkRenderBuckets.TryGetValue(coord, out var bucket))
            {
                bucket.Destroy();
                _chunkRenderBuckets.Remove(coord);
                ShadowGeometryRevision++;
            }

            if (ChunkPersistenceSaver is not null)
            {
                if (_unsavedChunks.TryRemove(coord, out _) && _chunkWorlds.TryGetValue(coord, out var unsavedWorld))
                {
                    try
                    {
                        ChunkPersistenceSaver(coord, unsavedWorld);
                    }
                    catch (Exception ex)
                    {
                        _unsavedChunks[coord] = 1;
                        _logger.LogError($"Failed to flush edited chunk {coord} on unload: {ex.Message}");
                    }
                }

                if (!_unsavedChunks.ContainsKey(coord))
                {
                    _chunkWorlds.TryRemove(coord, out _);
                    _dirtyChunks.Remove(coord);
                }
            }
            else if (!_editedChunks.Contains(coord))
            {
                _chunkWorlds.TryRemove(coord, out _);
                _dirtyChunks.Remove(coord);
            }

            _voxelSim.OnChunkUnloaded(coord);
            _chunkBoundaryMasks.TryRemove(coord, out _);
            _chunkRevisions.TryRemove(coord, out _);
            _chunkContentRevisions.TryRemove(coord, out _);
            _remeshInFlight.Remove(coord);

            if (_streamingState.TryGetChunk(coord, out var record))
            {
                bool didUnload = record.TryTransition(ChunkLifecycleState.Unloaded, "unload complete", out _);
                _streamingUnloadCandidates.Remove(record);
                if (didUnload)
                    OnChunkUnloaded?.Invoke(coord);
            }
            unloads++;
        }
    }

    private void PumpDirtyChunkRemeshes() => PumpDirtyChunkRemeshes(Raylib.IsWindowReady());

    private void PumpDirtyChunkRemeshes(bool hasGpu)
    {
        while (_failedRemeshes.TryDequeue(out var failed))
        {
            if (_remeshInFlight.TryGetValue(failed.Coord, out long activeJobId) && activeJobId == failed.JobId)
                _remeshInFlight.Remove(failed.Coord);
        }

        if (_dirtyChunks.Count == 0 || !_multiChunkStreamingEnabled)
            return;

        if (!hasGpu)
        {
            _dirtyChunks.Clear();
            return;
        }

        int maxBatch = Math.Max(1, MaxDirtyRemeshesPerFrame);
        float chunkSize = ChunkWorldSize;
        float halfChunk = chunkSize * 0.5f;
        var focusPos = FocusPosition;

        // Prioritize visible chunks first, then nearest to camera/focus.
        var candidates = new List<(OctreeChunkCoord Coord, int Priority, float DistSq)>(_dirtyChunks.Count);
        foreach (var coord in _dirtyChunks)
        {
            if (_remeshInFlight.ContainsKey(coord))
                continue;

            int visPriority = (_chunkRenderBuckets.TryGetValue(coord, out var bucket) && bucket.IsVisibleThisFrame) ? 0 : 1;
            var origin = coord.ToWorldOrigin(chunkSize);
            var center = new Vector3(origin.X + halfChunk, origin.Y + halfChunk, origin.Z + halfChunk);
            candidates.Add((coord, visPriority, Vector3.DistanceSquared(focusPos, center)));
        }

        if (candidates.Count == 0)
            return;

        candidates.Sort(static (a, b) =>
        {
            int cmp = a.Priority.CompareTo(b.Priority);
            return cmp != 0 ? cmp : a.DistSq.CompareTo(b.DistSq);
        });

        bool smoothNormals = SmoothTerrainNormals;
        var registry = ContentRegistry;
        bool genWater = HasVoxelWaterEnabled;
        bool buildFoliage = FoliageEnabled && registry is not null;
        float foliageDensity = FoliageDensity;
        int seed = _streamWorldSeed;
        var provider = BiomeProvider;
        var catalog = _streamBiomeCatalog;
        var templates = _streamTemplateCatalog;
        var stamps = _streamStampCatalog;
        long jobEpoch = Interlocked.Read(ref _streamEpoch);

        double budgetTicks = Math.Max(0.2, RemeshDispatchBudgetMs) * (System.Diagnostics.Stopwatch.Frequency / 1000.0);
        long dispatchStart = System.Diagnostics.Stopwatch.GetTimestamp();
        int dispatched = 0;

        for (int i = 0; i < candidates.Count && dispatched < maxBatch; i++)
        {
            if (dispatched > 0 && (System.Diagnostics.Stopwatch.GetTimestamp() - dispatchStart) >= budgetTicks)
                break;

            var coord = candidates[i].Coord;
            _dirtyChunks.Remove(coord);

            if (!_chunkWorlds.TryGetValue(coord, out var world))
                continue;

            // Capture an immutable snapshot of the chunk octree + current revision on the main thread
            // so the background worker can mesh safely without racing live edits.
            long expectedRev = GetChunkRevision(coord);
            var rootSnapshot = world.Root.CloneDeep();
            long jobId = ++_nextRemeshJobId;
            _remeshInFlight[coord] = jobId;
            dispatched++;

            TaskManager.EnqueueBackground(() =>
            {
                try
                {
                    if (Interlocked.Read(ref _streamEpoch) != jobEpoch)
                    {
                        _failedRemeshes.Enqueue((coord, jobId));
                        return;
                    }

                    var worldOrigin = coord.ToWorldOrigin(chunkSize);
                    Func<Vector3, OctreeMesher.ExternalNeighborSample>? externalSampler =
                        (catalog is not null && templates is not null)
                            ? p => SampleExternalNeighbor(p, chunkSize, seed, provider, catalog, templates, stamps, registry, genWater)
                            : null;

                    var weightScratch = new List<BiomeWeight>(4);
                    Func<Vector3, float, OctreeBiomeTerrainGenerator.BiomeSurfaceBlendSample>? biomeBlendSampler =
                        catalog is not null
                            ? (pos, slope) => OctreeBiomeTerrainGenerator.SampleSecondaryBiomeSurface(provider, catalog, pos.X, pos.Y, pos.Z, slope, seed, weightScratch)
                            : null;

                    var meshResult = OctreeMesher.GenerateMesh(
                        rootSnapshot,
                        origin: worldOrigin,
                        size: chunkSize,
                        depth: 0,
                        smoothFacePredicate: face => smoothNormals && face == OctreeFace.Top,
                        contentRegistry: registry,
                        externalNeighborSampler: externalSampler,
                        biomeBlendSampler: biomeBlendSampler);

                    if (Interlocked.Read(ref _streamEpoch) != jobEpoch)
                    {
                        _failedRemeshes.Enqueue((coord, jobId));
                        return;
                    }

                    Dictionary<string, FoliageMeshData>? foliageData = null;
                    if (buildFoliage && registry is not null && meshResult.FoliageSurfaces.Count > 0)
                    {
                        foliageData = ChunkFoliageBuilder.BuildFromSurfaces(
                            meshResult.FoliageSurfaces,
                            registry,
                            seed,
                            foliageDensity);
                    }

                    var remeshPayload = new ChunkMeshPayload(
                        coord,
                        DeterministicChunkHash(coord),
                        meshResult.TotalVertexCount,
                        meshResult,
                        WorldData: null,
                        FoliageData: foliageData,
                        Revision: expectedRev,
                        IsDirtyRemesh: true,
                        RemeshSource: world,
                        RemeshJobId: jobId);

                    lock (_streamEpochLock)
                    {
                        if (Interlocked.Read(ref _streamEpoch) == jobEpoch)
                            _meshPayloads.Enqueue(remeshPayload);
                        else
                            _failedRemeshes.Enqueue((coord, jobId));
                    }
                }
                catch (Exception ex)
                {
                    _failedRemeshes.Enqueue((coord, jobId));
                    _logger.LogError($"Async remesh for chunk {coord} failed: {ex.Message}");
                }
            });
        }
    }

    private void UploadChunkMeshToScene(
        OctreeChunkCoord coord,
        OctreeMesher.MeshResult meshResult,
        EditableOctreeWorld? world,
        Dictionary<string, FoliageMeshData>? foliageData)
    {
        if (meshResult.TotalTriangleCount == 0)
        {
            if (_chunkRenderBuckets.TryGetValue(coord, out var emptyBucket))
            {
                if (emptyBucket.ShadowVertexCount > 0)
                    ShadowGeometryRevision++;
                emptyBucket.Destroy();
                _chunkRenderBuckets.Remove(coord);
            }
            return;
        }

        bool isNewBucket = false;
        if (!_chunkRenderBuckets.TryGetValue(coord, out var bucket))
        {
            bucket = new ChunkRenderBucket();
            _chunkRenderBuckets[coord] = bucket;
            isNewBucket = true;
        }

        int prevShadowVertexCount = bucket.ShadowVertexCount;
        var prevShadowMin = bucket.ShadowMin;
        var prevShadowMax = bucket.ShadowMax;

        Func<Vector3, Color>? vertexColorResolver = null;
        if (DebugColorByLeafDepth && world is not null)
        {
            int maxLeafDepth = Math.Max(1, ComputeMaxLeafDepth(world.Root, depth: 0));
            var origin = coord.ToWorldOrigin(ChunkWorldSize);
            float size = ChunkWorldSize;
            vertexColorResolver = p => ResolveDepthDebugColor(world.Root, origin, size, p, maxLeafDepth);
        }

        bucket.ClearGeometry();
        bucket.ShadowMin = new Vector3(float.PositiveInfinity);
        bucket.ShadowMax = new Vector3(float.NegativeInfinity);
        int newShadowVertexCount = 0;
        foreach (var (key, vertices) in meshResult.VerticesByMaterial)
        {
            if (meshResult.OpacityByMaterial.TryGetValue(key, out var opacity) && opacity == VoxelOpacity.Translucent)
                continue;
            newShadowVertexCount += vertices.Count;
            foreach (var vertex in vertices)
            {
                bucket.ShadowMin = Vector3.Min(bucket.ShadowMin, vertex);
                bucket.ShadowMax = Vector3.Max(bucket.ShadowMax, vertex);
            }
        }
        bucket.ShadowVertexCount = newShadowVertexCount;

        // Only invalidate cached shadow map when shadow-casting (opaque/cutout) geometry actually changed.
        if (isNewBucket
            || newShadowVertexCount != prevShadowVertexCount
            || bucket.ShadowMin != prevShadowMin
            || bucket.ShadowMax != prevShadowMax)
        {
            ShadowGeometryRevision++;
        }

        if (EnableLightingShader && !_terrainShader.IsReady)
            _terrainShader.TryInitialize();

        bool canUseAtlasBatching = EnableLightingShader && _terrainShader.IsReady && ContentRegistry is not null;
        if (canUseAtlasBatching)
        {
            var opaquePassMats = new List<(string Key, int TileId, Color Tint)>();
            var cutoutPassMats = new List<(string Key, int TileId, Color Tint)>();
            var translucentPassMats = new List<(string Key, int TileId, Color Tint)>();
            var fallbackMats = new List<string>();

            foreach (var material in meshResult.VerticesByMaterial.Keys.OrderBy(static m => m, StringComparer.Ordinal))
            {
                var opacity = meshResult.OpacityByMaterial.TryGetValue(material, out var op) ? op : VoxelOpacity.Opaque;
                if (_terrainAtlas.TryGetOrAddTile(material, _textureCompositor, ContentRegistry, out int tileId))
                {
                    // Also pre-register any neighbor BlendMaterial keys referenced by this material's boundary vertices
                    if (meshResult.BlendMaterialsByMaterial.TryGetValue(material, out var blendMats))
                    {
                        for (int i = 0; i < blendMats.Count; i++)
                        {
                            var bm = blendMats[i];
                            if (!string.IsNullOrWhiteSpace(bm) && !_terrainAtlas.TryGetTileIndex(bm, out _))
                                _terrainAtlas.TryGetOrAddTile(bm, _textureCompositor, ContentRegistry, out _);
                        }
                    }

                    // Atlas textures already carry their own albedo colors; only apply alpha/overrides cleanly
                    var tint = ResolveAtlasVertexTint(material, opacity);
                    if (opacity == VoxelOpacity.Cutout) cutoutPassMats.Add((material, tileId, tint));
                    else if (opacity == VoxelOpacity.Translucent) translucentPassMats.Add((material, tileId, tint));
                    else opaquePassMats.Add((material, tileId, tint));
                }
                else
                {
                    fallbackMats.Add(material);
                }
            }

            if (opaquePassMats.Count > 0 && TryBuildBatchedAtlasMeshes(meshResult, opaquePassMats, vertexColorResolver, out var opaqueMeshes))
                bucket.AtlasOpaqueMeshes.AddRange(opaqueMeshes);
            if (cutoutPassMats.Count > 0 && TryBuildBatchedAtlasMeshes(meshResult, cutoutPassMats, vertexColorResolver, out var cutoutMeshes))
                bucket.AtlasCutoutMeshes.AddRange(cutoutMeshes);
            if (translucentPassMats.Count > 0 && TryBuildBatchedAtlasMeshes(meshResult, translucentPassMats, null, out var translucentMeshes))
                bucket.AtlasTranslucentMeshes.AddRange(translucentMeshes);

            for (int f = 0; f < fallbackMats.Count; f++)
            {
                var material = fallbackMats[f];
                var opacity = meshResult.OpacityByMaterial.TryGetValue(material, out var op) ? op : VoxelOpacity.Opaque;
                var gpuMaterial = GetOrCreateMaterial(material);
                var tint = ResolveMaterialVertexColor(material, opacity);
                var resolver = opacity == VoxelOpacity.Translucent ? null : vertexColorResolver;
                if (!TryBuildRaylibMeshesForMaterial(meshResult, material, tint, resolver, out var meshes) || meshes.Count == 0)
                    continue;
                var targetList = opacity switch
                {
                    VoxelOpacity.Cutout => bucket.CutoutMeshes,
                    VoxelOpacity.Translucent => bucket.TranslucentMeshes,
                    _ => bucket.OpaqueMeshes,
                };
                for (int i = 0; i < meshes.Count; i++)
                    targetList.Add(new RenderableMesh(meshes[i], gpuMaterial));
            }
        }
        else
        {
            foreach (var material in meshResult.VerticesByMaterial.Keys.OrderBy(static m => m, StringComparer.Ordinal))
            {
                var opacity = meshResult.OpacityByMaterial.TryGetValue(material, out var op) ? op : VoxelOpacity.Opaque;
                var gpuMaterial = GetOrCreateMaterial(material);
                var tint = ResolveMaterialVertexColor(material, opacity);
                var resolver = opacity == VoxelOpacity.Translucent ? null : vertexColorResolver;

                if (!TryBuildRaylibMeshesForMaterial(meshResult, material, tint, resolver, out var meshes) || meshes.Count == 0)
                    continue;

                var targetList = opacity switch
                {
                    VoxelOpacity.Cutout => bucket.CutoutMeshes,
                    VoxelOpacity.Translucent => bucket.TranslucentMeshes,
                    _ => bucket.OpaqueMeshes,
                };

                for (int i = 0; i < meshes.Count; i++)
                {
                    targetList.Add(new RenderableMesh(meshes[i], gpuMaterial));
                }
            }
        }

        int foliageTris = 0;
        bucket.FoliageMin = new Vector3(float.PositiveInfinity);
        bucket.FoliageMax = new Vector3(float.NegativeInfinity);
        if (foliageData is not null && foliageData.Count > 0)
        {
            foreach (var kv in foliageData)
            {
                if (kv.Value.Indices.Count < 3)
                    continue;

                if (!TryGetOrCreateFoliageMaterial(kv.Key, out var foliageMat))
                    continue;

                if (!TryBuildRaylibFoliageMeshes(kv.Value, out var fMeshes))
                    continue;

                foreach (var vertex in kv.Value.Vertices)
                {
                    bucket.FoliageMin = Vector3.Min(bucket.FoliageMin, vertex);
                    bucket.FoliageMax = Vector3.Max(bucket.FoliageMax, vertex);
                }

                for (int i = 0; i < fMeshes.Count; i++)
                {
                    bucket.FoliageMeshes.Add(new RenderableMesh(fMeshes[i], foliageMat));
                }
                foliageTris += kv.Value.Indices.Count / 3;
            }
        }

        bucket.VertexCount = meshResult.TotalVertexCount;
        bucket.TriangleCount = meshResult.TotalTriangleCount;
        bucket.FoliageTriangleCount = foliageTris;
    }

    private void UploadMeshResultToSingleMap(
        OctreeMesher.MeshResult meshResult,
        Node containerNode,
        Dictionary<string, List<Node3D>> nodeMap,
        string namePrefix,
        Func<Vector3, Color>? vertexColorResolver)
    {
        var activeMaterials = new HashSet<string>(StringComparer.Ordinal);
        foreach (var material in meshResult.VerticesByMaterial.Keys.OrderBy(static m => m, StringComparer.Ordinal))
        {
            var opacity = meshResult.OpacityByMaterial.TryGetValue(material, out var op) ? op : VoxelOpacity.Opaque;
            var gpuMaterial = GetOrCreateMaterial(material);
            var tint = ResolveMaterialVertexColor(material, opacity);
            if (!TryBuildRaylibMeshesForMaterial(meshResult, material, tint, vertexColorResolver, out var meshes) || meshes.Count == 0)
                continue;

            if (!nodeMap.TryGetValue(material, out var nodes))
            {
                nodes = new List<Node3D>(meshes.Count);
                nodeMap[material] = nodes;
            }

            while (nodes.Count < meshes.Count)
            {
                var node = new Node3D { Name = $"{namePrefix}_{material}_{nodes.Count}" };
                nodes.Add(node);
                containerNode.AddChild(node);
            }

            for (int i = 0; i < meshes.Count; i++)
                nodes[i].AttachDynamicMesh(meshes[i], gpuMaterial);

            for (int i = nodes.Count - 1; i >= meshes.Count; i--)
            {
                var staleNode = nodes[i];
                containerNode.RemoveChild(staleNode);
                staleNode.Destroy();
                nodes.RemoveAt(i);
            }

            activeMaterials.Add(material);
        }

        var stale = nodeMap.Keys.Where(k => !activeMaterials.Contains(k)).ToArray();
        for (int i = 0; i < stale.Length; i++)
        {
            var key = stale[i];
            var nodes = nodeMap[key];
            for (int n = 0; n < nodes.Count; n++)
            {
                containerNode.RemoveChild(nodes[n]);
                nodes[n].Destroy();
            }
            nodeMap.Remove(key);
        }
    }

    private void PumpGenerationApply()
    {
        if (!_pendingGenerationResults.TryDequeue(out var pending))
            return;

        EditableWorld.Root.OverwriteFrom(pending.RootSnapshot);

        var finalHash = EditableWorld.ComputeDeterministicStateHash();
        if (!string.Equals(finalHash, pending.ExpectedHash, StringComparison.Ordinal))
        {
            _logger.LogWarning($"Async generation hash mismatch: expected={pending.ExpectedHash} actual={finalHash}");
        }

        LastGenerationHash = finalHash;
        LastGenerationAppliedCommandCount = pending.AppliedCommandCount;
        MarkMeshDirty();
    }

    private bool _remoteAuthority;
    /// <summary>Keep local simulation disabled while terrain is controlled by a remote server.</summary>
    public void BindRemoteAuthority()
    {
        _remoteAuthority = true;
        EnableFluidSimulation = false;
        _voxelSim.Enabled = false;
    }

    /// <summary>Teardown only: invalidate queued generation/remesh jobs before releasing a world.</summary>
    public void StopStreaming()
    {
        ReloadAllChunksFromPersistence();
        _streamHasPendingWork = false;
    }

    public void UnloadAllGpuResources()
    {
        if (!Raylib.IsWindowReady())
            return;

        foreach (var bucket in _chunkRenderBuckets.Values)
            bucket.Destroy();
        _chunkRenderBuckets.Clear();
        ShadowGeometryRevision++;

        foreach (var list in _materialMeshNodes.Values)
        {
            for (int i = 0; i < list.Count; i++)
            {
                _meshRootNode?.RemoveChild(list[i]);
                list[i].Destroy();
            }
        }
        _materialMeshNodes.Clear();

        foreach (var tex in _legacyTextureCache.Values)
        {
            if (tex.Id > 0)
                Raylib.UnloadTexture(tex);
        }
        _legacyTextureCache.Clear();
        _texturedMaterials.Clear();

        _materialCache.Clear();
        _foliageMaterialCache.Clear();
        _terrainAtlas.Dispose();
        _atlasMaterialInitialized = false;
        _vertexColorLitMaterialInitialized = false;
        _textureCompositor.Dispose();
        _foliageShader.Dispose();
        _terrainShader.Dispose();
        _instancedTerrainShader.Dispose();
    }

    private static string DeterministicChunkHash(OctreeChunkCoord coord)
        => $"{coord.X}:{coord.Y}:{coord.Z}";

    public void SetMaterialVertexColorOverride(string materialId, Color color)
    {
        if (string.IsNullOrWhiteSpace(materialId))
            return;

        _materialVertexColorOverrides[materialId.Trim()] = color;
        MarkMeshDirty();
        MarkAllLoadedChunksDirty();
    }

    public bool TryGetMaterialVertexColorOverride(string materialId, out Color color)
    {
        if (string.IsNullOrWhiteSpace(materialId))
        {
            color = default;
            return false;
        }

        return _materialVertexColorOverrides.TryGetValue(materialId.Trim(), out color);
    }

    public void ClearMaterialVertexColorOverride(string materialId)
    {
        if (string.IsNullOrWhiteSpace(materialId))
            return;

        if (_materialVertexColorOverrides.Remove(materialId.Trim()))
        {
            MarkMeshDirty();
            MarkAllLoadedChunksDirty();
        }
    }

    // ==================== Raylib Mesh & Material Helpers ====================

    private static bool TryBuildRaylibFoliageMeshes(FoliageMeshData data, out List<Mesh> meshes)
    {
        var built = new List<Mesh>();
        if (data.Vertices.Count == 0 || data.Indices.Count < 3)
        {
            meshes = built;
            return false;
        }

        int totalIndices = data.Indices.Count;
        var verts = new List<Vector3>(512);
        var norms = new List<Vector3>(512);
        var uvs = new List<Vector2>(512);
        var inds = new List<ushort>(768);
        var remap = new Dictionary<int, ushort>(512);

        void Commit()
        {
            if (verts.Count == 0 || inds.Count == 0) return;
            var mesh = new Mesh(verts.Count, inds.Count / 3);
            mesh.AllocVertices();
            mesh.AllocNormals();
            mesh.AllocTexCoords();
            mesh.AllocColors();
            mesh.AllocIndices();

            var vSpan = mesh.VerticesAs<float>();
            var nSpan = mesh.NormalsAs<float>();
            var tSpan = mesh.TexCoordsAs<float>();
            var cSpan = mesh.ColorsAs<byte>();
            var iSpan = mesh.IndicesAs<ushort>();

            for (int i = 0; i < verts.Count; i++)
            {
                int vi = i * 3;
                vSpan[vi + 0] = verts[i].X;
                vSpan[vi + 1] = verts[i].Y;
                vSpan[vi + 2] = verts[i].Z;
                nSpan[vi + 0] = norms[i].X;
                nSpan[vi + 1] = norms[i].Y;
                nSpan[vi + 2] = norms[i].Z;
                int ti = i * 2;
                tSpan[ti + 0] = uvs[i].X;
                tSpan[ti + 1] = uvs[i].Y;
                int ci = i * 4;
                cSpan[ci + 0] = 255;
                cSpan[ci + 1] = 255;
                cSpan[ci + 2] = 255;
                cSpan[ci + 3] = 255;
            }
            for (int i = 0; i < inds.Count; i++)
                iSpan[i] = inds[i];

            Raylib.UploadMesh(ref mesh, false);
            built.Add(mesh);
            verts.Clear(); norms.Clear(); uvs.Clear(); inds.Clear(); remap.Clear();
        }

        ushort Map(int src)
        {
            if (remap.TryGetValue(src, out var m)) return m;
            m = (ushort)verts.Count;
            remap[src] = m;
            verts.Add(data.Vertices[src]);
            norms.Add(data.Normals[src]);
            uvs.Add(data.UVs[src]);
            return m;
        }

        for (int i = 0; i + 2 < totalIndices; i += 3)
        {
            int a = data.Indices[i];
            int b = data.Indices[i + 1];
            int c = data.Indices[i + 2];
            int need = (remap.ContainsKey(a) ? 0 : 1) + (remap.ContainsKey(b) ? 0 : 1) + (remap.ContainsKey(c) ? 0 : 1);
            if (verts.Count > 0 && verts.Count + need > ushort.MaxValue)
                Commit();
            inds.Add(Map(a));
            inds.Add(Map(b));
            inds.Add(Map(c));
        }

        Commit();
        meshes = built;
        return built.Count > 0;
    }

    private static bool TryBuildRaylibMeshesForMaterial(
        OctreeMesher.MeshResult meshResult,
        string material,
        Color tint,
        Func<Vector3, Color>? vertexColorResolver,
        out List<Mesh> meshes)
    {
        var builtMeshes = new List<Mesh>();
        if (!meshResult.VerticesByMaterial.TryGetValue(material, out var matVerts) || matVerts.Count == 0)
        {
            meshes = builtMeshes;
            return false;
        }
        if (!meshResult.IndicesByMaterial.TryGetValue(material, out var matIndices) || matIndices.Count < 3)
        {
            meshes = builtMeshes;
            return false;
        }

        meshResult.NormalsByMaterial.TryGetValue(material, out var matNormals);
        meshResult.UVsByMaterial.TryGetValue(material, out var matUvs);
        meshResult.VertexAoByMaterial.TryGetValue(material, out var matAo);

        var chunkVertices = new List<Vector3>(1024);
        var chunkNormals = new List<Vector3>(1024);
        var chunkUvs = new List<Vector2>(1024);
        var chunkAo = new List<float>(1024);
        var chunkIndices = new List<ushort>(2048);
        var remap = new Dictionary<int, ushort>(1024);

        bool CommitChunk()
        {
            if (chunkVertices.Count == 0 || chunkIndices.Count == 0)
                return false;

            var mesh = new Mesh(chunkVertices.Count, chunkIndices.Count / 3);
            mesh.AllocVertices();
            mesh.AllocNormals();
            mesh.AllocTexCoords();
            mesh.AllocColors();
            mesh.AllocIndices();

            var vertices = mesh.VerticesAs<float>();
            var normals = mesh.NormalsAs<float>();
            var texCoords = mesh.TexCoordsAs<float>();
            var colors = mesh.ColorsAs<byte>();
            var indices = mesh.IndicesAs<ushort>();

            for (int i = 0; i < chunkVertices.Count; i++)
            {
                var p = chunkVertices[i];
                int vi = i * 3;
                vertices[vi + 0] = p.X;
                vertices[vi + 1] = p.Y;
                vertices[vi + 2] = p.Z;

                var n = chunkNormals[i];
                normals[vi + 0] = n.X;
                normals[vi + 1] = n.Y;
                normals[vi + 2] = n.Z;

                var uv = chunkUvs[i];
                int ti = i * 2;
                texCoords[ti + 0] = uv.X;
                texCoords[ti + 1] = uv.Y;

                int ci = i * 4;
                var vc = vertexColorResolver?.Invoke(p) ?? tint;
                float ao = i < chunkAo.Count ? chunkAo[i] : 1.0f;
                colors[ci + 0] = (byte)Math.Clamp((int)MathF.Round(vc.R * ao), 0, 255);
                colors[ci + 1] = (byte)Math.Clamp((int)MathF.Round(vc.G * ao), 0, 255);
                colors[ci + 2] = (byte)Math.Clamp((int)MathF.Round(vc.B * ao), 0, 255);
                colors[ci + 3] = vc.A;
            }

            for (int i = 0; i < chunkIndices.Count; i++)
                indices[i] = chunkIndices[i];

            Raylib.UploadMesh(ref mesh, false);
            builtMeshes.Add(mesh);

            chunkVertices.Clear();
            chunkNormals.Clear();
            chunkUvs.Clear();
            chunkAo.Clear();
            chunkIndices.Clear();
            remap.Clear();
            return true;
        }

        static int CountNewVertices(Dictionary<int, ushort> remapTable, int a, int b, int c)
        {
            int added = remapTable.ContainsKey(a) ? 0 : 1;
            if (!remapTable.ContainsKey(b)) added++;
            if (!remapTable.ContainsKey(c)) added++;
            return added;
        }

        for (int i = 0; i + 2 < matIndices.Count; i += 3)
        {
            int ia = matIndices[i + 0];
            int ib = matIndices[i + 1];
            int ic = matIndices[i + 2];

            int newVerts = CountNewVertices(remap, ia, ib, ic);
            if (chunkVertices.Count > 0 && (chunkVertices.Count + newVerts) > ushort.MaxValue)
                CommitChunk();

            chunkIndices.Add(MapVertex(ia));
            chunkIndices.Add(MapVertex(ib));
            chunkIndices.Add(MapVertex(ic));
        }

        CommitChunk();
        meshes = builtMeshes;
        return builtMeshes.Count > 0;

        ushort MapVertex(int sourceIndex)
        {
            if (remap.TryGetValue(sourceIndex, out var mapped))
                return mapped;

            mapped = (ushort)chunkVertices.Count;
            remap[sourceIndex] = mapped;
            chunkVertices.Add(matVerts[sourceIndex]);
            chunkNormals.Add((matNormals != null && sourceIndex < matNormals.Count) ? matNormals[sourceIndex] : Vector3.UnitY);
            chunkUvs.Add((matUvs != null && sourceIndex < matUvs.Count) ? matUvs[sourceIndex] : Vector2.Zero);
            chunkAo.Add((matAo != null && sourceIndex < matAo.Count) ? matAo[sourceIndex] : 1.0f);
            return mapped;
        }
    }

    private bool TryGetOrCreateFoliageMaterial(string texturePath, out Material material)
    {
        if (_foliageMaterialCache.TryGetValue(texturePath, out material))
            return true;

        material = default;
        if (!_textureCompositor.TryGetFoliageTexture(texturePath, GenerateMipmaps, TextureFilterMode, out var tex))
            return false;

        if (!_foliageShader.IsReady)
            _foliageShader.TryInitialize();

        material = Raylib.LoadMaterialDefault();
        if (_foliageShader.IsReady)
            material.Shader = _foliageShader.Shader;
        Raylib.SetMaterialTexture(ref material, MaterialMapIndex.Albedo, tex);
        _foliageMaterialCache[texturePath] = material;
        return true;
    }

    private Material GetOrCreateMaterial(string materialId)
    {
        var key = NormalizeMaterialRenderKey(materialId);
        if (_materialCache.TryGetValue(key, out var cached))
            return cached;

        if (EnableLightingShader && !_terrainShader.IsReady)
            _terrainShader.TryInitialize();

        var material = Raylib.LoadMaterialDefault();
        if (EnableLightingShader && _terrainShader.IsReady)
            material.Shader = _terrainShader.Shader;

        // Layered orthogonal key -> compose Base + Resource + Cover + Effect dynamically
        if (key.StartsWith(LayeredTextureCompositor.LayeredKeyPrefix, StringComparison.Ordinal)
            && ContentRegistry is not null
            && _textureCompositor.TryGetOrComposeTexture(key, ContentRegistry, GenerateMipmaps, TextureFilterMode, out var layeredTex))
        {
            Raylib.SetMaterialTexture(ref material, MaterialMapIndex.Albedo, layeredTex);
            _texturedMaterials.Add(key);
        }
        else if (TryGetOrCreateLegacyTexture(key, out var legacyTex))
        {
            Raylib.SetMaterialTexture(ref material, MaterialMapIndex.Albedo, legacyTex);
            _texturedMaterials.Add(key);
        }

        _materialCache[key] = material;
        return material;
    }

    private bool TryGetOrCreateLegacyTexture(string materialRenderKey, out Texture2D texture)
    {
        if (_legacyTextureCache.TryGetValue(materialRenderKey, out texture))
            return true;

        if (!TryResolveLegacyTextureAssetPath(materialRenderKey, out var texturePath))
            return false;

        if (!_textureCompositor.TryGetSourceImageForTexture(texturePath, out var image))
            return false;

        texture = Raylib.LoadTextureFromImage(image);
        if (texture.Id == 0)
            return false;

        if (GenerateMipmaps)
            Raylib.GenTextureMipmaps(ref texture);

        var filter = (!GenerateMipmaps && TextureFilterMode == TextureFilter.Trilinear)
            ? TextureFilter.Bilinear
            : TextureFilterMode;
        Raylib.SetTextureFilter(texture, filter);
        Raylib.SetTextureWrap(texture, TextureWrap.Repeat);

        _legacyTextureCache[materialRenderKey] = texture;
        return true;
    }

    private bool TryResolveLegacyTextureAssetPath(string materialRenderKey, out string texturePath)
    {
        texturePath = string.Empty;
        if (string.IsNullOrWhiteSpace(materialRenderKey))
            return false;

        ParseMaterialRenderKey(materialRenderKey, out var materialId, out var requestedVariant);
        if (!_materialManifestCache.TryGetValue(materialId, out var manifest))
        {
            var manifestPath = $"Materials/{materialId}/material.yml";
            if (AssetLoader.Exists(manifestPath))
                manifest = AssetLoader.LoadYaml<MaterialAssetManifest>(manifestPath);
            _materialManifestCache[materialId] = manifest;
        }

        if (manifest is null)
            return false;

        string?[] candidates = requestedVariant switch
        {
            "top" => [manifest.Resolve(OctreeFace.Top), manifest.Resolve(OctreeFace.Front), manifest.Resolve(OctreeFace.Bottom)],
            "bottom" => [manifest.Resolve(OctreeFace.Bottom), manifest.Resolve(OctreeFace.Front), manifest.Resolve(OctreeFace.Top)],
            _ => [manifest.Resolve(OctreeFace.Front), manifest.Resolve(OctreeFace.Top), manifest.Resolve(OctreeFace.Bottom)],
        };
        for (int i = 0; i < candidates.Length; i++)
        {
            var c = candidates[i];
            if (string.IsNullOrWhiteSpace(c))
                continue;
            var atlasRef = TextureAtlasRef.Parse(c);
            if (!string.IsNullOrWhiteSpace(atlasRef.FilePath) && AssetLoader.Exists(atlasRef.FilePath))
            {
                texturePath = c;
                return true;
            }
        }

        return false;
    }

    private static string NormalizeMaterialRenderKey(string materialRenderKey)
        => string.IsNullOrWhiteSpace(materialRenderKey) ? "default" : materialRenderKey.Trim();

    private static void ParseMaterialRenderKey(string materialRenderKey, out string materialId, out string requestedVariant)
    {
        var normalized = NormalizeMaterialRenderKey(materialRenderKey);
        if (LayeredTextureCompositor.TryParseKey(normalized, out var baseId, out _, out _, out _, out var face))
        {
            materialId = baseId;
            requestedVariant = face == OctreeFace.Top ? "top" : (face == OctreeFace.Bottom ? "bottom" : "sides");
            return;
        }

        var parts = normalized.Split(OctreeMesher.MaterialVariantSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        materialId = parts.Length > 0 ? parts[0] : "default";
        requestedVariant = parts.Length > 1 ? parts[1].ToLowerInvariant() : "sides";
    }

    private Color ResolveMaterialVertexColor(string materialKey, VoxelOpacity opacity)
    {
        ParseMaterialRenderKey(materialKey, out var baseMaterialId, out _);

        byte alpha = 255;
        if (opacity == VoxelOpacity.Translucent && ContentRegistry is not null && ContentRegistry.TryGetBlock(baseMaterialId, out var blockDef))
        {
            alpha = (byte)Math.Clamp((int)MathF.Round(blockDef.Alpha * 255f), 40, 255);
        }

        if (TryGetMaterialVertexColorOverride(baseMaterialId, out var custom))
            return new Color(custom.R, custom.G, custom.B, alpha);

        var normalized = NormalizeMaterialRenderKey(materialKey);
        if (_texturedMaterials.Contains(normalized))
            return new Color((byte)255, (byte)255, (byte)255, alpha);

        if (string.Equals(baseMaterialId, "grass", StringComparison.OrdinalIgnoreCase))
            return new Color((byte)116, (byte)168, (byte)92, alpha);
        if (string.Equals(baseMaterialId, "dirt", StringComparison.OrdinalIgnoreCase))
            return new Color((byte)165, (byte)128, (byte)98, alpha);
        if (string.Equals(baseMaterialId, "stone", StringComparison.OrdinalIgnoreCase))
            return new Color((byte)150, (byte)152, (byte)160, alpha);
        if (string.Equals(baseMaterialId, "sand", StringComparison.OrdinalIgnoreCase))
            return new Color((byte)224, (byte)206, (byte)158, alpha);
        if (string.Equals(baseMaterialId, "snow", StringComparison.OrdinalIgnoreCase))
            return new Color((byte)238, (byte)244, (byte)252, alpha);
        if (string.Equals(baseMaterialId, "water", StringComparison.OrdinalIgnoreCase))
            return new Color((byte)42, (byte)128, (byte)192, alpha);

        return new Color((byte)188, (byte)190, (byte)194, alpha);
    }

    private static int ComputeMaxLeafDepth(EditableOctreeNode node, int depth)
    {
        if (!node.IsInternal)
            return depth;

        int max = depth;
        for (byte i = 0; i < 8; i++)
        {
            int childDepth = ComputeMaxLeafDepth(node.GetChildOrThrow(i), depth + 1);
            if (childDepth > max) max = childDepth;
        }
        return max;
    }

    private static Color ResolveDepthDebugColor(EditableOctreeNode root, Vector3 origin, float size, Vector3 position, int maxLeafDepth)
    {
        int depth = SampleLeafDepthAtPoint(root, origin, size, position);
        float t = maxLeafDepth <= 0 ? 0f : Math.Clamp((float)depth / maxLeafDepth, 0f, 1f);
        int r = (int)MathF.Round(40f + (215f * t));
        int g = (int)MathF.Round(220f - (140f * t));
        int b = (int)MathF.Round(220f - (200f * t));
        return new Color(r, g, b, 255);
    }

    private static int SampleLeafDepthAtPoint(EditableOctreeNode root, Vector3 origin, float size, Vector3 p)
    {
        if (size <= 0f) return 0;

        float x = Math.Clamp(p.X, origin.X, origin.X + size - 1e-4f);
        float y = Math.Clamp(p.Y, origin.Y, origin.Y + size - 1e-4f);
        float z = Math.Clamp(p.Z, origin.Z, origin.Z + size - 1e-4f);

        var node = root;
        var min = origin;
        float currentSize = size;
        int depth = 0;

        while (node.IsInternal)
        {
            currentSize *= 0.5f;
            float midX = min.X + currentSize;
            float midY = min.Y + currentSize;
            float midZ = min.Z + currentSize;

            byte child = 0;
            if (x >= midX) { child |= 1; min.X = midX; }
            if (y >= midY) { child |= 2; min.Y = midY; }
            if (z >= midZ) { child |= 4; min.Z = midZ; }

            node = node.GetChildOrThrow(child);
            depth++;
        }

        return depth;
    }

    private static Dictionary<string, BiomeAssetDefinition> CloneBiomeCatalog(IReadOnlyDictionary<string, BiomeAssetDefinition> biomeCatalog)
    {
        return biomeCatalog.ToDictionary(
            static kv => kv.Key,
            static kv => new BiomeAssetDefinition
            {
                Name = kv.Value.Name,
                Category = kv.Value.Category,
                Material = kv.Value.Material,
                RelativeToSeaLevel = kv.Value.RelativeToSeaLevel,
                Terrain = kv.Value.Terrain is null ? new BiomeTerrainProfile() : new BiomeTerrainProfile
                {
                    BaseHeight = kv.Value.Terrain.BaseHeight,
                    Relief = kv.Value.Terrain.Relief,
                    Frequency = kv.Value.Terrain.Frequency,
                    Octaves = kv.Value.Terrain.Octaves,
                    Persistence = kv.Value.Terrain.Persistence,
                    Lacunarity = kv.Value.Terrain.Lacunarity,
                    RidgeStrength = kv.Value.Terrain.RidgeStrength,
                    TerraceSteps = kv.Value.Terrain.TerraceSteps,
                    FeatureWidth = kv.Value.Terrain.FeatureWidth,
                    Roughness = kv.Value.Terrain.Roughness,
                    RidgeSharpness = kv.Value.Terrain.RidgeSharpness,
                    Terraces = kv.Value.Terrain.Terraces,
                },
                MacroGridSize = kv.Value.MacroGridSize,
                BiomeRegionWorldSize = kv.Value.BiomeRegionWorldSize,
                MacroSmoothPasses = kv.Value.MacroSmoothPasses,
                MacroWarpStrength = kv.Value.MacroWarpStrength,
                TemplateScatterCount = kv.Value.TemplateScatterCount,
                TemplateCategories = kv.Value.TemplateCategories?.ToList() ?? [],
                Templates = kv.Value.Templates?.ToList() ?? [],
                StampCategories = kv.Value.StampCategories?.ToList() ?? [],
                Stamps = kv.Value.Stamps?.ToList() ?? [],
                SymbolHeights = kv.Value.SymbolHeights is null
                    ? new Dictionary<string, float>(StringComparer.Ordinal)
                    : new Dictionary<string, float>(kv.Value.SymbolHeights, StringComparer.Ordinal),
                Rules = kv.Value.Rules?.Select(static r => new BiomeRuleDefinition
                {
                    Type = r.Type,
                    Height = r.Height,
                    Amplitude = r.Amplitude,
                    Frequency = r.Frequency,
                    Width = r.Width,
                    Depth = r.Depth,
                }).ToList() ?? [],
                SurfaceLayers = kv.Value.SurfaceLayers?.Select(static l => new BiomeSurfaceLayerDefinition
                {
                    Block = l.Block,
                    Cover = l.Cover,
                    MinHeight = l.MinHeight,
                    MaxHeight = l.MaxHeight,
                    MinSlope = l.MinSlope,
                    MaxSlope = l.MaxSlope,
                    NoiseJitter = l.NoiseJitter,
                    NoiseMin = l.NoiseMin,
                    NoiseMax = l.NoiseMax,
                    NoiseScale = l.NoiseScale,
                    AllowOres = l.AllowOres,
                    StrataBlocks = l.StrataBlocks?.ToList() ?? [],
                }).ToList() ?? [],
                Props = kv.Value.Props?.Select(static p => new BiomePropScatterDefinition
                {
                    Id = p.Id,
                    Model = p.Model,
                    Density = p.Density,
                    MinHeight = p.MinHeight,
                    MaxHeight = p.MaxHeight,
                    MaxSlope = p.MaxSlope,
                    VoxelScale = p.VoxelScale,
                    ScaleMin = p.ScaleMin,
                    ScaleMax = p.ScaleMax,
                    MinSpacing = p.MinSpacing,
                    RandomYaw = p.RandomYaw,
                }).ToList() ?? [],
                Caves = kv.Value.Caves is null
                    ? new BiomeCaveSettings()
                    : new BiomeCaveSettings
                    {
                        Enabled = kv.Value.Caves.Enabled,
                        Density = kv.Value.Caves.Density,
                        MinY = kv.Value.Caves.MinY,
                        MinDepthBelowSurface = kv.Value.Caves.MinDepthBelowSurface,
                        SurfaceOpeningChance = kv.Value.Caves.SurfaceOpeningChance,
                        CheeseStrength = kv.Value.Caves.CheeseStrength,
                        SpaghettiStrength = kv.Value.Caves.SpaghettiStrength,
                        NoodleStrength = kv.Value.Caves.NoodleStrength,
                        AquiferChance = kv.Value.Caves.AquiferChance,
                        AllowLava = kv.Value.Caves.AllowLava,
                        LavaMaxY = kv.Value.Caves.LavaMaxY,
                    },
            },
            StringComparer.Ordinal);
    }

    private readonly record struct RenderableMesh(Mesh Mesh, Material Material);

    private Color ResolveAtlasVertexTint(string materialKey, VoxelOpacity opacity)
    {
        ParseMaterialRenderKey(materialKey, out var baseMaterialId, out _);
        byte alpha = 255;
        if (opacity == VoxelOpacity.Translucent && ContentRegistry is not null && ContentRegistry.TryGetBlock(baseMaterialId, out var blockDef))
            alpha = (byte)Math.Clamp((int)MathF.Round(blockDef.Alpha * 255f), 40, 255);

        if (TryGetMaterialVertexColorOverride(baseMaterialId, out var custom))
            return new Color(custom.R, custom.G, custom.B, alpha);

        return new Color((byte)255, (byte)255, (byte)255, alpha);
    }

    private bool TryBuildBatchedAtlasMeshes(
        OctreeMesher.MeshResult meshResult,
        List<(string Key, int TileId, Color Tint)> entries,
        Func<Vector3, Color>? vertexColorResolver,
        out List<Mesh> meshes)
    {
        var built = new List<Mesh>(1);
        const int maxVertsPerMesh = 65000;

        var verts = new List<Vector3>(2048);
        var norms = new List<Vector3>(2048);
        var uvs = new List<Vector2>(2048);
        var cols = new List<Color>(2048);
        var tangents = new List<Vector4>(2048);
        var inds = new List<ushort>(3072);

        void Commit()
        {
            if (verts.Count == 0 || inds.Count < 3)
                return;

            var mesh = new Mesh(verts.Count, inds.Count / 3);
            mesh.AllocVertices();
            mesh.AllocNormals();
            mesh.AllocTexCoords();
            mesh.AllocColors();
            mesh.AllocTangents();
            mesh.AllocIndices();

            var vSpan = mesh.VerticesAs<float>();
            var nSpan = mesh.NormalsAs<float>();
            var tSpan = mesh.TexCoordsAs<float>();
            var cSpan = mesh.ColorsAs<byte>();
            var tanSpan = mesh.TangentsAs<float>();
            var iSpan = mesh.IndicesAs<ushort>();

            for (int i = 0; i < verts.Count; i++)
            {
                int vi = i * 3;
                vSpan[vi + 0] = verts[i].X;
                vSpan[vi + 1] = verts[i].Y;
                vSpan[vi + 2] = verts[i].Z;

                nSpan[vi + 0] = norms[i].X;
                nSpan[vi + 1] = norms[i].Y;
                nSpan[vi + 2] = norms[i].Z;

                int ti = i * 2;
                tSpan[ti + 0] = uvs[i].X;
                tSpan[ti + 1] = uvs[i].Y;

                int ci = i * 4;
                var c = cols[i];
                cSpan[ci + 0] = c.R;
                cSpan[ci + 1] = c.G;
                cSpan[ci + 2] = c.B;
                cSpan[ci + 3] = c.A;

                var tan = tangents[i];
                tanSpan[ci + 0] = tan.X;
                tanSpan[ci + 1] = tan.Y;
                tanSpan[ci + 2] = tan.Z;
                tanSpan[ci + 3] = tan.W;
            }

            for (int i = 0; i < inds.Count; i++)
                iSpan[i] = inds[i];

            Raylib.UploadMesh(ref mesh, false);
            built.Add(mesh);

            verts.Clear();
            norms.Clear();
            uvs.Clear();
            cols.Clear();
            tangents.Clear();
            inds.Clear();
        }

        for (int e = 0; e < entries.Count; e++)
        {
            var (matKey, tileA, tint) = entries[e];
            var srcVerts = meshResult.VerticesByMaterial[matKey];
            var srcNorms = meshResult.NormalsByMaterial[matKey];
            var srcUvs = meshResult.UVsByMaterial[matKey];
            var srcInds = meshResult.IndicesByMaterial[matKey];
            meshResult.BlendMaterialsByMaterial.TryGetValue(matKey, out var srcBlendMats);
            meshResult.BlendWeightsByMaterial.TryGetValue(matKey, out var srcBlendWeights);
            meshResult.VertexAoByMaterial.TryGetValue(matKey, out var srcAo);

            if (srcVerts.Count == 0 || srcInds.Count < 3)
                continue;

            var remap = new Dictionary<int, ushort>(srcVerts.Count);
            for (int i = 0; i + 2 < srcInds.Count; i += 3)
            {
                if (verts.Count + 3 >= maxVertsPerMesh)
                {
                    Commit();
                    remap.Clear();
                }

                for (int k = 0; k < 3; k++)
                {
                    int srcIdx = srcInds[i + k];
                    if (!remap.TryGetValue(srcIdx, out ushort dstIdx))
                    {
                        dstIdx = (ushort)verts.Count;
                        remap[srcIdx] = dstIdx;

                        var p = srcVerts[srcIdx];
                        verts.Add(p);
                        norms.Add(srcNorms[srcIdx]);
                        uvs.Add(srcUvs[srcIdx]);

                        var c = vertexColorResolver is not null ? vertexColorResolver(p) : tint;
                        float ao = (srcAo is not null && srcIdx < srcAo.Count) ? srcAo[srcIdx] : 1.0f;
                        byte a = tint.A < 255 ? tint.A : c.A;
                        c = new Color(
                            (byte)Math.Clamp((int)MathF.Round(c.R * ao), 0, 255),
                            (byte)Math.Clamp((int)MathF.Round(c.G * ao), 0, 255),
                            (byte)Math.Clamp((int)MathF.Round(c.B * ao), 0, 255),
                            a);
                        cols.Add(c);

                        int tileB = tileA;
                        float bw = 0f;
                        if (srcBlendMats is not null && srcBlendWeights is not null && srcIdx < srcBlendMats.Count)
                        {
                            string? bm = srcBlendMats[srcIdx];
                            float w = srcBlendWeights[srcIdx];
                            if (!string.IsNullOrWhiteSpace(bm) && _terrainAtlas.TryGetTileIndex(bm, out int resolvedB))
                            {
                                tileB = resolvedB;
                                bw = w;
                            }
                        }

                        tangents.Add(new Vector4(tileA, tileB, bw, TerrainLightingShader.AtlasModeFlag));
                    }

                    inds.Add(dstIdx);
                }
            }
        }

        Commit();
        meshes = built;
        return built.Count > 0;
    }

    private sealed class ChunkRenderBucket
    {
        public List<Mesh> AtlasOpaqueMeshes { get; } = new();
        public List<Mesh> AtlasCutoutMeshes { get; } = new();
        public List<Mesh> AtlasTranslucentMeshes { get; } = new();
        public List<RenderableMesh> OpaqueMeshes { get; } = new();
        public List<RenderableMesh> CutoutMeshes { get; } = new();
        public List<RenderableMesh> TranslucentMeshes { get; } = new();
        public List<RenderableMesh> FoliageMeshes { get; } = new();
        public bool IsVisibleThisFrame { get; set; } = true;
        public bool FoliageVisibleThisFrame { get; set; }
        public int VertexCount { get; set; }
        public int TriangleCount { get; set; }
        public int FoliageTriangleCount { get; set; }
        public int ShadowVertexCount { get; set; }
        public Vector3 FoliageMin { get; set; }
        public Vector3 FoliageMax { get; set; }
        public Vector3 ShadowMin { get; set; }
        public Vector3 ShadowMax { get; set; }
        public bool HasShadowGeometry => AtlasOpaqueMeshes.Count + OpaqueMeshes.Count + AtlasCutoutMeshes.Count + CutoutMeshes.Count > 0;

        public int DrawAtlasOpaque(Material atlasMat) => DrawAtlasList(AtlasOpaqueMeshes, atlasMat);
        public int DrawAtlasCutout(Material atlasMat) => DrawAtlasList(AtlasCutoutMeshes, atlasMat);
        public int DrawAtlasTranslucent(Material atlasMat) => DrawAtlasList(AtlasTranslucentMeshes, atlasMat);
        public int DrawOpaque() => DrawList(OpaqueMeshes);
        public int DrawCutout() => DrawList(CutoutMeshes);
        public int DrawTranslucent() => DrawList(TranslucentMeshes);
        public int DrawFoliage() => DrawList(FoliageMeshes);

        public int DrawOpaqueShadowDepth(Material shadowMat)
        {
            int calls = 0;
            for (int i = 0; i < AtlasOpaqueMeshes.Count; i++)
                Raylib.DrawMesh(AtlasOpaqueMeshes[i], shadowMat, Matrix4x4.Identity);
            calls += AtlasOpaqueMeshes.Count;

            for (int i = 0; i < OpaqueMeshes.Count; i++)
                Raylib.DrawMesh(OpaqueMeshes[i].Mesh, shadowMat, Matrix4x4.Identity);
            calls += OpaqueMeshes.Count;

            return calls;
        }

        public unsafe int DrawCutoutShadowDepth(ShadowMapRenderer shadowMap, bool hasAtlas, Texture2D atlasTexture)
        {
            int calls = 0;
            if (hasAtlas && AtlasCutoutMeshes.Count > 0)
            {
                var cutoutMat = shadowMap.PrepareCutoutDepthMaterial(atlasTexture);
                for (int i = 0; i < AtlasCutoutMeshes.Count; i++)
                    Raylib.DrawMesh(AtlasCutoutMeshes[i], cutoutMat, Matrix4x4.Identity);
                calls += AtlasCutoutMeshes.Count;
            }

            for (int i = 0; i < CutoutMeshes.Count; i++)
            {
                var entry = CutoutMeshes[i];
                var tex = entry.Material.Maps != null
                    ? entry.Material.Maps[(int)MaterialMapIndex.Albedo].Texture
                    : default;
                var cutoutMat = shadowMap.PrepareCutoutDepthMaterial(tex);
                Raylib.DrawMesh(entry.Mesh, cutoutMat, Matrix4x4.Identity);
            }
            calls += CutoutMeshes.Count;

            return calls;
        }

        private static int DrawAtlasList(List<Mesh> list, Material mat)
        {
            for (int i = 0; i < list.Count; i++)
                Raylib.DrawMesh(list[i], mat, Matrix4x4.Identity);
            return list.Count;
        }

        private static int DrawList(List<RenderableMesh> list)
        {
            for (int i = 0; i < list.Count; i++)
                Raylib.DrawMesh(list[i].Mesh, list[i].Material, Matrix4x4.Identity);
            return list.Count;
        }

        public void ClearGeometry()
        {
            UnloadMeshes(AtlasOpaqueMeshes);
            UnloadMeshes(AtlasCutoutMeshes);
            UnloadMeshes(AtlasTranslucentMeshes);
            UnloadList(OpaqueMeshes);
            UnloadList(CutoutMeshes);
            UnloadList(TranslucentMeshes);
            UnloadList(FoliageMeshes);
        }

        public void Destroy() => ClearGeometry();

        private static void UnloadMeshes(List<Mesh> list)
        {
            if (Raylib.IsWindowReady())
            {
                for (int i = 0; i < list.Count; i++)
                    Raylib.UnloadMesh(list[i]);
            }
            list.Clear();
        }

        private static void UnloadList(List<RenderableMesh> list)
        {
            if (Raylib.IsWindowReady())
            {
                for (int i = 0; i < list.Count; i++)
                    Raylib.UnloadMesh(list[i].Mesh);
            }
            list.Clear();
        }
    }

    private sealed record ChunkEditHistoryEntry(
        OctreeChunkCoord Coord,
        List<IOctreeEditCommand> ForwardCommands,
        List<IOctreeEditCommand> Inverses,
        Vector3 EditMin,
        float EditSize);

    private sealed record PendingGenerationResult(
        EditableOctreeNode RootSnapshot,
        string ExpectedHash,
        int AppliedCommandCount);

    private sealed class MaterialAssetManifest
    {
        public string? Type { get; set; }
        public TextureSourceSpec? All { get; set; }
        public TextureSourceSpec? Top { get; set; }
        public TextureSourceSpec? Sides { get; set; }
        public TextureSourceSpec? Bottom { get; set; }
        public int AtlasCols { get; set; }
        public int AtlasRows { get; set; }
        public int[]? Tile { get; set; }
        public int[]? TopTile { get; set; }
        public int[]? SidesTile { get; set; }
        public int[]? BottomTile { get; set; }

        public string? Resolve(OctreeFace face) => new FaceTextureSet
        {
            All = All,
            Top = Top,
            Sides = Sides,
            Bottom = Bottom,
            AtlasCols = AtlasCols,
            AtlasRows = AtlasRows,
            Tile = Tile,
            TopTile = TopTile,
            SidesTile = SidesTile,
            BottomTile = BottomTile,
        }.ResolveForFace(face);
    }
}
