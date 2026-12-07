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

using System;
using System.Collections.Generic;
using System.Numerics;
using LunarRay.Core.World.Content;

namespace LunarRay.Core.World;

public readonly record struct FoliageSurfaceTriangle(
    Vector3 V0,
    Vector3 V1,
    Vector3 V2,
    Vector3 Normal,
    string? CoverId,
    string? SecondaryCoverId = null,
    float BiomeBlendWeight = 0f);

/// <summary>
/// Multi-pass octree meshing pipeline supporting crack-safe opaque terrain,
/// cutout foliage/blocks, translucent voxel fluids, and orthogonal layered materials.
/// </summary>
public static class OctreeMesher
{
    private const float NeighborSampleEpsilon = 1e-4f;

    public readonly record struct ExternalNeighborSample(
        bool IsOpaqueFlush,
        string? BlockId,
        string? SubmergedFluidId = null,
        string? TopMaterialKey = null,
        byte FluidLevel = 0);

    private readonly record struct SolidLeaf(
        EditableOctreeNode Node,
        Vector3 Min,
        float Size,
        VoxelOpacity Opacity,
        bool IsFluid);

    private readonly record struct QuantizedPos(int X, int Y, int Z);

    private readonly record struct FaceQuad(
        Vector3 V0,
        Vector3 V1,
        Vector3 V2,
        Vector3 V3,
        Vector3 FaceNormal,
        bool Smooth,
        OctreeFace Face,
        string Material,
        VoxelOpacity Opacity,
        string? CoverIdForFoliage,
        string? BlendMaterial = null,
        float BlendW0 = 0f,
        float BlendW1 = 0f,
        float BlendW2 = 0f,
        float BlendW3 = 0f,
        string? SecondaryCoverIdForFoliage = null,
        float BiomeFoliageBlendWeight = 0f,
        float Ao0 = 1f,
        float Ao1 = 1f,
        float Ao2 = 1f,
        float Ao3 = 1f);

    public const string MaterialVariantSeparator = "::";

    private sealed class MaterialBuffer
    {
        public readonly List<Vector3> Vertices = new(256);
        public readonly List<Vector3> Normals = new(256);
        public readonly List<int> Indices = new(384);
        public readonly List<Vector2> UVs = new(256);
        public readonly List<string?> BlendMaterials = new(256);
        public readonly List<float> BlendWeights = new(256);
        public readonly List<float> VertexAo = new(256);
        public readonly Dictionary<QuantizedPos, int> SmoothVertexIndexByPos = new(256);
        public readonly Dictionary<QuantizedPos, Vector3> SharedSmoothNormalByPos = new(256);
        public readonly List<Vector3> NormalAccumulator = new(256);
        public VoxelOpacity Opacity = VoxelOpacity.Opaque;
    }

    public sealed class MeshResult
    {
        public Dictionary<string, List<Vector3>> VerticesByMaterial = new(StringComparer.Ordinal);
        public Dictionary<string, List<Vector3>> NormalsByMaterial = new(StringComparer.Ordinal);
        public Dictionary<string, List<int>> IndicesByMaterial = new(StringComparer.Ordinal);
        public Dictionary<string, List<Vector2>> UVsByMaterial = new(StringComparer.Ordinal);
        public Dictionary<string, List<string?>> BlendMaterialsByMaterial = new(StringComparer.Ordinal);
        public Dictionary<string, List<float>> BlendWeightsByMaterial = new(StringComparer.Ordinal);
        public Dictionary<string, List<float>> VertexAoByMaterial = new(StringComparer.Ordinal);
        public Dictionary<string, VoxelOpacity> OpacityByMaterial = new(StringComparer.Ordinal);
        public List<FoliageSurfaceTriangle> FoliageSurfaces = new();

        public int TotalVertexCount
        {
            get
            {
                int total = 0;
                foreach (var kv in VerticesByMaterial)
                    total += kv.Value.Count;
                return total;
            }
        }

        public int TotalTriangleCount
        {
            get
            {
                int total = 0;
                foreach (var kv in IndicesByMaterial)
                    total += kv.Value.Count / 3;
                return total;
            }
        }
    }

    /// <summary>
    /// Generates a crack-safe multi-pass mesh from the given octree node.
    /// </summary>
    public static MeshResult GenerateMesh(
        EditableOctreeNode node,
        Vector3 origin,
        float size,
        int depth,
        Func<OctreeFace, bool> smoothFacePredicate,
        Func<Vector3, bool>? externalSolidSampler = null,
        WorldContentRegistry? contentRegistry = null,
        Func<Vector3, ExternalNeighborSample>? externalNeighborSampler = null,
        Func<Vector3, float, OctreeBiomeTerrainGenerator.BiomeSurfaceBlendSample>? biomeBlendSampler = null)
    {
        if (node is null) throw new ArgumentNullException(nameof(node));
        if (smoothFacePredicate is null) throw new ArgumentNullException(nameof(smoothFacePredicate));
        if (size <= 0f) throw new ArgumentOutOfRangeException(nameof(size));

        var result = new MeshResult();
        var leaves = new List<SolidLeaf>(512);
        CollectSolidLeaves(node, origin, size, contentRegistry, leaves);

        if (leaves.Count == 0)
            return result;

        float minLeafSize = float.MaxValue;
        for (int i = 0; i < leaves.Count; i++)
        {
            if (leaves[i].Size < minLeafSize)
                minLeafSize = leaves[i].Size;
        }
        if (minLeafSize <= 0f || float.IsInfinity(minLeafSize) || float.IsNaN(minLeafSize))
            minLeafSize = size;

        var buffers = new Dictionary<string, MaterialBuffer>(StringComparer.Ordinal);
        for (int i = 0; i < leaves.Count; i++)
        {
            var leaf = leaves[i];
            BuildVisibleFaces(
                node,
                origin,
                size,
                leaf,
                minLeafSize,
                smoothFacePredicate,
                externalSolidSampler,
                externalNeighborSampler,
                biomeBlendSampler,
                contentRegistry,
                buffers,
                result.FoliageSurfaces);
        }

        SnapMicroHeightSeams(buffers, origin, size);

        foreach (var kv in buffers)
        {
            var material = kv.Key;
            var buffer = kv.Value;
            FinalizeNormals(buffer);
            result.VerticesByMaterial[material] = buffer.Vertices;
            result.NormalsByMaterial[material] = buffer.Normals;
            result.IndicesByMaterial[material] = buffer.Indices;
            result.UVsByMaterial[material] = buffer.UVs;
            result.BlendMaterialsByMaterial[material] = buffer.BlendMaterials;
            result.BlendWeightsByMaterial[material] = buffer.BlendWeights;
            result.VertexAoByMaterial[material] = buffer.VertexAo;
            result.OpacityByMaterial[material] = buffer.Opacity;
        }

        return result;
    }

    private const float MicroHeightSnapTolerance = 0.12f;

    /// <summary>
    /// Snaps interior opaque-terrain vertices that share the exact same (X, Z) column and differ
    /// in height by at most <see cref="MicroHeightSnapTolerance"/> to their cluster average Y.
    /// Closes tiny sculpting/slope micro-slivers while keeping stair steps, cliffs, and chunk
    /// outer boundaries untouched.
    /// </summary>
    private static void SnapMicroHeightSeams(
        Dictionary<string, MaterialBuffer> buffers,
        Vector3 chunkOrigin,
        float chunkSize)
    {
        float minX = chunkOrigin.X + 0.01f;
        float maxX = chunkOrigin.X + chunkSize - 0.01f;
        float minZ = chunkOrigin.Z + 0.01f;
        float maxZ = chunkOrigin.Z + chunkSize - 0.01f;

        var byColumn = new Dictionary<(int Qx, int Qz), List<(MaterialBuffer Buf, int VertIdx, float Y)>>(256);

        foreach (var buffer in buffers.Values)
        {
            if (buffer.Opacity != VoxelOpacity.Opaque)
                continue;

            var verts = buffer.Vertices;
            for (int i = 0; i < verts.Count; i++)
            {
                var v = verts[i];
                if (v.X <= minX || v.X >= maxX || v.Z <= minZ || v.Z >= maxZ)
                    continue;

                var key = ((int)MathF.Round(v.X * 1000f), (int)MathF.Round(v.Z * 1000f));
                if (!byColumn.TryGetValue(key, out var list))
                {
                    list = new List<(MaterialBuffer, int, float)>(4);
                    byColumn[key] = list;
                }
                list.Add((buffer, i, v.Y));
            }
        }

        foreach (var list in byColumn.Values)
        {
            if (list.Count < 2)
                continue;

            // Fast skip if all vertices in this column already have identical Y
            float firstY = list[0].Y;
            bool anyDiff = false;
            for (int i = 1; i < list.Count; i++)
            {
                if (MathF.Abs(list[i].Y - firstY) > 1e-4f)
                {
                    anyDiff = true;
                    break;
                }
            }
            if (!anyDiff)
                continue;

            list.Sort(static (a, b) => a.Y.CompareTo(b.Y));

            int clusterStart = 0;
            while (clusterStart < list.Count)
            {
                int clusterEnd = clusterStart + 1;
                float clusterMinY = list[clusterStart].Y;
                while (clusterEnd < list.Count && (list[clusterEnd].Y - clusterMinY) <= MicroHeightSnapTolerance)
                    clusterEnd++;

                int count = clusterEnd - clusterStart;
                if (count >= 2 && (list[clusterEnd - 1].Y - clusterMinY) > 1e-4f)
                {
                    float sumY = 0f;
                    var mergedSmoothNormal = Vector3.Zero;
                    for (int i = clusterStart; i < clusterEnd; i++)
                    {
                        var (buf, idx, y) = list[i];
                        sumY += y;
                        var nAcc = buf.NormalAccumulator[idx];
                        if (nAcc.LengthSquared() > 1e-8f)
                            mergedSmoothNormal += nAcc;
                    }
                    float avgY = sumY / count;
                    bool hasMergedNormal = mergedSmoothNormal.LengthSquared() > 1e-8f;

                    for (int i = clusterStart; i < clusterEnd; i++)
                    {
                        var (buf, idx, _) = list[i];
                        var v = buf.Vertices[idx];
                        var snapped = new Vector3(v.X, avgY, v.Z);
                        buf.Vertices[idx] = snapped;
                        if (hasMergedNormal && buf.NormalAccumulator[idx].LengthSquared() > 1e-8f)
                        {
                            buf.NormalAccumulator[idx] = mergedSmoothNormal;
                            if (buf.SharedSmoothNormalByPos.Count > 0)
                                buf.SharedSmoothNormalByPos[QuantizePos(snapped)] = mergedSmoothNormal;
                        }
                    }
                }

                clusterStart = clusterEnd;
            }
        }
    }

    private static void CollectSolidLeaves(
        EditableOctreeNode node,
        Vector3 min,
        float size,
        WorldContentRegistry? registry,
        List<SolidLeaf> output)
    {
        if (!node.IsInternal)
        {
            if (node.LeafState == OctreeCellState.Solid)
            {
                VoxelOpacity opacity = VoxelOpacity.Opaque;
                bool isFluid = false;
                if (registry is not null && registry.TryGetBlock(node.BlockId, out var blockDef))
                {
                    opacity = blockDef.ParsedOpacity;
                    isFluid = blockDef.IsFluid;
                }
                output.Add(new SolidLeaf(node, min, size, opacity, isFluid));
            }
            return;
        }

        float childSize = size * 0.5f;
        for (byte child = 0; child < 8; child++)
        {
            var childMin = min + new Vector3(
                ((child & 1) != 0) ? childSize : 0f,
                ((child & 2) != 0) ? childSize : 0f,
                ((child & 4) != 0) ? childSize : 0f);

            CollectSolidLeaves(node.GetChildOrThrow(child), childMin, childSize, registry, output);
        }
    }

    private static void BuildVisibleFaces(
        EditableOctreeNode root,
        Vector3 rootOrigin,
        float rootSize,
        SolidLeaf leaf,
        float minSmoothLeafSize,
        Func<OctreeFace, bool> smoothFacePredicate,
        Func<Vector3, bool>? externalSolidSampler,
        Func<Vector3, ExternalNeighborSample>? externalNeighborSampler,
        Func<Vector3, float, OctreeBiomeTerrainGenerator.BiomeSurfaceBlendSample>? biomeBlendSampler,
        WorldContentRegistry? registry,
        Dictionary<string, MaterialBuffer> buffers,
        List<FoliageSurfaceTriangle> foliageSurfaces)
    {
        var half = new Vector3(leaf.Size * 0.5f);
        var center = leaf.Min + half;
        float probeDist = (leaf.Size * 0.5f) + NeighborSampleEpsilon;
        bool hasTopSmoothing = HasTopCornerSmoothing(leaf.Node);
        bool leafDeformed = leaf.Node.HasAnyGeometryDeformation;

        // For fluids, check if another same-fluid (or same-fluid submerged) cell sits directly above
        bool fluidHasFluidAbove = false;
        if (leaf.IsFluid)
        {
            var upProbe = center + (Vector3.UnitY * probeDist);
            fluidHasFluidAbove = IsNeighborSameFluid(root, rootOrigin, rootSize, upProbe, leaf.Node.BlockId, externalNeighborSampler);
        }

        float fluidSurfaceMaxY = ComputeFluidTopY(leaf, fluidHasFluidAbove, registry);

        for (int f = 0; f < 6; f++)
        {
            var face = (OctreeFace)f;
            var normal = GetFaceNormal(face);
            bool smooth = leaf.Opacity == VoxelOpacity.Opaque && smoothFacePredicate(face);

            float faceOffset = leaf.Node.GetFaceOffset(face);
            bool canBeOccluded = faceOffset >= -1e-4f;

            if (canBeOccluded)
            {
                var neighborFace = GetOppositeFace(face);
                var neighborProbe = center + (normal * probeDist);

                bool occluded;
                if (leaf.Opacity == VoxelOpacity.Translucent)
                {
                    if (leaf.Size > minSmoothLeafSize * 1.01f)
                    {
                        var probeQuad = BuildFaceQuad(root, rootOrigin, rootSize, leaf, face, smooth, fluidHasFluidAbove, externalNeighborSampler, registry);
                        int probeGrid = Math.Clamp((int)MathF.Round(leaf.Size / MathF.Max(minSmoothLeafSize, 1e-4f)), 2, 8);
                        occluded = IsFluidFaceFullyOccluded(
                            root, rootOrigin, rootSize, probeQuad, face, neighborFace, leaf.Node.BlockId, fluidSurfaceMaxY,
                            probeGrid, registry, externalSolidSampler, externalNeighborSampler);
                    }
                    else
                    {
                        occluded = IsNeighborOccludingFluid(
                            root, rootOrigin, rootSize, neighborProbe, face, neighborFace, leaf.Node.BlockId, fluidSurfaceMaxY,
                            registry, externalSolidSampler, externalNeighborSampler);
                    }
                }
                else
                {
                    // Opaque and cutout blocks only cull against flush opaque neighbors (never against water/glass/leaves!)
                    occluded = SampleOpaqueOccludedAtPoint(
                        root, rootOrigin, rootSize, neighborProbe, neighborFace,
                        registry, externalSolidSampler, externalNeighborSampler);
                }

                if (occluded)
                {
                    if (leaf.Opacity == VoxelOpacity.Opaque
                        && (leaf.Size > minSmoothLeafSize * 1.01f || (face == OctreeFace.Top && smooth) || leafDeformed))
                    {
                        var probeQuad = BuildFaceQuad(root, rootOrigin, rootSize, leaf, face, smooth, fluidHasFluidAbove, externalNeighborSampler, registry);
                        int probeGrid = Math.Clamp((int)MathF.Round(leaf.Size / MathF.Max(minSmoothLeafSize, 1e-4f)), 2, 8);
                        if (IsFaceFullyOccluded(root, rootOrigin, rootSize, probeQuad, neighborFace, probeGrid, registry, externalSolidSampler, externalNeighborSampler))
                            continue;
                    }
                    else
                    {
                        continue;
                    }
                }
            }

            var quad = BuildFaceQuad(root, rootOrigin, rootSize, leaf, face, smooth, fluidHasFluidAbove, externalNeighborSampler, registry);
            if (face == OctreeFace.Top && leaf.Opacity == VoxelOpacity.Opaque && registry is not null)
            {
                quad = AttachTopSpatialFeathering(root, rootOrigin, rootSize, leaf, quad, externalNeighborSampler, biomeBlendSampler, registry);
            }
            if (leaf.Opacity != VoxelOpacity.Translucent)
            {
                quad = AttachFaceVertexAo(root, rootOrigin, rootSize, leaf, quad, externalSolidSampler, externalNeighborSampler, registry);
            }

            if (!buffers.TryGetValue(quad.Material, out var buffer))
            {
                buffer = new MaterialBuffer { Opacity = quad.Opacity };
                buffers[quad.Material] = buffer;
            }

            int smoothDivisions = Math.Max(1, (int)MathF.Round(leaf.Size / MathF.Max(minSmoothLeafSize, 1e-4f)));

            if (face == OctreeFace.Top && quad.Smooth && smoothDivisions > 1)
            {
                AppendSubdividedQuad(buffer, quad, smoothDivisions, smoothDivisions, foliageSurfaces);
            }
            else if (hasTopSmoothing && smoothDivisions > 1 && face is OctreeFace.Front or OctreeFace.Right)
            {
                AppendSubdividedQuad(buffer, quad, smoothDivisions, 1, foliageSurfaces);
            }
            else if (hasTopSmoothing && smoothDivisions > 1 && face is OctreeFace.Back or OctreeFace.Left)
            {
                AppendSubdividedQuad(buffer, quad, 1, smoothDivisions, foliageSurfaces);
            }
            else
            {
                AppendQuad(buffer, quad, foliageSurfaces);
            }
        }

        // Emit flat water/fluid surface cap over waterlogged/submerged sloped shoreline leaves
        // (depth-tested against Pass 1 sloped sand for a seamless organic shoreline with zero floating walls)
        if (!leaf.IsFluid
            && !string.IsNullOrWhiteSpace(leaf.Node.SubmergedFluidId)
            && registry is not null
            && registry.TryGetBlock(leaf.Node.SubmergedFluidId, out var subFluidDef)
            && subFluidDef.IsFluid)
        {
            var upProbe = center + (Vector3.UnitY * probeDist);
            bool hasFluidAbove = IsNeighborSameFluid(root, rootOrigin, rootSize, upProbe, subFluidDef.Id, externalNeighborSampler);
            if (!hasFluidAbove)
            {
                float recess = MathF.Min(OctreeBiomeTerrainGenerator.WaterSurfaceRecess, leaf.Size * 0.12f);
                float waterY = (leaf.Min.Y + leaf.Size) - recess;
                float minX = leaf.Min.X;
                float maxX = minX + leaf.Size;
                float minZ = leaf.Min.Z;
                float maxZ = minZ + leaf.Size;

                string fluidMatKey = LayeredTextureCompositor.ComposeKey(subFluidDef.Id, null, null, null, OctreeFace.Top);
                if (!buffers.TryGetValue(fluidMatKey, out var fluidBuf))
                {
                    fluidBuf = new MaterialBuffer { Opacity = subFluidDef.ParsedOpacity };
                    buffers[fluidMatKey] = fluidBuf;
                }

                var capQuad = new FaceQuad(
                    new Vector3(minX, waterY, minZ),
                    new Vector3(minX, waterY, maxZ),
                    new Vector3(maxX, waterY, maxZ),
                    new Vector3(maxX, waterY, minZ),
                    Vector3.UnitY,
                    Smooth: false,
                    OctreeFace.Top,
                    fluidMatKey,
                    subFluidDef.ParsedOpacity,
                    CoverIdForFoliage: null);
                AppendQuad(fluidBuf, capQuad, foliageSurfaces);
            }
        }
    }

    private static bool IsFaceFullyOccluded(
        EditableOctreeNode root,
        Vector3 rootOrigin,
        float rootSize,
        FaceQuad quad,
        OctreeFace neighborFace,
        int gridSamples,
        WorldContentRegistry? registry,
        Func<Vector3, bool>? externalSolidSampler,
        Func<Vector3, ExternalNeighborSample>? externalNeighborSampler)
    {
        Vector3 n = quad.FaceNormal;
        float eps = NeighborSampleEpsilon;
        int nSamples = Math.Clamp(gridSamples, 2, 8);

        for (int u = 0; u < nSamples; u++)
        {
            float fu = (u + 0.5f) / nSamples;
            for (int v = 0; v < nSamples; v++)
            {
                float fv = (v + 0.5f) / nSamples;
                Vector3 pt = Bilerp(quad.V0, quad.V1, quad.V2, quad.V3, fu, fv) + (n * eps);
                if (!SampleOpaqueOccludedAtPoint(root, rootOrigin, rootSize, pt, neighborFace, registry, externalSolidSampler, externalNeighborSampler))
                    return false;
            }
        }

        return true;
    }

    private static bool IsFluidFaceFullyOccluded(
        EditableOctreeNode root,
        Vector3 rootOrigin,
        float rootSize,
        FaceQuad quad,
        OctreeFace selfFace,
        OctreeFace neighborFace,
        string? fluidBlockId,
        float fluidSurfaceMaxY,
        int gridSamples,
        WorldContentRegistry? registry,
        Func<Vector3, bool>? externalSolidSampler,
        Func<Vector3, ExternalNeighborSample>? externalNeighborSampler)
    {
        Vector3 n = quad.FaceNormal;
        float eps = NeighborSampleEpsilon;
        int nSamples = Math.Clamp(gridSamples, 2, 8);

        for (int u = 0; u < nSamples; u++)
        {
            float fu = (u + 0.5f) / nSamples;
            for (int v = 0; v < nSamples; v++)
            {
                float fv = (v + 0.5f) / nSamples;
                Vector3 pt = Bilerp(quad.V0, quad.V1, quad.V2, quad.V3, fu, fv) + (n * eps);
                if (!IsNeighborOccludingFluid(root, rootOrigin, rootSize, pt, selfFace, neighborFace, fluidBlockId, fluidSurfaceMaxY, registry, externalSolidSampler, externalNeighborSampler))
                    return false;
            }
        }

        return true;
    }

    private static float ComputeFluidTopYForLevel(float minY, float size, string? blockId, byte fluidLevel, WorldContentRegistry? registry)
    {
        float fullTop = minY + size;
        if (fluidLevel == 0)
        {
            float recess = MathF.Min(OctreeBiomeTerrainGenerator.WaterSurfaceRecess, size * 0.12f);
            return fullTop - recess;
        }

        int maxLevel = 7;
        if (registry is not null && registry.TryGetBlock(blockId, out var fDef) && fDef.Fluid is not null)
            maxLevel = Math.Clamp(fDef.Fluid.MaxLevel, 1, 7);

        float ratio = Math.Clamp(fluidLevel / (maxLevel + 0.5f), 0.14f, 0.86f);
        return minY + (size * ratio);
    }

    private static float ComputeFluidTopY(SolidLeaf leaf, bool fluidHasFluidAbove, WorldContentRegistry? registry)
    {
        float fullTop = leaf.Min.Y + leaf.Size;
        if (!leaf.IsFluid || fluidHasFluidAbove)
            return fullTop;

        return ComputeFluidTopYForLevel(leaf.Min.Y, leaf.Size, leaf.Node.BlockId, leaf.Node.FluidLevel, registry);
    }

    private static float ComputeFluidCornerY(
        EditableOctreeNode root,
        Vector3 rootOrigin,
        float rootSize,
        SolidLeaf leaf,
        float cornerX,
        float cornerZ,
        float fallbackTopY,
        Func<Vector3, ExternalNeighborSample>? externalNeighborSampler,
        WorldContentRegistry? registry)
    {
        if (!leaf.IsFluid)
            return fallbackTopY;

        float probeY = leaf.Min.Y + (leaf.Size * 0.5f);
        float upY = leaf.Min.Y + leaf.Size + NeighborSampleEpsilon;
        float step = leaf.Size * 0.5f;

        float sumY = 0f;
        int count = 0;
        bool hasHigherFull = false;
        bool hasSource = false;

        // Symmetric 4-quadrant evaluation around (cornerX, cornerZ) so all adjacent fluid cells
        // (source or flowing, intra-chunk or cross-chunk) compute the exact same shared corner Y.
        ReadOnlySpan<(float Dx, float Dz)> offsets = [(-step, -step), (step, -step), (-step, step), (step, step)];
        for (int i = 0; i < offsets.Length; i++)
        {
            var samplePt = new Vector3(cornerX + offsets[i].Dx, probeY, cornerZ + offsets[i].Dz);
            var upPt = new Vector3(samplePt.X, upY, samplePt.Z);
            if (IsNeighborSameFluid(root, rootOrigin, rootSize, upPt, leaf.Node.BlockId, externalNeighborSampler))
            {
                hasHigherFull = true;
                break;
            }

            var nLeaf = FindLeafAtPoint(root, rootOrigin, rootSize, samplePt, out var nMin, out var nSize);
            if (nLeaf is not null)
            {
                if (nLeaf.LeafState == OctreeCellState.Solid)
                {
                    if (string.Equals(nLeaf.BlockId, leaf.Node.BlockId, StringComparison.OrdinalIgnoreCase))
                    {
                        if (nLeaf.FluidLevel == 0)
                        {
                            hasSource = true;
                        }
                        else
                        {
                            sumY += ComputeFluidTopYForLevel(nMin.Y, nSize, nLeaf.BlockId, nLeaf.FluidLevel, registry);
                            count++;
                        }
                    }
                    else if (string.Equals(nLeaf.SubmergedFluidId, leaf.Node.BlockId, StringComparison.OrdinalIgnoreCase))
                    {
                        hasSource = true;
                    }
                }
            }
            else if (externalNeighborSampler is not null)
            {
                var ext = externalNeighborSampler(samplePt);
                if (string.Equals(ext.BlockId, leaf.Node.BlockId, StringComparison.OrdinalIgnoreCase))
                {
                    if (ext.FluidLevel == 0)
                    {
                        hasSource = true;
                    }
                    else
                    {
                        sumY += ComputeFluidTopYForLevel(leaf.Min.Y, leaf.Size, ext.BlockId, ext.FluidLevel, registry);
                        count++;
                    }
                }
                else if (string.Equals(ext.SubmergedFluidId, leaf.Node.BlockId, StringComparison.OrdinalIgnoreCase))
                {
                    hasSource = true;
                }
            }
        }

        if (hasHigherFull)
            return leaf.Min.Y + leaf.Size;

        if (hasSource)
        {
            float recess = MathF.Min(OctreeBiomeTerrainGenerator.WaterSurfaceRecess, leaf.Size * 0.12f);
            return (leaf.Min.Y + leaf.Size) - recess;
        }

        return count > 0 ? (sumY / count) : fallbackTopY;
    }

    private static FaceQuad BuildFaceQuad(
        EditableOctreeNode root,
        Vector3 rootOrigin,
        float rootSize,
        SolidLeaf leaf,
        OctreeFace face,
        bool smooth,
        bool fluidHasFluidAbove,
        Func<Vector3, ExternalNeighborSample>? externalNeighborSampler,
        WorldContentRegistry? registry)
    {
        float minX = leaf.Min.X;
        float minY = leaf.Min.Y;
        float minZ = leaf.Min.Z;
        float maxX = minX + leaf.Size;
        float maxY = ComputeFluidTopY(leaf, fluidHasFluidAbove, registry);
        float maxZ = minZ + leaf.Size;

        float topLF = maxY;
        float topRF = maxY;
        float topLB = maxY;
        float topRB = maxY;
        if (leaf.IsFluid && !fluidHasFluidAbove)
        {
            topLF = ComputeFluidCornerY(root, rootOrigin, rootSize, leaf, minX, minZ, maxY, externalNeighborSampler, registry);
            topRF = ComputeFluidCornerY(root, rootOrigin, rootSize, leaf, maxX, minZ, maxY, externalNeighborSampler, registry);
            topLB = ComputeFluidCornerY(root, rootOrigin, rootSize, leaf, minX, maxZ, maxY, externalNeighborSampler, registry);
            topRB = ComputeFluidCornerY(root, rootOrigin, rootSize, leaf, maxX, maxZ, maxY, externalNeighborSampler, registry);
        }

        Vector3 Corner(OctreeCorner c)
        {
            var p = c switch
            {
                OctreeCorner.TopLeftFront => new Vector3(minX, topLF, minZ),
                OctreeCorner.TopRightFront => new Vector3(maxX, topRF, minZ),
                OctreeCorner.BottomLeftFront => new Vector3(minX, minY, minZ),
                OctreeCorner.BottomRightFront => new Vector3(maxX, minY, minZ),
                OctreeCorner.TopLeftBack => new Vector3(minX, topLB, maxZ),
                OctreeCorner.TopRightBack => new Vector3(maxX, topRB, maxZ),
                OctreeCorner.BottomLeftBack => new Vector3(minX, minY, maxZ),
                OctreeCorner.BottomRightBack => new Vector3(maxX, minY, maxZ),
                _ => Vector3.Zero,
            };

            return p + (leaf.Node.GetCornerDisplacement(c) * leaf.Size);
        }

        var offset = leaf.Node.GetFaceOffset(face) * leaf.Size;
        var n = GetFaceNormal(face);

        string material = ResolveMaterialKey(leaf.Node, face, registry);
        string? foliageCover = null;
        if (face == OctreeFace.Top
            && leaf.Opacity == VoxelOpacity.Opaque
            && !string.IsNullOrWhiteSpace(leaf.Node.CoverId)
            && registry is not null
            && registry.TryGetCover(leaf.Node.CoverId, out var cov)
            && cov.FoliageDensity > 0f
            && cov.Foliage.Count > 0)
        {
            foliageCover = cov.Id;
        }

        Vector3 v0, v1, v2, v3;
        switch (face)
        {
            case OctreeFace.Top:
                v0 = Corner(OctreeCorner.TopLeftFront);
                v1 = Corner(OctreeCorner.TopLeftBack);
                v2 = Corner(OctreeCorner.TopRightBack);
                v3 = Corner(OctreeCorner.TopRightFront);
                break;
            case OctreeFace.Bottom:
                v0 = Corner(OctreeCorner.BottomLeftFront);
                v1 = Corner(OctreeCorner.BottomRightFront);
                v2 = Corner(OctreeCorner.BottomRightBack);
                v3 = Corner(OctreeCorner.BottomLeftBack);
                break;
            case OctreeFace.Left:
                v0 = Corner(OctreeCorner.BottomLeftFront);
                v1 = Corner(OctreeCorner.BottomLeftBack);
                v2 = Corner(OctreeCorner.TopLeftBack);
                v3 = Corner(OctreeCorner.TopLeftFront);
                break;
            case OctreeFace.Right:
                v0 = Corner(OctreeCorner.BottomRightFront);
                v1 = Corner(OctreeCorner.TopRightFront);
                v2 = Corner(OctreeCorner.TopRightBack);
                v3 = Corner(OctreeCorner.BottomRightBack);
                break;
            case OctreeFace.Front:
                v0 = Corner(OctreeCorner.BottomLeftFront);
                v1 = Corner(OctreeCorner.TopLeftFront);
                v2 = Corner(OctreeCorner.TopRightFront);
                v3 = Corner(OctreeCorner.BottomRightFront);
                break;
            case OctreeFace.Back:
                v0 = Corner(OctreeCorner.BottomLeftBack);
                v1 = Corner(OctreeCorner.BottomRightBack);
                v2 = Corner(OctreeCorner.TopRightBack);
                v3 = Corner(OctreeCorner.TopLeftBack);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(face), face, "Unknown octree face.");
        }

        if (offset != 0f)
        {
            var push = n * offset;
            v0 += push;
            v1 += push;
            v2 += push;
            v3 += push;
        }

        return new FaceQuad(v0, v1, v2, v3, n, smooth, face, material, leaf.Opacity, foliageCover);
    }

    /// <summary>
    /// Computes multi-scale shader blend weights on exposed opaque Top faces:
    ///   1. Local surface feathering driven by Block/Cover YAML (`none` = 0m, `short` = 1-ring ~2m, `medium` = 2-ring ~4m seamless ramp).
    ///   2. Wide organic biome-border crossfading (~20-35m) driven by IBiomeWeightProvider without blurring sharp crafted/ore blocks.
    /// Vertical walls, cliffs, and non-featherable materials always remain crisp.
    /// </summary>
    private static FaceQuad AttachTopSpatialFeathering(
        EditableOctreeNode root,
        Vector3 rootOrigin,
        float rootSize,
        SolidLeaf leaf,
        FaceQuad quad,
        Func<Vector3, ExternalNeighborSample>? externalNeighborSampler,
        Func<Vector3, float, OctreeBiomeTerrainGenerator.BiomeSurfaceBlendSample>? biomeBlendSampler,
        WorldContentRegistry registry)
    {
        string selfMat = quad.Material;
        var selfFeather = registry.ResolveSurfaceFeatherFromMaterialKey(selfMat);
        bool selfAllowsBiomeBlend = registry.AllowsBiomeBlendFromMaterialKey(selfMat);

        if (selfFeather == SurfaceFeatherMode.None && !selfAllowsBiomeBlend)
            return quad;

        float step = leaf.Size;
        var center = leaf.Min + new Vector3(step * 0.5f);

        // --- Tier 1: Local Surface Feathering (none / short 1-ring / medium 2-ring) ---
        string? localBlendMat = null;
        float lw0 = 0f, lw1 = 0f, lw2 = 0f, lw3 = 0f;

        if (selfFeather != SurfaceFeatherMode.None)
        {
            string? matL = SampleNeighborSurfaceTopMaterial(root, rootOrigin, rootSize, center + new Vector3(-step, 0f, 0f), step, externalNeighborSampler, registry);
            string? matR = SampleNeighborSurfaceTopMaterial(root, rootOrigin, rootSize, center + new Vector3(step, 0f, 0f), step, externalNeighborSampler, registry);
            string? matF = SampleNeighborSurfaceTopMaterial(root, rootOrigin, rootSize, center + new Vector3(0f, 0f, -step), step, externalNeighborSampler, registry);
            string? matB = SampleNeighborSurfaceTopMaterial(root, rootOrigin, rootSize, center + new Vector3(0f, 0f, step), step, externalNeighborSampler, registry);

            bool sameL = string.Equals(matL, selfMat, StringComparison.Ordinal);
            bool sameR = string.Equals(matR, selfMat, StringComparison.Ordinal);
            bool sameF = string.Equals(matF, selfMat, StringComparison.Ordinal);
            bool sameB = string.Equals(matB, selfMat, StringComparison.Ordinal);

            // Ignore neighbors with feather: none so crafted blocks / ores stay crisp on both sides
            string? fMatL = (!sameL && matL is not null && registry.ResolveSurfaceFeatherFromMaterialKey(matL) != SurfaceFeatherMode.None) ? matL : null;
            string? fMatR = (!sameR && matR is not null && registry.ResolveSurfaceFeatherFromMaterialKey(matR) != SurfaceFeatherMode.None) ? matR : null;
            string? fMatF = (!sameF && matF is not null && registry.ResolveSurfaceFeatherFromMaterialKey(matF) != SurfaceFeatherMode.None) ? matF : null;
            string? fMatB = (!sameB && matB is not null && registry.ResolveSurfaceFeatherFromMaterialKey(matB) != SurfaceFeatherMode.None) ? matB : null;

            if (fMatL is not null || fMatR is not null || fMatF is not null || fMatB is not null)
            {
                localBlendMat = PickDominantCandidate(fMatL, fMatR, fMatF, fMatB);
                if (localBlendMat is not null)
                {
                    var neighborFeather = registry.ResolveSurfaceFeatherFromMaterialKey(localBlendMat);
                    var pairFeather = (SurfaceFeatherMode)Math.Min((int)selfFeather, (int)neighborFeather);

                    bool hitL = string.Equals(fMatL, localBlendMat, StringComparison.Ordinal);
                    bool hitR = string.Equals(fMatR, localBlendMat, StringComparison.Ordinal);
                    bool hitF = string.Equals(fMatF, localBlendMat, StringComparison.Ordinal);
                    bool hitB = string.Equals(fMatB, localBlendMat, StringComparison.Ordinal);

                    // Shared boundary edge is always 0.50f on both sides (pixel-exact symmetry).
                    // For Medium feathering, the opposite edge bordering a Ring-2 selfMat cell carries 0.22f
                    // so Ring 1 -> Ring 2 hands off continuously (0.50 -> 0.22 -> 0.00 across 2m per side).
                    const float ring2Weight = 0.22f;
                    bool extL = pairFeather == SurfaceFeatherMode.Medium && hitR && sameL;
                    bool extR = pairFeather == SurfaceFeatherMode.Medium && hitL && sameR;
                    bool extF = pairFeather == SurfaceFeatherMode.Medium && hitB && sameF;
                    bool extB = pairFeather == SurfaceFeatherMode.Medium && hitF && sameB;

                    lw0 = (hitL || hitF) ? 0.50f : ((extL || extF) ? ring2Weight : 0f);
                    lw1 = (hitL || hitB) ? 0.50f : ((extL || extB) ? ring2Weight : 0f);
                    lw2 = (hitR || hitB) ? 0.50f : ((extR || extB) ? ring2Weight : 0f);
                    lw3 = (hitR || hitF) ? 0.50f : ((extR || extF) ? ring2Weight : 0f);
                }
            }
            else if (selfFeather == SurfaceFeatherMode.Medium)
            {
                // Ring 2 check (only along directions where Ring 1 was selfMat, and only for Medium<->Medium pairs)
                float step2 = step * 2f;
                string? m2L = sameL ? SampleNeighborSurfaceTopMaterial(root, rootOrigin, rootSize, center + new Vector3(-step2, 0f, 0f), step, externalNeighborSampler, registry) : null;
                string? m2R = sameR ? SampleNeighborSurfaceTopMaterial(root, rootOrigin, rootSize, center + new Vector3(step2, 0f, 0f), step, externalNeighborSampler, registry) : null;
                string? m2F = sameF ? SampleNeighborSurfaceTopMaterial(root, rootOrigin, rootSize, center + new Vector3(0f, 0f, -step2), step, externalNeighborSampler, registry) : null;
                string? m2B = sameB ? SampleNeighborSurfaceTopMaterial(root, rootOrigin, rootSize, center + new Vector3(0f, 0f, step2), step, externalNeighborSampler, registry) : null;

                string? f2L = (m2L is not null && !string.Equals(m2L, selfMat, StringComparison.Ordinal) && registry.ResolveSurfaceFeatherFromMaterialKey(m2L) == SurfaceFeatherMode.Medium) ? m2L : null;
                string? f2R = (m2R is not null && !string.Equals(m2R, selfMat, StringComparison.Ordinal) && registry.ResolveSurfaceFeatherFromMaterialKey(m2R) == SurfaceFeatherMode.Medium) ? m2R : null;
                string? f2F = (m2F is not null && !string.Equals(m2F, selfMat, StringComparison.Ordinal) && registry.ResolveSurfaceFeatherFromMaterialKey(m2F) == SurfaceFeatherMode.Medium) ? m2F : null;
                string? f2B = (m2B is not null && !string.Equals(m2B, selfMat, StringComparison.Ordinal) && registry.ResolveSurfaceFeatherFromMaterialKey(m2B) == SurfaceFeatherMode.Medium) ? m2B : null;

                if (f2L is not null || f2R is not null || f2F is not null || f2B is not null)
                {
                    localBlendMat = PickDominantCandidate(f2L, f2R, f2F, f2B);
                    if (localBlendMat is not null)
                    {
                        const float ring2Weight = 0.22f;
                        bool hitL2 = string.Equals(f2L, localBlendMat, StringComparison.Ordinal);
                        bool hitR2 = string.Equals(f2R, localBlendMat, StringComparison.Ordinal);
                        bool hitF2 = string.Equals(f2F, localBlendMat, StringComparison.Ordinal);
                        bool hitB2 = string.Equals(f2B, localBlendMat, StringComparison.Ordinal);

                        lw0 = (hitL2 || hitF2) ? ring2Weight : 0f;
                        lw1 = (hitL2 || hitB2) ? ring2Weight : 0f;
                        lw2 = (hitR2 || hitB2) ? ring2Weight : 0f;
                        lw3 = (hitR2 || hitF2) ? ring2Weight : 0f;
                    }
                }
            }
        }

        // --- Tier 2: Wide Organic Biome-Border Crossfade (~20-35m) ---
        string? biomeBlendMat = null;
        string? secondaryCoverId = null;
        float biomeFoliageWeight = 0f;
        float bw0 = 0f, bw1 = 0f, bw2 = 0f, bw3 = 0f;

        if (selfAllowsBiomeBlend && biomeBlendSampler is not null)
        {
            var quadCenter = (quad.V0 + quad.V1 + quad.V2 + quad.V3) * 0.25f;
            float slope = ComputeQuadSlope(quad);
            var centerSample = biomeBlendSampler(quadCenter, slope);
            if (centerSample.BlendWeight > 0.002f
                && !string.IsNullOrWhiteSpace(centerSample.SecondaryTopMaterialKey)
                && !string.Equals(centerSample.SecondaryTopMaterialKey, selfMat, StringComparison.Ordinal)
                && registry.AllowsBiomeBlendFromMaterialKey(centerSample.SecondaryTopMaterialKey))
            {
                biomeBlendMat = centerSample.SecondaryTopMaterialKey;
                secondaryCoverId = centerSample.SecondaryCoverId;
                biomeFoliageWeight = centerSample.BlendWeight;

                // Sample per-corner weights for silky continuous interpolation across every quad in the border band
                bw0 = biomeBlendSampler(quad.V0, slope).BlendWeight;
                bw1 = biomeBlendSampler(quad.V1, slope).BlendWeight;
                bw2 = biomeBlendSampler(quad.V2, slope).BlendWeight;
                bw3 = biomeBlendSampler(quad.V3, slope).BlendWeight;
            }
        }

        // Combine local edge feathering + wide biome transition cleanly
        string? finalMat = localBlendMat;
        float w0 = lw0, w1 = lw1, w2 = lw2, w3 = lw3;

        if (biomeBlendMat is not null)
        {
            if (localBlendMat is null)
            {
                finalMat = biomeBlendMat;
                w0 = bw0; w1 = bw1; w2 = bw2; w3 = bw3;
            }
            else if (string.Equals(localBlendMat, biomeBlendMat, StringComparison.Ordinal))
            {
                // Exact same material transition: take max per corner so Ring 1 joins the wide biome ramp with ZERO step!
                w0 = MathF.Max(lw0, bw0);
                w1 = MathF.Max(lw1, bw1);
                w2 = MathF.Max(lw2, bw2);
                w3 = MathF.Max(lw3, bw3);
            }
            else
            {
                // Distinct local material (e.g. exposed rock or shoreline inside a biome border):
                // keep the stronger local edge right on the rock/shoreline, otherwise preserve the wide biome blend.
                float maxLocal = MathF.Max(MathF.Max(lw0, lw1), MathF.Max(lw2, lw3));
                float maxBiome = MathF.Max(MathF.Max(bw0, bw1), MathF.Max(bw2, bw3));
                if (maxBiome > maxLocal)
                {
                    finalMat = biomeBlendMat;
                    w0 = bw0; w1 = bw1; w2 = bw2; w3 = bw3;
                }
            }
        }

        if (finalMat is null && secondaryCoverId is null)
            return quad;

        return quad with
        {
            BlendMaterial = finalMat,
            BlendW0 = w0,
            BlendW1 = w1,
            BlendW2 = w2,
            BlendW3 = w3,
            SecondaryCoverIdForFoliage = secondaryCoverId,
            BiomeFoliageBlendWeight = biomeFoliageWeight,
        };
    }

    private static string? PickDominantCandidate(string? c0, string? c1, string? c2, string? c3)
    {
        string? best = null;
        int bestCount = 0;

        void Consider(string? candidate)
        {
            if (candidate is null)
                return;
            int count = 0;
            if (string.Equals(c0, candidate, StringComparison.Ordinal)) count++;
            if (string.Equals(c1, candidate, StringComparison.Ordinal)) count++;
            if (string.Equals(c2, candidate, StringComparison.Ordinal)) count++;
            if (string.Equals(c3, candidate, StringComparison.Ordinal)) count++;

            if (count > bestCount || (count == bestCount && (best is null || string.CompareOrdinal(candidate, best) < 0)))
            {
                bestCount = count;
                best = candidate;
            }
        }

        Consider(c0);
        Consider(c1);
        Consider(c2);
        Consider(c3);
        return best;
    }

    private static float ComputeQuadSlope(FaceQuad quad)
    {
        var raw = Vector3.Cross(quad.V1 - quad.V0, quad.V2 - quad.V0)
                + Vector3.Cross(quad.V2 - quad.V0, quad.V3 - quad.V0);
        float lenSq = raw.LengthSquared();
        if (lenSq < 1e-8f)
            return 0f;
        var n = raw / MathF.Sqrt(lenSq);
        if (n.Y < 0f) n = -n;
        float horiz = MathF.Sqrt(MathF.Max(0f, (n.X * n.X) + (n.Z * n.Z)));
        return horiz / MathF.Max(n.Y, 0.08f);
    }

    private static string? SampleNeighborSurfaceTopMaterial(
        EditableOctreeNode root,
        Vector3 rootOrigin,
        float rootSize,
        Vector3 probe,
        float step,
        Func<Vector3, ExternalNeighborSample>? externalNeighborSampler,
        WorldContentRegistry registry)
    {
        // Check same Y first, then +step (slope rising), then -step (slope descending)
        ReadOnlySpan<float> yOffsets = [0f, step, -step];
        for (int i = 0; i < yOffsets.Length; i++)
        {
            var pt = new Vector3(probe.X, probe.Y + yOffsets[i], probe.Z);
            var leaf = FindLeafAtPoint(root, rootOrigin, rootSize, pt);
            if (leaf is null)
            {
                if (externalNeighborSampler is not null)
                {
                    var ext = externalNeighborSampler(pt);
                    if (!string.IsNullOrWhiteSpace(ext.TopMaterialKey))
                        return ext.TopMaterialKey;
                }
                continue;
            }

            if (leaf.LeafState != OctreeCellState.Solid)
                continue;
            if (!registry.IsOpaqueBlock(leaf.BlockId))
                continue;

            return ResolveMaterialKey(leaf, OctreeFace.Top, registry);
        }

        return null;
    }

    private static string ResolveMaterialKey(EditableOctreeNode node, OctreeFace face, WorldContentRegistry? registry)
    {
        if (registry is not null && !string.IsNullOrWhiteSpace(node.BlockId) && registry.TryGetBlock(node.BlockId, out _))
        {
            // Respect per-face Sauerbraten paint override if explicitly painted to a different block ID
            var facePaint = node.GetFaceMaterial(face);
            string baseId = (!string.IsNullOrWhiteSpace(facePaint)
                             && !string.Equals(facePaint, node.BlockId, StringComparison.OrdinalIgnoreCase)
                             && registry.TryGetBlock(facePaint, out _))
                ? facePaint
                : node.BlockId!;

            return LayeredTextureCompositor.ComposeKey(baseId, node.ResourceId, node.CoverId, node.EffectId, face);
        }

        string baseMaterial = node.GetFaceMaterial(face) ?? "default";
        return ComposeMaterialVariantKey(baseMaterial, face);
    }

    private static void AppendQuad(
        MaterialBuffer buffer,
        FaceQuad quad,
        List<FoliageSurfaceTriangle> foliageSurfaces)
    {
        var uv0 = ComputeWorldUv(quad.Face, quad.V0);
        var uv1 = ComputeWorldUv(quad.Face, quad.V1);
        var uv2 = ComputeWorldUv(quad.Face, quad.V2);
        var uv3 = ComputeWorldUv(quad.Face, quad.V3);

        int i0 = AddVertex(buffer, quad.V0, uv0, quad, quad.BlendW0, quad.Ao0);
        int i1 = AddVertex(buffer, quad.V1, uv1, quad, quad.BlendW1, quad.Ao1);
        int i2 = AddVertex(buffer, quad.V2, uv2, quad, quad.BlendW2, quad.Ao2);
        int i3 = AddVertex(buffer, quad.V3, uv3, quad, quad.BlendW3, quad.Ao3);

        float diagAScore = TriangleAlignmentScore(quad.V0, quad.V1, quad.V2, quad.FaceNormal)
                         + TriangleAlignmentScore(quad.V0, quad.V2, quad.V3, quad.FaceNormal);
        float diagBScore = TriangleAlignmentScore(quad.V1, quad.V2, quad.V3, quad.FaceNormal)
                         + TriangleAlignmentScore(quad.V1, quad.V3, quad.V0, quad.FaceNormal);

        if (diagBScore > diagAScore)
        {
            AppendTriangleOriented(buffer, i1, i2, i3, quad.V1, quad.V2, quad.V3, quad.FaceNormal, quad.Smooth, quad.CoverIdForFoliage, quad.SecondaryCoverIdForFoliage, quad.BiomeFoliageBlendWeight, foliageSurfaces);
            AppendTriangleOriented(buffer, i1, i3, i0, quad.V1, quad.V3, quad.V0, quad.FaceNormal, quad.Smooth, quad.CoverIdForFoliage, quad.SecondaryCoverIdForFoliage, quad.BiomeFoliageBlendWeight, foliageSurfaces);
        }
        else
        {
            AppendTriangleOriented(buffer, i0, i1, i2, quad.V0, quad.V1, quad.V2, quad.FaceNormal, quad.Smooth, quad.CoverIdForFoliage, quad.SecondaryCoverIdForFoliage, quad.BiomeFoliageBlendWeight, foliageSurfaces);
            AppendTriangleOriented(buffer, i0, i2, i3, quad.V0, quad.V2, quad.V3, quad.FaceNormal, quad.Smooth, quad.CoverIdForFoliage, quad.SecondaryCoverIdForFoliage, quad.BiomeFoliageBlendWeight, foliageSurfaces);
        }
    }

    private static void AppendTriangleOriented(
        MaterialBuffer buffer,
        int ia,
        int ib,
        int ic,
        Vector3 a,
        Vector3 b,
        Vector3 c,
        Vector3 expectedNormal,
        bool smooth,
        string? coverIdForFoliage,
        string? secondaryCoverIdForFoliage,
        float biomeFoliageBlendWeight,
        List<FoliageSurfaceTriangle> foliageSurfaces)
    {
        var raw = Vector3.Cross(b - a, c - a);
        float lenSq = raw.LengthSquared();
        if (lenSq > 1e-10f && Vector3.Dot(raw, expectedNormal) < 0f)
        {
            (ib, ic) = (ic, ib);
            (b, c) = (c, b);
            raw = -raw;
        }

        buffer.Indices.Add(ia);
        buffer.Indices.Add(ib);
        buffer.Indices.Add(ic);

        if (smooth)
        {
            var contrib = lenSq > 1e-10f ? raw : expectedNormal;
            buffer.NormalAccumulator[ia] += contrib;
            buffer.NormalAccumulator[ib] += contrib;
            buffer.NormalAccumulator[ic] += contrib;

            // Also accumulate into position-keyed smooth normal table so boundary feather quads
            // (which cannot weld vertex blend attributes across different BlendMaterials) still get silky-smooth normals!
            AccumulateSharedNormal(buffer, a, contrib);
            AccumulateSharedNormal(buffer, b, contrib);
            AccumulateSharedNormal(buffer, c, contrib);
        }

        if ((coverIdForFoliage is not null || (secondaryCoverIdForFoliage is not null && biomeFoliageBlendWeight > 0.02f)) && lenSq > 1e-6f)
        {
            var triNormal = Vector3.Normalize(raw);
            if (triNormal.Y > 0.68f)
            {
                foliageSurfaces.Add(new FoliageSurfaceTriangle(
                    a, b, c, triNormal,
                    coverIdForFoliage,
                    secondaryCoverIdForFoliage,
                    biomeFoliageBlendWeight));
            }
        }
    }

    private static float TriangleAlignmentScore(Vector3 a, Vector3 b, Vector3 c, Vector3 expectedNormal)
    {
        var raw = Vector3.Cross(b - a, c - a);
        if (raw.LengthSquared() < 1e-10f)
            return -1f;

        var n = Vector3.Normalize(raw);
        return Vector3.Dot(n, expectedNormal);
    }

    private static void AppendSubdividedQuad(
        MaterialBuffer buffer,
        FaceQuad sourceQuad,
        int divisionsU,
        int divisionsV,
        List<FoliageSurfaceTriangle> foliageSurfaces)
    {
        if (divisionsU <= 1 && divisionsV <= 1)
        {
            AppendQuad(buffer, sourceQuad, foliageSurfaces);
            return;
        }

        for (int x = 0; x < divisionsU; x++)
        {
            float u0 = (float)x / divisionsU;
            float u1 = (float)(x + 1) / divisionsU;

            for (int y = 0; y < divisionsV; y++)
            {
                float v0 = (float)y / divisionsV;
                float v1 = (float)(y + 1) / divisionsV;

                var q0 = Bilerp(sourceQuad.V0, sourceQuad.V1, sourceQuad.V2, sourceQuad.V3, u0, v0);
                var q1 = Bilerp(sourceQuad.V0, sourceQuad.V1, sourceQuad.V2, sourceQuad.V3, u0, v1);
                var q2 = Bilerp(sourceQuad.V0, sourceQuad.V1, sourceQuad.V2, sourceQuad.V3, u1, v1);
                var q3 = Bilerp(sourceQuad.V0, sourceQuad.V1, sourceQuad.V2, sourceQuad.V3, u1, v0);

                float w0 = BilerpScalar(sourceQuad.BlendW0, sourceQuad.BlendW1, sourceQuad.BlendW2, sourceQuad.BlendW3, u0, v0);
                float w1 = BilerpScalar(sourceQuad.BlendW0, sourceQuad.BlendW1, sourceQuad.BlendW2, sourceQuad.BlendW3, u0, v1);
                float w2 = BilerpScalar(sourceQuad.BlendW0, sourceQuad.BlendW1, sourceQuad.BlendW2, sourceQuad.BlendW3, u1, v1);
                float w3 = BilerpScalar(sourceQuad.BlendW0, sourceQuad.BlendW1, sourceQuad.BlendW2, sourceQuad.BlendW3, u1, v0);

                float ao0 = BilerpScalar(sourceQuad.Ao0, sourceQuad.Ao1, sourceQuad.Ao2, sourceQuad.Ao3, u0, v0);
                float ao1 = BilerpScalar(sourceQuad.Ao0, sourceQuad.Ao1, sourceQuad.Ao2, sourceQuad.Ao3, u0, v1);
                float ao2 = BilerpScalar(sourceQuad.Ao0, sourceQuad.Ao1, sourceQuad.Ao2, sourceQuad.Ao3, u1, v1);
                float ao3 = BilerpScalar(sourceQuad.Ao0, sourceQuad.Ao1, sourceQuad.Ao2, sourceQuad.Ao3, u1, v0);

                var subQuad = new FaceQuad(
                    q0, q1, q2, q3,
                    sourceQuad.FaceNormal,
                    sourceQuad.Smooth,
                    sourceQuad.Face,
                    sourceQuad.Material,
                    sourceQuad.Opacity,
                    sourceQuad.CoverIdForFoliage,
                    sourceQuad.BlendMaterial,
                    w0, w1, w2, w3,
                    sourceQuad.SecondaryCoverIdForFoliage,
                    sourceQuad.BiomeFoliageBlendWeight,
                    ao0, ao1, ao2, ao3);
                AppendQuad(buffer, subQuad, foliageSurfaces);
            }
        }
    }

    private static float BilerpScalar(float v0, float v1, float v2, float v3, float u, float v)
    {
        float a = v0 + ((v3 - v0) * u);
        float b = v1 + ((v2 - v1) * u);
        return a + ((b - a) * v);
    }

    private static void AccumulateSharedNormal(MaterialBuffer buffer, Vector3 pos, Vector3 contrib)
    {
        var key = QuantizePos(pos);
        if (buffer.SharedSmoothNormalByPos.TryGetValue(key, out var cur))
            buffer.SharedSmoothNormalByPos[key] = cur + contrib;
        else
            buffer.SharedSmoothNormalByPos[key] = contrib;
    }

    private static int AddVertex(MaterialBuffer buffer, Vector3 position, Vector2 uv, FaceQuad quad, float blendWeight, float ao)
    {
        bool canWeld = quad.Smooth && quad.BlendMaterial is null;
        if (canWeld)
        {
            var key = QuantizePos(position);
            if (buffer.SmoothVertexIndexByPos.TryGetValue(key, out int existing))
            {
                if (ao < buffer.VertexAo[existing])
                    buffer.VertexAo[existing] = ao;
                return existing;
            }

            int index = buffer.Vertices.Count;
            buffer.Vertices.Add(position);
            buffer.UVs.Add(uv);
            buffer.Normals.Add(quad.FaceNormal);
            buffer.BlendMaterials.Add(null);
            buffer.BlendWeights.Add(0f);
            buffer.VertexAo.Add(ao);
            buffer.NormalAccumulator.Add(Vector3.Zero);
            buffer.SmoothVertexIndexByPos[key] = index;
            return index;
        }

        int hardIndex = buffer.Vertices.Count;
        buffer.Vertices.Add(position);
        buffer.UVs.Add(uv);
        buffer.Normals.Add(quad.FaceNormal);
        buffer.BlendMaterials.Add(quad.BlendMaterial);
        buffer.BlendWeights.Add(blendWeight);
        buffer.VertexAo.Add(ao);
        buffer.NormalAccumulator.Add(Vector3.Zero);
        return hardIndex;
    }

    /// <summary>
    /// Computes classic 4-neighbor octree corner ambient occlusion (1.0 / 0.84 / 0.68 / 0.54) for each
    /// vertex of an exposed face, giving stepped terrain slopes, overhangs, and voxel models crisp crevice depth.
    /// </summary>
    private static FaceQuad AttachFaceVertexAo(
        EditableOctreeNode root,
        Vector3 rootOrigin,
        float rootSize,
        SolidLeaf leaf,
        FaceQuad quad,
        Func<Vector3, bool>? externalSolidSampler,
        Func<Vector3, ExternalNeighborSample>? externalNeighborSampler,
        WorldContentRegistry? registry)
    {
        var n = quad.FaceNormal;
        float probeDist = MathF.Max(leaf.Size * 0.38f, 0.08f);
        var center = (quad.V0 + quad.V1 + quad.V2 + quad.V3) * 0.25f;

        // Build two orthogonal axes in the face plane
        Vector3 axisU, axisV;
        if (MathF.Abs(n.Y) > 0.5f)
        {
            axisU = Vector3.UnitX;
            axisV = Vector3.UnitZ;
        }
        else if (MathF.Abs(n.X) > 0.5f)
        {
            axisU = Vector3.UnitY;
            axisV = Vector3.UnitZ;
        }
        else
        {
            axisU = Vector3.UnitX;
            axisV = Vector3.UnitY;
        }

        bool IsOpaqueOccluder(Vector3 p)
        {
            if (p.X >= rootOrigin.X && p.Y >= rootOrigin.Y && p.Z >= rootOrigin.Z &&
                p.X < rootOrigin.X + rootSize && p.Y < rootOrigin.Y + rootSize && p.Z < rootOrigin.Z + rootSize)
            {
                var found = FindLeafAtPoint(root, rootOrigin, rootSize, p);
                if (found is null || !found.IsFullOpaqueCube)
                    return false;
                if (registry is not null && registry.TryGetBlock(found.BlockId, out var blk))
                    return blk.ParsedOpacity == VoxelOpacity.Opaque;
                return true;
            }

            if (externalNeighborSampler is not null)
            {
                var ext = externalNeighborSampler(p);
                return ext.IsOpaqueFlush;
            }
            return externalSolidSampler is not null && externalSolidSampler(p);
        }

        float ComputeCornerAo(Vector3 cornerPos)
        {
            var delta = cornerPos - center;
            float su = Vector3.Dot(delta, axisU) >= 0f ? 1f : -1f;
            float sv = Vector3.Dot(delta, axisV) >= 0f ? 1f : -1f;

            var baseOut = cornerPos + (n * probeDist);
            bool s1 = IsOpaqueOccluder(baseOut + (axisU * (su * probeDist)));
            bool s2 = IsOpaqueOccluder(baseOut + (axisV * (sv * probeDist)));
            int occ;
            if (s1 && s2)
            {
                occ = 3;
            }
            else
            {
                bool cr = IsOpaqueOccluder(baseOut + (axisU * (su * probeDist)) + (axisV * (sv * probeDist)));
                occ = (s1 ? 1 : 0) + (s2 ? 1 : 0) + (cr ? 1 : 0);
            }

            return occ switch
            {
                0 => 1.00f,
                1 => 0.85f,
                2 => 0.70f,
                _ => 0.56f,
            };
        }

        return quad with
        {
            Ao0 = ComputeCornerAo(quad.V0),
            Ao1 = ComputeCornerAo(quad.V1),
            Ao2 = ComputeCornerAo(quad.V2),
            Ao3 = ComputeCornerAo(quad.V3),
        };
    }

    private static void FinalizeNormals(MaterialBuffer buffer)
    {
        bool hasShared = buffer.SharedSmoothNormalByPos.Count > 0;
        for (int i = 0; i < buffer.Normals.Count; i++)
        {
            var accum = buffer.NormalAccumulator[i];
            if (accum.LengthSquared() > 1e-8f)
            {
                if (hasShared && buffer.BlendMaterials[i] is not null
                    && buffer.SharedSmoothNormalByPos.TryGetValue(QuantizePos(buffer.Vertices[i]), out var shared)
                    && shared.LengthSquared() > 1e-8f)
                {
                    buffer.Normals[i] = Vector3.Normalize(shared);
                }
                else
                {
                    buffer.Normals[i] = Vector3.Normalize(accum);
                }
            }
            else
            {
                var n = buffer.Normals[i];
                buffer.Normals[i] = n.LengthSquared() > 1e-8f ? Vector3.Normalize(n) : Vector3.UnitY;
            }
        }
    }

    private static QuantizedPos QuantizePos(Vector3 v)
    {
        const float q = 4096f;
        int x = (int)MathF.Round(v.X * q, MidpointRounding.AwayFromZero);
        int y = (int)MathF.Round(v.Y * q, MidpointRounding.AwayFromZero);
        int z = (int)MathF.Round(v.Z * q, MidpointRounding.AwayFromZero);
        return new QuantizedPos(x, y, z);
    }

    private static Vector2 ComputeWorldUv(OctreeFace face, Vector3 p) => face switch
    {
        OctreeFace.Top => new Vector2(p.X, p.Z),
        OctreeFace.Bottom => new Vector2(p.X, p.Z),
        OctreeFace.Left => new Vector2(p.Z, -p.Y),
        OctreeFace.Right => new Vector2(p.Z, -p.Y),
        OctreeFace.Front => new Vector2(p.X, -p.Y),
        OctreeFace.Back => new Vector2(p.X, -p.Y),
        _ => Vector2.Zero,
    };

    private static string ComposeMaterialVariantKey(string materialId, OctreeFace face)
    {
        var baseId = string.IsNullOrWhiteSpace(materialId) ? "default" : materialId.Trim();
        var variant = face switch
        {
            OctreeFace.Top => "top",
            OctreeFace.Bottom => "bottom",
            _ => "sides",
        };
        return string.Concat(baseId, MaterialVariantSeparator, variant);
    }

    private static Vector3 Bilerp(Vector3 v0, Vector3 v1, Vector3 v2, Vector3 v3, float u, float v)
    {
        var a = Vector3.Lerp(v0, v3, u);
        var b = Vector3.Lerp(v1, v2, u);
        return Vector3.Lerp(a, b, v);
    }

    private static bool HasTopCornerSmoothing(EditableOctreeNode node)
    {
        static bool IsNonZero(Vector3 v) => v.LengthSquared() > 1e-8f;
        return IsNonZero(node.GetCornerDisplacement(OctreeCorner.TopLeftFront))
            || IsNonZero(node.GetCornerDisplacement(OctreeCorner.TopRightFront))
            || IsNonZero(node.GetCornerDisplacement(OctreeCorner.TopLeftBack))
            || IsNonZero(node.GetCornerDisplacement(OctreeCorner.TopRightBack));
    }

    private static Vector3 GetFaceNormal(OctreeFace face) => face switch
    {
        OctreeFace.Top => Vector3.UnitY,
        OctreeFace.Bottom => -Vector3.UnitY,
        OctreeFace.Left => -Vector3.UnitX,
        OctreeFace.Right => Vector3.UnitX,
        OctreeFace.Front => -Vector3.UnitZ,
        OctreeFace.Back => Vector3.UnitZ,
        _ => Vector3.UnitY,
    };

    private static OctreeFace GetOppositeFace(OctreeFace face) => face switch
    {
        OctreeFace.Top => OctreeFace.Bottom,
        OctreeFace.Bottom => OctreeFace.Top,
        OctreeFace.Left => OctreeFace.Right,
        OctreeFace.Right => OctreeFace.Left,
        OctreeFace.Front => OctreeFace.Back,
        OctreeFace.Back => OctreeFace.Front,
        _ => OctreeFace.Bottom,
    };

    private static EditableOctreeNode? FindLeafAtPoint(EditableOctreeNode root, Vector3 origin, float size, Vector3 p)
        => FindLeafAtPoint(root, origin, size, p, out _, out _);

    private static EditableOctreeNode? FindLeafAtPoint(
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

    private static bool SampleOpaqueOccludedAtPoint(
        EditableOctreeNode root,
        Vector3 origin,
        float size,
        Vector3 p,
        OctreeFace neighborContactFace,
        WorldContentRegistry? registry,
        Func<Vector3, bool>? externalSolidSampler,
        Func<Vector3, ExternalNeighborSample>? externalNeighborSampler)
    {
        var leaf = FindLeafAtPoint(root, origin, size, p);
        if (leaf is null)
        {
            if (externalNeighborSampler is not null)
                return externalNeighborSampler(p).IsOpaqueFlush;
            return externalSolidSampler?.Invoke(p) ?? false;
        }

        if (!leaf.IsFaceFlushOpaque(neighborContactFace))
            return false;

        if (registry is not null && !registry.IsOpaqueBlock(leaf.BlockId))
            return false;

        return true;
    }

    private static bool IsNeighborOccludingFluid(
        EditableOctreeNode root,
        Vector3 origin,
        float size,
        Vector3 p,
        OctreeFace selfFace,
        OctreeFace neighborContactFace,
        string? fluidBlockId,
        float fluidSurfaceMaxY,
        WorldContentRegistry? registry,
        Func<Vector3, bool>? externalSolidSampler,
        Func<Vector3, ExternalNeighborSample>? externalNeighborSampler)
    {
        var leaf = FindLeafAtPoint(root, origin, size, p, out var nMin, out var nSize);
        if (leaf is null)
        {
            if (externalNeighborSampler is not null)
            {
                var ext = externalNeighborSampler(p);
                return ext.IsOpaqueFlush
                    || string.Equals(ext.BlockId, fluidBlockId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(ext.SubmergedFluidId, fluidBlockId, StringComparison.OrdinalIgnoreCase);
            }
            return externalSolidSampler?.Invoke(p) ?? false;
        }

        if (leaf.LeafState != OctreeCellState.Solid)
            return false;

        if (!string.IsNullOrWhiteSpace(fluidBlockId)
            && (string.Equals(leaf.BlockId, fluidBlockId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(leaf.SubmergedFluidId, fluidBlockId, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        bool isOpaque = registry is null || registry.IsOpaqueBlock(leaf.BlockId);
        if (!isOpaque)
            return false;

        // Fluid resting directly on opaque terrain (even sloped seabed!) never needs an interior bottom sheet
        if (selfFace == OctreeFace.Bottom)
            return true;

        if (leaf.IsFaceFlushOpaque(neighborContactFace))
            return true;

        // For horizontal fluid side faces against sloped shoreline terrain: if the solid face's two top corners
        // along the shared contact edge are both at or above the fluid's recessed top surface, the solid hides it cleanly.
        if (selfFace is OctreeFace.Left or OctreeFace.Right or OctreeFace.Front or OctreeFace.Back
            && leaf.GetFaceOffset(neighborContactFace) >= -1e-4f)
        {
            (OctreeCorner cA, OctreeCorner cB) = neighborContactFace switch
            {
                OctreeFace.Left => (OctreeCorner.TopLeftFront, OctreeCorner.TopLeftBack),
                OctreeFace.Right => (OctreeCorner.TopRightFront, OctreeCorner.TopRightBack),
                OctreeFace.Front => (OctreeCorner.TopLeftFront, OctreeCorner.TopRightFront),
                OctreeFace.Back => (OctreeCorner.TopLeftBack, OctreeCorner.TopRightBack),
                _ => (OctreeCorner.TopLeftFront, OctreeCorner.TopRightFront),
            };
            float topA = (nMin.Y + nSize) + (leaf.GetCornerDisplacement(cA).Y * nSize);
            float topB = (nMin.Y + nSize) + (leaf.GetCornerDisplacement(cB).Y * nSize);
            if (topA >= fluidSurfaceMaxY - 0.01f && topB >= fluidSurfaceMaxY - 0.01f)
                return true;
        }

        return false;
    }

    private static bool IsNeighborSameFluid(
        EditableOctreeNode root,
        Vector3 origin,
        float size,
        Vector3 p,
        string? fluidBlockId,
        Func<Vector3, ExternalNeighborSample>? externalNeighborSampler)
    {
        if (string.IsNullOrWhiteSpace(fluidBlockId))
            return false;

        var leaf = FindLeafAtPoint(root, origin, size, p);
        if (leaf is null)
        {
            if (externalNeighborSampler is null)
                return false;
            var ext = externalNeighborSampler(p);
            return string.Equals(ext.BlockId, fluidBlockId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext.SubmergedFluidId, fluidBlockId, StringComparison.OrdinalIgnoreCase);
        }

        return leaf.LeafState == OctreeCellState.Solid
            && (string.Equals(leaf.BlockId, fluidBlockId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(leaf.SubmergedFluidId, fluidBlockId, StringComparison.OrdinalIgnoreCase));
    }
}
