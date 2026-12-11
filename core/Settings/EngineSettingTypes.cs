using Raylib_cs;

namespace LunarRay.Core;

/// <summary>Performance quality preset. <see cref="Medium"/> is the configured baseline (1.0).</summary>
public enum PerformancePreset
{
    Low,
    Medium,
    High,
    Custom,
}

/// <summary>
/// One configurable LOD band. Distances are world units; the band applies from its distance
/// up to the next band's distance. Quantization is clamped to OctreeQuantizer's supported range.
/// </summary>
public readonly record struct LodBand(float Distance, int QuantizationLevel, float TessellationScale);

/// <summary>
/// Resolved quality bias consumed by <c>LodManager</c>. Lower quality produces coarser meshes and
/// coarser snapshots (positive quantization offset), shorter full-detail distance, and lower
/// foliage/shadow cost. Authoritative data is never scaled by it.
/// </summary>
public readonly record struct PerformanceProfile(
    PerformancePreset Preset,
    float Multiplier,
    float TessellationScaleMultiplier,
    int QuantizationLevelOffset,
    float FullDetailDistanceScale,
    float FoliageDensityScale,
    float ShadowResolutionScale);

/// <summary>[performance] execution budgets plus the quality preset.</summary>
public readonly record struct PerformanceSettings(
    PerformancePreset Preset,
    float ConfiguredQualityMultiplier,
    float EffectiveQualityMultiplier,
    bool AdaptiveQualityEnabled,
    PerformanceProfile Profile,
    int ChunkLoadsPerTick,
    int ChunkUnloadsPerTick,
    int ChunkGpuUploadsPerTick,
    int ChunkGpuUnloadsPerTick,
    int ChunkBackgroundSchedulesPerTick,
    int MaxDirtyRemeshesPerFrame);

/// <summary>[world] authoritative world identity and residency configuration.</summary>
public readonly record struct WorldSettings(
    int Seed,
    int Height,
    int PlayerResidencyRadius,
    int UnloadHysteresisChunks);

/// <summary>[generation] procedural generation only. This is NOT render quantization.</summary>
public readonly record struct GenerationSettings(
    int BiomeRegionSize,
    bool OrganicBiomeBlending,
    float TerrainQuantizationLevel,
    bool GeometryCleanup = true,
    float GeometryCleanupStrength = 1.0f);

/// <summary>[rendering] general render properties.</summary>
public readonly record struct RenderingSettings(
    int RenderDistance,
    float FieldOfView,
    bool FrustumCulling,
    TextureFilter TextureFilter,
    bool GenerateMipmaps,
    bool ShowWater);

/// <summary>[rendering.terrain] render quantization floor and base surface tessellation.</summary>
public readonly record struct TerrainRenderSettings(
    int MinimumQuantizationLevel,
    float BaseTessellationScale,
    bool SmoothTerrainNormals,
    bool TerrainMacroVariation);

public readonly record struct FoliageSettings(bool Enabled, int DistanceChunks, float Density);

/// <summary>
/// [performance] bounded terrain render-product cache and scheduling budgets. Bytes are the
/// retained budgets for inactive products and derived quantized trees; the number of cached
/// representations per chunk and per-tick workloads are explicit caps so memory and CPU stay
/// bounded regardless of how the camera moves.
/// </summary>
public readonly record struct TerrainBudgetSettings(
    long CacheCpuBytes,
    long CacheGpuBytes,
    long QuantizedCacheBytes,
    int MaxRepresentationsPerChunk,
    int FoliageBuildsPerTick,
    int DemandRefreshTicks);

public readonly record struct PropsSettings(bool Enabled, float Distance);

public readonly record struct ShadowSettings(
    bool Enabled,
    int MapSize,
    float Distance,
    float Strength,
    int TerrainTaps);

public readonly record struct LightingSettings(
    bool ShaderEnabled,
    int MaxPointLights,
    float PointLightDistance);

/// <summary>[rendering.fog] render-distance fog (not the environmental height fog).</summary>
public readonly record struct FogSettings(bool Enabled, float StartRatio, float EndRatio);

/// <summary>[atmosphere] environmental time of day and height fog.</summary>
public readonly record struct AtmosphereSettings(
    float TimeOfDay,
    float TimeScale,
    float FogDensity,
    float FogHeightFalloff,
    float FogBaseHeight);

/// <summary>
/// [rendering.lod] policy data consumed by LodManager. <see cref="Bands"/>
/// is the distance policy; the legacy chunk-based fields are kept for compatibility.
/// </summary>
public readonly record struct LodSettings(
    bool Enabled,
    float HysteresisWorldUnits,
    IReadOnlyList<LodBand> Bands,
    int LegacyStartChunks,
    int LegacyStepChunks,
    int LegacyMaxLevel,
    float LegacyHysteresisChunks);
