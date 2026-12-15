using System.Numerics;

namespace LunarRay.Core.World;

/// <summary>Geometry of a leaf before clipping against other occupied cells.</summary>
public static class OctreeCellGeometry
{
    private static readonly OctreeCorner[][] FaceCorners =
    [
        [OctreeCorner.TopLeftFront, OctreeCorner.TopLeftBack, OctreeCorner.TopRightBack, OctreeCorner.TopRightFront],
        [OctreeCorner.BottomLeftFront, OctreeCorner.BottomRightFront, OctreeCorner.BottomRightBack, OctreeCorner.BottomLeftBack],
        [OctreeCorner.BottomLeftFront, OctreeCorner.BottomLeftBack, OctreeCorner.TopLeftBack, OctreeCorner.TopLeftFront],
        [OctreeCorner.BottomRightFront, OctreeCorner.TopRightFront, OctreeCorner.TopRightBack, OctreeCorner.BottomRightBack],
        [OctreeCorner.BottomLeftFront, OctreeCorner.TopLeftFront, OctreeCorner.TopRightFront, OctreeCorner.BottomRightFront],
        [OctreeCorner.BottomLeftBack, OctreeCorner.BottomRightBack, OctreeCorner.TopRightBack, OctreeCorner.TopLeftBack],
    ];

    // Allowed deviation of the tessellated surface from the true bilinear patch, as a FRACTION
    // of the patch edge length. An absolute world-space tolerance (e.g. 1mm) forces extreme
    // subdivision on warped terrain (up to 64x64 per face => millions of triangles). This bounds
    // subdivision relative to the cell size while still following the warp far better than a
    // 2-triangle split.
    public const float SurfaceErrorFraction = 0.02f;
    public const int MaxTessellationSegments = 8;

    public static float SurfaceTolerance(float patchSize, float tessellationScale = 1f) =>
        MathF.Max(1e-4f, patchSize * SurfaceErrorFraction / Math.Clamp(tessellationScale, 0.1f, 2f));

    public static Vector3 Corner(EditableOctreeNode leaf, Vector3 origin, float size, OctreeCorner corner)
    {
        int bits = (int)corner;
        var unit = new Vector3(bits & 1, (bits & 2) == 0 ? 1 : 0, (bits >> 2) & 1);
        return origin + size * (unit + leaf.GetEffectiveCornerDisplacement(corner));
    }

    public static SurfacePatch Face(EditableOctreeNode leaf, Vector3 origin, float size, OctreeFace face)
    {
        var corners = FaceCorners[(int)face];
        return new SurfacePatch(Corner(leaf, origin, size, corners[0]), Corner(leaf, origin, size, corners[1]),
            Corner(leaf, origin, size, corners[2]), Corner(leaf, origin, size, corners[3]));
    }

    /// <summary>True when the top and bottom are single-valued over the same rectangular footprint.</summary>
    internal static bool IsVerticalCell(SurfacePatch top, SurfacePatch bottom)
        => top.A.X < top.D.X && top.A.Z < top.B.Z
            && top.A.X == top.B.X && top.D.X == top.C.X && top.A.Z == top.D.Z && top.B.Z == top.C.Z
            && SameColumn(top.A, bottom.A) && SameColumn(top.B, bottom.D)
            && SameColumn(top.C, bottom.C) && SameColumn(top.D, bottom.B);

    private static bool SameColumn(Vector3 top, Vector3 bottom) => top.X == bottom.X && top.Z == bottom.Z;

    public readonly record struct SurfacePatch(Vector3 A, Vector3 B, Vector3 C, Vector3 D)
    {
        public Vector3 Point(float u, float v) => Vector3.Lerp(Vector3.Lerp(A, B, u), Vector3.Lerp(D, C, u), v);

        public Vector3 Normal(float u, float v)
            => Vector3.Cross(Vector3.Lerp(B - A, C - D, v), Vector3.Lerp(D - A, C - B, u));

        public int Segments(float tessellationScale)
        {
            var normal = Vector3.Cross(B - A, D - A);
            if (normal.LengthSquared() > 0 && MathF.Abs(Vector3.Dot(C - A, Vector3.Normalize(normal))) <= 1e-6f
                || normal.LengthSquared() == 0 && Vector3.Cross(B - A, C - A).LengthSquared() == 0)
                return 1;
            float size = MathF.Max(MathF.Max((B - A).Length(), (C - B).Length()),
                                   MathF.Max((D - C).Length(), (A - D).Length()));
            float tolerance = SurfaceTolerance(size, tessellationScale);
            float error = (A - B + C - D).Length() * 0.25f;
            int segments = 1;
            while (error > tolerance && segments < MaxTessellationSegments)
            {
                segments *= 2;
                error *= 0.25f;
            }
            return segments;
        }

        /// <summary>Baseline-resolution segment count (authoritative/collision paths).</summary>
        public int Segments() => Segments(1f);

        public bool TryIntersect(Vector3 origin, Vector3 direction, out float distance)
        {
            distance = float.PositiveInfinity;
            int segments = Segments();
            for (int u = 0; u < segments; u++)
            for (int v = 0; v < segments; v++)
            {
                var a = Point((float)u / segments, (float)v / segments);
                var b = Point((u + 1f) / segments, (float)v / segments);
                var c = Point((u + 1f) / segments, (v + 1f) / segments);
                var d = Point((float)u / segments, (v + 1f) / segments);
                if (IntersectTriangle(origin, direction, a, b, c, out float first))
                    distance = MathF.Min(distance, first);
                if (IntersectTriangle(origin, direction, a, c, d, out float second))
                    distance = MathF.Min(distance, second);
            }
            return float.IsFinite(distance);
        }
    }

    private static bool IntersectTriangle(Vector3 origin, Vector3 direction, Vector3 a, Vector3 b, Vector3 c, out float t)
    {
        t = 0;
        var ab = b - a;
        var ac = c - a;
        var p = Vector3.Cross(direction, ac);
        float determinant = Vector3.Dot(ab, p);
        if (MathF.Abs(determinant) < 1e-12f)
            return false;
        var offset = origin - a;
        float u = Vector3.Dot(offset, p) / determinant;
        var q = Vector3.Cross(offset, ab);
        float v = Vector3.Dot(direction, q) / determinant;
        t = Vector3.Dot(ac, q) / determinant;
        return t >= 0 && u >= -1e-6f && v >= -1e-6f && u + v <= 1.000001f;
    }

    public static float FluidTop(float minY, float size, byte level, float recess)
        => level == 0 ? minY + size - MathF.Min(recess, size * 0.12f)
            : minY + size * Math.Clamp(level / 7.5f, 0.14f, 0.86f);
}
