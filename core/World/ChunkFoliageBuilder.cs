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

namespace LunarRay.Core.World;

public sealed class FoliageMeshData
{
    public List<Vector3> Vertices { get; } = new(128);
    public List<Vector3> Normals { get; } = new(128);
    public List<Vector2> UVs { get; } = new(128);
    public List<int> Indices { get; } = new(192);
}

/// <summary>
/// Builds deterministic crossed-quad billboard foliage meshes (grass tufts & flowers)
/// directly on top of a chunk's meshed surface triangles, copying terrain normals so lighting blends seamlessly.
/// </summary>
public static class ChunkFoliageBuilder
{
    public static Dictionary<string, FoliageMeshData> BuildFromSurfaces(
        IReadOnlyList<FoliageSurfaceTriangle> surfaces,
        WorldContentRegistry registry,
        int worldSeed,
        float densityMultiplier = 1f)
    {
        var result = new Dictionary<string, FoliageMeshData>(StringComparer.OrdinalIgnoreCase);
        if (surfaces is null || surfaces.Count == 0 || registry is null || densityMultiplier <= 0.01f)
            return result;

        float clampedMult = Math.Clamp(densityMultiplier, 0.05f, 3f);

        for (int i = 0; i < surfaces.Count; i++)
        {
            var tri = surfaces[i];
            CoverDefinition? primaryCover = null;
            if (!string.IsNullOrWhiteSpace(tri.CoverId) && registry.TryGetCover(tri.CoverId, out var cA) && cA.Foliage.Count > 0 && cA.FoliageDensity > 0f)
                primaryCover = cA;

            CoverDefinition? secondaryCover = null;
            if (!string.IsNullOrWhiteSpace(tri.SecondaryCoverId) && registry.TryGetCover(tri.SecondaryCoverId, out var cB) && cB.Foliage.Count > 0 && cB.FoliageDensity > 0f)
                secondaryCover = cB;

            if (primaryCover is null && secondaryCover is null)
                continue;

            float bw = Math.Clamp(tri.BiomeBlendWeight, 0f, 0.50f);
            float dA = primaryCover?.FoliageDensity ?? 0f;
            float dB = secondaryCover?.FoliageDensity ?? 0f;
            float blendedDensity = (dA * (1f - bw)) + (dB * bw);
            if (blendedDensity <= 0.005f)
                continue;

            // Compute triangle area so large coarse triangles scatter proportionally more tufts
            float area = Vector3.Cross(tri.V1 - tri.V0, tri.V2 - tri.V0).Length() * 0.5f;
            if (area < 0.06f)
                continue;

            var centroid = (tri.V0 + tri.V1 + tri.V2) * (1f / 3f);
            uint baseHash = HashPos(centroid, worldSeed);

            // Expected tuft count on this triangle (each 1x1 block top has 2 triangles of area ~0.5)
            float expected = area * blendedDensity * 2.0f * clampedMult;
            int count = (int)MathF.Floor(expected);
            float frac = expected - count;
            if (HashTo01(baseHash ^ 0x9E3779B9u) < frac)
                count++;

            // Probability of picking secondary biome foliage for each tuft (exact 50/50 split at biome border when densities match)
            float weightA = dA * (1f - bw);
            float weightB = dB * bw;
            float secondaryPickChance = (weightA + weightB) > 1e-5f ? (weightB / (weightA + weightB)) : 0f;

            count = Math.Min(count, 6);
            for (int t = 0; t < count; t++)
            {
                uint h = Mix(baseHash ^ (uint)(t * 0x45D9F3B + 17));
                float r1 = HashTo01(h);
                float r2 = HashTo01(Mix(h ^ 0x1B873593u));

                // Uniform random point inside triangle via folded barycentric coordinates
                if (r1 + r2 > 1f)
                {
                    r1 = 1f - r1;
                    r2 = 1f - r2;
                }
                float r0 = 1f - r1 - r2;
                var pos = (tri.V0 * r0) + (tri.V1 * r1) + (tri.V2 * r2);

                // Sink root slightly (-0.03) so roots never float on angled slopes
                pos.Y -= 0.03f;

                var chosenCover = (secondaryCover is not null && (primaryCover is null || HashTo01(Mix(h ^ 0x517CC1B7u)) < secondaryPickChance))
                    ? secondaryCover
                    : primaryCover!;

                var entry = PickWeighted(chosenCover.Foliage, HashTo01(Mix(h ^ 0x85EBCA6Bu)));
                string? resolvedTex = entry?.ResolveTexture();
                if (entry is null || string.IsNullOrWhiteSpace(resolvedTex))
                    continue;

                float scaleT = HashTo01(Mix(h ^ 0xC2B2AE35u));
                float scale = entry.MinScale + ((entry.MaxScale - entry.MinScale) * scaleT);
                float yaw = HashTo01(Mix(h ^ 0x27D4EB2Fu)) * MathF.PI * 2f;

                if (!result.TryGetValue(resolvedTex, out var buffer))
                {
                    buffer = new FoliageMeshData();
                    result[resolvedTex] = buffer;
                }

                EmitCrossedBillboard(buffer, pos, tri.Normal, scale, yaw);
            }
        }

        return result;
    }

    private static void EmitCrossedBillboard(FoliageMeshData buffer, Vector3 rootPos, Vector3 terrainNormal, float scale, float yaw)
    {
        float halfW = 0.42f * scale;
        float height = 0.82f * scale;

        // Two intersecting quads at 90 degrees around random yaw
        EmitQuad(buffer, rootPos, terrainNormal, halfW, height, yaw);
        EmitQuad(buffer, rootPos, terrainNormal, halfW, height, yaw + (MathF.PI * 0.5f));
    }

    private static void EmitQuad(FoliageMeshData buffer, Vector3 rootPos, Vector3 normal, float halfW, float height, float angleRad)
    {
        float cos = MathF.Cos(angleRad);
        float sin = MathF.Sin(angleRad);
        var right = new Vector3(cos * halfW, 0f, sin * halfW);
        var up = new Vector3(0f, height, 0f);

        int baseIdx = buffer.Vertices.Count;
        var b0 = rootPos - right;
        var b1 = rootPos + right;
        var t1 = b1 + up;
        var t0 = b0 + up;

        buffer.Vertices.Add(b0);
        buffer.Vertices.Add(b1);
        buffer.Vertices.Add(t1);
        buffer.Vertices.Add(t0);

        // Copy terrain surface normal onto all 4 vertices so cards blend seamlessly with lit hills
        buffer.Normals.Add(normal);
        buffer.Normals.Add(normal);
        buffer.Normals.Add(normal);
        buffer.Normals.Add(normal);

        // uv.y = 1 at root, 0 at tip (matches Raylib top-down image orientation + FoliageShader wind/AO)
        buffer.UVs.Add(new Vector2(0f, 1f));
        buffer.UVs.Add(new Vector2(1f, 1f));
        buffer.UVs.Add(new Vector2(1f, 0f));
        buffer.UVs.Add(new Vector2(0f, 0f));

        buffer.Indices.Add(baseIdx + 0);
        buffer.Indices.Add(baseIdx + 1);
        buffer.Indices.Add(baseIdx + 2);
        buffer.Indices.Add(baseIdx + 0);
        buffer.Indices.Add(baseIdx + 2);
        buffer.Indices.Add(baseIdx + 3);
    }

    private static FoliageScatterEntry? PickWeighted(List<FoliageScatterEntry> entries, float pick01)
    {
        float total = 0f;
        for (int i = 0; i < entries.Count; i++)
            total += MathF.Max(0.001f, entries[i].Weight);

        float target = pick01 * total;
        float acc = 0f;
        for (int i = 0; i < entries.Count; i++)
        {
            acc += MathF.Max(0.001f, entries[i].Weight);
            if (target <= acc)
                return entries[i];
        }
        return entries[^1];
    }

    private static uint HashPos(Vector3 p, int seed)
    {
        int qx = (int)MathF.Round(p.X * 16f);
        int qy = (int)MathF.Round(p.Y * 16f);
        int qz = (int)MathF.Round(p.Z * 16f);
        unchecked
        {
            uint h = (uint)(qx * 374761393) ^ (uint)(qy * 668265263) ^ (uint)(qz * 2147483647) ^ (uint)seed;
            return Mix(h);
        }
    }

    private static uint Mix(uint h)
    {
        unchecked
        {
            h ^= h >> 16;
            h *= 0x7FEB352Du;
            h ^= h >> 15;
            h *= 0x846CA68Bu;
            h ^= h >> 16;
            return h;
        }
    }

    private static float HashTo01(uint h) => (h & 0x00FFFFFFu) / 16777215f;
}
