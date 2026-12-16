using System.Diagnostics;
using System.Numerics;
using LunarRay.Core.World;
using static LunarRay.Core.Mesher.SurfaceOctree;
using static LunarRay.Core.Mesher.SurfaceClipping;
using OctreeNode = LunarRay.Core.Mesher.SurfaceOctree.Node;
using Plane = LunarRay.Core.Mesher.SurfaceClipping.Plane;

namespace LunarRay.Core.Mesher;

public static class AdaptiveSurfaceMesher
{
    public static SurfaceMesh Build(SurfaceOctree target, ISurfaceContent content,
        IReadOnlyList<MeshNeighbor>? neighbors = null, SurfaceTextureSpace textureSpace = SurfaceTextureSpace.World,
        CancellationToken cancellation = default, bool smoothNormals = true,
        SurfaceMeshMetrics? metrics = null)
        => Build(target, content, RenderQuality.Default, neighbors, textureSpace, cancellation, smoothNormals, metrics);

    /// <summary>
    /// Builds a surface snapshot using an explicit, immutable per-operation quality. The
    /// tessellation scale is captured by this call; concurrent jobs may use different values.
    /// </summary>
    public static SurfaceMesh Build(SurfaceOctree target, ISurfaceContent content, RenderQuality quality,
        IReadOnlyList<MeshNeighbor>? neighbors = null, SurfaceTextureSpace textureSpace = SurfaceTextureSpace.World,
        CancellationToken cancellation = default, bool smoothNormals = true,
        SurfaceMeshMetrics? metrics = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(content);
        long start = GC.GetAllocatedBytesForCurrentThread();
        var mesh = new BuildContext(target, content, quality, neighbors ?? [], textureSpace, cancellation,
            smoothNormals, metrics).Run();
        return mesh with { Stats = mesh.Stats with { AllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - start } };
    }

    internal sealed record Fragment(Vector3[] Points, Vector3 Normal, SurfaceMaterial Material,
        SurfaceMaterial? BackMaterial = null, OctreeCellGeometry.SurfacePatch? SmoothPatch = null);

    private readonly record struct ClipVolume(Box Bounds, Plane[] Planes);

    private sealed class BuildContext
    {
        private readonly SurfaceOctree _target;
        private readonly ISurfaceContent _content;
        private readonly RenderQuality _quality;
        private readonly IReadOnlyList<MeshNeighbor> _neighbors;
        private readonly CancellationToken _cancellation;
        private readonly SurfaceTextureSpace _textureSpace;
        private readonly bool _smoothNormals;
        private readonly SurfaceMeshMetrics? _metrics;
        private readonly List<(OctreeNode Root, Vector3 Shift, float Tessellation)> _roots = [];
        private readonly List<Fragment> _fragments = [];
        private readonly Dictionary<(OctreeNode OctreeNode, Vector3 Shift, string Id), OctreeCellGeometry.SurfacePatch[]> _fluidPatches = [];
        private readonly Dictionary<OctreeNode, ClipVolume[]> _solidPieces = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<(OctreeNode Node, Vector3 Shift, string Id), ClipVolume[]> _fluidPieces = [];
        // Reused across EmitPolygon calls (warped patches emit one per grid cell) to avoid one
        // list allocation per polygon on the mesh worker. EmitPolygon is not re-entrant.
        private readonly List<Vector3[]> _polygonParts = [];
        private readonly List<(Vector3[] Polygon, SurfaceMaterial Back)> _polygonInterfaces = [];
        private readonly List<(OctreeNode Node, Vector3 Shift)> _leafCandidates = [];
        private readonly List<(OctreeNode Node, Vector3 Shift)> _patchCandidates = [];
        private readonly List<Vector3[]> _coverFragments = [];
        private readonly Plane[] _boxPlanesScratch = new Plane[6];
        private Plane[] _shiftedPlanesScratch = new Plane[8];
        private int _branches;
        private int _clips;

        public BuildContext(SurfaceOctree target, ISurfaceContent content, RenderQuality quality,
            IReadOnlyList<MeshNeighbor> neighbors, SurfaceTextureSpace textureSpace,
            CancellationToken cancellation, bool smoothNormals, SurfaceMeshMetrics? metrics = null)
        {
            _target = target;
            _content = content;
            _quality = quality;
            _neighbors = neighbors;
            _textureSpace = textureSpace;
            _smoothNormals = smoothNormals;
            _cancellation = cancellation;
            _metrics = metrics;
            _roots.Add((target.Root, Vector3.Zero, quality.EffectiveTessellationScale));
            foreach (var neighbor in neighbors.OrderBy(n => n.Region.Origin.X).ThenBy(n => n.Region.Origin.Y)
                .ThenBy(n => n.Region.Origin.Z).ThenBy(n => n.Region.Size))
            {
                if (neighbor.Snapshot is { } snapshot && !neighbor.IsOutsideWorld)
                    _roots.Add((snapshot.Root, snapshot.Region.Origin - target.Region.Origin,
                        float.IsFinite(neighbor.TessellationScale) && neighbor.TessellationScale > 0
                            ? Math.Clamp(neighbor.TessellationScale, 0.1f, 2.0f)
                            : 1f));
            }
        }

        public SurfaceMesh Run()
        {
            long tVisit = _metrics is null ? 0 : Stopwatch.GetTimestamp();
            Visit(_target.Root, 63);
            if (_metrics is not null)
            {
                _metrics.TraversalTicks += Stopwatch.GetTimestamp() - tVisit;
                _metrics.Branches = _branches;
            }
            long tSeam = _metrics is null ? 0 : Stopwatch.GetTimestamp();
            var seamPoints = CollectSeamPoints();
            if (_metrics is not null)
                _metrics.SeamTicks += Stopwatch.GetTimestamp() - tSeam;
            long tAssembly = _metrics is null ? 0 : Stopwatch.GetTimestamp();
            var mesh = SurfaceAssembly.Build(_fragments, _target.Region.Origin, _content,
                _neighbors.Where(n => n.Snapshot is null && !n.IsOutsideWorld).Select(n => n.Region).Distinct().ToArray(),
                seamPoints, _target.Region.Size, _quality.EffectiveTessellationScale,
                _textureSpace, _branches, _clips, _smoothNormals, _cancellation, _metrics);
            if (_metrics is not null)
                _metrics.AssemblyTicks += Stopwatch.GetTimestamp() - tAssembly;
            return mesh;
        }

        private Vector3[] CollectSeamPoints()
        {
            var points = new HashSet<Vector3>();
            var targetBox = _target.Root.Nominal;
            foreach (var (neighbor, shift, tessellation) in _roots.Skip(1))
            {
                var box = neighbor.Nominal.Shift(shift);
                if (!box.Overlaps(targetBox) || box.OverlapsInterior(targetBox))
                    continue;
                var seam = new Box(Vector3.Max(box.Min, targetBox.Min), Vector3.Min(box.Max, targetBox.Max));
                if (seam.Min.X == seam.Max.X) Collect(0, seam, neighbor, shift, tessellation);
                if (seam.Min.Y == seam.Max.Y) Collect(1, seam, neighbor, shift, tessellation);
                if (seam.Min.Z == seam.Max.Z) Collect(2, seam, neighbor, shift, tessellation);
            }
            return points.OrderBy(p => p.X).ThenBy(p => p.Y).ThenBy(p => p.Z).ToArray();

            void Collect(int axis, Box seam, OctreeNode neighbor, Vector3 shift, float neighborTessellation)
            {
                Traverse(_target.Root, Vector3.Zero, _quality.EffectiveTessellationScale);
                Traverse(neighbor, shift, neighborTessellation);

                void Traverse(OctreeNode node, Vector3 offset, float tessellation)
                {
                    _cancellation.ThrowIfCancellationRequested();
                    if (node.Empty || !node.Bounds.Shift(offset).Overlaps(seam))
                        return;
                    if (node.Children is { } children)
                    {
                        foreach (var child in children)
                            Traverse(child, offset, tessellation);
                        return;
                    }
                    if (!node.Leaf!.Block.IsFluid)
                    {
                        for (int f = 0; f < 6; f++)
                        {
                            var patch = SolidPatch(node, (OctreeFace)f);
                            AddPatch(patch, offset, patch.Segments(tessellation));
                        }
                    }
                    if (FluidId(node) is { } fluid)
                    {
                        foreach (var patch in FluidPatches(node, offset, fluid))
                            AddPatch(patch, Vector3.Zero, patch.Segments(tessellation));
                    }
                }

                void AddPatch(OctreeCellGeometry.SurfacePatch p, Vector3 offset, int segments)
                {
                    AddEdge(p.A + offset, p.B + offset, segments);
                    AddEdge(p.B + offset, p.C + offset, segments);
                    AddEdge(p.C + offset, p.D + offset, segments);
                    AddEdge(p.D + offset, p.A + offset, segments);
                }

                void AddEdge(Vector3 a, Vector3 b, int segments)
                {
                    float plane = Axis(seam.Min);
                    float da = Axis(a) - plane, db = Axis(b) - plane;
                    if (da == 0 && db == 0)
                    {
                        // The edge lies in the shared plane. Both sides must agree on every
                        // tessellated boundary vertex, so contribute this side's interior points;
                        // the other side contributes its own. The union becomes the seam.
                        Add(a);
                        Add(b);
                        for (int i = 1; i < segments; i++)
                            Add(Vector3.Lerp(a, b, (float)i / segments));
                        return;
                    }
                    if (da == 0) Add(a);
                    if (db == 0) Add(b);
                    if (da * db < 0) Add(Vector3.Lerp(a, b, da / (da - db)));
                }

                float Axis(Vector3 p) => axis == 0 ? p.X : axis == 1 ? p.Y : p.Z;

                void Add(Vector3 p)
                {
                    if (seam.Overlaps(new Box(p, p)))
                        points.Add(p);
                }
            }
        }

        private void Visit(OctreeNode node, int faces)
        {
            _cancellation.ThrowIfCancellationRequested();
            _branches++;
            if (node.Empty)
                return;
            if (node.FullOpaque)
            {
                for (int face = 0; face < 6; face++)
                {
                    if ((faces & (1 << face)) == 0)
                        continue;
                    if (_metrics is not null) _metrics.FacesConsidered++;
                    bool covered = FaceCovered(node, (OctreeFace)face);
                    if (covered)
                    {
                        if (_metrics is not null) _metrics.FacesCoveredCulled++;
                        faces &= ~(1 << face);
                    }
                }
                if (faces == 0)
                    return;
            }
            if (node.Children is { } children)
            {
                for (int i = 0; i < children.Length; i++)
                    Visit(children[i], node.FullOpaque ? faces & BoundaryFaces(i) : 63);
                return;
            }

            var leaf = node.Leaf!;
            if (_metrics is not null) _metrics.Leaves++;
            if (!leaf.Block.IsFluid)
            {
                long tCandidates = _metrics is null ? 0 : Stopwatch.GetTimestamp();
                var solidCandidates = CollectCandidates(node, true);
                if (_metrics is not null)
                {
                    _metrics.CandidateTicks += Stopwatch.GetTimestamp() - tCandidates;
                    _metrics.Candidates += solidCandidates.Count;
                }
                for (int f = 0; f < 6; f++)
                {
                    if ((faces & (1 << f)) != 0)
                    {
                        var octreeFace = (OctreeFace)f;
                        if (_metrics is not null) _metrics.FacesConsidered++;
                        var patch = SolidPatch(node, octreeFace);
                        long tMaterial = _metrics is null ? 0 : Stopwatch.GetTimestamp();
                        var material = Material(leaf.Data, octreeFace, leaf.Block);
                        if (_metrics is not null)
                            _metrics.MaterialTicks += Stopwatch.GetTimestamp() - tMaterial;
                        EmitPatch(node, octreeFace, patch, material, null, solidCandidates);
                    }
                }
            }
            if (FluidId(node) is { } fluid)
            {
                long tCandidates = _metrics is null ? 0 : Stopwatch.GetTimestamp();
                var fluidCandidates = CollectCandidates(node, false);
                if (_metrics is not null)
                {
                    _metrics.CandidateTicks += Stopwatch.GetTimestamp() - tCandidates;
                    _metrics.Candidates += fluidCandidates.Count;
                }
                var patches = FluidPatches(node, Vector3.Zero, fluid);
                for (int f = 0; f < 6; f++)
                {
                    if ((OctreeFace)f != OctreeFace.Bottom)
                        EmitPatch(node, (OctreeFace)f, patches[f],
                            new SurfaceMaterial(fluid, null, null, null, (OctreeFace)f, SurfaceOpacity.Translucent, SurfaceFeather.None, false), fluid, fluidCandidates);
                }
            }
        }

        private static int BoundaryFaces(int child) =>
            (1 << ((child & 2) != 0 ? (int)OctreeFace.Top : (int)OctreeFace.Bottom))
            | (1 << ((child & 1) != 0 ? (int)OctreeFace.Right : (int)OctreeFace.Left))
            | (1 << ((child & 4) != 0 ? (int)OctreeFace.Back : (int)OctreeFace.Front));

        private bool FaceCovered(OctreeNode node, OctreeFace face)
        {
            var patch = OctreeCellGeometry.Face(UnitCell, node.Min, node.Size, face);
            var normal = Vector3.Normalize(patch.Normal(0, 0));
            var query = Box.Around(patch.A, patch.B, patch.C, patch.D);
            if (TryCoveredByOpaqueCell(node, patch, normal, query))
            {
                if (_metrics is not null) _metrics.CoverageFastPath++;
                return true;
            }
            if (_metrics is not null) _metrics.CoverageFallback++;

            var points = new[] { patch.A, patch.B, patch.C, patch.D };
            var fragments = _coverFragments;
            fragments.Clear();
            fragments.Add(points);
            foreach (var (root, shift, _) in _roots)
                Cover(root, shift);
            return fragments.Count == 0;

            void Cover(OctreeNode other, Vector3 shift)
            {
                if (fragments.Count == 0 || other.Empty || ReferenceEquals(other, node)
                    || !other.Bounds.Shift(shift).Overlaps(query))
                    return;
                _branches++;
                if (other.FullOpaque)
                {
                    var nominal = other.Nominal.Shift(shift);
                    var center = (nominal.Min + nominal.Max) * 0.5f;
                    if (Vector3.Dot(center - patch.A, normal) > 0)
                    {
                        FillBoxPlanes(nominal, _boxPlanesScratch);
                        Clip(fragments, _boxPlanesScratch, normal, true);
                    }
                    return;
                }
                if (other.Children is { } children)
                    foreach (var child in children)
                        Cover(child, shift);
            }
        }

        /// <summary>
        /// Axis-aligned occupancy test. A full-opaque face is covered when the cell immediately
        /// outside it is itself opaque and spans the entire face, which is the common interior case
        /// and matches what the clip solver concludes (it also stops at the first opaque node).
        /// Anything else falls back to clipping.
        /// </summary>
        /// <remarks>
        /// Only meaningful for grid-aligned, face-adjacent regions (what the render pipeline feeds
        /// in). A caller passing overlapping or off-grid neighbour regions can see this cull a face
        /// the general solver would keep, so such callers should not rely on the shortcut.
        /// </remarks>
        private bool TryCoveredByOpaqueCell(OctreeNode node, OctreeCellGeometry.SurfacePatch patch, Vector3 normal,
            Box faceBounds)
        {
            // Sample just outside the face plane so the query lands in the neighbour cell rather
            // than on the shared boundary.
            var probe = ((faceBounds.Min + faceBounds.Max) * 0.5f) + (normal * (node.Size * 0.01f));
            for (int i = 0; i < _roots.Count; i++)
            {
                var (root, shift, _) = _roots[i];
                if (!ContainsPoint(root.Nominal.Shift(shift), probe))
                    continue;
                if (FindLeaf(root, probe - shift) is not { } cell || ReferenceEquals(cell, node) || !cell.FullOpaque)
                    continue;
                var nominal = cell.Nominal.Shift(shift);
                var center = (nominal.Min + nominal.Max) * 0.5f;
                if (Vector3.Dot(center - patch.A, normal) <= 0)
                    continue;
                if (ContainsPoint(nominal, patch.A) && ContainsPoint(nominal, patch.B)
                    && ContainsPoint(nominal, patch.C) && ContainsPoint(nominal, patch.D))
                    return true;
            }
            return false;

            static bool ContainsPoint(Box box, Vector3 point)
            {
                // Strict epsilon: a corner even marginally outside the occluder means a sliver of
                // face is exposed, which must not be culled.
                const float tolerance = Epsilon;
                return point.X >= box.Min.X - tolerance && point.X <= box.Max.X + tolerance
                    && point.Y >= box.Min.Y - tolerance && point.Y <= box.Max.Y + tolerance
                    && point.Z >= box.Min.Z - tolerance && point.Z <= box.Max.Z + tolerance;
            }
        }

        /// <summary>
        /// Descends to the first opaque or empty node containing <paramref name="point"/>. It stops
        /// at an opaque node rather than descending through it, matching the general solver, so a
        /// refined-but-uniformly-opaque neighbour still yields a covering cell.
        /// </summary>
        private static OctreeNode? FindLeaf(OctreeNode node, Vector3 point)
        {
            while (true)
            {
                if (node.Empty)
                    return null;
                if (node.FullOpaque || node.Children is not { } children)
                    return node;
                var centre = node.Nominal.Min + (new Vector3(node.Size) * 0.5f);
                int index = (point.X >= centre.X ? 1 : 0)
                    | (point.Y >= centre.Y ? 2 : 0)
                    | (point.Z >= centre.Z ? 4 : 0);
                node = children[index];
            }
        }

        private static readonly EditableOctreeNode UnitCell = new(OctreeCellState.Solid);

        private static OctreeCellGeometry.SurfacePatch SolidPatch(OctreeNode node, OctreeFace face) =>
            node.Leaf!.Patches is { } patches ? patches[(int)face] : OctreeCellGeometry.Face(UnitCell, node.Min, node.Size, face);

        private SurfaceMaterial Material(EditableOctreeNode leaf, OctreeFace face, BlockSurface block)
            => new(leaf.ResolveSurfaceBase(face) ?? "default", leaf.ResourceId,
                leaf.CoverId, leaf.EffectId, face, block.Opacity,
                _content.Feather(leaf.BlockId, leaf.ResourceId, leaf.CoverId),
                _content.AllowsBiomeBlend(leaf.BlockId, leaf.ResourceId, leaf.CoverId));

        private void EmitPatch(OctreeNode owner, OctreeFace face, OctreeCellGeometry.SurfacePatch patch,
            SurfaceMaterial material, string? fluid, List<(OctreeNode Node, Vector3 Shift)>? occluderCandidates = null)
        {
            // Keep planar faces whole for material grouping. Split a warped face once
            // along its render diagonal, then find possible occluders for the face.
            List<(OctreeNode Node, Vector3 Shift)> candidates;
            if (occluderCandidates is not null)
            {
                candidates = occluderCandidates;
            }
            else
            {
                long tCandidates = _metrics is null ? 0 : Stopwatch.GetTimestamp();
                candidates = _patchCandidates;
                candidates.Clear();
                var patchBounds = Box.Around(patch.A, patch.B, patch.C, patch.D);
                foreach (var (root, shift, _) in _roots)
                    Collect(root, shift);
                if (_metrics is not null)
                {
                    _metrics.CandidateTicks += Stopwatch.GetTimestamp() - tCandidates;
                    _metrics.Candidates += candidates.Count;
                }

                void Collect(OctreeNode node, Vector3 shift)
                {
                    _cancellation.ThrowIfCancellationRequested();
                    if (node.Empty || !node.Bounds.Shift(shift).Overlaps(patchBounds))
                        return;
                    if (ReferenceEquals(node, owner) && fluid is null)
                        return;
                    if (node.Children is { } children &&
                        (!node.FullOpaque || node.Nominal.Shift(shift).OverlapsInterior(owner.Nominal)))
                    {
                        _branches++;
                        foreach (var child in children)
                            Collect(child, shift);
                        return;
                    }
                    candidates.Add((node, shift));
                }
            }
            long tEmit = _metrics is null ? 0 : Stopwatch.GetTimestamp();
            if (IsPlanar(patch))
            {
                if (_metrics is not null) _metrics.FacesPlanar++;
                if (_metrics is not null) _metrics.Polygons++;
                EmitPolygon([patch.A, patch.B, patch.C, patch.D], null);
            }
            else
            {
                int segments = patch.Segments(_quality.EffectiveTessellationScale);
                if (_metrics is not null)
                {
                    switch (segments)
                    {
                        case <= 1: _metrics.Seg1++; break;
                        case 2: _metrics.Seg2++; break;
                        case 4: _metrics.Seg4++; break;
                        default: _metrics.Seg8++; break;
                    }
                    _metrics.WarpErrorMilli += (long)((patch.A - patch.B + patch.C - patch.D).Length() * 250f);
                }
                if (_metrics is not null) _metrics.FacesTessellated++;
                if (_metrics is not null) _metrics.Polygons += segments * segments;
                float step = 1f / segments;
                for (int u = 0; u < segments; u++)
                {
                    float u0 = u * step, u1 = u0 + step;
                    for (int v = 0; v < segments; v++)
                    {
                        float v0 = v * step, v1 = v0 + step;
                        EmitPolygon(
                        [
                            patch.Point(u0, v0),
                            patch.Point(u1, v0),
                            patch.Point(u1, v1),
                            patch.Point(u0, v1),
                        ], patch);
                    }
                }
            }
            if (_metrics is not null)
                _metrics.EmissionTicks += Stopwatch.GetTimestamp() - tEmit;

            void EmitPolygon(Vector3[] polygon, OctreeCellGeometry.SurfacePatch? smooth)
            {
                if (!HasArea(polygon))
                    return;
                var normal = Vector3.Normalize(AreaNormal(polygon));
                var box = Box.Around(polygon);
                var remaining = _polygonParts;
                remaining.Clear();
                remaining.Add(polygon);
                var interfaces = _polygonInterfaces;
                interfaces.Clear();
                long tOcclude = _metrics is null ? 0 : Stopwatch.GetTimestamp();
                int clipsBefore = _clips;
                foreach (var (candidate, shift) in candidates)
                    Occlude(candidate, shift);
                if (_metrics is not null)
                {
                    _metrics.OcclusionTicks += Stopwatch.GetTimestamp() - tOcclude;
                    _metrics.Clips += _clips - clipsBefore;
                }
                foreach (var part in remaining)
                    _fragments.Add(new Fragment(part, normal, material, SmoothPatch: smooth));
                foreach (var (part, back) in interfaces)
                    _fragments.Add(new Fragment(part, normal, material, back, smooth));

                void Occlude(OctreeNode other, Vector3 shift)
                {
                    if (remaining.Count == 0 || other.Empty || !other.Bounds.Shift(shift).Overlaps(box))
                        return;
                    _branches++;
                    bool own = ReferenceEquals(other, owner);
                    bool keepCoincident = ComparePosition(owner.Min, other.Min + shift) < 0;
                    if (own && fluid is null)
                        return;
                    if (other.FullOpaque && !own && (other.Children is null || !other.Nominal.Shift(shift).OverlapsInterior(owner.Nominal)))
                    {
                        if (_metrics is not null) _metrics.ClipsOpaqueBox++;
                        FillBoxPlanes(other.Nominal.Shift(shift), _boxPlanesScratch);
                        Clip(remaining, _boxPlanesScratch, normal, keepCoincident);
                        return;
                    }
                    if (other.Children is { } children)
                    {
                        foreach (var child in children)
                            Occlude(child, shift);
                        return;
                    }

                    var leaf = other.Leaf!;
                    if (!leaf.Block.IsFluid && (leaf.Block.Opacity == SurfaceOpacity.Opaque || own))
                    {
                        if (_metrics is not null) _metrics.ClipsPieces++;
                        ClipVolumes(SolidPieces(other), shift, !own && keepCoincident);
                    }
                    else if (!own && fluid is null && !leaf.Block.IsFluid
                        && material.Opacity != SurfaceOpacity.Opaque)
                    {
                        var adjacent = Material(leaf.Data, Opposite(face), leaf.Block);
                        if (SameMedium(material, adjacent))
                        {
                            ClipVolumes(SolidPieces(other), shift, true);
                        }
                        else if (SolidPieces(other) is [var convex] && TryContactPlane(other, shift, Opposite(face), polygon))
                        {
                            var planes = ShiftPlanes(convex.Planes, shift);
                            // Assign a coincident interface to one owner regardless of build order.
                            if (CompareMaterial(material, adjacent) < 0)
                                foreach (var part in remaining)
                                {
                                    var contact = part;
                                    foreach (var plane in planes)
                                        if (contact.Length != 0)
                                            Split(contact, plane, out contact, out _);
                                    if (HasArea(contact))
                                        interfaces.Add((contact, adjacent));
                                }
                            Clip(remaining, planes, normal, true);
                        }
                    }
                    if (!own && fluid is not null && StringComparer.OrdinalIgnoreCase.Equals(FluidId(other), fluid))
                    {
                        var key = (other, shift, fluid);
                        if (!_fluidPieces.TryGetValue(key, out var pieces))
                        {
                            var patches = FluidPatches(other, shift, fluid);
                            var center = (patches[0].Point(0.5f, 0.5f) + patches[1].Point(0.5f, 0.5f)) / 2;
                            _fluidPieces.Add(key, pieces = ConvexPieces(patches, center));
                        }
                        ClipVolumes(pieces, Vector3.Zero, true);
                    }
                }

                void ClipVolumes(ClipVolume[] pieces, Vector3 shift, bool keepCoincident)
                {
                    var localBox = box.Shift(-shift);
                    var epsilon = new Vector3(Epsilon);
                    localBox = new Box(localBox.Min - epsilon, localBox.Max + epsilon);
                    foreach (var piece in pieces)
                    {
                        if (remaining.Count == 0)
                            break;
                        if (piece.Bounds.Overlaps(localBox))
                            Clip(remaining, ShiftPlanes(piece.Planes, shift), normal, keepCoincident);
                    }
                }
            }
        }

        private static bool SameMedium(SurfaceMaterial a, SurfaceMaterial b) => a.BaseId == b.BaseId
            && a.ResourceId == b.ResourceId && a.CoverId == b.CoverId && a.EffectId == b.EffectId && a.Opacity == b.Opacity;

        private static int CompareMaterial(SurfaceMaterial a, SurfaceMaterial b)
        {
            int order = StringComparer.Ordinal.Compare(a.BaseId, b.BaseId);
            if (order == 0) order = StringComparer.Ordinal.Compare(a.ResourceId, b.ResourceId);
            if (order == 0) order = StringComparer.Ordinal.Compare(a.CoverId, b.CoverId);
            if (order == 0) order = StringComparer.Ordinal.Compare(a.EffectId, b.EffectId);
            return order == 0 ? a.Opacity.CompareTo(b.Opacity) : order;
        }

        private static int ComparePosition(Vector3 a, Vector3 b)
        {
            int order = a.X.CompareTo(b.X);
            if (order == 0) order = a.Y.CompareTo(b.Y);
            return order == 0 ? a.Z.CompareTo(b.Z) : order;
        }

        private static OctreeFace Opposite(OctreeFace face) => (OctreeFace)((int)face ^ 1);

        private static bool TryContactPlane(OctreeNode node, Vector3 shift, OctreeFace face, Vector3[] points)
        {
            var patch = SolidPatch(node, face);
            var normal = AreaNormal(patch.A, patch.B, patch.C, patch.D);
            if (normal.LengthSquared() <= 0 || !IsPlanar(patch))
                return false;
            var plane = new Plane(Vector3.Normalize(normal), patch.A + shift);
            for (int i = 0; i < points.Length; i++)
            {
                if (Math.Abs(plane.Distance(points[i])) > Epsilon)
                    return false;
            }
            return true;
        }

        private static bool IsPlanar(OctreeCellGeometry.SurfacePatch patch)
        {
            var normal = Vector3.Cross(patch.B - patch.A, patch.D - patch.A);
            if (normal.LengthSquared() > 0)
                return MathF.Abs(Vector3.Dot(patch.C - patch.A, Vector3.Normalize(normal))) <= 1e-6f;
            return Vector3.Cross(patch.B - patch.A, patch.C - patch.A).LengthSquared() == 0;
        }

        private ReadOnlySpan<Plane> ShiftPlanes(Plane[] planes, Vector3 shift)
        {
            if (shift == Vector3.Zero)
                return planes;
            if (_shiftedPlanesScratch.Length < planes.Length)
                _shiftedPlanesScratch = new Plane[planes.Length];
            for (int i = 0; i < planes.Length; i++)
                _shiftedPlanesScratch[i] = planes[i].Shift(shift);
            return _shiftedPlanesScratch.AsSpan(0, planes.Length);
        }

        private void Clip(List<Vector3[]> fragments, ReadOnlySpan<Plane> planes, Vector3 normal, bool keepCoincident)
        {
            _cancellation.ThrowIfCancellationRequested();
            if (fragments.Count == 0 || planes.Length == 0)
                return;
            _clips++;
            Subtract(fragments, planes, normal, keepCoincident);
        }

        private List<(OctreeNode Node, Vector3 Shift)> CollectCandidates(OctreeNode owner, bool excludeOwner)
        {
            var candidates = _leafCandidates;
            candidates.Clear();
            foreach (var (root, shift, _) in _roots)
                Collect(root, shift);
            return candidates;

            void Collect(OctreeNode node, Vector3 shift)
            {
                _cancellation.ThrowIfCancellationRequested();
                if (node.Empty || !node.Bounds.Shift(shift).Overlaps(owner.Bounds))
                    return;
                if (excludeOwner && ReferenceEquals(node, owner))
                    return;
                if (node.Children is { } children &&
                    (!node.FullOpaque || node.Nominal.Shift(shift).OverlapsInterior(owner.Nominal)))
                {
                    _branches++;
                    foreach (var child in children)
                        Collect(child, shift);
                    return;
                }
                candidates.Add((node, shift));
            }
        }

        private ClipVolume[] SolidPieces(OctreeNode node)
        {
            if (!_solidPieces.TryGetValue(node, out var result))
            {
                var leaf = node.Leaf!;
                result = leaf.Patches is null
                    ? [new ClipVolume(node.Nominal, BoxPlanes(node.Nominal))]
                    : ConvexPieces(leaf.Patches, leaf.Center);
                _solidPieces.Add(node, result);
            }
            return result;
        }

        private static ClipVolume[] ConvexPieces(OctreeCellGeometry.SurfacePatch[] patches, Vector3 center)
        {
            int pointCount = patches.Length * 4;
            Vector3[]? rentedPoints = pointCount > 64 ? new Vector3[pointCount] : null;
            Span<Vector3> points = rentedPoints is not null ? rentedPoints : stackalloc Vector3[pointCount];
            for (int i = 0; i < patches.Length; i++)
            {
                var p = patches[i];
                int o = i * 4;
                points[o] = p.A;
                points[o + 1] = p.B;
                points[o + 2] = p.C;
                points[o + 3] = p.D;
            }

            var planes = new List<Plane>(patches.Length);
            bool allPlanar = true;
            bool brokeOutside = false;
            int nonDegenerateCount = 0;
            for (int i = 0; i < patches.Length; i++)
            {
                var patch = patches[i];
                if (!IsPlanar(patch))
                {
                    allPlanar = false;
                    break;
                }
                if (HasArea(patch.A, patch.B, patch.C, patch.D))
                    nonDegenerateCount++;
                var normal = AreaNormal(patch.A, patch.B, patch.C, patch.D);
                if (normal.LengthSquared() == 0)
                    continue;
                var plane = new Plane(Vector3.Normalize(normal), patch.A);
                bool outside = false;
                for (int k = 0; k < points.Length; k++)
                {
                    if (plane.Distance(points[k]) > Epsilon)
                    {
                        outside = true;
                        break;
                    }
                }
                if (outside)
                {
                    brokeOutside = true;
                    break;
                }
                planes.Add(plane);
            }
            if (allPlanar && !brokeOutside && planes.Count >= 4 && nonDegenerateCount == planes.Count)
            {
                bool allInside = true;
                for (int p = 0; p < planes.Count && allInside; p++)
                {
                    var plane = planes[p];
                    for (int k = 0; k < points.Length; k++)
                    {
                        if (plane.Distance(points[k]) > Epsilon)
                        {
                            allInside = false;
                            break;
                        }
                    }
                }
                if (allInside)
                    return [new ClipVolume(Box.Around(points), planes.ToArray())];
            }

            if (OctreeCellGeometry.IsVerticalCell(patches[0], patches[1]))
                return HeightfieldPieces(patches[0], patches[1]);

            var pieces = new List<ClipVolume>();
            for (int i = 0; i < patches.Length; i++)
            {
                var patch = patches[i];
                Add(patch.A, patch.B, patch.C);
                Add(patch.A, patch.C, patch.D);
            }
            return pieces.ToArray();

            void Add(Vector3 a, Vector3 b, Vector3 c)
            {
                var piece = Tetrahedron(a, b, c, center);
                if (piece.Length != 0)
                    pieces.Add(new ClipVolume(Box.Around(a, b, c, center), piece));
            }
        }

        // A vertical heightfield can be non-star-shaped. Each projected triangle and
        // its corresponding lower triangle still bound a convex, vertical prism.
        private static ClipVolume[] HeightfieldPieces(OctreeCellGeometry.SurfacePatch top, OctreeCellGeometry.SurfacePatch bottom)
        {
            var result = new List<ClipVolume>();
            var a = top.A; var lowerA = bottom.A;
            var b = top.B; var lowerB = bottom.D;
            var c = top.C; var lowerC = bottom.C;
            var d = top.D; var lowerD = bottom.B;
            Add(a, b, c, lowerA, lowerB, lowerC);
            Add(a, c, d, lowerA, lowerC, lowerD);
            return result.ToArray();

            void Add(Vector3 a, Vector3 b, Vector3 c, Vector3 lowerA, Vector3 lowerB, Vector3 lowerC)
            {
                if (a.Y <= lowerA.Y && b.Y <= lowerB.Y && c.Y <= lowerC.Y)
                    return;
                var bounds = new Box(Vector3.Min(lowerA, Vector3.Min(lowerB, lowerC)), Vector3.Max(a, Vector3.Max(b, c)));
                result.Add(new ClipVolume(bounds, [
                    new Plane(Vector3.Normalize(Vector3.Cross(b - a, c - a)), a),
                    new Plane(Vector3.Normalize(Vector3.Cross(lowerC - lowerA, lowerB - lowerA)), lowerA),
                    Side(a, b), Side(b, c), Side(c, a),
                ]));
            }

            static Plane Side(Vector3 a, Vector3 b)
            {
                var span = b - a;
                return new Plane(Vector3.Normalize(new Vector3(-span.Z, 0, span.X)), a);
            }
        }

        private string? FluidId(OctreeNode node)
        {
            var leaf = node.Leaf;
            if (leaf is null)
                return null;
            if (leaf.Block.IsFluid)
                return leaf.Data.BlockId;
            return leaf.Data.SubmergedFluidId is { } id && _content.Block(id).IsFluid ? id : null;
        }

        private OctreeCellGeometry.SurfacePatch[] FluidPatches(OctreeNode node, Vector3 shift, string id)
        {
            var key = (node, shift, id);
            if (_fluidPatches.TryGetValue(key, out var result))
                return result;
            var min = node.Min + shift;
            var corners = new Vector3[8];
            for (int i = 0; i < 8; i++)
            {
                var point = min + (node.Size * new Vector3(i & 1, 0, (i >> 2) & 1));
                if ((i & 2) == 0)
                {
                    point.Y = Height(node, shift);
                    foreach (var (root, offset, _) in _roots)
                    {
                        point.Y = MathF.Max(point.Y, SharedHeight(root, offset, point.X, point.Z, min.Y, min.Y + node.Size, id));
                        if (SharedHeight(root, offset, point.X, point.Z, min.Y + node.Size,
                            MathF.BitIncrement(min.Y + node.Size), id) > min.Y + node.Size)
                            point.Y = MathF.Max(point.Y, min.Y + node.Size);
                    }
                }
                corners[i] = point;
            }
            var fluid = new EditableOctreeNode(OctreeCellState.Solid);
            for (int i = 0; i < corners.Length; i++)
            {
                var corner = (OctreeCorner)i;
                fluid.AddCornerDisplacement(corner, (corners[i] - OctreeCellGeometry.Corner(UnitCell, min, node.Size, corner)) / node.Size);
            }
            result = Enumerable.Range(0, 6).Select(f => OctreeCellGeometry.Face(fluid, min, node.Size, (OctreeFace)f)).ToArray();
            _fluidPatches.Add(key, result);
            return result;
        }

        private float Height(OctreeNode node, Vector3 shift) => OctreeCellGeometry.FluidTop(node.Min.Y + shift.Y, node.Size,
            node.Leaf!.Block.IsFluid ? node.Leaf.Data.FluidLevel : (byte)0, _content.WaterRecess);

        private float SharedHeight(OctreeNode node, Vector3 shift, float x, float z, float low, float high, string id)
        {
            var bounds = node.Nominal.Shift(shift);
            if (node.Empty || node.FullOpaque || x < bounds.Min.X || x > bounds.Max.X || z < bounds.Min.Z
                || z > bounds.Max.Z || bounds.Min.Y >= high || bounds.Max.Y <= low)
                return float.NegativeInfinity;
            if (node.Children is { } children)
            {
                float max = float.NegativeInfinity;
                foreach (var child in children)
                    max = MathF.Max(max, SharedHeight(child, shift, x, z, low, high, id));
                return max;
            }
            return StringComparer.OrdinalIgnoreCase.Equals(id, FluidId(node)) ? Height(node, shift) : float.NegativeInfinity;
        }
    }
}
