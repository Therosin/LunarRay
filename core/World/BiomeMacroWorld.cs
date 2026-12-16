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
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace LunarRay.Core.World;

public readonly record struct MacroTerrainSample(
    string BiomeName,
    string Symbol,
    float Height);

public static class BiomeMacroWorld
{
    private static readonly ConcurrentDictionary<BiomeRegionKey, BiomeMacroRegion> _cache = new();
    private static readonly ConditionalWeakTable<BiomeAssetDefinition, ConditionalWeakTable<StampCatalog, ParsedStampAsset[]>> _stampSetCache = new();

    public static StampCatalog? ActiveStampCatalog { get; set; }

    [ThreadStatic]
    private static List<BiomeWeight>? _threadWeights;

    public static MacroTerrainSample SampleTerrain(
        float worldX,
        float worldZ,
        int seed,
        IBiomeProvider provider,
        IReadOnlyDictionary<string, BiomeAssetDefinition> biomeCatalog,
        TemplateCatalog templateCatalog,
        StampCatalog? stampCatalog = null)
    {
        var stamps = stampCatalog ?? ActiveStampCatalog ?? StampCatalog.Empty;

        if (provider is IBiomeWeightProvider weightProvider)
        {
            var weights = _threadWeights ??= new List<BiomeWeight>(4);
            weightProvider.GetBiomeWeights(worldX, worldZ, weights);
            if (weights.Count > 0)
            {
                string primaryBiomeName = weights[0].BiomeName;
                string primarySymbol = "0";
                float blendedHeight = 0f;
                float weightSum = 0f;

                for (int i = 0; i < weights.Count; i++)
                {
                    var bw = weights[i];
                    if (bw.Weight <= 0.005f)
                        continue;

                    if (!TryGetBiome(biomeCatalog, bw.BiomeName, out var biome))
                        biome = biomeCatalog.Values.OrderBy(static b => b.Name, StringComparer.Ordinal).First();

                    var eval = EvaluateSingleBiomeTerrain(worldX, worldZ, seed, biome, templateCatalog, stamps);
                    if (i == 0)
                    {
                        primaryBiomeName = biome.Name;
                        primarySymbol = eval.Symbol;
                    }

                    blendedHeight += eval.Height * bw.Weight;
                    weightSum += bw.Weight;
                }

                if (weightSum > 1e-5f)
                    return new MacroTerrainSample(primaryBiomeName, primarySymbol, blendedHeight / weightSum);
            }
        }

        // Fallback for non-weighted providers (e.g. RegionGridBiomeProvider in Phase 2/3 tests):
        // feathered 5-tap blend keeps transitions smooth across hard provider boundaries.
        var center = SampleBilinearMacro(worldX, worldZ, seed, provider, biomeCatalog, templateCatalog, stamps);
        const float blendRadius = 6.0f;
        float hN = SampleBilinearMacro(worldX, worldZ - blendRadius, seed, provider, biomeCatalog, templateCatalog, stamps).Height;
        float hS = SampleBilinearMacro(worldX, worldZ + blendRadius, seed, provider, biomeCatalog, templateCatalog, stamps).Height;
        float hW = SampleBilinearMacro(worldX - blendRadius, worldZ, seed, provider, biomeCatalog, templateCatalog, stamps).Height;
        float hE = SampleBilinearMacro(worldX + blendRadius, worldZ, seed, provider, biomeCatalog, templateCatalog, stamps).Height;

        float height = (center.Height * 0.44f) + ((hN + hS + hW + hE) * 0.14f);
        height = ApplyWorldStamps(height, worldX, worldZ, seed, center.Biome, stamps);
        height += EvaluateMicroDetail(worldX, worldZ, seed, center.Biome, height);
        height = ApplyBiomeRules(height, worldX, worldZ, seed, center.Biome);
        return new MacroTerrainSample(center.BiomeName, center.Symbol, Math.Clamp(height, 1.0f, OctreeBiomeTerrainGenerator.WorldHeight - 4f));
    }

    public static void ClearCache()
    {
        _cache.Clear();
        _stampSetCache.Clear();
    }

    /// <summary>
    /// Returns the combined cave-seed hint from any macro template placements covering (worldX, worldZ)
    /// in the primary biome at that position.
    /// </summary>
    public static TemplateCaveHint SampleTemplateCaveHint(
        float worldX,
        float worldZ,
        int seed,
        IBiomeProvider provider,
        IReadOnlyDictionary<string, BiomeAssetDefinition> biomeCatalog,
        TemplateCatalog templateCatalog,
        StampCatalog? stampCatalog = null)
    {
        string biomeName = provider.GetBiomeAt(worldX, worldZ);
        if (!TryGetBiome(biomeCatalog, biomeName, out var biome))
            biome = biomeCatalog.Values.OrderBy(static b => b.Name, StringComparer.Ordinal).First();

        int regionSize = Math.Max(32, biome.BiomeRegionWorldSize);
        int gridSize = ClampPow2(biome.MacroGridSize, 32, 512);
        float cellWorldSize = (float)regionSize / gridSize;

        int globalCellX = (int)MathF.Floor(worldX / cellWorldSize);
        int globalCellZ = (int)MathF.Floor(worldZ / cellWorldSize);
        int regionX = FloorDiv(globalCellX, gridSize);
        int regionZ = FloorDiv(globalCellZ, gridSize);
        int cellX = ModFloor(globalCellX, gridSize);
        int cellZ = ModFloor(globalCellZ, gridSize);

        int seaKey = (int)MathF.Round(OctreeBiomeTerrainGenerator.SeaLevel);
        var key = new BiomeRegionKey(seed, biome.Name, regionX, regionZ, biome.MacroGridSize, regionSize, seaKey);
        var stamps = stampCatalog ?? ActiveStampCatalog ?? StampCatalog.Empty;
        var region = _cache.GetOrAdd(key, _ => GenerateRegion(key, biome, templateCatalog, stamps));

        bool allowSeeds = true;
        bool suppress = false;
        bool preferOpening = false;
        float weight = 1.0f;
        bool matched = false;

        for (int i = 0; i < region.TemplatePlacements.Count; i++)
        {
            var p = region.TemplatePlacements[i];
            if (cellX < p.StartX || cellX >= p.StartX + p.Size || cellZ < p.StartZ || cellZ >= p.StartZ + p.Size)
                continue;

            matched = true;
            var hint = p.CaveHint;
            if (hint.SuppressCaves)
                suppress = true;
            if (!hint.AllowSeeds)
                allowSeeds = false;
            if (hint.PreferSurfaceOpening)
                preferOpening = true;
            weight = MathF.Max(weight, hint.SeedWeight);
        }

        return matched
            ? new TemplateCaveHint
            {
                AllowSeeds = allowSeeds,
                SuppressCaves = suppress,
                SeedWeight = weight,
                PreferSurfaceOpening = preferOpening,
            }
            : new TemplateCaveHint();
    }

    /// <summary>
    /// Evaluates a single biome directly at (worldX, worldZ) without Voronoi mixing (used by preview CLI & tests).
    /// </summary>
    public static MacroTerrainSample SampleSingleBiome(
        float worldX,
        float worldZ,
        int seed,
        BiomeAssetDefinition biome,
        TemplateCatalog templateCatalog,
        StampCatalog? stampCatalog = null)
    {
        var eval = EvaluateSingleBiomeTerrain(worldX, worldZ, seed, biome, templateCatalog, stampCatalog ?? ActiveStampCatalog ?? StampCatalog.Empty);
        return new MacroTerrainSample(biome.Name, eval.Symbol, eval.Height);
    }

    /// <summary>
    /// Samples a single heightmap stamp placed centered at (centerX, centerZ) onto baseHeight (used by --preview-stamp & tests).
    /// </summary>
    public static float SampleSingleStamp(
        ParsedStampAsset stamp,
        float worldX,
        float worldZ,
        float baseHeight,
        int seed,
        float centerX = 0f,
        float centerZ = 0f,
        float rotationRadians = 0f,
        bool mirrorX = false,
        float horizontalScale = 1f,
        float verticalScale = 1f)
    {
        float halfSize = MathF.Max(4f, stamp.WorldSize * 0.5f * horizontalScale);
        float dx = worldX - centerX;
        float dz = worldZ - centerZ;
        if (MathF.Abs(dx) > halfSize * 1.45f || MathF.Abs(dz) > halfSize * 1.45f)
            return baseHeight;

        float cosR = MathF.Cos(-rotationRadians);
        float sinR = MathF.Sin(-rotationRadians);
        float rx = (dx * cosR) - (dz * sinR);
        float rz = (dx * sinR) + (dz * cosR);

        float u = (rx / (halfSize * 2f)) + 0.5f;
        float v = (rz / (halfSize * 2f)) + 0.5f;
        if (mirrorX)
            u = 1f - u;

        if (stamp.WarpStrength > 1e-4f)
        {
            float wf = 1f / MathF.Max(16f, stamp.WorldSize * 0.45f);
            float wu = ((ValueNoise2D(worldX * wf, worldZ * wf, seed ^ 0x3C6EF372) * 2f) - 1f) * stamp.WarpStrength;
            float wv = ((ValueNoise2D(worldX * wf, worldZ * wf, seed ^ 0x510E527F) * 2f) - 1f) * stamp.WarpStrength;
            u += wu;
            v += wv;
        }

        if (u < 0f || u > 1f || v < 0f || v > 1f)
            return baseHeight;

        stamp.SampleBilinear(u, v, out float h01, out float mask01);
        float weight = Math.Clamp(mask01 * stamp.Strength, 0f, 3f);
        if (weight <= 1e-5f)
            return baseHeight;

        float delta = h01 * stamp.Amplitude * verticalScale;
        return ComposeStampValue(baseHeight, delta, weight, stamp.Operation);
    }

    private static (string Symbol, float Height) EvaluateSingleBiomeTerrain(
        float worldX,
        float worldZ,
        int seed,
        BiomeAssetDefinition biome,
        TemplateCatalog templateCatalog,
        StampCatalog stampCatalog)
    {
        // Layer 1: Domain-warped macro WFC & symbolic templates (per-biome warp strength)
        float warpMag = biome.MacroWarpStrength;
        float sampleX = worldX;
        float sampleZ = worldZ;
        if (warpMag > 0.01f)
        {
            float warpX = ((ValueNoise2D(worldX * 0.011f, worldZ * 0.011f, seed ^ 0x1F123BB5) * 2f) - 1f) * warpMag;
            float warpZ = ((ValueNoise2D(worldX * 0.011f, worldZ * 0.011f, seed ^ 0x5A17C2D9) * 2f) - 1f) * warpMag;
            sampleX += warpX;
            sampleZ += warpZ;
        }

        int regionSize = Math.Max(32, biome.BiomeRegionWorldSize);
        int gridSize = ClampPow2(biome.MacroGridSize, 32, 512);
        float cellWorldSize = (float)regionSize / gridSize;

        float gx = (sampleX / cellWorldSize) - 0.5f;
        float gz = (sampleZ / cellWorldSize) - 0.5f;
        int x0 = (int)MathF.Floor(gx);
        int z0 = (int)MathF.Floor(gz);
        float fx = SmoothStep(gx - x0);
        float fz = SmoothStep(gz - z0);

        var s00 = SampleBiomeRegionCell(x0, z0, regionSize, gridSize, seed, biome, templateCatalog, stampCatalog);
        var s10 = SampleBiomeRegionCell(x0 + 1, z0, regionSize, gridSize, seed, biome, templateCatalog, stampCatalog);
        var s01 = SampleBiomeRegionCell(x0, z0 + 1, regionSize, gridSize, seed, biome, templateCatalog, stampCatalog);
        var s11 = SampleBiomeRegionCell(x0 + 1, z0 + 1, regionSize, gridSize, seed, biome, templateCatalog, stampCatalog);

        float h0 = Lerp(s00.Height, s10.Height, fx);
        float h1 = Lerp(s01.Height, s11.Height, fx);
        float height = Lerp(h0, h1, fz);

        string symbol = (fx < 0.5f)
            ? (fz < 0.5f ? s00.Symbol : s01.Symbol)
            : (fz < 0.5f ? s10.Symbol : s11.Symbol);

        // Layer 2: World-space continuous heightmap stamps (seamless across regions & chunks)
        height = ApplyWorldStamps(height, worldX, worldZ, seed, biome, stampCatalog);

        // Layer 3: Biome weathering, micro-detail & landform rules
        height += EvaluateMicroDetail(worldX, worldZ, seed, biome, height);
        height = ApplyBiomeRules(height, worldX, worldZ, seed, biome);
        return (symbol, Math.Clamp(height, 1.0f, OctreeBiomeTerrainGenerator.WorldHeight - 4f));
    }

    private static (string Symbol, float Height) SampleBiomeRegionCell(
        int globalCellX,
        int globalCellZ,
        int regionSize,
        int gridSize,
        int seed,
        BiomeAssetDefinition biome,
        TemplateCatalog templateCatalog,
        StampCatalog stampCatalog)
    {
        int regionX = FloorDiv(globalCellX, gridSize);
        int regionZ = FloorDiv(globalCellZ, gridSize);
        int cellX = ModFloor(globalCellX, gridSize);
        int cellZ = ModFloor(globalCellZ, gridSize);

        int seaKey = (int)MathF.Round(OctreeBiomeTerrainGenerator.SeaLevel);
        var key = new BiomeRegionKey(seed, biome.Name, regionX, regionZ, biome.MacroGridSize, regionSize, seaKey);
        if (!_cache.TryGetValue(key, out var region))
            region = _cache.GetOrAdd(key, _ => GenerateRegion(key, biome, templateCatalog, stampCatalog));
        int idx = (cellZ * region.GridSize) + cellX;
        return (region.Symbols[idx], region.Heights[idx]);
    }

    private static (string BiomeName, BiomeAssetDefinition Biome, string Symbol, float Height) SampleBilinearMacro(
        float worldX,
        float worldZ,
        int seed,
        IBiomeProvider provider,
        IReadOnlyDictionary<string, BiomeAssetDefinition> biomeCatalog,
        TemplateCatalog templateCatalog,
        StampCatalog stampCatalog)
    {
        string biomeName = provider.GetBiomeAt(worldX, worldZ);
        if (!TryGetBiome(biomeCatalog, biomeName, out var biome))
        {
            biome = biomeCatalog.Values.OrderBy(static b => b.Name, StringComparer.Ordinal).First();
            biomeName = biome.Name;
        }

        int regionSize = Math.Max(32, biome.BiomeRegionWorldSize);
        int gridSize = ClampPow2(biome.MacroGridSize, 32, 512);
        float cellWorldSize = (float)regionSize / gridSize;

        float gx = (worldX / cellWorldSize) - 0.5f;
        float gz = (worldZ / cellWorldSize) - 0.5f;
        int x0 = (int)MathF.Floor(gx);
        int z0 = (int)MathF.Floor(gz);
        float fx = SmoothStep(gx - x0);
        float fz = SmoothStep(gz - z0);

        var s00 = SampleMacroCell(x0, z0, cellWorldSize, seed, provider, biomeCatalog, templateCatalog, stampCatalog);
        var s10 = SampleMacroCell(x0 + 1, z0, cellWorldSize, seed, provider, biomeCatalog, templateCatalog, stampCatalog);
        var s01 = SampleMacroCell(x0, z0 + 1, cellWorldSize, seed, provider, biomeCatalog, templateCatalog, stampCatalog);
        var s11 = SampleMacroCell(x0 + 1, z0 + 1, cellWorldSize, seed, provider, biomeCatalog, templateCatalog, stampCatalog);

        float h0 = Lerp(s00.Height, s10.Height, fx);
        float h1 = Lerp(s01.Height, s11.Height, fx);
        float height = Lerp(h0, h1, fz);

        string symbol = (fx < 0.5f)
            ? (fz < 0.5f ? s00.Symbol : s01.Symbol)
            : (fz < 0.5f ? s10.Symbol : s11.Symbol);

        return (biomeName, biome, symbol, height);
    }

    private static (string Symbol, float Height) SampleMacroCell(
        int globalCellX,
        int globalCellZ,
        float cellWorldSize,
        int seed,
        IBiomeProvider provider,
        IReadOnlyDictionary<string, BiomeAssetDefinition> biomeCatalog,
        TemplateCatalog templateCatalog,
        StampCatalog stampCatalog)
    {
        float sampleWorldX = (globalCellX + 0.5f) * cellWorldSize;
        float sampleWorldZ = (globalCellZ + 0.5f) * cellWorldSize;

        string biomeName = provider.GetBiomeAt(sampleWorldX, sampleWorldZ);
        if (!TryGetBiome(biomeCatalog, biomeName, out var biome))
        {
            biome = biomeCatalog.Values.OrderBy(static b => b.Name, StringComparer.Ordinal).First();
            biomeName = biome.Name;
        }

        int regionSize = Math.Max(32, biome.BiomeRegionWorldSize);
        int regionX = FloorDiv((int)MathF.Floor(sampleWorldX), regionSize);
        int regionZ = FloorDiv((int)MathF.Floor(sampleWorldZ), regionSize);

        int seaKey = (int)MathF.Round(OctreeBiomeTerrainGenerator.SeaLevel);
        var key = new BiomeRegionKey(seed, biomeName, regionX, regionZ, biome.MacroGridSize, regionSize, seaKey);
        if (!_cache.TryGetValue(key, out var region))
            region = _cache.GetOrAdd(key, _ => GenerateRegion(key, biome, templateCatalog, stampCatalog));

        int localX = ModFloor((int)MathF.Floor(sampleWorldX), regionSize);
        int localZ = ModFloor((int)MathF.Floor(sampleWorldZ), regionSize);

        int cellX = Math.Clamp((int)((localX / (float)regionSize) * region.GridSize), 0, region.GridSize - 1);
        int cellZ = Math.Clamp((int)((localZ / (float)regionSize) * region.GridSize), 0, region.GridSize - 1);
        int idx = (cellZ * region.GridSize) + cellX;

        return (region.Symbols[idx], region.Heights[idx]);
    }

    // ==================== Layer 2: World-Space Continuous Heightmap Stamps ====================

    private static float ApplyWorldStamps(
        float height,
        float worldX,
        float worldZ,
        int seed,
        BiomeAssetDefinition biome,
        StampCatalog stampCatalog)
    {
        if (stampCatalog.Stamps.Count == 0)
            return height;

        var stamps = ResolveStampSet(biome, stampCatalog);
        if (stamps.Count == 0)
            return height;

        float current = height;
        for (int s = 0; s < stamps.Count; s++)
        {
            var stamp = stamps[s];
            float spacing = MathF.Max(32f, stamp.CellSpacing);
            int baseCx = (int)MathF.Floor(worldX / spacing);
            int baseCz = (int)MathF.Floor(worldZ / spacing);
            int stampHash = StableStringHash32(stamp.Name);

            for (int dz = -1; dz <= 1; dz++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    int cx = baseCx + dx;
                    int cz = baseCz + dz;
                    var rng = new DeterministicRng(CombineHash(seed, stampHash, cx, cz, 0x51A7F3));

                    if (rng.Next01() > stamp.SpawnChance)
                        continue;

                    float centerX = (cx + 0.15f + (rng.Next01() * 0.70f)) * spacing;
                    float centerZ = (cz + 0.15f + (rng.Next01() * 0.70f)) * spacing;

                    float hScale = Lerp(stamp.MinHorizontalScale, stamp.MaxHorizontalScale, rng.Next01());
                    float vScale = Lerp(stamp.MinVerticalScale, stamp.MaxVerticalScale, rng.Next01());
                    bool mirror = stamp.AllowMirror && rng.NextBool();
                    float rotation = stamp.RotationMode switch
                    {
                        StampRotationMode.None => 0f,
                        StampRotationMode.Cardinal => rng.NextInt(4) * (MathF.PI * 0.5f),
                        _ => rng.Next01() * MathF.Tau,
                    };

                    current = SampleSingleStamp(
                        stamp,
                        worldX,
                        worldZ,
                        current,
                        seed ^ (stampHash + (cx * 73856093) ^ (cz * 19349663)),
                        centerX,
                        centerZ,
                        rotation,
                        mirror,
                        hScale,
                        vScale);
                }
            }
        }

        return current;
    }

    private static float ComposeStampValue(float baseHeight, float delta, float weight, StampBlendOperation op)
    {
        float w = Math.Clamp(weight, 0f, 1f);
        return op switch
        {
            StampBlendOperation.Add => baseHeight + (delta * weight),
            StampBlendOperation.Subtract => baseHeight - (delta * weight),
            StampBlendOperation.Max => MathF.Max(baseHeight, Lerp(baseHeight, OctreeBiomeTerrainGenerator.SeaLevel + delta, w)),
            StampBlendOperation.Min => MathF.Min(baseHeight, Lerp(baseHeight, OctreeBiomeTerrainGenerator.SeaLevel + delta, w)),
            StampBlendOperation.Blend => Lerp(baseHeight, OctreeBiomeTerrainGenerator.SeaLevel + delta, w),
            StampBlendOperation.Replace => Lerp(baseHeight, OctreeBiomeTerrainGenerator.SeaLevel + delta, w),
            _ => baseHeight + (delta * weight),
        };
    }

    private static IReadOnlyList<ParsedStampAsset> ResolveStampSet(BiomeAssetDefinition biome, StampCatalog catalog)
    {
        if (catalog.Stamps.Count == 0)
            return Array.Empty<ParsedStampAsset>();

        if (biome.Stamps.Count == 0 && biome.StampCategories.Count == 0)
            return Array.Empty<ParsedStampAsset>();

        var byCatalog = _stampSetCache.GetOrCreateValue(biome);
        if (byCatalog.TryGetValue(catalog, out var cached))
            return cached;

        var result = new List<ParsedStampAsset>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < biome.Stamps.Count; i++)
        {
            if (catalog.ByName.TryGetValue(biome.Stamps[i], out var st) && seen.Add(st.Name))
                result.Add(st);
        }

        for (int i = 0; i < biome.StampCategories.Count; i++)
        {
            if (catalog.ByCategory.TryGetValue(biome.StampCategories[i], out var catList))
            {
                for (int j = 0; j < catList.Count; j++)
                {
                    if (seen.Add(catList[j].Name))
                        result.Add(catList[j]);
                }
            }
        }

        var built = result.Count == 0 ? Array.Empty<ParsedStampAsset>() : result.ToArray();
        byCatalog.AddOrUpdate(catalog, built);
        return built;
    }

    private static float EvaluateMicroDetail(float worldX, float worldZ, int seed, BiomeAssetDefinition biome, float baseMacroHeight)
    {
        var profile = biome.Terrain;
        if (profile is null)
            return 0f;

        // Subtle domain warp keeps hills and valleys organic rather than axis-aligned
        float warpFreq = 0.0085f;
        float warpScale = MathF.Min(14f, MathF.Max(2f, biome.MacroWarpStrength * 1.5f));
        float wx = worldX + (((ValueNoise2D(worldX * warpFreq, worldZ * warpFreq, seed ^ 0x3A2E9C11) * 2f) - 1f) * warpScale);
        float wz = worldZ + (((ValueNoise2D(worldX * warpFreq, worldZ * warpFreq, seed ^ 0x6D4B8F23) * 2f) - 1f) * warpScale);

        float rawFreq = profile.EffectiveFrequency;
        float freq = rawFreq > 0f ? rawFreq * 1.45f : 0.018f;
        int octaves = Math.Clamp(profile.Octaves <= 1 ? 4 : profile.Octaves, 2, 5);
        float persistence = profile.EffectivePersistence > 0f ? Math.Clamp(profile.EffectivePersistence, 0.25f, 0.75f) : 0.52f;
        float lacunarity = profile.Lacunarity > 1f ? Math.Clamp(profile.Lacunarity, 1.5f, 2.6f) : 2.05f;
        float ridgeStr = profile.EffectiveRidgeStrength;

        float amp = 1f;
        float norm = 0f;
        float sum = 0f;
        float f = freq;

        for (int o = 0; o < octaves; o++)
        {
            float n = (ValueNoise2D(wx * f, wz * f, seed ^ (o * 0x27D4EB2D)) * 2f) - 1f;
            if (ridgeStr > 0f)
            {
                float ridge = 1f - MathF.Abs(n);
                ridge = ridge * ridge;
                n = Lerp(n, (ridge * 2f) - 1f, Math.Clamp(ridgeStr, 0f, 1f));
            }

            sum += n * amp;
            norm += amp;
            amp *= persistence;
            f *= lacunarity;
        }

        float normalized = norm > 0f ? sum / norm : 0f;

        // Scale relief naturally: damp deep underwater floors while giving land real 3D undulation
        float landFactor = SmoothStep((baseMacroHeight - (OctreeBiomeTerrainGenerator.SeaLevel - 2.5f)) / 4.5f);
        float maxReliefCap = OctreeBiomeTerrainGenerator.WorldHeight >= 128 ? 28f : 9.0f;
        float reliefAmp = Math.Clamp(profile.Relief * 0.85f, 0.5f, maxReliefCap) * Lerp(0.32f, 1.0f, landFactor);
        float detail = normalized * reliefAmp;

        int terraces = profile.EffectiveTerraceSteps;
        if (terraces > 1)
        {
            float step = reliefAmp / terraces;
            if (step > 0.05f)
                detail = MathF.Round(detail / step) * step;
        }

        return detail;
    }

    private static float ApplyBiomeRules(float height, float worldX, float worldZ, int seed, BiomeAssetDefinition biome)
    {
        if (biome.Rules is null || biome.Rules.Count == 0)
            return height;

        float sea = biome.RelativeToSeaLevel ? OctreeBiomeTerrainGenerator.SeaLevel : 0f;
        float result = height;
        for (int i = 0; i < biome.Rules.Count; i++)
        {
            var rule = biome.Rules[i];
            if (string.IsNullOrWhiteSpace(rule.Type))
                continue;

            float ruleH = rule.Height + sea;

            if (string.Equals(rule.Type, "clamp_min", StringComparison.OrdinalIgnoreCase))
            {
                result = MathF.Max(result, ruleH);
            }
            else if (string.Equals(rule.Type, "clamp_max", StringComparison.OrdinalIgnoreCase))
            {
                result = MathF.Min(result, ruleH);
            }
            else if (string.Equals(rule.Type, "noise_offset", StringComparison.OrdinalIgnoreCase)
                  || string.Equals(rule.Type, "wave", StringComparison.OrdinalIgnoreCase))
            {
                float freq = rule.Frequency > 0f ? rule.Frequency : 0.02f;
                float n = (ValueNoise2D(worldX * freq, worldZ * freq, seed ^ (i * 0x45D9F3B)) * 2f) - 1f;
                result += n * rule.Amplitude;
            }
            else if (string.Equals(rule.Type, "plateau", StringComparison.OrdinalIgnoreCase)
                  || string.Equals(rule.Type, "mesa_plateau", StringComparison.OrdinalIgnoreCase))
            {
                if (result > ruleH && rule.Amplitude > 0f)
                {
                    result = ruleH + ((result - ruleH) * Math.Clamp(1f / (1f + rule.Amplitude), 0.04f, 1f));
                }
            }
            else if (string.Equals(rule.Type, "valley_floor", StringComparison.OrdinalIgnoreCase))
            {
                if (result < ruleH && rule.Amplitude > 0f)
                {
                    result = ruleH - ((ruleH - result) * Math.Clamp(1f / (1f + rule.Amplitude), 0.08f, 1f));
                }
            }
            else if (string.Equals(rule.Type, "canyon_cut", StringComparison.OrdinalIgnoreCase))
            {
                // Carves winding flat-bottomed canyon trenches into high plateaus
                float widthBlocks = rule.Width > 4f ? rule.Width : (rule.Frequency > 0f ? 1f / rule.Frequency : 95f);
                float freq = 1f / widthBlocks;
                float wx = worldX + (((ValueNoise2D(worldX * freq * 0.7f, worldZ * freq * 0.7f, seed ^ 0x2F6E2B1) * 2f) - 1f) * widthBlocks * 0.45f);
                float wz = worldZ + (((ValueNoise2D(worldX * freq * 0.7f, worldZ * freq * 0.7f, seed ^ 0x4B1D9A3) * 2f) - 1f) * widthBlocks * 0.45f);
                float ridgeDist = MathF.Abs((ValueNoise2D(wx * freq, wz * freq, seed ^ (i * 0x7F4A7C15)) * 2f) - 1f);
                // Smooth trench profile: 1 at canyon centerline, 0 outside rim
                float canyonMask = 1f - SmoothStep((ridgeDist - 0.04f) / 0.14f);
                if (canyonMask > 0.001f)
                {
                    float cutDepth = rule.Depth > 0f ? rule.Depth : MathF.Max(8f, rule.Amplitude);
                    float plateauGate = SmoothStep((result - (ruleH - 8f)) / 10f);
                    result -= canyonMask * plateauGate * cutDepth;
                }
            }
        }

        return result;
    }

    private static BiomeMacroRegion GenerateRegion(
        BiomeRegionKey key,
        BiomeAssetDefinition biome,
        TemplateCatalog templateCatalog,
        StampCatalog stampCatalog)
    {
        int gridSize = ClampPow2(biome.MacroGridSize, 32, 512);
        var symbols = new string[gridSize * gridSize];
        var fixedMask = new bool[symbols.Length];
        var placements = new List<MacroTemplatePlacement>(Math.Max(4, biome.TemplateScatterCount));

        var templates = ResolveTemplateSet(biome, templateCatalog);
        var rng = new DeterministicRng(CombineHash(key.Seed, StableStringHash32(key.BiomeName), key.RegionX, key.RegionZ, gridSize, key.RegionWorldSize));

        if (templates.Count > 0)
        {
            int scatter = Math.Clamp(biome.TemplateScatterCount, 0, 128);
            int borderMargin = gridSize >= 64 ? 14 : 0;
            for (int i = 0; i < scatter; i++)
            {
                var template = PickWeightedTemplate(templates, rng);
                if (template is null)
                    break;

                int size = template.Size;
                if (size <= 0 || size > gridSize)
                    continue;

                int minPos = Math.Min(borderMargin, Math.Max(0, (gridSize - size) / 2));
                int maxPos = Math.Max(minPos, gridSize - size - minPos);
                int startX = minPos + rng.NextInt((maxPos - minPos) + 1);
                int startZ = minPos + rng.NextInt((maxPos - minPos) + 1);
                int rotation = rng.NextInt(4);
                bool mirrorX = rng.NextBool();

                PlaceTemplate(symbols, fixedMask, gridSize, startX, startZ, template, rotation, mirrorX);
                placements.Add(new MacroTemplatePlacement(
                    template.Name,
                    startX,
                    startZ,
                    size,
                    rotation,
                    mirrorX,
                    template.Overrides,
                    template.Caves ?? new TemplateCaveHint()));
            }
        }

        FillWithWfcLikePass(symbols, fixedMask, gridSize, templates, biome, key, stampCatalog, rng);

        // Precompute cell heights once per region (symbol mapping + template overrides),
        // then run per-biome smoothing passes (0..1 for crisp canyon cliffs, 3 for rolling plains).
        var heights = new float[symbols.Length];
        for (int z = 0; z < gridSize; z++)
        {
            int row = z * gridSize;
            for (int x = 0; x < gridSize; x++)
            {
                int idx = row + x;
                float h = MapSymbolToHeight(symbols[idx], biome);
                h = ApplyTemplateOverrides(h, biome, placements, x, z, key.Seed);
                heights[idx] = h;
            }
        }

        SmoothHeightGrid(heights, gridSize, passes: Math.Clamp(biome.MacroSmoothPasses, 0, 6));
        FeatherRegionBorders(heights, gridSize, key, biome, stampCatalog);
        return new BiomeMacroRegion(key, gridSize, symbols, heights, placements);
    }

    /// <summary>
    /// Smoothly blends the outer margin of each macro region into the exact world-continuous
    /// macro elevation field so adjacent 256x256 regions stitch seamlessly with zero square borders.
    /// </summary>
    private static void FeatherRegionBorders(
        float[] heights,
        int gridSize,
        BiomeRegionKey key,
        BiomeAssetDefinition biome,
        StampCatalog stampCatalog)
    {
        if (gridSize < 16)
            return;

        int feather = Math.Min(20, gridSize / 5);
        int baseCellX = key.RegionX * gridSize;
        int baseCellZ = key.RegionZ * gridSize;
        int fieldSeed = CombineHash(key.Seed, StableStringHash32(key.BiomeName));
        float cellWorldSize = (float)key.RegionWorldSize / gridSize;
        bool hasStamps = ResolveStampSet(biome, stampCatalog).Count > 0;

        float minH = MapSymbolToHeight(".", biome);
        float maxH = MapSymbolToHeight("4", biome);
        if (maxH <= minH + 0.5f)
            maxH = minH + MathF.Max(4f, biome.Terrain.Relief * 4f);

        for (int z = 0; z < gridSize; z++)
        {
            int dz = Math.Min(z, gridSize - 1 - z);
            int row = z * gridSize;
            for (int x = 0; x < gridSize; x++)
            {
                int dx = Math.Min(x, gridSize - 1 - x);
                int edgeDist = Math.Min(dx, dz);
                if (edgeDist >= feather)
                    continue;

                float t = SmoothStep((float)edgeDist / feather);
                float rank = EvaluateMacroGuidanceRank(baseCellX + x, baseCellZ + z, fieldSeed, key.Seed, cellWorldSize, biome, hasStamps ? stampCatalog : null);
                float continuousH = Lerp(minH, maxH, Math.Clamp((rank - 0.08f) / 0.88f, 0f, 1f));
                heights[row + x] = Lerp(continuousH, heights[row + x], t);
            }
        }
    }

    private static void SmoothHeightGrid(float[] heights, int size, int passes)
    {
        if (size < 3 || passes <= 0)
            return;

        var scratch = new float[heights.Length];
        for (int pass = 0; pass < passes; pass++)
        {
            for (int z = 0; z < size; z++)
            {
                int zm = Math.Max(0, z - 1) * size;
                int z0 = z * size;
                int zp = Math.Min(size - 1, z + 1) * size;

                for (int x = 0; x < size; x++)
                {
                    int xm = Math.Max(0, x - 1);
                    int xp = Math.Min(size - 1, x + 1);

                    float sum =
                        (heights[zm + xm] + heights[zm + xp] + heights[zp + xm] + heights[zp + xp]) * 1f +
                        (heights[zm + x] + heights[z0 + xm] + heights[z0 + xp] + heights[zp + x]) * 2f +
                        (heights[z0 + x] * 4f);
                    scratch[z0 + x] = sum * (1f / 16f);
                }
            }

            Array.Copy(scratch, heights, heights.Length);
        }
    }

    private static float ApplyTemplateOverrides(
        float height,
        BiomeAssetDefinition biome,
        IReadOnlyList<MacroTemplatePlacement> placements,
        int cellX,
        int cellZ,
        int seed)
    {
        if (placements.Count == 0)
            return height;

        float adjusted = height;
        for (int i = 0; i < placements.Count; i++)
        {
            var p = placements[i];
            if (cellX < p.StartX || cellX >= p.StartX + p.Size || cellZ < p.StartZ || cellZ >= p.StartZ + p.Size)
                continue;

            for (int o = 0; o < p.Overrides.Count; o++)
            {
                var ov = p.Overrides[o];
                if (string.Equals(ov.Type, "terrain_height", StringComparison.OrdinalIgnoreCase))
                {
                    if (ov.MinHeight.HasValue && ov.MaxHeight.HasValue)
                    {
                        float t = Hash01(seed, cellX, cellZ, i, o);
                        adjusted = Lerp(ov.MinHeight.Value, ov.MaxHeight.Value, t);
                    }
                    continue;
                }

                if (string.Equals(ov.Type, "terrain_relief", StringComparison.OrdinalIgnoreCase))
                {
                    if (ov.MinRelief.HasValue && ov.MaxRelief.HasValue)
                    {
                        float t = Hash01(seed ^ 0x5F3759DF, cellX, cellZ, i, o);
                        float reliefScale = Lerp(ov.MinRelief.Value, ov.MaxRelief.Value, t);
                        adjusted = biome.Terrain.BaseHeight + ((adjusted - biome.Terrain.BaseHeight) * MathF.Max(0f, reliefScale));
                    }
                }
            }
        }

        return adjusted;
    }

    private static List<ParsedTemplateAsset> ResolveTemplateSet(BiomeAssetDefinition biome, TemplateCatalog templateCatalog)
    {
        var set = new Dictionary<string, ParsedTemplateAsset>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < biome.Templates.Count; i++)
        {
            if (templateCatalog.ByName.TryGetValue(biome.Templates[i], out var t))
                set[t.Name] = t;
        }

        var categories = biome.TemplateCategories.Count > 0
            ? biome.TemplateCategories
            : [biome.Category];
        for (int i = 0; i < categories.Count; i++)
        {
            if (!templateCatalog.ByCategory.TryGetValue(categories[i], out var list))
                continue;

            for (int j = 0; j < list.Count; j++)
                set[list[j].Name] = list[j];
        }

        if (set.Count == 0 && templateCatalog.Templates.Count > 0)
        {
            for (int i = 0; i < templateCatalog.Templates.Count; i++)
            {
                var t = templateCatalog.Templates[i];
                set[t.Name] = t;
            }
        }

        return set.Values.OrderBy(static t => t.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Fast O(N) bitmask-propagated WFC solver with O(1) entropy buckets and coherent macro-elevation guidance.
    /// Respects all template adjacency rules while preventing flat ocean-symbol flooding across unfilled space.
    /// </summary>
    private static void FillWithWfcLikePass(
        string[] symbols,
        bool[] fixedMask,
        int size,
        IReadOnlyList<ParsedTemplateAsset> templates,
        BiomeAssetDefinition biome,
        BiomeRegionKey key,
        StampCatalog stampCatalog,
        DeterministicRng rng)
    {
        var baseDomain = BuildDomain(templates, biome);
        int domainCount = Math.Min(baseDomain.Count, 64);
        if (domainCount == 0)
            return;

        ulong fullMask = domainCount == 64 ? ulong.MaxValue : ((1UL << domainCount) - 1UL);

        var symbolToIndex = new Dictionary<string, int>(domainCount, StringComparer.Ordinal);
        var symbolRanks = new float[domainCount];
        for (int i = 0; i < domainCount; i++)
        {
            symbolToIndex[baseDomain[i]] = i;
            symbolRanks[i] = ComputeSymbolElevationRank(baseDomain[i], biome);
        }

        var frequencies = BuildBalancedFrequencyArray(templates, baseDomain, domainCount, symbolToIndex);
        var compat = BuildCompatibilityMasks(templates, domainCount, symbolToIndex, fullMask);

        int totalCells = symbols.Length;
        var masks = new ulong[totalCells];
        var collapsed = new bool[totalCells];
        var propagationQueue = new Queue<int>(Math.Min(totalCells, 4096));
        var entropyBuckets = new Queue<int>[domainCount + 1];
        for (int e = 0; e <= domainCount; e++)
            entropyBuckets[e] = new Queue<int>();

        // Coherent world-continuous macro elevation field guides WFC collapse across region borders
        int baseCellX = key.RegionX * size;
        int baseCellZ = key.RegionZ * size;
        int fieldSeed = CombineHash(key.Seed, StableStringHash32(key.BiomeName));
        float cellWorldSize = (float)key.RegionWorldSize / Math.Max(1, size);
        bool hasStamps = ResolveStampSet(biome, stampCatalog).Count > 0;

        int unresolved = 0;
        for (int i = 0; i < totalCells; i++)
        {
            if (!IsUnresolvedCell(symbols, fixedMask, i) && symbolToIndex.TryGetValue(symbols[i], out int symIdx))
            {
                masks[i] = 1UL << symIdx;
                collapsed[i] = true;
                propagationQueue.Enqueue(i);
            }
            else
            {
                masks[i] = fullMask;
                unresolved++;
            }
        }

        PropagateConstraints(propagationQueue, masks, collapsed, compat, size, domainCount, entropyBuckets);

        int fallbackCursor = 0;
        while (unresolved > 0)
        {
            int bestIndex = PopNextLowestEntropyCell(
                masks,
                collapsed,
                domainCount,
                entropyBuckets,
                ref fallbackCursor);

            if (bestIndex < 0)
                break;

            ulong cellMask = masks[bestIndex];
            if (cellMask == 0UL)
                cellMask = fullMask;

            int lx = bestIndex % size;
            int lz = bestIndex / size;
            float targetRank = EvaluateMacroGuidanceRank(baseCellX + lx, baseCellZ + lz, fieldSeed, key.Seed, cellWorldSize, biome, hasStamps ? stampCatalog : null);

            int chosenIdx = PickElevationGuidedBit(cellMask, frequencies, symbolRanks, targetRank, rng);
            symbols[bestIndex] = baseDomain[chosenIdx];
            fixedMask[bestIndex] = true;
            collapsed[bestIndex] = true;
            masks[bestIndex] = 1UL << chosenIdx;
            unresolved--;

            propagationQueue.Enqueue(bestIndex);
            PropagateConstraints(propagationQueue, masks, collapsed, compat, size, domainCount, entropyBuckets);
        }

        for (int i = 0; i < totalCells; i++)
        {
            if (string.IsNullOrWhiteSpace(symbols[i]))
                symbols[i] = ".";
        }
    }

    private static int PickClosestRankIndex(float[] symbolRanks, int domainCount, float targetRank)
    {
        int best = 0;
        float bestDiff = MathF.Abs(symbolRanks[0] - targetRank);
        for (int i = 1; i < domainCount; i++)
        {
            float d = MathF.Abs(symbolRanks[i] - targetRank);
            if (d < bestDiff)
            {
                bestDiff = d;
                best = i;
            }
        }
        return best;
    }

    private static float ComputeSymbolElevationRank(string symbol, BiomeAssetDefinition biome)
    {
        if (string.Equals(symbol, ".", StringComparison.Ordinal))
            return 0.08f;

        if (float.TryParse(symbol, NumberStyles.Float, CultureInfo.InvariantCulture, out float num))
            return Math.Clamp(0.24f + (num * 0.18f), 0.15f, 0.98f);

        if (biome.SymbolHeights.TryGetValue(symbol, out float h))
            return Math.Clamp(h / 36f, 0.05f, 0.98f);

        return 0.45f;
    }

    private static float EvaluateMacroGuidanceRank(
        int globalCellX,
        int globalCellZ,
        int fieldSeed,
        int worldSeed,
        float cellWorldSize,
        BiomeAssetDefinition biome,
        StampCatalog? stampCatalog)
    {
        // Multi-octave coherent macro elevation in [0..1] spanning ~24-64 macro cells (48-128 world units)
        float n0 = ValueNoise2D(globalCellX * 0.032f, globalCellZ * 0.032f, fieldSeed ^ 0x1B873593);
        float n1 = ValueNoise2D(globalCellX * 0.068f, globalCellZ * 0.068f, fieldSeed ^ unchecked((int)0x85EBCA6B));
        float n2 = ValueNoise2D(globalCellX * 0.135f, globalCellZ * 0.135f, fieldSeed ^ unchecked((int)0xC2B2AE35));
        float raw = (n0 * 0.56f) + (n1 * 0.30f) + (n2 * 0.14f);

        float rank;
        if (string.Equals(biome.Category, "Arctic", StringComparison.OrdinalIgnoreCase)
            || string.Equals(biome.Name, "Islands", StringComparison.OrdinalIgnoreCase))
        {
            rank = (raw * 1.15f) - 0.16f;
        }
        else if (string.Equals(biome.Name, "Highlands", StringComparison.OrdinalIgnoreCase)
              || string.Equals(biome.Name, "Mountains", StringComparison.OrdinalIgnoreCase))
        {
            rank = (raw * 1.05f) + 0.08f;
        }
        else
        {
            rank = (raw * 1.05f) - 0.04f;
        }

        // Gently peek at the world-space stamp field so WFC naturally places supportive surrounding slopes
        // around large canyons, volcanoes, or mesas without quantizing the stamps themselves.
        if (stampCatalog is not null && stampCatalog.Stamps.Count > 0)
        {
            float wx = (globalCellX + 0.5f) * cellWorldSize;
            float wz = (globalCellZ + 0.5f) * cellWorldSize;
            float refBase = OctreeBiomeTerrainGenerator.SeaLevel + 12f;
            float stamped = ApplyWorldStamps(refBase, wx, wz, worldSeed, biome, stampCatalog);
            float delta = stamped - refBase;
            if (MathF.Abs(delta) > 0.5f)
            {
                rank += Math.Clamp(delta / 120f, -0.24f, 0.24f);
            }
        }

        return Math.Clamp(rank, 0.02f, 0.98f);
    }

    private static void PropagateConstraints(
        Queue<int> queue,
        ulong[] masks,
        bool[] collapsed,
        ulong[] compat,
        int size,
        int domainCount,
        Queue<int>[] entropyBuckets)
    {
        while (queue.Count > 0)
        {
            int idx = queue.Dequeue();
            ulong srcMask = masks[idx];
            if (srcMask == 0UL)
                continue;

            int x = idx % size;
            int z = idx / size;

            ulong allowUp = 0UL;
            ulong allowRight = 0UL;
            ulong allowDown = 0UL;
            ulong allowLeft = 0UL;

            ulong bits = srcMask;
            while (bits != 0UL)
            {
                int sym = BitOperations.TrailingZeroCount(bits);
                bits &= bits - 1UL;
                int baseOffset = sym * 4;
                allowUp |= compat[baseOffset + (int)Direction.Up];
                allowRight |= compat[baseOffset + (int)Direction.Right];
                allowDown |= compat[baseOffset + (int)Direction.Down];
                allowLeft |= compat[baseOffset + (int)Direction.Left];
            }

            if (z > 0)
                ConstrainNeighbor(idx - size, allowUp, masks, collapsed, domainCount, queue, entropyBuckets);
            if (x + 1 < size)
                ConstrainNeighbor(idx + 1, allowRight, masks, collapsed, domainCount, queue, entropyBuckets);
            if (z + 1 < size)
                ConstrainNeighbor(idx + size, allowDown, masks, collapsed, domainCount, queue, entropyBuckets);
            if (x > 0)
                ConstrainNeighbor(idx - 1, allowLeft, masks, collapsed, domainCount, queue, entropyBuckets);
        }
    }

    private static void ConstrainNeighbor(
        int neighborIdx,
        ulong allowedMask,
        ulong[] masks,
        bool[] collapsed,
        int domainCount,
        Queue<int> queue,
        Queue<int>[] entropyBuckets)
    {
        if (collapsed[neighborIdx])
            return;

        ulong current = masks[neighborIdx];
        ulong narrowed = current & allowedMask;
        if (narrowed == 0UL || narrowed == current)
            return;

        masks[neighborIdx] = narrowed;
        int pop = BitOperations.PopCount(narrowed);
        if (pop > 0 && pop < domainCount)
            entropyBuckets[pop].Enqueue(neighborIdx);

        queue.Enqueue(neighborIdx);
    }

    private static int PopNextLowestEntropyCell(
        ulong[] masks,
        bool[] collapsed,
        int domainCount,
        Queue<int>[] entropyBuckets,
        ref int fallbackCursor)
    {
        for (int e = 1; e < domainCount; e++)
        {
            var bucket = entropyBuckets[e];
            while (bucket.Count > 0)
            {
                int idx = bucket.Dequeue();
                if (collapsed[idx])
                    continue;
                if (BitOperations.PopCount(masks[idx]) == e)
                    return idx;
            }
        }

        while (fallbackCursor < collapsed.Length)
        {
            int idx = fallbackCursor++;
            if (!collapsed[idx])
                return idx;
        }

        return -1;
    }

    private static ulong[] BuildCompatibilityMasks(
        IReadOnlyList<ParsedTemplateAsset> templates,
        int domainCount,
        Dictionary<string, int> symbolToIndex,
        ulong fullMask)
    {
        var compat = new ulong[domainCount * 4];

        for (int i = 0; i < templates.Count; i++)
        {
            var t = templates[i];
            int size = t.Size;
            for (int z = 0; z < size; z++)
            {
                int row = z * size;
                for (int x = 0; x < size; x++)
                {
                    if (!symbolToIndex.TryGetValue(t.Symbols[row + x], out int a))
                        continue;

                    if (x + 1 < size && symbolToIndex.TryGetValue(t.Symbols[row + x + 1], out int bRight))
                    {
                        compat[(a * 4) + (int)Direction.Right] |= 1UL << bRight;
                        compat[(bRight * 4) + (int)Direction.Left] |= 1UL << a;
                    }

                    if (z + 1 < size && symbolToIndex.TryGetValue(t.Symbols[row + size + x], out int bDown))
                    {
                        compat[(a * 4) + (int)Direction.Down] |= 1UL << bDown;
                        compat[(bDown * 4) + (int)Direction.Up] |= 1UL << a;
                    }
                }
            }
        }

        for (int i = 0; i < compat.Length; i++)
        {
            if (compat[i] == 0UL)
                compat[i] = fullMask;
        }

        return compat;
    }

    private static float[] BuildBalancedFrequencyArray(
        IReadOnlyList<ParsedTemplateAsset> templates,
        IReadOnlyList<string> domain,
        int domainCount,
        Dictionary<string, int> symbolToIndex)
    {
        var raw = new float[domainCount];
        for (int i = 0; i < domainCount; i++)
            raw[i] = 1f;

        for (int i = 0; i < templates.Count; i++)
        {
            var t = templates[i];
            float w = MathF.Max(0.01f, t.Weight);
            for (int c = 0; c < t.Symbols.Length; c++)
            {
                if (symbolToIndex.TryGetValue(t.Symbols[c], out int idx))
                    raw[idx] += w;
            }
        }

        // Damp extreme frequency dominance (like ocean '.' borders in templates) with sqrt
        // so land elevations 0..4 remain well-represented during WFC fill.
        var weights = new float[domainCount];
        for (int i = 0; i < domainCount; i++)
            weights[i] = MathF.Sqrt(raw[i]);
        return weights;
    }

    private static int PickElevationGuidedBit(
        ulong mask,
        float[] baseWeights,
        float[] symbolRanks,
        float targetRank,
        DeterministicRng rng)
    {
        float total = 0f;
        ulong bits = mask;
        int lastBit = 0;
        while (bits != 0UL)
        {
            int sym = BitOperations.TrailingZeroCount(bits);
            bits &= bits - 1UL;
            float diff = symbolRanks[sym] - targetRank;
            float affinity = MathF.Exp(-(diff * diff) * 32f);
            total += MathF.Max(0.0002f, baseWeights[sym] * (0.004f + affinity));
            lastBit = sym;
        }

        float pick = rng.Next01() * total;
        float acc = 0f;
        bits = mask;
        while (bits != 0UL)
        {
            int sym = BitOperations.TrailingZeroCount(bits);
            bits &= bits - 1UL;
            float diff = symbolRanks[sym] - targetRank;
            float affinity = MathF.Exp(-(diff * diff) * 32f);
            acc += MathF.Max(0.0002f, baseWeights[sym] * (0.004f + affinity));
            if (pick <= acc)
                return sym;
        }

        return lastBit;
    }

    private static bool IsUnresolvedCell(string[] symbols, bool[] fixedMask, int index)
    {
        string symbol = symbols[index];
        if (string.IsNullOrWhiteSpace(symbol))
            return true;

        if (!fixedMask[index] && string.Equals(symbol, ".", StringComparison.Ordinal))
            return true;

        return false;
    }

    private static IReadOnlyList<string> BuildDomain(
        IReadOnlyList<ParsedTemplateAsset> templates,
        BiomeAssetDefinition biome)
    {
        var set = new HashSet<string>(StringComparer.Ordinal)
        {
            ".",
            "0",
            "1",
            "2",
            "3",
            "4",
        };

        foreach (var key in biome.SymbolHeights.Keys)
            set.Add(key);

        for (int i = 0; i < templates.Count; i++)
        {
            var symbols = templates[i].Symbols;
            for (int c = 0; c < symbols.Length; c++)
                set.Add(symbols[c]);
        }

        return set.OrderBy(static s => s, StringComparer.Ordinal).ToArray();
    }

    private static ParsedTemplateAsset? PickWeightedTemplate(IReadOnlyList<ParsedTemplateAsset> templates, DeterministicRng rng)
    {
        if (templates.Count == 0)
            return null;

        float total = 0f;
        for (int i = 0; i < templates.Count; i++)
            total += MathF.Max(0.01f, templates[i].Weight);

        float pick = rng.Next01() * total;
        float acc = 0f;
        for (int i = 0; i < templates.Count; i++)
        {
            acc += MathF.Max(0.01f, templates[i].Weight);
            if (pick <= acc)
                return templates[i];
        }

        return templates[^1];
    }

    private static void PlaceTemplate(
        string[] symbols,
        bool[] fixedMask,
        int gridSize,
        int startX,
        int startZ,
        ParsedTemplateAsset template,
        int rotation,
        bool mirrorX)
    {
        int size = template.Size;
        for (int tz = 0; tz < size; tz++)
        {
            for (int tx = 0; tx < size; tx++)
            {
                int gx = startX + tx;
                int gz = startZ + tz;
                int gridIdx = (gz * gridSize) + gx;
                if (fixedMask[gridIdx])
                    continue;

                string symbol = SampleTemplateSymbol(template, tx, tz, rotation, mirrorX);
                if (string.IsNullOrWhiteSpace(symbol))
                    continue;

                symbols[gridIdx] = symbol;
                fixedMask[gridIdx] = !string.Equals(symbol, ".", StringComparison.Ordinal) || template.ForceOceanGeneration;
            }
        }
    }

    private static string SampleTemplateSymbol(ParsedTemplateAsset template, int x, int z, int rotation, bool mirrorX)
    {
        int size = template.Size;
        if (mirrorX)
            x = size - 1 - x;

        int tx = x;
        int tz = z;
        switch (rotation & 3)
        {
            case 1:
                tx = z;
                tz = size - 1 - x;
                break;
            case 2:
                tx = size - 1 - x;
                tz = size - 1 - z;
                break;
            case 3:
                tx = size - 1 - z;
                tz = x;
                break;
        }

        return template.Symbols[(tz * size) + tx];
    }

    private static float MapSymbolToHeight(string symbol, BiomeAssetDefinition biome)
    {
        float seaOffset = biome.RelativeToSeaLevel ? OctreeBiomeTerrainGenerator.SeaLevel : 0f;

        if (biome.SymbolHeights.TryGetValue(symbol, out float mapped))
            return mapped + seaOffset;

        if (string.Equals(symbol, ".", StringComparison.Ordinal))
            return (biome.Terrain.BaseHeight + seaOffset) - MathF.Max(1f, biome.Terrain.Relief * 1.5f);

        if (float.TryParse(symbol, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed))
        {
            float step = MathF.Max(1f, biome.Terrain.Relief);
            return (biome.Terrain.BaseHeight + seaOffset) + (parsed * step);
        }

        return biome.Terrain.BaseHeight + seaOffset;
    }

    private static bool TryGetBiome(
        IReadOnlyDictionary<string, BiomeAssetDefinition> catalog,
        string name,
        out BiomeAssetDefinition biome)
    {
        if (catalog.TryGetValue(name, out biome!))
            return true;

        foreach (var kv in catalog)
        {
            if (!string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
                continue;
            biome = kv.Value;
            return true;
        }

        biome = null!;
        return false;
    }

    private static int ClampPow2(int value, int min, int max)
    {
        int v = Math.Clamp(value, min, max);
        int p = 1;
        while (p < v)
            p <<= 1;
        return p;
    }

    private static int FloorDiv(int value, int divisor)
    {
        int q = value / divisor;
        int r = value % divisor;
        if (r != 0 && ((r > 0) != (divisor > 0)))
            q--;
        return q;
    }

    private static int ModFloor(int value, int divisor)
    {
        int m = value % divisor;
        if (m < 0)
            m += Math.Abs(divisor);
        return m;
    }

    private static float Lerp(float a, float b, float t) => a + ((b - a) * t);

    private static float SmoothStep(float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return t * t * (3f - (2f * t));
    }

    private static float ValueNoise2D(float x, float z, int seed)
    {
        int x0 = (int)MathF.Floor(x);
        int z0 = (int)MathF.Floor(z);
        int x1 = x0 + 1;
        int z1 = z0 + 1;

        float sx = SmoothStep(x - x0);
        float sz = SmoothStep(z - z0);

        float v00 = Hash2D01(x0, z0, seed);
        float v10 = Hash2D01(x1, z0, seed);
        float v01 = Hash2D01(x0, z1, seed);
        float v11 = Hash2D01(x1, z1, seed);

        return Lerp(Lerp(v00, v10, sx), Lerp(v01, v11, sx), sz);
    }

    private static float Hash2D01(int x, int z, int seed)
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

    private static float Hash01(int a, int b, int c, int d, int e)
    {
        unchecked
        {
            uint h = 2166136261;
            h = (h ^ (uint)a) * 16777619;
            h = (h ^ (uint)b) * 16777619;
            h = (h ^ (uint)c) * 16777619;
            h = (h ^ (uint)d) * 16777619;
            h = (h ^ (uint)e) * 16777619;
            return (h & 0x00FFFFFF) / 16777215f;
        }
    }

    private static int CombineHash(params int[] parts)
    {
        unchecked
        {
            int h = 17;
            for (int i = 0; i < parts.Length; i++)
                h = (h * 31) + parts[i];
            return h;
        }
    }

    private static int StableStringHash32(string value)
    {
        if (string.IsNullOrEmpty(value))
            return 0;

        unchecked
        {
            int h = 23;
            for (int i = 0; i < value.Length; i++)
                h = (h * 31) + value[i];
            return h;
        }
    }

    private readonly record struct BiomeRegionKey(
        int Seed,
        string BiomeName,
        int RegionX,
        int RegionZ,
        int GridSize,
        int RegionWorldSize,
        int SeaLevelKey);

    private sealed class BiomeMacroRegion
    {
        public BiomeRegionKey Key { get; }
        public int GridSize { get; }
        public string[] Symbols { get; }
        public float[] Heights { get; }
        public IReadOnlyList<MacroTemplatePlacement> TemplatePlacements { get; }

        public BiomeMacroRegion(
            BiomeRegionKey key,
            int gridSize,
            string[] symbols,
            float[] heights,
            IReadOnlyList<MacroTemplatePlacement> templatePlacements)
        {
            Key = key;
            GridSize = gridSize;
            Symbols = symbols;
            Heights = heights;
            TemplatePlacements = templatePlacements;
        }
    }

    private readonly record struct MacroTemplatePlacement(
        string Name,
        int StartX,
        int StartZ,
        int Size,
        int Rotation,
        bool MirrorX,
        IReadOnlyList<TemplateGeneratorOverride> Overrides,
        TemplateCaveHint CaveHint);

    private enum Direction
    {
        Up = 0,
        Right = 1,
        Down = 2,
        Left = 3,
    }

    private struct DeterministicRng
    {
        private uint _state;

        public DeterministicRng(int seed)
        {
            _state = (uint)seed;
            if (_state == 0)
                _state = 0x6E624EB7u;
        }

        public float Next01()
        {
            _state ^= _state << 13;
            _state ^= _state >> 17;
            _state ^= _state << 5;
            return (_state & 0x00FFFFFF) / 16777215f;
        }

        public int NextInt(int maxExclusive)
        {
            if (maxExclusive <= 1)
                return 0;
            return Math.Clamp((int)(Next01() * maxExclusive), 0, maxExclusive - 1);
        }

        public bool NextBool() => NextInt(2) == 1;
    }
}
