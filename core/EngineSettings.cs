using System.Globalization;
using System.Linq;
using LunarRay.Core.World;
using Raylib_cs;
using Tomlyn;
using Tomlyn.Model;

namespace LunarRay.Core;

public sealed record EngineSettings(
    // [engine]
    bool Debug,
    LogLevel LogLevel,
    string ScenePreset,
    // [runtime]
    int TargetFps,
    int TaskTargetFps,
    int TaskBackgroundWorkers,
    // [window]
    int WindowWidth,
    int WindowHeight,
    string WindowTitle,
    bool WindowFullscreen,
    bool WindowBorderless,
    bool WindowVSync,
    bool WindowResizable,
    bool WindowHighDpi,
    bool WindowMsaa4x,
    // [graphics]
    int RenderDistance,
    float FieldOfView,
    bool FogEnabled,
    float FogStartRatio,
    float FogEndRatio,
    bool SmoothTerrainNormals,
    TextureFilter TextureFilter,
    bool GenerateMipmaps,
    bool EnableLightingShader,
    bool ShowWater,
    bool FoliageEnabled,
    int FoliageDistance,
    float FoliageDensity,
    bool PropsEnabled,
    float PropDistance,
    // [performance]
    bool FrustumCulling,
    bool FluidSimulation,
    int ChunkLoadsPerTick,
    int ChunkUnloadsPerTick,
    int ChunkGpuUploadsPerTick,
    int ChunkGpuUnloadsPerTick,
    int ChunkBackgroundSchedulesPerTick,
    int UnloadHysteresisChunks,
    int MaxDirtyRemeshesPerFrame,
    // [controls]
    float MouseSensitivity,
    bool InvertY,
    float WalkSpeed,
    float JumpHeight,
    float Gravity,
    float StepHeight,
    float FlySpeed,
    float SprintMultiplier,
    float GroundAccel,
    float GroundFriction,
    float AirAccel,
    float AirWishRatio,
    float BhopMaxSpeed,
    float BhopForwardGain,
    float EditReach,
    int DefaultEditGridDepth,
    string PlayerScript,
    // [world]
    int WorldSeed,
    int WorldHeight,
    int BiomeRegionSize,
    bool OrganicBiomeBlending,
    string BootScript,
    // [diagnostics]
    bool CaptureCursorOnStart,
    bool ShowDevHud,
    string? SourcePath,
    // [keybindings]
    IReadOnlyDictionary<string, string>? KeyBindings = null,
    // [brushes]
    IReadOnlyList<string>? Brushes = null,
    IReadOnlyDictionary<string, string>? BrushAliases = null,
    // [runtime] IO logic tick rate
    int LogicTickHz = 20,
    // [runtime] fixed player movement simulation rate shared by prediction and authority
    int MovementTickHz = 60,
    // [controls] whether remote clients may request scripted flight
    bool AllowClientFlight = false,
    // [storage] persistence & InitialData
    string DataDir = "data",
    string WorldId = "default",
    string InitialDataPrefix = "InitialData",
    bool SaveOnExit = true,
    int AutosaveIntervalSeconds = 120,
    // [atmosphere] lighting, sky, height fog & independent shadow/light budgets
    float TimeOfDay = 10.0f,
    float TimeScale = 0.0f,
    float FogDensity = 0.0042f,
    float FogHeightFalloff = 0.028f,
    float FogBaseHeight = 18.0f,
    bool ShadowsEnabled = true,
    int ShadowMapSize = 2048,
    float ShadowDistance = 110.0f,
    float ShadowStrength = 0.95f,
    int MaxPointLights = 12,
    float PointLightDistance = 96.0f,
    // [audio] VFS-backed 2D/3D audio buses
    bool AudioEnabled = true,
    float MasterVolume = 0.85f,
    float SfxVolume = 0.90f,
    float MusicVolume = 0.60f,
    float AmbientVolume = 0.70f,
    float UiVolume = 0.80f,
    int TerrainShadowTaps = 4,
    bool TerrainMacroVariation = true,
    // [simulation] generic cellular voxel update scheduler
    bool SimulationEnabled = true,
    float SimulationRadius = 64.0f,
    int SimulationMaxUpdatesPerTick = 64,
    float SimulationBudgetMs = 2.0f,
    double OfflineCatchupMaxSeconds = 86400.0,
    // [world] intentional pre-collapse terrain height quantization (0 = full-resolution opt-in)
    float TerrainQuantizationLevel = 0.5f,
    // [generation] bounded heightfield cleanup before octree construction
    bool GeometryCleanup = true,
    float GeometryCleanupStrength = 1.0f,
    // [graphics] distance-based render LOD bands; authoritative data is unaffected
    bool TerrainLodEnabled = false,
    int TerrainLodStartChunks = 6,
    int TerrainLodStepChunks = 5,
    int TerrainLodMaxLevel = 3,
    float TerrainLodHysteresisChunks = 1.0f,
    // [graphics] multiplier on warped-terrain tessellation resolution (0.1 = coarse .. 2.0 = fine; 1.0 = safe baseline)
    float TerrainTessellationScale = 1.0f,
    // Player-local residency: the camera-Y band is demanded across this XZ radius (in chunks)
    // for collision / caves / overhangs / chasms, independent of surface-based demand.
    int PlayerResidencyRadius = 6,
    // [performance] quality profile. Medium is the baseline (1.0).
    PerformancePreset PerformancePreset = PerformancePreset.Medium,
    // Raw configured multiplier (only used when preset = custom); effective multiplier is derived.
    float ConfiguredQualityMultiplier = 1.0f,
    bool AdaptiveQualityEnabled = false,
    // [rendering.terrain] floor for LOD-selected render quantization (pending LODManager).
    int MinimumRenderQuantizationLevel = 0,
    // [rendering.lod] configurable quality bands (pending LODManager; not consumed yet).
    IReadOnlyList<LodBand>? LodBands = null,
    float LodHysteresisWorldUnits = 16.0f,
    // [performance] bounded terrain render-product cache and scheduling budgets (megabytes/counts).
    // Defaults trade memory for streaming on 16GB cards: larger inactive caches and per-tick upload
    // budgets keep more LOD/seam variants resident so the camera avoids re-mesh/re-upload stalls.
    int TerrainCacheCpuMegabytes = 384,
    int TerrainCacheGpuMegabytes = 512,
    int TerrainPersistentCacheMegabytes = 1024,
    int TerrainQuantizedCacheMegabytes = 96,
    int TerrainMaxRepresentationsPerChunk = 6,
    int FoliageBuildsPerTick = 4,
    int TerrainDemandRefreshTicks = 60,
    // [performance] streaming throughput. Zero selects the CPU-scaled worker baseline.
    int TerrainGenerationConcurrency = 0,
    int TerrainMeshWorkers = 0,
    // [performance] wall-clock budget for owner-thread terrain GPU uploads per frame.
    float ChunkGpuUploadBudgetMs = 3.0f)
{
    public static IReadOnlyList<string> DefaultBrushes { get; } =
    [
        "dirt+grass",
        "dirt",
        "stone",
        "stone+copper",
        "sand",
        "wood",
        "water",
        "lava",
        "cobble",
        "gravel",
        "glass",
        "leaves",
        "stone+iron",
        "stone+gold",
        "stone+coal",
        "stone+diamond",
        "dirt+snow",
        "dirt+dry_grass",
    ];

    public static IReadOnlyDictionary<string, string> DefaultBrushAliases { get; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> EffectiveBrushes => Brushes is { Count: > 0 } ? Brushes : DefaultBrushes;
    public IReadOnlyDictionary<string, string> EffectiveBrushAliases => BrushAliases ?? DefaultBrushAliases;

    /// <summary>
    /// Resolves <see cref="DataDir"/> into an absolute directory path.
    /// Supports portable relative paths (resolved against <paramref name="baseDir"/> or the executable directory)
    /// as well as OS profile tokens ({AppData}, {LocalAppData}, {UserHome}) for non-portable installs.
    /// </summary>
    public string ResolveDataDirectory(string? baseDir = null)
        => ResolveStoragePath(DataDir, baseDir);

    public static string ResolveStoragePath(string? configuredPath, string? baseDir = null)
    {
        string raw = string.IsNullOrWhiteSpace(configuredPath) ? "data" : configuredPath.Trim();

        raw = ReplacePathToken(raw, "{AppData}", Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        raw = ReplacePathToken(raw, "{LocalAppData}", Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        raw = ReplacePathToken(raw, "{UserHome}", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

        if (Path.IsPathRooted(raw))
            return Path.GetFullPath(raw);

        string root = !string.IsNullOrWhiteSpace(baseDir)
            ? baseDir
            : AppContext.BaseDirectory;
        return Path.GetFullPath(Path.Combine(root, raw));
    }

    private static string ReplacePathToken(string input, string token, string value)
    {
        if (string.IsNullOrEmpty(value))
            return input;
        return input.Replace(token, value, StringComparison.OrdinalIgnoreCase);
    }
    public static IReadOnlyDictionary<string, string> DefaultKeyBindings { get; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["cursor_unlock"] = "LeftAlt",
            ["cursor_toggle"] = "Tab",
            ["ui_dismiss"] = "Escape",
            ["toggle_console"] = "Grave",
            ["interact"] = "E",
            ["wire_toggle"] = "H",
            ["wire_select"] = "X",
            ["wire_connect"] = "Z",
            ["toggle_inventory"] = "I",
            ["toggle_crafting"] = "K",
            ["toggle_progression"] = "P",
            ["toggle_build"] = "B",
            ["build_rotate"] = "Q",
            ["build_place"] = "MouseLeft",
            ["build_remove"] = "MouseRight",
            ["move_forward"] = "W",
            ["move_backward"] = "S",
            ["move_left"] = "A",
            ["move_right"] = "D",
            ["jump"] = "Space",
            ["crouch"] = "C",
            ["sprint"] = "LeftShift",
            ["toggle_fly"] = "V",
            ["toggle_edit"] = "F2",
            ["toggle_hud"] = "F1",
            ["toggle_debug_renderer"] = "F10",
            ["lod_override"] = "F7",
            ["lod_toggle"] = "F8",
            ["view_dist_down"] = "[",
            ["view_dist_up"] = "]",
            ["edit_undo"] = "Ctrl+Z",
            ["edit_redo"] = "Ctrl+Y",
            ["edit_subdivide"] = "G",
            ["edit_paint"] = "T",
            ["edit_face_mode"] = "F",
            ["edit_corner_mode"] = "R",
            ["palette_1"] = "1",
            ["palette_2"] = "2",
            ["palette_3"] = "3",
            ["palette_4"] = "4",
            ["palette_5"] = "5",
            ["palette_6"] = "6",
            ["palette_7"] = "7",
            ["palette_8"] = "8",
            ["palette_9"] = "9",
        };

    public IReadOnlyDictionary<string, string> EffectiveKeyBindings => KeyBindings ?? DefaultKeyBindings;

    /// <summary>Default LOD bands used when [rendering.lod] defines none.</summary>
    public static IReadOnlyList<LodBand> DefaultLodBands { get; } = Array.AsReadOnly(new LodBand[]
    {
        new(0f, 0, 1.0f),
        new(64f, 2, 0.75f),
        new(128f, 4, 0.5f),
        new(224f, 6, 0.25f),
    });

    public IReadOnlyList<LodBand> EffectiveLodBands =>
        LodBands is { Count: > 0 } ? LodBands : DefaultLodBands;

    /// <summary>
    /// Resolves the configured preset into a typed quality bias. This is an input for the future
    /// LODManager; it is deliberately not applied to live render settings in this phase.
    /// </summary>
    public PerformanceProfile ResolveQualityProfile()
    {
        float multiplier = PerformancePreset switch
        {
            PerformancePreset.Low => 0.5f,
            PerformancePreset.High => 2.0f,
            PerformancePreset.Custom => Math.Clamp(ConfiguredQualityMultiplier, 0.25f, 4.0f),
            _ => 1.0f,
        };

        // Deterministic inverse mapping: quantization level is logarithmic in cell size, so a
        // quality multiplier m maps to round(-log2(m)) levels (lower quality -> coarser snapshot).
        // Medium (1.0) is neutral; the offset is bounded to keep the policy conservative.
        int quantizationOffset = Math.Clamp(
            (int)MathF.Round(-MathF.Log2(multiplier), MidpointRounding.AwayFromZero), -2, 2);

        return new PerformanceProfile(
            PerformancePreset,
            multiplier,
            Math.Clamp(multiplier, 0.25f, 4.0f),
            quantizationOffset,
            Math.Clamp(multiplier, 0.25f, 4.0f),
            Math.Clamp(multiplier, 0.25f, 2.5f),
            Math.Clamp(multiplier, 0.25f, 2.0f));
    }

    /// <summary>Effective quality multiplier after the preset is applied. Configured value stays separate.</summary>
    public float EffectiveQualityMultiplier => ResolveQualityProfile().Multiplier;

    /// <summary>Compatibility alias for the effective multiplier.</summary>
    public float QualityMultiplier => EffectiveQualityMultiplier;

    // Presets scale the configured baselines (engine.toml / Default) by the profile's relative
    // multipliers; they never replace them with independent values. Medium (1.0) is identity.
    public int EffectiveRenderDistance =>
        ScaleInt(RenderDistance, ResolveQualityProfile().Multiplier, 2, 24);

    // Streaming throughput shares a conservative preset scale (not the visual-quality 0.5/2.0
    // multiplier): Low 0.65, Medium 1.0 (identity), High 1.5.
    private float StreamingThroughputMultiplier => PerformancePreset switch
    {
        PerformancePreset.Low => 0.65f,
        PerformancePreset.High => 1.5f,
        PerformancePreset.Custom => Math.Clamp(ConfiguredQualityMultiplier, 0.25f, 4.0f),
        _ => 1.0f,
    };

    public int BaseTerrainGenerationConcurrency => TerrainGenerationConcurrency > 0
        ? TerrainGenerationConcurrency
        : Math.Clamp(Environment.ProcessorCount / 2, 2, 8);

    public int EffectiveTerrainGenerationConcurrency =>
        ScaleInt(BaseTerrainGenerationConcurrency, StreamingThroughputMultiplier, 1, 16);

    public int BaseTerrainMeshWorkers => TerrainMeshWorkers > 0
        ? TerrainMeshWorkers
        : Math.Clamp(Environment.ProcessorCount / 2, 2, 10);

    public int EffectiveTerrainMeshWorkers =>
        ScaleInt(BaseTerrainMeshWorkers, StreamingThroughputMultiplier, 1, 16);

    public int EffectiveChunkGpuUploadsPerTick =>
        ScaleInt(ChunkGpuUploadsPerTick, StreamingThroughputMultiplier, 1, 64);

    public float EffectiveChunkGpuUploadBudgetMs =>
        ScaleFloat(ChunkGpuUploadBudgetMs, StreamingThroughputMultiplier, 0.25f, 16f);

    // Compatibility aliases for diagnostics/tests probing the resolved throughput fields.
    public int EffectiveGenerationConcurrency => EffectiveTerrainGenerationConcurrency;
    public int EffectiveMeshWorkers => EffectiveTerrainMeshWorkers;
    public float EffectiveGpuUploadBudgetMs => EffectiveChunkGpuUploadBudgetMs;
    public float EffectiveTerrainUploadBudgetMs => EffectiveChunkGpuUploadBudgetMs;

    public int EffectiveTerrainCacheCpuMegabytes =>
        ScaleInt(TerrainCacheCpuMegabytes, ResolveQualityProfile().Multiplier, 16, 4096);

    public int EffectiveTerrainCacheGpuMegabytes =>
        ScaleInt(TerrainCacheGpuMegabytes, ResolveQualityProfile().Multiplier, 16, 4096);

    public float EffectiveFoliageDensity =>
        ScaleFloat(FoliageDensity, ResolveQualityProfile().FoliageDensityScale, 0.1f, 2.5f);

    public int EffectiveShadowMapSize =>
        ScaleShadowMapSize(ShadowMapSize, ResolveQualityProfile().ShadowResolutionScale);

    private static int ScaleInt(int configured, float scale, int min, int max)
    {
        float scaled = configured * scale;
        if (!float.IsFinite(scaled))
            return Math.Clamp(configured, min, max);
        return Math.Clamp((int)MathF.Round(scaled, MidpointRounding.AwayFromZero), min, max);
    }

    private static float ScaleFloat(float configured, float scale, float min, float max)
    {
        float scaled = configured * scale;
        return float.IsFinite(scaled) ? Math.Clamp(scaled, min, max) : Math.Clamp(configured, min, max);
    }

    private static int ScaleShadowMapSize(int configured, float scale)
    {
        float scaled = configured * scale;
        int clamped = float.IsFinite(scaled)
            ? Math.Clamp((int)MathF.Round(scaled, MidpointRounding.AwayFromZero), 512, 4096)
            : Math.Clamp(configured, 512, 4096);
        // Match AtmosphereManager's snap: smallest supported power of two >= requested size.
        int pot = 512;
        while (pot < clamped && pot < 4096)
            pot <<= 1;
        return pot;
    }

    public PerformanceSettings Performance => new(
        PerformancePreset, ConfiguredQualityMultiplier, EffectiveQualityMultiplier,
        AdaptiveQualityEnabled, ResolveQualityProfile(),
        ChunkLoadsPerTick, ChunkUnloadsPerTick, EffectiveChunkGpuUploadsPerTick, ChunkGpuUnloadsPerTick,
        ChunkBackgroundSchedulesPerTick, MaxDirtyRemeshesPerFrame);

    public WorldSettings World => new(WorldSeed, WorldHeight, PlayerResidencyRadius, UnloadHysteresisChunks);

    public GenerationSettings Generation => new(BiomeRegionSize, OrganicBiomeBlending, TerrainQuantizationLevel,
        GeometryCleanup, GeometryCleanupStrength);

    public RenderingSettings Rendering => new(
        EffectiveRenderDistance, FieldOfView, FrustumCulling, TextureFilter, GenerateMipmaps, ShowWater);

    public TerrainRenderSettings TerrainRendering => new(
        MinimumRenderQuantizationLevel, TerrainTessellationScale, SmoothTerrainNormals, TerrainMacroVariation);

    public FoliageSettings Foliage => new(FoliageEnabled, FoliageDistance, EffectiveFoliageDensity);

    /// <summary>Bounded terrain render-product cache and scheduling budgets.</summary>
    public TerrainBudgetSettings TerrainBudget => new(
        Math.Max(1, EffectiveTerrainCacheCpuMegabytes) * 1024L * 1024L,
        Math.Max(1, EffectiveTerrainCacheGpuMegabytes) * 1024L * 1024L,
        Math.Max(1, TerrainQuantizedCacheMegabytes) * 1024L * 1024L,
        TerrainMaxRepresentationsPerChunk,
        FoliageBuildsPerTick,
        TerrainDemandRefreshTicks);

    public PropsSettings Props => new(PropsEnabled, PropDistance);

    public ShadowSettings Shadows => new(ShadowsEnabled, EffectiveShadowMapSize, ShadowDistance, ShadowStrength, TerrainShadowTaps);

    public LightingSettings Lighting => new(EnableLightingShader, MaxPointLights, PointLightDistance);

    public FogSettings RenderFog => new(FogEnabled, FogStartRatio, FogEndRatio);

    public AtmosphereSettings Atmosphere => new(
        TimeOfDay, TimeScale, FogDensity, FogHeightFalloff, FogBaseHeight);

    public LodSettings Lod => new(
        TerrainLodEnabled, LodHysteresisWorldUnits, EffectiveLodBands,
        TerrainLodStartChunks, TerrainLodStepChunks, TerrainLodMaxLevel, TerrainLodHysteresisChunks);

    public static EngineSettings Load() => Load(dataDirOverride: null);

    public static EngineSettings Load(string? dataDirOverride)
    {
        EngineSettings baseSettings = Default;
        string? baseToml = null;
        string? sourcePath = null;

        foreach (var candidate in EnumerateConfigCandidates())
        {
            if (!File.Exists(candidate))
                continue;

            try
            {
                baseToml = File.ReadAllText(candidate);
                sourcePath = candidate;
                baseSettings = LoadFromToml(baseToml, candidate);
                break;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Engine settings load failed '{candidate}': {ex.Message}");
                return Default with { SourcePath = candidate };
            }
        }

        string userPath = !string.IsNullOrWhiteSpace(dataDirOverride)
            ? Path.Combine(Path.GetFullPath(dataDirOverride), "user.toml")
            : ResolveUserSettingsPath(baseSettings, ContentPathResolver.ResolveStorageBaseDir(baseSettings.DataDir));
        if (File.Exists(userPath))
        {
            try
            {
                string userToml = File.ReadAllText(userPath);
                return LoadFromTomlWithOverlay(baseToml ?? string.Empty, userToml, sourcePath);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"User settings load failed '{userPath}': {ex.Message}");
            }
        }

        return baseSettings;
    }

    public static string ResolveUserSettingsPath(EngineSettings settings, string? baseDir = null)
        => Path.Combine(settings.ResolveDataDirectory(baseDir), "user.toml");

    public static EngineSettings LoadFromToml(string tomlText, string? sourcePath = null)
    {
        var model = Toml.Parse(tomlText).ToModel();
        return Parse(model, sourcePath);
    }

    /// <summary>
    /// Parses <paramref name="baseTomlText"/> and recursively overlays any sections/keys present
    /// in <paramref name="userTomlText"/> (e.g. <c>&lt;data_dir&gt;/user.toml</c>), overriding only
    /// what the user file explicitly specifies.
    /// </summary>
    public static EngineSettings LoadFromTomlWithOverlay(string baseTomlText, string? userTomlText, string? sourcePath = null)
    {
        var baseModel = string.IsNullOrWhiteSpace(baseTomlText)
            ? new TomlTable()
            : Toml.Parse(baseTomlText).ToModel();

        if (!string.IsNullOrWhiteSpace(userTomlText))
        {
            var overlayModel = Toml.Parse(userTomlText).ToModel();
            NormalizeLegacyOverlay(overlayModel);
            MergeTomlTables(baseModel, overlayModel);
        }

        return Parse(baseModel, sourcePath);
    }

    /// <summary>
    /// Maps legacy section/key overrides in a user overlay onto their canonical new paths before
    /// merging. This makes a legacy <c>user.toml</c> override still win over a new-format base file.
    /// If the overlay already contains the new key, the new key wins within that overlay.
    /// </summary>
    private static void NormalizeLegacyOverlay(TomlTable overlay)
    {
        foreach (var map in LegacyOverlayMap)
        {
            if (!overlay.TryGetValue(map.LegacySection, out var rawLegacy) || rawLegacy is not TomlTable legacy)
                continue;
            if (!legacy.TryGetValue(map.LegacyKey, out var value))
                continue;

            TomlTable target = EnsureSection(overlay, map.NewSection);
            if (!target.ContainsKey(map.NewKey))
                target[map.NewKey] = value;
        }
    }

    private static TomlTable EnsureSection(TomlTable root, string dottedPath)
    {
        TomlTable current = root;
        foreach (string part in dottedPath.Split('.'))
        {
            if (!current.TryGetValue(part, out var raw) || raw is not TomlTable next)
            {
                next = new TomlTable();
                current[part] = next;
            }
            current = next;
        }
        return current;
    }

    internal static bool TryMapLegacySetting(string section, string key, out string newSection, out string newKey)
    {
        string sec = section.Trim().ToLowerInvariant();
        string k = key.Trim().ToLowerInvariant();
        foreach (var map in LegacyOverlayMap)
        {
            if (string.Equals(map.LegacySection, sec, StringComparison.OrdinalIgnoreCase)
                && string.Equals(map.LegacyKey, k, StringComparison.OrdinalIgnoreCase))
            {
                newSection = map.NewSection;
                newKey = map.NewKey;
                return true;
            }
        }

        newSection = sec;
        newKey = k;
        return false;
    }

    /// <summary>
    /// Canonical section/key pairs that a legacy section's keys migrate to. Used to make a
    /// section-level <c>Reset</c> of a legacy section clear the canonical overrides it maps to.
    /// </summary>
    internal static IReadOnlyList<(string NewSection, string NewKey)> GetLegacyTargets(string legacySection)
    {
        string sec = legacySection.Trim().ToLowerInvariant();
        var targets = new List<(string NewSection, string NewKey)>();
        foreach (var map in LegacyOverlayMap)
        {
            if (string.Equals(map.LegacySection, sec, StringComparison.OrdinalIgnoreCase))
                targets.Add((map.NewSection, map.NewKey));
        }
        return targets;
    }

    private readonly record struct LegacyOverlayEntry(
        string LegacySection, string LegacyKey, string NewSection, string NewKey);

    private static readonly LegacyOverlayEntry[] LegacyOverlayMap =
    [
        new("graphics", "render_distance", "rendering", "render_distance"),
        new("world", "render_distance", "rendering", "render_distance"),
        new("graphics", "fov", "rendering", "fov"),
        new("graphics", "fog_enabled", "rendering.fog", "enabled"),
        new("graphics", "fog_start_ratio", "rendering.fog", "start_ratio"),
        new("graphics", "fog_end_ratio", "rendering.fog", "end_ratio"),
        new("graphics", "smooth_terrain_normals", "rendering.terrain", "smooth_terrain_normals"),
        new("graphics", "terrain_macro_variation", "rendering.terrain", "terrain_macro_variation"),
        new("graphics", "texture_filter", "rendering", "texture_filter"),
        new("graphics", "mipmaps", "rendering", "mipmaps"),
        new("graphics", "show_water", "rendering", "show_water"),
        new("graphics", "lighting_shader", "rendering.lighting", "lighting_shader"),
        new("graphics", "foliage_enabled", "rendering.foliage", "enabled"),
        new("graphics", "foliage_distance", "rendering.foliage", "distance"),
        new("graphics", "foliage_density", "rendering.foliage", "density"),
        new("graphics", "props_enabled", "rendering.props", "enabled"),
        new("graphics", "prop_distance", "rendering.props", "distance"),
        new("graphics", "terrain_lod_enabled", "rendering.lod", "enabled"),
        new("graphics", "terrain_tessellation_scale", "rendering.terrain", "base_tessellation_scale"),
        new("graphics", "player_residency_radius", "world", "player_residency_radius"),
        new("performance", "frustum_culling", "rendering", "frustum_culling"),
        new("performance", "unload_hysteresis_chunks", "world", "unload_hysteresis_chunks"),
        new("performance", "fluid_simulation", "simulation", "enabled"),
        new("atmosphere", "shadows_enabled", "rendering.shadows", "enabled"),
        new("atmosphere", "shadow_map_size", "rendering.shadows", "map_size"),
        new("atmosphere", "shadow_distance", "rendering.shadows", "distance"),
        new("atmosphere", "shadow_strength", "rendering.shadows", "strength"),
        new("atmosphere", "terrain_shadow_taps", "rendering.shadows", "terrain_taps"),
        new("atmosphere", "max_point_lights", "rendering.lighting", "max_point_lights"),
        new("atmosphere", "point_light_distance", "rendering.lighting", "point_light_distance"),
        new("world", "biome_region_size", "generation", "biome_region_size"),
        new("world", "organic_biome_blending", "generation", "organic_biome_blending"),
        new("world", "terrain_quantization_level", "generation", "terrain_quantization_level"),
    ];

    internal static void MergeTomlTables(TomlTable target, TomlTable overlay)
    {
        foreach (var kv in overlay)
        {
            if (kv.Value is TomlTable overlaySub && target.TryGetValue(kv.Key, out var existing) && existing is TomlTable targetSub)
            {
                MergeTomlTables(targetSub, overlaySub);
            }
            else
            {
                target[kv.Key] = kv.Value;
            }
        }
    }

    public static EngineSettings Default { get; } = new(
        Debug: false,
        LogLevel: LogLevel.Info,
        ScenePreset: "singleplayer",
        TargetFps: 60,
        TaskTargetFps: 60,
        TaskBackgroundWorkers: 0,
        WindowWidth: 1280,
        WindowHeight: 720,
        WindowTitle: "LunarRay - Octree World Engine",
        WindowFullscreen: false,
        WindowBorderless: false,
        WindowVSync: true,
        WindowResizable: true,
        WindowHighDpi: true,
        WindowMsaa4x: true,
        RenderDistance: 20,
        FieldOfView: 65f,
        FogEnabled: true,
        FogStartRatio: 0.68f,
        FogEndRatio: 0.98f,
        SmoothTerrainNormals: true,
        TextureFilter: TextureFilter.Anisotropic4X,
        GenerateMipmaps: true,
        EnableLightingShader: true,
        ShowWater: true,
        FoliageEnabled: true,
        FoliageDistance: 5,
        FoliageDensity: 1.0f,
        PropsEnabled: true,
        PropDistance: 96f,
        FrustumCulling: true,
        FluidSimulation: true,
        ChunkLoadsPerTick: 12,
        ChunkUnloadsPerTick: 8,
        ChunkGpuUploadsPerTick: 24,
        ChunkGpuUnloadsPerTick: 16,
        ChunkBackgroundSchedulesPerTick: 16,
        UnloadHysteresisChunks: 2,
        MaxDirtyRemeshesPerFrame: 4,
        MouseSensitivity: 0.0024f,
        InvertY: false,
        WalkSpeed: 4.7f,
        JumpHeight: 1.45f,
        Gravity: 24.0f,
        StepHeight: 1.05f,
        FlySpeed: 14f,
        SprintMultiplier: 1.2f,
        GroundAccel: 10.0f,
        GroundFriction: 5.2f,
        AirAccel: 12.0f,
        AirWishRatio: 0.35f,
        BhopMaxSpeed: 1.60f,
        BhopForwardGain: 0.10f,
        EditReach: 64f,
        DefaultEditGridDepth: 4,
        PlayerScript: "Core/Player.lua",
        WorldSeed: 183694,
        WorldHeight: 256,
        BiomeRegionSize: 256,
        OrganicBiomeBlending: true,
        BootScript: "init.lua",
        CaptureCursorOnStart: true,
        ShowDevHud: false,
        SourcePath: null);

    internal static IEnumerable<string> EnumerateConfigCandidates()
        => EnumerateConfigCandidates(AppContext.BaseDirectory, Environment.CurrentDirectory);

    public static IReadOnlyList<string> EnumerateConfigCandidates(string baseDir, string currentDir)
    {
        var seen = new HashSet<string>(OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal);
        var ordered = new List<string>();

        static void AddImmediate(string? dir, HashSet<string> visited, List<string> results)
        {
            if (string.IsNullOrWhiteSpace(dir))
                return;
            string full = Path.GetFullPath(dir);
            string direct = Path.Combine(full, "engine.toml");
            if (visited.Add(direct))
                results.Add(direct);
            string pkg = Path.Combine(full, "package", "engine.toml");
            if (visited.Add(pkg))
                results.Add(pkg);
        }

        static void AddAncestors(string? startDir, HashSet<string> visited, List<string> results)
        {
            if (string.IsNullOrWhiteSpace(startDir))
                return;

            var dir = new DirectoryInfo(Path.GetFullPath(startDir)).Parent;
            while (dir is not null)
            {
                AddImmediate(dir.FullName, visited, results);
                dir = dir.Parent;
            }
        }

        // Check immediate executable and CWD directories before walking upward ancestors
        // so an explicit CWD engine.toml is never shadowed by ancestor directories of the executable.
        AddImmediate(baseDir, seen, ordered);
        AddImmediate(currentDir, seen, ordered);
        AddAncestors(baseDir, seen, ordered);
        AddAncestors(currentDir, seen, ordered);
        return ordered;
    }

    private static EngineSettings Parse(object? model, string? sourcePath)
    {
        if (model is not TomlTable root)
            return Default with { SourcePath = sourcePath };

        var engine = GetSection(root, "engine");
        var runtime = GetSection(root, "runtime");
        var window = GetSection(root, "window");
        var graphics = GetSection(root, "graphics");
        var performance = GetSection(root, "performance");
        var controls = GetSection(root, "controls");
        var world = GetSection(root, "world");
        var storage = GetSection(root, "storage");
        var atmosphere = GetSection(root, "atmosphere");
        var audio = GetSection(root, "audio");
        var simulation = GetSection(root, "simulation");
        var diagnostics = GetSection(root, "diagnostics");
        var rendering = GetSection(root, "rendering");
        var renderingTerrain = GetSection(rendering, "terrain");
        var renderingFoliage = GetSection(rendering, "foliage");
        var renderingProps = GetSection(rendering, "props");
        var renderingShadows = GetSection(rendering, "shadows");
        var renderingLighting = GetSection(rendering, "lighting");
        var renderingLod = GetSection(rendering, "lod");
        var renderingFog = GetSection(rendering, "fog");
        var generation = GetSection(root, "generation");

        bool debug = ReadBool(root, engine, "debug", Default.Debug);
        string rawLogLevel = ReadString(root, engine, "log_level", "info");
        LogLevel logLevel = ParseLogLevel(rawLogLevel);
        string scenePreset = ReadString(root, engine, "scene_preset", Default.ScenePreset);

        int targetFps = ReadInt(root, runtime, "target_fps", Default.TargetFps, 0, 1000);
        int taskTargetFps = ReadInt(root, runtime, "task_target_fps", Default.TaskTargetFps, 1, 1000);
        int taskBackgroundWorkers = ReadInt(root, runtime, "task_background_workers", Default.TaskBackgroundWorkers, 0, 64);
        int logicTickHz = ReadInt(root, runtime, "logic_tick_hz", Default.LogicTickHz, 1, 240);
        int movementTickHz = ReadInt(root, runtime, "movement_tick_hz", Default.MovementTickHz, 20, 240);

        int windowWidth = ReadInt(root, window, "width", Default.WindowWidth, 320, 16384);
        int windowHeight = ReadInt(root, window, "height", Default.WindowHeight, 200, 16384);
        string windowTitle = ReadString(root, window, "title", Default.WindowTitle);
        bool windowFullscreen = ReadBool(root, window, "fullscreen", Default.WindowFullscreen);
        bool windowBorderless = ReadBool(root, window, "borderless", Default.WindowBorderless);
        bool windowVSync = ReadBool(root, window, "vsync", Default.WindowVSync);
        bool windowResizable = ReadBool(root, window, "resizable", Default.WindowResizable);
        bool windowHighDpi = ReadBool(root, window, "high_dpi", Default.WindowHighDpi);
        bool windowMsaa4x = ReadBool(root, window, "msaa4x", Default.WindowMsaa4x);

        // New [rendering]/[rendering.*] sections take precedence; legacy [graphics]/[world]/
        // [performance]/[atmosphere] keys remain accepted for migration.
        int renderDistance = ReadIntPrecedence(root, "render_distance", Default.RenderDistance, 2, 24,
            rendering, graphics, world);
        float fov = ReadFloatPrecedence(root, "fov", Default.FieldOfView, 40f, 110f, rendering, graphics);
        bool fogEnabled = ReadBoolAlias(renderingFog, "enabled", graphics, "fog_enabled", Default.FogEnabled);
        float fogStartRatio = ReadFloatAlias(renderingFog, "start_ratio", graphics, "fog_start_ratio",
            Default.FogStartRatio, 0.1f, 0.95f);
        float fogEndRatio = ReadFloatAlias(renderingFog, "end_ratio", graphics, "fog_end_ratio",
            Default.FogEndRatio, 0.2f, 1.5f);
        if (fogEndRatio <= fogStartRatio + 0.05f)
            fogEndRatio = Math.Clamp(fogStartRatio + 0.1f, 0.2f, 1.5f);
        bool smoothTerrainNormals = ReadBoolPrecedence(root, "smooth_terrain_normals",
            Default.SmoothTerrainNormals, renderingTerrain, graphics);
        bool terrainMacroVariation = ReadBoolPrecedence(root, "terrain_macro_variation",
            Default.TerrainMacroVariation, renderingTerrain, graphics);
        TextureFilter textureFilter = ParseTextureFilter(
            ReadStringPrecedence(root, "texture_filter", "anisotropic_4x", rendering, graphics));
        bool generateMipmaps = ReadBoolPrecedence(root, "mipmaps", Default.GenerateMipmaps, rendering, graphics);
        bool enableLightingShader = ReadBoolAlias(renderingLighting, "lighting_shader",
            graphics, "lighting_shader", Default.EnableLightingShader);
        bool showWater = ReadBoolPrecedence(root, "show_water", Default.ShowWater, rendering, graphics);
        bool foliageEnabled = ReadBoolAlias(renderingFoliage, "enabled", graphics, "foliage_enabled",
            Default.FoliageEnabled);
        int foliageDistance = ReadIntAlias(renderingFoliage, "distance", graphics, "foliage_distance",
            Default.FoliageDistance, 1, 12);
        float foliageDensity = ReadFloatAlias(renderingFoliage, "density", graphics, "foliage_density",
            Default.FoliageDensity, 0.1f, 2.5f);
        bool propsEnabled = ReadBoolAlias(renderingProps, "enabled", graphics, "props_enabled",
            Default.PropsEnabled);
        float propDistance = ReadFloatAlias(renderingProps, "distance", graphics, "prop_distance",
            Default.PropDistance, 24f, 320f);
        bool terrainLodEnabled = ReadBoolAlias(renderingLod, "enabled", graphics, "terrain_lod_enabled",
            Default.TerrainLodEnabled);
        int terrainLodStart = ReadInt(root, graphics, "terrain_lod_start", Default.TerrainLodStartChunks, 1, 24);
        int terrainLodStep = ReadInt(root, graphics, "terrain_lod_step", Default.TerrainLodStepChunks, 1, 12);
        int terrainLodMax = ReadInt(root, graphics, "terrain_lod_max_level", Default.TerrainLodMaxLevel, 0, 5);
        float terrainLodHysteresis = ReadFloat(root, graphics, "terrain_lod_hysteresis",
            Default.TerrainLodHysteresisChunks, 0f, 3f);
        float terrainTessellationScale =
            TryReadFloat(renderingTerrain, "base_tessellation_scale", out var baseTess)
                ? Math.Clamp(baseTess, 0.1f, 2.0f)
                : TryReadFloat(renderingTerrain, "tessellation_scale", out var terrainTess)
                    ? Math.Clamp(terrainTess, 0.1f, 2.0f)
                    : ReadFloatPrecedence(root, "terrain_tessellation_scale", Default.TerrainTessellationScale,
                        0.1f, 2.0f, graphics);
        int minimumRenderQuantization = ReadInt(root, renderingTerrain, "minimum_quantization_level",
            Default.MinimumRenderQuantizationLevel, OctreeQuantizer.MinSupportedLevel, OctreeQuantizer.MaxSupportedLevel);
        int playerResidencyRadius = ReadIntPrecedence(root, "player_residency_radius",
            Default.PlayerResidencyRadius, 2, 24, world, graphics);
        float lodHysteresisWorldUnits = ReadFloat(root, renderingLod, "hysteresis",
            Default.LodHysteresisWorldUnits, 0f, 256f);
        IReadOnlyList<LodBand> lodBands = ParseLodBands(renderingLod, DefaultLodBands);
        PerformancePreset performancePreset = ParsePerformancePreset(
            ReadString(root, performance, "preset", "medium"));
        float configuredQualityMultiplier = ReadFloat(root, performance, "quality_multiplier", 1.0f, 0.25f, 4.0f);
        bool adaptiveQuality = ReadBool(root, performance, "adaptive", false);
        bool frustumCulling = ReadBoolPrecedence(root, "frustum_culling", Default.FrustumCulling,
            rendering, performance);

        bool fluidSimulation = ReadBool(root, performance, "fluid_simulation", Default.FluidSimulation);
        int chunkLoadsPerTick = ReadInt(root, performance, "chunk_loads_per_tick", Default.ChunkLoadsPerTick, 1, 32);
        int chunkUnloadsPerTick = ReadInt(root, performance, "chunk_unloads_per_tick", Default.ChunkUnloadsPerTick, 1, 32);
        int chunkGpuUploadsPerTick = ReadInt(root, performance, "chunk_gpu_uploads_per_tick", Default.ChunkGpuUploadsPerTick, 1, 32);
        int chunkGpuUnloadsPerTick = ReadInt(root, performance, "chunk_gpu_unloads_per_tick", Default.ChunkGpuUnloadsPerTick, 1, 64);
        int chunkBgSchedulesPerTick = ReadInt(root, performance, "chunk_background_schedules_per_tick", Default.ChunkBackgroundSchedulesPerTick, 1, 64);
        int unloadHysteresis = ReadIntPrecedence(root, "unload_hysteresis_chunks",
            Default.UnloadHysteresisChunks, 0, 6, world, performance);
        int maxDirtyRemeshes = ReadInt(root, performance, "max_dirty_remeshes_per_frame", Default.MaxDirtyRemeshesPerFrame, 1, 16);
        int terrainCacheCpuMb = ReadInt(root, performance, "terrain_cache_cpu_mb", Default.TerrainCacheCpuMegabytes, 16, 4096);
        int terrainCacheGpuMb = ReadInt(root, performance, "terrain_cache_gpu_mb", Default.TerrainCacheGpuMegabytes, 16, 4096);
        int terrainPersistentCacheMb = ReadInt(root, performance, "terrain_persistent_cache_mb", Default.TerrainPersistentCacheMegabytes, 0, 4096);
        int terrainQuantizedCacheMb = ReadInt(root, performance, "terrain_quantized_cache_mb", Default.TerrainQuantizedCacheMegabytes, 8, 2048);
        int terrainMaxRepresentations = ReadInt(root, performance, "terrain_max_representations_per_chunk", Default.TerrainMaxRepresentationsPerChunk, 1, 16);
        int foliageBuildsPerTick = ReadInt(root, performance, "foliage_builds_per_tick", Default.FoliageBuildsPerTick, 0, 16);
        int terrainDemandRefreshTicks = ReadInt(root, performance, "terrain_demand_refresh_ticks", Default.TerrainDemandRefreshTicks, 1, 600);
        int terrainGenerationConcurrency = ReadInt(root, performance, "terrain_generation_concurrency",
            Default.TerrainGenerationConcurrency, 0, 64);
        int terrainMeshWorkers = ReadInt(root, performance, "terrain_mesh_workers",
            Default.TerrainMeshWorkers, 0, 64);
        float chunkGpuUploadBudgetMs = ReadFloat(root, performance, "chunk_gpu_upload_budget_ms",
            Default.ChunkGpuUploadBudgetMs, 0.25f, 16f);

        float mouseSensitivity = ReadFloat(root, controls, "mouse_sensitivity", Default.MouseSensitivity, 0.0004f, 0.02f);
        bool invertY = ReadBool(root, controls, "invert_y", Default.InvertY);
        float walkSpeed = ReadFloat(root, controls, "walk_speed", Default.WalkSpeed, 1f, 30f);
        float jumpHeight = ReadFloat(root, controls, "jump_height", Default.JumpHeight, 0.3f, 8f);
        float gravity = ReadFloat(root, controls, "gravity", Default.Gravity, 4f, 60f);
        float stepHeight = ReadFloat(root, controls, "step_height", Default.StepHeight, 0.1f, 1.5f);
        float flySpeed = ReadFloat(root, controls, "fly_speed", Default.FlySpeed, 2f, 100f);
        float sprintMultiplier = ReadFloat(root, controls, "sprint_multiplier", Default.SprintMultiplier, 1f, 10f);
        float groundAccel = ReadFloat(root, controls, "ground_accel", Default.GroundAccel, 1f, 40f);
        float groundFriction = ReadFloat(root, controls, "ground_friction", Default.GroundFriction, 0f, 30f);
        float airAccel = ReadFloat(root, controls, "air_accel", Default.AirAccel, 0f, 40f);
        float airWishRatio = ReadFloat(root, controls, "air_wish_ratio", Default.AirWishRatio, 0.05f, 1f);
        float bhopMaxSpeed = ReadFloat(root, controls, "bhop_max_speed", Default.BhopMaxSpeed, 1f, 4f);
        float bhopForwardGain = ReadFloat(root, controls, "bhop_forward_gain", Default.BhopForwardGain, 0f, 0.2f);
        float editReach = ReadFloat(root, controls, "edit_reach", Default.EditReach, 8f, 256f);
        int defaultEditGridDepth = ReadInt(root, controls, "default_edit_grid_depth", Default.DefaultEditGridDepth, 2, 7);
        string playerScript = ReadString(root, controls, "player_script", Default.PlayerScript);
        bool allowClientFlight = ReadBool(root, controls, "allow_client_flight", Default.AllowClientFlight);

        int worldSeed = ReadInt(root, world, "seed", Default.WorldSeed, int.MinValue, int.MaxValue);
        int rawWorldHeight = ReadInt(root, world, "world_height", Default.WorldHeight, 128, 512);
        int worldHeight = ((rawWorldHeight + 15) / 16) * 16; // Snap cleanly to 16-block chunk multiples (min 128)
        int biomeRegionSize = ReadIntPrecedence(root, "biome_region_size", Default.BiomeRegionSize,
            64, 1024, generation, world);
        bool organicBiomeBlending = ReadBoolPrecedence(root, "organic_biome_blending",
            Default.OrganicBiomeBlending, generation, world);
        float terrainQuantizationLevel = ReadFloatPrecedence(root, "terrain_quantization_level",
            Default.TerrainQuantizationLevel, 0f, 16f, generation, world);
        bool geometryCleanup = ReadBoolPrecedence(root, "geometry_cleanup",
            Default.GeometryCleanup, generation, world);
        float geometryCleanupStrength = ReadFloatPrecedence(root, "geometry_cleanup_strength",
            Default.GeometryCleanupStrength, 0f, 4f, generation, world);
        string bootScript = ReadString(root, engine, "boot_script", Default.BootScript);

        bool captureCursorOnStart = ReadBool(root, diagnostics, "capture_cursor_on_start", Default.CaptureCursorOnStart);
        bool showDevHud = ReadBool(root, diagnostics, "show_dev_hud", Default.ShowDevHud);

        string dataDir = ReadString(root, storage, "data_dir", Default.DataDir);
        string worldId = ReadString(root, storage, "world_id", Default.WorldId);
        string initialDataPrefix = ReadString(root, storage, "initial_data_prefix", Default.InitialDataPrefix);
        bool saveOnExit = ReadBool(root, storage, "save_on_exit", Default.SaveOnExit);
        int autosaveIntervalSeconds = ReadInt(root, storage, "autosave_interval_seconds", Default.AutosaveIntervalSeconds, 0, 86400);

        float timeOfDay = ReadFloat(root, atmosphere, "time_of_day", Default.TimeOfDay, 0f, 24f);
        float timeScale = ReadFloat(root, atmosphere, "time_scale", Default.TimeScale, 0f, 4f);
        float fogDensity = ReadFloat(root, atmosphere, "fog_density", Default.FogDensity, 0f, 0.08f);
        float fogHeightFalloff = ReadFloat(root, atmosphere, "fog_height_falloff", Default.FogHeightFalloff, 0f, 0.25f);
        float fogBaseHeight = ReadFloat(root, atmosphere, "fog_base_height", Default.FogBaseHeight, -256f, 512f);
        bool shadowsEnabled = ReadBoolAlias(renderingShadows, "enabled", atmosphere, "shadows_enabled",
            Default.ShadowsEnabled);
        int shadowMapSize = ReadIntAlias(renderingShadows, "map_size", atmosphere, "shadow_map_size",
            Default.ShadowMapSize, 512, 4096);
        float shadowDistance = ReadFloatAlias(renderingShadows, "distance", atmosphere, "shadow_distance",
            Default.ShadowDistance, 24f, 320f);
        float shadowStrength = ReadFloatAlias(renderingShadows, "strength", atmosphere, "shadow_strength",
            Default.ShadowStrength, 0f, 1f);
        int terrainShadowTaps = ReadIntAlias(renderingShadows, "terrain_taps", atmosphere, "terrain_shadow_taps",
            Default.TerrainShadowTaps, 4, 9);
        int maxPointLights = ReadIntPrecedence(root, "max_point_lights", Default.MaxPointLights, 0, 16,
            renderingLighting, atmosphere);
        float pointLightDistance = ReadFloatPrecedence(root, "point_light_distance", Default.PointLightDistance,
            8f, 320f, renderingLighting, atmosphere);

        bool audioEnabled = ReadBool(root, audio, "enabled", Default.AudioEnabled);
        float masterVolume = ReadFloat(root, audio, "master_volume", Default.MasterVolume, 0f, 1f);
        float sfxVolume = ReadFloat(root, audio, "sfx_volume", Default.SfxVolume, 0f, 1f);
        float musicVolume = ReadFloat(root, audio, "music_volume", Default.MusicVolume, 0f, 1f);
        float ambientVolume = ReadFloat(root, audio, "ambient_volume", Default.AmbientVolume, 0f, 1f);
        float uiVolume = ReadFloat(root, audio, "ui_volume", Default.UiVolume, 0f, 1f);

        bool simulationEnabled = TryReadBool(simulation, "enabled", out var simEnabledVal)
            ? simEnabledVal
            : fluidSimulation;
        float simulationRadius = ReadFloat(root, simulation, "radius", Default.SimulationRadius, 16f, 256f);
        int simulationMaxUpdatesPerTick = ReadInt(root, simulation, "max_updates_per_tick", Default.SimulationMaxUpdatesPerTick, 1, 512);
        float simulationBudgetMs = ReadFloat(root, simulation, "budget_ms", Default.SimulationBudgetMs, 0.25f, 16f);
        double offlineCatchupMaxSeconds = ReadOfflineCatchupSeconds(root, simulation, "offline_catchup_max_seconds", Default.OfflineCatchupMaxSeconds);

        var keybindingsSection = GetSection(root, "keybindings");
        var keyBindings = new Dictionary<string, string>(DefaultKeyBindings, StringComparer.OrdinalIgnoreCase);
        if (keybindingsSection is not null)
        {
            foreach (var kv in keybindingsSection)
            {
                if (string.IsNullOrWhiteSpace(kv.Key))
                    continue;
                string? val = kv.Value?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(val))
                    keyBindings[kv.Key.Trim()] = val;
            }
        }

        var brushesSection = GetSection(root, "brushes");
        var brushesList = new List<string>();
        var brushAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (brushesSection is not null)
        {
            if (brushesSection.TryGetValue("palette", out var rawPalette) && rawPalette is TomlArray paletteArr)
            {
                for (int i = 0; i < paletteArr.Count; i++)
                {
                    var s = paletteArr[i]?.ToString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(s))
                        brushesList.Add(s);
                }
            }

            // Also support numbered entries (1 = "dirt+grass") and named aliases (mossy = "cobble+grass")
            var numbered = new SortedDictionary<int, string>();
            foreach (var kv in brushesSection)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || string.Equals(kv.Key, "palette", StringComparison.OrdinalIgnoreCase))
                    continue;
                string? val = kv.Value?.ToString()?.Trim();
                if (string.IsNullOrWhiteSpace(val))
                    continue;

                if (int.TryParse(kv.Key.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int slotNum) && slotNum > 0)
                {
                    numbered[slotNum] = val;
                }
                else
                {
                    brushAliases[kv.Key.Trim()] = val;
                    if (brushesList.Count == 0 && !brushesSection.ContainsKey("palette"))
                        brushesList.Add(kv.Key.Trim());
                }
            }

            foreach (var kv in numbered)
                brushesList.Add(kv.Value);
        }

        return new EngineSettings(
            Debug: debug,
            LogLevel: logLevel,
            ScenePreset: scenePreset,
            TargetFps: targetFps,
            TaskTargetFps: taskTargetFps,
            TaskBackgroundWorkers: taskBackgroundWorkers,
            WindowWidth: windowWidth,
            WindowHeight: windowHeight,
            WindowTitle: string.IsNullOrWhiteSpace(windowTitle) ? Default.WindowTitle : windowTitle,
            WindowFullscreen: windowFullscreen,
            WindowBorderless: windowBorderless,
            WindowVSync: windowVSync,
            WindowResizable: windowResizable,
            WindowHighDpi: windowHighDpi,
            WindowMsaa4x: windowMsaa4x,
            RenderDistance: renderDistance,
            FieldOfView: fov,
            FogEnabled: fogEnabled,
            FogStartRatio: fogStartRatio,
            FogEndRatio: fogEndRatio,
            SmoothTerrainNormals: smoothTerrainNormals,
            TextureFilter: textureFilter,
            GenerateMipmaps: generateMipmaps,
            EnableLightingShader: enableLightingShader,
            ShowWater: showWater,
            FoliageEnabled: foliageEnabled,
            FoliageDistance: foliageDistance,
            FoliageDensity: foliageDensity,
            PropsEnabled: propsEnabled,
            PropDistance: propDistance,
            TerrainLodEnabled: terrainLodEnabled,
            TerrainLodStartChunks: terrainLodStart,
            TerrainLodStepChunks: terrainLodStep,
            TerrainLodMaxLevel: terrainLodMax,
            TerrainLodHysteresisChunks: terrainLodHysteresis,
            TerrainTessellationScale: terrainTessellationScale,
            PlayerResidencyRadius: playerResidencyRadius,
            FrustumCulling: frustumCulling,
            FluidSimulation: fluidSimulation,
            ChunkLoadsPerTick: chunkLoadsPerTick,
            ChunkUnloadsPerTick: chunkUnloadsPerTick,
            ChunkGpuUploadsPerTick: chunkGpuUploadsPerTick,
            ChunkGpuUnloadsPerTick: chunkGpuUnloadsPerTick,
            ChunkBackgroundSchedulesPerTick: chunkBgSchedulesPerTick,
            UnloadHysteresisChunks: unloadHysteresis,
            MaxDirtyRemeshesPerFrame: maxDirtyRemeshes,
            TerrainCacheCpuMegabytes: terrainCacheCpuMb,
            TerrainCacheGpuMegabytes: terrainCacheGpuMb,
            TerrainPersistentCacheMegabytes: terrainPersistentCacheMb,
            TerrainQuantizedCacheMegabytes: terrainQuantizedCacheMb,
            TerrainMaxRepresentationsPerChunk: terrainMaxRepresentations,
            FoliageBuildsPerTick: foliageBuildsPerTick,
            TerrainDemandRefreshTicks: terrainDemandRefreshTicks,
            MouseSensitivity: mouseSensitivity,
            InvertY: invertY,
            WalkSpeed: walkSpeed,
            JumpHeight: jumpHeight,
            Gravity: gravity,
            StepHeight: stepHeight,
            FlySpeed: flySpeed,
            SprintMultiplier: sprintMultiplier,
            GroundAccel: groundAccel,
            GroundFriction: groundFriction,
            AirAccel: airAccel,
            AirWishRatio: airWishRatio,
            BhopMaxSpeed: bhopMaxSpeed,
            BhopForwardGain: bhopForwardGain,
            EditReach: editReach,
            DefaultEditGridDepth: defaultEditGridDepth,
            PlayerScript: string.IsNullOrWhiteSpace(playerScript) ? Default.PlayerScript : playerScript.Trim(),
            AllowClientFlight: allowClientFlight,
            WorldSeed: worldSeed,
            WorldHeight: worldHeight,
            BiomeRegionSize: biomeRegionSize,
            OrganicBiomeBlending: organicBiomeBlending,
            BootScript: string.IsNullOrWhiteSpace(bootScript) ? Default.BootScript : bootScript.Trim(),
            CaptureCursorOnStart: captureCursorOnStart,
            ShowDevHud: showDevHud,
            SourcePath: sourcePath,
            KeyBindings: keyBindings,
            Brushes: brushesList.Count > 0 ? brushesList : null,
            BrushAliases: brushAliases.Count > 0 ? brushAliases : null,
            LogicTickHz: logicTickHz,
            MovementTickHz: movementTickHz,
            DataDir: string.IsNullOrWhiteSpace(dataDir) ? Default.DataDir : dataDir.Trim(),
            WorldId: string.IsNullOrWhiteSpace(worldId) ? Default.WorldId : worldId.Trim(),
            InitialDataPrefix: string.IsNullOrWhiteSpace(initialDataPrefix) ? Default.InitialDataPrefix : initialDataPrefix.Trim(),
            SaveOnExit: saveOnExit,
            AutosaveIntervalSeconds: autosaveIntervalSeconds,
            TimeOfDay: timeOfDay,
            TimeScale: timeScale,
            FogDensity: fogDensity,
            FogHeightFalloff: fogHeightFalloff,
            FogBaseHeight: fogBaseHeight,
            ShadowsEnabled: shadowsEnabled,
            ShadowMapSize: shadowMapSize,
            ShadowDistance: shadowDistance,
            ShadowStrength: shadowStrength,
            MaxPointLights: maxPointLights,
            PointLightDistance: pointLightDistance,
            AudioEnabled: audioEnabled,
            MasterVolume: masterVolume,
            SfxVolume: sfxVolume,
            MusicVolume: musicVolume,
            AmbientVolume: ambientVolume,
            UiVolume: uiVolume,
            TerrainShadowTaps: terrainShadowTaps == 9 ? 9 : 4,
            TerrainMacroVariation: terrainMacroVariation,
            SimulationEnabled: simulationEnabled,
            SimulationRadius: simulationRadius,
            SimulationMaxUpdatesPerTick: simulationMaxUpdatesPerTick,
            SimulationBudgetMs: simulationBudgetMs,
            OfflineCatchupMaxSeconds: offlineCatchupMaxSeconds,
            TerrainQuantizationLevel: terrainQuantizationLevel,
            GeometryCleanup: geometryCleanup,
            GeometryCleanupStrength: geometryCleanupStrength,
            PerformancePreset: performancePreset,
            ConfiguredQualityMultiplier: configuredQualityMultiplier,
            AdaptiveQualityEnabled: adaptiveQuality,
            MinimumRenderQuantizationLevel: minimumRenderQuantization,
            LodBands: lodBands,
            LodHysteresisWorldUnits: lodHysteresisWorldUnits,
            TerrainGenerationConcurrency: terrainGenerationConcurrency,
            TerrainMeshWorkers: terrainMeshWorkers,
            ChunkGpuUploadBudgetMs: chunkGpuUploadBudgetMs);
    }

    private static TomlTable? GetSection(TomlTable? root, string key)
    {
        if (root is not null && root.TryGetValue(key, out var raw) && raw is TomlTable table)
            return table;
        return null;
    }

    private static bool ReadBool(TomlTable root, TomlTable? section, string key, bool fallback)
        => TryReadBool(section, key, out var v)
            ? v
            : (TryReadBool(root, key, out var rootValue) ? rootValue : fallback);

    private static int ReadInt(TomlTable root, TomlTable? section, string key, int fallback, int min, int max)
    {
        int raw = TryReadInt(section, key, out var v)
            ? v
            : (TryReadInt(root, key, out var rootValue) ? rootValue : fallback);
        return Math.Clamp(raw, min, max);
    }

    private static float ReadFloat(TomlTable root, TomlTable? section, string key, float fallback, float min, float max)
    {
        float raw = TryReadFloat(section, key, out var v)
            ? v
            : (TryReadFloat(root, key, out var rootValue) ? rootValue : fallback);
        return Math.Clamp(raw, min, max);
    }

    private static double ReadOfflineCatchupSeconds(TomlTable root, TomlTable? section, string key, double fallback)
    {
        double raw = TryReadDouble(section, key, out var v)
            ? v
            : (TryReadDouble(root, key, out var rootValue) ? rootValue : fallback);
        if (!double.IsFinite(raw))
            return fallback;
        if (raw < 0.0)
            return -1.0;
        return Math.Min(raw, 365.0 * 86400.0);
    }

    private static string ReadString(TomlTable root, TomlTable? section, string key, string fallback)
        => TryReadString(section, key, out var v)
            ? v
            : (TryReadString(root, key, out var rootValue) ? rootValue : fallback);

    private static bool ReadBoolPrecedence(TomlTable root, string key, bool fallback, params TomlTable?[] sections)
    {
        foreach (var section in sections)
        {
            if (TryReadBool(section, key, out var value))
                return value;
        }
        return TryReadBool(root, key, out var rootValue) ? rootValue : fallback;
    }

    private static int ReadIntPrecedence(TomlTable root, string key, int fallback, int min, int max,
        params TomlTable?[] sections)
    {
        foreach (var section in sections)
        {
            if (TryReadInt(section, key, out var value))
                return Math.Clamp(value, min, max);
        }
        return TryReadInt(root, key, out var rootValue) ? Math.Clamp(rootValue, min, max) : fallback;
    }

    private static float ReadFloatPrecedence(TomlTable root, string key, float fallback, float min, float max,
        params TomlTable?[] sections)
    {
        foreach (var section in sections)
        {
            if (TryReadFloat(section, key, out var value))
                return Math.Clamp(value, min, max);
        }
        return TryReadFloat(root, key, out var rootValue) ? Math.Clamp(rootValue, min, max) : fallback;
    }

    private static string ReadStringPrecedence(TomlTable root, string key, string fallback,
        params TomlTable?[] sections)
    {
        foreach (var section in sections)
        {
            if (TryReadString(section, key, out var value))
                return value;
        }
        return TryReadString(root, key, out var rootValue) ? rootValue : fallback;
    }

    private static bool ReadBoolAlias(TomlTable? primary, string primaryKey, TomlTable? legacy, string legacyKey,
        bool fallback)
    {
        if (TryReadBool(primary, primaryKey, out var value))
            return value;
        return TryReadBool(legacy, legacyKey, out var legacyValue) ? legacyValue : fallback;
    }

    private static int ReadIntAlias(TomlTable? primary, string primaryKey, TomlTable? legacy, string legacyKey,
        int fallback, int min, int max)
    {
        if (TryReadInt(primary, primaryKey, out var value))
            return Math.Clamp(value, min, max);
        return TryReadInt(legacy, legacyKey, out var legacyValue) ? Math.Clamp(legacyValue, min, max) : fallback;
    }

    private static float ReadFloatAlias(TomlTable? primary, string primaryKey, TomlTable? legacy, string legacyKey,
        float fallback, float min, float max)
    {
        if (TryReadFloat(primary, primaryKey, out var value))
            return Math.Clamp(value, min, max);
        return TryReadFloat(legacy, legacyKey, out var legacyValue) ? Math.Clamp(legacyValue, min, max) : fallback;
    }

    private static PerformancePreset ParsePerformancePreset(string value) => value.Trim().ToLowerInvariant() switch
    {
        "low" => PerformancePreset.Low,
        "high" => PerformancePreset.High,
        "custom" => PerformancePreset.Custom,
        _ => PerformancePreset.Medium,
    };

    /// <summary>
    /// Parses [[rendering.lod.levels]]. Bands are sorted by distance, the first is pinned to 0,
    /// distances are made strictly increasing, and values are clamped. Empty/invalid input falls
    /// back to <paramref name="fallback"/>.
    /// </summary>
    internal static IReadOnlyList<LodBand> ParseLodBands(TomlTable? lodSection, IReadOnlyList<LodBand> fallback)
    {
        if (lodSection is null || !lodSection.TryGetValue("levels", out var raw))
            return fallback;

        IEnumerable<TomlTable> tableEntries = raw switch
        {
            TomlTableArray tableArray => tableArray,
            TomlArray array => array.OfType<TomlTable>(),
            _ => Enumerable.Empty<TomlTable>(),
        };

        var bands = new List<LodBand>();
        foreach (var table in tableEntries)
        {
            float distance = TryReadFloat(table, "distance", out var rawDistance) ? MathF.Max(0f, rawDistance) : 0f;
            int quantization = TryReadInt(table, "quantization", out var rawQuantization)
                ? Math.Clamp(rawQuantization, OctreeQuantizer.MinSupportedLevel, OctreeQuantizer.MaxSupportedLevel)
                : OctreeQuantizer.MinSupportedLevel;
            float tessellation = TryReadFloat(table, "tessellation_scale", out var rawTessellation)
                ? Math.Clamp(rawTessellation, 0.1f, 2.0f)
                : 1.0f;
            bands.Add(new LodBand(distance, quantization, tessellation));
        }

        if (bands.Count == 0)
            return fallback;
        if (bands.Count > 32)
            bands.RemoveRange(32, bands.Count - 32);

        bands.Sort(static (a, b) => a.Distance.CompareTo(b.Distance));
        float next = 0f;
        for (int i = 0; i < bands.Count; i++)
        {
            float distance = i == 0 ? 0f : MathF.Max(bands[i].Distance, next);
            bands[i] = bands[i] with { Distance = distance };
            next = distance + 1f;
        }
        return bands;
    }

    private static bool TryReadBool(TomlTable? table, string key, out bool value)
    {
        value = false;
        if (table is null || !table.TryGetValue(key, out var raw) || raw is null)
            return false;

        if (raw is bool b)
        {
            value = b;
            return true;
        }

        if (raw is string s)
        {
            if (bool.TryParse(s, out var parsedBool))
            {
                value = parsedBool;
                return true;
            }

            if (int.TryParse(s, out var parsedInt))
            {
                value = parsedInt != 0;
                return true;
            }
        }

        if (raw is int i) { value = i != 0; return true; }
        if (raw is long l) { value = l != 0L; return true; }

        return false;
    }

    private static bool TryReadInt(TomlTable? table, string key, out int value)
    {
        value = 0;
        if (table is null || !table.TryGetValue(key, out var raw) || raw is null)
            return false;

        switch (raw)
        {
            case int i: value = i; return true;
            case long l when l >= int.MinValue && l <= int.MaxValue: value = (int)l; return true;
            case double d when d >= int.MinValue && d <= int.MaxValue: value = (int)Math.Round(d); return true;
            case string s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed): value = parsed; return true;
            default: return false;
        }
    }

    private static bool TryReadFloat(TomlTable? table, string key, out float value)
    {
        value = 0f;
        if (table is null || !table.TryGetValue(key, out var raw) || raw is null)
            return false;

        switch (raw)
        {
            case float f when float.IsFinite(f): value = f; return true;
            case double d when double.IsFinite(d): value = (float)d; return true;
            case int i: value = i; return true;
            case long l: value = l; return true;
            case string s when float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && float.IsFinite(parsed):
                value = parsed;
                return true;
            default:
                return false;
        }
    }

    private static bool TryReadDouble(TomlTable? table, string key, out double value)
    {
        value = 0.0;
        if (table is null || !table.TryGetValue(key, out var raw) || raw is null)
            return false;

        switch (raw)
        {
            case double d when double.IsFinite(d): value = d; return true;
            case float f when float.IsFinite(f): value = f; return true;
            case int i: value = i; return true;
            case long l: value = l; return true;
            case string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed):
                value = parsed;
                return true;
            default:
                return false;
        }
    }

    private static bool TryReadString(TomlTable? table, string key, out string value)
    {
        value = string.Empty;
        if (table is null || !table.TryGetValue(key, out var raw) || raw is null)
            return false;

        if (raw is string s)
        {
            value = s;
            return true;
        }

        value = raw.ToString() ?? string.Empty;
        return value.Length > 0;
    }

    private static LogLevel ParseLogLevel(string value)
        => Logger.TryParseLogLevel(value, out var parsed) ? parsed : LogLevel.Info;

    private static TextureFilter ParseTextureFilter(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return TextureFilter.Anisotropic4X;

        return value.Trim().ToLowerInvariant() switch
        {
            "point" or "nearest" => TextureFilter.Point,
            "bilinear" or "linear" => TextureFilter.Bilinear,
            "trilinear" => TextureFilter.Trilinear,
            "anisotropic_4x" or "aniso4x" or "4x" => TextureFilter.Anisotropic4X,
            "anisotropic_8x" or "aniso8x" or "8x" => TextureFilter.Anisotropic8X,
            "anisotropic_16x" or "aniso16x" or "16x" => TextureFilter.Anisotropic16X,
            _ => TextureFilter.Anisotropic4X,
        };
    }
}
