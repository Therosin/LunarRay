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
using LunarRay.Lua;
using Raylib_cs;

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
    public int BiomeSeed { get; init; } = 1337;
    public int BiomeRegionSize { get; init; } = 256;

    public int WorldHeight { get; init; } = 256;
    public float? SeaLevel { get; init; }

    public int ChunkDepth { get; init; } = 4;
    public int ChunkResolution { get; init; } = 16;
    public float CellSize { get; init; } = 1f;
    public int LoadRadius { get; init; } = 10;
    public int MinStreamChunkY { get; init; } = 0;
    public int MaxStreamChunkY { get; init; } = 15;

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
    public IWorldRuntime Create(LuaState lua, WorldStartupOptions? options = null)
    {
        if (lua == null) throw new ArgumentNullException(nameof(lua));

        var opt = options ?? new WorldStartupOptions();
        var catalog = BiomeAssetCatalog.LoadFromAssetsVfs();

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

        if (catalog.Count > 0)
        {
            if (opt.EnableMultiChunkStreaming && opt.EnableBiomeGenerationScaffold)
            {
                var templates = TemplateAssetCatalog.LoadFromAssetsVfs();
                var stamps = StampAssetCatalog.LoadFromAssetsVfs();
                BiomeMacroWorld.ActiveStampCatalog = stamps;
                streamer.ConfigureStreamingWorld(catalog, templates, opt.BiomeSeed, chunkDepth, stamps);
            }
            else if (opt.EnableBiomeGenerationScaffold)
            {
                _ = streamer.RequestGenerateBiomeTerrainAsync(
                    catalog,
                    new OctreeBiomeGenerationSettings
                    {
                        Seed = opt.BiomeSeed,
                        TargetDepth = opt.GenerationDepth,
                        OriginX = opt.GenerationOriginX,
                        OriginY = opt.GenerationOriginY,
                        OriginZ = opt.GenerationOriginZ,
                    });
            }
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
