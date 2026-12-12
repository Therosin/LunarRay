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

using System.Globalization;
using System.Text;
using LunarRay.Lua;
using MoonSharp.Interpreter;
using Raylib_cs;
using Tomlyn;
using Tomlyn.Model;

namespace LunarRay.Core;

/// <summary>
/// Manages user-specific setting overrides stored in <c>&lt;data_dir&gt;/user.toml</c>.
/// Only keys explicitly changed by the user are written to <c>user.toml</c>, and they are
/// merged last on top of <c>engine.toml</c>. Exposes the <c>Settings.*</c> API to Lua so
/// in-game Settings menus can read, apply live, reset, and persist overrides cleanly.
/// </summary>
public sealed class UserSettingsService
{
    private static readonly Logger _logger = new("UserSettings");

    private readonly string _baseTomlText;
    private readonly string? _baseSourcePath;
    private readonly string _userTomlPath;
    private readonly TomlTable _userOverrides = new();

    public EngineSettings Current { get; private set; }
    public string UserTomlPath => _userTomlPath;

    /// <summary>Invoked whenever <see cref="Current"/> changes via <see cref="Set"/> or <see cref="Reset"/>.</summary>
    public event Action<EngineSettings>? OnSettingsChanged;

    public UserSettingsService(EngineSettings initialEffective, string userTomlPath, string? baseTomlText = null)
    {
        _baseSourcePath = initialEffective.SourcePath;
        _userTomlPath = userTomlPath;
        _baseTomlText = baseTomlText
            ?? (!string.IsNullOrWhiteSpace(_baseSourcePath) && File.Exists(_baseSourcePath)
                ? File.ReadAllText(_baseSourcePath)
                : string.Empty);

        if (File.Exists(_userTomlPath))
        {
            try
            {
                var parsed = Toml.Parse(File.ReadAllText(_userTomlPath)).ToModel();
                EngineSettings.MergeTomlTables(_userOverrides, parsed);
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Failed to parse existing user.toml '{_userTomlPath}': {ex.Message}");
            }
        }

        Current = RebuildEffective();
    }

    public bool Set(string section, string key, object? value)
    {
        if (string.IsNullOrWhiteSpace(section) || string.IsNullOrWhiteSpace(key) || value is null)
            return false;

        string sec = section.Trim().ToLowerInvariant();
        string k = key.Trim().ToLowerInvariant();
        if (EngineSettings.TryMapLegacySetting(sec, k, out var mappedSection, out var mappedKey))
        {
            // Migrate a pre-existing legacy override to the canonical path so only one entry exists.
            RemoveOverride(sec, k);
            sec = mappedSection;
            k = mappedKey;
        }

        var secTable = EnsureSection(_userOverrides, sec);
        secTable[k] = value;
        Current = RebuildEffective();
        OnSettingsChanged?.Invoke(Current);
        return true;
    }

    public bool Reset(string? section = null, string? key = null)
    {
        if (string.IsNullOrWhiteSpace(section))
        {
            _userOverrides.Clear();
        }
        else
        {
            string sec = section.Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(key))
            {
                RemoveLegacySectionTargets(sec);
                RemoveSection(sec);
            }
            else
            {
                string k = key.Trim().ToLowerInvariant();
                RemoveOverride(sec, k);
                if (EngineSettings.TryMapLegacySetting(sec, k, out var mappedSection, out var mappedKey))
                    RemoveOverride(mappedSection, mappedKey);
            }
        }

        Current = RebuildEffective();
        OnSettingsChanged?.Invoke(Current);
        return true;
    }

    public bool Save()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_userTomlPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            string toml = SerializeOverridesToml();
            File.WriteAllText(_userTomlPath, toml, Encoding.UTF8);
            _logger.LogInfo($"Saved user settings to '{_userTomlPath}'.");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to save user settings '{_userTomlPath}': {ex.Message}");
            return false;
        }
    }

    public object? GetEffective(string section, string key)
    {
        if (string.IsNullOrWhiteSpace(section) || string.IsNullOrWhiteSpace(key))
            return null;

        string sec = section.Trim().ToLowerInvariant();
        string k = key.Trim().ToLowerInvariant();
        var s = Current;

        if (sec == "keybindings")
        {
            return s.EffectiveKeyBindings.TryGetValue(k, out var binding) ? binding : null;
        }

        return (sec, k) switch
        {
            // New hierarchy
            ("rendering", "render_distance") => s.RenderDistance,
            ("rendering", "fov") => s.FieldOfView,
            ("rendering", "frustum_culling") => s.FrustumCulling,
            ("rendering", "texture_filter") => TextureFilterName(s.TextureFilter),
            ("rendering", "mipmaps") => s.GenerateMipmaps,
            ("rendering", "show_water") => s.ShowWater,
            ("rendering.terrain", "minimum_quantization_level") => s.MinimumRenderQuantizationLevel,
            ("rendering.terrain", "base_tessellation_scale") => s.TerrainTessellationScale,
            ("rendering.terrain", "tessellation_scale") => s.TerrainTessellationScale,
            ("rendering.terrain", "smooth_terrain_normals") => s.SmoothTerrainNormals,
            ("rendering.terrain", "terrain_macro_variation") => s.TerrainMacroVariation,
            ("rendering.foliage", "enabled") => s.FoliageEnabled,
            ("rendering.foliage", "distance") => s.FoliageDistance,
            ("rendering.foliage", "density") => s.FoliageDensity,
            ("rendering.props", "enabled") => s.PropsEnabled,
            ("rendering.props", "distance") => s.PropDistance,
            ("rendering.shadows", "enabled") => s.ShadowsEnabled,
            ("rendering.shadows", "map_size") => s.ShadowMapSize,
            ("rendering.shadows", "distance") => s.ShadowDistance,
            ("rendering.shadows", "strength") => s.ShadowStrength,
            ("rendering.shadows", "terrain_taps") => s.TerrainShadowTaps,
            ("rendering.lighting", "lighting_shader") => s.EnableLightingShader,
            ("rendering.lighting", "max_point_lights") => s.MaxPointLights,
            ("rendering.lighting", "point_light_distance") => s.PointLightDistance,
            ("rendering.fog", "enabled") => s.FogEnabled,
            ("rendering.fog", "start_ratio") => s.FogStartRatio,
            ("rendering.fog", "end_ratio") => s.FogEndRatio,
            ("rendering.lod", "enabled") => s.Lod.Enabled,
            ("rendering.lod", "hysteresis") => s.Lod.HysteresisWorldUnits,
            ("performance", "preset") => s.Performance.Preset.ToString().ToLowerInvariant(),
            ("performance", "quality_multiplier") => s.Performance.ConfiguredQualityMultiplier,
            ("performance", "effective_quality_multiplier") => s.Performance.EffectiveQualityMultiplier,
            ("performance", "adaptive") => s.Performance.AdaptiveQualityEnabled,
            ("performance", "terrain_persistent_cache_mb") => s.TerrainPersistentCacheMegabytes,
            ("world", "seed") => s.WorldSeed,
            ("world", "world_height") => s.WorldHeight,
            ("world", "player_residency_radius") => s.PlayerResidencyRadius,
            ("world", "unload_hysteresis_chunks") => s.UnloadHysteresisChunks,
            ("generation", "biome_region_size") => s.BiomeRegionSize,
            ("generation", "organic_biome_blending") => s.OrganicBiomeBlending,
            ("generation", "terrain_quantization_level") => s.TerrainQuantizationLevel,
            // Legacy paths (still readable/writable during migration)
            ("graphics", "render_distance") => s.RenderDistance,
            ("graphics", "fov") => s.FieldOfView,
            ("graphics", "fog_enabled") => s.FogEnabled,
            ("graphics", "smooth_terrain_normals") => s.SmoothTerrainNormals,
            ("graphics", "lighting_shader") => s.EnableLightingShader,
            ("graphics", "show_water") => s.ShowWater,
            ("graphics", "foliage_enabled") => s.FoliageEnabled,
            ("graphics", "foliage_distance") => s.FoliageDistance,
            ("graphics", "foliage_density") => s.FoliageDensity,
            ("graphics", "props_enabled") => s.PropsEnabled,
            ("graphics", "prop_distance") => s.PropDistance,
            ("graphics", "terrain_tessellation_scale") => s.TerrainTessellationScale,
            ("graphics", "terrain_macro_variation") => s.TerrainMacroVariation,
            ("graphics", "terrain_lod_enabled") => s.TerrainLodEnabled,
            ("graphics", "player_residency_radius") => s.PlayerResidencyRadius,
            ("atmosphere", "shadows_enabled") => s.ShadowsEnabled,
            ("atmosphere", "shadow_map_size") => s.ShadowMapSize,
            ("atmosphere", "shadow_distance") => s.ShadowDistance,
            ("atmosphere", "shadow_strength") => s.ShadowStrength,
            ("atmosphere", "terrain_shadow_taps") => s.TerrainShadowTaps,
            ("atmosphere", "max_point_lights") => s.MaxPointLights,
            ("atmosphere", "point_light_distance") => s.PointLightDistance,
            ("atmosphere", "time_of_day") => s.TimeOfDay,
            ("atmosphere", "time_scale") => s.TimeScale,
            ("world", "biome_region_size") => s.BiomeRegionSize,
            ("world", "organic_biome_blending") => s.OrganicBiomeBlending,
            ("world", "terrain_quantization_level") => s.TerrainQuantizationLevel,
            ("performance", "unload_hysteresis_chunks") => s.UnloadHysteresisChunks,
            ("audio", "enabled") => s.AudioEnabled,
            ("audio", "master_volume") => s.MasterVolume,
            ("audio", "sfx_volume") => s.SfxVolume,
            ("audio", "music_volume") => s.MusicVolume,
            ("audio", "ambient_volume") => s.AmbientVolume,
            ("audio", "ui_volume") => s.UiVolume,
            ("controls", "mouse_sensitivity") => s.MouseSensitivity,
            ("controls", "invert_y") => s.InvertY,
            ("controls", "walk_speed") => s.WalkSpeed,
            ("controls", "ground_accel") => s.GroundAccel,
            ("controls", "ground_friction") => s.GroundFriction,
            ("controls", "air_accel") => s.AirAccel,
            ("controls", "air_wish_ratio") => s.AirWishRatio,
            ("controls", "bhop_max_speed") => s.BhopMaxSpeed,
            ("controls", "bhop_forward_gain") => s.BhopForwardGain,
            ("controls", "fly_speed") => s.FlySpeed,
            ("runtime", "target_fps") => s.TargetFps,
            ("window", "vsync") => s.WindowVSync,
            ("window", "fullscreen") => s.WindowFullscreen,
            ("simulation", "enabled") => s.SimulationEnabled,
            ("simulation", "radius") => s.SimulationRadius,
            ("simulation", "max_updates_per_tick") => s.SimulationMaxUpdatesPerTick,
            ("simulation", "budget_ms") => s.SimulationBudgetMs,
            ("diagnostics", "show_dev_hud") => s.ShowDevHud,
            ("storage", "save_on_exit") => s.SaveOnExit,
            ("storage", "autosave_interval_seconds") => s.AutosaveIntervalSeconds,
            _ => TryGetRawOverride(sec, k),
        };
    }

    [LuaBindingGroup("Settings")]
    [LuaBinding("Settings.Get", "section:string;key:string", "any", "get.")]
    [LuaBinding("Settings.Set", "section:string;key:string;val:any", "boolean", "set.")]
    [LuaBinding("Settings.Save", "", "boolean", "save.")]
    [LuaBinding("Settings.Reset", "secVal:any;keyVal:any", "boolean", "reset.")]
    [LuaBinding("Settings.GetUserConfigPath", "", "string", "get user config path.")]
    [LuaBinding("Settings.GetKeyBindings", "", "table", "get key bindings.")]
    [LuaBinding("Settings.PollPressedChord", "", "string|nil", "poll pressed chord.")]
    public void BindLua(LuaState lua)
    {
        lua.RegisterFunction("Settings.Get", new Func<string, string, DynValue>((section, key) =>
        {
            object? val = GetEffective(section, key);
            return val switch
            {
                null => DynValue.Nil,
                bool b => DynValue.NewBoolean(b),
                int i => DynValue.NewNumber(i),
                long l => DynValue.NewNumber(l),
                float f => DynValue.NewNumber(f),
                double d => DynValue.NewNumber(d),
                string str => DynValue.NewString(str),
                _ => DynValue.NewString(val.ToString() ?? string.Empty),
            };
        }));

        lua.RegisterFunction("Settings.Set", new Func<string, string, DynValue, bool>((section, key, val) =>
        {
            object? clr = val.Type switch
            {
                DataType.Boolean => val.Boolean,
                DataType.Number => Math.Abs(val.Number - Math.Round(val.Number)) < 1e-9 && IsIntegerKey(section, key)
                    ? (object)(long)Math.Round(val.Number)
                    : val.Number,
                DataType.String => val.String,
                _ => null,
            };
            return Set(section, key, clr);
        }));

        lua.RegisterFunction("Settings.Save", new Func<bool>(Save));
        lua.RegisterFunction("Settings.Reset", new Func<DynValue, DynValue, bool>((secVal, keyVal) =>
        {
            string? sec = secVal.Type == DataType.String ? secVal.String : null;
            string? key = keyVal.Type == DataType.String ? keyVal.String : null;
            return Reset(sec, key);
        }));
        lua.RegisterFunction("Settings.GetUserConfigPath", new Func<string>(() => _userTomlPath));
        lua.RegisterFunction("Settings.GetKeyBindings", new Func<DynValue>(() =>
        {
            var tbl = new Table(lua.Global.Globals.OwnerScript);
            foreach (var kv in Current.EffectiveKeyBindings)
                tbl[kv.Key] = kv.Value;
            return DynValue.NewTable(tbl);
        }));
        lua.RegisterFunction("Settings.PollPressedChord", new Func<DynValue>(() =>
        {
            string? chord = PollPressedChordFromRaylib();
            return chord is not null ? DynValue.NewString(chord) : DynValue.Nil;
        }));
    }

    private static string? PollPressedChordFromRaylib()
    {
        if (!Raylib.IsWindowReady())
            return null;

        int rawKey = Raylib.GetKeyPressed();
        if (rawKey > 0)
        {
            var key = (KeyboardKey)rawKey;
            if (key == KeyboardKey.Escape)
                return "Escape";

            bool ctrl = Raylib.IsKeyDown(KeyboardKey.LeftControl) || Raylib.IsKeyDown(KeyboardKey.RightControl);
            bool shift = Raylib.IsKeyDown(KeyboardKey.LeftShift) || Raylib.IsKeyDown(KeyboardKey.RightShift);
            bool alt = Raylib.IsKeyDown(KeyboardKey.LeftAlt) || Raylib.IsKeyDown(KeyboardKey.RightAlt);

            bool isModifierOnly = key is KeyboardKey.LeftControl or KeyboardKey.RightControl
                or KeyboardKey.LeftShift or KeyboardKey.RightShift
                or KeyboardKey.LeftAlt or KeyboardKey.RightAlt;

            string keyName = FormatKeyName(key);
            if (isModifierOnly)
                return keyName;

            var prefix = new StringBuilder();
            if (ctrl) prefix.Append("Ctrl+");
            if (shift) prefix.Append("Shift+");
            if (alt) prefix.Append("Alt+");
            prefix.Append(keyName);
            return prefix.ToString();
        }

        if (Raylib.IsMouseButtonPressed(MouseButton.Right)) return "MouseRight";
        if (Raylib.IsMouseButtonPressed(MouseButton.Middle)) return "MouseMiddle";
        return null;
    }

    private static string FormatKeyName(KeyboardKey key) => key switch
    {
        KeyboardKey.LeftBracket => "[",
        KeyboardKey.RightBracket => "]",
        KeyboardKey.Zero => "0",
        KeyboardKey.One => "1",
        KeyboardKey.Two => "2",
        KeyboardKey.Three => "3",
        KeyboardKey.Four => "4",
        KeyboardKey.Five => "5",
        KeyboardKey.Six => "6",
        KeyboardKey.Seven => "7",
        KeyboardKey.Eight => "8",
        KeyboardKey.Nine => "9",
        _ => key.ToString(),
    };

    private EngineSettings RebuildEffective()
    {
        string overlayText = _userOverrides.Count > 0 ? SerializeOverridesToml() : string.Empty;
        return EngineSettings.LoadFromTomlWithOverlay(_baseTomlText, overlayText, _baseSourcePath);
    }

    private object? TryGetRawOverride(string sec, string key)
    {
        return TryGetSection(_userOverrides, sec, out var table) && table.TryGetValue(key, out var val)
            ? val
            : null;
    }

    private void RemoveOverride(string section, string key)
    {
        var parts = SplitPath(section);
        if (parts.Length == 0)
            return;

        var trail = new List<(TomlTable Parent, string Key)>(parts.Length);
        TomlTable current = _userOverrides;
        foreach (string part in parts)
        {
            if (!current.TryGetValue(part, out var raw) || raw is not TomlTable next)
                return;
            trail.Add((current, part));
            current = next;
        }

        current.Remove(key);
        PruneEmptyAncestors(trail, trail.Count);
    }

    private void RemoveLegacySectionTargets(string section)
    {
        // Resetting a legacy section (e.g. "graphics") must also drop the canonical overrides those
        // keys migrate to, otherwise they survive the reset and keep overriding engine.toml.
        foreach (var (mappedSection, mappedKey) in EngineSettings.GetLegacyTargets(section))
            RemoveOverride(mappedSection, mappedKey);
    }

    private void RemoveSection(string section)
    {
        var parts = SplitPath(section);
        if (parts.Length == 0)
            return;

        var trail = new List<(TomlTable Parent, string Key)>(parts.Length);
        TomlTable current = _userOverrides;
        foreach (string part in parts)
        {
            if (!current.TryGetValue(part, out var raw) || raw is not TomlTable next)
                return;
            trail.Add((current, part));
            current = next;
        }

        trail[^1].Parent.Remove(trail[^1].Key);
        PruneEmptyAncestors(trail, trail.Count - 1);
    }

    private static void PruneEmptyAncestors(List<(TomlTable Parent, string Key)> trail, int count)
    {
        for (int i = count - 1; i >= 0; i--)
        {
            if (trail[i].Parent.TryGetValue(trail[i].Key, out var raw) && raw is TomlTable child && child.Count == 0)
                trail[i].Parent.Remove(trail[i].Key);
            else
                break;
        }
    }

    private static string[] SplitPath(string dottedPath)
        => dottedPath.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static TomlTable EnsureSection(TomlTable root, string dottedPath)
    {
        TomlTable current = root;
        foreach (string part in SplitPath(dottedPath))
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

    private static bool TryGetSection(TomlTable root, string dottedPath, out TomlTable table)
    {
        table = root;
        foreach (string part in SplitPath(dottedPath))
        {
            if (!table.TryGetValue(part, out var raw) || raw is not TomlTable next)
            {
                table = null!;
                return false;
            }
            table = next;
        }
        return true;
    }

    private static bool IsIntegerKey(string section, string key)
    {
        string k = key.Trim().ToLowerInvariant();
        return k is "render_distance" or "foliage_distance" or "target_fps" or "max_updates_per_tick"
            or "autosave_interval_seconds" or "shadow_map_size" or "world_height" or "seed"
            or "minimum_quantization_level" or "player_residency_radius" or "unload_hysteresis_chunks"
            or "biome_region_size" or "max_point_lights" or "terrain_taps" or "map_size";
    }

    private static string TextureFilterName(TextureFilter filter) => filter switch
    {
        TextureFilter.Point => "point",
        TextureFilter.Bilinear => "bilinear",
        TextureFilter.Trilinear => "trilinear",
        TextureFilter.Anisotropic4X => "anisotropic_4x",
        TextureFilter.Anisotropic8X => "anisotropic_8x",
        TextureFilter.Anisotropic16X => "anisotropic_16x",
        _ => "anisotropic_4x",
    };

    private string SerializeOverridesToml()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# LunarRay User Settings Overrides (auto-generated by Settings menu)");
        sb.AppendLine("# Only keys listed here override engine.toml.");
        sb.AppendLine();
        WriteSection(sb, _userOverrides, string.Empty);
        return sb.ToString();
    }

    /// <summary>
    /// Emits overrides in canonical TOML form. Overrides are stored as nested tables (matching how
    /// Tomlyn parses <c>[a.b]</c> headers on the next load); scalar keys are written before child
    /// sections so a parent header is never emitted after one of its subtables.
    /// </summary>
    private static void WriteSection(StringBuilder sb, TomlTable table, string path)
    {
        var scalars = new List<(string Key, object Value)>();
        var children = new List<KeyValuePair<string, TomlTable>>();
        foreach (var kv in table)
        {
            if (kv.Value is TomlTable child)
                children.Add(new(kv.Key, child));
            else
                scalars.Add((kv.Key, kv.Value));
        }

        if (scalars.Count > 0)
        {
            if (path.Length > 0)
                sb.Append('[').Append(path).AppendLine("]");
            scalars.Sort(static (a, b) => string.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase));
            foreach (var kv in scalars)
                sb.Append(kv.Key).Append(" = ").AppendLine(FormatTomlValue(kv.Value));
            if (path.Length > 0)
                sb.AppendLine();
        }

        children.Sort(static (a, b) => string.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase));
        foreach (var kv in children)
        {
            string childPath = path.Length == 0 ? kv.Key : path + "." + kv.Key;
            WriteSection(sb, kv.Value, childPath);
        }
    }

    private static string FormatTomlValue(object? val) => val switch
    {
        bool b => b ? "true" : "false",
        int i => i.ToString(CultureInfo.InvariantCulture),
        long l => l.ToString(CultureInfo.InvariantCulture),
        float f => f.ToString("0.####", CultureInfo.InvariantCulture),
        double d => d.ToString("0.####", CultureInfo.InvariantCulture),
        string s => $"\"{s.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"",
        _ => $"\"{val?.ToString() ?? string.Empty}\"",
    };
}
