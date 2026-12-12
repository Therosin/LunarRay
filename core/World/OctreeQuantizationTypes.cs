using System.Numerics;

namespace LunarRay.Core.World;

/// <summary>
/// Axis-aligned bounds of the octree being quantized. Mirrors the owning chunk's world box.
/// Quantization preserves these bounds exactly; it never changes the coordinate system.
/// </summary>
public readonly record struct QuantizationBounds(Vector3 Origin, float Size);

/// <summary>
/// The only external information the quantizer needs. Deliberately minimal so quantization stays
/// independent of rendering/meshing: it must know which block ids are fluids (fluids are retained,
/// not collapsed) and nothing else.
/// </summary>
public interface IQuantizationContent
{
    bool IsFluid(string? blockId);

    /// <summary>
    /// Stable discriminator for persisted products derived from these quantization decisions.
    /// It must identify the quantization policy (the implementation and any configuration that can
    /// change an <see cref="IsFluid"/> answer), and it must change whenever any decision changes.
    /// Persisted quantized-surface keys include it, so a product built under one policy is never
    /// served to a different policy that happens to be given the same source, region, options and
    /// content fingerprint. Use a short, explicit, versioned id such as <c>"null-v1"</c>; do not
    /// derive it from runtime state, and do not rely on <see cref="object.GetType"/> names, which
    /// change when types are renamed or moved.
    /// </summary>
    string PersistentContentId { get; }
}

/// <summary>Treats every block as non-fluid. Fluids then look like solids and are collapsed.</summary>
public sealed class NullQuantizationContent : IQuantizationContent
{
    public static readonly NullQuantizationContent Instance = new();
    public bool IsFluid(string? blockId) => false;
    public string PersistentContentId => "null-v1";
}

/// <summary>Why a node's candidate leaf was rejected. Counts are per-axis candidate attempt.</summary>
public enum QuantizationRejection
{
    None = 0,
    FluidPresent,
    PayloadNotUniform,
    MaterialDominanceTooLow,
    NoSolidCells,
    MultiInterval,
    LateralPartial,
    ToleranceExceeded,
    RelativeCapExceeded,
    InvalidGeometry,
    FitSingular,
}

/// <summary>
/// Tuning for a single quantization level. The level itself is passed to
/// <see cref="OctreeQuantizer.Quantize"/>; these knobs shape the policy.
/// </summary>
public sealed class OctreeQuantizationOptions
{
    /// <summary>
    /// Absolute per-level error budget as a fraction of <see cref="QuantizationBounds.Size"/>.
    /// Level L (L &gt;= 1) allows <c>Size * BaseErrorFraction * 2^(L-1)</c> world units of surface
    /// deviation. Deliberately absolute: a flat region collapses at any size, a curved one collapses
    /// only where its deviation fits the budget, so this is not a depth clamp.
    /// </summary>
    public double BaseErrorFraction { get; init; } = 1.0 / 256.0;

    /// <summary>
    /// Per-candidate relative cap: accepted error must also be &lt;= <c>RelativeErrorCap * leafSize</c>.
    /// Keeps large coarsened leaves well-conditioned instead of letting a high level collapse a whole
    /// mountain into one badly-shaped cell.
    /// </summary>
    public double RelativeErrorCap { get; init; } = 0.1;

    /// <summary>
    /// At level &gt;= 2, a branch with mixed payloads may collapse when the dominant payload covers at
    /// least this fraction of the exposed solid surface (volume is used only when nothing is exposed).
    /// Level 1 always requires a uniformly layered payload.
    /// </summary>
    public double MaterialDominanceThreshold { get; init; } = 0.6;

    /// <summary>Lateral envelope resolution per axis. Must be even and &gt;= 2. Higher = tighter/less aggressive.</summary>
    public int LateralResolution { get; init; } = 4;

    internal void Validate()
    {
        if (!(BaseErrorFraction > 0) || double.IsNaN(BaseErrorFraction) || double.IsInfinity(BaseErrorFraction))
            throw new ArgumentOutOfRangeException(nameof(BaseErrorFraction), "BaseErrorFraction must be finite and positive.");
        if (!(RelativeErrorCap > 0) || double.IsNaN(RelativeErrorCap) || double.IsInfinity(RelativeErrorCap))
            throw new ArgumentOutOfRangeException(nameof(RelativeErrorCap), "RelativeErrorCap must be finite and positive.");
        if (MaterialDominanceThreshold is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(MaterialDominanceThreshold), "MaterialDominanceThreshold must be in [0,1].");
        if (LateralResolution < 2 || (LateralResolution & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(LateralResolution), "LateralResolution must be even and >= 2.");
    }

    internal double ToleranceFor(int level, float size) =>
        size * BaseErrorFraction * Math.Pow(2.0, Math.Max(0, level - 1));
}

/// <summary>Measured result of one quantization pass. All measurement is for the benchmark/report.</summary>
public sealed class OctreeQuantizationStats
{
    public double ElapsedMs { get; init; }
    public long AllocatedBytes { get; init; }
    public double Tolerance { get; init; }
    public int SourceNodes { get; init; }
    public int SourceLeaves { get; init; }
    public int ResultNodes { get; init; }
    public int ResultLeaves { get; init; }
    public int NodeVisits { get; init; }
    public int CandidateAttempts { get; init; }
    public int CandidatesAccepted { get; init; }
    public double MaxError { get; init; }
    public double MeanError { get; init; }
    public IReadOnlyDictionary<float, int> SourceLeafSizes { get; init; } = new SortedDictionary<float, int>();
    public IReadOnlyDictionary<float, int> ResultLeafSizes { get; init; } = new SortedDictionary<float, int>();
    public IReadOnlyDictionary<QuantizationRejection, int> Rejections { get; init; } =
        new Dictionary<QuantizationRejection, int>();
}

/// <summary>
/// Boundary description for future cross-chunk LOD stitching. Advisory only: this pass never edits
/// neighbours or stitches seams. The emitted snapshot itself (root + bounds) lets a consumer
/// recover the exact boundary geometry through <see cref="QuantizedOctree.EnumerateBoundaryLeaves"/>.
/// </summary>
public sealed class QuantizationBoundaryFace
{
    public OctreeFace Face { get; init; }
    public int LeafCount { get; init; }
    public bool HasSolidLeaves { get; init; }
    public float MaxLeafSize { get; init; }
    public double MaxError { get; init; }
}

public sealed class QuantizationBoundary
{
    public IReadOnlyList<QuantizationBoundaryFace> Faces { get; init; } =
        Array.Empty<QuantizationBoundaryFace>();
}

/// <summary>An independent, lower-detail octree. Never authoritative; never replaces source data.</summary>
public sealed class QuantizedOctree
{
    private readonly Dictionary<EditableOctreeNode, double> _leafErrors;

    internal QuantizedOctree(EditableOctreeNode root, QuantizationBounds bounds,
        OctreeQuantizationStats stats, QuantizationBoundary boundary,
        Dictionary<EditableOctreeNode, double> leafErrors)
    {
        Root = root;
        Bounds = bounds;
        Stats = stats;
        Boundary = boundary;
        _leafErrors = leafErrors;
    }

    public EditableOctreeNode Root { get; }
    public QuantizationBounds Bounds { get; }
    public OctreeQuantizationStats Stats { get; }
    public QuantizationBoundary Boundary { get; }

    /// <summary>
    /// Enumerates emitted leaves whose nominal cell touches the given face of the bounds. Each item
    /// carries the leaf node and its cell origin/size, so a future stitcher can recover the exact
    /// boundary geometry instead of guessing from aggregate statistics.
    /// </summary>
    public IEnumerable<(EditableOctreeNode Leaf, Vector3 Min, float Size)> EnumerateBoundaryLeaves(OctreeFace face)
    {
        int axis = OctreeQuantizer.FaceAxis(face);
        bool maxSide = face is OctreeFace.Right or OctreeFace.Top or OctreeFace.Back;
        float target = maxSide ? Axis(Bounds.Origin, axis) + Bounds.Size : Axis(Bounds.Origin, axis);
        float eps = MathF.Max(1e-4f, Bounds.Size * 1e-5f);

        var stack = new Stack<(EditableOctreeNode Node, Vector3 Min, float Size)>();
        stack.Push((Root, Bounds.Origin, Bounds.Size));
        while (stack.Count > 0)
        {
            var (node, min, size) = stack.Pop();
            if (node.IsInternal)
            {
                float half = size * 0.5f;
                for (int i = 7; i >= 0; i--)
                {
                    var offset = new Vector3(i & 1, (i >> 1) & 1, (i >> 2) & 1) * half;
                    stack.Push((node.GetChildOrThrow((byte)i), min + offset, half));
                }
                continue;
            }

            float faceCoord = maxSide ? Axis(min, axis) + size : Axis(min, axis);
            if (MathF.Abs(faceCoord - target) <= eps)
                yield return (node, min, size);
        }
    }

    /// <summary>Measured surface-approximation error recorded for an emitted leaf (0 for exact copies).</summary>
    public double ErrorOf(EditableOctreeNode leaf) => _leafErrors.TryGetValue(leaf, out double e) ? e : 0.0;

    internal QuantizedOctree WithMeasurements(double elapsedMs, long allocatedBytes)
    {
        var stats = new OctreeQuantizationStats
        {
            ElapsedMs = elapsedMs,
            AllocatedBytes = allocatedBytes,
            Tolerance = Stats.Tolerance,
            SourceNodes = Stats.SourceNodes,
            SourceLeaves = Stats.SourceLeaves,
            ResultNodes = Stats.ResultNodes,
            ResultLeaves = Stats.ResultLeaves,
            NodeVisits = Stats.NodeVisits,
            CandidateAttempts = Stats.CandidateAttempts,
            CandidatesAccepted = Stats.CandidatesAccepted,
            MaxError = Stats.MaxError,
            MeanError = Stats.MeanError,
            SourceLeafSizes = Stats.SourceLeafSizes,
            ResultLeafSizes = Stats.ResultLeafSizes,
            Rejections = Stats.Rejections,
        };
        return new QuantizedOctree(Root, Bounds, stats, Boundary, _leafErrors);
    }

    private static float Axis(Vector3 v, int axis) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;
}
