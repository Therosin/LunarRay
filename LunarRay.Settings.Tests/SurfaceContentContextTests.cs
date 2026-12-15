using System.Numerics;
using LunarRay.Core.Materials;
using LunarRay.Core.Mesher;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;

namespace LunarRay.Settings.Tests;

[TestClass]
public sealed class SurfaceContentContextTests
{
    [TestMethod]
    public void CapturePreservesKnownComparerAndRejectsUnknownCatalogs()
    {
        var provider = new OrganicBiomeProvider(["plains", "desert"], cellSize: 32, seed: 7, warpAmplitude: 0);
        var catalog = new Dictionary<string, BiomeAssetDefinition>(StringComparer.OrdinalIgnoreCase)
        {
            ["PLAINS"] = new() { Material = "grass" },
            ["DESERT"] = new() { Material = "sand" },
        };
        var context = SurfaceContentContext.Capture(null, provider, catalog, 123);
        var pos = new Vector3(0.5f, 5, 23.5f);
        var sample = context.Content.SampleBiome(pos);
        Assert.IsNotNull(sample);
        var original = OctreeBiomeTerrainGenerator.SampleSecondaryBiomeSurface(provider, catalog, pos.X, pos.Y, pos.Z, 0, 123);
        Assert.IsTrue(LayeredMaterialKey.TryParse(original.SecondaryTopMaterialKey!, out var block, out _, out _, out _, out _));
        Assert.AreEqual(block, sample.Value.Secondary.BaseId);
        Assert.AreEqual(original.SecondaryTopMaterialKey, LayeredMaterialKey.Compose(sample.Value.Secondary));
        Assert.AreEqual(original.BlendWeight, sample.Value.Weight);
        Assert.ThrowsExactly<ArgumentException>(() => SurfaceContentContext.Capture(null, provider,
            new System.Collections.ObjectModel.ReadOnlyDictionary<string, BiomeAssetDefinition>(catalog), 123));
    }

    [TestMethod]
    public void StartupOrdinalCatalogFingerprintRemainsPairedWithCapturedSample()
    {
        var provider = new OrganicBiomeProvider(["Plains", "Desert"], cellSize: 32, seed: 7, warpAmplitude: 0);
        Dictionary<string, BiomeAssetDefinition> CreateCatalog() => new(StringComparer.Ordinal)
        {
            ["Plains"] = new() { Material = "grass", SurfaceLayers = [new() { Block = "dirt", StrataBlocks = ["dirt"] }] },
            ["Desert"] = new() { Material = "sand", SurfaceLayers = [new() { Block = "sand", StrataBlocks = ["sand"] }] },
        };
        var source = CreateCatalog();
        var independent = CreateCatalog();
        var context = SurfaceContentContext.Capture(null, provider, source, 123);
        var equivalent = SurfaceContentContext.Capture(null, provider, independent, 123);
        var pos = new Vector3(0.5f, 5, 23.5f);
        var sample = context.Content.SampleBiome(pos);
        Assert.IsNotNull(sample);
        var live = OctreeBiomeTerrainGenerator.SampleSecondaryBiomeSurface(provider, source, pos.X, pos.Y, pos.Z, 0, 123);
        Assert.AreEqual(live.SecondaryTopMaterialKey, LayeredMaterialKey.Compose(sample.Value.Secondary));
        Assert.AreEqual(live.BlendWeight, sample.Value.Weight);
        Assert.AreEqual(equivalent.ContentFingerprint, context.ContentFingerprint);
        source["Plains"].SurfaceLayers[0].StrataBlocks[0] = "changed";
        source["Desert"].SurfaceLayers.Clear();
        Assert.IsFalse(context.IsCurrent());
        Assert.AreEqual(sample, context.Content.SampleBiome(pos));
        Assert.AreEqual(equivalent.ContentFingerprint, context.ContentFingerprint);
        Assert.AreNotEqual(context.GetCurrentFingerprint(), context.ContentFingerprint);
    }

    [TestMethod]
    public void CapturedSamplerIsPrivateStableAndMatchesLiveSampling()
    {
        var catalog = new Dictionary<string, BiomeAssetDefinition>
        {
            ["Plains"] = new() { Material = "grass", SurfaceLayers = [new() { Block = "dirt", StrataBlocks = ["dirt"] }] },
            ["Desert"] = new() { Material = "sand", SurfaceLayers = [new() { Block = "sand", StrataBlocks = ["sand"] }] },
        };
        var names = new[] { "Plains", "Desert" };
        var provider = new OrganicBiomeProvider(names, cellSize: 32, seed: 7, warpAmplitude: 0);
        var context = SurfaceContentContext.Capture(null, provider, catalog, 123);
        var position = new Vector3(0.5f, 5, 23.5f);
        var before = context.Content.SampleBiome(position);
        Assert.IsNotNull(before);
        var live = OctreeBiomeTerrainGenerator.SampleSecondaryBiomeSurface(provider, catalog,
            position.X, position.Y, position.Z, 0, 123);
        Assert.IsTrue(LayeredMaterialKey.TryParse(live.SecondaryTopMaterialKey!, out var block, out _, out _, out _, out _));
        Assert.AreEqual(block, before.Value.Secondary.BaseId);
        Assert.AreEqual(live.BlendWeight, before.Value.Weight);

        Assert.IsFalse(provider.Biomes is string[]);
        Assert.ThrowsExactly<NotSupportedException>(() => ((IList<string>)provider.Biomes)[0] = "changed");
        Assert.IsNull(typeof(CapturedSurfaceContent).GetProperty("BiomeCatalog"));
        Assert.IsNull(typeof(CapturedSurfaceContent).GetProperty("BiomeProvider"));
        Assert.AreEqual(0, typeof(CapturedSurfaceContent).GetConstructors().Length);
        names[0] = "changed";
        catalog["Plains"].SurfaceLayers[0].StrataBlocks[0] = "changed";
        catalog["Desert"].SurfaceLayers.Clear();
        string fingerprint = context.ContentFingerprint;
        Assert.IsFalse(context.IsCurrent());
        Parallel.For(0, 1000, _ =>
        {
            Assert.AreEqual(before, context.Content.SampleBiome(position));
            Assert.AreEqual(fingerprint, context.ContentFingerprint);
        });
    }

    [TestMethod]
    public void CaptureFreezesBiomeCatalogMutation()
    {
        var catalog = new Dictionary<string, BiomeAssetDefinition>(StringComparer.Ordinal)
        {
            ["Plains"] = new BiomeAssetDefinition
            {
                Name = "Plains",
                Material = "grass",
                SurfaceLayers = new List<BiomeSurfaceLayerDefinition>
                {
                    new() { Block = "grass", MinHeight = 0, MaxHeight = 10, NoiseJitter = 1.25f }
                }
            },
            ["Desert"] = new BiomeAssetDefinition
            {
                Name = "Desert",
                Material = "sand",
                SurfaceLayers = new List<BiomeSurfaceLayerDefinition>
                {
                    new() { Block = "sand", MinHeight = 0, MaxHeight = 10, NoiseJitter = 1.25f }
                }
            }
        };
        var provider = new OrganicBiomeProvider(new[] { "Plains", "Desert" }, seed: 7, cellSize: 32f, warpAmplitude: 0f);
        var context = SurfaceContentContext.Capture(null, provider, catalog, 123);

        var pos = new Vector3(0.5f, 5f, 23.5f);
        var before = context.Content.SampleBiome(pos);
        Assert.IsNotNull(before);

        catalog["Plains"].SurfaceLayers[0] = new BiomeSurfaceLayerDefinition { Block = "stone", MinHeight = 0, MaxHeight = 10, NoiseJitter = 9f };
        catalog["Desert"] = new BiomeAssetDefinition { Name = "Desert", Material = "stone" };

        var after = context.Content.SampleBiome(pos);
        Assert.AreEqual(before, after);
        Assert.IsFalse(context.IsCurrent());
    }

    [TestMethod]
    public void CaptureFreezesWorldScaleMutation()
    {
        var catalog = new Dictionary<string, BiomeAssetDefinition>(StringComparer.Ordinal)
        {
            ["Plains"] = new BiomeAssetDefinition { Name = "Plains", Material = "grass" },
            ["Desert"] = new BiomeAssetDefinition { Name = "Desert", Material = "sand" }
        };
        var provider = new OrganicBiomeProvider(new[] { "Plains", "Desert" }, seed: 7, cellSize: 32f, warpAmplitude: 0f);
        int originalHeight = OctreeBiomeTerrainGenerator.WorldHeight;
        float originalSea = OctreeBiomeTerrainGenerator.SeaLevel;
        try
        {
            OctreeBiomeTerrainGenerator.ConfigureWorldScale(256, 12f);
            var context = SurfaceContentContext.Capture(null, provider, catalog, 1);
            var pos = new Vector3(0.5f, 5f, 23.5f);
            var before = context.Content.SampleBiome(pos);

            OctreeBiomeTerrainGenerator.ConfigureWorldScale(128, 6f);
            var after = context.Content.SampleBiome(pos);
            Assert.AreEqual(before, after);
            Assert.IsFalse(context.IsCurrent());
        }
        finally
        {
            // Restore the exact captured scale. ConfigureWorldScale clamps to [128,512], which would
            // leave the default 64 changed; assign directly and drop macro caches built under the
            // temporary scale so global state is unchanged.
            OctreeBiomeTerrainGenerator.WorldHeight = originalHeight;
            OctreeBiomeTerrainGenerator.SeaLevel = originalSea;
            BiomeMacroWorld.ClearCache();
            CaveMacroWorld.ClearCache();
        }
    }

    [TestMethod]
    public void CaptureFreezesOrganicProviderSeed()
    {
        var catalog = new Dictionary<string, BiomeAssetDefinition>(StringComparer.Ordinal);
        var provider = new OrganicBiomeProvider(new[] { "Plains", "Desert" }, seed: 5);
        var context = SurfaceContentContext.Capture(null, provider, catalog, 1);

        var other = new OrganicBiomeProvider(new[] { "Plains", "Desert" }, seed: 6);
        var otherContext = SurfaceContentContext.Capture(null, other, catalog, 1);
        Assert.AreNotEqual(context.ContentFingerprint, otherContext.ContentFingerprint);
    }

    [TestMethod]
    public void CapturedContentDoesNotReflectSourceRegistryMutation()
    {
        var registry = new WorldContentRegistry();
        registry.RegisterBlock(new BlockDefinition { Id = "stone", BaseMaterial = "stone", Opacity = "opaque", Feather = "short", BiomeBlend = true });
        var context = SurfaceContentContext.Capture(registry, NoOpBiomeProvider.Instance,
            new Dictionary<string, BiomeAssetDefinition>(StringComparer.Ordinal), 1);

        registry.RegisterBlock(new BlockDefinition { Id = "stone", BaseMaterial = "dirt", Opacity = "cutout", Feather = "medium", BiomeBlend = false });

        Assert.AreEqual(SurfaceOpacity.Opaque, context.Content.Block("stone").Opacity);
        Assert.IsFalse(context.Content.Block("stone").IsFluid);
        Assert.AreEqual(SurfaceFeather.Short, context.Content.Feather("stone", null, null));
        Assert.IsTrue(context.Content.AllowsBiomeBlend("stone", null, null));

        Assert.IsFalse(context.IsCurrent());
    }
}
