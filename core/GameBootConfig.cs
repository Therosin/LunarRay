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

using System.Security.Cryptography;
using System.Text;
using LunarRay.Core.World;
using LunarRay.FileSystem;
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Core;

/// <summary>
/// Resolved game boot configuration produced by merging engine.toml defaults
/// with the optional Lua table returned by scripts/init.lua (Minetest/Onset-style game boot).
/// </summary>
public sealed class GameBootConfig
{
    public const int MinWorldHeight = 128;
    public const int MaxWorldHeight = 512;

    private static readonly Logger _logger = new("GameBoot");

    private DynValue? _onInitPreloadedCallback;
    private LuaState? _lua;

    public string WindowTitle { get; init; } = "LunarRay - Octree World Engine";
    public string PlayerScript { get; init; } = "Core/Player.lua";
    public string MainScript { get; init; } = "main.lua";
    public bool DeferWorldLoad { get; init; }
    public string WorldId { get; init; } = "default";
    public int WorldSeed { get; init; } = 183694;
    public int WorldHeight { get; init; } = 256;
    public float SeaLevel { get; init; } = 85f;
    public int ChunkDepth { get; init; } = 4;
    public int BiomeRegionSize { get; init; } = 256;
    public bool OrganicBiomeBlending { get; init; } = true;
    public string[] Biomes { get; init; } = Array.Empty<string>(); // Empty => auto-discover all Assets/World/Biomes/*.yml
    public float SpawnX { get; init; } = 24f;
    public float SpawnZ { get; init; } = 24f;
    public bool LoadedFromInitLua { get; init; }
    public string? InitScriptPath { get; init; }

    public int ChunkResolution => 1 << Math.Clamp(ChunkDepth, 2, 6);
    public int MaxStreamChunkY => Math.Max(3, (WorldHeight / ChunkResolution) - 1);

    public static int NormalizeWorldHeight(int requestedHeight, int chunkResolution = 16)
    {
        int clamped = Math.Clamp(requestedHeight, MinWorldHeight, MaxWorldHeight);
        int res = Math.Max(4, chunkResolution);
        return ((clamped + res - 1) / res) * res;
    }

    public static float ComputeDefaultSeaLevel(int worldHeight)
        => MathF.Floor(Math.Max(MinWorldHeight, worldHeight) / 3f);

    /// <summary>
    /// Content hash for the authoritative player controller in the trusted 'scripts' VFS.
    /// Line endings are normalized to LF (and any leading UTF-8 BOM is stripped) so cross-platform
    /// checkouts produce identical hashes while still rejecting actual source differences.
    /// Returns empty when the script is unavailable.
    /// </summary>
    public static string ComputeScriptHash(string scriptPath)
        => HashScriptSource(ReadScriptSource(scriptPath));

    public static string HashScriptSource(string? source)
    {
        if (source is null)
            return string.Empty;

        string normalized = source.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
    }

    public static string? ReadScriptSource(string scriptPath)
    {
        if (string.IsNullOrWhiteSpace(scriptPath))
            return null;

        var vfs = LuaFSBinder.UseVFS("scripts");
        if (vfs is null)
            return null;

        string path = scriptPath.Trim();
        try
        {
            if (!vfs.Exists(path))
                return null;

            return vfs.ReadAllText(path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Could not hash player controller '{path}': {ex.Message}");
            return null;
        }
    }

    public static GameBootConfig FromEngineSettings(EngineSettings settings)
    {
        int height = NormalizeWorldHeight(settings.WorldHeight, 16);
        return new GameBootConfig
        {
            WindowTitle = settings.WindowTitle,
            PlayerScript = settings.PlayerScript,
            WorldId = string.IsNullOrWhiteSpace(settings.WorldId) ? "default" : settings.WorldId.Trim(),
            WorldSeed = settings.WorldSeed,
            WorldHeight = height,
            SeaLevel = ComputeDefaultSeaLevel(height),
            ChunkDepth = 4,
            BiomeRegionSize = settings.BiomeRegionSize,
            OrganicBiomeBlending = settings.OrganicBiomeBlending,
            Biomes = Array.Empty<string>(),
            SpawnX = 24f,
            SpawnZ = 24f,
            LoadedFromInitLua = false,
        };
    }

    /// <summary>
    /// Executes scripts/init.lua (or settings.BootScript) before world creation.
    /// The script may require() other modules and return a table of game/world overrides.
    /// </summary>
    public static GameBootConfig LoadAndRun(LuaState lua, EngineSettings settings, string? scriptPathOverride = null)
    {
        var fallback = FromEngineSettings(settings);
        string scriptName = !string.IsNullOrWhiteSpace(scriptPathOverride)
            ? scriptPathOverride.Trim()
            : settings.BootScript;

        var scriptsVfs = LuaFSBinder.UseVFS("scripts");
        if (scriptsVfs is null || string.IsNullOrWhiteSpace(scriptName) || !scriptsVfs.Exists(scriptName))
        {
            _logger.LogInfo($"No boot script '{scriptName}' found in scripts VFS; using engine.toml defaults (WorldHeight={fallback.WorldHeight}, SeaLevel={fallback.SeaLevel}).");
            return fallback;
        }

        try
        {
            string code = scriptsVfs.ReadAllText(scriptName);
            var returned = lua.Global.DoString(code, $"Scripts/{scriptName}");
            return ParseBootTable(lua, settings, returned, $"Scripts/{scriptName}");
        }
        catch (Exception ex)
        {
            _logger.LogError($"Boot script 'Scripts/{scriptName}' failed: {ex.Message}");
            return fallback;
        }
    }

    public static GameBootConfig LoadFromSource(LuaState lua, EngineSettings settings, string sourceCode, string label = "init.lua")
    {
        var fallback = FromEngineSettings(settings);
        try
        {
            var returned = lua.Global.DoString(sourceCode, label);
            return ParseBootTable(lua, settings, returned, label);
        }
        catch (Exception ex)
        {
            _logger.LogError($"Boot script '{label}' failed: {ex.Message}");
            return fallback;
        }
    }

    /// <summary>
    /// Fires <c>OnInitPreloaded()</c> (either returned by <c>init.lua</c> as <c>on_init_preloaded</c>
    /// or defined as a global Lua function <c>OnInitPreloaded</c>) after VFS, Window, Audio,
    /// <c>Screen</c>, <c>Settings</c>, and <c>Game</c> are ready — before any world is loaded.
    /// </summary>
    public void InvokeOnInitPreloaded()
    {
        if (_lua is null)
            return;

        if (_onInitPreloadedCallback is not null && _onInitPreloadedCallback.Type == DataType.Function)
        {
            TryCallLua(_onInitPreloadedCallback, "init.lua on_init_preloaded()");
            return;
        }

        var globalFn = _lua.Global.Globals.Get("OnInitPreloaded");
        if (globalFn.Type == DataType.Function)
            TryCallLua(globalFn, "OnInitPreloaded()");
    }

    /// <summary>
    /// Executes <see cref="MainScript"/> (default <c>main.lua</c>) in the shared global Lua environment
    /// (preserving all globals/state created by <c>init.lua</c>) and then invokes <c>OnInitAllLoaded()</c>.
    /// </summary>
    public bool RunMainScriptAndInvokeAllLoaded(LuaState lua, string? mainScriptOverride = null)
    {
        string scriptName = !string.IsNullOrWhiteSpace(mainScriptOverride)
            ? mainScriptOverride.Trim()
            : MainScript;

        var scriptsVfs = LuaFSBinder.UseVFS("scripts");
        if (scriptsVfs is not null && !string.IsNullOrWhiteSpace(scriptName) && scriptsVfs.Exists(scriptName))
        {
            try
            {
                string code = scriptsVfs.ReadAllText(scriptName);
                lua.Global.DoString(code, $"Scripts/{scriptName}");
                _logger.LogInfo($"Executed main script 'Scripts/{scriptName}' in shared Lua environment.");
            }
            catch (Exception ex)
            {
                _logger.LogError($"Main script 'Scripts/{scriptName}' failed: {ex.Message}");
                return false;
            }
        }

        var allLoadedFn = lua.Global.Globals.Get("OnInitAllLoaded");
        if (allLoadedFn.Type == DataType.Function)
            TryCallLua(allLoadedFn, "OnInitAllLoaded()");

        return true;
    }

    /// <summary>
    /// Invokes global <c>OnWorldUnloading()</c> when returning to the main menu so gameplay UI/systems tear down cleanly.
    /// </summary>
    public static void InvokeOnWorldUnloading(LuaState lua)
    {
        var fn = lua.Global.Globals.Get("OnWorldUnloading");
        if (fn.Type == DataType.Function)
            TryCallLua(fn, "OnWorldUnloading()");
    }

    private static void TryCallLua(DynValue fn, string label)
    {
        try
        {
            fn.Function.Call();
        }
        catch (Exception ex)
        {
            _logger.LogError($"{label} failed: {ex.Message}");
        }
    }

    public WorldStartupOptions ToWorldStartupOptions(EngineSettings settings, bool enableScaffold = true)
    {
        return new WorldStartupOptions
        {
            Biomes = Biomes,
            BiomeSeed = WorldSeed,
            BiomeRegionSize = BiomeRegionSize,
            WorldHeight = WorldHeight,
            SeaLevel = SeaLevel,
            ChunkDepth = ChunkDepth,
            ChunkResolution = ChunkResolution,
            CellSize = 1f,
            LoadRadius = settings.EffectiveRenderDistance,
            MinStreamChunkY = 0,
            MaxStreamChunkY = MaxStreamChunkY,
            TerrainQuantizationLevel = settings.TerrainQuantizationLevel,
            UseOrganicBiomeBlending = OrganicBiomeBlending,
            EnableMultiChunkStreaming = true,
            EnableBiomeGenerationScaffold = enableScaffold,
        };
    }

    private static GameBootConfig ParseBootTable(LuaState lua, EngineSettings settings, DynValue returned, string sourceLabel)
    {
        string title = settings.WindowTitle;
        string playerScript = settings.PlayerScript;
        string mainScript = "main.lua";
        bool deferWorldLoad = false;
        string worldId = string.IsNullOrWhiteSpace(settings.WorldId) ? "default" : settings.WorldId.Trim();
        int seed = settings.WorldSeed;
        int chunkDepth = 4;
        int requestedHeight = settings.WorldHeight;
        float? explicitSeaLevel = null;
        int regionSize = settings.BiomeRegionSize;
        bool organic = settings.OrganicBiomeBlending;
        string[] biomes = Array.Empty<string>();
        float spawnX = 24f;
        float spawnZ = 24f;
        DynValue? onInitPreloaded = null;

        if (returned.Type == DataType.Table && returned.Table is Table root)
        {
            if (TryGetBool(root, "defer_world_load", out var rootDefer)) deferWorldLoad = rootDefer;

            if (TryGetTable(root, "game", out var gameTbl))
            {
                if (TryGetString(gameTbl, "title", out var t)) title = t;
                if (TryGetString(gameTbl, "player_script", out var ps)) playerScript = ps;
                if (TryGetString(gameTbl, "main_script", out var ms)) mainScript = ms;
                if (TryGetBool(gameTbl, "defer_world_load", out var gd)) deferWorldLoad = gd;
            }

            if (TryGetTable(root, "world", out var worldTbl))
            {
                if (TryGetString(worldTbl, "id", out var wid)) worldId = wid;
                if (TryGetInt(worldTbl, "seed", out var s)) seed = s;
                if (TryGetInt(worldTbl, "chunk_depth", out var cd)) chunkDepth = Math.Clamp(cd, 2, 6);
                if (TryGetInt(worldTbl, "height", out var wh)) requestedHeight = wh;
                else if (TryGetInt(worldTbl, "world_height", out var wh2)) requestedHeight = wh2;
                if (TryGetFloat(worldTbl, "sea_level", out var sl)) explicitSeaLevel = sl;
                if (TryGetInt(worldTbl, "biome_region_size", out var rs)) regionSize = Math.Clamp(rs, 64, 1024);
                if (TryGetBool(worldTbl, "organic_biomes", out var ob)) organic = ob;
                else if (TryGetBool(worldTbl, "organic_biome_blending", out var ob2)) organic = ob2;

                if (TryGetTable(worldTbl, "biomes", out var biomesTbl))
                {
                    var list = new List<string>();
                    foreach (var pair in biomesTbl.Pairs)
                    {
                        if (pair.Value.Type == DataType.String && !string.IsNullOrWhiteSpace(pair.Value.String))
                            list.Add(pair.Value.String.Trim());
                    }
                    biomes = list.ToArray();
                }

                if (TryGetTable(worldTbl, "spawn", out var spawnTbl))
                {
                    if (TryGetFloat(spawnTbl, "x", out var sx)) spawnX = sx;
                    if (TryGetFloat(spawnTbl, "z", out var sz)) spawnZ = sz;
                }
            }

            var preloadedVal = root.Get("on_init_preloaded");
            if (preloadedVal.Type == DataType.Function)
                onInitPreloaded = preloadedVal;
        }

        int chunkRes = 1 << chunkDepth;
        int finalHeight = NormalizeWorldHeight(requestedHeight, chunkRes);
        float finalSeaLevel = explicitSeaLevel.HasValue
            ? Math.Clamp(explicitSeaLevel.Value, 4f, finalHeight - 32f)
            : ComputeDefaultSeaLevel(finalHeight);

        _logger.LogInfo($"Executed boot script '{sourceLabel}': WorldHeight={finalHeight}, SeaLevel={finalSeaLevel:F0}, ChunkDepth={chunkDepth} ({chunkRes}^3), DeferWorldLoad={deferWorldLoad}, MainScript={mainScript}, Biomes={(biomes.Length == 0 ? "<auto>" : string.Join(",", biomes))}");

        return new GameBootConfig
        {
            WindowTitle = title,
            PlayerScript = playerScript,
            MainScript = mainScript,
            DeferWorldLoad = deferWorldLoad,
            WorldId = worldId,
            WorldSeed = seed,
            WorldHeight = finalHeight,
            SeaLevel = finalSeaLevel,
            ChunkDepth = chunkDepth,
            BiomeRegionSize = regionSize,
            OrganicBiomeBlending = organic,
            Biomes = biomes,
            SpawnX = spawnX,
            SpawnZ = spawnZ,
            LoadedFromInitLua = true,
            InitScriptPath = sourceLabel,
            _onInitPreloadedCallback = onInitPreloaded,
            _lua = lua,
        };
    }

    private static bool TryGetTable(Table tbl, string key, out Table value)
    {
        var dv = tbl.Get(key);
        if (dv.Type == DataType.Table && dv.Table is not null)
        {
            value = dv.Table;
            return true;
        }
        value = null!;
        return false;
    }

    private static bool TryGetString(Table tbl, string key, out string value)
    {
        var dv = tbl.Get(key);
        if (dv.Type == DataType.String && !string.IsNullOrWhiteSpace(dv.String))
        {
            value = dv.String.Trim();
            return true;
        }
        value = string.Empty;
        return false;
    }

    private static bool TryGetInt(Table tbl, string key, out int value)
    {
        var dv = tbl.Get(key);
        if (dv.Type == DataType.Number && double.IsFinite(dv.Number))
        {
            value = (int)Math.Round(dv.Number);
            return true;
        }
        value = 0;
        return false;
    }

    private static bool TryGetFloat(Table tbl, string key, out float value)
    {
        var dv = tbl.Get(key);
        if (dv.Type == DataType.Number && double.IsFinite(dv.Number))
        {
            value = (float)dv.Number;
            return true;
        }
        value = 0f;
        return false;
    }

    private static bool TryGetBool(Table tbl, string key, out bool value)
    {
        var dv = tbl.Get(key);
        if (dv.Type == DataType.Boolean)
        {
            value = dv.Boolean;
            return true;
        }
        value = false;
        return false;
    }
}
