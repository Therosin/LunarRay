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
using System.Runtime.CompilerServices;

namespace LunarRay.Core.World;

public readonly record struct CaveSample(
    bool IsCarved,
    bool IsSurfaceOpening,
    string? FluidId,
    float AquiferTopY);

/// <summary>
/// Deterministic, region-cached 3D cave and aquifer solver.
/// Combines macro cave seeds (guided by biome rules and template hints) and
/// graph-connected passages/shafts with continuous 3D cheese/spaghetti/noodle noise fields.
/// </summary>
public static class CaveMacroWorld
{
    private const int RegionWorldSize = 128;
    private const int SeedGridCellsPerAxis = 4; // 32x32 world blocks per candidate cell
    // Mathematically derived upper bound for cross-region connectors:
    // max link distance (84) + midpoint jitter (5) + max segment radius (3.8) + wall perturb pad (2.0) < 96.
    private const float MaxRegionOverlapMargin = 96f;

    public const int MaxCachedRegions = 512;

    private const float CheeseFreqXZ = 0.028f;
    private const float CheeseFreqY = 0.042f;
    private const float FbmOctave2Ratio = 2.03f;
    private const float FbmWeight0 = 0.68f;
    private const float FbmWeight1 = 0.32f;

    private const float SpaghettiFreqXZ = 0.036f;
    private const float SpaghettiFreqY = 0.048f;

    private const float NoodleFreqXZ = 0.068f;
    private const float NoodleFreqY = 0.075f;

    public static bool EnableConservativeNoiseCulling { get; set; } = true;

    private static readonly ConcurrentDictionary<CaveRegionKey, IReadOnlyList<CaveSeedNode>> _seedCache = new();
    private static readonly ConcurrentDictionary<CaveRegionKey, CaveRegionNetwork> _networkCache = new();
    private static readonly ConcurrentQueue<CaveRegionKey> _seedFifo = new();
    private static readonly ConcurrentQueue<CaveRegionKey> _networkFifo = new();

    [ThreadStatic]
    private static HashSet<string>? _threadBiomeSet;

    public static int CachedSeedRegionCount => _seedCache.Count;
    public static int CachedNetworkRegionCount => _networkCache.Count;

    public static void ClearCache()
    {
        _seedCache.Clear();
        _networkCache.Clear();
        while (_seedFifo.TryDequeue(out _)) { }
        while (_networkFifo.TryDequeue(out _)) { }
    }

    public static bool MayContainCave(
        int minX,
        int minY,
        int minZ,
        int maxX,
        int maxY,
        int maxZ,
        int seed,
        IBiomeProvider provider,
        IReadOnlyDictionary<string, BiomeAssetDefinition> biomeCatalog,
        TemplateCatalog templateCatalog,
        StampCatalog? stampCatalog = null)
    {
        if (maxY <= 1)
            return false;

        // Conservative biome envelope: uses provider spatial bounds when exposed,
        // otherwise takes the global max across all cave-enabled biomes in the catalog.
        var envelope = ComputeConservativeCaveEnvelope(minX, minZ, maxX, maxZ, provider, biomeCatalog);
        if (!envelope.Enabled || envelope.MaxDensity <= 0.001f || maxY < envelope.MinY)
            return false;

        // Check if any macro seed/connector AABB overlaps this node.
        int rx0 = FloorDiv((int)MathF.Floor(minX - MaxRegionOverlapMargin), RegionWorldSize);
        int rx1 = FloorDiv((int)MathF.Floor(maxX + MaxRegionOverlapMargin), RegionWorldSize);
        int rz0 = FloorDiv((int)MathF.Floor(minZ - MaxRegionOverlapMargin), RegionWorldSize);
        int rz1 = FloorDiv((int)MathF.Floor(maxZ + MaxRegionOverlapMargin), RegionWorldSize);

        int providerToken = RuntimeHelpers.GetHashCode(provider);
        int worldHeight = OctreeBiomeTerrainGenerator.WorldHeight;
        int seaKey = (int)MathF.Round(OctreeBiomeTerrainGenerator.SeaLevel);

        for (int rz = rz0; rz <= rz1; rz++)
        {
            for (int rx = rx0; rx <= rx1; rx++)
            {
                var net = GetOrBuildNetwork(
                    new CaveRegionKey(seed, rx, rz, worldHeight, seaKey, providerToken),
                    provider,
                    biomeCatalog,
                    templateCatalog,
                    stampCatalog);

                for (int i = 0; i < net.Seeds.Count; i++)
                {
                    if (net.Seeds[i].Intersects(minX, minY, minZ, maxX, maxY, maxZ))
                        return true;
                }

                for (int i = 0; i < net.Segments.Count; i++)
                {
                    if (net.Segments[i].Intersects(minX, minY, minZ, maxX, maxY, maxZ))
                        return true;
                }
            }
        }

        if (envelope.MaxCheese <= 0.01f && envelope.MaxSpaghetti <= 0.01f && envelope.MaxNoodle <= 0.01f)
            return false;

        if (!EnableConservativeNoiseCulling)
            return true;

        // Provably conservative noise interval check:
        // - When the AABB lies within a single lattice cell, Noise3D is multilinear in smoothstep(u,v,w),
        //   so its exact global min/max over the AABB occurs at the 8 corners (zero false negatives, zero slack).
        // - When the AABB straddles a lattice boundary, fall back to the Lipschitz bound 1.5*(fx*hx + fy*hy + fz*hz).
        float maxDensityScale = Math.Clamp(envelope.MaxDensity, 0.05f, 2.0f);

        if (envelope.MaxCheese > 0.01f)
        {
            var (_, max0) = Noise3DRange(minX, minY, minZ, maxX, maxY, maxZ, CheeseFreqXZ, CheeseFreqY, CheeseFreqXZ, seed ^ 0x2C1B3C6D);
            var (_, max1) = Noise3DRange(
                minX, minY, minZ, maxX, maxY, maxZ,
                CheeseFreqXZ * FbmOctave2Ratio, CheeseFreqY * FbmOctave2Ratio, CheeseFreqXZ * FbmOctave2Ratio,
                seed ^ 0x2C1B3C6D ^ 0x27D4EB2D);
            float maxFbm = (max0 * FbmWeight0) + (max1 * FbmWeight1);
            float minThreshold = 0.76f - (0.14f * envelope.MaxCheese * maxDensityScale);
            if (maxFbm > minThreshold)
                return true;
        }

        if (envelope.MaxSpaghetti > 0.01f)
        {
            float maxBand = 0.045f + (0.045f * envelope.MaxSpaghetti * maxDensityScale);
            if (IntersectsZeroBand(minX, minY, minZ, maxX, maxY, maxZ, SpaghettiFreqXZ, SpaghettiFreqY, SpaghettiFreqXZ, maxBand, seed ^ 0x517CC1B7, seed ^ 0x6C078965))
                return true;
        }

        if (envelope.MaxNoodle > 0.01f)
        {
            float maxBand = 0.026f + (0.026f * envelope.MaxNoodle * maxDensityScale);
            if (IntersectsZeroBand(minX, minY, minZ, maxX, maxY, maxZ, NoodleFreqXZ, NoodleFreqY, NoodleFreqXZ, maxBand, seed ^ 0x41C64E6D, seed ^ 0x1F123BB5))
                return true;
        }

        return false;
    }

    public static CaveSample EvaluateCave(
        float worldX,
        float worldY,
        float worldZ,
        float surfaceHeight,
        int seed,
        IBiomeProvider provider,
        IReadOnlyDictionary<string, BiomeAssetDefinition> biomeCatalog,
        TemplateCatalog templateCatalog,
        StampCatalog? stampCatalog = null)
    {
        if (worldY < 1.0f)
            return default;

        var biome = ResolveBiome(provider.GetBiomeAt(worldX, worldZ), biomeCatalog);
        var caves = biome.Caves;
        if (!caves.Enabled || caves.Density <= 0.001f)
            return default;

        if (worldY < caves.MinY)
            return default;

        var templateHint = BiomeMacroWorld.SampleTemplateCaveHint(
            worldX,
            worldZ,
            seed,
            provider,
            biomeCatalog,
            templateCatalog,
            stampCatalog);

        if (templateHint.SuppressCaves)
            return default;

        bool carvedByGraph = false;
        bool isSurfaceOpening = false;
        string? aquiferFluid = null;
        float aquiferTopY = float.NegativeInfinity;

        int rx0 = FloorDiv((int)MathF.Floor(worldX - MaxRegionOverlapMargin), RegionWorldSize);
        int rx1 = FloorDiv((int)MathF.Floor(worldX + MaxRegionOverlapMargin), RegionWorldSize);
        int rz0 = FloorDiv((int)MathF.Floor(worldZ - MaxRegionOverlapMargin), RegionWorldSize);
        int rz1 = FloorDiv((int)MathF.Floor(worldZ + MaxRegionOverlapMargin), RegionWorldSize);

        int providerToken = RuntimeHelpers.GetHashCode(provider);
        int worldHeight = OctreeBiomeTerrainGenerator.WorldHeight;
        int seaKey = (int)MathF.Round(OctreeBiomeTerrainGenerator.SeaLevel);

        var p = new Vector3(worldX, worldY, worldZ);
        float wallPerturb = (Noise3D(worldX * 0.14f, worldY * 0.14f, worldZ * 0.14f, seed ^ 0x1B873593) - 0.5f) * 2.2f;

        for (int rz = rz0; rz <= rz1; rz++)
        {
            for (int rx = rx0; rx <= rx1; rx++)
            {
                var net = GetOrBuildNetwork(
                    new CaveRegionKey(seed, rx, rz, worldHeight, seaKey, providerToken),
                    provider,
                    biomeCatalog,
                    templateCatalog,
                    stampCatalog);

                for (int i = 0; i < net.Seeds.Count; i++)
                {
                    var s = net.Seeds[i];
                    if (!s.ContainsPoint(worldX, worldY, worldZ))
                        continue;

                    float dist = Vector3.Distance(p, s.Center);
                    float effectiveRadius = s.Radius + wallPerturb;
                    if (dist <= effectiveRadius)
                    {
                        carvedByGraph = true;
                        if (s.IsSurfaceOpening)
                            isSurfaceOpening = true;

                        if (s.FluidId is not null && worldY <= s.AquiferTopY)
                        {
                            aquiferFluid = s.FluidId;
                            aquiferTopY = MathF.Max(aquiferTopY, s.AquiferTopY);
                        }
                    }
                }

                for (int i = 0; i < net.Segments.Count; i++)
                {
                    var seg = net.Segments[i];
                    if (!seg.ContainsPoint(worldX, worldY, worldZ))
                        continue;

                    float dist = DistancePointToSegment(p, seg.A, seg.B, out float t);
                    float radius = seg.RadiusA + ((seg.RadiusB - seg.RadiusA) * t) + (wallPerturb * 0.75f);
                    if (dist <= radius)
                    {
                        carvedByGraph = true;
                        if (seg.IsSurfaceOpening)
                            isSurfaceOpening = true;

                        if (seg.FluidId is not null && worldY <= seg.AquiferTopY)
                        {
                            aquiferFluid = seg.FluidId;
                            aquiferTopY = MathF.Max(aquiferTopY, seg.AquiferTopY);
                        }
                    }
                }
            }
        }

        // Depth gating for 3D noise caves so surface terrain remains mostly intact outside openings.
        float depthBelowSurface = surfaceHeight - worldY;
        float minCover = templateHint.PreferSurfaceOpening
            ? MathF.Min(1.5f, caves.MinDepthBelowSurface)
            : caves.MinDepthBelowSurface;

        bool carvedByNoise = false;
        if (depthBelowSurface >= minCover)
        {
            float surfaceFade = Math.Clamp((depthBelowSurface - minCover) / 6.0f, 0.25f, 1.0f);
            float floorFade = Math.Clamp((worldY - caves.MinY) / 4.0f, 0.0f, 1.0f);
            float densityScale = Math.Clamp(caves.Density, 0.05f, 2.0f) * surfaceFade * floorFade;

            // 1. Cheese caves: large irregular chambers via thresholded 3D noise
            if (caves.CheeseStrength > 0.01f)
            {
                float cheese = Fbm3D(worldX * CheeseFreqXZ, worldY * CheeseFreqY, worldZ * CheeseFreqXZ, seed ^ 0x2C1B3C6D);
                float threshold = 0.76f - (0.14f * caves.CheeseStrength * densityScale);
                if (cheese > threshold)
                    carvedByNoise = true;
            }

            // 2. Spaghetti caves: intersecting near-zero bands of two 3D noise fields
            if (!carvedByNoise && caves.SpaghettiStrength > 0.01f)
            {
                float sA = Noise3D(worldX * SpaghettiFreqXZ, worldY * SpaghettiFreqY, worldZ * SpaghettiFreqXZ, seed ^ 0x517CC1B7) - 0.5f;
                float sB = Noise3D(worldX * SpaghettiFreqXZ, worldY * SpaghettiFreqY, worldZ * SpaghettiFreqXZ, seed ^ 0x6C078965) - 0.5f;
                float band = 0.045f + (0.045f * caves.SpaghettiStrength * densityScale);
                if (MathF.Abs(sA) < band && MathF.Abs(sB) < band)
                    carvedByNoise = true;
            }

            // 3. Noodle caves: narrower high-frequency passages
            if (!carvedByNoise && caves.NoodleStrength > 0.01f)
            {
                float nA = Noise3D(worldX * NoodleFreqXZ, worldY * NoodleFreqY, worldZ * NoodleFreqXZ, seed ^ 0x41C64E6D) - 0.5f;
                float nB = Noise3D(worldX * NoodleFreqXZ, worldY * NoodleFreqY, worldZ * NoodleFreqXZ, seed ^ 0x1F123BB5) - 0.5f;
                float band = 0.026f + (0.026f * caves.NoodleStrength * densityScale);
                if (MathF.Abs(nA) < band && MathF.Abs(nB) < band)
                    carvedByNoise = true;
            }
        }

        if (!carvedByGraph && !carvedByNoise)
            return default;

        // If noise carved near an aquifer seed or deep lava zone, check local aquifer envelope.
        if (aquiferFluid is null && caves.AquiferChance > 0.01f && depthBelowSurface > 8f)
        {
            float aqField = Noise3D(worldX * 0.018f, worldY * 0.012f, worldZ * 0.018f, seed ^ 0x3A2E19F1);
            if (aqField > (1.0f - (caves.AquiferChance * 0.45f)))
            {
                bool useLava = caves.AllowLava && worldY <= caves.LavaMaxY &&
                               Noise3D(worldX * 0.02f, worldY * 0.02f, worldZ * 0.02f, seed ^ 0x7F4A7C15) > 0.55f;
                aquiferFluid = useLava ? "lava" : "water";
                aquiferTopY = MathF.Floor(worldY / 6f) * 6f + 2.5f;
                if (worldY > aquiferTopY)
                    aquiferFluid = null;
            }
        }

        return new CaveSample(
            IsCarved: true,
            IsSurfaceOpening: isSurfaceOpening || (depthBelowSurface < 2.0f),
            FluidId: aquiferFluid,
            AquiferTopY: aquiferTopY);
    }

    private readonly record struct ConservativeCaveEnvelope(
        bool Enabled,
        float MinY,
        float MaxDensity,
        float MaxCheese,
        float MaxSpaghetti,
        float MaxNoodle);

    private static ConservativeCaveEnvelope ComputeConservativeCaveEnvelope(
        int minX,
        int minZ,
        int maxX,
        int maxZ,
        IBiomeProvider provider,
        IReadOnlyDictionary<string, BiomeAssetDefinition> catalog)
    {
        HashSet<string>? candidateNames = null;
        if (provider is IBiomeCaveBoundsProvider boundsProvider)
        {
            var set = _threadBiomeSet ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            set.Clear();
            if (boundsProvider.TryGetBiomesInBounds(minX, minZ, maxX, maxZ, set) && set.Count > 0)
                candidateNames = set;
        }

        bool anyEnabled = false;
        float minY = float.MaxValue;
        float maxDensity = 0f;
        float maxCheese = 0f;
        float maxSpaghetti = 0f;
        float maxNoodle = 0f;

        if (candidateNames is not null)
        {
            foreach (string name in candidateNames)
            {
                var c = ResolveBiome(name, catalog).Caves;
                if (!c.Enabled || c.Density <= 0.001f)
                    continue;
                anyEnabled = true;
                minY = MathF.Min(minY, c.MinY);
                maxDensity = MathF.Max(maxDensity, c.Density);
                maxCheese = MathF.Max(maxCheese, c.CheeseStrength);
                maxSpaghetti = MathF.Max(maxSpaghetti, c.SpaghettiStrength);
                maxNoodle = MathF.Max(maxNoodle, c.NoodleStrength);
            }
        }
        else
        {
            foreach (var kv in catalog)
            {
                var c = kv.Value.Caves;
                if (!c.Enabled || c.Density <= 0.001f)
                    continue;
                anyEnabled = true;
                minY = MathF.Min(minY, c.MinY);
                maxDensity = MathF.Max(maxDensity, c.Density);
                maxCheese = MathF.Max(maxCheese, c.CheeseStrength);
                maxSpaghetti = MathF.Max(maxSpaghetti, c.SpaghettiStrength);
                maxNoodle = MathF.Max(maxNoodle, c.NoodleStrength);
            }
        }

        return anyEnabled
            ? new ConservativeCaveEnvelope(true, minY, maxDensity, maxCheese, maxSpaghetti, maxNoodle)
            : default;
    }

    private static CaveRegionNetwork GetOrBuildNetwork(
        CaveRegionKey key,
        IBiomeProvider provider,
        IReadOnlyDictionary<string, BiomeAssetDefinition> biomeCatalog,
        TemplateCatalog templateCatalog,
        StampCatalog? stampCatalog)
    {
        if (_networkCache.TryGetValue(key, out var cached))
            return cached;

        var built = BuildRegionNetwork(key, provider, biomeCatalog, templateCatalog, stampCatalog);
        if (_networkCache.TryAdd(key, built))
        {
            _networkFifo.Enqueue(key);
            TrimCache(_networkCache, _networkFifo);
        }
        return _networkCache.GetOrAdd(key, built);
    }

    private static IReadOnlyList<CaveSeedNode> GetOrBuildSeeds(
        CaveRegionKey key,
        IBiomeProvider provider,
        IReadOnlyDictionary<string, BiomeAssetDefinition> biomeCatalog,
        TemplateCatalog templateCatalog,
        StampCatalog? stampCatalog)
    {
        if (_seedCache.TryGetValue(key, out var cached))
            return cached;

        var built = GenerateRegionSeeds(key, provider, biomeCatalog, templateCatalog, stampCatalog);
        if (_seedCache.TryAdd(key, built))
        {
            _seedFifo.Enqueue(key);
            TrimCache(_seedCache, _seedFifo);
        }
        return _seedCache.GetOrAdd(key, built);
    }

    private static void TrimCache<TValue>(
        ConcurrentDictionary<CaveRegionKey, TValue> cache,
        ConcurrentQueue<CaveRegionKey> fifo)
    {
        while (cache.Count > MaxCachedRegions && fifo.TryDequeue(out var oldest))
            cache.TryRemove(oldest, out _);
    }

    private static IReadOnlyList<CaveSeedNode> GenerateRegionSeeds(
        CaveRegionKey key,
        IBiomeProvider provider,
        IReadOnlyDictionary<string, BiomeAssetDefinition> biomeCatalog,
        TemplateCatalog templateCatalog,
        StampCatalog? stampCatalog)
    {
        var seeds = new List<CaveSeedNode>(12);
        float cellSize = (float)RegionWorldSize / SeedGridCellsPerAxis;
        float originX = key.RegionX * RegionWorldSize;
        float originZ = key.RegionZ * RegionWorldSize;

        for (int gz = 0; gz < SeedGridCellsPerAxis; gz++)
        {
            for (int gx = 0; gx < SeedGridCellsPerAxis; gx++)
            {
                int cellHash = HashCoords(key.Seed, key.RegionX * SeedGridCellsPerAxis + gx, key.RegionZ * SeedGridCellsPerAxis + gz);
                var rng = new DeterministicRng(cellHash);

                float wx = originX + ((gx + 0.2f + (rng.Next01() * 0.6f)) * cellSize);
                float wz = originZ + ((gz + 0.2f + (rng.Next01() * 0.6f)) * cellSize);

                var biome = ResolveBiome(provider.GetBiomeAt(wx, wz), biomeCatalog);
                var caves = biome.Caves;
                if (!caves.Enabled || caves.Density <= 0.01f)
                    continue;

                var hint = BiomeMacroWorld.SampleTemplateCaveHint(wx, wz, key.Seed, provider, biomeCatalog, templateCatalog, stampCatalog);
                if (hint.SuppressCaves || !hint.AllowSeeds)
                    continue;

                float spawnChance = Math.Clamp(0.45f * caves.Density * hint.SeedWeight, 0f, 0.95f);
                if (rng.Next01() > spawnChance)
                    continue;

                float surfaceH = BiomeMacroWorld.SampleTerrain(wx, wz, key.Seed, provider, biomeCatalog, templateCatalog, stampCatalog).Height;
                float minY = MathF.Max(2f, caves.MinY + 2f);
                float maxY = surfaceH - MathF.Max(2f, caves.MinDepthBelowSurface);
                if (maxY <= minY + 3f)
                    continue;

                bool isSurfaceOpening = hint.PreferSurfaceOpening || (rng.Next01() < caves.SurfaceOpeningChance);
                float wy = isSurfaceOpening
                    ? Math.Clamp(surfaceH - 1.0f - (rng.Next01() * 3.0f), minY, surfaceH - 0.5f)
                    : minY + (rng.Next01() * (maxY - minY));

                float radius = isSurfaceOpening
                    ? 3.2f + (rng.Next01() * 2.5f)
                    : 4.5f + (rng.Next01() * 5.5f);

                string? fluidId = null;
                float aquiferTopY = float.NegativeInfinity;
                if (!isSurfaceOpening && wy < OctreeBiomeTerrainGenerator.SeaLevel && rng.Next01() < caves.AquiferChance)
                {
                    bool useLava = caves.AllowLava && wy <= caves.LavaMaxY && rng.Next01() < 0.45f;
                    fluidId = useLava ? "lava" : "water";
                    aquiferTopY = wy - (radius * 0.25f);
                }

                seeds.Add(new CaveSeedNode(new Vector3(wx, wy, wz), radius, isSurfaceOpening, fluidId, aquiferTopY));
            }
        }

        return seeds;
    }

    private static CaveRegionNetwork BuildRegionNetwork(
        CaveRegionKey key,
        IBiomeProvider provider,
        IReadOnlyDictionary<string, BiomeAssetDefinition> biomeCatalog,
        TemplateCatalog templateCatalog,
        StampCatalog? stampCatalog)
    {
        var seeds = GetOrBuildSeeds(key, provider, biomeCatalog, templateCatalog, stampCatalog);
        if (seeds.Count == 0)
            return CaveRegionNetwork.Empty;

        var segments = new List<CaveConnectorSegment>(seeds.Count * 2);
        var rng = new DeterministicRng(HashCoords(key.Seed ^ 0x517CC1B7, key.RegionX, key.RegionZ));

        // 1. Connect seeds within the region via Prim's MST for guaranteed backbone connectivity.
        var connected = new bool[seeds.Count];
        connected[0] = true;
        int connectedCount = 1;

        while (connectedCount < seeds.Count)
        {
            int bestFrom = -1;
            int bestTo = -1;
            float bestDistSq = float.MaxValue;

            for (int i = 0; i < seeds.Count; i++)
            {
                if (!connected[i])
                    continue;

                for (int j = 0; j < seeds.Count; j++)
                {
                    if (connected[j])
                        continue;

                    float dSq = Vector3.DistanceSquared(seeds[i].Center, seeds[j].Center);
                    if (dSq < bestDistSq)
                    {
                        bestDistSq = dSq;
                        bestFrom = i;
                        bestTo = j;
                    }
                }
            }

            if (bestFrom < 0 || bestTo < 0)
                break;

            connected[bestTo] = true;
            connectedCount++;

            if (bestDistSq <= 88f * 88f)
                AddConnector(segments, seeds[bestFrom], seeds[bestTo], rng);
        }

        // 2. Add a couple of cross-region links (+X and +Z) so cave networks span region borders.
        LinkNeighborRegion(key, key.RegionX + 1, key.RegionZ, seeds, segments, rng, provider, biomeCatalog, templateCatalog, stampCatalog);
        LinkNeighborRegion(key, key.RegionX, key.RegionZ + 1, seeds, segments, rng, provider, biomeCatalog, templateCatalog, stampCatalog);

        return new CaveRegionNetwork(seeds, segments);
    }

    private static void LinkNeighborRegion(
        CaveRegionKey key,
        int neighborRx,
        int neighborRz,
        IReadOnlyList<CaveSeedNode> localSeeds,
        List<CaveConnectorSegment> segments,
        DeterministicRng rng,
        IBiomeProvider provider,
        IReadOnlyDictionary<string, BiomeAssetDefinition> biomeCatalog,
        TemplateCatalog templateCatalog,
        StampCatalog? stampCatalog)
    {
        var neighborKey = key with { RegionX = neighborRx, RegionZ = neighborRz };
        var neighborSeeds = GetOrBuildSeeds(neighborKey, provider, biomeCatalog, templateCatalog, stampCatalog);
        if (neighborSeeds.Count == 0 || localSeeds.Count == 0)
            return;

        int bestA = -1;
        int bestB = -1;
        float bestDistSq = 84f * 84f;

        for (int i = 0; i < localSeeds.Count; i++)
        {
            for (int j = 0; j < neighborSeeds.Count; j++)
            {
                float dSq = Vector3.DistanceSquared(localSeeds[i].Center, neighborSeeds[j].Center);
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    bestA = i;
                    bestB = j;
                }
            }
        }

        if (bestA >= 0 && bestB >= 0)
            AddConnector(segments, localSeeds[bestA], neighborSeeds[bestB], rng);
    }

    private static void AddConnector(
        List<CaveConnectorSegment> segments,
        CaveSeedNode a,
        CaveSeedNode b,
        DeterministicRng rng)
    {
        // Midpoint bend so tunnels aren't rigid straight tubes.
        Vector3 mid = (a.Center + b.Center) * 0.5f;
        mid.X += (rng.Next01() - 0.5f) * 10f;
        mid.Y += (rng.Next01() - 0.5f) * 6f;
        mid.Z += (rng.Next01() - 0.5f) * 10f;
        mid.Y = MathF.Max(3f, mid.Y);

        float rA = Math.Clamp(a.Radius * 0.45f, 2.0f, 3.8f);
        float rM = 2.2f + (rng.Next01() * 1.4f);
        float rB = Math.Clamp(b.Radius * 0.45f, 2.0f, 3.8f);

        bool opening = a.IsSurfaceOpening || b.IsSurfaceOpening;
        string? fluidId = a.FluidId ?? b.FluidId;
        float aqY = MathF.Max(a.AquiferTopY, b.AquiferTopY);

        segments.Add(new CaveConnectorSegment(a.Center, mid, rA, rM, opening, fluidId, aqY));
        segments.Add(new CaveConnectorSegment(mid, b.Center, rM, rB, opening, fluidId, aqY));
    }

    private static BiomeAssetDefinition ResolveBiome(
        string biomeName,
        IReadOnlyDictionary<string, BiomeAssetDefinition> catalog)
    {
        if (catalog.TryGetValue(biomeName, out var exact))
            return exact;

        foreach (var kv in catalog)
        {
            if (string.Equals(kv.Key, biomeName, StringComparison.OrdinalIgnoreCase))
                return kv.Value;
        }

        return catalog.Values.OrderBy(static b => b.Name, StringComparer.Ordinal).First();
    }

    private static float DistancePointToSegment(Vector3 p, Vector3 a, Vector3 b, out float t)
    {
        Vector3 ab = b - a;
        float lenSq = Vector3.Dot(ab, ab);
        if (lenSq <= 1e-5f)
        {
            t = 0f;
            return Vector3.Distance(p, a);
        }

        t = Math.Clamp(Vector3.Dot(p - a, ab) / lenSq, 0f, 1f);
        return Vector3.Distance(p, a + (ab * t));
    }

    private static bool IntersectsZeroBand(
        int minX, int minY, int minZ,
        int maxX, int maxY, int maxZ,
        float fx, float fy, float fz,
        float maxBand,
        int seedA,
        int seedB)
    {
        var (minA, maxA) = Noise3DRange(minX, minY, minZ, maxX, maxY, maxZ, fx, fy, fz, seedA);
        if ((maxA - 0.5f) <= -maxBand || (minA - 0.5f) >= maxBand)
            return false;

        var (minB, maxB) = Noise3DRange(minX, minY, minZ, maxX, maxY, maxZ, fx, fy, fz, seedB);
        if ((maxB - 0.5f) <= -maxBand || (minB - 0.5f) >= maxBand)
            return false;

        return true;
    }

    private static (float Min, float Max) Noise3DRange(
        int minX, int minY, int minZ,
        int maxX, int maxY, int maxZ,
        float fx, float fy, float fz,
        int seed)
    {
        int ix0 = (int)MathF.Floor(minX * fx);
        int ix1 = (int)MathF.Floor(maxX * fx);
        int iy0 = (int)MathF.Floor(minY * fy);
        int iy1 = (int)MathF.Floor(maxY * fy);
        int iz0 = (int)MathF.Floor(minZ * fz);
        int iz1 = (int)MathF.Floor(maxZ * fz);

        if (ix0 == ix1 && iy0 == iy1 && iz0 == iz1)
        {
            float x0 = minX * fx, x1 = maxX * fx;
            float y0 = minY * fy, y1 = maxY * fy;
            float z0 = minZ * fz, z1 = maxZ * fz;

            float c000 = Noise3D(x0, y0, z0, seed);
            float c100 = Noise3D(x1, y0, z0, seed);
            float c010 = Noise3D(x0, y1, z0, seed);
            float c110 = Noise3D(x1, y1, z0, seed);
            float c001 = Noise3D(x0, y0, z1, seed);
            float c101 = Noise3D(x1, y0, z1, seed);
            float c011 = Noise3D(x0, y1, z1, seed);
            float c111 = Noise3D(x1, y1, z1, seed);

            float minVal = MathF.Min(MathF.Min(MathF.Min(c000, c100), MathF.Min(c010, c110)),
                                     MathF.Min(MathF.Min(c001, c101), MathF.Min(c011, c111)));
            float maxVal = MathF.Max(MathF.Max(MathF.Max(c000, c100), MathF.Max(c010, c110)),
                                     MathF.Max(MathF.Max(c001, c101), MathF.Max(c011, c111)));
            return (minVal, maxVal);
        }

        float cx = (minX + maxX) * 0.5f;
        float cy = (minY + maxY) * 0.5f;
        float cz = (minZ + maxZ) * 0.5f;
        float hx = (maxX - minX) * 0.5f;
        float hy = (maxY - minY) * 0.5f;
        float hz = (maxZ - minZ) * 0.5f;

        float center = Noise3D(cx * fx, cy * fy, cz * fz, seed);
        float lip = 1.5f * ((fx * hx) + (fy * hy) + (fz * hz));
        return (MathF.Max(0f, center - lip), MathF.Min(1f, center + lip));
    }

    private static float Fbm3D(float x, float y, float z, int seed)
    {
        float n0 = Noise3D(x, y, z, seed);
        float n1 = Noise3D(x * FbmOctave2Ratio, y * FbmOctave2Ratio, z * FbmOctave2Ratio, seed ^ 0x27D4EB2D);
        return (n0 * FbmWeight0) + (n1 * FbmWeight1);
    }

    private static float Noise3D(float x, float y, float z, int seed)
    {
        int x0 = (int)MathF.Floor(x);
        int y0 = (int)MathF.Floor(y);
        int z0 = (int)MathF.Floor(z);
        float fx = x - x0;
        float fy = y - y0;
        float fz = z - z0;
        float sx = fx * fx * (3f - (2f * fx));
        float sy = fy * fy * (3f - (2f * fy));
        float sz = fz * fz * (3f - (2f * fz));

        float c000 = Hash3D01(x0, y0, z0, seed);
        float c100 = Hash3D01(x0 + 1, y0, z0, seed);
        float c010 = Hash3D01(x0, y0 + 1, z0, seed);
        float c110 = Hash3D01(x0 + 1, y0 + 1, z0, seed);
        float c001 = Hash3D01(x0, y0, z0 + 1, seed);
        float c101 = Hash3D01(x0 + 1, y0, z0 + 1, seed);
        float c011 = Hash3D01(x0, y0 + 1, z0 + 1, seed);
        float c111 = Hash3D01(x0 + 1, y0 + 1, z0 + 1, seed);

        float x00 = c000 + ((c100 - c000) * sx);
        float x10 = c010 + ((c110 - c010) * sx);
        float x01 = c001 + ((c101 - c001) * sx);
        float x11 = c011 + ((c111 - c011) * sx);

        float y0v = x00 + ((x10 - x00) * sy);
        float y1v = x01 + ((x11 - x01) * sy);
        return y0v + ((y1v - y0v) * sz);
    }

    private static float Hash3D01(int x, int y, int z, int seed)
    {
        unchecked
        {
            uint h = (uint)(x * 374761393) ^ (uint)(y * 668265263) ^ (uint)(z * 2147483647) ^ (uint)seed;
            h ^= h >> 13;
            h *= 1274126177u;
            h ^= h >> 16;
            return (h & 0x00FFFFFFu) / 16777215f;
        }
    }

    private static int HashCoords(int seed, int x, int z)
    {
        unchecked
        {
            int h = seed;
            h = (h * 397) ^ (x * 73856093);
            h = (h * 397) ^ (z * 19349663);
            return h == 0 ? 1 : h;
        }
    }

    private static int FloorDiv(int a, int b)
    {
        int q = a / b;
        int r = a % b;
        return (r != 0 && ((r < 0) != (b < 0))) ? q - 1 : q;
    }

    private readonly record struct CaveRegionKey(
        int Seed,
        int RegionX,
        int RegionZ,
        int WorldHeight,
        int SeaLevelKey,
        int ProviderToken);

    private sealed class CaveRegionNetwork(
        IReadOnlyList<CaveSeedNode> seeds,
        IReadOnlyList<CaveConnectorSegment> segments)
    {
        public static readonly CaveRegionNetwork Empty = new(Array.Empty<CaveSeedNode>(), Array.Empty<CaveConnectorSegment>());
        public IReadOnlyList<CaveSeedNode> Seeds { get; } = seeds;
        public IReadOnlyList<CaveConnectorSegment> Segments { get; } = segments;
    }

    private readonly struct CaveSeedNode
    {
        public readonly Vector3 Center;
        public readonly float Radius;
        public readonly bool IsSurfaceOpening;
        public readonly string? FluidId;
        public readonly float AquiferTopY;
        private readonly float _minX, _minY, _minZ, _maxX, _maxY, _maxZ;

        public CaveSeedNode(Vector3 center, float radius, bool isSurfaceOpening, string? fluidId, float aquiferTopY)
        {
            Center = center;
            Radius = radius;
            IsSurfaceOpening = isSurfaceOpening;
            FluidId = fluidId;
            AquiferTopY = aquiferTopY;
            float pad = radius + 2.0f;
            _minX = center.X - pad;
            _minY = center.Y - pad;
            _minZ = center.Z - pad;
            _maxX = center.X + pad;
            _maxY = center.Y + pad;
            _maxZ = center.Z + pad;
        }

        public bool ContainsPoint(float x, float y, float z)
            => x >= _minX && x <= _maxX && y >= _minY && y <= _maxY && z >= _minZ && z <= _maxZ;

        public bool Intersects(int minX, int minY, int minZ, int maxX, int maxY, int maxZ)
            => _maxX >= minX && _minX <= maxX && _maxY >= minY && _minY <= maxY && _maxZ >= minZ && _minZ <= maxZ;
    }

    private readonly struct CaveConnectorSegment
    {
        public readonly Vector3 A;
        public readonly Vector3 B;
        public readonly float RadiusA;
        public readonly float RadiusB;
        public readonly bool IsSurfaceOpening;
        public readonly string? FluidId;
        public readonly float AquiferTopY;
        private readonly float _minX, _minY, _minZ, _maxX, _maxY, _maxZ;

        public CaveConnectorSegment(Vector3 a, Vector3 b, float radiusA, float radiusB, bool isSurfaceOpening, string? fluidId, float aquiferTopY)
        {
            A = a;
            B = b;
            RadiusA = radiusA;
            RadiusB = radiusB;
            IsSurfaceOpening = isSurfaceOpening;
            FluidId = fluidId;
            AquiferTopY = aquiferTopY;
            float pad = MathF.Max(radiusA, radiusB) + 2.0f;
            _minX = MathF.Min(a.X, b.X) - pad;
            _minY = MathF.Min(a.Y, b.Y) - pad;
            _minZ = MathF.Min(a.Z, b.Z) - pad;
            _maxX = MathF.Max(a.X, b.X) + pad;
            _maxY = MathF.Max(a.Y, b.Y) + pad;
            _maxZ = MathF.Max(a.Z, b.Z) + pad;
        }

        public bool ContainsPoint(float x, float y, float z)
            => x >= _minX && x <= _maxX && y >= _minY && y <= _maxY && z >= _minZ && z <= _maxZ;

        public bool Intersects(int minX, int minY, int minZ, int maxX, int maxY, int maxZ)
            => _maxX >= minX && _minX <= maxX && _maxY >= minY && _minY <= maxY && _maxZ >= minZ && _minZ <= maxZ;
    }

    private struct DeterministicRng
    {
        private uint _state;

        public DeterministicRng(int seed)
        {
            _state = seed == 0 ? 0x6D2B79F5u : (uint)seed;
        }

        public float Next01()
        {
            uint x = _state;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            _state = x;
            return (x & 0x00FFFFFFu) / 16777216f;
        }
    }
}
