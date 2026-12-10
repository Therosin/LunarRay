namespace LunarRay.Core.Renderer;

// Settings-facing factories. Kept separate from the policy core so headless meshing tests can
// compile the policy without the engine configuration/Tomlyn dependency graph.
public sealed partial class LodManager
{
    /// <summary>Builds the policy from resolved engine settings.</summary>
    public static LodManager FromSettings(EngineSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var lod = settings.Lod;
        var terrain = settings.TerrainRendering;
        var manager = new LodManager(lod.Enabled, lod.Bands, lod.HysteresisWorldUnits,
            terrain.MinimumQuantizationLevel, terrain.BaseTessellationScale,
            settings.ResolveQualityProfile());
        manager.ApplyEnvironmentOverrides();
        return manager;
    }

    /// <summary>Fallback policy for callers that do not load engine settings (tools, probes).</summary>
    public static LodManager CreateDefault(bool enabled, float baseTessellationScale)
    {
        var manager = new LodManager(enabled, EngineSettings.DefaultLodBands, 16f, 0,
            baseTessellationScale, NeutralProfile);
        manager.ApplyEnvironmentOverrides();
        return manager;
    }
}
