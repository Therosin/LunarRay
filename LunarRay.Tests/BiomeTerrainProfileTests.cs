using LunarRay.Core.World;

namespace LunarRay.Tests;

[TestClass]
public sealed class BiomeTerrainProfileTests
{
    [TestMethod]
    public void MacroSymbolHeights_ProduceDistinctWorldHashesPerBiome()
    {
        var catalog = new Dictionary<string, BiomeAssetDefinition>(StringComparer.Ordinal)
        {
            ["Plains"] = new()
            {
                Name = "Plains",
                Category = "Temperate",
                Material = "grass",
                MacroGridSize = 64,
                BiomeRegionWorldSize = 128,
                TemplateScatterCount = 0,
                SymbolHeights = new Dictionary<string, float>(StringComparer.Ordinal)
                {
                    ["."] = 2f,
                    ["0"] = 8f,
                    ["1"] = 10f,
                    ["2"] = 12f,
                },
            },
            ["Highlands"] = new()
            {
                Name = "Highlands",
                Category = "Temperate",
                Material = "stone",
                MacroGridSize = 64,
                BiomeRegionWorldSize = 128,
                TemplateScatterCount = 0,
                SymbolHeights = new Dictionary<string, float>(StringComparer.Ordinal)
                {
                    ["."] = 8f,
                    ["0"] = 18f,
                    ["1"] = 24f,
                    ["2"] = 30f,
                },
            },
        };

        var settings = new OctreeBiomeGenerationSettings
        {
            Seed = 1337,
            TargetDepth = 5,
        };

        var plainsWorld = new EditableOctreeWorld(OctreeCellState.Empty);
        var highlandsWorld = new EditableOctreeWorld(OctreeCellState.Empty);

        OctreeBiomeTerrainGenerator.GenerateIntoWorld(plainsWorld, new FixedBiomeProvider("Plains"), catalog, settings);
        OctreeBiomeTerrainGenerator.GenerateIntoWorld(highlandsWorld, new FixedBiomeProvider("Highlands"), catalog, settings);

        string plainsHash = plainsWorld.ComputeDeterministicStateHash();
        string highlandsHash = highlandsWorld.ComputeDeterministicStateHash();

        Assert.AreNotEqual(plainsHash, highlandsHash, "Different macro symbol-height mappings should generate distinct terrain state.");
    }

    [TestMethod]
    public void MacroGeneration_IsDeterministicForSameSeed()
    {
        var catalog = new Dictionary<string, BiomeAssetDefinition>(StringComparer.Ordinal)
        {
            ["OnlyMacro"] = new()
            {
                Name = "OnlyMacro",
                Category = "Temperate",
                Material = "grass",
                MacroGridSize = 64,
                BiomeRegionWorldSize = 128,
                TemplateScatterCount = 0,
                SymbolHeights = new Dictionary<string, float>(StringComparer.Ordinal)
                {
                    ["."] = 3f,
                    ["0"] = 9f,
                    ["1"] = 12f,
                },
                Rules = [],
            },
        };

        var settings = new OctreeBiomeGenerationSettings { Seed = 777, TargetDepth = 5 };

        var worldA = new EditableOctreeWorld(OctreeCellState.Empty);
        var worldB = new EditableOctreeWorld(OctreeCellState.Empty);

        var resultA = OctreeBiomeTerrainGenerator.GenerateIntoWorld(worldA, new FixedBiomeProvider("OnlyMacro"), catalog, settings);
        var resultB = OctreeBiomeTerrainGenerator.GenerateIntoWorld(worldB, new FixedBiomeProvider("OnlyMacro"), catalog, settings);

        Assert.AreEqual(resultA.StateHash, resultB.StateHash);
        Assert.AreEqual(resultA.AppliedCommandCount, resultB.AppliedCommandCount);
    }

    private sealed class FixedBiomeProvider : IBiomeProvider
    {
        private readonly string _name;

        public FixedBiomeProvider(string name)
        {
            _name = name;
        }

        public string GetBiomeAt(float worldX, float worldZ) => _name;
    }
}
