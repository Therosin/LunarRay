using System.Diagnostics;
using System.Numerics;
using LibTessDotNet;
using LunarRay.Core.World;
using static LunarRay.Core.Mesher.AdaptiveSurfaceMesher;
using static LunarRay.Core.Mesher.SurfaceClipping;
using Plane = LunarRay.Core.Mesher.SurfaceClipping.Plane;

namespace LunarRay.Core.Mesher;

internal static class SurfaceAssembly
{
    // Per-thread scratch for seam-edge parameter lists: meshing runs on short-lived workers, and
    // a small reusable list replaces one SortedSet allocation per seam-constrained triangle.
    // Invariant: Edge() must not be re-entered on the same thread while a scratch list is in use.
    [ThreadStatic]
    private static List<float>? _edgeScratchStorage;
    private static List<float> EdgeScratch => _edgeScratchStorage ??= new List<float>(8);

    private readonly record struct PlaneKey(int X, int Y, int Z, int Distance)
    {
        internal static PlaneKey From(Fragment fragment) => new(
            Bin(fragment.Normal.X), Bin(fragment.Normal.Y), Bin(fragment.Normal.Z),
            Bin(Vector3.Dot(fragment.Normal, fragment.Points[0])));

        private static int Bin(float value) => (int)Math.Clamp(Math.Round(value * 100_000d), int.MinValue, int.MaxValue);
    }

    private sealed class SectionBuilder
    {
        internal readonly List<SurfaceVertex> Vertices = [];
        internal readonly List<int> Indices = [];
        internal readonly Dictionary<SurfaceVertex, int> Lookup = [];

        internal void Add(SurfaceVertex v)
        {
            if (!Lookup.TryGetValue(v, out int index))
            {
                index = Vertices.Count;
                Lookup.Add(v, index);
                Vertices.Add(v);
            }
            Indices.Add(index);
        }
    }

    private sealed record Boundary(Vector3[] Points, SurfaceMaterial Material);

    internal static SurfaceMesh Build(List<Fragment> fragments, Vector3 origin, ISurfaceContent content,
        MeshRegion[] unresolved, IReadOnlyList<Vector3> seamPoints, float size, float tessellationScale,
        SurfaceTextureSpace textureSpace, int visited, int clips, bool smoothNormals, CancellationToken cancellation,
        SurfaceMeshMetrics? metrics = null)
    {
        var sections = new Dictionary<(SurfaceMaterial Front, SurfaceMaterial? Back), SectionBuilder>();
        var foliage = new List<FoliageRegion>();
        var boundaries = new List<Boundary>();
        var biome = new Dictionary<(Vector3, SurfaceMaterial), BiomeBlendPoint>();
        var smoothPatches = new List<OctreeCellGeometry.SurfacePatch>();
        var smoothSeen = new HashSet<OctreeCellGeometry.SurfacePatch>();
        foreach (var fragment in fragments)
            if (fragment.SmoothPatch is { } smoothPatch && smoothSeen.Add(smoothPatch))
                smoothPatches.Add(smoothPatch);
        long tSeams = metrics is null ? 0 : Stopwatch.GetTimestamp();
        var seams = new SeamIndex(seamPoints, size, smoothPatches, tessellationScale);
        if (metrics is not null)
            metrics.AssemblySeamIndexTicks += Stopwatch.GetTimestamp() - tSeams;
        var uvOrigin = textureSpace == SurfaceTextureSpace.World ? origin : Vector3.Zero;
        long tGroup = metrics is null ? 0 : Stopwatch.GetTimestamp();
        foreach (var group in fragments.GroupBy(fragment => (fragment.Material, fragment.BackMaterial)))
        {
            cancellation.ThrowIfCancellationRequested();
            var section = new SectionBuilder();
            sections.Add(group.Key, section);
            foreach (var planes in group.Where(f => f.SmoothPatch is null).GroupBy(PlaneKey.From))
            {
                // A bucket only finds candidates. Never project distinct planes into one surface.
                var compatible = new List<List<Fragment>>();
                foreach (var fragment in planes)
                {
                    var set = compatible.FirstOrDefault(c => OnSamePlane(c[0], fragment));
                    if (set is null)
                        compatible.Add([fragment]);
                    else
                        set.Add(fragment);
                }
                foreach (var set in compatible)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var normal = set[0].Normal;
                    Vector3[][] contours;
                    if (set.Count == 1)
                    {
                        contours = new[] { Clean(set[0].Points) };
                    }
                    else
                    {
                        if (metrics is not null) metrics.UnionCalls++;
                        if (metrics is not null) metrics.TessCalls++;
                        long tUnion = metrics is null ? 0 : Stopwatch.GetTimestamp();
                        contours = Union(set, normal);
                        if (metrics is not null)
                            metrics.AssemblyUnionTicks += Stopwatch.GetTimestamp() - tUnion;
                    }
                    foreach (var contour in contours)
                        RecordBoundary(contour, group.Key.Material);
                    RecordFoliage(contours, group.Key.Material);
                    RecordBiomeField(contours, normal, group.Key.Material);
                    long tTri = metrics is null ? 0 : Stopwatch.GetTimestamp();
                    Triangulate(contours, normal, group.Key.Material.Face, null, section, uvOrigin, seams, smoothNormals, metrics);
                    if (metrics is not null)
                        metrics.AssemblyTriangulateTicks += Stopwatch.GetTimestamp() - tTri;
                }
            }
            foreach (var fragment in group.Where(f => f.SmoothPatch is not null))
            {
                cancellation.ThrowIfCancellationRequested();
                RecordBoundary(fragment.Points, fragment.Material);
                RecordFoliage([fragment.Points], fragment.Material);
                RecordBiomeField([fragment.Points], fragment.Normal, fragment.Material);
                long tTri = metrics is null ? 0 : Stopwatch.GetTimestamp();
                Triangulate([fragment.Points], fragment.Normal, fragment.Material.Face, fragment.SmoothPatch, section, uvOrigin, seams, smoothNormals, metrics);
                if (metrics is not null)
                    metrics.AssemblyTriangulateTicks += Stopwatch.GetTimestamp() - tTri;
            }

            void RecordBiomeField(Vector3[][] contours, Vector3 normal, SurfaceMaterial material)
            {
                if (!material.BiomeBlend || material.Face != OctreeFace.Top || contours.Length == 0 || normal.Y <= Epsilon)
                    return;
                var bounds = SurfaceOctree.Box.Around(contours.SelectMany(c => c).ToArray());
                const double spacing = 2;
                double startX = Math.Ceiling(((double)bounds.Min.X + origin.X) / spacing) * spacing;
                double startZ = Math.Ceiling(((double)bounds.Min.Z + origin.Z) / spacing) * spacing;
                var anchor = contours[0][0];
                for (double x = startX; x <= (double)bounds.Max.X + origin.X; x += spacing)
                for (double z = startZ; z <= (double)bounds.Max.Z + origin.Z; z += spacing)
                {
                    cancellation.ThrowIfCancellationRequested();
                    float lx = (float)(x - origin.X), lz = (float)(z - origin.Z);
                    if (!Inside(lx, lz, contours))
                        continue;
                    float y = anchor.Y - (normal.X * (lx - anchor.X) + normal.Z * (lz - anchor.Z)) / normal.Y;
                    var world = new Vector3((float)x, y + origin.Y, (float)z);
                    if (biome.ContainsKey((world, material)))
                        continue;
                    if (metrics is not null) metrics.BiomeSamples++;
                    if (content.SampleBiome(world) is { } blend)
                        biome[(world, material)] = new BiomeBlendPoint(world, material, blend);
                }
            }

            void RecordBoundary(Vector3[] points, SurfaceMaterial material)
            {
                if (material.Face != OctreeFace.Top || points.Length < 3)
                    return;
                boundaries.Add(new Boundary(points, material));
                if (!material.BiomeBlend)
                    return;
                foreach (var point in points)
                {
                    var world = point + origin;
                    if (biome.ContainsKey((world, material)))
                        continue;
                    if (metrics is not null) metrics.BiomeSamples++;
                    if (content.SampleBiome(world) is { } blend)
                        biome[(world, material)] = new BiomeBlendPoint(world, material, blend);
                }
            }

            void RecordFoliage(Vector3[][] contours, SurfaceMaterial material)
            {
                if (material.Face != OctreeFace.Top || material.CoverId is not { } cover || contours.Length == 0)
                    return;
                float density = content.FoliageDensity(cover);
                if (density > 0)
                    foliage.Add(new FoliageRegion(cover, density,
                        contours.Select(c => (IReadOnlyList<Vector3>)c.Select(p => p + origin).ToArray()).ToArray()));
            }
        }
        if (metrics is not null)
            metrics.AssemblyGroupTicks += Stopwatch.GetTimestamp() - tGroup;

        var output = sections.Where(pair => pair.Value.Indices.Count != 0).Select(pair => new SurfaceSection(
            pair.Key.Front, pair.Key.Back, pair.Value.Vertices.ToArray(), pair.Value.Indices.ToArray())).ToArray();
        return new SurfaceMesh(output, foliage.ToArray(), FeatherEdges(boundaries, origin, cancellation), biome.Values.ToArray(),
            unresolved, new SurfaceBuildStats(visited, clips, output.Sum(section => section.Indices.Count / 3)));
    }

    private static bool Inside(float x, float z, Vector3[][] contours)    {
        bool inside = false;
        foreach (var contour in contours)
        for (int i = 0; i < contour.Length; i++)
        {
            var a = contour[i];
            var b = contour[(i + 1) % contour.Length];
            if ((a.Z > z) != (b.Z > z) && x < a.X + (z - a.Z) * (b.X - a.X) / (b.Z - a.Z))
                inside = !inside;
        }
        return inside;
    }

    private static bool OnSamePlane(Fragment a, Fragment b) => Vector3.Dot(a.Normal, b.Normal) > 0.999999f
        && b.Points.All(p => Math.Abs(new Plane(a.Normal, a.Points[0]).Distance(p)) <= Epsilon);

    private static Vector3[][] Union(List<Fragment> fragments, Vector3 normal)
    {
        var tess = new Tess();
        foreach (var fragment in fragments)
            tess.AddContour(ToContour(fragment.Points));
        tess.Tessellate(WindingRule.NonZero, ElementType.BoundaryContours, normal: ToVec(normal));
        var contours = new List<Vector3[]>();
        for (int i = 0; i < tess.ElementCount; i++)
        {
            int start = tess.Elements[i * 2];
            int length = tess.Elements[i * 2 + 1];
            var points = new Vector3[length];
            for (int j = 0; j < length; j++)
                points[j] = FromVec(tess.Vertices[start + j].Position);
            points = Clean(points);
            if (HasArea(points))
                contours.Add(points);
        }
        return contours.ToArray();
    }

    private static Vector3[] Clean(Vector3[] points)
    {
        var result = new List<Vector3>();
        for (int i = 0; i < points.Length; i++)
        {
            var before = points[i] - points[(i + points.Length - 1) % points.Length];
            var after = points[(i + 1) % points.Length] - points[i];
            if (before == Vector3.Zero || after == Vector3.Zero)
                continue;
            if (Vector3.Dot(before, after) > 0
                && Vector3.Cross(before, after).LengthSquared() <= 1e-14f * before.LengthSquared() * after.LengthSquared())
                continue;
            result.Add(points[i]);
        }
        return result.Count >= 3 ? result.ToArray() : points;
    }

    private static void Triangulate(Vector3[][] contours, Vector3 normal, OctreeFace face,
        OctreeCellGeometry.SurfacePatch? smooth, SectionBuilder section, Vector3 origin, SeamIndex seams,
        bool smoothNormals, SurfaceMeshMetrics? metrics = null)
    {
        if (contours.Length == 0)
            return;
        if (contours.Length == 1 && IsConvex(contours[0], normal))
        {
            if (metrics is not null) metrics.ConvexFastPath++;
            var polygon = contours[0];
            for (int i = 1; i + 1 < polygon.Length; i++)
                Add(polygon[0], polygon[i], polygon[i + 1]);
            return;
        }

        if (metrics is not null) metrics.TessCalls++;
        var tess = new Tess();
        foreach (var contour in contours)
            tess.AddContour(ToContour(contour));
        tess.Tessellate(WindingRule.NonZero, ElementType.Polygons, 3, normal: ToVec(normal));
        for (int i = 0; i < tess.ElementCount; i++)
        {
            int a = tess.Elements[i * 3];
            int b = tess.Elements[i * 3 + 1];
            int c = tess.Elements[i * 3 + 2];
            if (a != Tess.Undef && b != Tess.Undef && c != Tess.Undef)
                Add(FromVec(tess.Vertices[a].Position), FromVec(tess.Vertices[b].Position), FromVec(tess.Vertices[c].Position));
        }

        void Add(Vector3 a, Vector3 b, Vector3 c)
        {
            var cross = Vector3.Cross(b - a, c - a);
            if (cross.LengthSquared() <= 1e-24f)
                return;
            if (Vector3.Dot(cross, normal) < 0)
                (b, c) = (c, b);
            if (seams.HasPoints && (seams.HasConstraints(a, b) || seams.HasConstraints(b, c) || seams.HasConstraints(c, a)))
            {
                if (metrics is not null) metrics.SeamSnaps++;
                var boundary = new List<Vector3>(3);
                Edge(a, b, boundary);
                Edge(b, c, boundary);
                Edge(c, a, boundary);
                if (boundary.Count > 3)
                {
                    var center = (a + b + c) / 3;
                    for (int i = 0; i < boundary.Count; i++)
                        Triangle(center, boundary[i], boundary[(i + 1) % boundary.Count]);
                    return;
                }
            }
            Triangle(a, b, c);
        }

        void Edge(Vector3 a, Vector3 b, List<Vector3> boundary)
        {
            boundary.Add(a);
            var axis = b - a;
            float axisLengthSq = axis.LengthSquared();
            // SortedSet allocated a tree node per seam vertex; a small list plus a sort is the same
            // ordering with far less churn.
            var lengths = EdgeScratch;
            lengths.Clear();
            foreach (var point in seams.Candidates(a, b))
            {
                var delta = point - a;
                float dot = Vector3.Dot(delta, axis) / axisLengthSq;
                if (dot > Epsilon && dot < 1 - Epsilon
                    && Vector3.DistanceSquared(point, a + dot * axis) <= Epsilon * Epsilon)
                    lengths.Add(dot);
            }
            lengths.Sort();
            float last = float.NegativeInfinity;
            foreach (float t in lengths)
            {
                if (t == last)
                    continue;
                last = t;
                boundary.Add(a + t * axis);
            }
        }

        void Triangle(Vector3 a, Vector3 b, Vector3 c)
        {
            AddVertex(a);
            AddVertex(b);
            AddVertex(c);
        }

        void AddVertex(Vector3 point)
        {
            var world = point + origin;
            var uv = face switch
            {
                OctreeFace.Top or OctreeFace.Bottom => new Vector2(world.X, world.Z),
                // Wall V must decrease as world Y increases: the atlas is uploaded from a Raylib
                // Image (row 0 = top) and the shader passes UV straight through, so V grows
                // downward in tile space. Using +Y here rendered every side texture vertically
                // flipped (grass fringe at the foot of the wall, dirt above it).
                OctreeFace.Left or OctreeFace.Right => new Vector2(world.Z, -world.Y),
                _ => new Vector2(world.X, -world.Y),
            };
            section.Add(new SurfaceVertex(point,
                smooth is { } patch && smoothNormals ? SmoothNormal(patch, point, normal) : normal, uv));
        }
    }

    private sealed class SeamIndex
    {
        private readonly float _size;
        private readonly Vector3[][] _sides = new Vector3[6][];
        private readonly Dictionary<LineKey, HashSet<Vector3>> _patchEdges;
        internal bool HasPoints { get; }

        internal SeamIndex(IReadOnlyList<Vector3> points, float size,
            IReadOnlyList<OctreeCellGeometry.SurfacePatch> patches, float tessellationScale)
        {
            _size = size;
            _patchEdges = new Dictionary<LineKey, HashSet<Vector3>>(Math.Max(0, patches.Count * 4));
            var side = new List<Vector3>();
            for (int face = 0; face < 6; face++)
            {
                int axis = face / 2;
                float plane = face % 2 == 0 ? 0 : size;
                side.Clear();
                for (int i = 0; i < points.Count; i++)
                {
                    var p = points[i];
                    if (MathF.Abs(Axis(p, axis) - plane) <= Epsilon)
                        side.Add(p);
                }
                _sides[face] = side.Count == 0 ? [] : side.ToArray();
            }
            for (int p = 0; p < patches.Count; p++)
            {
                var patch = patches[p];
                int segments = patch.Segments(tessellationScale);
                Add(patch.A, patch.B, segments);
                Add(patch.B, patch.C, segments);
                Add(patch.C, patch.D, segments);
                Add(patch.D, patch.A, segments);
            }
            HasPoints = points.Count != 0 || _patchEdges.Count != 0;

            void Add(Vector3 a, Vector3 b, int segments)
            {
                if (a == b)
                    return;
                var key = EdgeLine(a, b);
                if (!_patchEdges.TryGetValue(key, out var edge))
                    _patchEdges.Add(key, edge = new HashSet<Vector3>(Math.Max(1, segments - 1)));
                for (int i = 1; i < segments; i++)
                    edge.Add(Vector3.Lerp(a, b, (float)i / segments));
            }
        }

        internal bool HasConstraints(Vector3 a, Vector3 b)
        {
            if (_patchEdges.Count != 0 && _patchEdges.ContainsKey(EdgeLine(a, b)))
                return true;
            for (int i = 0; i < 6; i++)
                if (_sides[i].Length != 0 && BothOnPlane(a, b, i))
                    return true;
            return false;
        }

        internal IEnumerable<Vector3> Candidates(Vector3 a, Vector3 b)
        {
            if (_patchEdges.Count != 0 && _patchEdges.TryGetValue(EdgeLine(a, b), out var points))
                foreach (var point in points)
                    yield return point;
            for (int i = 0; i < 6; i++)
                if (_sides[i].Length != 0 && BothOnPlane(a, b, i))
                    foreach (var p in _sides[i])
                        yield return p;
        }

        private bool BothOnPlane(Vector3 a, Vector3 b, int side)
        {
            float plane = side % 2 == 0 ? 0 : _size;
            int axis = side / 2;
            return MathF.Abs(Axis(a, axis) - plane) <= Epsilon && MathF.Abs(Axis(b, axis) - plane) <= Epsilon;
        }

        private static float Axis(Vector3 p, int axis) => axis switch { 0 => p.X, 1 => p.Y, _ => p.Z };
    }

    private static Vector3 SmoothNormal(OctreeCellGeometry.SurfacePatch patch, Vector3 point, Vector3 fallback)
    {
        float u = 0.5f, v = 0.5f;
        for (int i = 0; i < 5; i++)
        {
            var du = Vector3.Lerp(patch.B - patch.A, patch.C - patch.D, v);
            var dv = Vector3.Lerp(patch.D - patch.A, patch.C - patch.B, u);
            var error = point - patch.Point(u, v);
            float a = Vector3.Dot(du, du), b = Vector3.Dot(du, dv), c = Vector3.Dot(dv, dv);
            float determinant = a * c - b * b;
            if (determinant <= 1e-18f)
                break;
            float x = Vector3.Dot(error, du), y = Vector3.Dot(error, dv);
            u = Math.Clamp(u + (c * x - b * y) / determinant, 0, 1);
            v = Math.Clamp(v + (a * y - b * x) / determinant, 0, 1);
        }
        var normal = patch.Normal(u, v);
        return normal.LengthSquared() > 1e-18f ? Vector3.Normalize(normal) : fallback;
    }

    private static bool IsConvex(Vector3[] points, Vector3 normal)
    {
        for (int i = 0; i < points.Length; i++)
        {
            var turn = Vector3.Cross(points[(i + 1) % points.Length] - points[i],
                points[(i + 2) % points.Length] - points[(i + 1) % points.Length]);
            if (Vector3.Dot(turn, normal) < -1e-12f)
                return false;
        }
        return true;
    }

    private readonly record struct Edge(Vector3 A, Vector3 B, SurfaceMaterial Material);
    private readonly record struct LineKey(Vector3 Direction, Vector3 Moment);

    private static FeatherBoundary[] FeatherEdges(List<Boundary> boundaries, Vector3 origin, CancellationToken cancellation)
    {
        var lines = new Dictionary<LineKey, List<Edge>>();
        foreach (var boundary in boundaries)
        {
            if (boundary.Material.Feather == SurfaceFeather.None)
                continue;
            for (int i = 0; i < boundary.Points.Length; i++)
            {
                var a = boundary.Points[i];
                var b = boundary.Points[(i + 1) % boundary.Points.Length];
                if (a == b)
                    continue;
                var key = EdgeLine(a, b);
                if (!lines.TryGetValue(key, out var edges))
                    lines.Add(key, edges = []);
                edges.Add(new Edge(a, b, boundary.Material));
            }
        }
        var result = new List<FeatherBoundary>();
        foreach (var edges in lines.Values)
        {
            cancellation.ThrowIfCancellationRequested();
            if (edges.Count < 2)
                continue;
            var axis = Vector3.Normalize(edges[0].B - edges[0].A);
            var entries = edges.Select(e => (Edge: e, A: Vector3.Dot(e.A, axis), B: Vector3.Dot(e.B, axis)))
                .OrderBy(e => MathF.Min(e.A, e.B)).ToArray();
            for (int i = 0; i < entries.Length; i++)
            {
                var first = entries[i];
                float high = MathF.Max(first.A, first.B);
                for (int j = i + 1; j < entries.Length; j++)
                {
                    var second = entries[j];
                    float start = MathF.Min(second.A, second.B);
                    if (start >= high)
                        break;
                    float end = MathF.Min(high, MathF.Max(second.A, second.B));
                    if (first.Edge.Material == second.Edge.Material || end - start <= Epsilon
                        || (first.B - first.A) * (second.B - second.A) >= 0
                        || Vector3.Cross(second.Edge.A - first.Edge.A, axis).LengthSquared() > Epsilon * Epsilon)
                        continue;
                    result.Add(new FeatherBoundary(first.Edge.A + axis * (start - first.A) + origin,
                        first.Edge.A + axis * (end - first.A) + origin, first.Edge.Material, second.Edge.Material));
                }
            }
        }
        return result.ToArray();

    }

    private static LineKey EdgeLine(Vector3 a, Vector3 b)
    {
        var direction = Vector3.Normalize(b - a);
        // Use the dominant component to canonicalize direction even near an axis-aligned line.
        float x = MathF.Abs(direction.X), y = MathF.Abs(direction.Y), z = MathF.Abs(direction.Z);
        float dominant = x >= y && x >= z ? direction.X : y >= z ? direction.Y : direction.Z;
        if (dominant < 0)
            direction = -direction;
        return new LineKey(Bin(direction), Bin(Vector3.Cross(a, direction)));

        static Vector3 Bin(Vector3 v) => new(MathF.Round(v.X * 100_000), MathF.Round(v.Y * 100_000), MathF.Round(v.Z * 100_000));
    }

    private static ContourVertex[] ToContour(Vector3[] points) => points.Select(p => new ContourVertex(ToVec(p))).ToArray();
    private static Vec3 ToVec(Vector3 p) => new(p.X, p.Y, p.Z);
    private static Vector3 FromVec(Vec3 p) => new(p.X, p.Y, p.Z);
}
