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
    // ==================== Voxel Inspection, Collision Queries & Simulation Discovery ====================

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

                if (OctreeRaycaster.TryRaycastOctree(world.Root, coord, origin, chunkSize, rayOrigin, rayDirection, bestDist, out var candidate, filter, GetRayBounds(coord, world.Root, origin, GetChunkRevision(coord)))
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
            filter,
            GetRayBounds(new OctreeChunkCoord(0, 0, 0), EditableWorld.Root, Vector3.Zero, _replicationRootRevision));
    }

    /// <summary>
    /// Returns cached expanded bounds for a chunk, rebuilding them only when the root instance or
    /// edit revision changes. This keeps interactive picking proportional to the ray path instead of
    /// rescanning every nearby octree each frame.
    /// </summary>
    private IDictionary<EditableOctreeNode, (Vector3 Min, Vector3 Max)> GetRayBounds(
        OctreeChunkCoord coord, EditableOctreeNode root, Vector3 origin, long revision)
    {
        var cache = _rayBoundsCaches.GetOrAdd(coord, _ => new RayBoundsCache());
        // Publication is serialized so concurrent rays cannot overwrite a newer snapshot with an
        // older root/revision build. The resulting dictionary is immutable once published.
        lock (cache)
        {
            var snapshot = cache.Current;
            if (snapshot is null || !ReferenceEquals(snapshot.Root, root) || snapshot.Revision != revision)
            {
                var bounds = new Dictionary<EditableOctreeNode, (Vector3 Min, Vector3 Max)>();
                OctreeRaycaster.CollectExpandedBounds(root, origin, ChunkWorldSize, bounds);
                snapshot = new BoundsSnapshot(root, revision, bounds);
                cache.Current = snapshot;
            }
            return snapshot.Bounds;
        }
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

    private const byte BoundaryBitNegX = 1 << 0;
    private const byte BoundaryBitPosX = 1 << 1;
    private const byte BoundaryBitNegY = 1 << 2;
    private const byte BoundaryBitPosY = 1 << 3;
    private const byte BoundaryBitNegZ = 1 << 4;
    private const byte BoundaryBitPosZ = 1 << 5;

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

}
