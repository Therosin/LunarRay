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
using LunarRay.Core.World;
using LunarRay.Core.Persistence;
using LunarRay.Core.World.Editor;
using LunarRay.Core.Mesher;
using LunarRay.Persistence;
namespace LunarRay.Core.Renderer;

/// <summary>Renderer-only diagnostic stages cycled by one key. Triangle edges are the wireframe stage.</summary>
public enum DebugRendererMode
{
    Off,
    Wireframe,
    LeafDepth,
    LeafBoundaries,
    RegionBoundaries,
    ChunkBoundaries,
    All,
}

/// <summary>
/// Asynchronous octree chunk streamer, multi-pass renderer (Opaque / Cutout+Foliage / Translucent Fluids),
/// layered texture compositor host, fluid simulator, and live Sauerbraten editor runtime.
/// </summary>
public sealed partial class OctreeChunkStreamer : Node, IWorldEditHost
{
    private const float ChunkWorldSizeMultiplier = 1f;

    // Multi-chunk streaming runtime
    private readonly ConcurrentDictionary<OctreeChunkCoord, EditableOctreeWorld> _chunkWorlds = new();
    private readonly ConcurrentDictionary<OctreeChunkCoord, long> _chunkRevisions = new();
    private readonly ConcurrentDictionary<OctreeChunkCoord, long> _chunkContentRevisions = new();

    // Per-chunk edit delta for the most recent revision step, so the renderer can refresh its
    // snapshot in place. Overwritten each edit (never accumulated), so memory stays O(chunks).
    private const int MaxTrackedChangePaths = 8192;
    private readonly ConcurrentDictionary<OctreeChunkCoord, ChunkChange> _chunkChanges = new();
    private readonly record struct ChunkChange(long FromRevision, long ToRevision, OctreeNodePath[] Paths);

    // Expanded deformation bounds used by interactive picking. Rebuilt only when a chunk's root or
    // revision changes so a per-frame ray does not walk every node of every nearby chunk. Snapshots
    // are immutable so a background/tick ray never reads a dictionary being rebuilt.
    private readonly ConcurrentDictionary<OctreeChunkCoord, RayBoundsCache> _rayBoundsCaches = new();
    private sealed class RayBoundsCache
    {
        public BoundsSnapshot? Current;
    }
    private sealed record BoundsSnapshot(EditableOctreeNode Root, long Revision,
        Dictionary<EditableOctreeNode, (Vector3 Min, Vector3 Max)> Bounds);

    private long _replicationRootRevision;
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
    private BinaryProductStore? _persistentProductStore;
    private IPersistentTerrainProductStore? _persistentProductStoreAdapter;
    internal IPersistentTerrainProductStore? PersistentProductStore
    {
        get
        {
            if (_persistentProductStore is null)
                return null;
            if (_persistentProductStoreAdapter is null)
                _persistentProductStoreAdapter = new BinaryProductStoreAdapter(_persistentProductStore);
            return _persistentProductStoreAdapter;
        }
    }
    private float _streamTerrainQuantization;
    private bool _streamGeometryCleanup = true;
    private float _streamGeometryCleanupStrength = 1f;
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
    internal readonly struct ColumnExtent
    {
        public readonly int MinChunkY;
        public readonly int MaxChunkY;
        public readonly bool Flooded;
        public ColumnExtent(int minChunkY, int maxChunkY, bool flooded)
        {
            MinChunkY = minChunkY;
            MaxChunkY = maxChunkY;
            Flooded = flooded;
        }
    }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(int ChunkX, int ChunkZ), ColumnExtent> _columnSurfaceChunkYCache = new();
    private OctreeBiomeTerrainGenerator.TerrainColumnCache _terrainColumns = new();
    private readonly List<Vector3> _multiFocusPositions = [];
    private readonly Dictionary<string, StreamingAnchor> _anchors = new(StringComparer.Ordinal);
    private readonly List<SimulationInterestRegion> _voxelSimInterests = [];

    private readonly TerrainMaterialCache _materials;

    public OctreeChunkStreamer()
    {
        _materials = new TerrainMaterialCache(_terrainShader, _foliageShader, _textureCompositor);
    }

    // Chunk streaming queues & state machine
    private readonly OctreeChunkStreamingState _streamingState = new();
    private readonly ConcurrentQueue<PendingGenerationResult> _pendingGenerationResults = new();

    // Live edit undo/redo stacks across streamed chunks
    private readonly Stack<ChunkEditHistoryEntry> _undoStack = new();
    private readonly Stack<ChunkEditHistoryEntry> _redoStack = new();
    private const int MaxUndoHistory = 256;

    private readonly Logger _logger = new("OctreeChunkStreamer");
    private readonly object _streamEpochLock = new();
    private long _streamEpoch;
    private int _generationJobQueued;
    private float _elapsedTime;

    public long StreamEpoch => Interlocked.Read(ref _streamEpoch);
    public int StreamWorldSeed => _streamWorldSeed;

    private sealed class BinaryProductStoreAdapter(BinaryProductStore store) : IPersistentTerrainProductStore
    {
        public bool TryGet(byte[] key, out Task<byte[]?> result) => store.TryGet(key, out result);
        public bool TryPut(byte[] key, byte[] value, out Task<bool> result) => store.TryPut(key, value, out result);
    }

    private long _persistentStoreGeneration;
    private Task _persistentStoreDrain = Task.CompletedTask;
    // Serialises publication against Close so a close can never miss a store that is still being
    // attached, and so the store and its adapter are published as one unit.
    private readonly object _persistentStoreLock = new();
    // Per cache path, shared by every streamer in the process: a world can be re-entered on a new
    // session while the previous session's writer is still draining.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, StoreDrainGate> DrainGates =
        new(StringComparer.OrdinalIgnoreCase);
    private string? _persistentStorePath;

    private static string DrainKey(string cachePath)
    {
        string full = Path.GetFullPath(cachePath);
        return OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full;
    }

    public void OpenPersistentProductStore(string cachePath, long diskBudgetBytes, bool localWorld)
    {
        // Detach the previous store without blocking the caller, then open the replacement only
        // after every drain queued for this path (including a previous session's) has completed,
        // and only if no newer request superseded this one.
        lock (_persistentStoreLock)
        {
            ClosePersistentProductStore();
            if (!localWorld || string.IsNullOrWhiteSpace(cachePath))
                return;
            cachePath = Path.GetFullPath(cachePath);
            string key = DrainKey(cachePath);
            _persistentStorePath = key;
            var gate = DrainGates.GetOrAdd(key, static _ => new StoreDrainGate());
            long ticket = _persistentStoreGeneration;
            var previous = _persistentStoreDrain;
            _persistentStoreDrain = gate.Enqueue(() => Task.Run(() => OpenAfterDrain(previous, ticket)));
        }

        async Task OpenAfterDrain(Task previous, long ticket)
        {
            try { await previous.ConfigureAwait(false); } catch { }
            if (Interlocked.Read(ref _persistentStoreGeneration) != ticket) return;
            BinaryProductStore? store = null;
            try
            {
                store = new BinaryProductStore(cachePath, diskBudgetBytes);
                // Index reconstruction is the only point where the committed file length is known.
                // Awaiting it here (never on the caller's frame thread) lets the reclaim check below
                // see real disk usage instead of zero, and keeps presentation from observing a
                // store that has not finished opening.
                try { await store.Initialization.ConfigureAwait(false); } catch { }
                bool attached = false;
                lock (_persistentStoreLock)
                {
                    // Re-check the generation inside the same lock Close detaches with: a close that
                    // already invalidated the generation must never see this store attach after it.
                    if (Interlocked.Read(ref _persistentStoreGeneration) == ticket)
                    {
                        // Publish the store and its adapter together so no observer can pair this
                        // store with another generation's adapter and rebuild products.
                        _persistentProductStoreAdapter = new BinaryProductStoreAdapter(store);
                        _persistentProductStore = store;
                        attached = true;
                    }
                }
                if (!attached)
                {
                    // Close invalidated the generation while this open was in flight. Close saw no
                    // store to drain, so the abandoned store owns its own disposal.
                    try { await store.DisposeAsync().ConfigureAwait(false); } catch { }
                    return;
                }
                // The fields own the store from here on; never dispose it from this path.
                var opened = store;
                store = null;
                // A lowered budget reopens at the new cap; ask the store to reclaim space if the
                // committed generation can fit. It is a no-op when the file is already small, and
                // never truncates or hides committed products when it cannot fit.
                if (opened.DiskUsageBytes > diskBudgetBytes / 2)
                    opened.SetDiskBudget(diskBudgetBytes);
            }
            catch
            {
                // Cache is optional; a failed open leaves the session without persistence.
                if (store is not null)
                {
                    try { await store.DisposeAsync().ConfigureAwait(false); } catch { }
                }
            }
        }
    }

    /// <summary>
    /// Detaches the store and drains it on a background task. Never blocks the calling (frame)
    /// thread, so lowering or disabling the cache cannot freeze rendering.
    /// </summary>
    public void ClosePersistentProductStore()
    {
        lock (_persistentStoreLock)
        {
            // Invalidate any in-flight open. It owns disposal if it has not attached yet,
            // and its gate entry stays pending until that disposal finishes.
            Interlocked.Increment(ref _persistentStoreGeneration);
            var store = _persistentProductStore;
            _persistentProductStore = null;
            _persistentProductStoreAdapter = null;
            if (store is null)
                return;
            var gate = DrainGates.GetOrAdd(_persistentStorePath!, static _ => new StoreDrainGate());
            _persistentStoreDrain = gate.Enqueue(() => Task.Run(() => store.DisposeAsync().AsTask()));
        }
    }

    /// <summary>
    /// Blocks until the detached store has fully closed. Only for teardown paths that must release
    /// the file handle (for example before deleting or replacing a world directory). Returns false
    /// when the drain did not finish within the timeout, so callers can defer destructive work.
    /// </summary>
    public bool WaitForPersistentStoreDrain()
        => WaitForStoreDrain(Volatile.Read(ref _persistentStoreDrain));

    internal static bool WaitForPersistentStoreDrain(string cachePath)
        => !DrainGates.TryGetValue(DrainKey(cachePath), out var gate) || WaitForStoreDrain(gate.Pending);

    private static bool WaitForStoreDrain(Task drain)
    {
        try { return drain.Wait(TimeSpan.FromSeconds(30)); }
        catch { return false; }
    }

    /// <summary>
    /// Queues a best-effort space-reclaiming checkpoint on the store worker. Non-blocking: disk work
    /// never runs on the calling (owner) thread. Safe to call periodically.
    /// </summary>
    public void RequestPersistentCheckpoint()
    {
        if (_persistentProductStore is not { } store)
            return;
        try
        {
            if (store.TryCheckpoint(out var task))
            {
                _ = task.ContinueWith(static t => { _ = t.Exception; },
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
        catch { }
    }
    public IReadOnlyDictionary<string, BiomeAssetDefinition>? StreamBiomeCatalog => _streamBiomeCatalog;
    public int StreamChunkDepth => _streamChunkDepth;

    public EditableOctreeWorld EditableWorld { get; } = new(OctreeCellState.Empty);
    public WorldContentRegistry? ContentRegistry
    {
        get => _materials.ContentRegistry;
        set => _materials.ContentRegistry = value;
    }
    public FluidSimulation FluidSim => _fluidSim;
    public VoxelUpdateSystem VoxelSim => _voxelSim;
    internal bool MultiChunkStreamingEnabled => _multiChunkStreamingEnabled;
    public long GetChunkRevision(OctreeChunkCoord coord) => _chunkRevisions.TryGetValue(coord, out var rev) ? rev : 0;

    // Lightweight per-frame CPU phase timings (milliseconds) for Dev HUD profiling
    public double LastSimTickMs { get; private set; }
    public double LastRemeshDispatchMs { get; private set; }
    public double LastStreamEnqueueMs { get; private set; }
    public double LastGpuUploadMs { get; private set; }
    public double LastGpuUnloadMs { get; private set; }
    public double LastReadChunksMs { get; private set; }
    public double LastPrepareMs { get; private set; }
    public int LastGpuUploadCount { get; private set; }
    /// <summary>Bounded terrain render-product budgets (owner-thread, applied to the 3D pipeline).</summary>
    internal TerrainRenderBudgets RenderBudgets { get; private set; } = TerrainRenderBudgets.Default;
    /// <summary>Owner-thread preparation attribution (prep/lod/vis/stats/atlas/upload/disposal).</summary>
    public string PipelineSummary => _surfaceRenderer?.DescribePipeline() ?? "-";
    /// <summary>Render-product cache counters (representations, hits, evictions, bytes).</summary>
    public string CacheSummary => _surfaceRenderer?.DescribeCache() ?? "-";

    /// <summary>
    /// Thread-safe snapshot of the persistent product store metrics (accepted/rejected/hit/miss/write/eviction/corruption).
    /// Reading it performs only in-memory atomic reads; it never touches disk or the store worker queue.
    /// Null when no persistent product store is open.
    /// </summary>
    public BinaryProductStore.StoreMetrics? PersistentCacheMetrics
        => _persistentProductStore is null ? null : _persistentProductStore.Metrics;

    /// <summary>Compatibility alias for <see cref="PersistentCacheMetrics"/>.</summary>
    public BinaryProductStore.StoreMetrics? PersistentProductStoreMetrics => PersistentCacheMetrics;

    /// <summary>Store index reconstruction finished without failing closed. Diagnostic only: misses remain the fallback.</summary>
    public bool PersistentStoreReady => _persistentProductStore?.IsReady ?? false;

    /// <summary>Developer HUD line for the persistent product cache; uses only existing in-memory metrics.</summary>
    public string PersistentCacheSummary
    {
        get
        {
            if (_persistentProductStore is null)
                return "persistent cache n/a";
            var m = _persistentProductStore.Metrics;
            return $"persistent hit {m.Hits} miss {m.Misses} rej {m.Rejected}"
                + $" | acc {m.Accepted} writes {m.Writes} evict {m.Evictions} corrupt {m.Corruptions}";
        }
    }

    /// <summary>
    /// Second persistent-cache HUD line: disk usage against budget, queue pressure, resident index
    /// metadata and average read/write cost. Pure in-memory reads, no disk access.
    /// </summary>
    public string PersistentCacheDetail
    {
        get
        {
            if (_persistentProductStore is null)
                return string.Empty;
            var store = _persistentProductStore;
            var m = store.Metrics;
            double init = m.InitTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            return $"pcache disk {store.DiskUsageBytes / 1048576.0:F0}/{store.DiskBudgetBytes / 1048576.0:F0} MB"
                + $" wq {store.PendingOperations} {store.PendingBytes / 1024.0:F0} KB rq {store.PendingReads}"
                + $" meta {store.ResidentMetadataBytes / 1024.0:F0} KB"
                + $" | init {init:F0} ms {(store.IsReady ? "ready" : "pending")}";
        }
    }

    /// <summary>
    /// Fourth persistent-cache HUD line: lane scheduling cost. Queue wait is separated from
    /// execution so head-of-line blocking is visible at a glance.
    /// </summary>
    public string PersistentLatencySummary
    {
        get
        {
            if (_persistentProductStore is null)
                return string.Empty;
            var m = _persistentProductStore.Metrics;
            static double Ms(long ticks) => ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            static double PerOp(long ticks, long operations) => operations <= 0 ? 0 : Ms(ticks) / operations;
            double batch = m.WriteBatches <= 0 ? 0 : (double)m.WriteBatchRecords / m.WriteBatches;
            return $"pcache r q{PerOp(m.ReadWaitTicks, m.ReadOperations):F2} ex{PerOp(m.ReadExecTicks, m.ReadOperations):F2} (pk {m.ReadQueuePeak})"
                + $" w q{PerOp(m.WriteWaitTicks, m.WriteOperations):F2} ex{PerOp(m.WriteExecTicks, m.WriteOperations):F2} (pk {m.WriteQueuePeak})"
                + $" | commit {PerOp(m.WriteCommitTicks, m.WriteBatches):F2} ms batch {batch:F1} compact {Ms(m.CompactionTicks):F0} ms";
        }
    }

    /// <summary>Third persistent-cache HUD line: per-product hit/write breakdown.</summary>
    public string PersistentProductSummary
    {
        get
        {
            if (_persistentProductStore is null)
                return string.Empty;
            var store = _persistentProductStore;
            var t = store.TerrainProducts;
            var q = store.QuantizedProducts;
            var f = store.FoliageProducts;
            return $"pcache products terrain {t.Hits}/{t.Writes} quantized {q.Hits}/{q.Writes} foliage {f.Hits}/{f.Writes} (hit/write)";
        }
    }

    /// <summary>Compatibility alias for <see cref="PersistentCacheSummary"/>.</summary>
    public string PersistentProductCacheSummary => PersistentCacheSummary;
    /// <summary>Per-build attribution; empty unless mesh diagnostics are compiled in and enabled.</summary>
    public string BuildSummary => _surfaceRenderer?.DescribeBuild() ?? "-";

    public int ChunkResolution { get; set; } = 16;
    public float CellSize { get; set; } = 1f;
    public int LoadRadius { get; set; } = 10;
    /// <summary>XZ radius (chunks) around the player where the camera-Y band is demanded for residency/caves.</summary>
    public int PlayerResidencyRadius { get; set; } = 6;
    private bool _terrainLodEnabled;
    public bool TerrainLodEnabled
    {
        get => _lodManager?.Enabled ?? _terrainLodEnabled;
        set
        {
            _terrainLodEnabled = value;
            if (_lodManager is { } manager)
                manager.Enabled = value;
        }
    }
    public int TerrainLodStartChunks { get; set; } = 6;
    public int TerrainLodStepChunks { get; set; } = 5;
    public int TerrainLodMaxLevel { get; set; } = 3;
    public float TerrainLodHysteresisChunks { get; set; } = 1.0f;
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
        ForceDemandRefresh();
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
        ForceDemandRefresh();
        return anchor;
    }

    public bool RemoveAnchor(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;
        if (!_anchors.Remove(id.Trim()))
            return false;
        ForceDemandRefresh();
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
            ForceDemandRefresh();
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
    public TextureFilter TextureFilterMode
    {
        get => _materials.TextureFilterMode;
        set => _materials.TextureFilterMode = value;
    }
    public bool GenerateMipmaps
    {
        get => _materials.GenerateMipmaps;
        set => _materials.GenerateMipmaps = value;
    }
    public bool EnableLightingShader
    {
        get => _materials.EnableLightingShader;
        set
        {
            if (_materials.EnableLightingShader == value)
                return;
            _surfaceRenderer?.Dispose();
            _surfaceRenderer = null;
            _materials.EnableLightingShader = value;
        }
    }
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

    public int ActiveChunkCount => _surfaceRenderer?.PublishedChunks ?? 0;
    public int VisibleChunkCount { get; private set; }
    public int VisibleTriangleCount { get; private set; }
    public int VisibleDrawCallCount { get; private set; }
    internal int VoxelEntityDrawCalls { get; set; }
    public int AtlasTileCount => _surfaceRenderer?.AtlasTileCount ?? 0;
    public int LoadedChunkWorldCount => _chunkWorlds.Count;
    public int PendingLoadCount => _chunkDemand.Values.Count(d => d.WorldDemand && !_chunkWorlds.ContainsKey(d.Coord));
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
        int readyRadius = Math.Clamp(Math.Max(ImmediateCoverageChunks, 2), 1, Math.Max(1, radius));
        int readyTarget = 0;
        int readyLoaded = 0;
        for (int x = -radius; x <= radius; x++)
        {
            for (int z = -radius; z <= radius; z++)
            {
                if ((x * x) + (z * z) > (radius * radius) + 1)
                    continue;

                bool haveSurface = false;
                int surfaceLo = minY, surfaceHi = maxY;
                bool havePlayer = false;
                int playerLo = Math.Clamp(focusBandMin, minY, maxY);
                int playerHi = Math.Clamp(focusBandMax, minY, maxY);
                if (smartVerticalBand)
                {
                    int colChunkX = focusCoord.X + x;
                    int colChunkZ = focusCoord.Z + z;
                    if (TryGetCachedColumnExtent(colChunkX, colChunkZ, minY, maxY, out var extent))
                    {
                        haveSurface = true;
                        surfaceLo = Math.Clamp(extent.MinChunkY, minY, maxY);
                        surfaceHi = Math.Clamp(extent.MaxChunkY, minY, maxY);
                        havePlayer = (x * x) + (z * z) <= Math.Min(Math.Max(1, PlayerResidencyRadius) * Math.Max(1, PlayerResidencyRadius), (radius * radius) + 1);
                    }
                    else
                    {
                        bool immediate = ((x * x) + (z * z)) <= (long)ImmediateCoverageChunks * ImmediateCoverageChunks * 2;
                        if (!immediate)
                            continue;
                        havePlayer = true;
                    }
                }
                else
                {
                    haveSurface = true;
                    surfaceLo = minY;
                    surfaceHi = maxY;
                }

                if (haveSurface)
                    CountRange(surfaceLo, surfaceHi);
                if (havePlayer)
                    CountRange(playerLo, playerHi);

                void CountRange(int lo, int hi)
                {
                    for (int y = lo; y <= hi; y++)
                    {
                        targetChunks++;
                        var coord = new OctreeChunkCoord(focusCoord.X + x, y, focusCoord.Z + z);
                        bool resident = _chunkWorlds.ContainsKey(coord);
                        if (resident)
                            loadedChunks++;
                        if (Math.Abs(x) <= readyRadius && Math.Abs(z) <= readyRadius)
                        {
                            readyTarget++;
                            if (resident)
                                readyLoaded++;
                        }
                    }
                }
            }
        }

        var playerCoord = new OctreeChunkCoord(focusCoord.X, Math.Clamp(focusCoord.Y, minY, maxY), focusCoord.Z);
        bool playerChunkLoaded = _chunkWorlds.ContainsKey(playerCoord);

        float progress01 = targetChunks > 0 ? Math.Clamp((float)loadedChunks / targetChunks, 0f, 1f) : 1f;
        bool nearCovered = readyTarget == 0 || readyLoaded >= readyTarget;
        bool isReady = playerChunkLoaded && nearCovered;
        return new WorldWarmupProgress(playerChunkLoaded, loadedChunks, targetChunks, PendingLoadCount, PendingUploadCount, progress01, isReady);
    }

    public int LoadedVertexCount => _surfaceRenderer?.PublishedVertices ?? 0;
    public int LoadedTriangleCount => _surfaceRenderer?.PublishedTriangles ?? 0;
    public DebugRendererMode DebugRenderer { get; set; }

    /// <summary>D. Triangle edges are the F10 wireframe stage; A/B/D are separate stages.</summary>
    public void CycleDebugRenderer()
        => DebugRenderer = DebugRenderer switch
        {
            DebugRendererMode.Off => DebugRendererMode.Wireframe,
            DebugRendererMode.Wireframe => DebugRendererMode.LeafDepth,
            DebugRendererMode.LeafDepth => DebugRendererMode.LeafBoundaries,
            DebugRendererMode.LeafBoundaries => DebugRendererMode.RegionBoundaries,
            DebugRendererMode.RegionBoundaries => DebugRendererMode.ChunkBoundaries,
            DebugRendererMode.ChunkBoundaries => DebugRendererMode.All,
            _ => DebugRendererMode.Off,
        };

    public int DebugExtractionBranches => _surfaceRenderer?.ExtractionBranches ?? 0;
    public int DebugExtractionClips => _surfaceRenderer?.ExtractionClips ?? 0;
    public long DebugAllocatedBytes => _surfaceRenderer?.ExtractionAllocations ?? 0;

    private IBiomeProvider _biomeProvider = NoOpBiomeProvider.Instance;
    public IBiomeProvider BiomeProvider
    {
        get => _biomeProvider;
        set
        {
            if (_biomeProvider == value) return;
            _biomeProvider = value;
            ResetColumnSurfaceCache();
        }
    }
    public string CurrentBiome { get; private set; } = "Plains";
    public string LastGenerationHash { get; private set; } = string.Empty;
    public int LastGenerationAppliedCommandCount { get; private set; }

    private float _baseTessellationScale = 1f;
    private RenderQuality BaseRenderQuality => new(0, _baseTessellationScale);

    public void ApplyEngineSettings(EngineSettings settings)
    {
        if (settings is null) return;
        LoadRadius = settings.RenderDistance;
        PlayerResidencyRadius = settings.PlayerResidencyRadius;
        _baseTessellationScale = settings.TerrainTessellationScale;
        // Generation-time quantization (intentional pre-collapse terrain quantum), not render LOD.
        bool generationPolicyChanged =
            _streamTerrainQuantization != settings.Generation.TerrainQuantizationLevel
            || _streamGeometryCleanup != settings.Generation.GeometryCleanup
            || _streamGeometryCleanupStrength != settings.Generation.GeometryCleanupStrength;
        _streamTerrainQuantization = settings.Generation.TerrainQuantizationLevel;
        _streamGeometryCleanup = settings.Generation.GeometryCleanup;
        _streamGeometryCleanupStrength = settings.Generation.GeometryCleanupStrength;
        // Cached columns already hold heights sampled under the previous policy; force the next
        // discovery/generation pass to re-sample rather than reusing stale cleaned columns.
        if (generationPolicyChanged)
            ResetColumnSurfaceCache();
        var previousLod = _lodManager;
        _lodManager = LodManager.FromSettings(settings);
        _terrainLodEnabled = settings.TerrainLodEnabled;
        if (previousLod is not null && _lodRuntimeOverride)
        {
            // F7/F8 are developer overrides; keep them across a settings reload rather than
            // silently reverting the live experiment.
            if (previousLod.DebugMode != LodDebugMode.Normal)
            {
                if (previousLod.FixedQuality is { } fixedQuality)
                    _lodManager.SetFixedQuality(fixedQuality);
                else
                    _lodManager.SetDebugMode(previousLod.DebugMode);
            }
            else if (previousLod.Enabled != settings.Lod.Enabled)
            {
                _lodManager.Enabled = previousLod.Enabled;
            }
        }
        _surfaceRenderer?.SetBaseRenderQuality(BaseRenderQuality);
        _surfaceRenderer?.SetQualityProvider(_lodManager.Resolve);
        TerrainLodStartChunks = settings.TerrainLodStartChunks;
        TerrainLodStepChunks = settings.TerrainLodStepChunks;
        TerrainLodMaxLevel = settings.TerrainLodMaxLevel;
        TerrainLodHysteresisChunks = settings.TerrainLodHysteresisChunks;
        SmoothTerrainNormals = settings.SmoothTerrainNormals;
        _surfaceRenderer?.SetSmoothNormals(SmoothTerrainNormals);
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
        _surfaceRenderer?.SetFoliageOptions(FoliageEnabled, FoliageDensity, FoliageFadeEnd);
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
        var budget = settings.TerrainBudget;
        RenderBudgets = new TerrainRenderBudgets(
            QuantizedCacheBytes: budget.QuantizedCacheBytes,
            CacheCpuBytes: budget.CacheCpuBytes,
            CacheGpuBytes: budget.CacheGpuBytes,
            MaxRepresentationsPerChunk: budget.MaxRepresentationsPerChunk,
            FoliageBuildsPerTick: budget.FoliageBuildsPerTick,
            DemandRefreshTicks: budget.DemandRefreshTicks);
        _surfaceRenderer?.SetBudgets(RenderBudgets);
        // Bounded stage dispatch and retention remain public properties; defaults leave one
        // background worker for non-terrain engine systems.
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
        ResetColumnSurfaceCache();
        _multiChunkStreamingEnabled = true;
        ForceDemandRefresh();
    }

    public override void Update(float dt)
    {
        float safeWorldDt = Math.Clamp(dt, 0f, 5f);
        _elapsedTime += safeWorldDt;
        WorldTimeSeconds += safeWorldDt;
        PumpGenerationApply();
        CurrentBiome = BiomeProvider.GetBiomeAt(FocusPosition.X, FocusPosition.Z);

        long tSim = System.Diagnostics.Stopwatch.GetTimestamp();
        if (EnableFluidSimulation && _voxelSim.Enabled && ContentRegistry is not null)
        {
            CollectVoxelSimulationInterests(_voxelSimInterests);
            _voxelSim.Tick(dt, CollectionsMarshal.AsSpan(_voxelSimInterests), this, ContentRegistry);
        }
        long tRemesh = System.Diagnostics.Stopwatch.GetTimestamp();
        LastSimTickMs = System.Diagnostics.Stopwatch.GetElapsedTime(tSim, tRemesh).TotalMilliseconds;

        RefreshChunkDemand(dt);
        long tStream = System.Diagnostics.Stopwatch.GetTimestamp();
        LastSimTickMs = System.Diagnostics.Stopwatch.GetElapsedTime(tSim, tStream).TotalMilliseconds;

        ApplyCompletedChunkWork();
        DispatchChunkWork();
        long tDispatch = System.Diagnostics.Stopwatch.GetTimestamp();
        LastRemeshDispatchMs = System.Diagnostics.Stopwatch.GetElapsedTime(tStream, tDispatch).TotalMilliseconds;
        LastStreamEnqueueMs = System.Diagnostics.Stopwatch.GetElapsedTime(tStream, tDispatch).TotalMilliseconds;

        EvictChunkWorlds();
        long tGpuUp = System.Diagnostics.Stopwatch.GetTimestamp();
        LastStreamEnqueueMs = System.Diagnostics.Stopwatch.GetElapsedTime(tStream, tGpuUp).TotalMilliseconds;

        base.Update(dt);
    }
}
