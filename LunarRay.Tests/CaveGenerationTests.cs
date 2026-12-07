using System.Diagnostics;
using LunarRay.Core.World;

namespace LunarRay.Tests;

[TestClass]
public sealed class CaveGenerationTests
{
    private sealed class SingleBiomeProvider(string biomeName) : IBiomeProvider
    {
        public string GetBiomeAt(float x, float z) => biomeName;
    }
    private static BiomeAssetDefinition CreateDeepStoneBiome(string name, BiomeCaveSettings caves)
    {
        return new BiomeAssetDefinition
        {
            Name = name,
            Category = "Alpine",
            Material = "stone",
            MacroGridSize = 64,
            BiomeRegionWorldSize = 128,
            TemplateScatterCount = 0,
            SymbolHeights = new Dictionary<string, float>(StringComparer.Ordinal)
            {
                ["."] = 56f,
                ["0"] = 60f,
                ["1"] = 64f,
                ["2"] = 68f,
            },
            Terrain = new BiomeTerrainProfile
            {
                BaseHeight = 60f,
                Relief = 4f,
                Frequency = 0.02f,
                Octaves = 3,
            },
            Caves = caves,
        };
    }

    private static int CountEmptyLeaves(EditableOctreeNode node)
    {
        if (!node.IsInternal)
            return node.LeafState == OctreeCellState.Empty ? 1 : 0;

        int sum = 0;
        for (byte i = 0; i < 8; i++)
            sum += CountEmptyLeaves(node.GetChildOrThrow(i));
        return sum;
    }

    private static int CountFluidLeaves(EditableOctreeNode node, out bool hasWater, out bool hasLava)
    {
        hasWater = false;
        hasLava = false;
        return CountFluidLeavesCore(node, ref hasWater, ref hasLava);
    }

    private static int CountFluidLeavesCore(EditableOctreeNode node, ref bool hasWater, ref bool hasLava)
    {
        if (!node.IsInternal)
        {
            if (node.LeafState == OctreeCellState.Solid)
            {
                if (string.Equals(node.BlockId, "water", StringComparison.OrdinalIgnoreCase))
                {
                    hasWater = true;
                    return 1;
                }
                if (string.Equals(node.BlockId, "lava", StringComparison.OrdinalIgnoreCase))
                {
                    hasLava = true;
                    return 1;
                }
            }
            return 0;
        }

        int sum = 0;
        for (byte i = 0; i < 8; i++)
            sum += CountFluidLeavesCore(node.GetChildOrThrow(i), ref hasWater, ref hasLava);
        return sum;
    }

    [TestMethod]
    public void DisabledCaves_ProduceZeroUndergroundEmptyLeaves()
    {
        OctreeBiomeTerrainGenerator.ConfigureWorldScale(128, seaLevelOverride: 20f);
        CaveMacroWorld.ClearCache();

        var provider = new SingleBiomeProvider("NoCaveMountains");
        var catalog = new Dictionary<string, BiomeAssetDefinition>(StringComparer.Ordinal)
        {
            ["NoCaveMountains"] = CreateDeepStoneBiome("NoCaveMountains", new BiomeCaveSettings { Enabled = false }),
        };

        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        var result = OctreeBiomeTerrainGenerator.GenerateIntoWorld(
            world,
            provider,
            catalog,
            new OctreeBiomeGenerationSettings { Seed = 4242, TargetDepth = 4, OriginX = 0, OriginY = 16, OriginZ = 0 },
            includeCommands: false,
            preloadedTemplates: new TemplateCatalog());

        Assert.AreEqual(0, CountEmptyLeaves(world.Root));
        Assert.IsFalse(string.IsNullOrWhiteSpace(result.StateHash));
    }

    [TestMethod]
    public void EnabledCaves_CarveUndergroundVoxels_AndAreDeterministic()
    {
        OctreeBiomeTerrainGenerator.ConfigureWorldScale(128, seaLevelOverride: 20f);
        CaveMacroWorld.ClearCache();

        var provider = new SingleBiomeProvider("CaveMountains");
        var catalog = new Dictionary<string, BiomeAssetDefinition>(StringComparer.Ordinal)
        {
            ["CaveMountains"] = CreateDeepStoneBiome("CaveMountains", new BiomeCaveSettings
            {
                Enabled = true,
                Density = 1.25f,
                MinY = 2f,
                MinDepthBelowSurface = 3f,
                CheeseStrength = 1.0f,
                SpaghettiStrength = 1.0f,
                NoodleStrength = 0.8f,
                AquiferChance = 0f,
            }),
        };

        var templates = new TemplateCatalog();
        var settings = new OctreeBiomeGenerationSettings { Seed = 7777, TargetDepth = 4, OriginX = 0, OriginY = 16, OriginZ = 0 };

        var worldDirect = new EditableOctreeWorld(OctreeCellState.Empty);
        var resDirect = OctreeBiomeTerrainGenerator.GenerateIntoWorld(
            worldDirect,
            provider,
            catalog,
            settings,
            includeCommands: false,
            preloadedTemplates: templates);

        var worldCmd = new EditableOctreeWorld(OctreeCellState.Empty);
        var resCmd = OctreeBiomeTerrainGenerator.GenerateIntoWorld(
            worldCmd,
            provider,
            catalog,
            settings,
            includeCommands: true,
            preloadedTemplates: templates);

        Assert.IsGreaterThan(0, CountEmptyLeaves(worldDirect.Root), "Expected caves to carve empty underground leaves.");
        Assert.AreEqual(resDirect.StateHash, resCmd.StateHash);
        Assert.IsGreaterThan(0, resCmd.Commands.Count);
    }

    [TestMethod]
    public void PostCaveWater_KeepsDryCavesEmptyBelowSeaLevel_AndSupportsAquifers()
    {
        OctreeBiomeTerrainGenerator.ConfigureWorldScale(128, seaLevelOverride: 48f);
        CaveMacroWorld.ClearCache();

        var templates = new TemplateCatalog();
        var settings = new OctreeBiomeGenerationSettings { Seed = 9001, TargetDepth = 4, OriginX = 0, OriginY = 16, OriginZ = 0 };

        // 1. Dry caves below SeaLevel (y=16..32 < SeaLevel=48)
        var dryProvider = new SingleBiomeProvider("DryCaveBiome");
        var dryCatalog = new Dictionary<string, BiomeAssetDefinition>(StringComparer.Ordinal)
        {
            ["DryCaveBiome"] = CreateDeepStoneBiome("DryCaveBiome", new BiomeCaveSettings
            {
                Enabled = true,
                Density = 1.2f,
                MinY = 2f,
                MinDepthBelowSurface = 4f,
                SurfaceOpeningChance = 0f,
                CheeseStrength = 1.0f,
                SpaghettiStrength = 0.9f,
                NoodleStrength = 0.7f,
                AquiferChance = 0f,
            }),
        };

        var dryWorld = new EditableOctreeWorld(OctreeCellState.Empty);
        OctreeBiomeTerrainGenerator.GenerateIntoWorld(
            dryWorld,
            dryProvider,
            dryCatalog,
            settings,
            includeCommands: false,
            preloadedTemplates: templates,
            generateVoxelWater: true);

        Assert.IsGreaterThan(0, CountEmptyLeaves(dryWorld.Root), "Expected dry underground caves below SeaLevel.");
        Assert.AreEqual(0, CountFluidLeaves(dryWorld.Root, out _, out _), "Dry caves below SeaLevel must not auto-flood.");

        // 2. Aquifer-enabled caves
        var aqProvider = new SingleBiomeProvider("AquiferCaveBiome");
        var aqCatalog = new Dictionary<string, BiomeAssetDefinition>(StringComparer.Ordinal)
        {
            ["AquiferCaveBiome"] = CreateDeepStoneBiome("AquiferCaveBiome", new BiomeCaveSettings
            {
                Enabled = true,
                Density = 1.3f,
                MinY = 2f,
                MinDepthBelowSurface = 4f,
                SurfaceOpeningChance = 0f,
                CheeseStrength = 1.0f,
                SpaghettiStrength = 0.9f,
                NoodleStrength = 0.7f,
                AquiferChance = 1.0f,
                AllowLava = false,
            }),
        };

        int totalFluid = 0;
        for (int cx = 0; cx < 4; cx++)
        {
            var aqWorld = new EditableOctreeWorld(OctreeCellState.Empty);
            OctreeBiomeTerrainGenerator.GenerateIntoWorld(
                aqWorld,
                aqProvider,
                aqCatalog,
                new OctreeBiomeGenerationSettings { Seed = 9001, TargetDepth = 4, OriginX = cx * 16, OriginY = 16, OriginZ = 0 },
                includeCommands: false,
                preloadedTemplates: templates,
                generateVoxelWater: true);
            totalFluid += CountFluidLeaves(aqWorld.Root, out _, out _);
        }

        Assert.IsGreaterThan(0, totalFluid, "Expected aquifer-enabled caves to contain local underground water.");
    }

    [TestMethod]
    public void TemplateCaveHint_SuppressCaves_BlocksCarvingUnderTemplate()
    {
        OctreeBiomeTerrainGenerator.ConfigureWorldScale(128, seaLevelOverride: 20f);
        BiomeMacroWorld.ClearCache();
        CaveMacroWorld.ClearCache();

        var suppressedTemplate = new ParsedTemplateAsset
        {
            Name = "SolidFortress",
            Category = "Alpine",
            Size = 64,
            Weight = 1f,
            Caves = new TemplateCaveHint { SuppressCaves = true, AllowSeeds = false },
            Symbols = Enumerable.Repeat("1", 64 * 64).ToArray(),
        };

        var templates = new TemplateCatalog
        {
            Templates = [suppressedTemplate],
            ByName = new Dictionary<string, ParsedTemplateAsset>(StringComparer.OrdinalIgnoreCase)
            {
                [suppressedTemplate.Name] = suppressedTemplate,
            },
            ByCategory = new Dictionary<string, IReadOnlyList<ParsedTemplateAsset>>(StringComparer.OrdinalIgnoreCase)
            {
                ["Alpine"] = [suppressedTemplate],
            },
        };

        var biome = new BiomeAssetDefinition
        {
            Name = "SuppressedBiome",
            Category = "Alpine",
            Material = "stone",
            MacroGridSize = 64,
            BiomeRegionWorldSize = 64,
            TemplateScatterCount = 4,
            Templates = ["SolidFortress"],
            SymbolHeights = new Dictionary<string, float>(StringComparer.Ordinal) { ["1"] = 64f },
            Terrain = new BiomeTerrainProfile { BaseHeight = 64f, Relief = 2f },
            Caves = new BiomeCaveSettings
            {
                Enabled = true,
                Density = 1.4f,
                CheeseStrength = 1.2f,
                SpaghettiStrength = 1.2f,
            },
        };

        var provider = new SingleBiomeProvider("SuppressedBiome");
        var catalog = new Dictionary<string, BiomeAssetDefinition>(StringComparer.Ordinal)
        {
            ["SuppressedBiome"] = biome,
        };

        // Sample a point covered by the template
        var hint = BiomeMacroWorld.SampleTemplateCaveHint(32f, 32f, 1234, provider, catalog, templates);
        if (hint.SuppressCaves)
        {
            var sample = CaveMacroWorld.EvaluateCave(32.5f, 24.5f, 32.5f, 64f, 1234, provider, catalog, templates);
            Assert.IsFalse(sample.IsCarved);
        }
    }

    private static int CountTotalNodes(EditableOctreeNode node)
    {
        if (!node.IsInternal)
            return 1;

        int sum = 1;
        for (byte i = 0; i < 8; i++)
            sum += CountTotalNodes(node.GetChildOrThrow(i));
        return sum;
    }

    private static (bool IsSolid, string? BlockId) SampleLeafAt(EditableOctreeNode root, int originX, int originY, int originZ, int size, int wx, int wy, int wz)
    {
        var node = root;
        int minX = originX, minY = originY, minZ = originZ;
        int s = size;
        while (node.IsInternal)
        {
            s /= 2;
            byte child = 0;
            if (wx >= minX + s) { child |= 1; minX += s; }
            if (wy >= minY + s) { child |= 2; minY += s; }
            if (wz >= minZ + s) { child |= 4; minZ += s; }
            node = node.GetChildOrThrow(child);
        }

        return (node.LeafState == OctreeCellState.Solid, node.BlockId);
    }

    [TestMethod]
    public void ConservativeNoiseCulling_ProducesIdenticalVoxels_AndReducesNodes()
    {
        OctreeBiomeTerrainGenerator.ConfigureWorldScale(256, seaLevelOverride: 85f);
        var provider = new SingleBiomeProvider("CullTestMountains");
        var catalog = new Dictionary<string, BiomeAssetDefinition>(StringComparer.Ordinal)
        {
            ["CullTestMountains"] = new BiomeAssetDefinition
            {
                Name = "CullTestMountains",
                Category = "Alpine",
                Material = "stone",
                MacroGridSize = 64,
                BiomeRegionWorldSize = 128,
                TemplateScatterCount = 0,
                SymbolHeights = new Dictionary<string, float>(StringComparer.Ordinal) { ["."] = 120f, ["0"] = 120f },
                Terrain = new BiomeTerrainProfile { BaseHeight = 120f, Relief = 4f },
                Caves = new BiomeCaveSettings
                {
                    Enabled = true,
                    Density = 0.72f,
                    MinY = 4f,
                    MinDepthBelowSurface = 4f,
                    CheeseStrength = 0.65f,
                    SpaghettiStrength = 0.78f,
                    NoodleStrength = 0.50f,
                    AquiferChance = 0.2f,
                },
            },
        };
        var templates = new TemplateCatalog();

        var unculledChunks = new List<(int ox, int oy, int oz, EditableOctreeNode root)>();
        int unculledNodes = 0;
        var culledChunks = new List<(int ox, int oy, int oz, EditableOctreeNode root)>();
        int culledNodes = 0;

        try
        {
            CaveMacroWorld.EnableConservativeNoiseCulling = false;
            CaveMacroWorld.ClearCache();
            for (int cy = 1; cy <= 4; cy++)
            {
                for (int cz = 0; cz < 2; cz++)
                {
                    for (int cx = 0; cx < 2; cx++)
                    {
                        var w = new EditableOctreeWorld(OctreeCellState.Empty);
                        OctreeBiomeTerrainGenerator.GenerateIntoWorld(
                            w, provider, catalog,
                            new OctreeBiomeGenerationSettings { Seed = 5150, TargetDepth = 4, OriginX = cx * 16, OriginY = cy * 16, OriginZ = cz * 16 },
                            includeCommands: false, preloadedTemplates: templates, generateVoxelWater: true);
                        unculledChunks.Add((cx * 16, cy * 16, cz * 16, w.Root));
                        unculledNodes += CountTotalNodes(w.Root);
                    }
                }
            }

            CaveMacroWorld.EnableConservativeNoiseCulling = true;
            CaveMacroWorld.ClearCache();
            for (int cy = 1; cy <= 4; cy++)
            {
                for (int cz = 0; cz < 2; cz++)
                {
                    for (int cx = 0; cx < 2; cx++)
                    {
                        var w = new EditableOctreeWorld(OctreeCellState.Empty);
                        OctreeBiomeTerrainGenerator.GenerateIntoWorld(
                            w, provider, catalog,
                            new OctreeBiomeGenerationSettings { Seed = 5150, TargetDepth = 4, OriginX = cx * 16, OriginY = cy * 16, OriginZ = cz * 16 },
                            includeCommands: false, preloadedTemplates: templates, generateVoxelWater: true);
                        culledChunks.Add((cx * 16, cy * 16, cz * 16, w.Root));
                        culledNodes += CountTotalNodes(w.Root);
                    }
                }
            }
        }
        finally
        {
            CaveMacroWorld.EnableConservativeNoiseCulling = true;
        }

        for (int i = 0; i < unculledChunks.Count; i++)
        {
            var u = unculledChunks[i];
            var c = culledChunks[i];
            for (int ly = 0; ly < 16; ly++)
            {
                for (int lz = 0; lz < 16; lz++)
                {
                    for (int lx = 0; lx < 16; lx++)
                    {
                        var uv = SampleLeafAt(u.root, u.ox, u.oy, u.oz, 16, u.ox + lx, u.oy + ly, u.oz + lz);
                        var cv = SampleLeafAt(c.root, c.ox, c.oy, c.oz, 16, c.ox + lx, c.oy + ly, c.oz + lz);
                        Assert.AreEqual(uv.IsSolid, cv.IsSolid, $"Solidity mismatch at ({u.ox + lx},{u.oy + ly},{u.oz + lz})");
                        if (!uv.IsSolid || string.Equals(uv.BlockId, "water", StringComparison.Ordinal) || string.Equals(uv.BlockId, "lava", StringComparison.Ordinal))
                            Assert.AreEqual(uv.BlockId, cv.BlockId, $"Fluid/empty block mismatch at ({u.ox + lx},{u.oy + ly},{u.oz + lz})");
                    }
                }
            }
        }

        Assert.IsLessThan(unculledNodes, culledNodes, $"Expected noise culling to reduce octree nodes ({culledNodes} vs {unculledNodes}).");
    }

    [TestMethod]
    public void ChunkGenerationOrder_DoesNotAffectChunkHashes()
    {
        OctreeBiomeTerrainGenerator.ConfigureWorldScale(256, seaLevelOverride: 85f);
        var provider = new SingleBiomeProvider("OrderMountains");
        var catalog = new Dictionary<string, BiomeAssetDefinition>(StringComparer.Ordinal)
        {
            ["OrderMountains"] = CreateDeepStoneBiome("OrderMountains", new BiomeCaveSettings
            {
                Enabled = true,
                Density = 0.8f,
                CheeseStrength = 0.7f,
                SpaghettiStrength = 0.8f,
                NoodleStrength = 0.5f,
            }),
        };
        var templates = new TemplateCatalog();

        var coords = new List<(int x, int y, int z)>();
        for (int y = 0; y < 4; y++)
            for (int z = 0; z < 2; z++)
                for (int x = 0; x < 2; x++)
                    coords.Add((x * 16, y * 16, z * 16));

        CaveMacroWorld.ClearCache();
        var forwardHashes = new Dictionary<(int, int, int), string>();
        foreach (var c in coords)
        {
            var w = new EditableOctreeWorld(OctreeCellState.Empty);
            var res = OctreeBiomeTerrainGenerator.GenerateIntoWorld(
                w, provider, catalog,
                new OctreeBiomeGenerationSettings { Seed = 2026, TargetDepth = 4, OriginX = c.x, OriginY = c.y, OriginZ = c.z },
                includeCommands: false, preloadedTemplates: templates);
            forwardHashes[c] = res.StateHash;
        }

        CaveMacroWorld.ClearCache();
        coords.Reverse();
        foreach (var c in coords)
        {
            var w = new EditableOctreeWorld(OctreeCellState.Empty);
            var res = OctreeBiomeTerrainGenerator.GenerateIntoWorld(
                w, provider, catalog,
                new OctreeBiomeGenerationSettings { Seed = 2026, TargetDepth = 4, OriginX = c.x, OriginY = c.y, OriginZ = c.z },
                includeCommands: false, preloadedTemplates: templates);
            Assert.AreEqual(forwardHashes[c], res.StateHash, $"Chunk {c} differed when generated in reverse order.");
        }
    }

    [TestMethod]
    public void CrossRegionTunnels_AreContinuousAcrossRegionBoundary()
    {
        OctreeBiomeTerrainGenerator.ConfigureWorldScale(256, seaLevelOverride: 85f);
        CaveMacroWorld.ClearCache();

        var provider = new SingleBiomeProvider("BridgeMountains");
        var catalog = new Dictionary<string, BiomeAssetDefinition>(StringComparer.Ordinal)
        {
            ["BridgeMountains"] = new BiomeAssetDefinition
            {
                Name = "BridgeMountains",
                Category = "Alpine",
                Material = "stone",
                MacroGridSize = 64,
                BiomeRegionWorldSize = 128,
                TemplateScatterCount = 0,
                SymbolHeights = new Dictionary<string, float>(StringComparer.Ordinal) { ["."] = 140f, ["0"] = 140f },
                Terrain = new BiomeTerrainProfile { BaseHeight = 140f, Relief = 2f },
                Caves = new BiomeCaveSettings
                {
                    Enabled = true,
                    Density = 1.6f,
                    MinY = 4f,
                    MinDepthBelowSurface = 4f,
                    CheeseStrength = 0f,
                    SpaghettiStrength = 0f,
                    NoodleStrength = 0f,
                    AquiferChance = 0f,
                },
            },
        };
        var templates = new TemplateCatalog();

        // Check region boundary x = 128 across y = 10..120, z = 0..256
        bool foundCrossBoundaryTunnel = false;
        for (int z = 0; z < 256 && !foundCrossBoundaryTunnel; z += 2)
        {
            for (int y = 10; y < 120 && !foundCrossBoundaryTunnel; y += 2)
            {
                bool leftCarved = CaveMacroWorld.EvaluateCave(127.5f, y + 0.5f, z + 0.5f, 140f, 31415, provider, catalog, templates).IsCarved;
                bool rightCarved = CaveMacroWorld.EvaluateCave(128.5f, y + 0.5f, z + 0.5f, 140f, 31415, provider, catalog, templates).IsCarved;
                if (leftCarved && rightCarved)
                {
                    // Also verify MayContainCave agrees on both sides of the boundary
                    Assert.IsTrue(CaveMacroWorld.MayContainCave(112, y, z, 128, y + 16, z + 16, 31415, provider, catalog, templates));
                    Assert.IsTrue(CaveMacroWorld.MayContainCave(128, y, z, 144, y + 16, z + 16, 31415, provider, catalog, templates));
                    foundCrossBoundaryTunnel = true;
                }
            }
        }

        Assert.IsTrue(foundCrossBoundaryTunnel, "Expected at least one macro tunnel to cross the x=128 region boundary.");
    }

    [TestMethod]
    public void CaveCaches_RemainBoundedDuringProlongedExploration()
    {
        OctreeBiomeTerrainGenerator.ConfigureWorldScale(256, seaLevelOverride: 85f);
        CaveMacroWorld.ClearCache();

        var provider = new SingleBiomeProvider("ExploreMountains");
        var catalog = new Dictionary<string, BiomeAssetDefinition>(StringComparer.Ordinal)
        {
            ["ExploreMountains"] = CreateDeepStoneBiome("ExploreMountains", new BiomeCaveSettings { Enabled = true, Density = 0.7f }),
        };
        var templates = new TemplateCatalog();

        for (int rz = 0; rz < 26; rz++)
        {
            for (int rx = 0; rx < 26; rx++)
            {
                CaveMacroWorld.EvaluateCave(
                    (rx * 128) + 64.5f,
                    24.5f,
                    (rz * 128) + 64.5f,
                    64f,
                    8080,
                    provider,
                    catalog,
                    templates);
            }
        }

        Assert.IsLessThanOrEqualTo(CaveMacroWorld.MaxCachedRegions, CaveMacroWorld.CachedSeedRegionCount);
        Assert.IsLessThanOrEqualTo(CaveMacroWorld.MaxCachedRegions, CaveMacroWorld.CachedNetworkRegionCount);
    }

    [TestMethod]
    public void Benchmark_WorldHeights_256_512_1024()
    {
        var provider = new SingleBiomeProvider("BenchMountains");
        var templates = new TemplateCatalog();
        int[] heights = [256, 512, 1024];

        try
        {
            foreach (int h in heights)
            {
                OctreeBiomeTerrainGenerator.WorldHeight = h;
                OctreeBiomeTerrainGenerator.SeaLevel = MathF.Floor(h / 3f);
                BiomeMacroWorld.ClearCache();
                CaveMacroWorld.ClearCache();

                float surface = h * 0.65f;
                var catalog = new Dictionary<string, BiomeAssetDefinition>(StringComparer.Ordinal)
                {
                    ["BenchMountains"] = new BiomeAssetDefinition
                    {
                        Name = "BenchMountains",
                        Category = "Alpine",
                        Material = "stone",
                        MacroGridSize = 64,
                        BiomeRegionWorldSize = 128,
                        TemplateScatterCount = 0,
                        SymbolHeights = new Dictionary<string, float>(StringComparer.Ordinal) { ["."] = surface, ["0"] = surface },
                        Terrain = new BiomeTerrainProfile { BaseHeight = surface, Relief = 6f },
                        Caves = new BiomeCaveSettings
                        {
                            Enabled = true,
                            Density = 0.72f,
                            MinY = 4f,
                            MinDepthBelowSurface = 4f,
                            CheeseStrength = 0.65f,
                            SpaghettiStrength = 0.78f,
                            NoodleStrength = 0.50f,
                            AquiferChance = 0.22f,
                        },
                    },
                };

                int chunkCountY = h / 16;

                // Measure with conservative culling ON
                CaveMacroWorld.EnableConservativeNoiseCulling = true;
                CaveMacroWorld.ClearCache();
                int culledNodes = 0;
                var swCulled = Stopwatch.StartNew();
                for (int cy = 0; cy < chunkCountY; cy++)
                {
                    var w = new EditableOctreeWorld(OctreeCellState.Empty);
                    OctreeBiomeTerrainGenerator.GenerateIntoWorld(
                        w, provider, catalog,
                        new OctreeBiomeGenerationSettings { Seed = 9999, TargetDepth = 4, OriginX = 0, OriginY = cy * 16, OriginZ = 0 },
                        includeCommands: false, preloadedTemplates: templates, generateVoxelWater: true);
                    culledNodes += CountTotalNodes(w.Root);
                }
                swCulled.Stop();

                // Measure with conservative culling OFF
                CaveMacroWorld.EnableConservativeNoiseCulling = false;
                CaveMacroWorld.ClearCache();
                int unculledNodes = 0;
                var swUnculled = Stopwatch.StartNew();
                for (int cy = 0; cy < chunkCountY; cy++)
                {
                    var w = new EditableOctreeWorld(OctreeCellState.Empty);
                    OctreeBiomeTerrainGenerator.GenerateIntoWorld(
                        w, provider, catalog,
                        new OctreeBiomeGenerationSettings { Seed = 9999, TargetDepth = 4, OriginX = 0, OriginY = cy * 16, OriginZ = 0 },
                        includeCommands: false, preloadedTemplates: templates, generateVoxelWater: true);
                    unculledNodes += CountTotalNodes(w.Root);
                }
                swUnculled.Stop();

                Console.WriteLine($"[BENCH WorldHeight={h} ({chunkCountY} chunks)] Culled: {swCulled.ElapsedMilliseconds}ms / {culledNodes} nodes | Unculled: {swUnculled.ElapsedMilliseconds}ms / {unculledNodes} nodes");
                Assert.IsLessThanOrEqualTo(unculledNodes, culledNodes);
            }
        }
        finally
        {
            CaveMacroWorld.EnableConservativeNoiseCulling = true;
            OctreeBiomeTerrainGenerator.ConfigureWorldScale(256);
        }
    }

    [TestMethod]
    public void MacroHydrology_ContainedLakesRespectSpillBounds_AndOceanCavesFloodToSeaLevel()
    {
        OctreeBiomeTerrainGenerator.ConfigureWorldScale(128, seaLevelOverride: 48f);
        CaveMacroWorld.ClearCache();

        var templates = new TemplateCatalog();

        // 1. Inland mountain biome: contained underground lakes must never exceed their lowest outgoing spillY
        var inlandProvider = new SingleBiomeProvider("InlandHydro");
        var inlandCatalog = new Dictionary<string, BiomeAssetDefinition>(StringComparer.Ordinal)
        {
            ["InlandHydro"] = CreateDeepStoneBiome("InlandHydro", new BiomeCaveSettings
            {
                Enabled = true,
                Density = 1.4f,
                MinY = 2f,
                MinDepthBelowSurface = 4f,
                SurfaceOpeningChance = 0.1f,
                AquiferChance = 1.0f,
                AllowLava = false,
            }),
        };

        int totalChambers = 0;
        int totalLakes = 0;
        for (int rx = 0; rx < 3; rx++)
        {
            for (int rz = 0; rz < 3; rz++)
            {
                var summary = CaveMacroWorld.GetRegionHydrologySummary(9001, rx, rz, inlandProvider, inlandCatalog, templates);
                totalChambers += summary.TotalChambers;
                totalLakes += summary.ContainedLakeChambers;
                Assert.IsTrue(summary.AllLakesWithinSpillBounds, $"All contained underground lakes in region ({rx},{rz}) must stay at or below spillY.");
            }
        }
        Assert.IsGreaterThan(0, totalChambers, "Expected macro cave chambers to generate.");
        Assert.IsGreaterThan(0, totalLakes, "Expected naturally contained underground lakes.");

        // 2. Submerged seafloor biome (surface below SeaLevel=48): ocean-connected caves must be flooded at generation
        var oceanBiome = new BiomeAssetDefinition
        {
            Name = "SubmergedBasin",
            Category = "Ocean",
            Material = "stone",
            MacroGridSize = 64,
            BiomeRegionWorldSize = 128,
            TemplateScatterCount = 0,
            SymbolHeights = new Dictionary<string, float>(StringComparer.Ordinal)
            {
                ["."] = 22f,
                ["0"] = 24f,
                ["1"] = 26f,
                ["2"] = 28f,
            },
            Terrain = new BiomeTerrainProfile
            {
                BaseHeight = 24f,
                Relief = 2f,
                Frequency = 0.02f,
                Octaves = 2,
            },
            Caves = new BiomeCaveSettings
            {
                Enabled = true,
                Density = 1.4f,
                MinY = 2f,
                MinDepthBelowSurface = 2f,
                SurfaceOpeningChance = 0.75f,
                AquiferChance = 0.0f,
            },
        };

        var oceanProvider = new SingleBiomeProvider("SubmergedBasin");
        var oceanCatalog = new Dictionary<string, BiomeAssetDefinition>(StringComparer.Ordinal)
        {
            ["SubmergedBasin"] = oceanBiome,
        };

        int oceanFlooded = 0;
        for (int rx = 0; rx < 3; rx++)
        {
            var summary = CaveMacroWorld.GetRegionHydrologySummary(9002, rx, 0, oceanProvider, oceanCatalog, templates);
            oceanFlooded += summary.OceanFloodedChambers;
        }
        Assert.IsGreaterThan(0, oceanFlooded, "Caves opening under the ocean must be flooded to SeaLevel at generation time.");
    }
}
