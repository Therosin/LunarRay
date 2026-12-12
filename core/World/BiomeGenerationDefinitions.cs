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

using YamlDotNet.Serialization;

namespace LunarRay.Core.World;

public sealed class BiomeAssetDefinition
{
    public string Name { get; init; } = "Plains";
    public string Category { get; init; } = "Temperate";
    public string Material { get; init; } = "grass";
    public bool RelativeToSeaLevel { get; init; }
    public BiomeTerrainProfile Terrain { get; init; } = new();
    public int MacroGridSize { get; init; } = 128;
    public int BiomeRegionWorldSize { get; init; } = 256;
    public int MacroSmoothPasses { get; init; } = 3;
    public float MacroWarpStrength { get; init; } = 8.5f;
    public int TemplateScatterCount { get; init; } = 6;
    public List<string> TemplateCategories { get; init; } = [];
    public List<string> Templates { get; init; } = [];
    public List<string> StampCategories { get; init; } = [];
    public List<string> Stamps { get; init; } = [];
    public Dictionary<string, float> SymbolHeights { get; init; } = new(StringComparer.Ordinal);
    public List<BiomeRuleDefinition> Rules { get; init; } = [];
    public List<BiomeSurfaceLayerDefinition> SurfaceLayers { get; init; } = [];
    public List<BiomePropScatterDefinition> Props { get; init; } = [];
    public BiomeCaveSettings Caves { get; init; } = new();
}

/// <summary>
/// Per-biome cave and aquifer generation settings.
/// Biomes opt in via <see cref="Enabled"/>; when disabled, no caves are seeded or carved in that biome.
/// </summary>
public sealed class BiomeCaveSettings
{
    public bool Enabled { get; init; } = false;
    public float Density { get; init; } = 0.55f;
    public float MinY { get; init; } = 4f;
    public float MinDepthBelowSurface { get; init; } = 4f;
    public float SurfaceOpeningChance { get; init; } = 0.25f;
    public float CheeseStrength { get; init; } = 0.55f;
    public float SpaghettiStrength { get; init; } = 0.70f;
    public float NoodleStrength { get; init; } = 0.45f;
    public float AquiferChance { get; init; } = 0.22f;
    public bool AllowLava { get; init; } = false;
    public float LavaMaxY { get; init; } = 18f;
}

/// <summary>
/// Deterministic per-biome voxel prop scatter rule (e.g. stylized AssetStudio trees, boulders, cairns).
/// Untouched props serialize zero bytes; persistence stores only harvested/modified delta overrides.
/// </summary>
public sealed class BiomePropScatterDefinition
{
    public string Id { get; init; } = string.Empty;
    public string Model { get; init; } = string.Empty;
    public float Density { get; init; } = 0.25f;
    public float MinHeight { get; init; } = 1.8f;
    public float MaxHeight { get; init; } = 140f;
    public float MaxSlope { get; init; } = 0.65f;
    public float VoxelScale { get; init; } = 0.72f;
    public float ScaleMin { get; init; } = 0.85f;
    public float ScaleMax { get; init; } = 1.25f;
    public float MinSpacing { get; init; } = 6.5f;
    public bool RandomYaw { get; init; } = true;
}

/// <summary>
/// CryEngine-style terrain surface painting rule evaluated in priority order.
/// Constrains where a block/cover may appear by elevation band, slope band, and smooth noise mask.
/// </summary>
public sealed class BiomeSurfaceLayerDefinition
{
    public string Block { get; init; } = "dirt";
    public string? Cover { get; init; }
    public float? MinHeight { get; init; }
    public float? MaxHeight { get; init; }
    public float? MinSlope { get; init; }
    public float? MaxSlope { get; init; }
    public float NoiseJitter { get; init; } = 0f;
    public float? NoiseMin { get; init; }
    public float? NoiseMax { get; init; }
    public float NoiseScale { get; init; } = 24f;
    public bool AllowOres { get; init; }
    public List<string> StrataBlocks { get; init; } = [];
}

public sealed class BiomeTerrainProfile
{
    public float BaseHeight { get; init; } = 8f;
    public float Relief { get; init; } = 2f;
    public float Frequency { get; init; } = 0.02f;
    public int Octaves { get; init; } = 4;
    public float Persistence { get; init; } = 0.5f;
    public float Lacunarity { get; init; } = 2f;
    public float RidgeStrength { get; init; } = 0f;
    public int TerraceSteps { get; init; } = 0;

    // Plain-English authoring aliases (optional; automatically mapped when specified)
    public float FeatureWidth { get; init; } = 0f;      // e.g. 80 blocks -> overrides frequency (1 / featureWidth)
    public float Roughness { get; init; } = -1f;        // 0..1 -> maps to persistence (0.30..0.68)
    public float RidgeSharpness { get; init; } = -1f;   // 0..1 -> overrides ridgeStrength
    public int Terraces { get; init; } = 0;             // alias for terraceSteps

    public float EffectiveFrequency => FeatureWidth > 1f ? (1f / FeatureWidth) : Frequency;
    public float EffectivePersistence => Roughness >= 0f ? (0.30f + (Math.Clamp(Roughness, 0f, 1f) * 0.38f)) : Persistence;
    public float EffectiveRidgeStrength => RidgeSharpness >= 0f ? Math.Clamp(RidgeSharpness, 0f, 1f) : RidgeStrength;
    public int EffectiveTerraceSteps => Terraces > 1 ? Terraces : TerraceSteps;
}

public sealed class BiomeRuleDefinition
{
    public string Type { get; init; } = string.Empty;
    public float Height { get; init; }
    public float Amplitude { get; init; }
    public float Frequency { get; init; }
    public float Width { get; init; }
    public float Depth { get; init; }
}

public sealed class OctreeBiomeGenerationSettings
{
    public int Seed { get; init; } = 183694;
    public int TargetDepth { get; init; } = 4;
    public int OriginX { get; init; }
    public int OriginY { get; init; }
    public int OriginZ { get; init; }

    /// <summary>
    /// Intentional vertical terrain quantum in world units applied before octree construction and
    /// collapse. 0 keeps the existing 1/32 alignment. Values such as 1.0 deliberately trade surface
    /// detail for larger representable leaves; this is an explicit world-quality choice.
    /// </summary>
    public float TerrainQuantizationLevel { get; init; }

    /// <summary>Bounded heightfield cleanup before octree construction (see CleanupTerrainGeometry).</summary>
    public bool GeometryCleanup { get; init; } = true;

    /// <summary>Cleanup tolerance multiplier. 0 disables the pass.</summary>
    public float GeometryCleanupStrength { get; init; } = 1f;
}

public sealed record OctreeBiomeGenerationResult(
    IReadOnlyList<IOctreeEditCommand> Commands,
    string StateHash,
    int AppliedCommandCount);

public sealed class TemplateAssetDefinition
{
    public string Name { get; init; } = "Template";
    public string Description { get; init; } = string.Empty;
    public string Category { get; init; } = "Temperate";
    public TemplateOptions Options { get; init; } = new();
    public TemplateGeneratorConfig Generator { get; init; } = new();
    public TemplateCaveHint Caves { get; init; } = new();
    public string TemplateGrid { get; init; } = string.Empty;
}

public sealed class TemplateCaveHint
{
    public bool AllowSeeds { get; init; } = true;
    public bool SuppressCaves { get; init; } = false;
    public float SeedWeight { get; init; } = 1.0f;
    public bool PreferSurfaceOpening { get; init; } = false;
}

public sealed class TemplateOptions
{
    public int Size { get; init; } = 32;
    public float Weight { get; init; } = 1f;
}

public sealed class TemplateGeneratorConfig
{
    public bool ForceOceanGeneration { get; init; }
    public List<TemplateGeneratorOverride> Overrides { get; init; } = [];
}

public sealed class TemplateGeneratorOverride
{
    public string Type { get; init; } = string.Empty;
    [YamlMember(Alias = "minDensity", ApplyNamingConventions = false)]
    public float? MinDensity { get; init; }
    [YamlMember(Alias = "maxDensity", ApplyNamingConventions = false)]
    public float? MaxDensity { get; init; }
    [YamlMember(Alias = "minHeight", ApplyNamingConventions = false)]
    public float? MinHeight { get; init; }
    [YamlMember(Alias = "maxHeight", ApplyNamingConventions = false)]
    public float? MaxHeight { get; init; }
    [YamlMember(Alias = "minRelief", ApplyNamingConventions = false)]
    public float? MinRelief { get; init; }
    [YamlMember(Alias = "maxRelief", ApplyNamingConventions = false)]
    public float? MaxRelief { get; init; }
}
