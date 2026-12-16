namespace LunarRay.Core.Renderer;

/// <summary>
/// Owner-thread render-product budgets. These bound work and retained memory without changing
/// what is rendered: active coverage is always one published representation per demanded chunk.
/// </summary>
/// <param name="QuantizedCacheBytes">
/// Memory budget for the shared quantized surface trees. Sized for the resident working set, not
/// the worker count.
/// </param>
/// <param name="CacheCpuBytes">CPU-byte budget for inactive cached representations.</param>
/// <param name="CacheGpuBytes">GPU-byte budget for inactive cached representations.</param>
/// <param name="MaxRepresentationsPerChunk">Safety cap on cached representations for one chunk.</param>
/// <param name="FoliageBuildsPerTick">Maximum foliage products composed per tick.</param>
/// <param name="DemandRefreshTicks">Backstop cadence for a full demand/rank refresh.</param>
internal readonly record struct TerrainRenderBudgets(
    long QuantizedCacheBytes,
    long CacheCpuBytes,
    long CacheGpuBytes,
    int MaxRepresentationsPerChunk,
    int FoliageBuildsPerTick,
    int DemandRefreshTicks)
{
    /// <summary>
    /// Safe defaults that trade memory for streaming on 16GB cards. The cache never prebuilds, so
    /// these only cap what was actually requested; measured working sets can tune them down
    /// without losing any coverage.
    /// </summary>
    internal static TerrainRenderBudgets Default => new(
        QuantizedCacheBytes: 96L * 1024 * 1024,
        CacheCpuBytes: 384L * 1024 * 1024,
        CacheGpuBytes: 512L * 1024 * 1024,
        MaxRepresentationsPerChunk: 6,
        FoliageBuildsPerTick: 4,
        DemandRefreshTicks: 60);
}
