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

using System.Numerics;
using LunarRay.Core;
using LunarRay.Core.World.Content;
using LunarRay.Core.World.Streaming;
using LunarRay.Lua;
using MoonSharp.Interpreter;
using Raylib_cs;
using LunarRay.Core.Renderer;

namespace LunarRay.Core.World;

/// <summary>
/// Startup boundary for world runtime wiring.
/// </summary>
public interface IWorldRuntime
{
    Node RootNode { get; }
    void SetFocusPosition(Vector3 focusPosition);
    void SetMaterialVertexColorOverride(string materialId, Color color);
    void ClearMaterialVertexColorOverride(string materialId);
}

/// <summary>
/// Startup options for world generation and multi-chunk streaming.
/// </summary>
public sealed class WorldStartupOptions
{
    public string[] Biomes { get; init; } = [];
    public int BiomeSeed { get; init; } = 183694;
    public int BiomeRegionSize { get; init; } = 256;

    public int WorldHeight { get; init; } = 256;
    public float? SeaLevel { get; init; }

    public int ChunkDepth { get; init; } = 4;
    public int ChunkResolution { get; init; } = 16;
    public float CellSize { get; init; } = 1f;
    public int LoadRadius { get; init; } = 10;
    public int MinStreamChunkY { get; init; } = 0;
    public int MaxStreamChunkY { get; init; } = 15;
    public float TerrainQuantizationLevel { get; init; } = 0.5f;

    // Enables organic domain-warped Voronoi biome blending (vs rigid square region grid).
    public bool UseOrganicBiomeBlending { get; init; } = true;

    // Enables real multi-chunk streaming when true; falls back to legacy single-octree scaffold when false.
    public bool EnableMultiChunkStreaming { get; init; } = true;

    // Phase 2 optional scaffold invocation (used when multi-chunk streaming is disabled).
    public bool EnableBiomeGenerationScaffold { get; init; } = true;
    public int GenerationDepth { get; init; } = 5;
    public int GenerationOriginX { get; init; }
    public int GenerationOriginY { get; init; }
    public int GenerationOriginZ { get; init; }
}

public interface IWorldRuntimeFactory
{
    IWorldRuntime Create(LuaState lua, WorldStartupOptions? options = null);
}

/// <summary>
/// Default runtime factory: wires biome provider, Lua world API, and async chunk streamer.
/// </summary>
public sealed class DefaultWorldRuntimeFactory : IWorldRuntimeFactory
{
    private static readonly Logger _contentLogger = new("Content");
    private static readonly Logger _worldLogger = new("World");
    private static readonly Logger _streamingLogger = new("Streaming");
    private static readonly Logger _physicsLogger = new("Physics");

    public IWorldRuntime Create(LuaState lua, WorldStartupOptions? options = null)
    {
        if (lua == null) throw new ArgumentNullException(nameof(lua));

        var opt = options ?? new WorldStartupOptions();
        var catalog = BiomeAssetCatalog.LoadFromAssetsVfs();

        if (opt.EnableBiomeGenerationScaffold && catalog.Count == 0)
        {
            const string errorMsg =
                "Loaded 0 biome definitions from Assets/World/Biomes/ while procedural terrain generation is enabled. " +
                "Verify the Assets VFS mount or disable procedural terrain generation for an intentionally empty/Lua-managed world.";
            _contentLogger.LogError(errorMsg);
            throw new InvalidOperationException(errorMsg);
        }

        if (opt.EnableBiomeGenerationScaffold && opt.Biomes is { Length: > 0 })
        {
            var missing = opt.Biomes
                .Where(b => !catalog.Keys.Any(k => string.Equals(k, b, StringComparison.OrdinalIgnoreCase)))
                .ToArray();
            if (missing.Length > 0)
            {
                string errorMsg =
                    $"Selected biome(s) failed to load from Assets/World/Biomes/: {string.Join(", ", missing)}. " +
                    "Fix the biome definition files or remove these names from the biome selection.";
                _contentLogger.LogError(errorMsg);
                throw new InvalidOperationException(errorMsg);
            }
        }

        if (catalog.Count > 0)
            _contentLogger.LogInfo($"Loaded {catalog.Count} biome definitions");
        else
            _contentLogger.LogInfo("Loaded 0 biome definitions (procedural terrain generation disabled)");

        // Auto-discover all biomes in Assets/World/Biomes/ when none were explicitly pinned in init.lua
        string[] activeBiomes = (opt.Biomes is { Length: > 0 })
            ? opt.Biomes
            : (catalog.Count > 0
                ? catalog.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray()
                : ["Plains", "Highlands", "Islands"]);

        int chunkDepth = Math.Clamp(opt.ChunkDepth, 2, 6);
        int chunkRes = opt.EnableMultiChunkStreaming ? (1 << chunkDepth) : opt.ChunkResolution;

        if (opt.EnableMultiChunkStreaming)
        {
            int normalizedHeight = GameBootConfig.NormalizeWorldHeight(opt.WorldHeight, chunkRes);
            OctreeBiomeTerrainGenerator.ConfigureWorldScale(normalizedHeight, opt.SeaLevel);
        }

        IBiomeProvider biomeProvider = opt.UseOrganicBiomeBlending
            ? new OrganicBiomeProvider(
                activeBiomes,
                cellSize: opt.BiomeRegionSize,
                seed: opt.BiomeSeed)
            : new RegionGridBiomeProvider(
                activeBiomes,
                regionSize: opt.BiomeRegionSize,
                seed: opt.BiomeSeed);

        BiomeLuaBinder.SetProvider(biomeProvider);
        _ = BiomeLuaBinder.BindLua(lua);

        var contentRegistry = WorldContentRegistry.LoadFromAssetsVfs(lua);
        _contentLogger.LogInfo(
            $"Loaded content registry (blocks={contentRegistry.Blocks.Count}, resources={contentRegistry.Resources.Count}, " +
            $"covers={contentRegistry.Covers.Count}, effects={contentRegistry.Effects.Count}, prefabs={contentRegistry.Prefabs.Count}, " +
            $"situations={contentRegistry.Situations.Count}, dialoguePools={contentRegistry.DialoguePools.Count})");

        int maxChunkY = opt.EnableMultiChunkStreaming
            ? Math.Max(opt.MaxStreamChunkY, (OctreeBiomeTerrainGenerator.WorldHeight / chunkRes) - 1)
            : opt.MaxStreamChunkY;

        var streamer = new OctreeChunkStreamer
        {
            ChunkResolution = chunkRes,
            CellSize = opt.CellSize,
            LoadRadius = opt.LoadRadius,
            MinStreamChunkY = opt.MinStreamChunkY,
            MaxStreamChunkY = maxChunkY,
            BiomeProvider = biomeProvider,
            ContentRegistry = contentRegistry,
        };

        if (opt.EnableMultiChunkStreaming && opt.EnableBiomeGenerationScaffold && catalog.Count > 0)
        {
            var templates = TemplateAssetCatalog.LoadFromAssetsVfs();
            var stamps = StampAssetCatalog.LoadFromAssetsVfs();
            _contentLogger.LogInfo($"Loaded {templates.Templates.Count} terrain templates");
            _contentLogger.LogInfo($"Loaded {stamps.Stamps.Count} stamps");
            BiomeMacroWorld.ActiveStampCatalog = stamps;
            streamer.ConfigureStreamingWorld(catalog, templates, opt.BiomeSeed, chunkDepth, stamps);
            _worldLogger.LogInfo(
                $"Seed: {opt.BiomeSeed}, height: {OctreeBiomeTerrainGenerator.WorldHeight}, " +
                $"sea level: {OctreeBiomeTerrainGenerator.SeaLevel:F1}, chunk size: {chunkRes}");
            _streamingLogger.LogInfo($"Multi-chunk streaming enabled (loadRadius={opt.LoadRadius}, chunkDepth={chunkDepth})");
            _physicsLogger.LogInfo("Octree collision enabled");
        }
        else if (opt.EnableBiomeGenerationScaffold && catalog.Count > 0)
        {
            _worldLogger.LogInfo($"Seed: {opt.BiomeSeed}, height: {opt.WorldHeight}, chunk size: {chunkRes}");
            _streamingLogger.LogInfo($"Single-chunk biome scaffold enabled (depth={opt.GenerationDepth})");
            _physicsLogger.LogInfo("Octree collision enabled");
            _ = streamer.RequestGenerateBiomeTerrainAsync(
                catalog,
                new OctreeBiomeGenerationSettings
                {
                    Seed = opt.BiomeSeed,
                    TargetDepth = opt.GenerationDepth,
                    OriginX = opt.GenerationOriginX,
                    OriginY = opt.GenerationOriginY,
                    OriginZ = opt.GenerationOriginZ,
                    TerrainQuantizationLevel = opt.TerrainQuantizationLevel,
                });
        }
        else
        {
            _worldLogger.LogInfo(
                $"Seed: {opt.BiomeSeed}, height: {OctreeBiomeTerrainGenerator.WorldHeight}, " +
                $"chunk size: {chunkRes}");
            _streamingLogger.LogInfo("Procedural terrain generation disabled (empty/Lua-managed world)");
            _physicsLogger.LogInfo("Octree collision enabled");
        }

        BindWorldLuaHelpers(lua, streamer);
        return new DefaultWorldRuntime(streamer);
    }

    [LuaBindingGroup("World")]
    [LuaBinding("World.GetTerrainHeight", "x:number;z:number", "number", "get terrain height.")]
    [LuaBinding("World.GetHeight", "", "integer", "get height.")]
    [LuaBinding("World.GetSeaLevel", "", "number", "get sea level.")]
    [LuaBinding("World.GetActiveChunkCount", "", "integer", "get active chunk count.")]
    [LuaBinding("World.GetTriangleCount", "", "integer", "get triangle count.")]
    [LuaBinding("World.GetRenderDistance", "", "integer", "get render distance.")]
    [LuaBinding("World.SetRenderDistance", "radius:integer", "void", "set render distance.")]
    [LuaBinding("World.GetDrawCallCount", "", "integer", "get draw call count.")]
    [LuaBinding("World.GetAtlasTileCount", "", "integer", "get atlas tile count.")]
    [LuaBinding("World.SetMaterialTint", "mat:string;r:integer;g:integer;b:integer", "void", "set material tint.")]
    [LuaBinding("World.ClearMaterialTint", "mat:string", "void", "clear material tint.")]
    [LuaBinding("World.IsChunkLoaded", "x:number;y:number;z:number", "boolean", "check whether the chunk containing the world position is active.")]
    [LuaBinding("World.GetWorldTime", "", "number", "get persistent world simulation time in seconds.")]
    [LuaBinding("World.SetWorldTime", "seconds:number", "void", "set persistent world simulation time in seconds.")]
    [LuaBinding("World.GetOfflineElapsedSeconds", "", "number", "get raw wall-clock seconds elapsed between the last world save and load.")]
    [LuaBinding("World.GetAppliedOfflineCatchupSeconds", "", "number", "get clamped offline catch-up seconds automatically added to world time on load.")]
    [LuaBinding("World.OnChunkLoaded", "fn:function", "function", "subscribe to chunk load callbacks (cx, cy, cz) -> unsubscribe.")]
    [LuaBinding("World.OnChunkUnloaded", "fn:function", "function", "subscribe to chunk unload callbacks (cx, cy, cz) -> unsubscribe.")]
    [LuaBinding("World.Anchors.Set", "id:string;x:number;y:number;z:number;radiusChunks?:integer;opts?:table", "table", "create or update a named streaming chunkloader anchor.")]
    [LuaBinding("World.Anchors.Remove", "id:string", "boolean", "remove a streaming anchor by id.")]
    [LuaBinding("World.Anchors.Clear", "owner?:string", "integer", "clear streaming anchors, optionally filtered by owner.")]
    [LuaBinding("World.Anchors.Has", "id:string", "boolean", "check whether a streaming anchor exists.")]
    [LuaBinding("World.Anchors.Get", "id:string", "table|nil", "get details for a streaming anchor.")]
    [LuaBinding("World.Anchors.List", "", "table[]", "list active streaming anchors.")]
    private static void BindWorldLuaHelpers(LuaState lua, OctreeChunkStreamer streamer)
    {
        lua.RegisterFunction("World.GetTerrainHeight", new Func<float, float, float>((x, z) =>
            streamer.SampleTerrainHeightAt(x, z)));
        lua.RegisterFunction("World.GetHeight", new Func<int>(() =>
            OctreeBiomeTerrainGenerator.WorldHeight));
        lua.RegisterFunction("World.GetSeaLevel", new Func<float>(() =>
            OctreeBiomeTerrainGenerator.SeaLevel));
        lua.RegisterFunction("World.GetActiveChunkCount", new Func<int>(() =>
            streamer.ActiveChunkCount));
        lua.RegisterFunction("World.GetTriangleCount", new Func<int>(() =>
            streamer.LoadedTriangleCount));
        lua.RegisterFunction("World.GetRenderDistance", new Func<int>(() =>
            streamer.LoadRadius));
        lua.RegisterFunction("World.SetRenderDistance", new Action<int>(radius =>
            streamer.LoadRadius = Math.Clamp(radius, 2, 24)));
        lua.RegisterFunction("World.GetDrawCallCount", new Func<int>(() =>
            streamer.VisibleDrawCallCount));
        lua.RegisterFunction("World.GetAtlasTileCount", new Func<int>(() =>
            streamer.AtlasTileCount));
        lua.RegisterFunction("World.SetMaterialTint", new Action<string, int, int, int>((mat, r, g, b) =>
            streamer.SetMaterialVertexColorOverride(mat, new Color(
                Math.Clamp(r, 0, 255),
                Math.Clamp(g, 0, 255),
                Math.Clamp(b, 0, 255),
                255))));
        lua.RegisterFunction("World.ClearMaterialTint", new Action<string>(mat =>
            streamer.ClearMaterialVertexColorOverride(mat)));

        lua.RegisterFunction("World.IsChunkLoaded", new Func<float, float, float, bool>((x, y, z) =>
            float.IsFinite(x) && float.IsFinite(y) && float.IsFinite(z)
            && streamer.IsChunkActiveAt(new Vector3(x, y, z))));
        lua.RegisterFunction("World.GetWorldTime", new Func<double>(() => streamer.WorldTimeSeconds));
        lua.RegisterFunction("World.SetWorldTime", new Action<double>(seconds =>
        {
            if (double.IsFinite(seconds) && seconds >= 0.0)
                streamer.WorldTimeSeconds = seconds;
        }));
        lua.RegisterFunction("World.GetOfflineElapsedSeconds", new Func<double>(() => streamer.OfflineElapsedSeconds));
        lua.RegisterFunction("World.GetAppliedOfflineCatchupSeconds", new Func<double>(() => streamer.AppliedOfflineCatchupSeconds));

        lua.RegisterFunction("World.OnChunkLoaded", new Func<DynValue, DynValue>(fn =>
        {
            if (fn.Type != DataType.Function || fn.Function is null)
                throw new ScriptRuntimeException("World.OnChunkLoaded requires a function callback.");
            Action<OctreeChunkCoord> handler = coord =>
            {
                try { fn.Function.Call(coord.X, coord.Y, coord.Z); }
                catch (Exception ex) { new Logger("World").LogError($"OnChunkLoaded callback failed: {ex.Message}"); }
            };
            streamer.OnChunkLoaded += handler;
            bool unsubscribed = false;
            return DynValue.NewCallback((_, _) =>
            {
                if (!unsubscribed)
                {
                    unsubscribed = true;
                    streamer.OnChunkLoaded -= handler;
                }
                return DynValue.True;
            });
        }));

        lua.RegisterFunction("World.OnChunkUnloaded", new Func<DynValue, DynValue>(fn =>
        {
            if (fn.Type != DataType.Function || fn.Function is null)
                throw new ScriptRuntimeException("World.OnChunkUnloaded requires a function callback.");
            Action<OctreeChunkCoord> handler = coord =>
            {
                try { fn.Function.Call(coord.X, coord.Y, coord.Z); }
                catch (Exception ex) { new Logger("World").LogError($"OnChunkUnloaded callback failed: {ex.Message}"); }
            };
            streamer.OnChunkUnloaded += handler;
            bool unsubscribed = false;
            return DynValue.NewCallback((_, _) =>
            {
                if (!unsubscribed)
                {
                    unsubscribed = true;
                    streamer.OnChunkUnloaded -= handler;
                }
                return DynValue.True;
            });
        }));

        static Table AnchorToLuaTable(LuaState luaState, StreamingAnchor a)
        {
            var t = luaState.CreateTable();
            t["id"] = a.Id;
            t["x"] = a.Position.X;
            t["y"] = a.Position.Y;
            t["z"] = a.Position.Z;
            t["radius"] = a.RadiusChunks;
            t["owner"] = a.Owner;
            t["persist"] = a.Persist;
            return t;
        }

        lua.RegisterFunction("World.Anchors.Set", new Func<string, float, float, float, DynValue, DynValue, DynValue>((id, x, y, z, radiusArg, optsArg) =>
        {
            int radius = radiusArg.Type == DataType.Number && double.IsFinite(radiusArg.Number)
                ? (int)Math.Round(radiusArg.Number)
                : 1;
            string owner = "script";
            bool persist = false;
            if (optsArg.Type == DataType.Table && optsArg.Table is { } optsTbl)
            {
                var ov = optsTbl.Get("owner");
                if (ov.Type == DataType.String && !string.IsNullOrWhiteSpace(ov.String))
                    owner = ov.String;
                var pv = optsTbl.Get("persist");
                if (pv.Type == DataType.Boolean)
                    persist = pv.Boolean;
            }
            var created = streamer.SetAnchor(id, new Vector3(x, y, z), radius, owner, persist);
            return DynValue.NewTable(AnchorToLuaTable(lua, created));
        }));

        lua.RegisterFunction("World.Anchors.Remove", new Func<string, bool>(id =>
            streamer.RemoveAnchor(id)));
        lua.RegisterFunction("World.Anchors.Clear", new Func<DynValue, int>(ownerArg =>
            streamer.ClearAnchors(ownerArg.Type == DataType.String ? ownerArg.String : null)));
        lua.RegisterFunction("World.Anchors.Has", new Func<string, bool>(id =>
            streamer.TryGetAnchor(id, out _)));
        lua.RegisterFunction("World.Anchors.Get", new Func<string, DynValue>(id =>
            streamer.TryGetAnchor(id, out var found)
                ? DynValue.NewTable(AnchorToLuaTable(lua, found))
                : DynValue.Nil));
        lua.RegisterFunction("World.Anchors.List", new Func<DynValue>(() =>
        {
            var anchors = streamer.GetAnchors();
            var tbl = lua.CreateTable();
            for (int i = 0; i < anchors.Count; i++)
                tbl[i + 1] = AnchorToLuaTable(lua, anchors[i]);
            return DynValue.NewTable(tbl);
        }));
    }

    private sealed class DefaultWorldRuntime(OctreeChunkStreamer streamer) : IWorldRuntime
    {
        public Node RootNode { get; } = streamer;

        public void SetFocusPosition(Vector3 focusPosition)
        {
            streamer.FocusPosition = focusPosition;
        }

        public void SetMaterialVertexColorOverride(string materialId, Color color)
        {
            streamer.SetMaterialVertexColorOverride(materialId, color);
        }

        public void ClearMaterialVertexColorOverride(string materialId)
        {
            streamer.ClearMaterialVertexColorOverride(materialId);
        }
    }
}
