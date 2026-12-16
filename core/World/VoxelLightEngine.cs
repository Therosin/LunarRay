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

using System.Numerics;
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
    private readonly Dictionary<OctreeChunkCoord, CachedGrid> _gridCache = new();
    private readonly HashSet<OctreeChunkCoord> _dirtyChunks = new();
    private readonly Dictionary<(int X, int Y, int Z), byte> _staticLights = new();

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

    public void Clear()
    {
        lock (_sync)
        {
            _volumes.Clear();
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

    public void OnChunkLoaded(OctreeChunkCoord coord)
    {
        lock (_sync)
        {
            if (!_volumes.ContainsKey(coord))
                _volumes[coord] = new ChunkLightVolume();
            MarkChunkAndNeighborsDirtyLocked(coord, includeColumnBelow: true);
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
            _volumes.Remove(coord);
            _gridCache.Remove(coord);
            _dirtyChunks.Remove(coord);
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
    public unsafe void SampleBatchVertices(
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
            return;

        lock (_sync)
        {
            Func<OctreeChunkCoord, ChunkLightVolume?> lookup = coord => _volumes.TryGetValue(coord, out var v) ? v : null;
            Func<int, int, int, bool> isOpaque = IsOpaqueCellUnlocked;
            float chunkSize = _chunkWorldSize;

            for (int i = 0; i < vertexCount; i++)
            {
                int v3 = i * 3;
                var worldPos = new Vector3(
                    chunkOrigin.X + positions[v3],
                    chunkOrigin.Y + positions[v3 + 1],
                    chunkOrigin.Z + positions[v3 + 2]);
                var normal = new Vector3(normals[v3], normals[v3 + 1], normals[v3 + 2]);

                var sample = ChunkLightVolume.SampleSmooth(worldPos, normal, lookup, isOpaque, chunkSize);

                int t2 = i * 2;
                outTexCoords2[t2] = sample.Sky01;
                outTexCoords2[t2 + 1] = sample.Block01;

                int c4 = i * 4;
                byte br = baseRgba is not null ? baseRgba[c4] : uniformR;
                byte bg = baseRgba is not null ? baseRgba[c4 + 1] : uniformG;
                byte bb = baseRgba is not null ? baseRgba[c4 + 2] : uniformB;
                byte ba = baseRgba is not null ? baseRgba[c4 + 3] : uniformA;

                outColors[c4] = (byte)Math.Clamp((int)MathF.Round(br * sample.Ao), 0, 255);
                outColors[c4 + 1] = (byte)Math.Clamp((int)MathF.Round(bg * sample.Ao), 0, 255);
                outColors[c4 + 2] = (byte)Math.Clamp((int)MathF.Round(bb * sample.Ao), 0, 255);
                outColors[c4 + 3] = ba;
            }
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
            if (ChunkLightVolume.TrySampleCell(gx, gy, gz, coord => _volumes.TryGetValue(coord, out var v) ? v : null, out int sky, out int block))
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
    /// Processes up to <paramref name="maxChunks"/> dirty chunks and returns the coordinates
    /// of chunks whose light volume data changed (with their <see cref="ChunkLightVolume.Revision"/> bumped).
    /// </summary>
    public IReadOnlyList<OctreeChunkCoord> ProcessDirty(int maxChunks = 8)
    {
        if (maxChunks <= 0)
            return Array.Empty<OctreeChunkCoord>();

        lock (_sync)
        {
            if (_dirtyChunks.Count == 0)
                return Array.Empty<OctreeChunkCoord>();

            var batch = new HashSet<OctreeChunkCoord>();
            foreach (var coord in _dirtyChunks)
            {
                if (_getChunkWorld(coord) is null)
                    continue;
                batch.Add(coord);
                if (batch.Count >= maxChunks)
                    break;
            }

            foreach (var coord in _dirtyChunks.ToArray())
            {
                if (_getChunkWorld(coord) is null)
                    _dirtyChunks.Remove(coord);
            }

            if (batch.Count == 0)
                return Array.Empty<OctreeChunkCoord>();

            foreach (var coord in batch)
                _dirtyChunks.Remove(coord);

            // Ensure every chunk in batch has a volume and cached occupancy/emission grid
            var grids = new Dictionary<OctreeChunkCoord, CachedGrid>(batch.Count);
            var snapshots = new Dictionary<OctreeChunkCoord, byte[]>(batch.Count);
            foreach (var coord in batch)
            {
                if (!_volumes.TryGetValue(coord, out var vol))
                {
                    vol = new ChunkLightVolume();
                    _volumes[coord] = vol;
                }
                var prev = new byte[ChunkLightVolume.CellCount];
                vol.CopyTo(prev);
                snapshots[coord] = prev;

                var grid = GetOrBuildGridLocked(coord);
                if (grid is not null)
                    grids[coord] = grid;
            }

            var touched = new HashSet<OctreeChunkCoord>(batch);

            // 1. SkyLight: column pass for each distinct (X, Z) in batch, followed by 6-neighbor BFS
            PropagateSkyLightLocked(batch, grids, snapshots, touched);

            // 2. BlockLight: clear batch blocklight & 6-neighbor BFS from emitters + static lights
            PropagateBlockLightLocked(batch, grids, snapshots, touched);

            // 3. Diff snapshots and bump revisions for chunks whose light bytes changed
            var changed = new List<OctreeChunkCoord>();
            foreach (var coord in touched)
            {
                if (_volumes.TryGetValue(coord, out var vol) &&
                    snapshots.TryGetValue(coord, out var prev) &&
                    (!vol.IsLit || !vol.SequenceEquals(prev)))
                {
                    vol.IsLit = true;
                    vol.Revision++;
                    changed.Add(coord);
                }
            }

            return changed;
        }
    }

    private void PropagateSkyLightLocked(
        HashSet<OctreeChunkCoord> batch,
        Dictionary<OctreeChunkCoord, CachedGrid> grids,
        Dictionary<OctreeChunkCoord, byte[]> snapshots,
        HashSet<OctreeChunkCoord> touched)
    {
        var columns = new HashSet<(int X, int Z)>();
        foreach (var c in batch)
            columns.Add((c.X, c.Z));

        var skyQueue = new Queue<(OctreeChunkCoord Coord, int Index)>();

        foreach (var col in columns)
        {
            // Gather all loaded chunks in this column sorted top-to-bottom
            var colChunks = new List<int>();
            foreach (var coord in _volumes.Keys)
            {
                if (coord.X == col.X && coord.Z == col.Z && _getChunkWorld(coord) is not null)
                    colChunks.Add(coord.Y);
            }
            foreach (var coord in batch)
            {
                if (coord.X == col.X && coord.Z == col.Z && !colChunks.Contains(coord.Y))
                    colChunks.Add(coord.Y);
            }
            if (colChunks.Count == 0)
                continue;

            colChunks.Sort(static (a, b) => b.CompareTo(a));
            int topChunkY = colChunks[0];
            int? surfaceMaxY = _getSurfaceMaxChunkY?.Invoke(col);
            bool topExposedToSky = !surfaceMaxY.HasValue || topChunkY >= surfaceMaxY.Value;

            for (int z = 0; z < ChunkLightVolume.Resolution; z++)
            {
                for (int x = 0; x < ChunkLightVolume.Resolution; x++)
                {
                    int sky = topExposedToSky ? 15 : 0;
                    int prevChunkY = topChunkY;

                    for (int ci = 0; ci < colChunks.Count; ci++)
                    {
                        int cy = colChunks[ci];
                        if (ci > 0 && prevChunkY - cy > 1)
                        {
                            // Unloaded gap above: only keep sky=15 if still above surface
                            if (surfaceMaxY.HasValue && cy < surfaceMaxY.Value)
                                sky = 0;
                        }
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
                            if (sky > 1)
                                skyQueue.Enqueue((coord, idx));
                        }
                    }
                }
            }
        }

        // Seed horizontal & upward sky light from loaded adjacent border faces into batch
        foreach (var coord in batch)
        {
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

                SeedBorderCells(nCoord, nVol, -dx, -dy, -dz, isSky: true, skyQueue);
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

            int lx = idx & 0xF;
            int lz = (idx >> 4) & 0xF;
            int ly = (idx >> 8) & 0xF;

            for (int n = 0; n < FaceNeighbors.Length; n++)
            {
                var (dx, dy, dz) = FaceNeighbors[n];
                int nx = lx + dx;
                int ny = ly + dy;
                int nz = lz + dz;

                OctreeChunkCoord targetCoord = coord;
                if ((uint)nx >= ChunkLightVolume.Resolution ||
                    (uint)ny >= ChunkLightVolume.Resolution ||
                    (uint)nz >= ChunkLightVolume.Resolution)
                {
                    int cxOff = nx < 0 ? -1 : (nx >= ChunkLightVolume.Resolution ? 1 : 0);
                    int cyOff = ny < 0 ? -1 : (ny >= ChunkLightVolume.Resolution ? 1 : 0);
                    int czOff = nz < 0 ? -1 : (nz >= ChunkLightVolume.Resolution ? 1 : 0);
                    targetCoord = new OctreeChunkCoord(coord.X + cxOff, coord.Y + cyOff, coord.Z + czOff);
                    nx &= 0xF;
                    ny &= 0xF;
                    nz &= 0xF;
                }

                if (!_volumes.TryGetValue(targetCoord, out var targetVol))
                    continue;
                var targetGrid = GetGridCachedOrLookupLocked(targetCoord, grids);
                if (targetGrid is null)
                    continue;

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
    }

    private void PropagateBlockLightLocked(
        HashSet<OctreeChunkCoord> batch,
        Dictionary<OctreeChunkCoord, CachedGrid> grids,
        Dictionary<OctreeChunkCoord, byte[]> snapshots,
        HashSet<OctreeChunkCoord> touched)
    {
        var blockQueue = new Queue<(OctreeChunkCoord Coord, int Index)>();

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

                SeedBorderCells(nCoord, nVol, -dx, -dy, -dz, isSky: false, blockQueue);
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

            int lx = idx & 0xF;
            int lz = (idx >> 4) & 0xF;
            int ly = (idx >> 8) & 0xF;

            for (int n = 0; n < FaceNeighbors.Length; n++)
            {
                var (dx, dy, dz) = FaceNeighbors[n];
                int nx = lx + dx;
                int ny = ly + dy;
                int nz = lz + dz;

                OctreeChunkCoord targetCoord = coord;
                if ((uint)nx >= ChunkLightVolume.Resolution ||
                    (uint)ny >= ChunkLightVolume.Resolution ||
                    (uint)nz >= ChunkLightVolume.Resolution)
                {
                    int cxOff = nx < 0 ? -1 : (nx >= ChunkLightVolume.Resolution ? 1 : 0);
                    int cyOff = ny < 0 ? -1 : (ny >= ChunkLightVolume.Resolution ? 1 : 0);
                    int czOff = nz < 0 ? -1 : (nz >= ChunkLightVolume.Resolution ? 1 : 0);
                    targetCoord = new OctreeChunkCoord(coord.X + cxOff, coord.Y + cyOff, coord.Z + czOff);
                    nx &= 0xF;
                    ny &= 0xF;
                    nz &= 0xF;
                }

                if (!_volumes.TryGetValue(targetCoord, out var targetVol))
                    continue;
                var targetGrid = GetGridCachedOrLookupLocked(targetCoord, grids);
                if (targetGrid is null)
                    continue;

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
    }

    private static void SeedBorderCells(
        OctreeChunkCoord coord,
        ChunkLightVolume vol,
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
            for (int z = zStart; z <= zEnd; z++)
            {
                for (int x = xStart; x <= xEnd; x++)
                {
                    int idx = ChunkLightVolume.Index(x, y, z);
                    int val = isSky ? vol.GetSky(idx) : vol.GetBlock(idx);
                    if (val > 1)
                        queue.Enqueue((coord, idx));
                }
            }
        }
    }

    private void EnsureSnapshotLocked(
        OctreeChunkCoord coord,
        ChunkLightVolume vol,
        Dictionary<OctreeChunkCoord, byte[]> snapshots,
        HashSet<OctreeChunkCoord> touched)
    {
        if (!snapshots.ContainsKey(coord))
        {
            var prev = new byte[ChunkLightVolume.CellCount];
            vol.CopyTo(prev);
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

            if (opacity == VoxelOpacity.Opaque)
                atten = node.HasAnyGeometryDeformation ? (byte)2 : (byte)255;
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
        atten = anyOpen ? (byte)2 : (byte)255;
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

        if (includeColumnBelow)
        {
            foreach (var loaded in _volumes.Keys)
            {
                if (loaded.X == coord.X && loaded.Z == coord.Z && loaded.Y < coord.Y)
                    _dirtyChunks.Add(loaded);
            }
        }
    }

    private static OctreeChunkCoord CellToChunk(int gx, int gy, int gz) => new(
        ChunkLightVolume.FloorDiv(gx, ChunkLightVolume.Resolution),
        ChunkLightVolume.FloorDiv(gy, ChunkLightVolume.Resolution),
        ChunkLightVolume.FloorDiv(gz, ChunkLightVolume.Resolution));
}
