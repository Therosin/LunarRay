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
using LunarRay.Core.Mesher;

namespace LunarRay.Core.Renderer;

public sealed partial class OctreeChunkStreamer : Node
{
    // ==================== Chunk Streaming Lifecycle & Replication ====================

    public void RegisterChunkWorldForStreaming(OctreeChunkCoord coord, EditableOctreeWorld world)
    {
        if (world is null) return;
        world.SetWorldBounds(coord.ToWorldOrigin(ChunkWorldSize), ChunkWorldSize);
        _chunkWorlds[coord] = world;
        LightEngine.OnChunkLoaded(coord);
        RecordTerrainChange(coord);
        _pinnedChunks.Add(coord);
        _rayBoundsCaches.TryRemove(coord, out _);
        _chunkRevisions.TryAdd(coord, 0);
        _demandRefreshForced = true;
        NotifyChunkLoaded(coord);
    }

    /// <summary>Main-thread view for authoritative snapshots; worlds must not be mutated by the caller.</summary>
    public IReadOnlyList<(OctreeChunkCoord Coord, EditableOctreeWorld World, long Revision)> GetReplicationChunks()
        => _multiChunkStreamingEnabled
            ? _chunkWorlds.Select(p => (p.Key, p.Value, _chunkContentRevisions.GetValueOrDefault(p.Key))).ToArray()
            : [(new OctreeChunkCoord(0, 0, 0), EditableWorld, _replicationRootRevision)];

    // Authoritative mutations coalesce by coordinate. A renderer created after streaming
    // started (or after a reload) takes one full snapshot, then consumes just the deltas.
    private readonly HashSet<OctreeChunkCoord> _terrainChanges = [];
    private readonly List<TerrainReadChunk> _terrainReadChunks = [];
    private readonly List<OctreeChunkCoord> _terrainDepartures = [];
    private long _observedEpoch = long.MinValue;
    private float _observedSize;

    private void RecordTerrainChange(OctreeChunkCoord coord)
    {
        if (_surfaceRenderer is not null)
            _terrainChanges.Add(coord);
    }

    private TerrainObservation ReadTerrainChanges(bool reset)
    {
        _terrainReadChunks.Clear();
        _terrainDepartures.Clear();
        float size = ChunkWorldSize;
        bool full = reset || _observedEpoch != StreamEpoch || _observedSize != size || !_multiChunkStreamingEnabled;
        _observedEpoch = StreamEpoch;
        _observedSize = _multiChunkStreamingEnabled ? size : 0;
        if (!_multiChunkStreamingEnabled)
        {
            var coord = new OctreeChunkCoord(0, 0, 0);
            long revision = _replicationRootRevision;
            AttachChange(coord, revision, out long from, out var paths);
            var region = new MeshRegion(EditableWorld.WorldOrigin, EditableWorld.WorldSize > 0 ? EditableWorld.WorldSize : size);
            _terrainReadChunks.Add(new TerrainReadChunk(coord, region, EditableWorld, revision, from, paths));
        }
        else if (full)
        {
            foreach (var (coord, world) in _chunkWorlds)
                Observe(coord, world);
        }
        else
        {
            foreach (var coord in _terrainChanges)
            {
                if (_chunkWorlds.TryGetValue(coord, out var world))
                    Observe(coord, world);
                else
                    _terrainDepartures.Add(coord);
            }
        }
        _terrainChanges.Clear();
        return new TerrainObservation(_terrainReadChunks, full ? null : _terrainDepartures);

        void Observe(OctreeChunkCoord coord, EditableOctreeWorld world)
        {
            long revision = GetChunkRevision(coord);
            AttachChange(coord, revision, out long from, out var paths);
            _terrainReadChunks.Add(new TerrainReadChunk(coord, new MeshRegion(coord.ToWorldOrigin(size), size),
                world, revision, from, paths));
        }
    }

    /// <summary>Surfaces the pending edit delta only when it spans exactly one revision step ending at <paramref name="revision"/>.</summary>
    private void AttachChange(OctreeChunkCoord coord, long revision, out long from, out IReadOnlyList<OctreeNodePath>? paths)
    {
        if (_chunkChanges.TryGetValue(coord, out var change) && change.ToRevision == revision)
        {
            from = change.FromRevision;
            paths = change.Paths;
            return;
        }
        from = -1;
        paths = null;
    }

    /// <summary>Install authoritative data without content callbacks or local save mutations.</summary>
    public void ApplyReplicatedChunk(OctreeChunkCoord coord, EditableOctreeWorld world)
    {
        if (!_multiChunkStreamingEnabled)
        {
            EditableWorld.TryRestoreNode(new OctreeNodePath([]), world.Root, out _);
            _replicationRootRevision++;
            _chunkChanges.TryRemove(new OctreeChunkCoord(0, 0, 0), out _);
            return;
        }
        if (!_chunkWorlds.ContainsKey(coord)) return;
        world.SetWorldBounds(coord.ToWorldOrigin(ChunkWorldSize), ChunkWorldSize);
        _chunkWorlds[coord] = world;
        LightEngine.OnChunkLoaded(coord);
        _rayBoundsCaches.TryRemove(coord, out _);
        _chunkHasSolid.TryRemove(coord, out _);
        MarkEditedRegionDirty(coord, coord.ToWorldOrigin(ChunkWorldSize), ChunkWorldSize);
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
            _retainedUnsavedWorlds.Remove(coord);
            saved++;
        }

        return saved;
    }

    /// <summary>
    /// Clears all loaded chunks and edit history, invalidates any in-flight background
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

            while (_completedGenerations.TryDequeue(out _)) { }

            _chunkWorlds.Clear();
            _rayBoundsCaches.Clear();
            _generationInFlight.Clear();
            _chunkHasSolid.Clear();
            _chunkDemand.Clear();
            _pinnedChunks.Clear();
            _generationRetryAfter.Clear();
            _chunkRevisions.Clear();
            _chunkContentRevisions.Clear();
            _chunkChanges.Clear();
            _chunkBoundaryMasks.Clear();
            _voxelSim.Clear();
            _fluidSim.Clear();
            _editedChunks.Clear();
            _unsavedChunks.Clear();
            _undoStack.Clear();
            _redoStack.Clear();
            _streamingState.Clear();
            ResetColumnSurfaceCache();
            _multiFocusPositions.Clear();
            _demandRefreshForced = true;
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

        world = _chunkWorlds.GetOrAdd(coord, c =>
        {
            var created = new EditableOctreeWorld(OctreeCellState.Empty);
            created.SetWorldBounds(c.ToWorldOrigin(ChunkWorldSize), ChunkWorldSize);
            return created;
        });
        return true;
    }

    public IReadOnlyList<OctreeChunkStreamingState.ChunkRecord> GetStreamingSnapshot()
        => _streamingState.EnumerateChunks().ToList();

    private ColumnExtent GetCachedColumnExtentSync(int chunkX, int chunkZ, float chunkSize, int minY, int maxY)
    {
        var colKey = (chunkX, chunkZ);
        if (_columnSurfaceChunkYCache.TryGetValue(colKey, out var cached))
            return new ColumnExtent(Math.Clamp(cached.MinChunkY, minY, maxY), Math.Clamp(cached.MaxChunkY, minY, maxY), cached.Flooded);

        int originX = (int)MathF.Round(chunkX * chunkSize);
        int originZ = (int)MathF.Round(chunkZ * chunkSize);
        int size = ChunkResolution;
        float minH, maxH;
        if (_streamBiomeCatalog is not null && _streamTemplateCatalog is not null)
        {
            // Scanning only needs height ranges; create a lightweight column without biome data
            // and without caching it in the shared TerrainColumnCache (which stores full columns
            // with biome data for generation). This avoids polluting the shared cache with
            // lightweight columns that would break generation if retrieved.
            var cache = new OctreeBiomeTerrainGenerator.ColumnSampleCache(
                originX, originZ, size, _streamWorldSeed, BiomeProvider,
                _streamBiomeCatalog, _streamTemplateCatalog, _streamStampCatalog,
                null, _streamTerrainQuantization,
                _streamGeometryCleanup, _streamGeometryCleanupStrength,
                allocateBiomeData: false);
            (minH, maxH) = cache.SampleHeightRange(originX, originZ, originX + size, originZ + size);
            cache.Dispose();
        }
        else
        {
            float h = SampleTerrainHeightAt((chunkX + 0.5f) * chunkSize, (chunkZ + 0.5f) * chunkSize);
            minH = maxH = h;
        }
        int minChunkY = (int)MathF.Floor(minH / chunkSize);
        int maxChunkY = (int)MathF.Floor(maxH / chunkSize);
        int seaChunkY = (int)MathF.Floor((OctreeBiomeTerrainGenerator.SeaLevel - 1f) / chunkSize);
        bool flooded = minH < OctreeBiomeTerrainGenerator.SeaLevel;
        if (flooded)
            maxChunkY = Math.Max(maxChunkY, seaChunkY);
        var extent = new ColumnExtent(minChunkY, maxChunkY, flooded);
        _columnSurfaceChunkYCache[colKey] = extent;
        return new ColumnExtent(Math.Clamp(extent.MinChunkY, minY, maxY), Math.Clamp(extent.MaxChunkY, minY, maxY), extent.Flooded);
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
    }
}
