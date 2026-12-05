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

public static class OctreeBiomeTerrainGenerator
{
    public const float DefaultLegacySeaLevel = 6.0f;
    public const float WaterSurfaceRecess = 0.12f;

    public static int WorldHeight { get; set; } = 64;
    public static float SeaLevel { get; set; } = DefaultLegacySeaLevel;
    public static float WaterSurfaceY => SeaLevel - WaterSurfaceRecess;

    public static void ConfigureWorldScale(int worldHeight, float? seaLevelOverride = null)
    {
        int clampedHeight = Math.Clamp(worldHeight, 128, 512);
        float targetSea = seaLevelOverride.HasValue
            ? Math.Clamp(seaLevelOverride.Value, 4f, clampedHeight - 32f)
            : MathF.Floor(clampedHeight / 3f);

        bool changed = WorldHeight != clampedHeight || MathF.Abs(SeaLevel - targetSea) > 0.01f;
        WorldHeight = clampedHeight;
        SeaLevel = targetSea;
        if (changed)
        {
            BiomeMacroWorld.ClearCache();
            CaveMacroWorld.ClearCache();
        }
    }

    private enum NodeOccupancy
    {
        Mixed = 0,
        Empty = 1,
        Solid = 2,
        Water = 3,
    }

    private readonly record struct LayeredVoxelSpec(
        string BlockId,
        string? ResourceId,
        string? CoverId,
        string LegacyMaterial);

    /// <summary>
    /// Pre-sampled 2D height & biome column cache for a single octree volume.
    /// </summary>
    internal sealed class TerrainColumnCache
    {
        private const int Capacity = 512;
        private readonly Dictionary<(int X, int Z, int Size), Lazy<ColumnSampleCache>> _columns = new();
        private readonly Queue<(int X, int Z, int Size)> _insertionOrder = new();

        public ColumnSampleCache GetOrAdd(int x, int z, int size, Func<ColumnSampleCache> create)
        {
            Lazy<ColumnSampleCache>? column;
            var key = (x, z, size);
            lock (_columns)
            {
                if (!_columns.TryGetValue(key, out column))
                {
                    if (_columns.Count == Capacity)
                        _columns.Remove(_insertionOrder.Dequeue());
                    column = new Lazy<ColumnSampleCache>(create);
                    _columns.Add(key, column);
                    _insertionOrder.Enqueue(key);
                }
            }
            try
            {
                return column.Value;
            }
            catch
            {
                lock (_columns)
                {
                    if (_columns.TryGetValue(key, out var failed) && failed == column)
                        _columns[key] = new Lazy<ColumnSampleCache>(create);
                }
                throw;
            }
        }
    }

    internal sealed class ColumnSampleCache
    {
        public readonly int OriginX;
        public readonly int OriginZ;
        public readonly int WorldSize;
        public readonly int CornerStride;
        public readonly int Seed;
        public readonly IBiomeProvider Provider;
        public readonly IReadOnlyDictionary<string, BiomeAssetDefinition> Catalog;
        public readonly TemplateCatalog Templates;
        public readonly StampCatalog? Stamps;
        public readonly float[] CornerHeights;
        public readonly float[] CenterHeights;
        public readonly string[] CenterBiomes;
        public readonly string[] CenterSymbols;

        public ColumnSampleCache(
            int originX,
            int originZ,
            int worldSize,
            int seed,
            IBiomeProvider provider,
            IReadOnlyDictionary<string, BiomeAssetDefinition> catalog,
            TemplateCatalog templateCatalog,
            StampCatalog? stampCatalog)
        {
            OriginX = originX;
            OriginZ = originZ;
            WorldSize = worldSize;
            Seed = seed;
            Provider = provider;
            Catalog = catalog;
            Templates = templateCatalog;
            Stamps = stampCatalog;
            CornerStride = worldSize + 1;
            CornerHeights = new float[CornerStride * CornerStride];
            CenterHeights = new float[worldSize * worldSize];
            CenterBiomes = new string[worldSize * worldSize];
            CenterSymbols = new string[worldSize * worldSize];

            for (int lz = 0; lz <= worldSize; lz++)
            {
                int row = lz * CornerStride;
                float wz = originZ + lz;
                for (int lx = 0; lx <= worldSize; lx++)
                {
                    CornerHeights[row + lx] = BiomeMacroWorld.SampleTerrain(
                        originX + lx,
                        wz,
                        seed,
                        provider,
                        catalog,
                        templateCatalog,
                        stampCatalog).Height;
                }
            }

            for (int lz = 0; lz < worldSize; lz++)
            {
                int row = lz * worldSize;
                float wz = originZ + lz + 0.5f;
                for (int lx = 0; lx < worldSize; lx++)
                {
                    var sample = BiomeMacroWorld.SampleTerrain(
                        originX + lx + 0.5f,
                        wz,
                        seed,
                        provider,
                        catalog,
                        templateCatalog,
                        stampCatalog);
                    int idx = row + lx;
                    CenterHeights[idx] = sample.Height;
                    CenterBiomes[idx] = sample.BiomeName;
                    CenterSymbols[idx] = sample.Symbol;
                }
            }
        }

        public float GetCornerHeight(int worldX, int worldZ)
        {
            int lx = Math.Clamp(worldX - OriginX, 0, WorldSize);
            int lz = Math.Clamp(worldZ - OriginZ, 0, WorldSize);
            return CornerHeights[(lz * CornerStride) + lx];
        }

        public float GetCenterHeight(int worldX, int worldZ)
        {
            int lx = Math.Clamp(worldX - OriginX, 0, WorldSize - 1);
            int lz = Math.Clamp(worldZ - OriginZ, 0, WorldSize - 1);
            return CenterHeights[(lz * WorldSize) + lx];
        }

        public (string BiomeName, string Symbol, float Height) GetCenterSample(int worldX, int worldZ)
        {
            int lx = Math.Clamp(worldX - OriginX, 0, WorldSize - 1);
            int lz = Math.Clamp(worldZ - OriginZ, 0, WorldSize - 1);
            int idx = (lz * WorldSize) + lx;
            return (CenterBiomes[idx], CenterSymbols[idx], CenterHeights[idx]);
        }

        public float EstimateSlope(int worldX, int worldZ)
        {
            float h00 = GetCornerHeight(worldX, worldZ);
            float h10 = GetCornerHeight(worldX + 1, worldZ);
            float h01 = GetCornerHeight(worldX, worldZ + 1);
            float h11 = GetCornerHeight(worldX + 1, worldZ + 1);
            float minH = MathF.Min(MathF.Min(h00, h10), MathF.Min(h01, h11));
            float maxH = MathF.Max(MathF.Max(h00, h10), MathF.Max(h01, h11));
            return maxH - minH;
        }

        public (float MinHeight, float MaxHeight) SampleHeightRange(int minX, int minZ, int maxX, int maxZ)
        {
            int lx0 = Math.Clamp(minX - OriginX, 0, WorldSize);
            int lz0 = Math.Clamp(minZ - OriginZ, 0, WorldSize);
            int lx1 = Math.Clamp(maxX - OriginX, 0, WorldSize);
            int lz1 = Math.Clamp(maxZ - OriginZ, 0, WorldSize);

            float minH = float.PositiveInfinity;
            float maxH = float.NegativeInfinity;

            for (int lz = lz0; lz <= lz1; lz++)
            {
                int row = lz * CornerStride;
                for (int lx = lx0; lx <= lx1; lx++)
                {
                    float h = CornerHeights[row + lx];
                    if (h < minH) minH = h;
                    if (h > maxH) maxH = h;
                }
            }

            int cx1 = Math.Min(lx1, WorldSize) - 1;
            int cz1 = Math.Min(lz1, WorldSize) - 1;
            for (int lz = lz0; lz <= cz1; lz++)
            {
                int row = lz * WorldSize;
                for (int lx = lx0; lx <= cx1; lx++)
                {
                    float h = CenterHeights[row + lx];
                    if (h < minH) minH = h;
                    if (h > maxH) maxH = h;
                }
            }

            return (minH, maxH);
        }
    }

    public static OctreeBiomeGenerationResult GenerateIntoWorld(
        EditableOctreeWorld world,
        IBiomeProvider biomeProvider,
        IReadOnlyDictionary<string, BiomeAssetDefinition> biomeCatalog,
        OctreeBiomeGenerationSettings settings,
        bool includeCommands = true,
        TemplateCatalog? preloadedTemplates = null,
        bool generateVoxelWater = false,
        StampCatalog? preloadedStamps = null)
        => GenerateIntoWorld(world, biomeProvider, biomeCatalog, settings, includeCommands,
            preloadedTemplates, generateVoxelWater, preloadedStamps, null);

    internal static OctreeBiomeGenerationResult GenerateIntoWorld(
        EditableOctreeWorld world,
        IBiomeProvider biomeProvider,
        IReadOnlyDictionary<string, BiomeAssetDefinition> biomeCatalog,
        OctreeBiomeGenerationSettings settings,
        bool includeCommands,
        TemplateCatalog? preloadedTemplates,
        bool generateVoxelWater,
        StampCatalog? preloadedStamps,
        TerrainColumnCache? sharedColumns)
    {
        if (world is null) throw new ArgumentNullException(nameof(world));
        if (biomeProvider is null) throw new ArgumentNullException(nameof(biomeProvider));
        if (biomeCatalog is null || biomeCatalog.Count == 0)
            throw new ArgumentException("Biome catalog must not be empty.", nameof(biomeCatalog));

        var templateCatalog = preloadedTemplates ?? TemplateAssetCatalog.LoadFromAssetsVfs();
        var stampCatalog = preloadedStamps ?? BiomeMacroWorld.ActiveStampCatalog;

        int maxDepth = Math.Clamp(settings.TargetDepth, 1, 7);
        int worldSize = 1 << maxDepth;

        ColumnSampleCache CreateColumn() => new(
            settings.OriginX,
            settings.OriginZ,
            worldSize,
            settings.Seed,
            biomeProvider,
            biomeCatalog,
            templateCatalog,
            stampCatalog);
        var cache = sharedColumns?.GetOrAdd(settings.OriginX, settings.OriginZ, worldSize, CreateColumn) ?? CreateColumn();

        List<IOctreeEditCommand>? commands = includeCommands ? new List<IOctreeEditCommand>(4096) : null;
        if (commands is not null)
        {
            BuildNodeCommands(
                path: [],
                depth: 0,
                minX: settings.OriginX,
                minY: settings.OriginY,
                minZ: settings.OriginZ,
                size: worldSize,
                maxDepth: maxDepth,
                catalog: biomeCatalog,
                cache: cache,
                generateVoxelWater: generateVoxelWater,
                commands: commands);
        }

        var generated = BuildWorldNodeDirect(
            depth: 0,
            minX: settings.OriginX,
            minY: settings.OriginY,
            minZ: settings.OriginZ,
            size: worldSize,
            maxDepth: maxDepth,
            catalog: biomeCatalog,
            cache: cache,
            generateVoxelWater: generateVoxelWater);

        world.Root.AdoptGeneratedTree(generated.Node);
        int appliedCount = commands?.Count ?? generated.CommandEquivalentCount;
        IReadOnlyList<IOctreeEditCommand> commandOutput = commands is null
            ? Array.Empty<IOctreeEditCommand>()
            : commands;
        return new OctreeBiomeGenerationResult(
            commandOutput,
            world.ComputeDeterministicStateHash(),
            appliedCount);
    }

    private static void BuildNodeCommands(
        List<byte> path,
        int depth,
        int minX,
        int minY,
        int minZ,
        int size,
        int maxDepth,
        IReadOnlyDictionary<string, BiomeAssetDefinition> catalog,
        ColumnSampleCache cache,
        bool generateVoxelWater,
        List<IOctreeEditCommand> commands)
    {
        int maxX = minX + size;
        int maxY = minY + size;
        int maxZ = minZ + size;

        var nodePath = new OctreeNodePath(path);

        if (depth < maxDepth)
        {
            var occupancy = ClassifyNodeOccupancy(minX, minY, minZ, maxX, maxY, maxZ, cache, generateVoxelWater);
            if (occupancy == NodeOccupancy.Empty)
                return;

            if (occupancy == NodeOccupancy.Water)
            {
                ApplyWaterLeafCommands(nodePath, commands);
                return;
            }

            if (occupancy == NodeOccupancy.Solid)
            {
                ApplySolidLeafCommands(nodePath, minX, minY, minZ, maxX, maxY, maxZ, catalog, cache, isExposedSurface: false, submergedFluidId: null, commands);
                return;
            }
        }

        if (depth >= maxDepth)
        {
            float centerHeight = cache.GetCenterHeight(minX, minZ);
            bool baseSolid = minY < centerHeight;
            CaveSample cave = baseSolid
                ? CaveMacroWorld.EvaluateCave(
                    minX + 0.5f,
                    minY + 0.5f,
                    minZ + 0.5f,
                    centerHeight,
                    cache.Seed,
                    cache.Provider,
                    cache.Catalog,
                    cache.Templates,
                    cache.Stamps)
                : default;
            bool leafSolid = baseSolid && !cave.IsCarved;

            if (leafSolid)
            {
                bool isSurface = centerHeight <= maxY && centerHeight > minY;
                string? submergedFluid = (generateVoxelWater && isSurface && minY < SeaLevel && HasSubmergedTopCorner(minX, minY, minZ, maxX, maxY, maxZ, cache))
                    ? "water"
                    : null;
                ApplySolidLeafCommands(nodePath, minX, minY, minZ, maxX, maxY, maxZ, catalog, cache, isExposedSurface: isSurface, submergedFluidId: submergedFluid, commands);

                if (isSurface)
                {
                    AddTopCornerDisplacements(nodePath, minX, minY, minZ, maxX, maxY, maxZ, cache, commands);
                }
            }
            else if (generateVoxelWater)
            {
                string? fluidId = ResolvePostCaveFluid(baseSolid, minY, centerHeight, cave);
                if (fluidId is not null)
                    ApplyFluidLeafCommands(nodePath, fluidId, commands);
            }

            return;
        }

        commands.Add(new SubdivideNodeCommand(nodePath));

        int childSize = size / 2;
        for (byte child = 0; child < 8; child++)
        {
            int cx = minX + (((child & 1) != 0) ? childSize : 0);
            int cy = minY + (((child & 2) != 0) ? childSize : 0);
            int cz = minZ + (((child & 4) != 0) ? childSize : 0);

            path.Add(child);
            BuildNodeCommands(path, depth + 1, cx, cy, cz, childSize, maxDepth, catalog, cache, generateVoxelWater, commands);
            path.RemoveAt(path.Count - 1);
        }
    }

    private static GeneratedNodeResult BuildWorldNodeDirect(
        int depth,
        int minX,
        int minY,
        int minZ,
        int size,
        int maxDepth,
        IReadOnlyDictionary<string, BiomeAssetDefinition> catalog,
        ColumnSampleCache cache,
        bool generateVoxelWater)
    {
        int maxX = minX + size;
        int maxY = minY + size;
        int maxZ = minZ + size;

        if (depth < maxDepth)
        {
            var occupancy = ClassifyNodeOccupancy(minX, minY, minZ, maxX, maxY, maxZ, cache, generateVoxelWater);
            if (occupancy == NodeOccupancy.Empty)
                return new GeneratedNodeResult(new EditableOctreeNode(OctreeCellState.Empty), 0);

            if (occupancy == NodeOccupancy.Water)
                return BuildWaterLeafNode();

            if (occupancy == NodeOccupancy.Solid)
                return BuildSolidLeafNode(minX, minY, minZ, maxX, maxY, maxZ, catalog, cache, isExposedSurface: false, includeSurfaceShaping: false);
        }

        if (depth >= maxDepth)
        {
            float centerHeight = cache.GetCenterHeight(minX, minZ);
            bool baseSolid = minY < centerHeight;
            CaveSample cave = baseSolid
                ? CaveMacroWorld.EvaluateCave(
                    minX + 0.5f,
                    minY + 0.5f,
                    minZ + 0.5f,
                    centerHeight,
                    cache.Seed,
                    cache.Provider,
                    cache.Catalog,
                    cache.Templates,
                    cache.Stamps)
                : default;
            bool leafSolid = baseSolid && !cave.IsCarved;
            if (!leafSolid)
            {
                if (generateVoxelWater)
                {
                    string? fluidId = ResolvePostCaveFluid(baseSolid, minY, centerHeight, cave);
                    if (fluidId is not null)
                        return BuildFluidLeafNode(fluidId);
                }
                return new GeneratedNodeResult(new EditableOctreeNode(OctreeCellState.Empty), 0);
            }

            bool isSurface = centerHeight <= maxY && centerHeight > minY;
            string? submergedFluid = (generateVoxelWater && isSurface && minY < SeaLevel && HasSubmergedTopCorner(minX, minY, minZ, maxX, maxY, maxZ, cache))
                ? "water"
                : null;
            var generated = BuildSolidLeafNode(minX, minY, minZ, maxX, maxY, maxZ, catalog, cache, isExposedSurface: isSurface, includeSurfaceShaping: false, submergedFluidId: submergedFluid);
            var solid = generated.Node;
            int count = generated.CommandEquivalentCount;

            if (isSurface)
                count += ApplyTopCornerDisplacementsDirect(solid, minX, minY, minZ, maxX, maxY, maxZ, cache);

            return new GeneratedNodeResult(solid, count);
        }

        var children = new EditableOctreeNode[8];
        int totalCount = 1;
        int childSize = size / 2;
        for (byte child = 0; child < 8; child++)
        {
            int cx = minX + (((child & 1) != 0) ? childSize : 0);
            int cy = minY + (((child & 2) != 0) ? childSize : 0);
            int cz = minZ + (((child & 4) != 0) ? childSize : 0);

            var childResult = BuildWorldNodeDirect(
                depth + 1,
                cx,
                cy,
                cz,
                childSize,
                maxDepth,
                catalog,
                cache,
                generateVoxelWater);

            children[child] = childResult.Node;
            totalCount += childResult.CommandEquivalentCount;
        }

        return new GeneratedNodeResult(EditableOctreeNode.CreateGeneratedBranch(children), totalCount);
    }

    private static void AddTopCornerDisplacements(
        OctreeNodePath nodePath,
        int minX,
        int minY,
        int minZ,
        int maxX,
        int maxY,
        int maxZ,
        ColumnSampleCache cache,
        List<IOctreeEditCommand> commands)
    {
        AddTopCorner(OctreeCorner.TopLeftFront, minX, minZ);
        AddTopCorner(OctreeCorner.TopRightFront, maxX, minZ);
        AddTopCorner(OctreeCorner.TopLeftBack, minX, maxZ);
        AddTopCorner(OctreeCorner.TopRightBack, maxX, maxZ);

        void AddTopCorner(OctreeCorner corner, int x, int z)
        {
            float h = cache.GetCornerHeight(x, z);
            float deltaY = ComputeTopCornerDelta(h, minY, maxY);
            if (MathF.Abs(deltaY) < 0.01f)
                return;
            commands.Add(new CornerDisplacementCommand(nodePath, corner, new System.Numerics.Vector3(0f, deltaY, 0f)));
        }
    }

    private static int ApplyTopCornerDisplacementsDirect(
        EditableOctreeNode node,
        int minX,
        int minY,
        int minZ,
        int maxX,
        int maxY,
        int maxZ,
        ColumnSampleCache cache)
    {
        int count = 0;
        count += ApplyTopCorner(OctreeCorner.TopLeftFront, minX, minZ);
        count += ApplyTopCorner(OctreeCorner.TopRightFront, maxX, minZ);
        count += ApplyTopCorner(OctreeCorner.TopLeftBack, minX, maxZ);
        count += ApplyTopCorner(OctreeCorner.TopRightBack, maxX, maxZ);
        return count;

        int ApplyTopCorner(OctreeCorner corner, int x, int z)
        {
            float h = cache.GetCornerHeight(x, z);
            float deltaY = ComputeTopCornerDelta(h, minY, maxY);
            if (MathF.Abs(deltaY) < 0.01f)
                return 0;

            node.AddCornerDisplacement(corner, new System.Numerics.Vector3(0f, deltaY, 0f));
            return 1;
        }
    }

    private static float ComputeTopCornerDelta(float sampledHeight, int minY, int maxY)
    {
        float target = Math.Clamp(sampledHeight, minY, maxY);
        float cellSize = Math.Max(1, maxY - minY);
        float raw = target - maxY;
        return Math.Clamp(raw / cellSize, -0.98f, 0f);
    }

    private static LayeredVoxelSpec ResolveLayeredVoxel(
        IReadOnlyDictionary<string, BiomeAssetDefinition> catalog,
        string biomeName,
        float surfaceHeight,
        int worldX,
        int minY,
        int maxY,
        int worldZ,
        float slope,
        bool isExposedSurface,
        int seed)
    {
        BiomeAssetDefinition? biome = null;
        if (!catalog.TryGetValue(biomeName, out biome))
        {
            foreach (var kv in catalog)
            {
                if (string.Equals(kv.Key, biomeName, StringComparison.OrdinalIgnoreCase))
                {
                    biome = kv.Value;
                    break;
                }
            }
        }

        string baseBiomeMat = string.IsNullOrWhiteSpace(biome?.Material) ? "grass" : biome.Material.Trim();
        float depthBelowSurface = surfaceHeight - maxY;

        // 1. Deep underground strata -> Stone (with dynamic ore Resources!)
        if (depthBelowSurface >= 3.0f)
        {
            string? ore = SampleOreResource(worldX, minY, worldZ, seed);
            return new LayeredVoxelSpec("stone", ore, null, "stone");
        }

        // 2. Sub-surface layer -> Sand only near/below sea level, Dirt inland
        if (depthBelowSurface >= 0.8f)
        {
            if (surfaceHeight <= SeaLevel + 1.2f)
                return new LayeredVoxelSpec("sand", null, null, "sand");
            return new LayeredVoxelSpec("dirt", null, null, "dirt");
        }

        // 3. Data-driven CryEngine-style SurfaceLayers (height band + slope band + smooth noise mask)
        if (biome is not null && biome.SurfaceLayers is { Count: > 0 })
        {
            var matched = EvaluateSurfaceLayers(biome, surfaceHeight, worldX, minY, worldZ, slope, isExposedSurface, seed);
            if (matched.HasValue)
                return matched.Value;
        }

        // 4. Fallback defaults for biomes that omit explicit surfaceLayers
        float snowNoise = ((SmoothNoise2D(worldX * 0.022f, worldZ * 0.022f, seed ^ 0x4E35F1A) * 2f) - 1f) * 5.0f
                        + ((SmoothNoise2D(worldX * 0.075f, worldZ * 0.075f, seed ^ 0x19B7C4D) * 2f) - 1f) * 1.8f;
        bool isArctic = string.Equals(biome?.Category, "Arctic", StringComparison.OrdinalIgnoreCase);
        bool isAlpine = string.Equals(biome?.Category, "Alpine", StringComparison.OrdinalIgnoreCase);
        float alpineOffset = WorldHeight >= 128 ? 46.0f : 20.5f;
        float arcticOffset = WorldHeight >= 128 ? 14.0f : 5.0f;
        float baseSnowLine = (isArctic ? (SeaLevel + arcticOffset) : (SeaLevel + alpineOffset)) + snowNoise;
        float slopeSnowPenalty = MathF.Max(0f, slope - 1.15f) * 14.0f;
        float effectiveSnowLine = baseSnowLine + slopeSnowPenalty;

        float cliffSlopeThreshold = isAlpine ? 1.15f : 1.35f;
        if (slope >= cliffSlopeThreshold)
        {
            string? cliffOre = SampleOreResource(worldX, minY, worldZ, seed);
            string? cliffCover = (isExposedSurface && surfaceHeight >= effectiveSnowLine) ? "snow" : null;
            return new LayeredVoxelSpec("stone", cliffOre, cliffCover, "stone");
        }

        if (surfaceHeight <= SeaLevel + 1.15f)
        {
            float gravelNoise = SmoothNoise2D(worldX * 0.11f, worldZ * 0.11f, seed ^ 0x41C64E6D);
            bool gravelPatch = gravelNoise > 0.72f && surfaceHeight < SeaLevel - 1.2f;
            string beachBlock = gravelPatch ? "gravel" : "sand";
            return new LayeredVoxelSpec(beachBlock, null, null, beachBlock);
        }

        if (surfaceHeight >= effectiveSnowLine)
        {
            string baseBlock = surfaceHeight >= baseSnowLine + 6.0f ? "stone" : "dirt";
            string? res = baseBlock == "stone" ? SampleOreResource(worldX, minY, worldZ, seed) : null;
            return new LayeredVoxelSpec(baseBlock, res, isExposedSurface ? "snow" : null, "snow");
        }

        if (string.Equals(baseBiomeMat, "grass", StringComparison.OrdinalIgnoreCase))
        {
            float dryPatch = SmoothNoise2D(worldX * 0.042f, worldZ * 0.042f, seed ^ 0x6C078965);
            string? cover = isExposedSurface ? (dryPatch > 0.72f ? "dry_grass" : "grass") : null;
            return new LayeredVoxelSpec("dirt", null, cover, "grass");
        }

        return new LayeredVoxelSpec(baseBiomeMat, null, null, baseBiomeMat);
    }

    public readonly record struct BiomeSurfaceBlendSample(
        string? SecondaryTopMaterialKey,
        string? SecondaryCoverId,
        float BlendWeight);

    /// <summary>
    /// Samples the secondary (runner-up) biome's natural surface material and cover across organic biome border zones
    /// using the exact multi-biome weights from IBiomeWeightProvider.
    /// Returns BlendWeight in [0..0.50] with exact 0.50 continuity across both 2-way and 3-way biome borders.
    /// </summary>
    public static BiomeSurfaceBlendSample SampleSecondaryBiomeSurface(
        IBiomeProvider? biomeProvider,
        IReadOnlyDictionary<string, BiomeAssetDefinition>? biomeCatalog,
        float worldX,
        float worldY,
        float worldZ,
        float slope,
        int seed,
        List<BiomeWeight>? scratchWeights = null)
    {
        if (biomeProvider is not IBiomeWeightProvider weightProvider || biomeCatalog is null || biomeCatalog.Count == 0)
            return default;

        var weights = scratchWeights ?? new List<BiomeWeight>(4);
        weightProvider.GetBiomeWeights(worldX, worldZ, weights);
        if (weights.Count < 2)
            return default;

        float wA = weights[0].Weight;
        float wB = weights[1].Weight;
        // Relative pair ratio guarantees exact 0.50 handoff at both 2-way and 3-way biome junctions
        float pairRatio = wB / MathF.Max(wA + wB, 1e-4f);

        // Keep biome interiors pure (~70%); smoothly crossfade across the ~20-35m border band [0.14..0.50]
        const float startThreshold = 0.14f;
        if (pairRatio <= startThreshold)
            return default;

        float t = Math.Clamp((pairRatio - startThreshold) / (0.50f - startThreshold), 0f, 1f);
        float blendWeight = t * t * (3f - (2f * t)) * 0.50f;
        if (blendWeight <= 0.004f)
            return default;

        int ix = (int)MathF.Floor(worldX);
        int iy = (int)MathF.Floor(worldY);
        int iz = (int)MathF.Floor(worldZ);

        var secondarySpec = ResolveLayeredVoxel(
            biomeCatalog,
            weights[1].BiomeName,
            surfaceHeight: worldY,
            worldX: ix,
            minY: iy,
            maxY: iy + 1,
            worldZ: iz,
            slope: slope,
            isExposedSurface: true,
            seed: seed);

        string secondaryTopKey = LayeredTextureCompositor.ComposeKey(
            secondarySpec.BlockId,
            secondarySpec.ResourceId,
            secondarySpec.CoverId,
            null,
            OctreeFace.Top);

        return new BiomeSurfaceBlendSample(secondaryTopKey, secondarySpec.CoverId, blendWeight);
    }

    private static LayeredVoxelSpec? EvaluateSurfaceLayers(
        BiomeAssetDefinition biome,
        float surfaceHeight,
        int worldX,
        int minY,
        int worldZ,
        float slope,
        bool isExposedSurface,
        int seed)
    {
        float seaRef = biome.RelativeToSeaLevel ? SeaLevel : 0f;
        var layers = biome.SurfaceLayers;

        for (int i = 0; i < layers.Count; i++)
        {
            var layer = layers[i];
            if (layer.MinSlope.HasValue && slope < layer.MinSlope.Value)
                continue;
            if (layer.MaxSlope.HasValue && slope > layer.MaxSlope.Value)
                continue;

            float jitter = 0f;
            if (layer.NoiseJitter > 0.01f)
            {
                float j0 = (SmoothNoise2D(worldX * 0.025f, worldZ * 0.025f, seed ^ (i * 0x2C1B3C6D)) * 2f) - 1f;
                float j1 = (SmoothNoise2D(worldX * 0.08f, worldZ * 0.08f, seed ^ (i * 0x517CC1B7)) * 2f) - 1f;
                jitter = ((j0 * 0.72f) + (j1 * 0.28f)) * layer.NoiseJitter;
            }

            if (layer.MinHeight.HasValue && surfaceHeight < (seaRef + layer.MinHeight.Value + jitter))
                continue;
            if (layer.MaxHeight.HasValue && surfaceHeight > (seaRef + layer.MaxHeight.Value + jitter))
                continue;

            if (layer.NoiseMin.HasValue || layer.NoiseMax.HasValue)
            {
                float scale = MathF.Max(2f, layer.NoiseScale);
                float n = SmoothNoise2D(worldX / scale, worldZ / scale, seed ^ (i * 0x6C078965) ^ 0x1F123BB5);
                if (layer.NoiseMin.HasValue && n < layer.NoiseMin.Value)
                    continue;
                if (layer.NoiseMax.HasValue && n > layer.NoiseMax.Value)
                    continue;
            }

            string blockId = string.IsNullOrWhiteSpace(layer.Block) ? "dirt" : layer.Block.Trim();
            if (layer.StrataBlocks is { Count: > 0 })
            {
                int idx = Math.Abs(minY) % layer.StrataBlocks.Count;
                var strata = layer.StrataBlocks[idx];
                if (!string.IsNullOrWhiteSpace(strata))
                    blockId = strata.Trim();
            }

            string? coverId = (isExposedSurface && !string.IsNullOrWhiteSpace(layer.Cover))
                ? layer.Cover.Trim()
                : null;
            string? ore = (layer.AllowOres && string.Equals(blockId, "stone", StringComparison.OrdinalIgnoreCase))
                ? SampleOreResource(worldX, minY, worldZ, seed)
                : null;

            string legacyMat = coverId ?? blockId;
            return new LayeredVoxelSpec(blockId, ore, coverId, legacyMat);
        }

        return null;
    }

    private static float SmoothNoise2D(float x, float z, int seed)
    {
        int x0 = (int)MathF.Floor(x);
        int z0 = (int)MathF.Floor(z);
        float fx = x - x0;
        float fz = z - z0;
        float sx = fx * fx * (3f - (2f * fx));
        float sz = fz * fz * (3f - (2f * fz));

        float v00 = Hash3D01(x0, 0, z0, seed);
        float v10 = Hash3D01(x0 + 1, 0, z0, seed);
        float v01 = Hash3D01(x0, 0, z0 + 1, seed);
        float v11 = Hash3D01(x0 + 1, 0, z0 + 1, seed);

        float a = v00 + ((v10 - v00) * sx);
        float b = v01 + ((v11 - v01) * sx);
        return a + ((b - a) * sz);
    }

    private static string? SampleOreResource(int x, int y, int z, int seed)
    {
        // Coherent 2x2x2 pocket clusters so veins appear naturally on cliff faces and underground
        int gx = x >> 1;
        int gy = y >> 1;
        int gz = z >> 1;
        float r = Hash3D01(gx, gy, gz, seed ^ 0x2C1B3C6D);
        float fine = Hash3D01(x, y, z, seed ^ 0x517CC1B7);

        if (r > 0.965f && fine > 0.35f)
            return y <= 10 ? "gold" : "iron";
        if (r > 0.925f && fine > 0.30f)
            return "copper";
        if (r > 0.885f && fine > 0.30f)
            return "coal";
        return null;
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

    private static NodeOccupancy ClassifyNodeOccupancy(
        int minX,
        int minY,
        int minZ,
        int maxX,
        int maxY,
        int maxZ,
        ColumnSampleCache cache,
        bool generateVoxelWater)
    {
        var (minHeight, maxHeight) = cache.SampleHeightRange(minX, minZ, maxX, maxZ);

        const float emptyMargin = 0.5f;
        const float solidMargin = 3.5f;

        if (maxHeight < (minY - emptyMargin))
        {
            // Keep the top water surface layer (SeaLevel-1..SeaLevel) subdivided to maxDepth
            // so water surfaces and shoreline fluid simulation stay uniform and seam-free.
            if (generateVoxelWater && maxY <= SeaLevel - 1f)
                return NodeOccupancy.Water;
            if (!generateVoxelWater || minY >= SeaLevel)
                return NodeOccupancy.Empty;
            return NodeOccupancy.Mixed;
        }

        if (minHeight >= (maxY + solidMargin))
        {
            if (CaveMacroWorld.MayContainCave(
                minX,
                minY,
                minZ,
                maxX,
                maxY,
                maxZ,
                cache.Seed,
                cache.Provider,
                cache.Catalog,
                cache.Templates,
                cache.Stamps))
            {
                return NodeOccupancy.Mixed;
            }
            return NodeOccupancy.Solid;
        }

        return NodeOccupancy.Mixed;
    }

    private static string? ResolvePostCaveFluid(bool baseSolid, int minY, float centerHeight, in CaveSample cave)
    {
        if (!baseSolid)
            return minY < SeaLevel ? "water" : null;

        if (!cave.IsCarved)
            return null;

        if (cave.FluidId is not null)
            return cave.FluidId;

        if (cave.IsSurfaceOpening && minY < SeaLevel && centerHeight < SeaLevel)
            return "water";

        return null;
    }

    private static void ApplyWaterLeafCommands(OctreeNodePath nodePath, List<IOctreeEditCommand> commands)
        => ApplyFluidLeafCommands(nodePath, "water", commands);

    private static void ApplyFluidLeafCommands(OctreeNodePath nodePath, string fluidId, List<IOctreeEditCommand> commands)
    {
        commands.Add(new SetLeafStateCommand(nodePath, OctreeCellState.Solid));
        commands.Add(new SetBlockLayersCommand(nodePath, fluidId, null, null, null, fluidLevel: 0));
    }

    private static GeneratedNodeResult BuildWaterLeafNode()
        => BuildFluidLeafNode("water");

    private static GeneratedNodeResult BuildFluidLeafNode(string fluidId)
    {
        var fluid = new EditableOctreeNode(OctreeCellState.Solid);
        fluid.SetLayeredState(fluidId, null, null, null, fluidLevel: 0);
        for (int f = 0; f < 6; f++)
            fluid.SetFaceMaterial((OctreeFace)f, fluidId);
        return new GeneratedNodeResult(fluid, 2);
    }

    private static bool HasSubmergedTopCorner(
        int minX,
        int minY,
        int minZ,
        int maxX,
        int maxY,
        int maxZ,
        ColumnSampleCache cache)
    {
        float threshold = WaterSurfaceY - 0.005f;
        float h00 = Math.Clamp(cache.GetCornerHeight(minX, minZ), minY, maxY);
        float h10 = Math.Clamp(cache.GetCornerHeight(maxX, minZ), minY, maxY);
        float h01 = Math.Clamp(cache.GetCornerHeight(minX, maxZ), minY, maxY);
        float h11 = Math.Clamp(cache.GetCornerHeight(maxX, maxZ), minY, maxY);
        return h00 < threshold || h10 < threshold || h01 < threshold || h11 < threshold;
    }

    private static void ApplySolidLeafCommands(
        OctreeNodePath nodePath,
        int minX,
        int minY,
        int minZ,
        int maxX,
        int maxY,
        int maxZ,
        IReadOnlyDictionary<string, BiomeAssetDefinition> catalog,
        ColumnSampleCache cache,
        bool isExposedSurface,
        string? submergedFluidId,
        List<IOctreeEditCommand> commands)
    {
        commands.Add(new SetLeafStateCommand(nodePath, OctreeCellState.Solid));

        int midX = minX + ((maxX - minX) / 2);
        int midZ = minZ + ((maxZ - minZ) / 2);
        var sample = cache.GetCenterSample(midX, midZ);
        float slope = (maxX - minX) <= 1 ? cache.EstimateSlope(minX, minZ) : 0f;
        var spec = ResolveLayeredVoxel(catalog, sample.BiomeName, sample.Height, midX, minY, maxY, midZ, slope, isExposedSurface, cache.Seed);

        commands.Add(new SetBlockLayersCommand(nodePath, spec.BlockId, spec.ResourceId, spec.CoverId, submergedFluidId: submergedFluidId));
        for (int f = 0; f < 6; f++)
            commands.Add(new SetFaceMaterialCommand(nodePath, (OctreeFace)f, spec.LegacyMaterial));
    }

    private static GeneratedNodeResult BuildSolidLeafNode(
        int minX,
        int minY,
        int minZ,
        int maxX,
        int maxY,
        int maxZ,
        IReadOnlyDictionary<string, BiomeAssetDefinition> catalog,
        ColumnSampleCache cache,
        bool isExposedSurface,
        bool includeSurfaceShaping,
        string? submergedFluidId = null)
    {
        var solid = new EditableOctreeNode(OctreeCellState.Solid);
        int count = 1;

        int midX = minX + ((maxX - minX) / 2);
        int midZ = minZ + ((maxZ - minZ) / 2);
        var sample = cache.GetCenterSample(midX, midZ);
        float slope = (maxX - minX) <= 1 ? cache.EstimateSlope(minX, minZ) : 0f;
        var spec = ResolveLayeredVoxel(catalog, sample.BiomeName, sample.Height, midX, minY, maxY, midZ, slope, isExposedSurface, cache.Seed);

        solid.SetLayeredState(spec.BlockId, spec.ResourceId, spec.CoverId, submergedFluidId: submergedFluidId);
        count++;

        for (int f = 0; f < 6; f++)
        {
            solid.SetFaceMaterial((OctreeFace)f, spec.LegacyMaterial);
            count++;
        }

        if (includeSurfaceShaping)
            count += ApplyTopCornerDisplacementsDirect(solid, minX, minY, minZ, maxX, maxY, maxZ, cache);

        return new GeneratedNodeResult(solid, count);
    }

    private readonly record struct GeneratedNodeResult(
        EditableOctreeNode Node,
        int CommandEquivalentCount);
}
