using System.IO;
using LunarRay.Core;
using LunarRay.Core.World;
using Raylib_cs;

namespace LunarRay.Settings.Tests;

[TestClass]
public sealed class EngineSettingsTests
{
    // ------------------------------------------------------------------ defaults / migration

    [TestMethod]
    public void DefaultsAreStable()
    {
        var s = EngineSettings.Default;
        Assert.AreEqual(20, s.RenderDistance);
        Assert.AreEqual(6, s.PlayerResidencyRadius);
        Assert.AreEqual(183694, s.WorldSeed);
        Assert.AreEqual(1.0f, s.TerrainTessellationScale, 1e-6f);
        Assert.AreEqual(PerformancePreset.Medium, s.PerformancePreset);
        Assert.AreEqual(1.0f, s.ConfiguredQualityMultiplier, 1e-6f);
        Assert.AreEqual(1.0f, s.EffectiveQualityMultiplier, 1e-6f);
        Assert.AreEqual(1.0f, s.QualityMultiplier, 1e-6f);
        Assert.IsFalse(s.AdaptiveQualityEnabled);
        Assert.AreEqual(0, s.MinimumRenderQuantizationLevel);
        Assert.AreEqual(0.5f, s.TerrainQuantizationLevel, 1e-6f);
        Assert.AreEqual(16.0f, s.LodHysteresisWorldUnits, 1e-6f);
        Assert.AreEqual(4, s.EffectiveLodBands.Count);
    }

    [TestMethod]
    public void GenerationQuantizationDefaultsToSimplifiedAndZeroIsFullResolution()
    {
        Assert.AreEqual(0.5f, EngineSettings.Default.TerrainQuantizationLevel, 1e-6f);
        Assert.AreEqual(0.5f, EngineSettings.Default.Generation.TerrainQuantizationLevel, 1e-6f);

        var full = Parse("[generation]\nterrain_quantization_level = 0.0");
        Assert.AreEqual(0f, full.TerrainQuantizationLevel, 1e-6f);
        Assert.AreEqual(0f, full.Generation.TerrainQuantizationLevel, 1e-6f);
    }

    [TestMethod]
    public void LegacyOnlyConfigurationStillLoads()
    {
        var s = Parse("""
            [graphics]
            render_distance = 7
            foliage_enabled = false
            terrain_tessellation_scale = 0.75
            player_residency_radius = 4

            [performance]
            frustum_culling = false
            unload_hysteresis_chunks = 3

            [world]
            biome_region_size = 128
            organic_biome_blending = false

            [atmosphere]
            shadow_distance = 50.0
            terrain_shadow_taps = 9
            max_point_lights = 4
            """);

        Assert.AreEqual(7, s.RenderDistance);
        Assert.IsFalse(s.FoliageEnabled);
        Assert.AreEqual(0.75f, s.TerrainTessellationScale, 1e-6f);
        Assert.AreEqual(4, s.PlayerResidencyRadius);
        Assert.IsFalse(s.FrustumCulling);
        Assert.AreEqual(3, s.UnloadHysteresisChunks);
        Assert.AreEqual(128, s.BiomeRegionSize);
        Assert.IsFalse(s.OrganicBiomeBlending);
        Assert.AreEqual(50f, s.ShadowDistance, 1e-6f);
        Assert.AreEqual(9, s.TerrainShadowTaps);
        Assert.AreEqual(4, s.MaxPointLights);
    }

    [TestMethod]
    public void NewAndLegacyEquivalentConfigurationsResolveIdentically()
    {
        var legacy = Parse("""
            [graphics]
            render_distance = 16
            fov = 70.0
            fog_enabled = true
            fog_start_ratio = 0.5
            fog_end_ratio = 0.9
            smooth_terrain_normals = false
            texture_filter = "trilinear"
            mipmaps = false
            lighting_shader = false
            terrain_macro_variation = false
            show_water = false
            foliage_enabled = false
            foliage_distance = 3
            foliage_density = 0.5
            props_enabled = false
            prop_distance = 64.0
            terrain_lod_enabled = false
            terrain_lod_start = 4
            terrain_lod_step = 3
            terrain_lod_max_level = 2
            terrain_lod_hysteresis = 0.5
            terrain_tessellation_scale = 1.5
            player_residency_radius = 4

            [performance]
            frustum_culling = false
            unload_hysteresis_chunks = 3

            [world]
            seed = 42
            world_height = 192
            biome_region_size = 128
            organic_biome_blending = false
            terrain_quantization_level = 0.5

            [atmosphere]
            shadows_enabled = false
            shadow_map_size = 1024
            shadow_distance = 80.0
            shadow_strength = 0.4
            terrain_shadow_taps = 9
            max_point_lights = 4
            point_light_distance = 48.0
            """);

        var modern = Parse("""
            [performance]
            preset = "medium"

            [world]
            seed = 42
            world_height = 192
            player_residency_radius = 4
            unload_hysteresis_chunks = 3

            [generation]
            biome_region_size = 128
            organic_biome_blending = false
            terrain_quantization_level = 0.5

            [rendering]
            render_distance = 16
            fov = 70.0
            frustum_culling = false
            texture_filter = "trilinear"
            mipmaps = false
            show_water = false

            [rendering.terrain]
            base_tessellation_scale = 1.5
            smooth_terrain_normals = false
            terrain_macro_variation = false

            [rendering.foliage]
            enabled = false
            distance = 3
            density = 0.5

            [rendering.props]
            enabled = false
            distance = 64.0

            [rendering.shadows]
            enabled = false
            map_size = 1024
            distance = 80.0
            strength = 0.4
            terrain_taps = 9

            [rendering.lighting]
            lighting_shader = false
            max_point_lights = 4
            point_light_distance = 48.0

            [rendering.fog]
            enabled = true
            start_ratio = 0.5
            end_ratio = 0.9

            [rendering.lod]
            enabled = false

            [graphics]
            terrain_lod_start = 4
            terrain_lod_step = 3
            terrain_lod_max_level = 2
            terrain_lod_hysteresis = 0.5
            """);

        AssertMappedEqual(legacy, modern);
    }

    [TestMethod]
    public void NewKeysTakePrecedenceOverLegacyInTheSameFile()
    {
        var s = Parse("""
            [graphics]
            render_distance = 8
            terrain_tessellation_scale = 0.5
            player_residency_radius = 3

            [world]
            biome_region_size = 64
            unload_hysteresis_chunks = 5
            player_residency_radius = 8

            [performance]
            frustum_culling = false
            unload_hysteresis_chunks = 1

            [atmosphere]
            shadow_distance = 50.0

            [rendering]
            render_distance = 18
            frustum_culling = true

            [rendering.terrain]
            base_tessellation_scale = 1.5

            [rendering.shadows]
            distance = 150.0

            [generation]
            biome_region_size = 512
            """);

        Assert.AreEqual(18, s.RenderDistance);
        Assert.AreEqual(1.5f, s.TerrainTessellationScale, 1e-6f);
        Assert.AreEqual(8, s.PlayerResidencyRadius);
        Assert.AreEqual(5, s.UnloadHysteresisChunks);
        Assert.IsTrue(s.FrustumCulling);
        Assert.AreEqual(150f, s.ShadowDistance, 1e-6f);
        Assert.AreEqual(512, s.BiomeRegionSize);
    }

    [TestMethod]
    public void BaseTessellationScaleAliasesTessellationScale()
    {
        Assert.AreEqual(1.25f, Parse("[rendering.terrain]\ntessellation_scale = 1.25").TerrainTessellationScale, 1e-6f);
        var both = Parse("[rendering.terrain]\ntessellation_scale = 1.25\nbase_tessellation_scale = 1.5");
        Assert.AreEqual(1.5f, both.TerrainTessellationScale, 1e-6f);
    }

    [TestMethod]
    public void LegacyOverlayWinsOverNewBaseAndNewOverlayWinsWithinTheOverlay()
    {
        var legacyOverlay = EngineSettings.LoadFromTomlWithOverlay(
            "[rendering]\nrender_distance = 8\n[rendering.shadows]\ndistance = 100.0",
            "[graphics]\nrender_distance = 12\n[atmosphere]\nshadow_distance = 200.0");
        Assert.AreEqual(12, legacyOverlay.RenderDistance);
        Assert.AreEqual(200f, legacyOverlay.ShadowDistance, 1e-6f);

        var newOverlay = EngineSettings.LoadFromTomlWithOverlay(
            string.Empty,
            "[graphics]\nrender_distance = 12\n[rendering]\nrender_distance = 10");
        Assert.AreEqual(10, newOverlay.RenderDistance);
    }

    // ------------------------------------------------------------------ profiles / LOD

    [TestMethod]
    public void PerformancePresetsResolveToQualityProfiles()
    {
        var low = Parse("[performance]\npreset = \"low\"");
        Assert.AreEqual(PerformancePreset.Low, low.PerformancePreset);
        Assert.AreEqual(1.0f, low.ConfiguredQualityMultiplier, 1e-6f);
        Assert.AreEqual(0.5f, low.EffectiveQualityMultiplier, 1e-6f);
        Assert.AreEqual(0.5f, low.QualityMultiplier, 1e-6f);
        var lowProfile = low.ResolveQualityProfile();
        Assert.AreEqual(0.5f, lowProfile.Multiplier, 1e-6f);
        Assert.AreEqual(1, lowProfile.QuantizationLevelOffset);
        Assert.AreEqual(low.EffectiveQualityMultiplier, low.Performance.Profile.Multiplier, 1e-6f);
        Assert.AreEqual(1.0f, low.Performance.ConfiguredQualityMultiplier, 1e-6f);
        Assert.AreEqual(0.5f, low.Performance.EffectiveQualityMultiplier, 1e-6f);

        var medium = Parse("[performance]\npreset = \"medium\"");
        Assert.AreEqual(1.0f, medium.ConfiguredQualityMultiplier, 1e-6f);
        Assert.AreEqual(1.0f, medium.EffectiveQualityMultiplier, 1e-6f);
        Assert.AreEqual(0, medium.ResolveQualityProfile().QuantizationLevelOffset);

        var high = Parse("[performance]\npreset = \"high\"");
        Assert.AreEqual(1.0f, high.ConfiguredQualityMultiplier, 1e-6f);
        Assert.AreEqual(2.0f, high.EffectiveQualityMultiplier, 1e-6f);
        Assert.AreEqual(-1, high.ResolveQualityProfile().QuantizationLevelOffset);
        Assert.AreEqual(2.0f, high.QualityMultiplier, 1e-6f);

        var custom = Parse("[performance]\npreset = \"custom\"\nquality_multiplier = 1.5");
        Assert.AreEqual(1.5f, custom.ConfiguredQualityMultiplier, 1e-6f);
        Assert.AreEqual(1.5f, custom.EffectiveQualityMultiplier, 1e-6f);
        Assert.AreEqual(-1, custom.ResolveQualityProfile().QuantizationLevelOffset);

        var unknown = Parse("[performance]\npreset = \"bogus\"\nquality_multiplier = 2.0");
        Assert.AreEqual(PerformancePreset.Medium, unknown.PerformancePreset);
        Assert.AreEqual(2.0f, unknown.ConfiguredQualityMultiplier, 1e-6f);
        Assert.AreEqual(1.0f, unknown.EffectiveQualityMultiplier, 1e-6f);

        Assert.IsTrue(Parse("[performance]\nadaptive = true").AdaptiveQualityEnabled);
    }

    [TestMethod]
    public void QuantizationClampUsesThePrimitiveRange()
    {
        Assert.AreEqual(0, OctreeQuantizer.MinSupportedLevel);
        Assert.AreEqual(16, OctreeQuantizer.MaxSupportedLevel);

        var s = Parse("""
            [rendering.terrain]
            minimum_quantization_level = 999

            [[rendering.lod.levels]]
            distance = 0.0
            quantization = 999
            tessellation_scale = 1.0
            """);
        Assert.AreEqual(OctreeQuantizer.MaxSupportedLevel, s.MinimumRenderQuantizationLevel);
        Assert.AreEqual(OctreeQuantizer.MaxSupportedLevel, s.Lod.Bands[0].QuantizationLevel);
    }

    [TestMethod]
    public void LodBandsParseSortClampAndPinTheFirstDistanceToZero()
    {
        var s = Parse("""
            [rendering.lod]
            hysteresis = 24.0

            [[rendering.lod.levels]]
            distance = 128.0
            quantization = 99
            tessellation_scale = 3.0

            [[rendering.lod.levels]]
            distance = 0.0
            quantization = -1
            tessellation_scale = 0.01

            [[rendering.lod.levels]]
            distance = 64.0
            quantization = 2
            tessellation_scale = 0.5
            """);

        Assert.AreEqual(24f, s.LodHysteresisWorldUnits, 1e-6f);
        var bands = s.EffectiveLodBands;
        Assert.AreEqual(3, bands.Count);
        Assert.AreEqual(new LodBand(0f, 0, 0.1f), bands[0]);
        Assert.AreEqual(new LodBand(64f, 2, 0.5f), bands[1]);
        Assert.AreEqual(new LodBand(128f, OctreeQuantizer.MaxSupportedLevel, 2.0f), bands[2]);
    }

    [TestMethod]
    public void LodBandsDefaultWhenAbsent()
    {
        var s = Parse("[rendering.lod]\nhysteresis = 8.0");
        Assert.AreEqual(4, s.EffectiveLodBands.Count);
        Assert.AreEqual(0f, s.EffectiveLodBands[0].Distance, 1e-6f);
        Assert.AreEqual(224f, s.EffectiveLodBands[^1].Distance, 1e-6f);
        Assert.AreEqual(4, s.Lod.Bands.Count);
    }

    [TestMethod]
    public void LodBandsPinTheFirstDistanceToZeroAndEnforceStrictIncrease()
    {
        var s = Parse("""
            [[rendering.lod.levels]]
            distance = 10.0
            quantization = 1
            tessellation_scale = 1.0

            [[rendering.lod.levels]]
            distance = 20.0
            quantization = 2
            tessellation_scale = 0.5
            """);
        var bands = s.EffectiveLodBands;
        Assert.AreEqual(0f, bands[0].Distance, 1e-6f);
        Assert.AreEqual(20f, bands[1].Distance, 1e-6f);
    }

    // ------------------------------------------------------------------ validation

    [TestMethod]
    public void InvalidValuesClampAndFallBack()
    {
        var s = Parse("""
            [rendering]
            render_distance = 999

            [rendering.terrain]
            minimum_quantization_level = 99

            [rendering.shadows]
            map_size = 1

            [rendering.fog]
            start_ratio = 0.9
            end_ratio = 0.1

            [rendering.lod]
            hysteresis = -5.0

            [world]
            biome_region_size = 1
            player_residency_radius = 1
            unload_hysteresis_chunks = 99
            world_height = 999

            [performance]
            preset = "nonsense"
            """);

        Assert.AreEqual(24, s.RenderDistance);
        Assert.AreEqual(OctreeQuantizer.MaxSupportedLevel, s.MinimumRenderQuantizationLevel);
        Assert.AreEqual(512, s.ShadowMapSize);
        Assert.IsTrue(s.FogEndRatio >= s.FogStartRatio + 0.05f);
        Assert.AreEqual(0f, s.LodHysteresisWorldUnits, 1e-6f);
        Assert.AreEqual(64, s.BiomeRegionSize);
        Assert.AreEqual(2, s.PlayerResidencyRadius);
        Assert.AreEqual(6, s.UnloadHysteresisChunks);
        Assert.AreEqual(512, s.WorldHeight);
        Assert.AreEqual(PerformancePreset.Medium, s.PerformancePreset);

        var custom = Parse("[performance]\npreset = \"custom\"\nquality_multiplier = 99");
        Assert.AreEqual(4.0f, custom.QualityMultiplier, 1e-6f);
    }

    [TestMethod]
    public void TextureFilterNamesParse()
    {
        Assert.AreEqual(TextureFilter.Anisotropic8X,
            Parse("[rendering]\ntexture_filter = \"anisotropic_8x\"").TextureFilter);
        Assert.AreEqual(TextureFilter.Point,
            Parse("[graphics]\ntexture_filter = \"point\"").TextureFilter);
    }

    [TestMethod]
    public void NewControlsAreExposedForTheLodManager()
    {
        var s = Parse("""
            [rendering.terrain]
            minimum_quantization_level = 3
            base_tessellation_scale = 1.25

            [rendering.lod]
            hysteresis = 40.0

            [[rendering.lod.levels]]
            distance = 0.0
            quantization = 1
            tessellation_scale = 1.0

            [[rendering.lod.levels]]
            distance = 96.0
            quantization = 5
            tessellation_scale = 0.5
            """);

        Assert.AreEqual(3, s.TerrainRendering.MinimumQuantizationLevel);
        Assert.AreEqual(1.25f, s.TerrainRendering.BaseTessellationScale, 1e-6f);
        Assert.AreEqual(40f, s.Lod.HysteresisWorldUnits, 1e-6f);
        Assert.AreEqual(2, s.Lod.Bands.Count);
        Assert.AreEqual(5, s.Lod.Bands[1].QuantizationLevel);
        Assert.AreEqual(0.5f, s.Lod.Bands[1].TessellationScale, 1e-6f);
        // These are exposed but not yet consumed by the live renderer.
        Assert.AreEqual(PerformancePreset.Medium, s.Performance.Preset);
    }

    // ------------------------------------------------------------------ real file

    [TestMethod]
    public void RepositoryEngineTomlLoadsWithCurrentValues()
    {
        string path = FindRepositoryFile("engine.toml");
        var s = EngineSettings.LoadFromToml(File.ReadAllText(path));

        Assert.AreEqual(20, s.RenderDistance);
        Assert.AreEqual(6, s.PlayerResidencyRadius);
        Assert.AreEqual(2, s.UnloadHysteresisChunks);
        Assert.AreEqual(256, s.BiomeRegionSize);
        Assert.IsTrue(s.OrganicBiomeBlending);
        Assert.AreEqual(0.5f, s.TerrainQuantizationLevel, 1e-6f);
        Assert.IsTrue(s.FrustumCulling);
        Assert.IsTrue(s.FogEnabled);
        Assert.AreEqual(0.68f, s.FogStartRatio, 1e-6f);
        Assert.AreEqual(0.98f, s.FogEndRatio, 1e-6f);
        Assert.IsTrue(s.SmoothTerrainNormals);
        Assert.IsTrue(s.TerrainMacroVariation);
        Assert.IsTrue(s.FoliageEnabled);
        Assert.AreEqual(5, s.FoliageDistance);
        Assert.IsTrue(s.PropsEnabled);
        Assert.AreEqual(96f, s.PropDistance, 1e-6f);
        Assert.IsTrue(s.ShadowsEnabled);
        Assert.AreEqual(2048, s.ShadowMapSize);
        Assert.AreEqual(110f, s.ShadowDistance, 1e-6f);
        Assert.AreEqual(12, s.MaxPointLights);
        Assert.IsTrue(s.EnableLightingShader);
        Assert.AreEqual(PerformancePreset.Medium, s.PerformancePreset);
        Assert.AreEqual(1f, s.QualityMultiplier, 1e-6f);
        Assert.IsFalse(s.AdaptiveQualityEnabled);
        Assert.AreEqual(0, s.MinimumRenderQuantizationLevel);
        Assert.AreEqual(1f, s.TerrainTessellationScale, 1e-6f);
        Assert.IsFalse(s.TerrainLodEnabled);
        Assert.AreEqual(4, s.Lod.Bands.Count);
        Assert.AreEqual(new LodBand(0f, 0, 1.0f), s.Lod.Bands[0]);
        Assert.AreEqual(new LodBand(224f, 6, 0.25f), s.Lod.Bands[^1]);
        Assert.AreEqual(16f, s.LodHysteresisWorldUnits, 1e-6f);
    }

    [TestMethod]
    public void PersistentCacheMegabytesIsExposedThroughGetEffective()
    {
        string userPath = Path.Combine(Path.GetTempPath(), $"lr-settings-{Guid.NewGuid():N}.toml");
        try
        {
            string baseToml = """
                [performance]
                terrain_persistent_cache_mb = 512
                """;
            var initial = EngineSettings.LoadFromToml(baseToml);
            var service = new UserSettingsService(initial, userPath, baseToml);

            // Read from the base file, before any user override exists.
            Assert.AreEqual(512, service.Current.TerrainPersistentCacheMegabytes);
            Assert.AreEqual(512, service.GetEffective("performance", "terrain_persistent_cache_mb"));

            Assert.IsTrue(service.Set("performance", "terrain_persistent_cache_mb", 128));
            Assert.AreEqual(128, service.GetEffective("performance", "terrain_persistent_cache_mb"));

            // An out-of-range override must not desynchronize the effective read from the typed value.
            Assert.IsTrue(service.Set("performance", "terrain_persistent_cache_mb", 999999));
            Assert.AreEqual(service.Current.TerrainPersistentCacheMegabytes,
                service.GetEffective("performance", "terrain_persistent_cache_mb"));
        }
        finally
        {
            if (File.Exists(userPath))
                File.Delete(userPath);
        }
    }

    [TestMethod]
    public void MovementTuningIsExposedThroughGetEffective()
    {
        string userPath = Path.Combine(Path.GetTempPath(), $"lr-settings-{Guid.NewGuid():N}.toml");
        try
        {
            string baseToml = """
                [controls]
                ground_accel = 20.0
                ground_friction = 7.0
                air_accel = 18.0
                air_wish_ratio = 0.5
                bhop_max_speed = 2.0
                bhop_forward_gain = 0.08
                """;
            var initial = EngineSettings.LoadFromToml(baseToml);
            var service = new UserSettingsService(initial, userPath, baseToml);

            Assert.AreEqual(20.0f, service.Current.GroundAccel, 1e-6f);
            Assert.AreEqual(20.0f, Convert.ToSingle(service.GetEffective("controls", "ground_accel")), 1e-6f);
            Assert.AreEqual(7.0f, Convert.ToSingle(service.GetEffective("controls", "ground_friction")), 1e-6f);
            Assert.AreEqual(18.0f, Convert.ToSingle(service.GetEffective("controls", "air_accel")), 1e-6f);
            Assert.AreEqual(0.5f, Convert.ToSingle(service.GetEffective("controls", "air_wish_ratio")), 1e-6f);
            Assert.AreEqual(2.0f, Convert.ToSingle(service.GetEffective("controls", "bhop_max_speed")), 1e-6f);
            Assert.AreEqual(0.08f, Convert.ToSingle(service.GetEffective("controls", "bhop_forward_gain")), 1e-6f);
        }
        finally
        {
            if (File.Exists(userPath))
                File.Delete(userPath);
        }

        // Absent keys must fall back to the tuned defaults.
        var defaults = EngineSettings.LoadFromToml("[controls]\n");
        Assert.AreEqual(10.0f, defaults.GroundAccel, 1e-6f);
        Assert.AreEqual(5.2f, defaults.GroundFriction, 1e-6f);
        Assert.AreEqual(12.0f, defaults.AirAccel, 1e-6f);
        Assert.AreEqual(0.35f, defaults.AirWishRatio, 1e-6f);
        Assert.AreEqual(1.60f, defaults.BhopMaxSpeed, 1e-6f);
        Assert.AreEqual(0.10f, defaults.BhopForwardGain, 1e-6f);
    }

    [TestMethod]
    public void UserSettingsServiceAppliesLegacyAndNestedOverrides()
    {
        string userPath = Path.Combine(Path.GetTempPath(), $"lr-settings-{Guid.NewGuid():N}.toml");
        try
        {
            string baseToml = """
                [rendering]
                render_distance = 8

                [rendering.terrain]
                minimum_quantization_level = 0
                """;
            var initial = EngineSettings.LoadFromToml(baseToml);
            var service = new UserSettingsService(initial, userPath, baseToml);

            Assert.IsTrue(service.Set("rendering", "render_distance", 12));
            Assert.AreEqual(12, service.Current.RenderDistance);

            Assert.IsTrue(service.Set("rendering.terrain", "minimum_quantization_level", 3));
            Assert.AreEqual(3, service.Current.MinimumRenderQuantizationLevel);
            Assert.AreEqual(3, service.GetEffective("rendering.terrain", "minimum_quantization_level"));

            // A legacy-path override must still win over a new-format base file.
            Assert.IsTrue(service.Set("graphics", "render_distance", 14));
            Assert.AreEqual(14, service.Current.RenderDistance);
        }
        finally
        {
            if (File.Exists(userPath))
                File.Delete(userPath);
        }
    }

    [TestMethod]
    public void UserSettingsServicePersistsNestedOverridesAcrossReload()
    {
        string userPath = Path.Combine(Path.GetTempPath(), $"lr-settings-{Guid.NewGuid():N}.toml");
        try
        {
            string baseToml = """
                [rendering.foliage]
                enabled = true
                distance = 7
                density = 0.5
                """;
            var service = new UserSettingsService(EngineSettings.LoadFromToml(baseToml), userPath, baseToml);

            Assert.IsTrue(service.Set("rendering.foliage", "enabled", false));
            Assert.IsTrue(service.Save());
            Assert.IsTrue(File.ReadAllText(userPath).Contains("[rendering.foliage]"));

            // Reloading parses the written header into nested tables, which must remain usable.
            var reloaded = new UserSettingsService(EngineSettings.LoadFromToml(baseToml), userPath, baseToml);
            Assert.IsFalse(reloaded.Current.FoliageEnabled, "A nested override must survive a restart.");
            Assert.AreEqual(7, reloaded.Current.FoliageDistance);

            Assert.IsTrue(reloaded.Set("rendering.foliage", "distance", 9));
            Assert.AreEqual(9, reloaded.Current.FoliageDistance);
            Assert.IsFalse(reloaded.Current.FoliageEnabled);
        }
        finally
        {
            if (File.Exists(userPath))
                File.Delete(userPath);
        }
    }

    [TestMethod]
    public void UserSettingsServiceResetClearsLegacyTargetsAndPrunesNestedSections()
    {
        string userPath = Path.Combine(Path.GetTempPath(), $"lr-settings-{Guid.NewGuid():N}.toml");
        try
        {
            string baseToml = """
                [rendering]
                render_distance = 8

                [rendering.foliage]
                distance = 7
                """;
            var service = new UserSettingsService(EngineSettings.LoadFromToml(baseToml), userPath, baseToml);

            // The legacy key is migrated to rendering.render_distance; resetting the legacy section
            // must clear that canonical override too.
            Assert.IsTrue(service.Set("graphics", "render_distance", 14));
            Assert.AreEqual(14, service.Current.RenderDistance);
            Assert.IsTrue(service.Reset("graphics"));
            Assert.AreEqual(8, service.Current.RenderDistance);

            Assert.IsTrue(service.Set("rendering.foliage", "distance", 9));
            Assert.AreEqual(9, service.Current.FoliageDistance);
            Assert.IsTrue(service.Reset("rendering.foliage"));
            Assert.AreEqual(7, service.Current.FoliageDistance);
        }
        finally
        {
            if (File.Exists(userPath))
                File.Delete(userPath);
        }
    }

    // ------------------------------------------------------------------ helpers
    private static EngineSettings Parse(string toml) => EngineSettings.LoadFromToml(toml);

    private static string FindRepositoryFile(string name)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, name);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        Assert.Fail($"Could not find '{name}' above {AppContext.BaseDirectory}.");
        return string.Empty;
    }

    private static void AssertMappedEqual(EngineSettings a, EngineSettings b)
    {
        Assert.AreEqual(a.RenderDistance, b.RenderDistance);
        Assert.AreEqual(a.FieldOfView, b.FieldOfView, 1e-6f);
        Assert.AreEqual(a.FogEnabled, b.FogEnabled);
        Assert.AreEqual(a.FogStartRatio, b.FogStartRatio, 1e-6f);
        Assert.AreEqual(a.FogEndRatio, b.FogEndRatio, 1e-6f);
        Assert.AreEqual(a.SmoothTerrainNormals, b.SmoothTerrainNormals);
        Assert.AreEqual(a.TextureFilter, b.TextureFilter);
        Assert.AreEqual(a.GenerateMipmaps, b.GenerateMipmaps);
        Assert.AreEqual(a.EnableLightingShader, b.EnableLightingShader);
        Assert.AreEqual(a.ShowWater, b.ShowWater);
        Assert.AreEqual(a.FoliageEnabled, b.FoliageEnabled);
        Assert.AreEqual(a.FoliageDistance, b.FoliageDistance);
        Assert.AreEqual(a.FoliageDensity, b.FoliageDensity, 1e-6f);
        Assert.AreEqual(a.PropsEnabled, b.PropsEnabled);
        Assert.AreEqual(a.PropDistance, b.PropDistance, 1e-6f);
        Assert.AreEqual(a.TerrainLodEnabled, b.TerrainLodEnabled);
        Assert.AreEqual(a.TerrainLodStartChunks, b.TerrainLodStartChunks);
        Assert.AreEqual(a.TerrainLodStepChunks, b.TerrainLodStepChunks);
        Assert.AreEqual(a.TerrainLodMaxLevel, b.TerrainLodMaxLevel);
        Assert.AreEqual(a.TerrainLodHysteresisChunks, b.TerrainLodHysteresisChunks, 1e-6f);
        Assert.AreEqual(a.TerrainTessellationScale, b.TerrainTessellationScale, 1e-6f);
        Assert.AreEqual(a.PlayerResidencyRadius, b.PlayerResidencyRadius);
        Assert.AreEqual(a.FrustumCulling, b.FrustumCulling);
        Assert.AreEqual(a.UnloadHysteresisChunks, b.UnloadHysteresisChunks);
        Assert.AreEqual(a.WorldSeed, b.WorldSeed);
        Assert.AreEqual(a.WorldHeight, b.WorldHeight);
        Assert.AreEqual(a.BiomeRegionSize, b.BiomeRegionSize);
        Assert.AreEqual(a.OrganicBiomeBlending, b.OrganicBiomeBlending);
        Assert.AreEqual(a.TerrainQuantizationLevel, b.TerrainQuantizationLevel, 1e-6f);
        Assert.AreEqual(a.ShadowsEnabled, b.ShadowsEnabled);
        Assert.AreEqual(a.ShadowMapSize, b.ShadowMapSize);
        Assert.AreEqual(a.ShadowDistance, b.ShadowDistance, 1e-6f);
        Assert.AreEqual(a.ShadowStrength, b.ShadowStrength, 1e-6f);
        Assert.AreEqual(a.TerrainShadowTaps, b.TerrainShadowTaps);
        Assert.AreEqual(a.MaxPointLights, b.MaxPointLights);
        Assert.AreEqual(a.PointLightDistance, b.PointLightDistance, 1e-6f);
        Assert.AreEqual(a.PerformancePreset, b.PerformancePreset);
        Assert.AreEqual(a.ConfiguredQualityMultiplier, b.ConfiguredQualityMultiplier, 1e-6f);
        Assert.AreEqual(a.EffectiveQualityMultiplier, b.EffectiveQualityMultiplier, 1e-6f);
        Assert.AreEqual(a.MinimumRenderQuantizationLevel, b.MinimumRenderQuantizationLevel);
        Assert.AreEqual(a.LodHysteresisWorldUnits, b.LodHysteresisWorldUnits, 1e-6f);
        CollectionAssert.AreEqual(a.EffectiveLodBands.ToList(), b.EffectiveLodBands.ToList());
    }

    [TestMethod]
    public void ExplicitConcurrencyAndUploadBudgetSettingsAreRespected()
    {
        var s = Parse("""
            [runtime]
            task_background_workers = 6

            [performance]
            preset = "medium"
            terrain_generation_concurrency = 7
            terrain_mesh_workers = 9
            chunk_gpu_upload_budget_ms = 5.5
            """);

        Assert.AreEqual(6, s.TaskBackgroundWorkers);
        Assert.AreEqual(7, s.BaseTerrainGenerationConcurrency);
        Assert.AreEqual(7, s.EffectiveTerrainGenerationConcurrency);
        Assert.AreEqual(9, s.BaseTerrainMeshWorkers);
        Assert.AreEqual(9, s.EffectiveTerrainMeshWorkers);
        Assert.AreEqual(5.5f, s.EffectiveChunkGpuUploadBudgetMs, 1e-6f);
    }

    [TestMethod]
    public void AutoConcurrencyDefaultsScaleWithProcessorCount()
    {
        var s = EngineSettings.Default;
        int expectedGen = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
        int expectedMesh = Math.Clamp(Environment.ProcessorCount / 2, 2, 10);

        Assert.AreEqual(0, s.TerrainGenerationConcurrency);
        Assert.AreEqual(0, s.TerrainMeshWorkers);
        Assert.AreEqual(expectedGen, s.BaseTerrainGenerationConcurrency);
        Assert.AreEqual(expectedMesh, s.BaseTerrainMeshWorkers);
    }
}
