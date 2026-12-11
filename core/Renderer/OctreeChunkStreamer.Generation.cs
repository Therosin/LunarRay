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

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using LunarRay.Assets;
using LunarRay.Core;
using LunarRay.Core.World.Content;
using LunarRay.Core.World.Streaming;
using LunarRay;
using Raylib_cs;
using LunarRay.Core.World;

namespace LunarRay.Core.Renderer;

public sealed partial class OctreeChunkStreamer : Node
{
    // ==================== Procedural Generation & Terrain Sampling ====================

    public float SampleTerrainHeightAt(float worldX, float worldZ)
    {
        if (_streamBiomeCatalog is not null && _streamTemplateCatalog is not null)
        {
            return BiomeMacroWorld.SampleTerrain(
                worldX,
                worldZ,
                _streamWorldSeed,
                BiomeProvider,
                _streamBiomeCatalog,
                _streamTemplateCatalog,
                _streamStampCatalog).Height;
        }

        return OctreeBiomeTerrainGenerator.SeaLevel + 2f;
    }

    public void SampleTerrainSurfaceAt(float worldX, float worldZ, out float height, out float slope, out string biomeName)
    {
        biomeName = BiomeProvider.GetBiomeAt(worldX, worldZ);
        height = SampleTerrainHeightAt(worldX, worldZ);
        slope = SampleTerrainSlopeAt(worldX, worldZ);
    }

    internal float SampleTerrainSlopeAt(float worldX, float worldZ)
    {
        float hx = SampleTerrainHeightAt(worldX + 1f, worldZ) - SampleTerrainHeightAt(worldX - 1f, worldZ);
        float hz = SampleTerrainHeightAt(worldX, worldZ + 1f) - SampleTerrainHeightAt(worldX, worldZ - 1f);
        return MathF.Sqrt((hx * hx) + (hz * hz)) * 0.5f;
    }

    private void ApplyWorldGenerationConfigLocked(WorldStartupOptions options)
    {
        int chunkDepth = Math.Clamp(options.ChunkDepth, 2, 6);
        int chunkRes = 1 << chunkDepth;
        int normalizedHeight = GameBootConfig.NormalizeWorldHeight(options.WorldHeight, chunkRes);
        float seaLevel = Math.Clamp(
            options.SeaLevel ?? GameBootConfig.ComputeDefaultSeaLevel(normalizedHeight),
            4f,
            normalizedHeight - 32f);

        OctreeBiomeTerrainGenerator.ConfigureWorldScale(normalizedHeight, seaLevel);

        string[] activeBiomes = options.Biomes is { Length: > 0 }
            ? options.Biomes
            : (_streamBiomeCatalog is { Count: > 0 }
                ? _streamBiomeCatalog.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray()
                : ["Plains", "Highlands", "Islands"]);

        IBiomeProvider newProvider = options.UseOrganicBiomeBlending
            ? new OrganicBiomeProvider(
                activeBiomes,
                cellSize: Math.Clamp(options.BiomeRegionSize, 64, 1024),
                seed: options.BiomeSeed)
            : new RegionGridBiomeProvider(
                activeBiomes,
                regionSize: Math.Clamp(options.BiomeRegionSize, 64, 1024),
                seed: options.BiomeSeed);

        BiomeProvider = newProvider;
        BiomeLuaBinder.SetProvider(newProvider);

        _streamWorldSeed = options.BiomeSeed;
        _streamTerrainQuantization = options.TerrainQuantizationLevel;
        _streamChunkDepth = chunkDepth;
        ChunkResolution = chunkRes;
        MaxStreamChunkY = Math.Max(3, (normalizedHeight / chunkRes) - 1);
        EditableWorld.SetWorldBounds(Vector3.Zero, ChunkWorldSize);
    }

    // ==================== Standalone Generation API (Phase 2 compatibility) ====================

    public OctreeBiomeGenerationResult GenerateBiomeTerrain(
        IReadOnlyDictionary<string, BiomeAssetDefinition> biomeCatalog,
        OctreeBiomeGenerationSettings settings)
    {
        var result = OctreeBiomeTerrainGenerator.GenerateIntoWorld(
            EditableWorld,
            BiomeProvider,
            biomeCatalog,
            settings);

        LastGenerationHash = result.StateHash;
        LastGenerationAppliedCommandCount = result.AppliedCommandCount;
        _replicationRootRevision++;
        return result;
    }

    public bool RequestGenerateBiomeTerrainAsync(
        IReadOnlyDictionary<string, BiomeAssetDefinition> biomeCatalog,
        OctreeBiomeGenerationSettings settings)
    {
        if (biomeCatalog is null || biomeCatalog.Count == 0)
            return false;

        if (Interlocked.CompareExchange(ref _generationJobQueued, 1, 0) != 0)
            return false;

        var catalogCopy = CloneBiomeCatalog(biomeCatalog);
        var templates = TemplateAssetCatalog.LoadFromAssetsVfs();
        var settingsCopy = new OctreeBiomeGenerationSettings
        {
            Seed = settings.Seed,
            TargetDepth = settings.TargetDepth,
            OriginX = settings.OriginX,
            OriginY = settings.OriginY,
            OriginZ = settings.OriginZ,
            // The asynchronous path must generate under the same policy as the synchronous one;
            // omitting these restored the defaults and silently re-enabled cleanup.
            TerrainQuantizationLevel = settings.TerrainQuantizationLevel,
            GeometryCleanup = settings.GeometryCleanup,
            GeometryCleanupStrength = settings.GeometryCleanupStrength,
        };

        var provider = BiomeProvider;
        TaskManager.EnqueueBackground(() =>
        {
            try
            {
                var tempWorld = new EditableOctreeWorld(OctreeCellState.Empty);
                tempWorld.SetWorldBounds(
                    new Vector3(settingsCopy.OriginX, settingsCopy.OriginY, settingsCopy.OriginZ),
                    1 << settingsCopy.TargetDepth);
                var result = OctreeBiomeTerrainGenerator.GenerateIntoWorld(
                    tempWorld,
                    provider,
                    catalogCopy,
                    settingsCopy,
                    includeCommands: false,
                    preloadedTemplates: templates);
                _pendingGenerationResults.Enqueue(new PendingGenerationResult(
                    tempWorld.Root.CloneDeep(),
                    result.StateHash,
                    result.AppliedCommandCount));
            }
            catch (Exception ex)
            {
                _logger.LogError($"Async biome generation failed: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _generationJobQueued, 0);
            }
        });

        return true;
    }

    internal bool IsSurfaceCarvedByCave(float worldX, float surfaceY, float worldZ)
    {
        if (_streamBiomeCatalog is null || _streamBiomeCatalog.Count == 0 || _streamTemplateCatalog is null)
            return false;

        float sampleX = MathF.Floor(worldX) + 0.5f;
        float sampleY = MathF.Max(0.5f, MathF.Floor(surfaceY) - 0.5f);
        float sampleZ = MathF.Floor(worldZ) + 0.5f;
        return CaveMacroWorld.EvaluateCave(
            sampleX,
            sampleY,
            sampleZ,
            surfaceY,
            _streamWorldSeed,
            BiomeProvider,
            _streamBiomeCatalog,
            _streamTemplateCatalog,
            _streamStampCatalog).IsCarved;
    }

    private void PumpGenerationApply()
    {
        if (!_pendingGenerationResults.TryDequeue(out var pending))
            return;

        EditableWorld.Root.OverwriteFrom(pending.RootSnapshot);

        var finalHash = EditableWorld.ComputeDeterministicStateHash();
        if (!string.Equals(finalHash, pending.ExpectedHash, StringComparison.Ordinal))
        {
            _logger.LogWarning($"Async generation hash mismatch: expected={pending.ExpectedHash} actual={finalHash}");
        }

        LastGenerationHash = finalHash;
        LastGenerationAppliedCommandCount = pending.AppliedCommandCount;
        _replicationRootRevision++;
    }

    private static Dictionary<string, BiomeAssetDefinition> CloneBiomeCatalog(IReadOnlyDictionary<string, BiomeAssetDefinition> biomeCatalog)
    {
        return biomeCatalog.ToDictionary(
            static kv => kv.Key,
            static kv => new BiomeAssetDefinition
            {
                Name = kv.Value.Name,
                Category = kv.Value.Category,
                Material = kv.Value.Material,
                RelativeToSeaLevel = kv.Value.RelativeToSeaLevel,
                Terrain = kv.Value.Terrain is null ? new BiomeTerrainProfile() : new BiomeTerrainProfile
                {
                    BaseHeight = kv.Value.Terrain.BaseHeight,
                    Relief = kv.Value.Terrain.Relief,
                    Frequency = kv.Value.Terrain.Frequency,
                    Octaves = kv.Value.Terrain.Octaves,
                    Persistence = kv.Value.Terrain.Persistence,
                    Lacunarity = kv.Value.Terrain.Lacunarity,
                    RidgeStrength = kv.Value.Terrain.RidgeStrength,
                    TerraceSteps = kv.Value.Terrain.TerraceSteps,
                    FeatureWidth = kv.Value.Terrain.FeatureWidth,
                    Roughness = kv.Value.Terrain.Roughness,
                    RidgeSharpness = kv.Value.Terrain.RidgeSharpness,
                    Terraces = kv.Value.Terrain.Terraces,
                },
                MacroGridSize = kv.Value.MacroGridSize,
                BiomeRegionWorldSize = kv.Value.BiomeRegionWorldSize,
                MacroSmoothPasses = kv.Value.MacroSmoothPasses,
                MacroWarpStrength = kv.Value.MacroWarpStrength,
                TemplateScatterCount = kv.Value.TemplateScatterCount,
                TemplateCategories = kv.Value.TemplateCategories?.ToList() ?? [],
                Templates = kv.Value.Templates?.ToList() ?? [],
                StampCategories = kv.Value.StampCategories?.ToList() ?? [],
                Stamps = kv.Value.Stamps?.ToList() ?? [],
                SymbolHeights = kv.Value.SymbolHeights is null
                    ? new Dictionary<string, float>(StringComparer.Ordinal)
                    : new Dictionary<string, float>(kv.Value.SymbolHeights, StringComparer.Ordinal),
                Rules = kv.Value.Rules?.Select(static r => new BiomeRuleDefinition
                {
                    Type = r.Type,
                    Height = r.Height,
                    Amplitude = r.Amplitude,
                    Frequency = r.Frequency,
                    Width = r.Width,
                    Depth = r.Depth,
                }).ToList() ?? [],
                SurfaceLayers = kv.Value.SurfaceLayers?.Select(static l => new BiomeSurfaceLayerDefinition
                {
                    Block = l.Block,
                    Cover = l.Cover,
                    MinHeight = l.MinHeight,
                    MaxHeight = l.MaxHeight,
                    MinSlope = l.MinSlope,
                    MaxSlope = l.MaxSlope,
                    NoiseJitter = l.NoiseJitter,
                    NoiseMin = l.NoiseMin,
                    NoiseMax = l.NoiseMax,
                    NoiseScale = l.NoiseScale,
                    AllowOres = l.AllowOres,
                    StrataBlocks = l.StrataBlocks?.ToList() ?? [],
                }).ToList() ?? [],
                Props = kv.Value.Props?.Select(static p => new BiomePropScatterDefinition
                {
                    Id = p.Id,
                    Model = p.Model,
                    Density = p.Density,
                    MinHeight = p.MinHeight,
                    MaxHeight = p.MaxHeight,
                    MaxSlope = p.MaxSlope,
                    VoxelScale = p.VoxelScale,
                    ScaleMin = p.ScaleMin,
                    ScaleMax = p.ScaleMax,
                    MinSpacing = p.MinSpacing,
                    RandomYaw = p.RandomYaw,
                }).ToList() ?? [],
                Caves = kv.Value.Caves is null
                    ? new BiomeCaveSettings()
                    : new BiomeCaveSettings
                    {
                        Enabled = kv.Value.Caves.Enabled,
                        Density = kv.Value.Caves.Density,
                        MinY = kv.Value.Caves.MinY,
                        MinDepthBelowSurface = kv.Value.Caves.MinDepthBelowSurface,
                        SurfaceOpeningChance = kv.Value.Caves.SurfaceOpeningChance,
                        CheeseStrength = kv.Value.Caves.CheeseStrength,
                        SpaghettiStrength = kv.Value.Caves.SpaghettiStrength,
                        NoodleStrength = kv.Value.Caves.NoodleStrength,
                        AquiferChance = kv.Value.Caves.AquiferChance,
                        AllowLava = kv.Value.Caves.AllowLava,
                        LavaMaxY = kv.Value.Caves.LavaMaxY,
                    },
            },
            StringComparer.Ordinal);
    }

    private sealed record PendingGenerationResult(
        EditableOctreeNode RootSnapshot,
        string ExpectedHash,
        int AppliedCommandCount);

}
