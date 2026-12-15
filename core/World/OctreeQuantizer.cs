using System.Diagnostics;
using System.Numerics;

namespace LunarRay.Core.World;

/// <summary>
/// Derives a lower-detail octree from an existing adaptive octree.
///
/// <para>
/// This is an octree-domain operation: it never touches rendering, meshing, streaming, collision or
/// persistence state, and it never mutates the source tree. The result is an independent tree of the
/// same <see cref="EditableOctreeNode"/> type, so existing octree consumers can read it unchanged.
/// It must never replace authoritative data used for collision, editing, simulation or replication.
/// </para>
///
/// <para>
/// <b>Levels.</b> Level 0 is an exact, structurally faithful copy. Level L &gt;= 1 allows
/// <c>bounds.Size * BaseErrorFraction * 2^(L-1)</c> world units of surface deviation, capped per
/// candidate at <c>RelativeErrorCap * leafSize</c>. Because the budget is an absolute error (not a
/// depth limit), a flat region collapses at any size while a curved region keeps smaller leaves.
/// </para>
///
/// <para>
/// <b>Approximation.</b> A branch may collapse into a single solid leaf whose position along one axis
/// is bounded by two bilinear surfaces (lo/hi) over the other two axes. That family represents
/// terrain tops and cave floors/ceilings (Y), and vertical walls/cliffs (X/Z), which is how the
/// engine already encodes those surfaces. Evaluation is conservative: per lateral cell the source
/// keeps the exact minimum and maximum solid extent along the axis (never a thinned sample), so a
/// feature that a point sample could miss still fails the fit. A branch whose solid is not a single
/// interval along the chosen axis (a tunnel, two stacked cavities, an opening) is never filled in: it
/// retains subdivision. General warped solids and deformed leaves are treated conservatively and also
/// retain subdivision. Fluids are never collapsed in this version.
/// </para>
/// </summary>
public static class OctreeQuantizer
{
    /// <summary>Lowest supported quantization level (0 = exact).</summary>
    public const int MinSupportedLevel = 0;

    /// <summary>Highest supported quantization level. Owned by the quantization primitive.</summary>
    public const int MaxSupportedLevel = 16;

    /// <summary>Clamps a requested level to the range this primitive supports.</summary>
    public static int ClampLevel(int level) => Math.Clamp(level, MinSupportedLevel, MaxSupportedLevel);

    /// <summary>Quantizes <paramref name="root"/> at <paramref name="level"/>.</summary>
    /// <remarks>
    /// The source must be a coherent read snapshot (see the streaming read contract); it must not be
    /// mutated concurrently. The returned tree is fully independent.
    /// </remarks>
    public static QuantizedOctree Quantize(
        EditableOctreeNode root,
        QuantizationBounds bounds,
        int level,
        OctreeQuantizationOptions? options = null,
        IQuantizationContent? content = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (!float.IsFinite(bounds.Size) || bounds.Size <= 0f)
            throw new ArgumentOutOfRangeException(nameof(bounds), "Bounds size must be finite and positive.");
        if (!float.IsFinite(bounds.Origin.X) || !float.IsFinite(bounds.Origin.Y) || !float.IsFinite(bounds.Origin.Z))
            throw new ArgumentOutOfRangeException(nameof(bounds), "Bounds origin must be finite.");
        if (level < MinSupportedLevel || level > MaxSupportedLevel)
            throw new ArgumentOutOfRangeException(nameof(level),
                $"Level must be in [{MinSupportedLevel},{MaxSupportedLevel}].");

        options ??= new OctreeQuantizationOptions();
        options.Validate();

        long allocatedStart = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        var pass = new Pass(root, bounds, level, options, content ?? NullQuantizationContent.Instance, cancellation);
        QuantizedOctree result = pass.Run();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedStart;
        double elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        return result.WithMeasurements(elapsedMs, allocated);
    }

    public static int FaceAxis(OctreeFace face) => face switch
    {
        OctreeFace.Top or OctreeFace.Bottom => 1,
        OctreeFace.Left or OctreeFace.Right => 0,
        _ => 2,
    };

    // ---------------------------------------------------------------------------------------------------
    // Implementation
    // ---------------------------------------------------------------------------------------------------

    private const byte CellHasSolid = 1;
    private const byte CellConnected = 2;
    private const byte CellLateralPartial = 4;
    private const int MaxTallyEntries = 32;

    private static readonly int[] Lateral0 = [1, 0, 0]; // axis X -> (Y,Z); axis Y -> (X,Z); axis Z -> (X,Y)
    private static readonly int[] Lateral1 = [2, 2, 1];

    private sealed class Pass
    {
        private readonly EditableOctreeNode _root;
        private readonly QuantizationBounds _bounds;
        private readonly int _level;
        private readonly OctreeQuantizationOptions _options;
        private readonly IQuantizationContent _content;
        private readonly CancellationToken _ct;
        private readonly int _r;
        private readonly double _tol;
        private readonly float _sourceEps;

        private readonly Dictionary<EditableOctreeNode, Plan> _plans = [];
        private readonly Dictionary<EditableOctreeNode, double> _leafErrors = [];
        private readonly Dictionary<QuantizationRejection, int> _rejections = [];
        private int _nodeVisits;
        private int _attempts;
        private int _accepted;
        private int _emittedLeaves;
        private double _emittedErrorSum;
        private double _maxEmittedError;

        internal Pass(EditableOctreeNode root, QuantizationBounds bounds, int level,
            OctreeQuantizationOptions options, IQuantizationContent content, CancellationToken ct)
        {
            _root = root;
            _bounds = bounds;
            _level = level;
            _options = options;
            _content = content;
            _ct = ct;
            _r = options.LateralResolution;
            _tol = options.ToleranceFor(level, bounds.Size);
            _sourceEps = MathF.Max(1e-5f, bounds.Size * 1e-6f);
        }

        internal QuantizedOctree Run()
        {
            EditableOctreeNode output;
            if (_level == 0)
            {
                output = CopyTree(_root, 0);
            }
            else
            {
                BuildSummary(_root, _bounds.Origin, _bounds.Size, 0);
                output = Emit(_root, _bounds.Origin, _bounds.Size, 0);
            }

            CountTree(_root, _bounds.Size, out int sourceNodes, out int sourceLeaves, out var sourceSizes);
            CountTree(output, _bounds.Size, out int resultNodes, out int resultLeaves, out var resultSizes);
            var boundary = ComputeBoundary(output);

            // Report the error of the emitted result, not of candidate nodes that an ancestor later
            // replaced (those never reach a consumer). Accumulated in fixed emission order so the
            // mean is process-independent.
            var stats = new OctreeQuantizationStats
            {
                Tolerance = _level == 0 ? 0 : _tol,
                SourceNodes = sourceNodes,
                SourceLeaves = sourceLeaves,
                ResultNodes = resultNodes,
                ResultLeaves = resultLeaves,
                NodeVisits = _nodeVisits,
                CandidateAttempts = _attempts,
                CandidatesAccepted = _accepted,
                MaxError = _maxEmittedError,
                MeanError = _emittedLeaves == 0 ? 0 : _emittedErrorSum / _emittedLeaves,
                SourceLeafSizes = sourceSizes,
                ResultLeafSizes = resultSizes,
                Rejections = new Dictionary<QuantizationRejection, int>(_rejections),
            };
            return new QuantizedOctree(output, _bounds, stats, boundary, _leafErrors);
        }

        // ------------------------------------------------ phase A: summaries

        private Summary BuildSummary(EditableOctreeNode node, Vector3 min, float size, int depth)
        {
            _ct.ThrowIfCancellationRequested();
            _nodeVisits++;
            if (depth > 40)
                throw new InvalidOperationException("Octree depth exceeded the quantization guard.");

            if (!node.IsInternal)
                return BuildLeafSummary(node, min, size);

            var children = new Summary[8];
            float half = size * 0.5f;
            for (int i = 0; i < 8; i++)
            {
                var offset = new Vector3(i & 1, (i >> 1) & 1, (i >> 2) & 1) * half;
                children[i] = BuildSummary(node.GetChildOrThrow((byte)i), min + offset, half, depth + 1);
            }

            var summary = MergeSummaries(children, min, size);
            Plan? plan = Decide(summary, min, size);
            if (plan is not null)
                _plans[node] = plan;
            return summary;
        }

        private Summary BuildLeafSummary(EditableOctreeNode leaf, Vector3 min, float size)
        {
            var summary = new Summary { SourceNodes = 1, SourceLeaves = 1 };
            if (leaf.LeafState == OctreeCellState.Empty)
            {
                summary.AllEmpty = true;
                summary.PayloadUniform = true;
                return summary;
            }

            summary.HasSolid = true;
            summary.UniformMaterial = MaterialOf(leaf);
            summary.PayloadUniform = true;

            bool fluid = _content.IsFluid(leaf.BlockId) || leaf.SubmergedFluidId is not null || leaf.FluidLevel != 0;
            if (fluid)
            {
                summary.HasFluid = true;
                return summary;
            }

            summary.AllFullCubeSolid = !leaf.HasAnyGeometryDeformation;
            Span<Vector3> corners = stackalloc Vector3[8];
            for (int c = 0; c < 8; c++)
                corners[c] = OctreeCellGeometry.Corner(leaf, min, size, (OctreeCorner)c);
            summary.Envelopes = new Envelope[3];
            for (int axis = 0; axis < 3; axis++)
                summary.Envelopes[axis] = BuildLeafEnvelope(leaf, min, size, axis, corners);
            summary.Tally = TallyLeaf(leaf, min, size);
            return summary;
        }

        private Summary MergeSummaries(Summary[] children, Vector3 min, float size)
        {
            var s = new Summary
            {
                SourceNodes = 1,
                AllEmpty = true,
                AllFullCubeSolid = true,
                PayloadUniform = true,
            };
            int sourceLeaves = 0;
            MaterialKey uniformMaterial = default;
            bool haveMaterial = false;
            bool materialUniform = true;
            bool tallyOverflow = false;

            foreach (var child in children)
            {
                s.SourceNodes += child.SourceNodes;
                sourceLeaves += child.SourceLeaves;
                s.AllEmpty &= child.AllEmpty;
                s.HasSolid |= child.HasSolid;
                s.HasFluid |= child.HasFluid;
                s.AllFullCubeSolid &= child.AllFullCubeSolid;
                tallyOverflow |= child.TallyOverflow;
                if (!child.HasSolid)
                    continue;

                if (!child.PayloadUniform)
                    materialUniform = false;
                if (!haveMaterial)
                {
                    uniformMaterial = child.UniformMaterial;
                    haveMaterial = true;
                }
                else if (!child.UniformMaterial.Equals(uniformMaterial))
                {
                    materialUniform = false;
                }
            }

            s.SourceLeaves = sourceLeaves;
            s.UniformMaterial = uniformMaterial;
            s.PayloadUniform = materialUniform;

            if (s.HasFluid)
            {
                s.TallyOverflow = false;
                return s;
            }

            if (!s.HasSolid)
            {
                s.PayloadUniform = true;
                return s;
            }

            s.Envelopes = new Envelope[3];
            for (int axis = 0; axis < 3; axis++)
                s.Envelopes[axis] = MergeEnvelopes(children, axis, size);

            if (tallyOverflow)
            {
                s.TallyOverflow = true;
            }
            else
            {
                s.Tally = MergeTallies(children);
                if (s.Tally.HasValue && s.Tally.Value.Count > MaxTallyEntries)
                {
                    s.Tally = null;
                    s.TallyOverflow = true;
                }
            }
            return s;
        }

        // ------------------------------------------------ envelopes

        private Envelope BuildLeafEnvelope(EditableOctreeNode leaf, Vector3 min, float size, int axis, ReadOnlySpan<Vector3> corners)
        {
            var env = new Envelope(_r);
            if (leaf.LeafState != OctreeCellState.Solid)
                return env;

            bool exactCube = !leaf.HasAnyGeometryDeformation;
            OctreeCellGeometry.SurfacePatch topPatch = default;
            OctreeCellGeometry.SurfacePatch bottomPatch = default;
            // Only the Y axis has a vertical-cell evaluation. For X/Z on a deformed leaf the
            // per-axis AABB is used and the cell is left non-connected, so no candidate along those
            // axes can be accepted; computing Y patches there would only produce meaningless fits.
            bool hasPatches = !exactCube && axis == 1;
            if (hasPatches)
            {
                topPatch = OctreeCellGeometry.Face(leaf, min, size, OctreeFace.Top);
                bottomPatch = OctreeCellGeometry.Face(leaf, min, size, OctreeFace.Bottom);
            }
            bool isVertical = hasPatches && OctreeCellGeometry.IsVerticalCell(topPatch, bottomPatch);
            bool precise = exactCube || isVertical;

            float aabbMin = float.PositiveInfinity;
            float aabbMax = float.NegativeInfinity;
            for (int c = 0; c < 8; c++)
            {
                float a = Component(corners[c], axis);
                if (a < aabbMin) aabbMin = a;
                if (a > aabbMax) aabbMax = a;
            }

            int r = _r;
            for (int i = 0; i < r; i++)
            {
                for (int j = 0; j < r; j++)
                {
                    float cMin;
                    float cMax;
                    if (precise)
                    {
                        cMin = float.PositiveInfinity;
                        cMax = float.NegativeInfinity;
                        if (exactCube)
                        {
                            cMin = aabbMin;
                            cMax = aabbMax;
                        }
                        else
                        {
                            for (int di = 0; di < 2; di++)
                            {
                                for (int dj = 0; dj < 2; dj++)
                                {
                                    float u = (i + di) / (float)r;
                                    float v = (j + dj) / (float)r;
                                    EvaluateVerticalCell(topPatch, bottomPatch, u, v, out float lo, out float hi);
                                    if (lo < cMin) cMin = lo;
                                    if (hi > cMax) cMax = hi;
                                }
                            }
                        }
                    }
                    else
                    {
                        cMin = aabbMin;
                        cMax = aabbMax;
                    }

                    int idx = i + (j * r);
                    env.Min[idx] = cMin;
                    env.Max[idx] = cMax;
                    env.Flags[idx] = (byte)(CellHasSolid | (precise ? CellConnected : 0));
                }
            }

            int vertexWidth = r + 1;
            for (int i = 0; i <= r; i++)
            {
                for (int j = 0; j <= r; j++)
                {
                    float vMin;
                    float vMax;
                    if (exactCube)
                    {
                        vMin = aabbMin;
                        vMax = aabbMax;
                    }
                    else if (hasPatches)
                    {
                        EvaluateVerticalCell(topPatch, bottomPatch, i / (float)r, j / (float)r, out vMin, out vMax);
                    }
                    else
                    {
                        vMin = aabbMin;
                        vMax = aabbMax;
                    }
                    int idx = i + (j * vertexWidth);
                    env.MinV[idx] = vMin;
                    env.MaxV[idx] = vMax;
                    env.FlagsV[idx] = CellHasSolid;
                }
            }
            return env;
        }

        private Envelope MergeEnvelopes(Summary[] children, int axis, float size)
        {
            var env = new Envelope(_r);
            int r = _r;
            int half = r / 2;
            int l0 = Lateral0[axis];
            int l1 = Lateral1[axis];
            float gapEps = MathF.Max(1e-5f, size * 1.5e-3f);

            for (int i = 0; i < r; i++)
            {
                int s0 = i >= half ? 1 : 0;
                int j0 = (i - (s0 * half)) * 2;
                for (int j = 0; j < r; j++)
                {
                    int s1 = j >= half ? 1 : 0;
                    int k0 = (j - (s1 * half)) * 2;

                    float minA = float.PositiveInfinity;
                    float maxA = float.NegativeInfinity;
                    bool has = false;
                    bool connected = true;

                    for (int sa = 0; sa < 2; sa++)
                    {
                        for (int u0 = 0; u0 < 2; u0++)
                        {
                            for (int u1 = 0; u1 < 2; u1++)
                            {
                                int childIndex = (s0 << l0) | (s1 << l1) | (sa << axis);
                                var childEnv = children[childIndex].Envelopes?[axis];
                                if (childEnv is null)
                                    continue;
                                int idx = (j0 + u0) + ((k0 + u1) * r);
                                byte flags = childEnv.Flags[idx];
                                if ((flags & CellHasSolid) == 0)
                                    continue;
                                has = true;
                                if (childEnv.Min[idx] < minA) minA = childEnv.Min[idx];
                                if (childEnv.Max[idx] > maxA) maxA = childEnv.Max[idx];
                                if ((flags & CellConnected) == 0)
                                    connected = false;
                            }
                        }
                    }

                    if (!has)
                        continue;

                    // A gap between the lower and upper along-axis halves would mean a multi-interval
                    // solid (a tunnel / two cavities). Such a cell must never be filled by a slab.
                    // Count lateral support independently of connectivity so a MultiInterval cell is
                    // not misreported as a lateral-partial one.
                    int lateralSolid = 0;
                    for (int u0 = 0; u0 < 2; u0++)
                    {
                        for (int u1 = 0; u1 < 2; u1++)
                        {
                            bool lowerHas = false;
                            bool upperHas = false;
                            float lowerMax = float.NegativeInfinity;
                            float upperMin = float.PositiveInfinity;
                            for (int sa = 0; sa < 2; sa++)
                            {
                                int childIndex = (s0 << l0) | (s1 << l1) | (sa << axis);
                                var childEnv = children[childIndex].Envelopes?[axis];
                                if (childEnv is null)
                                    continue;
                                int idx = (j0 + u0) + ((k0 + u1) * r);
                                byte flags = childEnv.Flags[idx];
                                if ((flags & CellHasSolid) == 0)
                                    continue;
                                if (sa == 0)
                                {
                                    lowerHas = true;
                                    if (childEnv.Max[idx] > lowerMax) lowerMax = childEnv.Max[idx];
                                }
                                else
                                {
                                    upperHas = true;
                                    if (childEnv.Min[idx] < upperMin) upperMin = childEnv.Min[idx];
                                }
                            }
                            if (lowerHas || upperHas)
                                lateralSolid++;
                            if (connected && lowerHas && upperHas && lowerMax < upperMin - gapEps)
                                connected = false;
                        }
                    }

                    // A laterally partial cell (solid in only some of the 2x2 lateral sub-cells) is an
                    // opening, a cliff edge or a narrow shaft. A single leaf would fill the empty part,
                    // so such a cell must keep subdivision. A single-valued slope is NOT partial: every
                    // lateral column has solid from the node bottom up to its surface, so lateralSolid
                    // stays 4. This only targets cells with genuinely absent lateral support.
                    bool partial = lateralSolid is > 0 and < 4;
                    if (partial)
                        connected = false;

                    int pidx = i + (j * r);
                    env.Min[pidx] = minA;
                    env.Max[pidx] = maxA;
                    env.Flags[pidx] = (byte)(CellHasSolid
                        | (connected ? CellConnected : 0)
                        | (partial ? CellLateralPartial : 0));
                }
            }

            // Lateral vertices: union the extent over every child that touches the vertex. The
            // along-axis halves are both included, so the vertex extent is the full solid span.
            int vertexWidth = r + 1;
            double vEps = Math.Max(1e-9, size * 1e-6);
            for (int i = 0; i <= r; i++)
            {
                double u = i / (double)r;
                for (int j = 0; j <= r; j++)
                {
                    double v = j / (double)r;
                    float vMin = float.PositiveInfinity;
                    float vMax = float.NegativeInfinity;
                    bool has = false;
                    for (int c = 0; c < 8; c++)
                    {
                        int s0 = (c >> l0) & 1;
                        int s1 = (c >> l1) & 1;
                        double lo0 = s0 * 0.5;
                        double hi0 = lo0 + 0.5;
                        double lo1 = s1 * 0.5;
                        double hi1 = lo1 + 0.5;
                        if (u < lo0 - vEps || u > hi0 + vEps || v < lo1 - vEps || v > hi1 + vEps)
                            continue;

                        int li0 = (int)Math.Round((u - lo0) * 2 * r);
                        int li1 = (int)Math.Round((v - lo1) * 2 * r);
                        if (li0 < 0 || li0 > r || li1 < 0 || li1 > r)
                            continue;

                        var childEnv = children[c].Envelopes?[axis];
                        if (childEnv is null)
                            continue;
                        int cidx = li0 + (li1 * vertexWidth);
                        if ((childEnv.FlagsV[cidx] & CellHasSolid) == 0)
                            continue;
                        has = true;
                        if (childEnv.MinV[cidx] < vMin) vMin = childEnv.MinV[cidx];
                        if (childEnv.MaxV[cidx] > vMax) vMax = childEnv.MaxV[cidx];
                    }

                    if (!has)
                        continue;
                    int pidx = i + (j * vertexWidth);
                    env.MinV[pidx] = vMin;
                    env.MaxV[pidx] = vMax;
                    env.FlagsV[pidx] = CellHasSolid;
                }
            }
            return env;
        }

        /// <summary>Evaluates a vertical-cell leaf's solid Y interval at normalized (x,z).</summary>
        private static void EvaluateVerticalCell(OctreeCellGeometry.SurfacePatch top, OctreeCellGeometry.SurfacePatch bottom,
            float xNorm, float zNorm, out float lo, out float hi)
        {
            float topY = (top.A.Y * (1 - xNorm) * (1 - zNorm)) + (top.D.Y * xNorm * (1 - zNorm))
                       + (top.B.Y * (1 - xNorm) * zNorm) + (top.C.Y * xNorm * zNorm);
            float bottomY = (bottom.A.Y * (1 - xNorm) * (1 - zNorm)) + (bottom.B.Y * xNorm * (1 - zNorm))
                          + (bottom.D.Y * (1 - xNorm) * zNorm) + (bottom.C.Y * xNorm * zNorm);
            lo = MathF.Min(bottomY, topY);
            hi = MathF.Max(bottomY, topY);
        }

        // ------------------------------------------------ phase A: decisions

        private Plan? Decide(Summary summary, Vector3 min, float size)
        {
            if (summary.AllEmpty)
                return Plan.Empty();

            if (summary.HasFluid)
            {
                Reject(QuantizationRejection.FluidPresent);
                return null;
            }

            QuantizationRejection materialReason = TrySelectPayload(summary, out var payload, out var faces);
            if (materialReason != QuantizationRejection.None)
            {
                Reject(materialReason);
                return null;
            }

            if (summary.AllFullCubeSolid)
                return Plan.FullCube(payload, faces);

            Plan? best = null;
            double bestError = double.PositiveInfinity;
            for (byte axis = 0; axis < 3; axis++)
            {
                var env = summary.Envelopes?[axis];
                if (env is null)
                    continue;

                _attempts++;
                if (!TryFit(env, axis, min, size, out float[] surfaces, out double error, out var reason))
                {
                    Reject(reason);
                    continue;
                }

                if (!ValidateCandidateGeometry(axis, surfaces, min, size))
                {
                    Reject(QuantizationRejection.InvalidGeometry);
                    continue;
                }

                if (error < bestError - (size * 1e-9))
                {
                    bestError = error;
                    best = Plan.Heightfield(axis, surfaces, payload, faces, (float)error);
                }
            }

            if (best is null)
                return null;

            _accepted++;
            return best;
        }

        private QuantizationRejection TrySelectPayload(Summary summary, out PayloadKey payload,
            out string?[]? faceMaterials)
        {
            payload = summary.UniformMaterial.Payload;
            faceMaterials = summary.UniformMaterial.Faces.ToArrayOrNull();
            if (summary.PayloadUniform)
                return QuantizationRejection.None;

            if (_level < 2)
                return QuantizationRejection.PayloadNotUniform;

            if (summary.TallyOverflow || !summary.Tally.HasValue)
                return QuantizationRejection.PayloadNotUniform;

            var tally = summary.Tally.Value;
            MaterialKey[] keys;
            if (tally.Map is null)
                keys = [tally.Key];
            else
            {
                // Fixed key order: dictionary iteration follows randomised string hashing.
                keys = tally.Map.Keys.ToArray();
                Array.Sort(keys);
            }

            double totalArea = 0;
            double totalVolume = 0;
            foreach (var key in keys)
            {
                var entry = tally.Map is null ? tally.Weight : tally.Map[key];
                totalArea += entry.ExposedArea;
                totalVolume += entry.Volume;
            }

            bool byArea = totalArea > 0;
            double total = byArea ? totalArea : totalVolume;
            if (total <= 0)
                return QuantizationRejection.PayloadNotUniform;

            bool haveBest = false;
            MaterialKey bestKey = default;
            double bestWeight = double.NegativeInfinity;
            foreach (var key in keys)
            {
                var entry = tally.Map is null ? tally.Weight : tally.Map[key];
                double weight = byArea ? entry.ExposedArea : entry.Volume;
                if (!haveBest || weight > bestWeight
                    || (weight == bestWeight && key.CompareTo(bestKey) < 0))
                {
                    bestWeight = weight;
                    bestKey = key;
                    haveBest = true;
                }
            }

            if (!haveBest)
                return QuantizationRejection.PayloadNotUniform;
            if (bestWeight / total < _options.MaterialDominanceThreshold)
                return QuantizationRejection.MaterialDominanceTooLow;

            payload = bestKey.Payload;
            faceMaterials = bestKey.Faces.ToArrayOrNull();
            return QuantizationRejection.None;
        }

        private bool TryFit(Envelope env, int axis, Vector3 min, float size,
            out float[] surfaces, out double error, out QuantizationRejection reason)
        {
            surfaces = Array.Empty<float>();
            error = 0;
            reason = QuantizationRejection.None;
            int r = _r;

            Span<double> ata = stackalloc double[16];
            Span<double> atLo = stackalloc double[4];
            Span<double> atHi = stackalloc double[4];
            int solidCells = 0;

            for (int i = 0; i <= r; i++)
            {
                double u = i / (double)r;
                for (int j = 0; j <= r; j++)
                {
                    int idx = i + (j * (r + 1));
                    if ((env.FlagsV[idx] & CellHasSolid) == 0)
                        continue;

                    double v = j / (double)r;
                    double p0 = (1 - u) * (1 - v);
                    double p1 = u * (1 - v);
                    double p2 = (1 - u) * v;
                    double p3 = u * v;
                    double lo = env.MinV[idx];
                    double hi = env.MaxV[idx];

                    atLo[0] += p0 * lo;
                    atLo[1] += p1 * lo;
                    atLo[2] += p2 * lo;
                    atLo[3] += p3 * lo;
                    atHi[0] += p0 * hi;
                    atHi[1] += p1 * hi;
                    atHi[2] += p2 * hi;
                    atHi[3] += p3 * hi;

                    ata[0] += p0 * p0;
                    ata[1] += p0 * p1;
                    ata[2] += p0 * p2;
                    ata[3] += p0 * p3;
                    ata[4] += p1 * p0;
                    ata[5] += p1 * p1;
                    ata[6] += p1 * p2;
                    ata[7] += p1 * p3;
                    ata[8] += p2 * p0;
                    ata[9] += p2 * p1;
                    ata[10] += p2 * p2;
                    ata[11] += p2 * p3;
                    ata[12] += p3 * p0;
                    ata[13] += p3 * p1;
                    ata[14] += p3 * p2;
                    ata[15] += p3 * p3;
                    solidCells++;
                }
            }

            if (solidCells == 0)
            {
                reason = QuantizationRejection.NoSolidCells;
                return false;
            }

            Span<double> loCoeffs = stackalloc double[4];
            Span<double> hiCoeffs = stackalloc double[4];
            if (!Solve4(ata, atLo, loCoeffs) || !Solve4(ata, atHi, hiCoeffs))
            {
                reason = QuantizationRejection.FitSingular;
                return false;
            }

            float axisMin = Component(min, axis);
            float axisMax = axisMin + size;
            for (int k = 0; k < 4; k++)
            {
                loCoeffs[k] = Math.Clamp(loCoeffs[k], axisMin, axisMax);
                hiCoeffs[k] = Math.Clamp(hiCoeffs[k], axisMin, axisMax);
            }

            double allowed = Math.Min(_tol, _options.RelativeErrorCap * size);
            bool toleranceBinds = _tol <= _options.RelativeErrorCap * size;
            double epsFold = Math.Max(1e-6, size * 1e-6);
            double maxError = 0;

            for (int i = 0; i < r; i++)
            {
                for (int j = 0; j < r; j++)
                {
                    int idx = i + (j * r);
                    bool cellSolid = (env.Flags[idx] & CellHasSolid) != 0;
                    bool cellConnected = (env.Flags[idx] & CellConnected) != 0;

                    double loMin = double.PositiveInfinity;
                    double hiMax = double.NegativeInfinity;
                    double vertexError = 0;
                    bool folded = false;
                    for (int di = 0; di < 2; di++)
                    {
                        for (int dj = 0; dj < 2; dj++)
                        {
                            double u = (i + di) / (double)r;
                            double v = (j + dj) / (double)r;
                            double lo = Bilinear(loCoeffs, u, v);
                            double hi = Bilinear(hiCoeffs, u, v);
                            if (hi < lo - epsFold)
                            {
                                folded = true;
                                break;
                            }
                            if (lo < loMin) loMin = lo;
                            if (hi > hiMax) hiMax = hi;

                            // Per-vertex source extents are the real bound. The cell min/max alone
                            // cannot catch material lost at one corner while another corner still
                            // matches the cell minimum/maximum.
                            int vidx = (i + di) + ((j + dj) * (r + 1));
                            if ((env.FlagsV[vidx] & CellHasSolid) != 0)
                            {
                                double ve = Math.Max(Math.Abs(lo - env.MinV[vidx]),
                                    Math.Abs(hi - env.MaxV[vidx]));
                                if (ve > vertexError) vertexError = ve;
                            }
                        }
                        if (folded) break;
                    }

                    if (folded)
                    {
                        reason = QuantizationRejection.InvalidGeometry;
                        return false;
                    }

                    if (vertexError > maxError) maxError = vertexError;

                    if (!cellSolid)
                    {
                        // A filled empty cell is an approximation too; include it in the measured
                        // error rather than reporting zero while filling up to the budget.
                        double fill = hiMax - loMin;
                        if (fill > maxError) maxError = fill;
                        if (maxError > allowed)
                        {
                            error = maxError;
                            reason = toleranceBinds
                                ? QuantizationRejection.ToleranceExceeded
                                : QuantizationRejection.RelativeCapExceeded;
                            return false;
                        }
                        continue;
                    }

                    if (!cellConnected)
                    {
                        reason = (env.Flags[idx] & CellLateralPartial) != 0
                            ? QuantizationRejection.LateralPartial
                            : QuantizationRejection.MultiInterval;
                        return false;
                    }

                    double cellError = Math.Max(Math.Abs(loMin - env.Min[idx]), Math.Abs(hiMax - env.Max[idx]));
                    if (cellError > maxError) maxError = cellError;
                    if (maxError > allowed)
                    {
                        error = maxError;
                        reason = toleranceBinds
                            ? QuantizationRejection.ToleranceExceeded
                            : QuantizationRejection.RelativeCapExceeded;
                        return false;
                    }
                }
            }

            surfaces = new float[8];
            for (int k = 0; k < 4; k++)
            {
                surfaces[k] = (float)loCoeffs[k];
                surfaces[4 + k] = (float)hiCoeffs[k];
            }
            error = maxError;
            return true;
        }

        private static bool Solve4(ReadOnlySpan<double> matrix16, ReadOnlySpan<double> rhs,
            Span<double> solution)
        {
            Span<double> a = stackalloc double[20];
            double maxAbs = 0;
            for (int i = 0; i < 4; i++)
            {
                for (int j = 0; j < 4; j++)
                {
                    double value = matrix16[i * 4 + j];
                    a[i * 5 + j] = value;
                    maxAbs = Math.Max(maxAbs, Math.Abs(value));
                }
                a[i * 5 + 4] = rhs[i];
            }
            if (maxAbs <= 0)
                return false;

            for (int col = 0; col < 4; col++)
            {
                int pivot = col;
                double pivotValue = Math.Abs(a[col * 5 + col]);
                for (int row = col + 1; row < 4; row++)
                {
                    double value = Math.Abs(a[row * 5 + col]);
                    if (value > pivotValue)
                    {
                        pivotValue = value;
                        pivot = row;
                    }
                }
                if (pivotValue < 1e-12 * maxAbs)
                    return false;

                if (pivot != col)
                {
                    for (int k = col; k < 5; k++)
                    {
                        double tmp = a[col * 5 + k];
                        a[col * 5 + k] = a[pivot * 5 + k];
                        a[pivot * 5 + k] = tmp;
                    }
                }

                double diag = a[col * 5 + col];
                for (int row = col + 1; row < 4; row++)
                {
                    double factor = a[row * 5 + col] / diag;
                    if (factor == 0)
                        continue;
                    for (int k = col; k < 5; k++)
                        a[row * 5 + k] -= factor * a[col * 5 + k];
                }
            }

            for (int row = 3; row >= 0; row--)
            {
                double sum = a[row * 5 + 4];
                for (int col = row + 1; col < 4; col++)
                    sum -= a[row * 5 + col] * solution[col];
                solution[row] = sum / a[row * 5 + row];
                if (!double.IsFinite(solution[row]))
                    return false;
            }
            return true;
        }

        private static double Bilinear(ReadOnlySpan<double> c, double u, double v) =>
            (c[0] * (1 - u) * (1 - v)) + (c[1] * u * (1 - v)) + (c[2] * (1 - u) * v) + (c[3] * u * v);

        private bool ValidateCandidateGeometry(byte axis, float[] surfaces, Vector3 min, float size)
        {
            var leaf = new EditableOctreeNode(OctreeCellState.Solid);
            ApplySurfaces(leaf, axis, surfaces, min, size);

            Span<Vector3> corners = stackalloc Vector3[8];
            for (int c = 0; c < 8; c++)
            {
                var p = OctreeCellGeometry.Corner(leaf, min, size, (OctreeCorner)c);
                if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z))
                    return false;
                corners[c] = p;
            }

            Span<OctreeCellGeometry.SurfacePatch> patches = stackalloc OctreeCellGeometry.SurfacePatch[6];
            for (int f = 0; f < 6; f++)
                patches[f] = OctreeCellGeometry.Face(leaf, min, size, (OctreeFace)f);

            var top = patches[(int)OctreeFace.Top];
            var bottom = patches[(int)OctreeFace.Bottom];
            if (OctreeCellGeometry.IsVerticalCell(top, bottom))
            {
                if (top.A.Y < bottom.A.Y || top.B.Y < bottom.D.Y || top.C.Y < bottom.C.Y || top.D.Y < bottom.B.Y)
                    return false;
                return true;
            }

            var center = Vector3.Zero;
            for (int c = 0; c < 8; c++)
                center += corners[c] / 8f;

            float epsilon = 1e-9f * size * size * size;
            for (int f = 0; f < 6; f++)
            {
                var patch = patches[f];
                for (int u = 0; u <= 2; u++)
                {
                    for (int v = 0; v <= 2; v++)
                    {
                        float s = u / 2f;
                        float t = v / 2f;
                        var normal = patch.Normal(s, t);
                        if (Vector3.Dot(normal, patch.Point(s, t) - center) < -epsilon)
                            return false;
                    }
                }
            }
            return true;
        }

        private static void ApplySurfaces(EditableOctreeNode leaf, byte axis, float[] surfaces,
            Vector3 min, float size)
        {
            int l0 = Lateral0[axis];
            int l1 = Lateral1[axis];
            float axisMin = Component(min, axis);
            for (int c = 0; c < 8; c++)
            {
                var unit = EditableOctreeWorld.CornerUnitOffset((OctreeCorner)c);
                int u = Component(unit, l0);
                int v = Component(unit, l1);
                int idx = u + (v << 1);
                bool high = Component(unit, axis) == 1;
                float value = high ? surfaces[4 + idx] : surfaces[idx];
                float nominal = axisMin + (Component(unit, axis) * size);
                float displacement = (value - nominal) / size;
                var delta = Vector3.Zero;
                switch (axis)
                {
                    case 0: delta.X = displacement; break;
                    case 1: delta.Y = displacement; break;
                    default: delta.Z = displacement; break;
                }
                leaf.AddCornerDisplacement((OctreeCorner)c, delta);
            }
        }

        // ------------------------------------------------ phase B: emit

        private EditableOctreeNode Emit(EditableOctreeNode node, Vector3 min, float size, int depth)
        {
            _ct.ThrowIfCancellationRequested();
            if (depth > 40)
                throw new InvalidOperationException("Octree depth exceeded the quantization guard.");
            if (!node.IsInternal)
            {
                _emittedLeaves++;
                return CopyLeaf(node);
            }

            if (_plans.Remove(node, out var plan))
            {
                var leaf = Materialize(plan, min, size);
                _emittedLeaves++;
                if (plan.Error > 0)
                {
                    _emittedErrorSum += plan.Error;
                    if (plan.Error > _maxEmittedError)
                        _maxEmittedError = plan.Error;
                }
                return leaf;
            }

            var children = new EditableOctreeNode[8];
            float half = size * 0.5f;
            for (int i = 0; i < 8; i++)
            {
                var offset = new Vector3(i & 1, (i >> 1) & 1, (i >> 2) & 1) * half;
                children[i] = Emit(node.GetChildOrThrow((byte)i), min + offset, half, depth + 1);
            }
            return EditableOctreeNode.CreateGeneratedBranch(children);
        }

        private EditableOctreeNode Materialize(Plan plan, Vector3 min, float size)
        {
            if (plan.Kind == PlanKind.Empty)
                return new EditableOctreeNode(OctreeCellState.Empty);

            var leaf = new EditableOctreeNode(OctreeCellState.Solid);
            leaf.SetLayeredState(plan.Payload.Block, plan.Payload.Resource, plan.Payload.Cover,
                plan.Payload.Effect, plan.Payload.FluidLevel, plan.Payload.Submerged);
            if (plan.FaceMaterials is not null)
            {
                for (int f = 0; f < 6; f++)
                    leaf.SetStoredFaceMaterial((OctreeFace)f, plan.FaceMaterials[f]);
            }
            if (plan.Kind == PlanKind.Heightfield)
                ApplySurfaces(leaf, plan.Axis, plan.Surfaces!, min, size);

            if (plan.Error > 0)
                _leafErrors[leaf] = plan.Error;
            return leaf;
        }

        private static EditableOctreeNode CopyLeaf(EditableOctreeNode node)
        {
            var copy = new EditableOctreeNode(node.LeafState);
            copy.CopyLeafPayloadFrom(node);
            return copy;
        }

        private EditableOctreeNode CopyTree(EditableOctreeNode node, int depth)
        {
            _ct.ThrowIfCancellationRequested();
            _nodeVisits++;
            if (depth > 40)
                throw new InvalidOperationException("Octree depth exceeded the quantization guard.");
            if (!node.IsInternal)
                return CopyLeaf(node);

            var children = new EditableOctreeNode[8];
            for (int i = 0; i < 8; i++)
                children[i] = CopyTree(node.GetChildOrThrow((byte)i), depth + 1);
            return EditableOctreeNode.CreateGeneratedBranch(children);
        }

        // ------------------------------------------------ tally / exposure

        private TallySet TallyLeaf(EditableOctreeNode leaf, Vector3 min, float size)
        {
            var key = MaterialOf(leaf);
            double exposedArea = 0;
            for (int f = 0; f < 6; f++)
            {
                var face = (OctreeFace)f;
                var patch = OctreeCellGeometry.Face(leaf, min, size, face);
                var normal = patch.Normal(0.5f, 0.5f);
                if (normal.LengthSquared() <= 0)
                    continue;
                normal = Vector3.Normalize(normal);
                var center = (patch.A + patch.B + patch.C + patch.D) * 0.25f;
                var probe = center + (normal * (size * 0.5f));
                if (IsOccupiedAt(probe))
                    continue;
                exposedArea += PatchArea(patch);
            }
            return new TallySet(key, new PayloadWeight(exposedArea, (double)size * size * size));
        }

        private static double PatchArea(OctreeCellGeometry.SurfacePatch patch)
        {
            double a = Vector3.Cross(patch.B - patch.A, patch.C - patch.A).Length() * 0.5;
            double b = Vector3.Cross(patch.C - patch.A, patch.D - patch.A).Length() * 0.5;
            return a + b;
        }

        private TallySet? MergeTallies(Summary[] children)
        {
            Dictionary<MaterialKey, PayloadWeight>? merged = null;
            foreach (var child in children)
            {
                if (!child.Tally.HasValue)
                    continue;
                merged ??= new Dictionary<MaterialKey, PayloadWeight>();
                var tally = child.Tally.Value;
                MaterialKey[] keys;
                if (tally.Map is null)
                {
                    keys = [tally.Key];
                }
                else
                {
                    // Fixed key order: string hashing is randomised per process, so dictionary iteration
                    // order is not a safe accumulation order for floating-point weights.
                    keys = tally.Map.Keys.ToArray();
                    Array.Sort(keys);
                }
                foreach (var key in keys)
                {
                    var value = tally.Map is null ? tally.Weight : tally.Map[key];
                    merged.TryGetValue(key, out var existing);
                    merged[key] = new PayloadWeight(
                        existing.ExposedArea + value.ExposedArea,
                        existing.Volume + value.Volume);
                    if (merged.Count > MaxTallyEntries)
                        return null;
                }
            }
            return merged is null ? null : new TallySet(merged);
        }

        private bool IsOccupiedAt(Vector3 point)
        {
            var node = _root;
            var min = _bounds.Origin;
            float size = _bounds.Size;
            for (int depth = 0; depth < 64; depth++)
            {
                if (point.X < min.X - _sourceEps || point.Y < min.Y - _sourceEps || point.Z < min.Z - _sourceEps
                    || point.X > min.X + size + _sourceEps || point.Y > min.Y + size + _sourceEps
                    || point.Z > min.Z + size + _sourceEps)
                    return false;
                if (!node.IsInternal)
                    return node.LeafState == OctreeCellState.Solid;

                float half = size * 0.5f;
                byte index = (byte)((point.X >= min.X + half ? 1 : 0)
                    | (point.Y >= min.Y + half ? 2 : 0)
                    | (point.Z >= min.Z + half ? 4 : 0));
                min += new Vector3(index & 1, (index >> 1) & 1, (index >> 2) & 1) * half;
                size = half;
                node = node.GetChildOrThrow(index);
            }
            return false;
        }

        // ------------------------------------------------ boundary / measurement

        private QuantizationBoundary ComputeBoundary(EditableOctreeNode output)
        {
            var faces = new QuantizationBoundaryFace[6];
            var counts = new int[6];
            var solid = new bool[6];
            var maxSize = new float[6];
            var maxError = new double[6];

            var stack = new Stack<(EditableOctreeNode Node, Vector3 Min, float Size)>();
            stack.Push((output, _bounds.Origin, _bounds.Size));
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

                for (int f = 0; f < 6; f++)
                {
                    var face = (OctreeFace)f;
                    int axis = FaceAxis(face);
                    bool maxSide = face is OctreeFace.Right or OctreeFace.Top or OctreeFace.Back;
                    float coord = maxSide ? Component(min, axis) + size : Component(min, axis);
                    float target = maxSide
                        ? Component(_bounds.Origin, axis) + _bounds.Size
                        : Component(_bounds.Origin, axis);
                    if (MathF.Abs(coord - target) > MathF.Max(1e-4f, _bounds.Size * 1e-5f))
                        continue;

                    counts[f]++;
                    if (node.LeafState == OctreeCellState.Solid)
                        solid[f] = true;
                    if (size > maxSize[f])
                        maxSize[f] = size;
                    double error = _leafErrors.TryGetValue(node, out double e) ? e : 0;
                    if (error > maxError[f])
                        maxError[f] = error;
                }
            }

            for (int f = 0; f < 6; f++)
            {
                faces[f] = new QuantizationBoundaryFace
                {
                    Face = (OctreeFace)f,
                    LeafCount = counts[f],
                    HasSolidLeaves = solid[f],
                    MaxLeafSize = maxSize[f],
                    MaxError = maxError[f],
                };
            }
            return new QuantizationBoundary { Faces = faces };
        }

        private static void CountTree(EditableOctreeNode node, float size,
            out int nodes, out int leaves, out SortedDictionary<float, int> sizes)
        {
            nodes = 0;
            leaves = 0;
            sizes = new SortedDictionary<float, int>();
            var stack = new Stack<(EditableOctreeNode Node, float Size)>();
            stack.Push((node, size));
            while (stack.Count > 0)
            {
                var (current, currentSize) = stack.Pop();
                nodes++;
                if (!current.IsInternal)
                {
                    leaves++;
                    sizes[currentSize] = sizes.GetValueOrDefault(currentSize) + 1;
                    continue;
                }
                float half = currentSize * 0.5f;
                for (byte i = 0; i < 8; i++)
                    stack.Push((current.GetChildOrThrow(i), half));
            }
        }

        // ------------------------------------------------ small helpers

        private void Reject(QuantizationRejection reason)
        {
            if (reason == QuantizationRejection.None)
                return;
            _rejections[reason] = _rejections.GetValueOrDefault(reason) + 1;
        }

        private static PayloadKey PayloadOf(EditableOctreeNode node) =>
            new(node.BlockId, node.ResourceId, node.CoverId, node.EffectId,
                node.FluidLevel, node.SubmergedFluidId);

        private static MaterialKey MaterialOf(EditableOctreeNode node) =>
            new(PayloadOf(node), FaceKeyOf(node));

        private static FaceKey FaceKeyOf(EditableOctreeNode node) => new(
            node.GetStoredFaceMaterial(OctreeFace.Top),
            node.GetStoredFaceMaterial(OctreeFace.Bottom),
            node.GetStoredFaceMaterial(OctreeFace.Left),
            node.GetStoredFaceMaterial(OctreeFace.Right),
            node.GetStoredFaceMaterial(OctreeFace.Front),
            node.GetStoredFaceMaterial(OctreeFace.Back));

        private static float Component(Vector3 value, int axis) =>
            axis == 0 ? value.X : axis == 1 ? value.Y : value.Z;

        private static int Component((int X, int Y, int Z) value, int axis) =>
            axis == 0 ? value.X : axis == 1 ? value.Y : value.Z;
    }

    // ---------------------------------------------------------------------------------------------------
    // Internal data types
    // ---------------------------------------------------------------------------------------------------

    private readonly struct TallySet
    {
        public readonly MaterialKey Key;
        public readonly PayloadWeight Weight;
        public readonly Dictionary<MaterialKey, PayloadWeight>? Map;

        public TallySet(MaterialKey key, PayloadWeight weight)
        {
            Key = key;
            Weight = weight;
            Map = null;
        }

        public TallySet(Dictionary<MaterialKey, PayloadWeight> map)
        {
            Key = default;
            Weight = default;
            Map = map;
        }

        public int Count => Map is null ? 1 : Map.Count;
    }

    private sealed class Summary
    {
        public bool AllEmpty;
        public bool HasSolid;
        public bool HasFluid;
        public bool AllFullCubeSolid;
        public bool PayloadUniform;
        public bool TallyOverflow;
        public int SourceNodes;
        public int SourceLeaves;
        public MaterialKey UniformMaterial;
        public Envelope[]? Envelopes;
        public TallySet? Tally;
    }

    private sealed class Envelope
    {
        public readonly float[] Min;
        public readonly float[] Max;
        public readonly byte[] Flags;
        // Exact lateral-vertex samples (used for fitting), and per-cell extrema (used for
        // conservative validation). Keeping them separate avoids biasing the bilinear fit by
        // treating a cell's extremum as a point sample at the cell centre.
        public readonly float[] MinV;
        public readonly float[] MaxV;
        public readonly byte[] FlagsV;

        public Envelope(int resolution)
        {
            int length = resolution * resolution;
            int vertexLength = (resolution + 1) * (resolution + 1);
            Min = new float[length];
            Max = new float[length];
            Flags = new byte[length];
            MinV = new float[vertexLength];
            MaxV = new float[vertexLength];
            FlagsV = new byte[vertexLength];
        }
    }

    private enum PlanKind : byte
    {
        Empty,
        FullCube,
        Heightfield,
    }

    private sealed class Plan
    {
        public PlanKind Kind;
        public byte Axis;
        public float[]? Surfaces;
        public PayloadKey Payload;
        public string?[]? FaceMaterials;
        public float Error;

        public static Plan Empty() => new() { Kind = PlanKind.Empty };

        public static Plan FullCube(PayloadKey payload, string?[]? faces) => new()
        {
            Kind = PlanKind.FullCube,
            Payload = payload,
            FaceMaterials = faces,
        };

        public static Plan Heightfield(byte axis, float[] surfaces, PayloadKey payload,
            string?[]? faces, float error) => new()
        {
            Kind = PlanKind.Heightfield,
            Axis = axis,
            Surfaces = surfaces,
            Payload = payload,
            FaceMaterials = faces,
            Error = error,
        };
    }

    private readonly record struct PayloadWeight(double ExposedArea, double Volume);

    private readonly record struct PayloadKey(
        string? Block, string? Resource, string? Cover, string? Effect, byte FluidLevel, string? Submerged)
        : IComparable<PayloadKey>
    {
        public int CompareTo(PayloadKey other)
        {
            int order = string.CompareOrdinal(Block, other.Block);
            if (order != 0) return order;
            order = string.CompareOrdinal(Resource, other.Resource);
            if (order != 0) return order;
            order = string.CompareOrdinal(Cover, other.Cover);
            if (order != 0) return order;
            order = string.CompareOrdinal(Effect, other.Effect);
            if (order != 0) return order;
            order = FluidLevel.CompareTo(other.FluidLevel);
            if (order != 0) return order;
            return string.CompareOrdinal(Submerged, other.Submerged);
        }
    }

    /// <summary>Per-face material overrides in <see cref="OctreeFace"/> order (Top..Back).</summary>
    private readonly record struct FaceKey(
        string? Top, string? Bottom, string? Left, string? Right, string? Front, string? Back)
        : IComparable<FaceKey>
    {
        public string?[]? ToArrayOrNull()
        {
            if (Top is null && Bottom is null && Left is null && Right is null && Front is null && Back is null)
                return null;
            return [Top, Bottom, Left, Right, Front, Back];
        }

        public int CompareTo(FaceKey other)
        {
            int order = string.CompareOrdinal(Top, other.Top);
            if (order != 0) return order;
            order = string.CompareOrdinal(Bottom, other.Bottom);
            if (order != 0) return order;
            order = string.CompareOrdinal(Left, other.Left);
            if (order != 0) return order;
            order = string.CompareOrdinal(Right, other.Right);
            if (order != 0) return order;
            order = string.CompareOrdinal(Front, other.Front);
            if (order != 0) return order;
            return string.CompareOrdinal(Back, other.Back);
        }
    }

    /// <summary>
    /// A complete representative material (layered payload plus its per-face overrides). Selecting a
    /// whole key avoids synthesising a payload/face combination that no source leaf actually had.
    /// </summary>
    private readonly record struct MaterialKey(PayloadKey Payload, FaceKey Faces) : IComparable<MaterialKey>
    {
        public int CompareTo(MaterialKey other)
        {
            int order = Payload.CompareTo(other.Payload);
            return order != 0 ? order : Faces.CompareTo(other.Faces);
        }
    }

}
