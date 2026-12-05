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
}
