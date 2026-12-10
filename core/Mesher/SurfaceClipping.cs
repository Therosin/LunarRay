using System.Numerics;
using static LunarRay.Core.Mesher.SurfaceOctree;

namespace LunarRay.Core.Mesher;

internal static class SurfaceClipping
{
    internal const float Epsilon = 0.000001f;

    internal readonly record struct Plane(Vector3 Normal, Vector3 Origin)
    {
        internal double Distance(Vector3 position)
        {
            var delta = position - Origin;
            return (double)delta.X * Normal.X + (double)delta.Y * Normal.Y + (double)delta.Z * Normal.Z;
        }

        internal Plane Shift(Vector3 offset) => new(Normal, Origin + offset);
    }

    internal static Plane[] BoxPlanes(Box box) =>
    [
        new(-Vector3.UnitX, box.Min), new(Vector3.UnitX, box.Max),
        new(-Vector3.UnitY, box.Min), new(Vector3.UnitY, box.Max),
        new(-Vector3.UnitZ, box.Min), new(Vector3.UnitZ, box.Max),
    ];

    internal static Vector3 AreaNormal(IReadOnlyList<Vector3> polygon)
    {
        var normal = Vector3.Zero;
        for (int i = 1; i + 1 < polygon.Count; i++)
            normal += Vector3.Cross(polygon[i] - polygon[0], polygon[i + 1] - polygon[0]);
        return normal;
    }

    internal static bool HasArea(IReadOnlyList<Vector3> polygon) => polygon.Count >= 3
        && AreaNormal(polygon).LengthSquared() > 1e-24f;

    // Convex difference. Each step emits the portion outside a plane and feeds only the
    // inside portion to the remaining planes, so the result consists of disjoint polygons.
    internal static void Subtract(List<Vector3[]> fragments, ReadOnlySpan<Plane> planes, Vector3 normal,
        bool keepCoincidentOutward)
    {
        for (int i = fragments.Count - 1; i >= 0; i--)
        {
            var polygon = fragments[i];
            bool rejects = false;
            foreach (var plane in planes)
            {
                if (polygon.All(p => plane.Distance(p) > Epsilon)
                    || (keepCoincidentOutward && Vector3.Dot(normal, plane.Normal) > 0.99999f
                        && polygon.All(p => Math.Abs(plane.Distance(p)) <= Epsilon)))
                {
                    rejects = true;
                    break;
                }
            }
            if (rejects)
                continue;

            fragments.RemoveAt(i);
            foreach (var plane in planes)
            {
                Split(polygon, plane, out var inside, out var outside);
                if (HasArea(outside))
                    fragments.Add(outside);
                if (!HasArea(inside))
                    break;
                polygon = inside;
            }
        }
    }

    internal static void Split(Vector3[] polygon, Plane plane, out Vector3[] inside, out Vector3[] outside)
    {
        var first = new List<Vector3>(polygon.Length + 1);
        var second = new List<Vector3>(polygon.Length + 1);
        var previous = polygon[^1];
        double previousDistance = Classify(plane.Distance(previous));
        foreach (var current in polygon)
        {
            double distance = Classify(plane.Distance(current));
            if (previousDistance * distance < 0)
            {
                // The symmetric form yields the same intersection on a reversed edge.
                double t = previousDistance / (previousDistance - distance);
                var intersection = new Vector3(
                    (float)(previous.X + ((double)current.X - previous.X) * t),
                    (float)(previous.Y + ((double)current.Y - previous.Y) * t),
                    (float)(previous.Z + ((double)current.Z - previous.Z) * t));
                first.Add(intersection);
                second.Add(intersection);
            }
            if (distance <= 0)
                first.Add(current);
            if (distance >= 0)
                second.Add(current);
            previous = current;
            previousDistance = distance;
        }
        inside = first.ToArray();
        outside = polygon.All(p => Math.Abs(plane.Distance(p)) <= Epsilon) ? [] : second.ToArray();
    }

    private static double Classify(double distance) => Math.Abs(distance) <= Epsilon ? 0 : distance;

    internal static Plane[] Tetrahedron(Vector3 a, Vector3 b, Vector3 c, Vector3 center)
    {
        if (MathF.Abs(Vector3.Dot(Vector3.Cross(b - a, c - a), center - a)) <= 1e-15f)
            return [];
        return [Face(a, b, c, center), Face(center, b, a, c), Face(center, c, b, a), Face(center, a, c, b)];

        static Plane Face(Vector3 first, Vector3 second, Vector3 third, Vector3 opposite)
        {
            var normal = Vector3.Normalize(Vector3.Cross(second - first, third - first));
            return new Plane(Vector3.Dot(normal, opposite - first) > 0 ? -normal : normal, first);
        }
    }
}
