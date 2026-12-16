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

using System.Buffers;
using System.Numerics;
using System.Threading.Tasks;
using LunarRay.Core.World.Content;
using LunarRay.Core.World.Streaming;

namespace LunarRay.Core.World;

/// <summary>
/// Dual-channel (SkyLight + BlockLight) voxel flood-fill lighting engine over resident octree chunks.
/// SkyLight propagates top-down from open sky (with surface-height awareness so deep caves never
/// treat unloaded surface chunks as open sky) and floods horizontally/upward into caves.
/// BlockLight propagates outward from emissive blocks (e.g. lava) and static Lua/device lights
/// without bleeding through solid opaque walls.
/// </summary>
public sealed class VoxelLightEngine
{
    private sealed class CachedGrid
    {
        public long Revision;
        public readonly byte[] Opacity = new byte[ChunkLightVolume.CellCount];
        public readonly byte[] Emission = new byte[ChunkLightVolume.CellCount];
    }

    private static readonly (int Dx, int Dy, int Dz)[] FaceNeighbors =
    [
        ( 1,  0,  0),
        (-1,  0,  0),
        ( 0,  1,  0),
        ( 0, -1,  0),
        ( 0,  0,  1),
        ( 0,  0, -1),
    ];

    private readonly object _sync = new();
    private readonly Func<OctreeChunkCoord, EditableOctreeWorld?> _getChunkWorld;
    private readonly Func<OctreeChunkCoord, long> _getChunkRevision;
    private readonly Func<(int ChunkX, int ChunkZ), int?>? _getSurfaceMaxChunkY;

    private readonly Dictionary<OctreeChunkCoord, ChunkLightVolume> _volumes = new();
    private readonly Dictionary<(int X, int Z), List<int>> _columnIndex = new();
    private readonly Dictionary<OctreeChunkCoord, CachedGrid> _gridCache = new();
    private readonly HashSet<OctreeChunkCoord> _dirtyChunks = new();
    private readonly Dictionary<(int X, int Y, int Z), byte> _staticLights = new();

    // Reusable scratch collections (accessed strictly under _sync) to avoid per-frame GC churn.
    private readonly HashSet<OctreeChunkCoord> _batchScratch = new();
    private readonly List<OctreeChunkCoord> _pruneScratch = new();
    private readonly Dictionary<(int X, int Z), List<OctreeChunkCoord>> _dirtyByColumnScratch = new();
    private readonly List<(int X, int Z)> _dirtyColumnOrderScratch = new();
    private readonly Stack<List<OctreeChunkCoord>> _dirtyListPool = new();
    private readonly Dictionary<OctreeChunkCoord, CachedGrid> _gridsScratch = new();
    private readonly Dictionary<OctreeChunkCoord, byte[]> _snapshotsScratch = new();
    private readonly HashSet<OctreeChunkCoord> _touchedScratch = new();
    private readonly HashSet<(int X, int Z)> _columnsScratch = new();
    private readonly List<int> _colChunksScratch = new();
    private readonly List<OctreeChunkCoord> _columnTouchedScratch = new();
    private readonly HashSet<OctreeChunkCoord> _columnTouchedSetScratch = new();
    private readonly Queue<(OctreeChunkCoord Coord, int Index)> _skyQueueScratch = new();
    private readonly Queue<(OctreeChunkCoord Coord, int Index)> _blockQueueScratch = new();

    private WorldContentRegistry? _content;
    private float _chunkWorldSize;

    public VoxelLightEngine(
        Func<OctreeChunkCoord, EditableOctreeWorld?> getChunkWorld,
        Func<OctreeChunkCoord, long> getChunkRevision,
        WorldContentRegistry? content = null,
        Func<(int ChunkX, int ChunkZ), int?>? getSurfaceMaxChunkY = null,
        float chunkWorldSize = 16f)
    {
        _getChunkWorld = getChunkWorld ?? throw new ArgumentNullException(nameof(getChunkWorld));
        _getChunkRevision = getChunkRevision ?? throw new ArgumentNullException(nameof(getChunkRevision));
        _content = content;
        _getSurfaceMaxChunkY = getSurfaceMaxChunkY;
        _chunkWorldSize = chunkWorldSize > 0f ? chunkWorldSize : 16f;
    }

    public WorldContentRegistry? ContentRegistry
    {
        get => _content;
        set => _content = value;
    }

    public float ChunkWorldSize
    {
        get => _chunkWorldSize;
        set { if (value > 0f) _chunkWorldSize = value; }
    }

    public int VolumeCount
    {
        get { lock (_sync) return _volumes.Count; }
    }

    public int DirtyCount
    {
        get { lock (_sync) return _dirtyChunks.Count; }
    }

    public double LastProcessDirtyLockWaitMs { get; private set; }
    public int LastProcessedChunkCount { get; private set; }

    public void Clear()
    {
        lock (_sync)
        {
            _volumes.Clear();
            _columnIndex.Clear();
            _gridCache.Clear();
            _dirtyChunks.Clear();
            _staticLights.Clear();
        }
    }

    public bool TryGetVolume(OctreeChunkCoord coord, out ChunkLightVolume volume)
    {
        lock (_sync)
            return _volumes.TryGetValue(coord, out volume!);
    }

    public ChunkLightVolume? GetVolumeOrNull(OctreeChunkCoord coord)
    {
        lock (_sync)
            return _volumes.TryGetValue(coord, out var vol) ? vol : null;
    }

    /// <summary>
    /// Computes an allocation-free 64-bit hash over the lit state and revision of
    /// <paramref name="coord"/> and its 26 neighbors so callers can detect when a chunk's
    /// smooth vertex lighting / AO dependencies have actually changed.
    /// </summary>
    public long ComputeNeighborhoodRevisionHash(OctreeChunkCoord coord)
    {
        const ulong fnvOffset = 14695981039346656037UL;
        const ulong fnvPrime = 1099511628211UL;

        lock (_sync)
        {
            ulong hash = fnvOffset;
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        var n = new OctreeChunkCoord(coord.X + dx, coord.Y + dy, coord.Z + dz);
                        long rev = _volumes.TryGetValue(n, out var vol) && vol.IsLit ? vol.Revision : -1L;
                        ulong bits = unchecked((ulong)rev);
                        for (int b = 0; b < 8; b++)
                        {
                            hash ^= (bits >> (b * 8)) & 0xFF;
                            hash *= fnvPrime;
                        }
                    }
                }
            }
            return unchecked((long)hash);
        }
    }

    public void OnChunkLoaded(OctreeChunkCoord coord)
    {
        lock (_sync)
        {
            if (!_volumes.ContainsKey(coord))
                RegisterVolumeLocked(coord, new ChunkLightVolume());
            if (_getChunkWorld(coord) is not null)
                _dirtyChunks.Add(coord);
        }
    }

    public void OnChunkEdited(OctreeChunkCoord coord)
    {
        lock (_sync)
        {
            _gridCache.Remove(coord);
            MarkChunkAndNeighborsDirtyLocked(coord, includeColumnBelow: true);
        }
    }

    public void OnChunkUnloaded(OctreeChunkCoord coord)
    {
        lock (_sync)
        {
            UnregisterVolumeLocked(coord);
            _gridCache.Remove(coord);
            _dirtyChunks.Remove(coord);
        }
    }

    private void RegisterVolumeLocked(OctreeChunkCoord coord, ChunkLightVolume vol)
    {
        _volumes[coord] = vol;
        var colKey = (coord.X, coord.Z);
        if (!_columnIndex.TryGetValue(colKey, out var ys))
        {
            ys = new List<int>(4);
            _columnIndex[colKey] = ys;
        }
        if (!ys.Contains(coord.Y))
            ys.Add(coord.Y);
    }

    private void UnregisterVolumeLocked(OctreeChunkCoord coord)
    {
        _volumes.Remove(coord);
        var colKey = (coord.X, coord.Z);
        if (_columnIndex.TryGetValue(colKey, out var ys))
        {
            ys.Remove(coord.Y);
            if (ys.Count == 0)
                _columnIndex.Remove(colKey);
        }
    }

    public void MarkChunkDirty(OctreeChunkCoord coord, bool includeNeighbors = true)
    {
        lock (_sync)
        {
            if (includeNeighbors)
                MarkChunkAndNeighborsDirtyLocked(coord, includeColumnBelow: false);
            else if (_getChunkWorld(coord) is not null)
                _dirtyChunks.Add(coord);
        }
    }

    public void SetStaticLight(Vector3 worldPos, int level)
    {
        int clamped = Math.Clamp(level, 0, 15);
        float cellSize = _chunkWorldSize / ChunkLightVolume.Resolution;
        if (cellSize <= 0f) return;

        int gx = (int)MathF.Floor(worldPos.X / cellSize);
        int gy = (int)MathF.Floor(worldPos.Y / cellSize);
        int gz = (int)MathF.Floor(worldPos.Z / cellSize);

        lock (_sync)
        {
            if (clamped <= 0)
            {
                if (_staticLights.Remove((gx, gy, gz)))
                {
                    var coord = CellToChunk(gx, gy, gz);
                    MarkChunkAndNeighborsDirtyLocked(coord, includeColumnBelow: false);
                }
                return;
            }

            if (_staticLights.TryGetValue((gx, gy, gz), out byte existing) && existing == clamped)
                return;

            _staticLights[(gx, gy, gz)] = (byte)clamped;
            var targetCoord = CellToChunk(gx, gy, gz);
            MarkChunkAndNeighborsDirtyLocked(targetCoord, includeColumnBelow: false);
        }
    }

    public void ClearStaticLight(Vector3 worldPos) => SetStaticLight(worldPos, 0);

    /// <summary>
    /// Samples dual-channel light and baked voxel AO for all vertices of a surface batch under a single lock.
    /// </summary>
    public unsafe (bool ColorsChanged, bool LightChanged) SampleBatchVertices(
        Vector3 chunkOrigin,
        float* positions,
        float* normals,
        int vertexCount,
        float* outTexCoords2,
        byte* outColors,
        byte uniformR,
        byte uniformG,
        byte uniformB,
        byte uniformA,
        byte[]? baseRgba)
    {
        if (vertexCount <= 0)
            return (false, false);

        // A single chunk's vertex resample is milliseconds of pure per-vertex math, and it runs on the
        // graphics thread inside the frame. Partition the vertex range across workers so the main
        // thread waits for the shortest slice, not the whole buffer; the GPU write-back stays on the
        // graphics thread. Volumes are read under _sync, which the workers never re-enter.
        int workers = vertexCount >= 2048
            ? Math.Clamp(Environment.ProcessorCount / 2, 2, 8)
            : 1;
        lock (_sync)
        {
            Func<OctreeChunkCoord, ChunkLightVolume?> lookup = coord => _volumes.TryGetValue(coord, out var v) && v.IsLit ? v : null;
            Func<int, int, int, bool> isOpaque = IsOpaqueCellUnlocked;
            float chunkSize = _chunkWorldSize;
            if (workers <= 1)
                return SampleVertexRange(0, vertexCount, chunkOrigin, positions, normals,
                    outTexCoords2, outColors, uniformR, uniformG, uniformB, uniformA, baseRgba, lookup, isOpaque, chunkSize);

            int colorsChanged = 0;
            int lightChanged = 0;
            int slice = (vertexCount + workers - 1) / workers;
            var positionsPtr = (IntPtr)positions;
            var normalsPtr = (IntPtr)normals;
            var texCoordsPtr = (IntPtr)outTexCoords2;
            var colorsPtr = (IntPtr)outColors;
            Parallel.For(0, workers, worker =>
            {
                int start = worker * slice;
                int end = Math.Min(vertexCount, start + slice);
                if (start >= end)
                    return;
                var (colors, light) = SampleVertexRange(start, end, chunkOrigin,
                    (float*)positionsPtr, (float*)normalsPtr, (float*)texCoordsPtr, (byte*)colorsPtr,
                    uniformR, uniformG, uniformB, uniformA, baseRgba, lookup, isOpaque, chunkSize);
                if (colors) colorsChanged = 1;
                if (light) lightChanged = 1;
            });
            return (colorsChanged != 0, lightChanged != 0);
        }
    }

    private static unsafe (bool ColorsChanged, bool LightChanged) SampleVertexRange(
        int start, int end, Vector3 chunkOrigin, float* positions, float* normals,
        float* outTexCoords2, byte* outColors, byte uniformR, byte uniformG, byte uniformB, byte uniformA,
        byte[]? baseRgba, Func<OctreeChunkCoord, ChunkLightVolume?> lookup, Func<int, int, int, bool> isOpaque,
        float chunkSize)
    {
        bool colorsChanged = false;
        bool lightChanged = false;
        for (int i = start; i < end; i++)
        {
            int v3 = i * 3;
            var worldPos = new Vector3(
                chunkOrigin.X + positions[v3],
                chunkOrigin.Y + positions[v3 + 1],
                chunkOrigin.Z + positions[v3 + 2]);
            var normal = new Vector3(normals[v3], normals[v3 + 1], normals[v3 + 2]);

            var sample = ChunkLightVolume.SampleSmooth(worldPos, normal, lookup, isOpaque, chunkSize);

            int t2 = i * 2;
            lightChanged |= outTexCoords2[t2] != sample.Sky01 || outTexCoords2[t2 + 1] != sample.Block01;
            outTexCoords2[t2] = sample.Sky01;
            outTexCoords2[t2 + 1] = sample.Block01;

            int c4 = i * 4;
            byte br = baseRgba is not null ? baseRgba[c4] : uniformR;
            byte bg = baseRgba is not null ? baseRgba[c4 + 1] : uniformG;
            byte bb = baseRgba is not null ? baseRgba[c4 + 2] : uniformB;
            byte ba = baseRgba is not null ? baseRgba[c4 + 3] : uniformA;

            byte r = (byte)Math.Clamp((int)MathF.Round(br * sample.Ao), 0, 255);
            byte g = (byte)Math.Clamp((int)MathF.Round(bg * sample.Ao), 0, 255);
            byte b = (byte)Math.Clamp((int)MathF.Round(bb * sample.Ao), 0, 255);
            colorsChanged |= outColors[c4] != r || outColors[c4 + 1] != g
                || outColors[c4 + 2] != b || outColors[c4 + 3] != ba;
            outColors[c4] = r;
            outColors[c4 + 1] = g;
            outColors[c4 + 2] = b;
            outColors[c4 + 3] = ba;
        }
        return (colorsChanged, lightChanged);
    }

    /// <summary>
    /// Diagnostic: describes the light state of the column under <paramref name="worldPos"/> so a
    /// black patch can be attributed to missing chunks, unlit volumes, opaque occluders or zero sky.
    /// </summary>
    public string Probe(Vector3 worldPos)
    {
        lock (_sync)
        {
            float cell = _chunkWorldSize / ChunkLightVolume.Resolution;
            if (cell <= 0f)
                return "probe -";
            int gx = (int)MathF.Floor(worldPos.X / cell);
            int gy = (int)MathF.Floor(worldPos.Y / cell);
            int gz = (int)MathF.Floor(worldPos.Z / cell);
            int cx = ChunkLightVolume.FloorDiv(gx, ChunkLightVolume.Resolution);
            int cz = ChunkLightVolume.FloorDiv(gz, ChunkLightVolume.Resolution);
            int? surfaceMax = _getSurfaceMaxChunkY?.Invoke((cx, cz));
            var sb = new System.Text.StringBuilder();
            sb.Append($"LightProbe col({cx},{cz}) surfMax {(surfaceMax?.ToString() ?? "?")} ys[");
            if (_columnIndex.TryGetValue((cx, cz), out var ys))
            {
                var sorted = new List<int>(ys);
                sorted.Sort();
                foreach (int y in sorted)
                {
                    var c = new OctreeChunkCoord(cx, y, cz);
                    bool world = _getChunkWorld(c) is not null;
                    bool lit = _volumes.TryGetValue(c, out var v) && v.IsLit;
                    bool dirty = _dirtyChunks.Contains(c);
                    sb.Append($"{y}{(world ? "w" : "-")}{(lit ? "L" : "u")}{(dirty ? "d" : "")} ");
                }
            }
            sb.Append("] cells");
            for (int dy = 2; dy >= -1; dy--)
            {
                int y = gy + dy;
                int ccy = ChunkLightVolume.FloorDiv(y, ChunkLightVolume.Resolution);
                var c = new OctreeChunkCoord(cx, ccy, cz);
                string val = "none";
                if (_volumes.TryGetValue(c, out var vol))
                {
                    int lx = gx - (cx * ChunkLightVolume.Resolution);
                    int ly = y - (ccy * ChunkLightVolume.Resolution);
                    int lz = gz - (cz * ChunkLightVolume.Resolution);
                    int raw = vol.GetRaw(ChunkLightVolume.Index(lx, ly, lz));
                    val = $"{(raw >> 4) & 15}{(vol.IsLit ? "" : "?")}";
                }
                sb.Append($" y{dy:+0;-0;0}:sky{val}{(IsOpaqueCellUnlocked(gx, y, gz) ? "#" : "")}");
            }
            int unlit = 0;
            foreach (var kv in _volumes)
                if (!kv.Value.IsLit) unlit++;
            sb.Append($" | volumes {_volumes.Count} unlit {unlit} dirty {_dirtyChunks.Count}");
            return sb.ToString();
        }
    }

    public bool IsOpaqueCell(int cellX, int cellY, int cellZ)
    {
        lock (_sync)
            return IsOpaqueCellUnlocked(cellX, cellY, cellZ);
    }

    private bool IsOpaqueCellUnlocked(int cellX, int cellY, int cellZ)
    {
        int cx = ChunkLightVolume.FloorDiv(cellX, ChunkLightVolume.Resolution);
        int cy = ChunkLightVolume.FloorDiv(cellY, ChunkLightVolume.Resolution);
        int cz = ChunkLightVolume.FloorDiv(cellZ, ChunkLightVolume.Resolution);
        var coord = new OctreeChunkCoord(cx, cy, cz);

        var grid = GetOrBuildGridLocked(coord);
        if (grid is null)
            return false;
        int lx = cellX - (cx * ChunkLightVolume.Resolution);
        int ly = cellY - (cy * ChunkLightVolume.Resolution);
        int lz = cellZ - (cz * ChunkLightVolume.Resolution);
        return grid.Opacity[ChunkLightVolume.Index(lx, ly, lz)] == 255;
    }

    public (float Sky01, float Block01) SampleLightAt(Vector3 worldPos)
    {
        float cellSize = _chunkWorldSize / ChunkLightVolume.Resolution;
        if (cellSize <= 0f)
            return (1f, 0f);

        int gx = (int)MathF.Floor(worldPos.X / cellSize);
        int gy = (int)MathF.Floor(worldPos.Y / cellSize);
        int gz = (int)MathF.Floor(worldPos.Z / cellSize);

        lock (_sync)
        {
            if (ChunkLightVolume.TrySampleCell(gx, gy, gz, coord => _volumes.TryGetValue(coord, out var v) && v.IsLit ? v : null, out int sky, out int block))
                return (sky / 15f, block / 15f);

            // If above the known surface (or no volume loaded at all), default to open sky
            int cx = ChunkLightVolume.FloorDiv(gx, ChunkLightVolume.Resolution);
            int cy = ChunkLightVolume.FloorDiv(gy, ChunkLightVolume.Resolution);
            int cz = ChunkLightVolume.FloorDiv(gz, ChunkLightVolume.Resolution);
            int? surfaceMaxY = _getSurfaceMaxChunkY?.Invoke((cx, cz));
            if (surfaceMaxY.HasValue && cy < surfaceMaxY.Value)
                return (0f, 0f);

            return (1f, 0f);
        }
    }

    /// <summary>
    /// Processes up to <paramref name="maxChunks"/> dirty chunks (optionally bounded by
    /// <paramref name="maxBudgetMs"/> after the first column group) and returns the coordinates
    /// of chunks whose light volume data changed (with their <see cref="ChunkLightVolume.Revision"/> bumped).
    /// </summary>
    public IReadOnlyList<OctreeChunkCoord> ProcessDirty(int maxChunks = 8, double maxBudgetMs = double.PositiveInfinity)
    {
        if (maxChunks <= 0)
        {
            LastProcessDirtyLockWaitMs = 0;
            LastProcessedChunkCount = 0;
            return Array.Empty<OctreeChunkCoord>();
        }

        long tWait = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (_sync)
        {
            LastProcessDirtyLockWaitMs = System.Diagnostics.Stopwatch.GetElapsedTime(tWait).TotalMilliseconds;
            if (_dirtyChunks.Count == 0)
            {
                LastProcessedChunkCount = 0;
                return Array.Empty<OctreeChunkCoord>();
            }

            long tStart = System.Diagnostics.Stopwatch.GetTimestamp();
            int processed = 0;

            try
            {
                _pruneScratch.Clear();
                _dirtyByColumnScratch.Clear();
                _dirtyColumnOrderScratch.Clear();

                foreach (var coord in _dirtyChunks)
                {
                    if (_getChunkWorld(coord) is null)
                    {
                        _pruneScratch.Add(coord);
                        continue;
                    }

                    var colKey = (coord.X, coord.Z);
                    if (!_dirtyByColumnScratch.TryGetValue(colKey, out var colList))
                    {
                        colList = _dirtyListPool.Count > 0 ? _dirtyListPool.Pop() : new List<OctreeChunkCoord>(4);
                        _dirtyByColumnScratch[colKey] = colList;
                        _dirtyColumnOrderScratch.Add(colKey);
                    }
                    colList.Add(coord);
                }

                for (int i = 0; i < _pruneScratch.Count; i++)
                    _dirtyChunks.Remove(_pruneScratch[i]);
                _pruneScratch.Clear();

                if (_dirtyColumnOrderScratch.Count == 0)
                {
                    LastProcessedChunkCount = 0;
                    return Array.Empty<OctreeChunkCoord>();
                }

                for (int colIdx = 0; colIdx < _dirtyColumnOrderScratch.Count && processed < maxChunks; colIdx++)
                {
                    if (processed > 0 && double.IsFinite(maxBudgetMs)
                        && System.Diagnostics.Stopwatch.GetElapsedTime(tStart).TotalMilliseconds >= maxBudgetMs)
                    {
                        break;
                    }

                    var colList = _dirtyByColumnScratch[_dirtyColumnOrderScratch[colIdx]];
                    _batchScratch.Clear();
                    int take = Math.Min(colList.Count, maxChunks - processed);
                    for (int j = 0; j < take; j++)
                    {
                        var coord = colList[j];
                        _batchScratch.Add(coord);
                        _dirtyChunks.Remove(coord);
                    }

                    if (_batchScratch.Count == 0)
                        continue;

                    foreach (var coord in _batchScratch)
                    {
                        if (!_volumes.TryGetValue(coord, out var vol))
                        {
                            vol = new ChunkLightVolume();
                            RegisterVolumeLocked(coord, vol);
                        }
                        EnsureSnapshotLocked(coord, vol, _snapshotsScratch, _touchedScratch);

                        var grid = GetOrBuildGridLocked(coord);
                        if (grid is not null)
                            _gridsScratch[coord] = grid;
                    }

                    // 1. SkyLight: column pass for each distinct (X, Z) in batch, followed by frontier BFS
                    PropagateSkyLightLocked(_batchScratch, _gridsScratch, _snapshotsScratch, _touchedScratch);

                    // 2. BlockLight: clear batch blocklight & 6-neighbor BFS from emitters + static lights
                    PropagateBlockLightLocked(_batchScratch, _gridsScratch, _snapshotsScratch, _touchedScratch);

                    processed += _batchScratch.Count;
                }

                LastProcessedChunkCount = processed;

                // 3. Diff snapshots and bump revisions for chunks whose light bytes changed
                var changed = new List<OctreeChunkCoord>();
                foreach (var coord in _touchedScratch)
                {
                    if (_volumes.TryGetValue(coord, out var vol) &&
                        _snapshotsScratch.TryGetValue(coord, out var prev) &&
                        (!vol.IsLit || !vol.SequenceEquals(prev.AsSpan(0, ChunkLightVolume.CellCount))))
                    {
                        vol.IsLit = true;
                        vol.Revision++;
                        changed.Add(coord);
                    }
                }

                return changed;
            }
            finally
            {
                foreach (var arr in _snapshotsScratch.Values)
                    ArrayPool<byte>.Shared.Return(arr);
                _snapshotsScratch.Clear();
                _touchedScratch.Clear();
                _gridsScratch.Clear();
                _batchScratch.Clear();
                _pruneScratch.Clear();

                foreach (var list in _dirtyByColumnScratch.Values)
                {
                    list.Clear();
                    _dirtyListPool.Push(list);
                }
                _dirtyByColumnScratch.Clear();
                _dirtyColumnOrderScratch.Clear();
            }
        }
    }

    private void PropagateSkyLightLocked(
        HashSet<OctreeChunkCoord> batch,
        Dictionary<OctreeChunkCoord, CachedGrid> grids,
        Dictionary<OctreeChunkCoord, byte[]> snapshots,
        HashSet<OctreeChunkCoord> touched)
    {
        _columnsScratch.Clear();
        foreach (var c in batch)
            _columnsScratch.Add((c.X, c.Z));

        _columnTouchedScratch.Clear();
        _columnTouchedSetScratch.Clear();
        var skyQueue = _skyQueueScratch;
        skyQueue.Clear();

        foreach (var col in _columnsScratch)
        {
            // Gather all loaded chunks in this column sorted top-to-bottom
            _colChunksScratch.Clear();
            if (_columnIndex.TryGetValue(col, out var indexedYs))
            {
                for (int i = 0; i < indexedYs.Count; i++)
                {
                    int cy = indexedYs[i];
                    if (_getChunkWorld(new OctreeChunkCoord(col.X, cy, col.Z)) is not null)
                        _colChunksScratch.Add(cy);
                }
            }
            foreach (var coord in batch)
            {
                if (coord.X == col.X && coord.Z == col.Z && !_colChunksScratch.Contains(coord.Y))
                    _colChunksScratch.Add(coord.Y);
            }
            if (_colChunksScratch.Count == 0)
                continue;

            _colChunksScratch.Sort(static (a, b) => b.CompareTo(a));
            int topChunkY = _colChunksScratch[0];
            // Sky above the highest loaded chunk is open unless that chunk is deep underground.
            // The chunk(s) directly under the surface band may be all-air chunks that are not
            // retained (or still streaming); treating them as solid ground left permanently black
            // patches. A real chunk arriving above dirties the column and shadows what is below.
            int? surfaceMaxY = _getSurfaceMaxChunkY?.Invoke(col);
            bool topExposedToSky = !surfaceMaxY.HasValue || topChunkY >= surfaceMaxY.Value - 1;

            for (int ci = 0; ci < _colChunksScratch.Count; ci++)
            {
                var c = new OctreeChunkCoord(col.X, _colChunksScratch[ci], col.Z);
                if (_columnTouchedSetScratch.Add(c))
                    _columnTouchedScratch.Add(c);
            }

            for (int z = 0; z < ChunkLightVolume.Resolution; z++)
            {
                for (int x = 0; x < ChunkLightVolume.Resolution; x++)
                {
                    int sky = topExposedToSky ? 15 : 0;
                    int prevChunkY = topChunkY;

                    for (int ci = 0; ci < _colChunksScratch.Count; ci++)
                    {
                        int cy = _colChunksScratch[ci];
                        if (ci > 0 && prevChunkY - cy > 1
                            && surfaceMaxY.HasValue && cy < surfaceMaxY.Value - 1)
                            sky = 0; // unloaded gap above a deep chunk
                        prevChunkY = cy;

                        var coord = new OctreeChunkCoord(col.X, cy, col.Z);
                        var grid = GetGridCachedOrLookupLocked(coord, grids);
                        if (grid is null || !_volumes.TryGetValue(coord, out var vol))
                            continue;

                        // Snapshot neighbor chunks touched by column propagation
                        EnsureSnapshotLocked(coord, vol, snapshots, touched);

                        for (int y = ChunkLightVolume.Resolution - 1; y >= 0; y--)
                        {
                            int idx = ChunkLightVolume.Index(x, y, z);
                            byte atten = grid.Opacity[idx];
                            if (atten == 255)
                            {
                                sky = 0;
                            }
                            else if (atten > 0)
                            {
                                sky = Math.Max(0, sky - atten);
                            }

                            vol.SetSky(idx, sky);
                        }
                    }
                }
            }
        }

        // Frontier-only BFS seeding: only enqueue lit cells that can actually brighten a neighbor.
        for (int i = 0; i < _columnTouchedScratch.Count; i++)
        {
            var coord = _columnTouchedScratch[i];
            if (!_volumes.TryGetValue(coord, out var vol))
                continue;
            var grid = GetGridCachedOrLookupLocked(coord, grids);
            if (grid is null)
                continue;

            _volumes.TryGetValue(new OctreeChunkCoord(coord.X + 1, coord.Y, coord.Z), out var volPX);
            var gridPX = volPX is not null ? GetGridCachedOrLookupLocked(new OctreeChunkCoord(coord.X + 1, coord.Y, coord.Z), grids) : null;
            _volumes.TryGetValue(new OctreeChunkCoord(coord.X - 1, coord.Y, coord.Z), out var volNX);
            var gridNX = volNX is not null ? GetGridCachedOrLookupLocked(new OctreeChunkCoord(coord.X - 1, coord.Y, coord.Z), grids) : null;
            _volumes.TryGetValue(new OctreeChunkCoord(coord.X, coord.Y + 1, coord.Z), out var volPY);
            var gridPY = volPY is not null ? GetGridCachedOrLookupLocked(new OctreeChunkCoord(coord.X, coord.Y + 1, coord.Z), grids) : null;
            _volumes.TryGetValue(new OctreeChunkCoord(coord.X, coord.Y - 1, coord.Z), out var volNY);
            var gridNY = volNY is not null ? GetGridCachedOrLookupLocked(new OctreeChunkCoord(coord.X, coord.Y - 1, coord.Z), grids) : null;
            _volumes.TryGetValue(new OctreeChunkCoord(coord.X, coord.Y, coord.Z + 1), out var volPZ);
            var gridPZ = volPZ is not null ? GetGridCachedOrLookupLocked(new OctreeChunkCoord(coord.X, coord.Y, coord.Z + 1), grids) : null;
            _volumes.TryGetValue(new OctreeChunkCoord(coord.X, coord.Y, coord.Z - 1), out var volNZ);
            var gridNZ = volNZ is not null ? GetGridCachedOrLookupLocked(new OctreeChunkCoord(coord.X, coord.Y, coord.Z - 1), grids) : null;

            for (int y = 0; y < ChunkLightVolume.Resolution; y++)
            {
                for (int z = 0; z < ChunkLightVolume.Resolution; z++)
                {
                    for (int x = 0; x < ChunkLightVolume.Resolution; x++)
                    {
                        int idx = ChunkLightVolume.Index(x, y, z);
                        int sky = vol.GetSky(idx);
                        if (sky <= 1)
                            continue;

                        bool push =
                            (x < 15
                                ? CanBrightenSky(vol, grid, idx + 1, sky)
                                : volPX is not null && gridPX is not null && CanBrightenSky(volPX, gridPX, ChunkLightVolume.Index(0, y, z), sky))
                            || (x > 0
                                ? CanBrightenSky(vol, grid, idx - 1, sky)
                                : volNX is not null && gridNX is not null && CanBrightenSky(volNX, gridNX, ChunkLightVolume.Index(15, y, z), sky))
                            || (z < 15
                                ? CanBrightenSky(vol, grid, idx + 16, sky)
                                : volPZ is not null && gridPZ is not null && CanBrightenSky(volPZ, gridPZ, ChunkLightVolume.Index(x, y, 0), sky))
                            || (z > 0
                                ? CanBrightenSky(vol, grid, idx - 16, sky)
                                : volNZ is not null && gridNZ is not null && CanBrightenSky(volNZ, gridNZ, ChunkLightVolume.Index(x, y, 15), sky))
                            || (y < 15
                                ? CanBrightenSky(vol, grid, idx + 256, sky)
                                : volPY is not null && gridPY is not null && CanBrightenSky(volPY, gridPY, ChunkLightVolume.Index(x, 0, z), sky))
                            || (y > 0
                                ? CanBrightenSky(vol, grid, idx - 256, sky)
                                : volNY is not null && gridNY is not null && CanBrightenSky(volNY, gridNY, ChunkLightVolume.Index(x, 15, z), sky));

                        if (push)
                            skyQueue.Enqueue((coord, idx));
                    }
                }
            }
        }

        // Seed horizontal & upward sky light from loaded adjacent border faces into batch
        foreach (var coord in batch)
        {
            if (!_volumes.TryGetValue(coord, out var targetVol))
                continue;
            var targetGrid = GetGridCachedOrLookupLocked(coord, grids);
            if (targetGrid is null)
                continue;

            for (int n = 0; n < FaceNeighbors.Length; n++)
            {
                var (dx, dy, dz) = FaceNeighbors[n];
                var nCoord = new OctreeChunkCoord(coord.X + dx, coord.Y + dy, coord.Z + dz);
                if (batch.Contains(nCoord))
                    continue;
                if (!_volumes.TryGetValue(nCoord, out var nVol))
                    continue;
                if (GetGridCachedOrLookupLocked(nCoord, grids) is null)
                    continue;

                SeedBorderCells(nCoord, nVol, targetVol, targetGrid, -dx, -dy, -dz, isSky: true, skyQueue);
            }
        }

        // 6-neighbor BFS for SkyLight
        while (skyQueue.Count > 0)
        {
            var (coord, idx) = skyQueue.Dequeue();
            if (!_volumes.TryGetValue(coord, out var vol))
                continue;

            int srcSky = vol.GetSky(idx);
            if (srcSky <= 1)
                continue;

            var srcGrid = GetGridCachedOrLookupLocked(coord, grids);
            if (srcGrid is null)
                continue;

            int lx = idx & 0xF;
            int lz = (idx >> 4) & 0xF;
            int ly = (idx >> 8) & 0xF;

            for (int n = 0; n < FaceNeighbors.Length; n++)
            {
                var (dx, dy, dz) = FaceNeighbors[n];
                int nx = lx + dx;
                int ny = ly + dy;
                int nz = lz + dz;

                OctreeChunkCoord targetCoord;
                ChunkLightVolume? targetVol;
                CachedGrid? targetGrid;
                if ((uint)nx < ChunkLightVolume.Resolution &&
                    (uint)ny < ChunkLightVolume.Resolution &&
                    (uint)nz < ChunkLightVolume.Resolution)
                {
                    targetCoord = coord;
                    targetVol = vol;
                    targetGrid = srcGrid;
                }
                else
                {
                    int cxOff = nx < 0 ? -1 : (nx >= ChunkLightVolume.Resolution ? 1 : 0);
                    int cyOff = ny < 0 ? -1 : (ny >= ChunkLightVolume.Resolution ? 1 : 0);
                    int czOff = nz < 0 ? -1 : (nz >= ChunkLightVolume.Resolution ? 1 : 0);
                    targetCoord = new OctreeChunkCoord(coord.X + cxOff, coord.Y + cyOff, coord.Z + czOff);
                    nx &= 0xF;
                    ny &= 0xF;
                    nz &= 0xF;
                    if (!_volumes.TryGetValue(targetCoord, out targetVol))
                        continue;
                    targetGrid = GetGridCachedOrLookupLocked(targetCoord, grids);
                    if (targetGrid is null)
                        continue;
                }

                int nIdx = ChunkLightVolume.Index(nx, ny, nz);
                byte atten = targetGrid.Opacity[nIdx];
                if (atten == 255)
                    continue;

                int step = Math.Max(1, (int)atten);
                int nextSky = srcSky - step;
                if (nextSky > targetVol.GetSky(nIdx))
                {
                    EnsureSnapshotLocked(targetCoord, targetVol, snapshots, touched);
                    targetVol.SetSky(nIdx, nextSky);
                    if (nextSky > 1)
                        skyQueue.Enqueue((targetCoord, nIdx));
                }
            }
        }

        _columnsScratch.Clear();
        _colChunksScratch.Clear();
        _columnTouchedScratch.Clear();
        _columnTouchedSetScratch.Clear();
        skyQueue.Clear();
    }

    private static bool CanBrightenSky(ChunkLightVolume neighborVol, CachedGrid neighborGrid, int nIdx, int srcSky)
    {
        byte atten = neighborGrid.Opacity[nIdx];
        if (atten == 255)
            return false;
        int step = atten > 1 ? atten : 1;
        return srcSky - step > neighborVol.GetSky(nIdx);
    }

    private void PropagateBlockLightLocked(
        HashSet<OctreeChunkCoord> batch,
        Dictionary<OctreeChunkCoord, CachedGrid> grids,
        Dictionary<OctreeChunkCoord, byte[]> snapshots,
        HashSet<OctreeChunkCoord> touched)
    {
        var blockQueue = _blockQueueScratch;
        blockQueue.Clear();

        foreach (var coord in batch)
        {
            if (!_volumes.TryGetValue(coord, out var vol))
                continue;
            var grid = GetGridCachedOrLookupLocked(coord, grids);
            if (grid is null)
                continue;

            vol.ClearBlockChannel();

            for (int i = 0; i < ChunkLightVolume.CellCount; i++)
            {
                byte em = grid.Emission[i];
                if (em > 0)
                {
                    vol.SetBlock(i, em);
                    if (em > 1)
                        blockQueue.Enqueue((coord, i));
                }
            }
        }

        // Apply static lights that fall inside batch chunks
        if (_staticLights.Count > 0)
        {
            foreach (var kv in _staticLights)
            {
                var (gx, gy, gz) = kv.Key;
                var coord = CellToChunk(gx, gy, gz);
                if (!batch.Contains(coord) || !_volumes.TryGetValue(coord, out var vol))
                    continue;

                int lx = gx - (coord.X * ChunkLightVolume.Resolution);
                int ly = gy - (coord.Y * ChunkLightVolume.Resolution);
                int lz = gz - (coord.Z * ChunkLightVolume.Resolution);
                int idx = ChunkLightVolume.Index(lx, ly, lz);
                int level = Math.Max(vol.GetBlock(idx), kv.Value);
                vol.SetBlock(idx, level);
                if (level > 1)
                    blockQueue.Enqueue((coord, idx));
            }
        }

        // Seed border cells from adjacent non-batch chunks
        foreach (var coord in batch)
        {
            if (!_volumes.TryGetValue(coord, out var targetVol))
                continue;
            var targetGrid = GetGridCachedOrLookupLocked(coord, grids);
            if (targetGrid is null)
                continue;

            for (int n = 0; n < FaceNeighbors.Length; n++)
            {
                var (dx, dy, dz) = FaceNeighbors[n];
                var nCoord = new OctreeChunkCoord(coord.X + dx, coord.Y + dy, coord.Z + dz);
                if (batch.Contains(nCoord))
                    continue;
                if (!_volumes.TryGetValue(nCoord, out var nVol))
                    continue;
                if (GetGridCachedOrLookupLocked(nCoord, grids) is null)
                    continue;

                SeedBorderCells(nCoord, nVol, targetVol, targetGrid, -dx, -dy, -dz, isSky: false, blockQueue);
            }
        }

        // 6-neighbor BFS for BlockLight
        while (blockQueue.Count > 0)
        {
            var (coord, idx) = blockQueue.Dequeue();
            if (!_volumes.TryGetValue(coord, out var vol))
                continue;

            int srcBlock = vol.GetBlock(idx);
            if (srcBlock <= 1)
                continue;

            var srcGrid = GetGridCachedOrLookupLocked(coord, grids);
            if (srcGrid is null)
                continue;

            int lx = idx & 0xF;
            int lz = (idx >> 4) & 0xF;
            int ly = (idx >> 8) & 0xF;

            for (int n = 0; n < FaceNeighbors.Length; n++)
            {
                var (dx, dy, dz) = FaceNeighbors[n];
                int nx = lx + dx;
                int ny = ly + dy;
                int nz = lz + dz;

                OctreeChunkCoord targetCoord;
                ChunkLightVolume? targetVol;
                CachedGrid? targetGrid;
                if ((uint)nx < ChunkLightVolume.Resolution &&
                    (uint)ny < ChunkLightVolume.Resolution &&
                    (uint)nz < ChunkLightVolume.Resolution)
                {
                    targetCoord = coord;
                    targetVol = vol;
                    targetGrid = srcGrid;
                }
                else
                {
                    int cxOff = nx < 0 ? -1 : (nx >= ChunkLightVolume.Resolution ? 1 : 0);
                    int cyOff = ny < 0 ? -1 : (ny >= ChunkLightVolume.Resolution ? 1 : 0);
                    int czOff = nz < 0 ? -1 : (nz >= ChunkLightVolume.Resolution ? 1 : 0);
                    targetCoord = new OctreeChunkCoord(coord.X + cxOff, coord.Y + cyOff, coord.Z + czOff);
                    nx &= 0xF;
                    ny &= 0xF;
                    nz &= 0xF;
                    if (!_volumes.TryGetValue(targetCoord, out targetVol))
                        continue;
                    targetGrid = GetGridCachedOrLookupLocked(targetCoord, grids);
                    if (targetGrid is null)
                        continue;
                }

                int nIdx = ChunkLightVolume.Index(nx, ny, nz);
                byte atten = targetGrid.Opacity[nIdx];
                if (atten == 255)
                    continue;

                int step = Math.Max(1, (int)atten);
                int nextBlock = srcBlock - step;
                if (nextBlock > targetVol.GetBlock(nIdx))
                {
                    EnsureSnapshotLocked(targetCoord, targetVol, snapshots, touched);
                    targetVol.SetBlock(nIdx, nextBlock);
                    if (nextBlock > 1)
                        blockQueue.Enqueue((targetCoord, nIdx));
                }
            }
        }

        blockQueue.Clear();
    }

    private static void SeedBorderCells(
        OctreeChunkCoord nCoord,
        ChunkLightVolume nVol,
        ChunkLightVolume targetVol,
        CachedGrid targetGrid,
        int inwardDx,
        int inwardDy,
        int inwardDz,
        bool isSky,
        Queue<(OctreeChunkCoord Coord, int Index)> queue)
    {
        int xStart = inwardDx == 1 ? 15 : 0;
        int xEnd = inwardDx == -1 ? 0 : 15;
        int yStart = inwardDy == 1 ? 15 : 0;
        int yEnd = inwardDy == -1 ? 0 : 15;
        int zStart = inwardDz == 1 ? 15 : 0;
        int zEnd = inwardDz == -1 ? 0 : 15;

        for (int y = yStart; y <= yEnd; y++)
        {
            int ty = inwardDy != 0 ? (y + inwardDy) & 0xF : y;
            for (int z = zStart; z <= zEnd; z++)
            {
                int tz = inwardDz != 0 ? (z + inwardDz) & 0xF : z;
                for (int x = xStart; x <= xEnd; x++)
                {
                    int idx = ChunkLightVolume.Index(x, y, z);
                    int val = isSky ? nVol.GetSky(idx) : nVol.GetBlock(idx);
                    if (val <= 1)
                        continue;

                    int tx = inwardDx != 0 ? (x + inwardDx) & 0xF : x;
                    int tIdx = ChunkLightVolume.Index(tx, ty, tz);
                    byte atten = targetGrid.Opacity[tIdx];
                    if (atten == 255)
                        continue;
                    int step = atten > 1 ? atten : 1;
                    int targetVal = isSky ? targetVol.GetSky(tIdx) : targetVol.GetBlock(tIdx);
                    if (val - step > targetVal)
                        queue.Enqueue((nCoord, idx));
                }
            }
        }
    }

    private static void EnsureSnapshotLocked(
        OctreeChunkCoord coord,
        ChunkLightVolume vol,
        Dictionary<OctreeChunkCoord, byte[]> snapshots,
        HashSet<OctreeChunkCoord> touched)
    {
        if (!snapshots.ContainsKey(coord))
        {
            var prev = ArrayPool<byte>.Shared.Rent(ChunkLightVolume.CellCount);
            vol.CopyTo(prev.AsSpan(0, ChunkLightVolume.CellCount));
            snapshots[coord] = prev;
            touched.Add(coord);
        }
    }

    private CachedGrid? GetGridCachedOrLookupLocked(OctreeChunkCoord coord, Dictionary<OctreeChunkCoord, CachedGrid> grids)
    {
        if (grids.TryGetValue(coord, out var existing))
            return existing;
        var built = GetOrBuildGridLocked(coord);
        if (built is not null)
            grids[coord] = built;
        return built;
    }

    private CachedGrid? GetOrBuildGridLocked(OctreeChunkCoord coord)
    {
        var world = _getChunkWorld(coord);
        if (world is null)
            return null;

        long rev = _getChunkRevision(coord);
        if (_gridCache.TryGetValue(coord, out var cached) && cached.Revision == rev)
            return cached;

        var grid = new CachedGrid { Revision = rev };
        RasterizeOctree(world.Root, 0, 0, 0, ChunkLightVolume.Resolution, grid.Opacity, grid.Emission);
        _gridCache[coord] = grid;
        return grid;
    }

    private void RasterizeOctree(
        EditableOctreeNode node,
        int x0,
        int y0,
        int z0,
        int size,
        byte[] opacityGrid,
        byte[] emissionGrid)
    {
        if (!node.IsInternal)
        {
            if (node.LeafState == OctreeCellState.Empty)
                return;

            byte atten;
            int emission = _content?.ResolveLightEmission(node.BlockId) ?? 0;
            var opacity = _content?.ResolveOpacity(node.BlockId) ?? VoxelOpacity.Opaque;

            // A deformed leaf is a surface-crossing cell: the terrain passes through it, so the
            // cell (and every cell of a large quantized leaf) is partly open air. Attenuating sky
            // per cell made thick leaves on flat ground swallow 2 levels per metre and left the
            // open air above the surface nearly black. Solid ground beneath is still 255.
            if (opacity == VoxelOpacity.Opaque)
                atten = node.HasAnyGeometryDeformation ? (byte)0 : (byte)255;
            else if (opacity == VoxelOpacity.Cutout)
                atten = 1;
            else
                atten = 2;

            byte em = (byte)Math.Clamp(emission, 0, 15);
            for (int y = y0; y < y0 + size; y++)
            {
                for (int z = z0; z < z0 + size; z++)
                {
                    int rowBase = ChunkLightVolume.Index(x0, y, z);
                    for (int dx = 0; dx < size; dx++)
                    {
                        opacityGrid[rowBase + dx] = atten;
                        emissionGrid[rowBase + dx] = em;
                    }
                }
            }
            return;
        }

        if (size <= 1)
        {
            // Sub-voxel subdivision beyond depth 4: treat as partial unless all 8 children are full opaque
            SummarizeSubVoxel(node, out byte atten, out byte em);
            int idx = ChunkLightVolume.Index(x0, y0, z0);
            opacityGrid[idx] = atten;
            emissionGrid[idx] = em;
            return;
        }

        int half = size >> 1;
        for (int i = 0; i < 8; i++)
        {
            var child = node.GetChildOrThrow((byte)i);
            int cx = x0 + ((i & 1) != 0 ? half : 0);
            int cy = y0 + ((i & 2) != 0 ? half : 0);
            int cz = z0 + ((i & 4) != 0 ? half : 0);
            RasterizeOctree(child, cx, cy, cz, half, opacityGrid, emissionGrid);
        }
    }

    private void SummarizeSubVoxel(EditableOctreeNode node, out byte atten, out byte emission)
    {
        bool anyOpen = false;
        byte maxEm = 0;

        void Walk(EditableOctreeNode n)
        {
            if (!n.IsInternal)
            {
                if (n.LeafState == OctreeCellState.Empty)
                {
                    anyOpen = true;
                    return;
                }
                var op = _content?.ResolveOpacity(n.BlockId) ?? VoxelOpacity.Opaque;
                if (op != VoxelOpacity.Opaque || n.HasAnyGeometryDeformation)
                    anyOpen = true;
                byte em = (byte)Math.Clamp(_content?.ResolveLightEmission(n.BlockId) ?? 0, 0, 15);
                if (em > maxEm) maxEm = em;
                return;
            }
            for (int i = 0; i < 8; i++)
                Walk(n.GetChildOrThrow((byte)i));
        }

        Walk(node);
        atten = anyOpen ? (byte)1 : (byte)255;
        emission = maxEm;
    }

    private void MarkChunkAndNeighborsDirtyLocked(OctreeChunkCoord coord, bool includeColumnBelow)
    {
        if (_getChunkWorld(coord) is not null)
            _dirtyChunks.Add(coord);

        for (int i = 0; i < FaceNeighbors.Length; i++)
        {
            var (dx, dy, dz) = FaceNeighbors[i];
            var nCoord = new OctreeChunkCoord(coord.X + dx, coord.Y + dy, coord.Z + dz);
            if (_getChunkWorld(nCoord) is not null)
                _dirtyChunks.Add(nCoord);
        }

        if (includeColumnBelow && _columnIndex.TryGetValue((coord.X, coord.Z), out var columnYs))
        {
            for (int i = 0; i < columnYs.Count; i++)
            {
                int cy = columnYs[i];
                if (cy < coord.Y)
                    _dirtyChunks.Add(new OctreeChunkCoord(coord.X, cy, coord.Z));
            }
        }
    }

    private static OctreeChunkCoord CellToChunk(int gx, int gy, int gz) => new(
        ChunkLightVolume.FloorDiv(gx, ChunkLightVolume.Resolution),
        ChunkLightVolume.FloorDiv(gy, ChunkLightVolume.Resolution),
        ChunkLightVolume.FloorDiv(gz, ChunkLightVolume.Resolution));
}
