using System.Globalization;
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
    float ShadowStrength = 0.65f,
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
    double OfflineCatchupMaxSeconds = 86400.0)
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
            ["toggle_console"] = "Grave",
            ["interact"] = "E",
            ["wire_toggle"] = "H",
            ["wire_select"] = "X",
            ["wire_connect"] = "Z",
            ["toggle_inventory"] = "I",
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
            ["toggle_edit"] = "B",
            ["toggle_hud"] = "F1",
            ["toggle_wireframe"] = "F2",
            ["toggle_depth_view"] = "F3",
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
            MergeTomlTables(baseModel, overlayModel);
        }

        return Parse(baseModel, sourcePath);
    }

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
        RenderDistance: 10,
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
        ChunkGpuUploadsPerTick: 8,
        ChunkGpuUnloadsPerTick: 12,
        ChunkBackgroundSchedulesPerTick: 16,
        UnloadHysteresisChunks: 2,
        MaxDirtyRemeshesPerFrame: 4,
        MouseSensitivity: 0.0024f,
        InvertY: false,
        WalkSpeed: 6.5f,
        JumpHeight: 1.45f,
        Gravity: 24.0f,
        StepHeight: 1.05f,
        FlySpeed: 14f,
        SprintMultiplier: 3f,
        EditReach: 64f,
        DefaultEditGridDepth: 4,
        PlayerScript: "Core/Player.lua",
        WorldSeed: 1337,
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

        bool debug = ReadBool(root, engine, "debug", Default.Debug);
        string rawLogLevel = ReadString(root, engine, "log_level", "info");
        LogLevel logLevel = ParseLogLevel(rawLogLevel);
        string scenePreset = ReadString(root, engine, "scene_preset", Default.ScenePreset);

        int targetFps = ReadInt(root, runtime, "target_fps", Default.TargetFps, 0, 1000);
        int taskTargetFps = ReadInt(root, runtime, "task_target_fps", Default.TaskTargetFps, 1, 1000);
        int taskBackgroundWorkers = ReadInt(root, runtime, "task_background_workers", Default.TaskBackgroundWorkers, 0, 64);
        int logicTickHz = ReadInt(root, runtime, "logic_tick_hz", Default.LogicTickHz, 1, 240);

        int windowWidth = ReadInt(root, window, "width", Default.WindowWidth, 320, 16384);
        int windowHeight = ReadInt(root, window, "height", Default.WindowHeight, 200, 16384);
        string windowTitle = ReadString(root, window, "title", Default.WindowTitle);
        bool windowFullscreen = ReadBool(root, window, "fullscreen", Default.WindowFullscreen);
        bool windowBorderless = ReadBool(root, window, "borderless", Default.WindowBorderless);
        bool windowVSync = ReadBool(root, window, "vsync", Default.WindowVSync);
        bool windowResizable = ReadBool(root, window, "resizable", Default.WindowResizable);
        bool windowHighDpi = ReadBool(root, window, "high_dpi", Default.WindowHighDpi);
        bool windowMsaa4x = ReadBool(root, window, "msaa4x", Default.WindowMsaa4x);

        // Allow render_distance in [graphics] or [world] for ergonomics
        int renderDistance = TryReadInt(graphics, "render_distance", out int gd)
            ? Math.Clamp(gd, 2, 24)
            : ReadInt(root, world, "render_distance", Default.RenderDistance, 2, 24);

        float fov = ReadFloat(root, graphics, "fov", Default.FieldOfView, 40f, 110f);
        bool fogEnabled = ReadBool(root, graphics, "fog_enabled", Default.FogEnabled);
        float fogStartRatio = ReadFloat(root, graphics, "fog_start_ratio", Default.FogStartRatio, 0.1f, 0.95f);
        float fogEndRatio = ReadFloat(root, graphics, "fog_end_ratio", Default.FogEndRatio, 0.2f, 1.5f);
        if (fogEndRatio <= fogStartRatio + 0.05f)
            fogEndRatio = Math.Clamp(fogStartRatio + 0.1f, 0.2f, 1.5f);
        bool smoothTerrainNormals = ReadBool(root, graphics, "smooth_terrain_normals", Default.SmoothTerrainNormals);
        TextureFilter textureFilter = ParseTextureFilter(ReadString(root, graphics, "texture_filter", "anisotropic_4x"));
        bool generateMipmaps = ReadBool(root, graphics, "mipmaps", Default.GenerateMipmaps);
        bool enableLightingShader = ReadBool(root, graphics, "lighting_shader", Default.EnableLightingShader);
        bool showWater = ReadBool(root, graphics, "show_water", Default.ShowWater);
        bool foliageEnabled = ReadBool(root, graphics, "foliage_enabled", Default.FoliageEnabled);
        int foliageDistance = ReadInt(root, graphics, "foliage_distance", Default.FoliageDistance, 1, 12);
        float foliageDensity = ReadFloat(root, graphics, "foliage_density", Default.FoliageDensity, 0.1f, 2.5f);
        bool propsEnabled = ReadBool(root, graphics, "props_enabled", Default.PropsEnabled);
        float propDistance = ReadFloat(root, graphics, "prop_distance", Default.PropDistance, 24f, 320f);

        bool frustumCulling = ReadBool(root, performance, "frustum_culling", Default.FrustumCulling);
        bool fluidSimulation = ReadBool(root, performance, "fluid_simulation", Default.FluidSimulation);
        int chunkLoadsPerTick = ReadInt(root, performance, "chunk_loads_per_tick", Default.ChunkLoadsPerTick, 1, 32);
        int chunkUnloadsPerTick = ReadInt(root, performance, "chunk_unloads_per_tick", Default.ChunkUnloadsPerTick, 1, 32);
        int chunkGpuUploadsPerTick = ReadInt(root, performance, "chunk_gpu_uploads_per_tick", Default.ChunkGpuUploadsPerTick, 1, 32);
        int chunkGpuUnloadsPerTick = ReadInt(root, performance, "chunk_gpu_unloads_per_tick", Default.ChunkGpuUnloadsPerTick, 1, 64);
        int chunkBgSchedulesPerTick = ReadInt(root, performance, "chunk_background_schedules_per_tick", Default.ChunkBackgroundSchedulesPerTick, 1, 64);
        int unloadHysteresis = ReadInt(root, performance, "unload_hysteresis_chunks", Default.UnloadHysteresisChunks, 0, 6);
        int maxDirtyRemeshes = ReadInt(root, performance, "max_dirty_remeshes_per_frame", Default.MaxDirtyRemeshesPerFrame, 1, 16);

        float mouseSensitivity = ReadFloat(root, controls, "mouse_sensitivity", Default.MouseSensitivity, 0.0004f, 0.02f);
        bool invertY = ReadBool(root, controls, "invert_y", Default.InvertY);
        float walkSpeed = ReadFloat(root, controls, "walk_speed", Default.WalkSpeed, 1f, 30f);
        float jumpHeight = ReadFloat(root, controls, "jump_height", Default.JumpHeight, 0.3f, 8f);
        float gravity = ReadFloat(root, controls, "gravity", Default.Gravity, 4f, 60f);
        float stepHeight = ReadFloat(root, controls, "step_height", Default.StepHeight, 0.1f, 1.5f);
        float flySpeed = ReadFloat(root, controls, "fly_speed", Default.FlySpeed, 2f, 100f);
        float sprintMultiplier = ReadFloat(root, controls, "sprint_multiplier", Default.SprintMultiplier, 1f, 10f);
        float editReach = ReadFloat(root, controls, "edit_reach", Default.EditReach, 8f, 256f);
        int defaultEditGridDepth = ReadInt(root, controls, "default_edit_grid_depth", Default.DefaultEditGridDepth, 2, 7);
        string playerScript = ReadString(root, controls, "player_script", Default.PlayerScript);

        int worldSeed = ReadInt(root, world, "seed", Default.WorldSeed, int.MinValue, int.MaxValue);
        int rawWorldHeight = ReadInt(root, world, "world_height", Default.WorldHeight, 128, 512);
        int worldHeight = ((rawWorldHeight + 15) / 16) * 16; // Snap cleanly to 16-block chunk multiples (min 128)
        int biomeRegionSize = ReadInt(root, world, "biome_region_size", Default.BiomeRegionSize, 64, 1024);
        bool organicBiomeBlending = ReadBool(root, world, "organic_biome_blending", Default.OrganicBiomeBlending);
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
        bool shadowsEnabled = ReadBool(root, atmosphere, "shadows_enabled", Default.ShadowsEnabled);
        int shadowMapSize = ReadInt(root, atmosphere, "shadow_map_size", Default.ShadowMapSize, 512, 4096);
        float shadowDistance = ReadFloat(root, atmosphere, "shadow_distance", Default.ShadowDistance, 24f, 320f);
        float shadowStrength = ReadFloat(root, atmosphere, "shadow_strength", Default.ShadowStrength, 0f, 1f);
        int terrainShadowTaps = ReadInt(root, atmosphere, "terrain_shadow_taps", Default.TerrainShadowTaps, 4, 9);
        bool terrainMacroVariation = ReadBool(root, graphics, "terrain_macro_variation", Default.TerrainMacroVariation);
        int maxPointLights = ReadInt(root, atmosphere, "max_point_lights", Default.MaxPointLights, 0, 16);
        float pointLightDistance = ReadFloat(root, atmosphere, "point_light_distance", Default.PointLightDistance, 8f, 320f);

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
            FrustumCulling: frustumCulling,
            FluidSimulation: fluidSimulation,
            ChunkLoadsPerTick: chunkLoadsPerTick,
            ChunkUnloadsPerTick: chunkUnloadsPerTick,
            ChunkGpuUploadsPerTick: chunkGpuUploadsPerTick,
            ChunkGpuUnloadsPerTick: chunkGpuUnloadsPerTick,
            ChunkBackgroundSchedulesPerTick: chunkBgSchedulesPerTick,
            UnloadHysteresisChunks: unloadHysteresis,
            MaxDirtyRemeshesPerFrame: maxDirtyRemeshes,
            MouseSensitivity: mouseSensitivity,
            InvertY: invertY,
            WalkSpeed: walkSpeed,
            JumpHeight: jumpHeight,
            Gravity: gravity,
            StepHeight: stepHeight,
            FlySpeed: flySpeed,
            SprintMultiplier: sprintMultiplier,
            EditReach: editReach,
            DefaultEditGridDepth: defaultEditGridDepth,
            PlayerScript: string.IsNullOrWhiteSpace(playerScript) ? Default.PlayerScript : playerScript.Trim(),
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
            OfflineCatchupMaxSeconds: offlineCatchupMaxSeconds);
    }

    private static TomlTable? GetSection(TomlTable root, string key)
    {
        if (root.TryGetValue(key, out var raw) && raw is TomlTable table)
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
