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
using System.Numerics;
using LunarRay.Core.Mesher;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.Core.World.Streaming;

namespace LunarRay.Core.Renderer;

public sealed partial class OctreeChunkStreamer : Node
{
    // ==================== Bounded, relevance-driven chunk scheduling ====================

    public enum TerrainDemandCategory
    {
        Critical = 0,
        Visible = 1,
        Predictive = 2,
        Background = 3,
    }

    /// <summary>Worlds are retained (but not generated/simulated) within this extra chunk radius.</summary>
    public int WorldRetentionChunks { get; set; } = 4;

    /// <summary>
    /// Non-presented residency margin beyond the circular render ring. Two chunks are required so
    /// every 26-neighbour of an outermost drawn chunk (including diagonal corners) lies inside the
    /// residency circle. It supplies boundary content without extending visible distance.
    /// </summary>
    private const int GeometryBoundaryChunks = 2;

    /// <summary>Maximum concurrent terrain generation tasks (CPU-scaled default).</summary>
    public int MaxConcurrentTerrainTasks { get; set; } = EngineSettings.Default.EffectiveTerrainGenerationConcurrency;

    /// <summary>Per-stage safety cap for authoritative generation (never more than the shared budget).</summary>
    public int MaxConcurrentGenerationTasks { get; set; } = EngineSettings.Default.EffectiveTerrainGenerationConcurrency;

    /// <summary>Soft cap for retained authoritative worlds (LRU eviction beyond it).</summary>
    public int MaxRetainedChunkWorlds { get; set; } = 4096;

    public float DemandRefreshIntervalSeconds { get; set; } = 0.08f;

    /// <summary>Bounded completion-driven lookahead for generation work (not execution slots).</summary>
    public int MaxPreparedGenerationTasks { get; set; } = 9;

    private const float MaxAgeFairnessBonus = 4f;
    private const float AgeFairnessPerSecond = 0.25f;

    private sealed class ChunkDemandEntry
    {
        public ChunkDemandEntry(OctreeChunkCoord coord) => Coord = coord;

        public OctreeChunkCoord Coord { get; }
        public bool WorldDemand;
        public bool WorldRetention;
        public long WorldDistSq = long.MaxValue;
        public DateTime LastWorldRelevantUtc;
    }

    private readonly record struct ChunkSelection(OctreeChunkCoord Coord, float Score);

    private sealed record GenerationCompletion(
        OctreeChunkCoord Coord,
        long JobId,
        long Epoch,
        EditableOctreeWorld? World,
        bool AlreadyPresent,
        bool HasSolid,
        List<VoxelCellCoord>? SimCells,
        byte OpenMask,
        byte SimMask,
        string? Error,
        long DurationTicks,
        string Hash,
        TerrainDemandCategory Category,
        ISurfaceContent? Content = null,
        SurfaceOctree? Snapshot = null);


    private readonly Dictionary<OctreeChunkCoord, ChunkDemandEntry> _chunkDemand = new();
    private readonly ConcurrentDictionary<OctreeChunkCoord, long> _generationInFlight = new();
    private readonly ConcurrentQueue<GenerationCompletion> _completedGenerations = new();
    private readonly ConcurrentDictionary<OctreeChunkCoord, bool> _chunkHasSolid = new();
    private readonly HashSet<OctreeChunkCoord> _pinnedChunks = new();
    private readonly HashSet<OctreeChunkCoord> _retainedUnsavedWorlds = new();
    private readonly Dictionary<OctreeChunkCoord, DateTime> _generationRetryAfter = new();
    private readonly object _dispatchLock = new();
    private int _generationJobsInFlight;
    private DemandView _demandView = new(new HashSet<OctreeChunkCoord>());
    private ViewFrustum _demandFrustum;
    private bool _hasDemandFrustum;
    private readonly ConcurrentDictionary<(int X, int Z), byte> _columnSurfaceRequests = new();
    private readonly object _columnScanSync = new();
    private int _columnScanRunning;
    private int _columnScanVersion;
    public bool DemandDiscoveryPending => Volatile.Read(ref _columnScanRunning) != 0 || !_columnSurfaceRequests.IsEmpty;

    /// <summary>Omnidirectional immediate-coverage radius; forward/visible terrain is prioritised next.</summary>
    public int ImmediateCoverageChunks { get; set; } = 2;

    /// <summary>Chunks prepared around the predicted movement point.</summary>
    public int PredictionRadiusChunks { get; set; } = 2;

    /// <summary>Seconds of movement used to place the predictive demand point.</summary>
    public float PredictionLookaheadSeconds { get; set; } = 1.5f;

    /// <summary>Age after which background work is promoted to medium priority so it cannot starve forever.</summary>
    public float BackgroundFairnessSeconds { get; set; } = 15f;

    private sealed class DemandView(HashSet<OctreeChunkCoord> worldDemand)
    {
        public HashSet<OctreeChunkCoord> WorldDemand { get; } = worldDemand;
    }

    private sealed class PreparedTerrainWork
    {
        public bool IsGeneration;
        public OctreeChunkCoord Coord;
        public float Score;
        public TerrainDemandCategory Category;
    }

    private readonly List<PreparedTerrainWork> _preparedGeneration = new();
    private readonly HashSet<OctreeChunkCoord> _preparedCoords = new();
    private readonly List<ChunkSelection> _selectionScratch = new();
    private long _nextChunkJobId;
    private float _demandRefreshTimer;
    private volatile bool _demandRefreshForced = true;
    private long _cancelledChunkWorkCount;
    private long _supersededChunkWorkCount = 0;
    private long _generationExecutionTicks;
    private long _genAllocBytes;
    private long _colAllocBytes;
    private int _generationCompletionCount;
    private int _generationDispatchedCount;
    private readonly long[] _generationTicksByCategory = new long[4];
    private readonly int[] _generationCompletionsByCategory = new int[4];
    private readonly long[] _lastGenerationTicksByCategory = new long[4];
    private readonly long[] _visibleIncompleteGenerationTicks = new long[4];
    private Vector3 _focusVelocity;
    private Vector3 _lastFocusPosition;
    private DateTime _lastFocusSampleUtc;
    private bool _hasFocusHistory;


    // ---- Diagnostics ----
    public int RelevantWorldChunkCount => _chunkDemand.Values.Count(static d => d.WorldDemand);
    public int ActiveGenerationTaskCount => Volatile.Read(ref _generationJobsInFlight);
    public int PreparedGenerationWorkCount => _preparedGeneration.Count;
    public int PendingGenerationDemandCount => _chunkDemand.Values.Count(d => d.WorldDemand && !_chunkWorlds.ContainsKey(d.Coord));
    public int StreamingRecordCount => _streamingState.Count;
    public long CancelledChunkWorkCount => Interlocked.Read(ref _cancelledChunkWorkCount);
    public long SupersededChunkWorkCount => Interlocked.Read(ref _supersededChunkWorkCount);
    public int GenerationCompletionCount => _generationCompletionCount;
    public int GenerationDispatchedCount => _generationDispatchedCount;
    public long GenerationExecutionTicks => Interlocked.Read(ref _generationExecutionTicks);
    public long TotalGenerationAllocBytes => Interlocked.Read(ref _genAllocBytes);
    public long TotalColumnScanAllocBytes => Interlocked.Read(ref _colAllocBytes);

    public double AverageGenerationExecutionMs => _generationCompletionCount == 0 ? 0 : _generationExecutionTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency / _generationCompletionCount;

    private void ForceDemandRefresh()
    {
        _demandRefreshForced = true;
    }

    // ==================== Demand / relevance ====================

    private void RefreshChunkDemand(float dt)
    {
        if (!_multiChunkStreamingEnabled)
            return;

        _demandRefreshTimer += dt;
        if (!_demandRefreshForced && _demandRefreshTimer < DemandRefreshIntervalSeconds)
            return;
        _demandRefreshForced = false;
        _demandRefreshTimer = 0f;

        var now = DateTime.UtcNow;
        foreach (var entry in _chunkDemand.Values)
        {
            entry.WorldDemand = false;
            entry.WorldRetention = false;
            entry.WorldDistSq = long.MaxValue;
        }

        var chunkSize = ChunkWorldSize;
        if (_multiFocusPositions.Count > 0)
        {
            for (int i = 0; i < _multiFocusPositions.Count; i++)
                AddFocusInterest(_multiFocusPositions[i], chunkSize, now);
        }
        else if (!AllowEmptyFocusIdle)
        {
            AddFocusInterest(FocusPosition, chunkSize, now);
        }

        foreach (var anchor in _anchors.Values)
            AddAnchorInterest(anchor, chunkSize, now);

        UpdateFocusVelocity(now, chunkSize);
        if (_focusVelocity.LengthSquared() > 1f)
        {
            float speed = _focusVelocity.Length();
            float lookahead = Math.Clamp(speed * PredictionLookaheadSeconds, chunkSize, chunkSize * Math.Max(1, LoadRadius - 1));
            var predicted = FocusPosition + (Vector3.Normalize(_focusVelocity) * lookahead);
            AddDemandRegion(predicted, PredictionRadiusChunks, chunkSize, now,
                worldDemand: true, worldRetention: false,
                anchorBandRadius: -1);
        }

        foreach (var pinned in _pinnedChunks)
        {
            var entry = GetOrCreateDemand(pinned);
            entry.WorldRetention = true;
            entry.LastWorldRelevantUtc = now;
        }

        PruneDemandEntries();
        TryStartColumnSurfaceScan();
        PublishDemandView();
    }

    private void PublishDemandView()
    {
        var world = new HashSet<OctreeChunkCoord>();
        foreach (var (coord, entry) in _chunkDemand)
        {
            if (entry.WorldDemand)
                world.Add(coord);
        }
        Volatile.Write(ref _demandView, new DemandView(world));
    }

    private void AddFocusInterest(Vector3 position, float chunkSize, DateTime now)
    {
        int geometryRadius = LoadRadius + GeometryBoundaryChunks;
        AddDemandRegion(position, geometryRadius, chunkSize, now, worldDemand: true, worldRetention: false, anchorBandRadius: -1);
        AddDemandRegion(position, geometryRadius + WorldRetentionChunks, chunkSize, now, worldDemand: false, worldRetention: true, anchorBandRadius: -1);
    }

    private void AddAnchorInterest(StreamingAnchor anchor, float chunkSize, DateTime now)
    {
        int radius = Math.Clamp(anchor.RadiusChunks, 0, 24);
        // Anchors establish authoritative residency. They are not a render/visibility interest.
        int geometryRadius = Math.Clamp(radius + GeometryBoundaryChunks, 0, 24);
        AddDemandRegion(anchor.Position, geometryRadius, chunkSize, now, worldDemand: true, worldRetention: false, anchorBandRadius: radius);
        AddDemandRegion(anchor.Position, geometryRadius + WorldRetentionChunks, chunkSize, now, worldDemand: false, worldRetention: true, anchorBandRadius: radius);
    }

    private void AddDemandRegion(
        Vector3 position,
        int radius,
        float chunkSize,
        DateTime now,
        bool worldDemand,
        bool worldRetention,
        int anchorBandRadius)
    {
        radius = Math.Clamp(radius, 0, 32);
        var focus = OctreeChunkCoord.FromWorldPosition(position, chunkSize);
        int minY = ClampVerticalStreaming ? MinStreamChunkY : focus.Y - radius;
        int maxY = ClampVerticalStreaming ? MaxStreamChunkY : focus.Y + radius;
        bool smartVerticalBand = (maxY - minY) > 5 && _streamBiomeCatalog is not null;

        int focusBandMin = Math.Clamp(focus.Y - 2, minY, maxY);
        int focusBandMax = Math.Clamp(focus.Y + 2, minY, maxY);
        int seaChunkY = Math.Clamp((int)MathF.Floor(OctreeBiomeTerrainGenerator.SeaLevel / chunkSize), minY, maxY);

        for (int x = -radius; x <= radius; x++)
        {
            for (int z = -radius; z <= radius; z++)
            {
                int xzSq = (x * x) + (z * z);
                if (xzSq > (radius * radius) + 1)
                    continue;

                // Two independent vertical regions, UNIONED (never one min..max span):
                //  - surface coverage: the column's actual terrain extent (full radius)
                //  - player-local: camera-Y band within PlayerResidencyRadius (caves/overhangs/collision)
                // Unioning separately avoids demanding everything between a high-flying player and
                // the terrain surface far below.
                bool haveSurface = false;
                int surfaceLo = minY, surfaceHi = maxY;
                bool havePlayer = false;
                int playerLo = Math.Clamp(focusBandMin, minY, maxY);
                int playerHi = Math.Clamp(focusBandMax, minY, maxY);

                if (smartVerticalBand)
                {
                    int colChunkX = focus.X + x;
                    int colChunkZ = focus.Z + z;
                    if (TryGetCachedColumnExtent(colChunkX, colChunkZ, minY, maxY, out var extent))
                    {
                        haveSurface = true;
                        surfaceLo = Math.Clamp(extent.MinChunkY, minY, maxY);
                        surfaceHi = Math.Clamp(extent.MaxChunkY, minY, maxY);
                        bool withinAnchorRadius = anchorBandRadius >= 0
                            && Math.Abs(x) <= anchorBandRadius
                            && Math.Abs(z) <= anchorBandRadius
                            && xzSq <= (anchorBandRadius * anchorBandRadius) + 1;
                        havePlayer = withinAnchorRadius
                            || xzSq <= Math.Min(Math.Max(1, PlayerResidencyRadius) * Math.Max(1, PlayerResidencyRadius), (radius * radius) + 1);
                    }
                    else
                    {
                        if (worldRetention && !worldDemand)
                        {
                            // Unresolved extent: provisionally retain already-resident chunks in this
                            // column so a cleared extent cache cannot evict them inside the retention
                            // ring. Retention alone never creates generation demand for unloaded chunks.
                            RetainLoadedChunksInUnresolvedColumn(focus, x, z, xzSq, minY, maxY, now);
                            continue;
                        }
                        if (!worldDemand)
                            continue;
                        RequestColumnSurfaceSample(colChunkX, colChunkZ);
                        bool immediate = xzSq <= (long)ImmediateCoverageChunks * ImmediateCoverageChunks * 2;
                        if (!immediate)
                            continue; // unresolved relevant column: pending surface resolution only
                        havePlayer = true; // immediate provisional player band only
                    }
                }
                else
                {
                    haveSurface = true;
                    surfaceLo = minY;
                    surfaceHi = maxY;
                }

                if (haveSurface)
                    AddColumnRange(surfaceLo, surfaceHi);
                if (havePlayer)
                    AddColumnRange(playerLo, playerHi);

                void AddColumnRange(int lo, int hi)
                {
                    for (int y = lo; y <= hi; y++)
                    {
                        var coord = new OctreeChunkCoord(focus.X + x, y, focus.Z + z);
                        int dy = y - Math.Clamp(focus.Y, lo, hi);
                        long distSq = xzSq + ((long)dy * dy * 2);
                        var entry = GetOrCreateDemand(coord);
                        if (worldDemand)
                        {
                            if (!entry.WorldDemand)
                                _streamingState.GetOrCreate(coord).MarkDemanded();
                            entry.WorldDemand = true;
                            if (distSq < entry.WorldDistSq) entry.WorldDistSq = distSq;
                            entry.LastWorldRelevantUtc = now;
                        }
                        if (worldRetention)
                        {
                            entry.WorldRetention = true;
                            if (distSq < entry.WorldDistSq) entry.WorldDistSq = distSq;
                            entry.LastWorldRelevantUtc = now;
                        }
                    }
                }
            }
        }
    }

    private void RetainLoadedChunksInUnresolvedColumn(
        OctreeChunkCoord focus, int offsetX, int offsetZ, int xzSq, int minY, int maxY, DateTime now)
    {
        for (int y = minY; y <= maxY; y++)
        {
            var coord = new OctreeChunkCoord(focus.X + offsetX, y, focus.Z + offsetZ);
            if (!_chunkWorlds.ContainsKey(coord))
                continue;
            int dy = y - focus.Y;
            long distSq = xzSq + ((long)dy * dy * 2);
            var entry = GetOrCreateDemand(coord);
            entry.WorldRetention = true;
            if (distSq < entry.WorldDistSq) entry.WorldDistSq = distSq;
            entry.LastWorldRelevantUtc = now;
        }
    }

    private void RequestColumnSurfaceSample(int chunkX, int chunkZ)
    {
        var key = (chunkX, chunkZ);
        if (_columnSurfaceChunkYCache.ContainsKey(key))
            return;
        _columnSurfaceRequests.TryAdd(key, 0);
    }

    private bool TryGetCachedColumnExtent(int chunkX, int chunkZ, int minY, int maxY, out ColumnExtent extent)
    {
        if (_columnSurfaceChunkYCache.TryGetValue((chunkX, chunkZ), out var cached))
        {
            extent = new ColumnExtent(Math.Clamp(cached.MinChunkY, minY, maxY), Math.Clamp(cached.MaxChunkY, minY, maxY), cached.Flooded);
            return true;
        }
        extent = default;
        return false;
    }

    private void TryStartColumnSurfaceScan()
    {
        if (_columnSurfaceRequests.IsEmpty)
            return;
        if (!TaskManager.IsRunning)
        {
            ScanColumnSurfaceBatch(_columnSurfaceRequests.Keys.ToArray());
            _demandRefreshForced = true;
            return;
        }
        if (Interlocked.CompareExchange(ref _columnScanRunning, 1, 0) != 0)
            return;

        var batch = _columnSurfaceRequests.Keys.ToArray();
        TaskManager.EnqueueBackground(() =>
        {
            try
            {
                ScanColumnSurfaceBatch(batch);
            }
            finally
            {
                _demandRefreshForced = true;
                Interlocked.Exchange(ref _columnScanRunning, 0);
                TryStartColumnSurfaceScan();
            }
        });
    }

    private void ScanColumnSurfaceBatch((int X, int Z)[] batch)
    {
        int version = Volatile.Read(ref _columnScanVersion);
        float chunkSize = ChunkWorldSize;
        int size = ChunkResolution;
        var terrainColumns = _terrainColumns;
        var biomeCatalog = _streamBiomeCatalog;
        var templateCatalog = _streamTemplateCatalog;
        var stampCatalog = _streamStampCatalog;
        var seed = _streamWorldSeed;
        var quantization = _streamTerrainQuantization;
        var geometryCleanup = _streamGeometryCleanup;
        var geometryCleanupStrength = _streamGeometryCleanupStrength;
        var provider = BiomeProvider;
        int degree = Math.Clamp(Environment.ProcessorCount / 3, 2, 4);
        var options = new System.Threading.Tasks.ParallelOptions
        {
            MaxDegreeOfParallelism = degree,
            TaskScheduler = LowPriorityTaskScheduler.Shared,
        };
        System.Threading.Tasks.Parallel.ForEach(batch, options, key =>
        {
            long allocStart = GC.GetAllocatedBytesForCurrentThread();
            try
            {
                lock (_columnScanSync)
                {
                    if (version != Volatile.Read(ref _columnScanVersion))
                        return;
                    if (_columnSurfaceChunkYCache.ContainsKey(key))
                    {
                        _columnSurfaceRequests.TryRemove(key, out _);
                        return;
                    }
                }

                int originX = (int)MathF.Round(key.X * chunkSize);
                int originZ = (int)MathF.Round(key.Z * chunkSize);
                float minH, maxH;
                if (biomeCatalog is not null && templateCatalog is not null)
                {
                    // Scanning only needs height ranges; create a lightweight column without biome data
                    // and without caching it in the shared TerrainColumnCache (which stores full columns
                    // with biome data for generation). This avoids polluting the shared cache with
                    // lightweight columns that would break generation if retrieved.
                    var cache = new OctreeBiomeTerrainGenerator.ColumnSampleCache(
                        originX, originZ, size, seed, provider,
                        biomeCatalog, templateCatalog, stampCatalog,
                        null, quantization,
                        geometryCleanup, geometryCleanupStrength,
                        allocateBiomeData: false);
                    (minH, maxH) = cache.SampleHeightRange(originX, originZ, originX + size, originZ + size);
                    cache.Dispose();
                }
                else
                {
                    float h = SampleTerrainHeightAt((key.X + 0.5f) * chunkSize, (key.Z + 0.5f) * chunkSize);
                    minH = maxH = h;
                }
                int minChunkY = (int)MathF.Floor(minH / chunkSize);
                int maxChunkY = (int)MathF.Floor(maxH / chunkSize);
                int seaChunkY = (int)MathF.Floor((OctreeBiomeTerrainGenerator.SeaLevel - 1f) / chunkSize);
                bool flooded = minH < OctreeBiomeTerrainGenerator.SeaLevel;
                if (flooded)
                    maxChunkY = Math.Max(maxChunkY, seaChunkY);

                lock (_columnScanSync)
                {
                    if (version != Volatile.Read(ref _columnScanVersion))
                        return;
                    _columnSurfaceChunkYCache[key] = new ColumnExtent(minChunkY, maxChunkY, flooded);
                    _columnSurfaceRequests.TryRemove(key, out _);
                }
            }
            finally
            {
                long delta = GC.GetAllocatedBytesForCurrentThread() - allocStart;
                if (delta > 0)
                    Interlocked.Add(ref _colAllocBytes, delta);
            }
        });
    }

    /// <summary>
    /// Drops cached column extents and invalidates any in-flight scan before a world/config change,
    /// so a stale background sample cannot repopulate the cache with the previous world's heights.
    /// </summary>
    private void ResetColumnSurfaceCache()
    {
        lock (_columnScanSync)
        {
            _terrainColumns = new();
            _columnSurfaceChunkYCache.Clear();
            _columnSurfaceRequests.Clear();
            Interlocked.Increment(ref _columnScanVersion);
            _demandRefreshForced = true;
        }
    }

    private ChunkDemandEntry GetOrCreateDemand(OctreeChunkCoord coord)
    {
        if (!_chunkDemand.TryGetValue(coord, out var entry))
        {
            entry = new ChunkDemandEntry(coord);
            _chunkDemand[coord] = entry;
        }
        return entry;
    }

    private void PruneDemandEntries()
    {
        var now = DateTime.UtcNow;
        var remove = new List<OctreeChunkCoord>();
        foreach (var (coord, entry) in _chunkDemand)
        {
            if (!entry.WorldDemand && !entry.WorldRetention)
                remove.Add(coord);
        }

        for (int i = 0; i < remove.Count; i++)
            _chunkDemand.Remove(remove[i]);

        // Terminal lifecycle records from travelled-through chunks must not accumulate forever.
        int stateCount = _streamingState.Count;
        int terminalBudget = stateCount > 8192 ? 2048 : 128;
        int terminalAgeSeconds = stateCount > 8192 ? 5 : 30;
        _streamingState.PruneTerminal(
            coord => _chunkDemand.ContainsKey(coord)
                || _chunkWorlds.ContainsKey(coord)
                || _generationInFlight.ContainsKey(coord),
            now.AddSeconds(-terminalAgeSeconds),
            terminalBudget);
    }

    // ==================== Selection / dispatch ====================

    private void ApplyCompletedChunkWork()
    {
        int count = 0;
        while (_completedGenerations.TryDequeue(out var generation))
        {
            ApplyGenerationCompletion(generation);
            count++;
        }
        LastAppliedCompletionCount = count;
    }

    private void DispatchChunkWork()
    {
        if (!_multiChunkStreamingEnabled)
        {
            LastDispatchLockWaitMs = 0;
            return;
        }

        long tWait = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (_dispatchLock)
        {
            LastDispatchLockWaitMs = System.Diagnostics.Stopwatch.GetElapsedTime(tWait).TotalMilliseconds;
            PrepareTerrainWorkLocked(DateTime.UtcNow);
            DispatchPreparedLocked();
        }
    }

    private void PrepareTerrainWorkLocked(DateTime now)
    {
        _selectionScratch.Clear();
        CollectGenerationCandidates(now, _selectionScratch);
        var oldGeneration = _preparedGeneration.ToArray();
        _preparedGeneration.Clear();
        _preparedCoords.Clear();

        int generationLimit = Math.Max(0, MaxPreparedGenerationTasks);
        for (int i = 0, taken = 0; i < _selectionScratch.Count && taken < generationLimit; i++)
        {
            var candidate = _selectionScratch[i];
            if (_preparedCoords.Contains(candidate.Coord) || _generationInFlight.ContainsKey(candidate.Coord))
                continue;
            var item = FindPrepared(oldGeneration, candidate.Coord, generation: true);
            if (item is null)
                item = new PreparedTerrainWork { IsGeneration = true, Coord = candidate.Coord };
            item.Score = candidate.Score;
            item.Category = _chunkDemand.TryGetValue(candidate.Coord, out var catEntry)
                ? ClassifyDemandCategory(candidate.Coord, catEntry.WorldDistSq)
                : TerrainDemandCategory.Background;
            _preparedGeneration.Add(item);
            _preparedCoords.Add(item.Coord);
            taken++;
        }

        _preparedGeneration.Sort(static (a, b) => a.Score.CompareTo(b.Score));
    }

    private static PreparedTerrainWork? FindPrepared(PreparedTerrainWork[] items, OctreeChunkCoord coord, bool generation)
    {
        for (int i = 0; i < items.Length; i++)
        {
            if (items[i].IsGeneration == generation && items[i].Coord == coord)
                return items[i];
        }
        return null;
    }

    private void DispatchPreparedLocked()
    {
        int limit = Math.Min(MaxConcurrentTerrainTasks, MaxConcurrentGenerationTasks);
        while (_preparedGeneration.Count > 0 && _generationJobsInFlight < limit)
        {
            var selected = _preparedGeneration[0];
            _preparedGeneration.RemoveAt(0);
            _preparedCoords.Remove(selected.Coord);
            if (IsPreparedWorkStillValid(selected))
                StartGenerationTaskCore(selected.Coord, selected.Category);
        }
    }

    private bool IsPreparedWorkStillValid(PreparedTerrainWork item)
    {
        var view = Volatile.Read(ref _demandView);
        var coord = item.Coord;
        if (item.IsGeneration)
        {
            if (!view.WorldDemand.Contains(coord))
                return false;
            if (_chunkWorlds.ContainsKey(coord) || _generationInFlight.ContainsKey(coord))
                return false;
            return true;
        }

        return false;
    }

    private void CollectGenerationCandidates(DateTime now, List<ChunkSelection> output)
    {
        int limit = Math.Max(1, MaxPreparedGenerationTasks + MaxConcurrentGenerationTasks);
        foreach (var (coord, entry) in _chunkDemand)
        {
            if (!entry.WorldDemand)
                continue;
            if (_chunkWorlds.ContainsKey(coord) || _generationInFlight.ContainsKey(coord))
                continue;
            if (_generationRetryAfter.TryGetValue(coord, out var retry) && retry > now)
                continue;

            float score = DemandPriorityScore(coord, entry.WorldDistSq, _streamingState.TryGetChunk(coord, out var record) ? record.FirstDemandedUtc : null, now);
            InsertTopCandidate(output, new ChunkSelection(coord, score), limit);
        }
        output.Sort(static (a, b) => a.Score != b.Score ? a.Score.CompareTo(b.Score) : a.Coord.X.CompareTo(b.Coord.X));
    }


    private static void InsertTopCandidate(List<ChunkSelection> output, ChunkSelection candidate, int limit)
    {
        if (output.Count < limit)
        {
            output.Add(candidate);
            return;
        }

        int worst = 0;
        for (int i = 1; i < output.Count; i++)
        {
            if (output[i].Score > output[worst].Score)
                worst = i;
        }
        if (candidate.Score < output[worst].Score)
            output[worst] = candidate;
    }


    private void UpdateFocusVelocity(DateTime now, float chunkSize)
    {
        var primary = _multiFocusPositions.Count > 0 ? _multiFocusPositions[0] : FocusPosition;
        if (_hasFocusHistory)
        {
            double dt = (now - _lastFocusSampleUtc).TotalSeconds;
            if (dt > 0.001 && dt < 1.0)
            {
                var instant = (primary - _lastFocusPosition) / (float)dt;
                float maxSpeed = 96f;
                if (instant.LengthSquared() > maxSpeed * maxSpeed)
                    instant = Vector3.Normalize(instant) * maxSpeed;
                _focusVelocity = Vector3.Lerp(_focusVelocity, instant, 0.35f);
                if (_focusVelocity.LengthSquared() < 0.25f)
                    _focusVelocity = Vector3.Zero;
            }
            else
            {
                _focusVelocity = Vector3.Zero;
            }
        }
        _lastFocusPosition = primary;
        _lastFocusSampleUtc = now;
        _hasFocusHistory = true;
    }

    private TerrainDemandCategory ClassifyDemandCategory(OctreeChunkCoord coord, long distSq)
    {
        long immediateSq = (long)ImmediateCoverageChunks * ImmediateCoverageChunks * 2;
        if (distSq <= immediateSq)
            return TerrainDemandCategory.Critical;
        if (IsChunkInDemandFrustum(coord))
            return TerrainDemandCategory.Visible;
        if (IsPredictiveDemand(coord, distSq))
            return TerrainDemandCategory.Predictive;
        return TerrainDemandCategory.Background;
    }

    private bool IsPredictiveDemand(OctreeChunkCoord coord, long distSq)
    {
        long peripheralSq = (long)ImmediateCoverageChunks * ImmediateCoverageChunks * 8;
        if (distSq <= peripheralSq)
            return true;
        if (_focusVelocity.LengthSquared() <= 1f)
            return false;

        float speed = _focusVelocity.Length();
        float lookahead = Math.Clamp(speed * PredictionLookaheadSeconds, ChunkWorldSize, ChunkWorldSize * Math.Max(1, LoadRadius - 1));
        var predicted = OctreeChunkCoord.FromWorldPosition(
            FocusPosition + (Vector3.Normalize(_focusVelocity) * lookahead), ChunkWorldSize);
        int dx = Math.Abs(coord.X - predicted.X);
        int dy = Math.Abs(coord.Y - predicted.Y);
        int dz = Math.Abs(coord.Z - predicted.Z);
        return Math.Max(dx, Math.Max(dy, dz)) <= Math.Max(1, PredictionRadiusChunks);
    }

    private float DemandPriorityScore(OctreeChunkCoord coord, long distSq, DateTime? firstDemandedUtc, DateTime now)
    {
        var category = ClassifyDemandCategory(coord, distSq);
        int tier = (int)category;
        if (category == TerrainDemandCategory.Background && firstDemandedUtc is { } demanded
            && (now - demanded).TotalSeconds >= BackgroundFairnessSeconds)
            tier = (int)TerrainDemandCategory.Predictive;
        return tier * 1_000_000f + distSq - AgeBonus(firstDemandedUtc, now);
    }

    private bool IsChunkInDemandFrustum(OctreeChunkCoord coord)
    {
        if (!_hasDemandFrustum)
            return false;
        float size = ChunkWorldSize;
        var origin = coord.ToWorldOrigin(size);
        var pad = new Vector3(1.25f);
        return _demandFrustum.IntersectsAabb(origin - pad, origin + new Vector3(size) + pad);
    }

    /// <summary>Client-side demand view used during loading before the render camera is updated.</summary>
    public void SetDemandView(Vector3 eyePosition, Vector3 forward, float fovYDegrees, float aspect, float farDistance)
    {
        var frustum = ViewFrustum.Create(eyePosition, forward, Vector3.UnitY, fovYDegrees, aspect, 0.1f, MathF.Max(farDistance, ChunkWorldSize * 2f));
        SetDemandFrustum(frustum, valid: true);
    }

    internal void SetDemandFrustum(ViewFrustum frustum, bool valid)
    {
        _demandFrustum = frustum;
        _hasDemandFrustum = valid;
    }

    private static float AgeBonus(DateTime? firstDemandedUtc, DateTime now)
    {
        if (firstDemandedUtc is null)
            return 0f;
        float ageSeconds = (float)Math.Max(0, (now - firstDemandedUtc.Value).TotalSeconds);
        return Math.Min(ageSeconds * AgeFairnessPerSecond, MaxAgeFairnessBonus);
    }


    private void StartGenerationTaskCore(OctreeChunkCoord coord, TerrainDemandCategory category)
    {
        _generationJobsInFlight++;
        long jobId = ++_nextChunkJobId;
        _generationInFlight[coord] = jobId;
        _generationDispatchedCount++;
        _streamingState.GetOrCreate(coord).TryTransition(ChunkLifecycleState.Generating, "generation dispatch", out _);

        bool realGen = _multiChunkStreamingEnabled
            && _streamBiomeCatalog is not null
            && _streamTemplateCatalog is not null;
        var catalog = _streamBiomeCatalog;
        var templates = _streamTemplateCatalog;
        var stamps = _streamStampCatalog;
        var provider = BiomeProvider;
        var registry = ContentRegistry;
        var loader = ChunkPersistenceLoader;
        int seed = _streamWorldSeed;
        int depth = _streamChunkDepth;
        float chunkSize = ChunkWorldSize;
        bool genWater = HasVoxelWaterEnabled;
        long epoch = Interlocked.Read(ref _streamEpoch);
        var columns = _terrainColumns;
        float quantization = _streamTerrainQuantization;
        // Generation still owns this world exclusively. Capture before publication so the
        // renderer never needs to traverse a newly arrived mutable tree on the frame thread.
        var content = _surfaceContentContext?.Content;

        TaskManager.EnqueueBackground(() =>
        {
            long allocStart = GC.GetAllocatedBytesForCurrentThread();
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                if (Interlocked.Read(ref _streamEpoch) != epoch)
                {
                    _completedGenerations.Enqueue(new GenerationCompletion(coord, jobId, epoch, null, false, false, null, 0, 0, "epoch changed", 0, string.Empty, category));
                    return;
                }

                if (!realGen || catalog is null || templates is null)
                {
                    _completedGenerations.Enqueue(new GenerationCompletion(coord, jobId, epoch, null, true, false, null, 0, 0, "generation disabled", 0, DeterministicChunkHash(coord), category));
                    return;
                }

                if (_chunkWorlds.ContainsKey(coord))
                {
                    _completedGenerations.Enqueue(new GenerationCompletion(coord, jobId, epoch, null, true, false, null, 0, 0, null, System.Diagnostics.Stopwatch.GetTimestamp() - start, DeterministicChunkHash(coord), category));
                    return;
                }

                EditableOctreeWorld? loaded = loader?.Invoke(coord);
                if (loaded is null)
                {
                    loaded = new EditableOctreeWorld(OctreeCellState.Empty);
                    var origin = coord.ToWorldOrigin(chunkSize);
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
                            TerrainQuantizationLevel = quantization,
                            GeometryCleanup = _streamGeometryCleanup,
                            GeometryCleanupStrength = _streamGeometryCleanupStrength,
                        },
                        includeCommands: false,
                        preloadedTemplates: templates,
                        generateVoxelWater: genWater,
                        preloadedStamps: stamps,
                        sharedColumns: columns);
                }

                loaded.SetWorldBounds(coord.ToWorldOrigin(chunkSize), chunkSize);
                bool hasSolid = ContainsSolidLeaf(loaded.Root);
                List<VoxelCellCoord>? simCells = null;
                byte openMask = 0;
                byte simMask = 0;
                if (registry is not null)
                    simCells = DiscoverChunkSimulationCells(coord, loaded, chunkSize, depth, registry, out openMask, out simMask);

                SurfaceOctree? snapshot = null;
                if (content is not null)
                {
                    var region = new MeshRegion(coord.ToWorldOrigin(chunkSize), chunkSize);
                    try { snapshot = new SurfaceOctree(loaded.Root, region, content); }
                    catch (ArgumentException) { /* Authoritative generation remains independent of presentation. */ }
                }
                long generationTicks = System.Diagnostics.Stopwatch.GetTimestamp() - start;
                _completedGenerations.Enqueue(new GenerationCompletion(
                    coord,
                    jobId,
                    epoch,
                    loaded,
                    false,
                    hasSolid,
                    simCells,
                    openMask,
                    simMask,
                    null,
                    generationTicks,
                    DeterministicChunkHash(coord),
                    category, content, snapshot));
            }
            catch (Exception ex)
            {
                _completedGenerations.Enqueue(new GenerationCompletion(coord, jobId, epoch, null, false, false, null, 0, 0, ex.Message, System.Diagnostics.Stopwatch.GetTimestamp() - start, string.Empty, category));
            }
            finally
            {
                long delta = GC.GetAllocatedBytesForCurrentThread() - allocStart;
                if (delta > 0)
                    Interlocked.Add(ref _genAllocBytes, delta);
                lock (_dispatchLock)
                {
                    _generationJobsInFlight--;
                    DispatchPreparedLocked();
                }
            }
        });
    }

    private static void EnsureGeneratedState(OctreeChunkStreamingState.ChunkRecord record)
    {
        var state = record.State;
        if (state is ChunkLifecycleState.Unloaded or ChunkLifecycleState.QueuedForLoad or ChunkLifecycleState.Failed or ChunkLifecycleState.Generating)
        {
            if (state != ChunkLifecycleState.Generating)
                record.TryTransition(ChunkLifecycleState.Generating, "world generation", out _);
            record.TryTransition(ChunkLifecycleState.Generated, "world generation", out _);
        }
    }


    private void ApplyGenerationCompletion(GenerationCompletion completion)
    {
        int categoryIndex = (int)completion.Category;
        Interlocked.Add(ref _generationTicksByCategory[categoryIndex], completion.DurationTicks);
        Interlocked.Increment(ref _generationCompletionsByCategory[categoryIndex]);
        if (_generationInFlight.TryGetValue(completion.Coord, out long jobId) && jobId == completion.JobId)
            _generationInFlight.TryRemove(completion.Coord, out _);

        if (completion.DurationTicks > 0)
        {
            Interlocked.Add(ref _generationExecutionTicks, completion.DurationTicks);
            _generationCompletionCount++;
        }

        if (completion.Epoch != Interlocked.Read(ref _streamEpoch))
        {
            SettleDiscardedGenerationState(completion.Coord);
            Interlocked.Increment(ref _cancelledChunkWorkCount);
            return;
        }

        if (completion.Error is not null)
        {
            _streamingState.GetOrCreate(completion.Coord).MarkFailure(completion.Error);
            _generationRetryAfter[completion.Coord] = DateTime.UtcNow.AddSeconds(2);
            return;
        }

        bool relevant = _chunkDemand.TryGetValue(completion.Coord, out var demand)
            && (demand.WorldDemand || demand.WorldRetention || _pinnedChunks.Contains(completion.Coord));
        if (!relevant && !_chunkWorlds.ContainsKey(completion.Coord))
        {
            SettleDiscardedGenerationState(completion.Coord);
            Interlocked.Increment(ref _cancelledChunkWorkCount);
            return;
        }

        if (_chunkWorlds.ContainsKey(completion.Coord))
        {
            // An authoritative world appeared while generation was running (edit/load/replication).
            // Never replace it with the generated result; merely resume its publication state.
            Interlocked.Increment(ref _cancelledChunkWorkCount);
            EnsureGeneratedState(_streamingState.GetOrCreate(completion.Coord));
            return;
        }

        if (completion.AlreadyPresent || completion.World is null)
        {
            SettleDiscardedGenerationState(completion.Coord);
            return;
        }

        var world = completion.World;
        world.SetWorldBounds(completion.Coord.ToWorldOrigin(ChunkWorldSize), ChunkWorldSize);
        _chunkWorlds[completion.Coord] = world;
        _chunkRevisions[completion.Coord] = 0;
        LightEngine.OnChunkLoaded(completion.Coord);
        RecordTerrainChange(completion.Coord);
        if (completion.Snapshot is { } snapshot && ReferenceEquals(_surfaceContentContext?.Content, completion.Content))
            _surfaceRenderer?.SeedSnapshot(completion.Epoch,
                new TerrainReadChunk(completion.Coord, snapshot.Region, world, 0), snapshot);
        _rayBoundsCaches.TryRemove(completion.Coord, out _);
        _chunkContentRevisions[completion.Coord] = 0;
        _chunkChanges.TryRemove(completion.Coord, out _);
        _chunkHasSolid[completion.Coord] = completion.HasSolid;
        _chunkBoundaryMasks[completion.Coord] = (completion.OpenMask, completion.SimMask);

        var record = _streamingState.GetOrCreate(completion.Coord);
        record.ApplyGenerationPayload(new ChunkGenerationPayload(completion.Coord, completion.Hash, world));

        if (completion.SimCells is not null && EnableFluidSimulation && _voxelSim.Enabled && ContentRegistry is not null)
        {
            _voxelSim.Bind(this, ContentRegistry);
            _voxelSim.EnqueueDiscoveredCells(completion.SimCells);
            if (_multiChunkStreamingEnabled)
                WakeCrossChunkBoundarySimCells(completion.Coord, completion.OpenMask, completion.SimMask);
        }

        if (record.TryTransition(ChunkLifecycleState.Generated, "world published", out _))
            NotifyChunkLoaded(completion.Coord);
    }

    /// <summary>Raises the owner-thread chunk-loaded notification used by replication and Lua.</summary>
    private void NotifyChunkLoaded(OctreeChunkCoord coord) => OnChunkLoaded?.Invoke(coord);

    private void SettleDiscardedGenerationState(OctreeChunkCoord coord)
    {
        if (!_streamingState.TryGetChunk(coord, out var record))
            return;
        if (record.State is not (ChunkLifecycleState.Generating or ChunkLifecycleState.QueuedForLoad))
            return;

        if (_chunkWorlds.ContainsKey(coord))
        {
            record.TryTransition(ChunkLifecycleState.Generated, "generation discarded; world resident", out _);
            return;
        }

        record.TryTransition(ChunkLifecycleState.QueuedForUnload, "generation discarded", out _);
        record.TryTransition(ChunkLifecycleState.Unloading, "generation discarded", out _);
        record.TryTransition(ChunkLifecycleState.Unloaded, "generation discarded", out _);
    }


    // ==================== World retention / eviction ====================


    private void EvictChunkWorlds()
    {
        if (!_multiChunkStreamingEnabled || _chunkWorlds.Count == 0)
            return;

        int evicted = 0;
        int limit = Math.Max(1, MaxChunkUnloadsPerTick);

        // First evict anything outside the retention envelope.
        var candidates = new List<(OctreeChunkCoord Coord, DateTime LastRelevant)>();
        foreach (var (coord, _) in _chunkWorlds)
        {
            if (_pinnedChunks.Contains(coord) || _retainedUnsavedWorlds.Contains(coord))
                continue;
            if (_chunkDemand.TryGetValue(coord, out var demand) && (demand.WorldDemand || demand.WorldRetention))
                continue;
            candidates.Add((coord, _chunkDemand.TryGetValue(coord, out var e) ? e.LastWorldRelevantUtc : DateTime.MinValue));
        }

        candidates.Sort(static (a, b) => a.LastRelevant.CompareTo(b.LastRelevant));
        for (int i = 0; i < candidates.Count && evicted < limit; i++)
        {
            if (TryEvictWorld(candidates[i].Coord))
                evicted++;
        }

        // Soft memory cap: evict oldest retention-only worlds, never active demand or pinned.
        if (_chunkWorlds.Count <= MaxRetainedChunkWorlds)
            return;

        var lru = new List<(OctreeChunkCoord Coord, DateTime LastRelevant)>();
        foreach (var (coord, _) in _chunkWorlds)
        {
            if (_pinnedChunks.Contains(coord) || _retainedUnsavedWorlds.Contains(coord))
                continue;
            if (!_chunkDemand.TryGetValue(coord, out var demand) || demand.WorldDemand)
                continue;
            lru.Add((coord, demand.LastWorldRelevantUtc));
        }

        lru.Sort(static (a, b) => a.LastRelevant.CompareTo(b.LastRelevant));
        for (int i = 0; i < lru.Count && evicted < limit && _chunkWorlds.Count > MaxRetainedChunkWorlds; i++)
        {
            if (TryEvictWorld(lru[i].Coord))
                evicted++;
        }
    }

    private bool TryEvictWorld(OctreeChunkCoord coord)
    {
        if (_pinnedChunks.Contains(coord))
            return false;
        if (!_chunkWorlds.TryGetValue(coord, out var world))
            return false;

        bool keepWorld = false;
        if (_unsavedChunks.ContainsKey(coord))
        {
            var saver = ChunkPersistenceSaver;
            if (saver is null)
            {
                // Modified authoritative data must not be lost when no saver is available.
                keepWorld = true;
                _retainedUnsavedWorlds.Add(coord);
            }
            else
            {
                try
                {
                    saver(coord, world);
                    _unsavedChunks.TryRemove(coord, out _);
                    _retainedUnsavedWorlds.Remove(coord);
                }
                catch (Exception ex)
                {
                    _logger.LogError($"Failed to persist chunk {coord} before eviction: {ex.Message}");
                    return false;
                }
            }
        }

        if (!keepWorld)
        {
            _chunkWorlds.TryRemove(coord, out _);
            LightEngine.OnChunkUnloaded(coord);
            RecordTerrainChange(coord);
            _rayBoundsCaches.TryRemove(coord, out _);
            _chunkRevisions.TryRemove(coord, out _);
            _chunkContentRevisions.TryRemove(coord, out _);
            _chunkBoundaryMasks.TryRemove(coord, out _);
            _chunkHasSolid.TryRemove(coord, out _);
            _chunkChanges.TryRemove(coord, out _);
        }

        _generationRetryAfter.Remove(coord);

        if (_streamingState.TryGetChunk(coord, out var record))
        {
            record.ClearPayloads();
            if (record.State is not ChunkLifecycleState.Unloaded)
            {
                record.TryTransition(ChunkLifecycleState.QueuedForUnload, "evicted", out _);
                record.TryTransition(ChunkLifecycleState.Unloading, "evicted", out _);
                if (record.TryTransition(ChunkLifecycleState.Unloaded, "evicted", out _))
                    OnChunkUnloaded?.Invoke(coord);
            }
        }

        return true;
    }


    // ==================== Helpers ====================

    private static string DeterministicChunkHash(OctreeChunkCoord coord)
        => $"{coord.X}:{coord.Y}:{coord.Z}";

    private static bool ContainsSolidLeaf(EditableOctreeNode node)
    {
        if (!node.IsInternal)
            return node.LeafState == OctreeCellState.Solid;
        for (byte i = 0; i < 8; i++)
        {
            if (ContainsSolidLeaf(node.GetChildOrThrow(i)))
                return true;
        }
        return false;
    }

    private bool IsDemandRetained(OctreeChunkCoord coord)
        => _pinnedChunks.Contains(coord)
        || (_chunkDemand.TryGetValue(coord, out var demand) && (demand.WorldDemand || demand.WorldRetention));
}
