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
using LunarRay.Core.World.Streaming;

namespace LunarRay.Core.World;

public readonly record struct OctreeRaycastHit(
    OctreeChunkCoord ChunkCoord,
    OctreeNodePath Path,
    OctreeFace Face,
    Vector3 LeafMin,
    float LeafSize,
    Vector3 HitPoint,
    float Distance);

public readonly record struct GridEditSelection(
    OctreeChunkCoord ChunkCoord,
    OctreeNodePath Path,
    OctreeFace Face,
    Vector3 CellMin,
    float CellSize,
    int Depth,
    OctreeCorner NearestCorner,
    Vector3 NearestCornerWorldPos);

/// <summary>
/// Hierarchical ray-AABB intersection and Sauerbraten-style grid-aligned selection helpers
/// for octree leaf, face, and corner picking across streamed chunks or standalone worlds.
/// </summary>
public static class OctreeRaycaster
{
    public static bool TryRaycastOctree(
        EditableOctreeNode root,
        OctreeChunkCoord chunkCoord,
        Vector3 rootOrigin,
        float rootSize,
        Vector3 rayOrigin,
        Vector3 rayDirection,
        float maxDistance,
        out OctreeRaycastHit hit,
        Func<EditableOctreeNode, bool>? leafFilter = null,
        IDictionary<EditableOctreeNode, (Vector3 Min, Vector3 Max)>? expandedBounds = null)
    {
        hit = default;
        if (root is null || rootSize <= 0f || maxDistance <= 0f)
            return false;

        float dirLenSq = rayDirection.LengthSquared();
        if (dirLenSq < 1e-10f)
            return false;

        var dir = Vector3.Normalize(rayDirection);
        var pathBuffer = new List<byte>(8);
        float bestDist = maxDistance;
        bool found = false;
        OctreeRaycastHit bestHit = default;
        var expanded = expandedBounds ?? new Dictionary<EditableOctreeNode, (Vector3 Min, Vector3 Max)>();
        // Callers that cache expanded bounds for a chunk skip the full-tree scan on every ray.
        if (expandedBounds is null)
            CollectExpandedBounds(root, rootOrigin, rootSize, expanded);

        Traverse(root, rootOrigin, rootSize);
        hit = bestHit;
        return found;

        void Traverse(EditableOctreeNode node, Vector3 min, float size)
        {
            var bounds = expanded.TryGetValue(node, out var custom) ? custom : (min, min + new Vector3(size));
            if (!IntersectAabb(rayOrigin, dir, bounds.Item1, bounds.Item2, bestDist, out float tEnter, out OctreeFace face))
                return;

            if (!node.IsInternal)
            {
                if (node.LeafState != OctreeCellState.Solid)
                    return;
                if (leafFilter is not null && !leafFilter(node))
                    return;

                if (node.HasAnyGeometryDeformation)
                {
                    tEnter = float.PositiveInfinity;
                    for (int f = 0; f < 6; f++)
                    {
                        var candidate = (OctreeFace)f;
                        var patch = OctreeCellGeometry.Face(node, min, size, candidate);
                        if (patch.TryIntersect(rayOrigin, dir, out float distance) && distance < tEnter)
                        {
                            tEnter = distance;
                            face = candidate;
                        }
                    }
                }

                if (tEnter >= 0f && tEnter < bestDist)
                {
                    bestDist = tEnter;
                    found = true;
                    bestHit = new OctreeRaycastHit(
                        chunkCoord,
                        new OctreeNodePath(pathBuffer),
                        face,
                        min,
                        size,
                        rayOrigin + (dir * tEnter),
                        tEnter);
                }
                return;
            }

            float childSize = size * 0.5f;

            // Visit children roughly front-to-back using ray direction signs for early pruning.
            int orderMask = (dir.X < 0f ? 1 : 0) | (dir.Y < 0f ? 2 : 0) | (dir.Z < 0f ? 4 : 0);
            for (int i = 0; i < 8; i++)
            {
                byte child = (byte)(i ^ orderMask);
                var childMin = min + new Vector3(
                    ((child & 1) != 0) ? childSize : 0f,
                    ((child & 2) != 0) ? childSize : 0f,
                    ((child & 4) != 0) ? childSize : 0f);

                pathBuffer.Add(child);
                Traverse(node.GetChildOrThrow(child), childMin, childSize);
                pathBuffer.RemoveAt(pathBuffer.Count - 1);
            }
        }
    }

    /// <summary>
    /// Fills <paramref name="expanded"/> with the AABB of every node whose deformed geometry extends
    /// beyond its nominal cell (internal nodes expand to include their descendants). Callers can
    /// cache this per chunk and rebuild it only when the octree changes, so interactive picking does
    /// not rescan the entire tree for every ray.
    /// </summary>
    public static void CollectExpandedBounds(
        EditableOctreeNode root,
        Vector3 rootOrigin,
        float rootSize,
        IDictionary<EditableOctreeNode, (Vector3 Min, Vector3 Max)> expanded)
    {
        Resolve(root, rootOrigin, rootSize);

        (Vector3 Min, Vector3 Max) Resolve(EditableOctreeNode node, Vector3 min, float size)
        {
            var low = min;
            var high = min + new Vector3(size);
            if (node.IsInternal)
            {
                float half = size / 2;
                for (byte i = 0; i < 8; i++)
                {
                    var offset = new Vector3(i & 1, (i >> 1) & 1, (i >> 2) & 1) * half;
                    var child = Resolve(node.GetChildOrThrow(i), min + offset, half);
                    low = Vector3.Min(low, child.Min);
                    high = Vector3.Max(high, child.Max);
                }
            }
            else if (node.LeafState == OctreeCellState.Solid && node.HasAnyGeometryDeformation)
            {
                for (int i = 0; i < 8; i++)
                {
                    var point = OctreeCellGeometry.Corner(node, min, size, (OctreeCorner)i);
                    low = Vector3.Min(low, point);
                    high = Vector3.Max(high, point);
                }
            }
            if (low != min || high != min + new Vector3(size))
                expanded[node] = (low, high);
            return (low, high);
        }
    }

    public static Vector3 GetFaceNormal(OctreeFace face) => face switch
    {
        OctreeFace.Top => Vector3.UnitY,
        OctreeFace.Bottom => -Vector3.UnitY,
        OctreeFace.Left => -Vector3.UnitX,
        OctreeFace.Right => Vector3.UnitX,
        OctreeFace.Front => -Vector3.UnitZ,
        OctreeFace.Back => Vector3.UnitZ,
        _ => Vector3.UnitY,
    };

    public static OctreeCorner[] GetFaceCorners(OctreeFace face) => face switch
    {
        OctreeFace.Top => [OctreeCorner.TopLeftFront, OctreeCorner.TopRightFront, OctreeCorner.TopLeftBack, OctreeCorner.TopRightBack],
        OctreeFace.Bottom => [OctreeCorner.BottomLeftFront, OctreeCorner.BottomRightFront, OctreeCorner.BottomLeftBack, OctreeCorner.BottomRightBack],
        OctreeFace.Left => [OctreeCorner.TopLeftFront, OctreeCorner.BottomLeftFront, OctreeCorner.TopLeftBack, OctreeCorner.BottomLeftBack],
        OctreeFace.Right => [OctreeCorner.TopRightFront, OctreeCorner.BottomRightFront, OctreeCorner.TopRightBack, OctreeCorner.BottomRightBack],
        OctreeFace.Front => [OctreeCorner.TopLeftFront, OctreeCorner.TopRightFront, OctreeCorner.BottomLeftFront, OctreeCorner.BottomRightFront],
        OctreeFace.Back => [OctreeCorner.TopLeftBack, OctreeCorner.TopRightBack, OctreeCorner.BottomLeftBack, OctreeCorner.BottomRightBack],
        _ => [OctreeCorner.TopLeftFront, OctreeCorner.TopRightFront, OctreeCorner.TopLeftBack, OctreeCorner.TopRightBack],
    };

    public static Vector3 GetCornerWorldPosition(Vector3 cellMin, float cellSize, OctreeCorner corner)
    {
        float maxX = cellMin.X + cellSize;
        float maxY = cellMin.Y + cellSize;
        float maxZ = cellMin.Z + cellSize;

        return corner switch
        {
            OctreeCorner.TopLeftFront => new Vector3(cellMin.X, maxY, cellMin.Z),
            OctreeCorner.TopRightFront => new Vector3(maxX, maxY, cellMin.Z),
            OctreeCorner.BottomLeftFront => new Vector3(cellMin.X, cellMin.Y, cellMin.Z),
            OctreeCorner.BottomRightFront => new Vector3(maxX, cellMin.Y, cellMin.Z),
            OctreeCorner.TopLeftBack => new Vector3(cellMin.X, maxY, maxZ),
            OctreeCorner.TopRightBack => new Vector3(maxX, maxY, maxZ),
            OctreeCorner.BottomLeftBack => new Vector3(cellMin.X, cellMin.Y, maxZ),
            OctreeCorner.BottomRightBack => new Vector3(maxX, cellMin.Y, maxZ),
            _ => cellMin,
        };
    }

    public static (OctreeCorner Corner, Vector3 WorldPos) PickNearestCornerOnFace(
        Vector3 cellMin,
        float cellSize,
        OctreeFace face,
        Vector3 hitPoint)
    {
        var corners = GetFaceCorners(face);
        OctreeCorner bestCorner = corners[0];
        Vector3 bestPos = GetCornerWorldPosition(cellMin, cellSize, bestCorner);
        float bestDistSq = Vector3.DistanceSquared(hitPoint, bestPos);

        for (int i = 1; i < corners.Length; i++)
        {
            var pos = GetCornerWorldPosition(cellMin, cellSize, corners[i]);
            float dSq = Vector3.DistanceSquared(hitPoint, pos);
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                bestCorner = corners[i];
                bestPos = pos;
            }
        }

        return (bestCorner, bestPos);
    }

    /// <summary>
    /// Computes the Sauerbraten-style grid-aligned cell at the requested octree depth
    /// either inside the targeted face (stepOutward=false) or immediately outside it (stepOutward=true).
    /// </summary>
    public static bool TryComputeGridSelection(
        OctreeRaycastHit hit,
        float chunkSize,
        int targetDepth,
        bool stepOutward,
        bool multiChunkMode,
        out GridEditSelection selection)
    {
        selection = default;
        if (chunkSize <= 0f)
            return false;

        int depth = Math.Clamp(targetDepth, 1, 7);
        float gridSize = chunkSize / (1 << depth);
        var normal = GetFaceNormal(hit.Face);

        float eps = MathF.Max(MathF.Min(gridSize, hit.LeafSize) * 0.1f, 0.005f);
        var probe = stepOutward
            ? hit.HitPoint + (normal * eps)
            : hit.HitPoint - (normal * eps);

        var coord = multiChunkMode
            ? OctreeChunkCoord.FromWorldPosition(probe, chunkSize)
            : new OctreeChunkCoord(0, 0, 0);
        var chunkOrigin = coord.ToWorldOrigin(chunkSize);

        float localX = probe.X - chunkOrigin.X;
        float localY = probe.Y - chunkOrigin.Y;
        float localZ = probe.Z - chunkOrigin.Z;

        if (!multiChunkMode &&
            (localX < 0f || localY < 0f || localZ < 0f || localX >= chunkSize || localY >= chunkSize || localZ >= chunkSize))
        {
            return false;
        }

        int gx = (int)MathF.Floor(localX / gridSize);
        int gy = (int)MathF.Floor(localY / gridSize);
        int gz = (int)MathF.Floor(localZ / gridSize);

        var cellMin = new Vector3(
            chunkOrigin.X + (gx * gridSize),
            chunkOrigin.Y + (gy * gridSize),
            chunkOrigin.Z + (gz * gridSize));

        var cellCenter = cellMin + new Vector3(gridSize * 0.5f);
        if (!TryResolvePathForPoint(chunkOrigin, chunkSize, cellCenter, depth, out var path))
            return false;

        var (corner, cornerPos) = PickNearestCornerOnFace(cellMin, gridSize, hit.Face, hit.HitPoint);
        selection = new GridEditSelection(coord, path, hit.Face, cellMin, gridSize, depth, corner, cornerPos);
        return true;
    }

    public static bool TryResolvePathForPoint(
        EditableOctreeNode root,
        Vector3 rootOrigin,
        float rootSize,
        Vector3 worldPoint,
        int targetDepth,
        out OctreeNodePath path)
    {
        _ = root;
        return TryResolvePathForPoint(rootOrigin, rootSize, worldPoint, targetDepth, out path);
    }

    public static bool TryResolvePathForPoint(
        Vector3 rootOrigin,
        float rootSize,
        Vector3 worldPoint,
        int targetDepth,
        out OctreeNodePath path)
    {
        path = OctreeNodePath.Root;
        if (worldPoint.X < rootOrigin.X || worldPoint.Y < rootOrigin.Y || worldPoint.Z < rootOrigin.Z ||
            worldPoint.X >= rootOrigin.X + rootSize || worldPoint.Y >= rootOrigin.Y + rootSize || worldPoint.Z >= rootOrigin.Z + rootSize)
        {
            return false;
        }

        int depth = Math.Clamp(targetDepth, 0, 7);
        var segments = new byte[depth];
        var min = rootOrigin;
        float currentSize = rootSize;

        for (int d = 0; d < depth; d++)
        {
            currentSize *= 0.5f;
            float midX = min.X + currentSize;
            float midY = min.Y + currentSize;
            float midZ = min.Z + currentSize;

            byte child = 0;
            if (worldPoint.X >= midX) { child |= 1; min.X = midX; }
            if (worldPoint.Y >= midY) { child |= 2; min.Y = midY; }
            if (worldPoint.Z >= midZ) { child |= 4; min.Z = midZ; }
            segments[d] = child;
        }

        path = new OctreeNodePath(segments);
        return true;
    }

    private static bool IntersectAabb(
        Vector3 origin,
        Vector3 dir,
        Vector3 min,
        Vector3 max,
        float maxDist,
        out float tEnter,
        out OctreeFace hitFace)
    {
        tEnter = 0f;
        hitFace = OctreeFace.Top;

        float tmin = float.NegativeInfinity;
        float tmax = float.PositiveInfinity;

        // X slab
        if (MathF.Abs(dir.X) < 1e-8f)
        {
            if (origin.X < min.X || origin.X > max.X)
                return false;
        }
        else
        {
            float invX = 1f / dir.X;
            float t1 = (min.X - origin.X) * invX;
            float t2 = (max.X - origin.X) * invX;
            float slabMin = MathF.Min(t1, t2);
            float slabMax = MathF.Max(t1, t2);
            if (slabMin > tmin)
            {
                tmin = slabMin;
                hitFace = invX >= 0f ? OctreeFace.Left : OctreeFace.Right;
            }
            if (slabMax < tmax)
                tmax = slabMax;
        }

        // Y slab
        if (MathF.Abs(dir.Y) < 1e-8f)
        {
            if (origin.Y < min.Y || origin.Y > max.Y)
                return false;
        }
        else
        {
            float invY = 1f / dir.Y;
            float t1 = (min.Y - origin.Y) * invY;
            float t2 = (max.Y - origin.Y) * invY;
            float slabMin = MathF.Min(t1, t2);
            float slabMax = MathF.Max(t1, t2);
            if (slabMin > tmin)
            {
                tmin = slabMin;
                hitFace = invY >= 0f ? OctreeFace.Bottom : OctreeFace.Top;
            }
            if (slabMax < tmax)
                tmax = slabMax;
        }

        // Z slab
        if (MathF.Abs(dir.Z) < 1e-8f)
        {
            if (origin.Z < min.Z || origin.Z > max.Z)
                return false;
        }
        else
        {
            float invZ = 1f / dir.Z;
            float t1 = (min.Z - origin.Z) * invZ;
            float t2 = (max.Z - origin.Z) * invZ;
            float slabMin = MathF.Min(t1, t2);
            float slabMax = MathF.Max(t1, t2);
            if (slabMin > tmin)
            {
                tmin = slabMin;
                hitFace = invZ >= 0f ? OctreeFace.Front : OctreeFace.Back;
            }
            if (slabMax < tmax)
                tmax = slabMax;
        }

        if (tmax < 0f || tmin > tmax || tmin > maxDist)
            return false;

        tEnter = MathF.Max(0f, tmin);
        return true;
    }
}
