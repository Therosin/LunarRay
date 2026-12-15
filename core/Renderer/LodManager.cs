using System.Globalization;
using System.Numerics;
using LunarRay.Core.Mesher;
using LunarRay.Core.World;
using LunarRay.Core.World.Streaming;

namespace LunarRay.Core.Renderer;

/// <summary>Developer fixed-quality presets. <see cref="Normal"/> uses distance bands.</summary>
public enum LodDebugMode
{
    Normal = 0,
    Raw,
    Quantization1,
    Quantization2,
    Quantization4,
    TessellationCoarse,
    Combined,
    Custom,
}

/// <summary>
/// Distance-based render-quality policy for terrain chunks.
///
/// <para>
/// This class is policy only: it selects a <see cref="LodBand"/> from the configured thresholds,
/// applies the performance profile once, and returns an immutable <see cref="RenderQuality"/>.
/// It never generates, quantizes, meshes, uploads or streams authoritative data. Selection is based
/// on the distance to the chunk's spatial bounds (not its centre) and is independent of camera
/// rotation.
/// </para>
///
/// <para>
/// Hysteresis is per chunk: a chunk only becomes coarser once the distance passes the next band's
/// start by the configured margin, and only becomes finer once it falls below the current band's
/// start by the same margin. Without movement the selection is stable; threshold oscillation does
/// not trigger rebuilds.
/// </para>
/// </summary>
public sealed partial class LodManager
{
    private static readonly LodDebugMode[] CyclableModes =
    [
        LodDebugMode.Normal,
        LodDebugMode.Raw,
        LodDebugMode.Quantization1,
        LodDebugMode.Quantization2,
        LodDebugMode.Quantization4,
        LodDebugMode.TessellationCoarse,
        LodDebugMode.Combined,
    ];

    private readonly LodBand[] _bands;
    private readonly float[] _starts;
    private readonly float _hysteresis;
    private readonly int _minimumQuantization;
    private readonly float _baseTessellation;
    private readonly PerformanceProfile _profile;
    private readonly Dictionary<OctreeChunkCoord, int> _selected = [];
    private RenderQuality? _customQuality;
    private bool _enabled;

    public LodManager(bool enabled, IReadOnlyList<LodBand> bands, float hysteresisWorldUnits,
        int minimumQuantizationLevel, float baseTessellationScale, PerformanceProfile profile)
    {
        ArgumentNullException.ThrowIfNull(bands);

        _enabled = enabled;
        _hysteresis = Math.Clamp(hysteresisWorldUnits, 0f, 256f);
        _minimumQuantization = OctreeQuantizer.ClampLevel(minimumQuantizationLevel);
        _baseTessellation = float.IsFinite(baseTessellationScale)
            ? Math.Clamp(baseTessellationScale, 0.1f, 2.0f)
            : 1.0f;
        _profile = profile;

        _bands = bands.Count == 0 ? [new LodBand(0f, 0, 1f)] : new LodBand[bands.Count];
        for (int i = 0; i < _bands.Length && i < bands.Count; i++)
            _bands[i] = bands[i];
        Array.Sort(_bands, static (a, b) =>
        {
            int order = a.Distance.CompareTo(b.Distance);
            return order != 0 ? order : a.QuantizationLevel.CompareTo(b.QuantizationLevel);
        });
        _bands[0] = _bands[0] with { Distance = 0f };

        // The profile's detail-distance scale adjusts the configured thresholds; it never replaces
        // the user's distance bands or render distance.
        _starts = new float[_bands.Length];
        float distanceScale = float.IsFinite(profile.FullDetailDistanceScale)
            ? Math.Clamp(profile.FullDetailDistanceScale, 0.25f, 4f)
            : 1f;
        for (int i = 0; i < _bands.Length; i++)
            _starts[i] = MathF.Max(0f, _bands[i].Distance * distanceScale);
    }

    /// <summary>Neutral (medium) profile: every bias multiplier is 1.0.</summary>
    public static PerformanceProfile NeutralProfile { get; } = new(
        PerformancePreset.Medium, 1f, 1f, 0, 1f, 1f, 1f);

    /// <summary>Camera used for distance selection. Set before resolving a frame.</summary>
    public Vector3 CameraPosition { get; set; }

    /// <summary>Whether distance bands are applied. Disabling forces Q0 at the base tessellation.</summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value)
                return;
            _enabled = value;
            _selected.Clear();
        }
    }

    public RenderQuality? FixedQuality => _customQuality;
    public LodDebugMode DebugMode { get; private set; } = LodDebugMode.Normal;

    /// <summary>Resolves the immutable quality for one chunk. Owner-thread only.</summary>
    public RenderQuality Resolve(OctreeChunkCoord coord, MeshRegion region)
    {
        if (DebugMode != LodDebugMode.Normal)
            return ResolveFixed();

        if (!_enabled)
        {
            // LOD distance bands are off, but the performance preset and the configured minimum
            // render quantization still define a uniform effective quality. Medium (offset 0,
            // multiplier 1) leaves the configured values unchanged.
            int uniformLevel = Math.Clamp(
                _minimumQuantization + _profile.QuantizationLevelOffset,
                OctreeQuantizer.MinSupportedLevel,
                OctreeQuantizer.MaxSupportedLevel);
            float uniformTessellation = Math.Clamp(
                _profile.TessellationScaleMultiplier * _baseTessellation, 0.1f, 2.0f);
            return new RenderQuality(uniformLevel, uniformTessellation);
        }
        if (_bands.Length == 0)
            return new RenderQuality(0, _baseTessellation);

        float distance = DistanceToBounds(CameraPosition, region.Origin, region.Size);
        int band = SelectBand(coord, distance);
        var selected = _bands[band];

        // Configured baseline and profile are composed exactly once here.
        int level = Math.Clamp(
            selected.QuantizationLevel + _profile.QuantizationLevelOffset,
            _minimumQuantization,
            OctreeQuantizer.MaxSupportedLevel);
        float tessellation = Math.Clamp(
            selected.TessellationScale * _profile.TessellationScaleMultiplier * _baseTessellation,
            0.1f, 2.0f);
        return new RenderQuality(level, tessellation);
    }

    private RenderQuality ResolveFixed() => DebugMode switch
    {
        LodDebugMode.Raw => new RenderQuality(0, _baseTessellation),
        LodDebugMode.Quantization1 => new RenderQuality(1, _baseTessellation),
        LodDebugMode.Quantization2 => new RenderQuality(2, _baseTessellation),
        LodDebugMode.Quantization4 => new RenderQuality(4, _baseTessellation),
        LodDebugMode.TessellationCoarse => new RenderQuality(0, _baseTessellation * 0.5f),
        LodDebugMode.Combined => new RenderQuality(2, _baseTessellation * 0.5f),
        LodDebugMode.Custom => _customQuality ?? new RenderQuality(0, _baseTessellation),
        _ => new RenderQuality(0, _baseTessellation),
    };

    /// <summary>Cycles the developer fixed-quality presets. Uses the live render pipeline.</summary>
    public LodDebugMode CycleDebugMode()
    {
        int index = Array.IndexOf(CyclableModes, DebugMode);
        if (index < 0)
            DebugMode = LodDebugMode.Normal;
        else
            DebugMode = CyclableModes[(index + 1) % CyclableModes.Length];
        if (DebugMode == LodDebugMode.Normal)
            _customQuality = null;
        return DebugMode;
    }

    /// <summary>Pins an explicit quality for comparison. Set null to return to normal policy.</summary>
    public void SetFixedQuality(RenderQuality? quality)
    {
        if (quality is null)
        {
            _customQuality = null;
            DebugMode = LodDebugMode.Normal;
            return;
        }
        _customQuality = new RenderQuality(quality.Value.EffectiveQuantizationLevel,
            quality.Value.EffectiveTessellationScale);
        DebugMode = LodDebugMode.Custom;
    }

    /// <summary>Restores a debug preset (used when settings reload while a dev override is active).</summary>
    public void SetDebugMode(LodDebugMode mode)
    {
        DebugMode = mode;
        if (mode == LodDebugMode.Normal)
            _customQuality = null;
    }

    /// <summary>Forces a raw, exact octree at the configured tessellation.</summary>
    public void ClearQualityOverride()
    {
        _customQuality = null;
        DebugMode = LodDebugMode.Normal;
    }

    public string DebugModeLabel => DebugMode switch
    {
        LodDebugMode.Normal => "bands",
        LodDebugMode.Raw => "raw",
        LodDebugMode.Quantization1 => "q1",
        LodDebugMode.Quantization2 => "q2",
        LodDebugMode.Quantization4 => "q4",
        LodDebugMode.TessellationCoarse => "tess0.5",
        LodDebugMode.Combined => "q2+tess0.5",
        _ => _customQuality is { } q ? $"q{q.EffectiveQuantizationLevel}/t{q.EffectiveTessellationScale:0.##}" : "custom",
    };

    public string Describe()
    {
        var labels = new string[_bands.Length];
        for (int i = 0; i < _bands.Length; i++)
            labels[i] = $"{_starts[i]:0.#}m=q{_bands[i].QuantizationLevel}";
        return $"{(_enabled ? "on" : "off")} [{string.Join(" ", labels)}] h={_hysteresis:0.#}"
            + (DebugMode == LodDebugMode.Normal ? string.Empty : $" fixed={DebugModeLabel}");
    }

    private int SelectBand(OctreeChunkCoord coord, float distance)
    {
        if (!_selected.TryGetValue(coord, out int current) || current >= _bands.Length)
        {
            current = BandIndex(distance);
            _selected[coord] = current;
            return current;
        }

        float hysteresis = _hysteresis;
        while (true)
        {
            if (current + 1 < _bands.Length && distance >= _starts[current + 1] + hysteresis)
            {
                current++;
                continue;
            }
            if (current > 0 && distance < _starts[current] - hysteresis)
            {
                current--;
                continue;
            }
            break;
        }

        _selected[coord] = current;
        // Hysteresis state is one int per chunk. A full clear is only a last-resort bound; normal
        // upkeep uses Prune(resident) so live selections are not disturbed.
        if (_selected.Count > 32768)
            _selected.Clear();
        return current;
    }

    /// <summary>Drops hysteresis state for chunks that are no longer resident. Owner-thread only.</summary>
    public void Prune(IEnumerable<OctreeChunkCoord> resident)
    {
        ArgumentNullException.ThrowIfNull(resident);
        if (_selected.Count == 0)
            return;
        var keep = new HashSet<OctreeChunkCoord>(resident);
        foreach (var coord in _selected.Keys)
        {
            if (!keep.Contains(coord))
                _selected.Remove(coord);
        }
    }

    private int BandIndex(float distance)
    {
        int low = 0, high = _starts.Length - 1;
        while (low < high)
        {
            int mid = (low + high + 1) >> 1;
            if (distance >= _starts[mid])
                low = mid;
            else
                high = mid - 1;
        }
        return low;
    }

    /// <summary>Distance from a point to an axis-aligned box (0 inside).</summary>
    public static float DistanceToBounds(Vector3 point, Vector3 origin, float size)
    {
        var max = origin + new Vector3(size);
        var nearest = Vector3.Clamp(point, origin, max);
        return Vector3.Distance(point, nearest);
    }

    private void ApplyEnvironmentOverrides()
    {
        string? enabled = Environment.GetEnvironmentVariable("LUNARRAY_LOD_ENABLED");
        if (enabled is "0" or "false" or "False")
            _enabled = false;
        else if (enabled is "1" or "true" or "True")
            _enabled = true;

        string? mode = Environment.GetEnvironmentVariable("LUNARRAY_LOD_DEBUG");
        if (!string.IsNullOrWhiteSpace(mode))
        {
            switch (mode.Trim().ToLowerInvariant())
            {
                case "raw": DebugMode = LodDebugMode.Raw; break;
                case "q1": DebugMode = LodDebugMode.Quantization1; break;
                case "q2": DebugMode = LodDebugMode.Quantization2; break;
                case "q4": DebugMode = LodDebugMode.Quantization4; break;
                case "tess":
                case "tess0.5": DebugMode = LodDebugMode.TessellationCoarse; break;
                case "combined": DebugMode = LodDebugMode.Combined; break;
            }
        }

        int? level = ParseInt(Environment.GetEnvironmentVariable("LUNARRAY_LOD_QUANT_LEVEL"));
        float? tess = ParseFloat(Environment.GetEnvironmentVariable("LUNARRAY_LOD_TESS"));
        if (level is not null || tess is not null)
        {
            _customQuality = new RenderQuality(
                OctreeQuantizer.ClampLevel(level ?? 0),
                float.IsFinite(tess ?? _baseTessellation) ? Math.Clamp(tess ?? _baseTessellation, 0.1f, 2.0f) : _baseTessellation);
            DebugMode = LodDebugMode.Custom;
        }
    }

    private static int? ParseInt(string? text)
        => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : null;

    private static float? ParseFloat(string? text)
        => float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : null;
}
