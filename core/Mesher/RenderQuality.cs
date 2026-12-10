using LunarRay.Core.World;

namespace LunarRay.Core.Mesher;

/// <summary>
/// Immutable quality for one render/mesh operation. Every mesh job captures its own value; the
/// tessellation scale is never read from a shared static. <see cref="QuantizationLevel"/> is the
/// requested octree snapshot level (owned and clamped by <see cref="OctreeQuantizer"/>);
/// <see cref="TessellationScale"/> multiplies the base surface tessellation for this job.
/// </summary>
public readonly record struct RenderQuality(int QuantizationLevel, float TessellationScale)
{
    public static RenderQuality Default => new(0, 1.0f);

    public int EffectiveQuantizationLevel => OctreeQuantizer.ClampLevel(QuantizationLevel);

    public float EffectiveTessellationScale =>
        float.IsFinite(TessellationScale) ? Math.Clamp(TessellationScale, 0.1f, 2.0f) : 1.0f;
}
