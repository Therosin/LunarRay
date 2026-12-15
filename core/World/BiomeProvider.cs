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

namespace LunarRay.Core.World;

/// <summary>
/// Phase 0 contract for biome lookup. Kept intentionally minimal.
/// </summary>
public interface IBiomeProvider
{
    string GetBiomeAt(float worldX, float worldZ);
}

/// <summary>
/// Safe fallback provider used by scaffolding paths.
/// </summary>
public sealed class NoOpBiomeProvider : IBiomeProvider
{
    public static NoOpBiomeProvider Instance { get; } = new();

    private NoOpBiomeProvider() { }

    public string GetBiomeAt(float worldX, float worldZ) => "Plains";
}

/// <summary>
/// Optional extension for <see cref="IBiomeProvider"/> implementations that can
/// conservatively enumerate which biomes may appear inside an XZ world AABB.
/// </summary>
public interface IBiomeCaveBoundsProvider
{
    bool TryGetBiomesInBounds(int minX, int minZ, int maxX, int maxZ, ISet<string> biomes);
}

/// <summary>
/// Deterministic world-layer biome provider based on fixed-size biome regions.
/// Produces hard biome boundaries and does not depend on chunk load order.
/// </summary>
public sealed class RegionGridBiomeProvider : IBiomeProvider
{
    private readonly string[] _biomes;
    private readonly int _seed;

    public int RegionSize { get; }

    public RegionGridBiomeProvider(IEnumerable<string> biomeNames, int regionSize = 256, int seed = 0)
    {
        _biomes = biomeNames?.Where(static n => !string.IsNullOrWhiteSpace(n))
            .Select(static n => n.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToArray() ?? Array.Empty<string>();
        if (_biomes.Length == 0)
            _biomes = ["Plains"];

        RegionSize = Math.Max(16, regionSize);
        _seed = seed;
    }

    public string GetBiomeAt(float worldX, float worldZ)
    {
        int wx = (int)MathF.Floor(worldX);
        int wz = (int)MathF.Floor(worldZ);
        int rx = FloorDiv(wx, RegionSize);
        int rz = FloorDiv(wz, RegionSize);

        int idx = PositiveMod(CombineHash(_seed, rx, rz), _biomes.Length);
        return _biomes[idx];
    }

    private static int FloorDiv(int value, int divisor)
    {
        int q = value / divisor;
        int r = value % divisor;
        if (r != 0 && ((r > 0) != (divisor > 0)))
            q--;
        return q;
    }

    private static int PositiveMod(int value, int mod)
    {
        int m = value % mod;
        return m < 0 ? m + mod : m;
    }

    private static int CombineHash(int a, int b, int c)
    {
        unchecked
        {
            int h = 17;
            h = (h * 31) + a;
            h = (h * 31) + b;
            h = (h * 31) + c;
            return h;
        }
    }
}

/// <summary>
/// Minimal deterministic biome sampler for compile-safe startup scaffolding.
/// Not a production generation implementation.
/// </summary>
public sealed class SimpleNoiseBiomeProvider : IBiomeProvider
{
    private readonly string[] _biomes;
    private readonly float[] _thresholds;
    private readonly int _seed;

    public float Frequency { get; }

    public SimpleNoiseBiomeProvider(IEnumerable<string> biomeNames, IEnumerable<float> thresholds, float frequency = 0.01f, int seed = 0)
    {
        _biomes = biomeNames?.Where(n => !string.IsNullOrWhiteSpace(n)).ToArray() ?? Array.Empty<string>();
        if (_biomes.Length == 0)
            _biomes = ["Plains"];

        _thresholds = (thresholds ?? Enumerable.Empty<float>())
            .Select(v => Math.Clamp(v, 0f, 1f))
            .OrderBy(v => v)
            .ToArray();

        Frequency = frequency <= 0f ? 0.01f : frequency;
        _seed = seed;
    }

    public string GetBiomeAt(float worldX, float worldZ)
    {
        float sample = Sample01(worldX * Frequency, worldZ * Frequency, _seed);

        for (int i = 0; i < _thresholds.Length && i < _biomes.Length - 1; i++)
        {
            if (sample < _thresholds[i])
                return _biomes[i];
        }

        return _biomes[^1];
    }

    private static float Sample01(float x, float z, int seed)
    {
        // Coherent value-noise sampling (instead of hash-like white noise)
        // to keep biome regions spatially continuous.
        float n0 = ValueNoise2D(x, z, seed);
        float n1 = ValueNoise2D(x * 2f, z * 2f, seed ^ 0x5F3759DF);
        float n2 = ValueNoise2D(x * 4f, z * 4f, seed ^ 0x27D4EB2D);
        float combined = (n0 * 0.62f) + (n1 * 0.28f) + (n2 * 0.10f);
        return Math.Clamp(combined, 0f, 1f);
    }

    private static float ValueNoise2D(float x, float z, int seed)
    {
        int x0 = (int)MathF.Floor(x);
        int z0 = (int)MathF.Floor(z);
        int x1 = x0 + 1;
        int z1 = z0 + 1;

        float tx = x - x0;
        float tz = z - z0;
        float sx = SmoothStep(tx);
        float sz = SmoothStep(tz);

        float v00 = Hash01(x0, z0, seed);
        float v10 = Hash01(x1, z0, seed);
        float v01 = Hash01(x0, z1, seed);
        float v11 = Hash01(x1, z1, seed);

        float ix0 = Lerp(v00, v10, sx);
        float ix1 = Lerp(v01, v11, sx);
        return Lerp(ix0, ix1, sz);
    }

    private static float Hash01(int x, int z, int seed)
    {
        unchecked
        {
            uint h = (uint)(x * 374761393) ^ (uint)(z * 668265263) ^ (uint)seed;
            h ^= h >> 13;
            h *= 1274126177u;
            h ^= h >> 16;
            return (h & 0x00FFFFFF) / 16777215f;
        }
    }

    private static float SmoothStep(float t) => t * t * (3f - (2f * t));

    private static float Lerp(float a, float b, float t) => a + ((b - a) * t);
}

public readonly record struct BiomeWeight(string BiomeName, float Weight);

/// <summary>
/// Optional interface for biome providers that support smooth multi-biome blending across organic borders.
/// </summary>
public interface IBiomeWeightProvider : IBiomeProvider
{
    void GetBiomeWeights(float worldX, float worldZ, List<BiomeWeight> output);
}

/// <summary>
/// Organic domain-warped Voronoi biome provider with smooth multi-biome weight blending.
/// Eliminates square grid walls and straight-line biome cliffs while remaining 100% deterministic.
/// </summary>
public sealed class OrganicBiomeProvider : IBiomeWeightProvider
{
    private readonly string[] _biomes;
    private readonly int _seed;

    public float CellSize { get; }
    public float WarpAmplitude { get; }
    public float BlendSharpness { get; }
    public int Seed => _seed;
    public IReadOnlyList<string> Biomes => Array.AsReadOnly(_biomes);

    public OrganicBiomeProvider(
        IEnumerable<string> biomeNames,
        float cellSize = 180f,
        int seed = 0,
        float warpAmplitude = 42f,
        float blendSharpness = 6.5f)
    {
        _biomes = biomeNames?.Where(static n => !string.IsNullOrWhiteSpace(n))
            .Select(static n => n.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToArray() ?? Array.Empty<string>();
        if (_biomes.Length == 0)
            _biomes = ["Plains"];

        CellSize = MathF.Max(32f, cellSize);
        WarpAmplitude = MathF.Max(0f, warpAmplitude);
        BlendSharpness = MathF.Max(1.5f, blendSharpness);
        _seed = seed;
    }

    public string GetBiomeAt(float worldX, float worldZ)
    {
        if (_biomes.Length == 1)
            return _biomes[0];

        Warp(worldX, worldZ, out float wx, out float wz);
        int baseX = (int)MathF.Floor(wx / CellSize);
        int baseZ = (int)MathF.Floor(wz / CellSize);

        float bestDistSq = float.PositiveInfinity;
        string bestBiome = _biomes[0];

        for (int dz = -1; dz <= 1; dz++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                int cx = baseX + dx;
                int cz = baseZ + dz;
                GetCellSite(cx, cz, out float sx, out float sz, out string biome);
                float ddx = wx - sx;
                float ddz = wz - sz;
                float distSq = (ddx * ddx) + (ddz * ddz);
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    bestBiome = biome;
                }
            }
        }

        return bestBiome;
    }

    public void GetBiomeWeights(float worldX, float worldZ, List<BiomeWeight> output)
    {
        output.Clear();
        if (_biomes.Length == 1)
        {
            output.Add(new BiomeWeight(_biomes[0], 1f));
            return;
        }

        Warp(worldX, worldZ, out float wx, out float wz);
        int baseX = (int)MathF.Floor(wx / CellSize);
        int baseZ = (int)MathF.Floor(wz / CellSize);

        Span<float> dists = stackalloc float[9];
        Span<int> biomeIndices = stackalloc int[9];
        float minDist = float.PositiveInfinity;

        int k = 0;
        for (int dz = -1; dz <= 1; dz++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                int cx = baseX + dx;
                int cz = baseZ + dz;
                GetCellSite(cx, cz, out float sx, out float sz, out int biomeIdx);
                float ddx = wx - sx;
                float ddz = wz - sz;
                float d = MathF.Sqrt((ddx * ddx) + (ddz * ddz)) / CellSize;
                dists[k] = d;
                biomeIndices[k] = biomeIdx;
                if (d < minDist) minDist = d;
                k++;
            }
        }

        // Smooth C2 cubic distance falloff around the nearest Voronoi cell (exact 0 at blendWidth)
        const float blendWidth = 0.72f;
        Span<float> accumByBiome = stackalloc float[_biomes.Length];
        float totalWeight = 0f;
        for (int i = 0; i < 9; i++)
        {
            float delta = dists[i] - minDist;
            if (delta >= blendWidth)
                continue;
            float t = 1f - (delta / blendWidth);
            float w = t * t * t;
            accumByBiome[biomeIndices[i]] += w;
            totalWeight += w;
        }

        if (totalWeight <= 1e-6f)
        {
            output.Add(new BiomeWeight(GetBiomeAt(worldX, worldZ), 1f));
            return;
        }

        float invTotal = 1f / totalWeight;
        for (int b = 0; b < _biomes.Length; b++)
        {
            float w = accumByBiome[b] * invTotal;
            if (w >= 0.01f)
                output.Add(new BiomeWeight(_biomes[b], w));
        }

        // Renormalize after tiny-weight pruning and sort descending so output[0] is dominant biome
        float normSum = 0f;
        for (int i = 0; i < output.Count; i++)
            normSum += output[i].Weight;
        if (normSum > 0f && MathF.Abs(normSum - 1f) > 1e-4f)
        {
            float inv = 1f / normSum;
            for (int i = 0; i < output.Count; i++)
                output[i] = new BiomeWeight(output[i].BiomeName, output[i].Weight * inv);
        }

        output.Sort(static (a, b) => b.Weight.CompareTo(a.Weight));
    }

    private void Warp(float x, float z, out float wx, out float wz)
    {
        if (WarpAmplitude <= 0f)
        {
            wx = x;
            wz = z;
            return;
        }

        float freq = 1f / (CellSize * 0.72f);
        float n1x = (ValueNoise2D(x * freq, z * freq, _seed ^ 0x13579BDF) * 2f) - 1f;
        float n1z = (ValueNoise2D(x * freq, z * freq, _seed ^ 0x2468ACE0) * 2f) - 1f;
        float n2x = (ValueNoise2D(x * freq * 2.1f, z * freq * 2.1f, _seed ^ 0x517CC1B7) * 2f) - 1f;
        float n2z = (ValueNoise2D(x * freq * 2.1f, z * freq * 2.1f, _seed ^ 0x7F4A7C15) * 2f) - 1f;

        wx = x + (((n1x * 0.72f) + (n2x * 0.28f)) * WarpAmplitude);
        wz = z + (((n1z * 0.72f) + (n2z * 0.28f)) * WarpAmplitude);
    }

    private void GetCellSite(int cx, int cz, out float sx, out float sz, out string biome)
    {
        GetCellSite(cx, cz, out sx, out sz, out int idx);
        biome = _biomes[idx];
    }

    private void GetCellSite(int cx, int cz, out float sx, out float sz, out int biomeIdx)
    {
        // Jittered site within [0.15..0.85] of cell so Voronoi cells look organic without collapsing
        float jx = 0.15f + (Hash01(cx, cz, _seed ^ 0x3C6EF372) * 0.70f);
        float jz = 0.15f + (Hash01(cx, cz, _seed ^ 0x6A09E667) * 0.70f);
        sx = (cx + jx) * CellSize;
        sz = (cz + jz) * CellSize;

        uint h = HashUInt(cx, cz, _seed ^ unchecked((int)0xBB67AE85));
        biomeIdx = (int)(h % (uint)_biomes.Length);
    }

    private static float ValueNoise2D(float x, float z, int seed)
    {
        int x0 = (int)MathF.Floor(x);
        int z0 = (int)MathF.Floor(z);
        float sx = SmoothStep(x - x0);
        float sz = SmoothStep(z - z0);

        float v00 = Hash01(x0, z0, seed);
        float v10 = Hash01(x0 + 1, z0, seed);
        float v01 = Hash01(x0, z0 + 1, seed);
        float v11 = Hash01(x0 + 1, z0 + 1, seed);
        return Lerp(Lerp(v00, v10, sx), Lerp(v01, v11, sx), sz);
    }

    private static uint HashUInt(int x, int z, int seed)
    {
        unchecked
        {
            uint h = (uint)(x * 374761393) ^ (uint)(z * 668265263) ^ (uint)seed;
            h ^= h >> 13;
            h *= 1274126177u;
            h ^= h >> 16;
            return h;
        }
    }

    private static float Hash01(int x, int z, int seed)
        => (HashUInt(x, z, seed) & 0x00FFFFFF) / 16777215f;

    private static float SmoothStep(float t) => t * t * (3f - (2f * t));
    private static float Lerp(float a, float b, float t) => a + ((b - a) * t);
}
