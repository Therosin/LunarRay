using System.Numerics;
using LibTessDotNet;

namespace LunarRay.Core.Mesher;

/// <summary>One scatter choice supplied to the foliage builder.</summary>
public readonly record struct FoliageScatterSpec(string Texture, float Weight, float MinScale, float MaxScale);

/// <summary>Content lookup for foliage billboards; keeps the mesher independent of the registry type.</summary>
public interface IFoliageContent
{
    bool TryGetScatter(string? coverId, out IReadOnlyList<FoliageScatterSpec> entries);
}

/// <summary>CPU billboard geometry for one foliage texture.</summary>
public sealed class FoliageMeshData
{
    public List<Vector3> Vertices { get; } = new(128);
    public List<Vector3> Normals { get; } = new(128);
    public List<Vector2> UVs { get; } = new(128);
    public List<int> Indices { get; } = new(192);

    public int TriangleCount => Indices.Count / 3;
}

/// <summary>
/// Builds deterministic crossed-quad billboard foliage from the mesher's exposed top-surface
/// foliage regions. Geometry is emitted in chunk-local space; the caller draws it with the
/// chunk origin.
/// </summary>
public static class ChunkFoliageBuilder
{
    private const float MaxScatterPerPiece = 6f;

    public static Dictionary<string, FoliageMeshData> BuildFromRegions(
        IReadOnlyList<FoliageRegion> regions,
        IFoliageContent content,
        int worldSeed,
        Vector3 chunkOrigin,
        float densityMultiplier = 1f)
    {
        var result = new Dictionary<string, FoliageMeshData>(StringComparer.OrdinalIgnoreCase);
        if (regions is null || regions.Count == 0 || content is null || densityMultiplier <= 0.01f)
            return result;

        float clampedMultiplier = Math.Clamp(densityMultiplier, 0.05f, 3f);

        for (int r = 0; r < regions.Count; r++)
        {
            var region = regions[r];
            if (string.IsNullOrWhiteSpace(region.CoverId) || region.Density <= 0.005f
                || !content.TryGetScatter(region.CoverId, out var entries) || entries.Count == 0)
                continue;

            float perArea = MathF.Max(0.001f, region.Density * 2f * clampedMultiplier);
            // Split large merged triangles so the per-piece ceiling cannot cap area-based density.
            float maxPieceArea = MathF.Max(0.05f, MaxScatterPerPiece / perArea);
            foreach (var (pa, pb, pc) in Triangulate(region.WorldContours))
            {
                var cross = Vector3.Cross(pb - pa, pc - pa);
                if (cross.LengthSquared() < 1e-8f)
                    continue;
                float area = cross.Length() * 0.5f;
                if (area < 0.06f)
                    continue;

                foreach (var (a, b, c) in Subdivide(pa, pb, pc, maxPieceArea))
                {
                    var pieceCross = Vector3.Cross(b - a, c - a);
                    float pieceArea = pieceCross.Length() * 0.5f;
                    if (pieceArea < 1e-4f)
                        continue;

                    var normal = Vector3.Normalize(pieceCross);
                    if (normal.Y <= 0f)
                        continue;

                    var centroid = (a + b + c) * (1f / 3f);
                    uint baseHash = HashPos(centroid, worldSeed);
                    float expected = pieceArea * perArea;
                    int count = (int)MathF.Floor(expected);
                    if (HashTo01(baseHash ^ 0x9E3779B9u) < expected - count)
                        count++;
                    count = Math.Min(count, (int)MaxScatterPerPiece);

                    for (int t = 0; t < count; t++)
                    {
                        uint h = Mix(baseHash ^ (uint)(t * 0x45D9F3B + 17));
                        float r1 = HashTo01(h);
                        float r2 = HashTo01(Mix(h ^ 0x1B873593u));
                        if (r1 + r2 > 1f)
                        {
                            r1 = 1f - r1;
                            r2 = 1f - r2;
                        }
                        float r0 = 1f - r1 - r2;
                        var worldPosition = (a * r0) + (b * r1) + (c * r2);
                        worldPosition.Y -= 0.03f;

                        var entry = PickWeighted(entries, HashTo01(Mix(h ^ 0x85EBCA6Bu)));
                        if (entry.Texture is not { Length: > 0 } texture)
                            continue;

                        float scaleT = HashTo01(Mix(h ^ 0xC2B2AE35u));
                        float scale = entry.MinScale + ((entry.MaxScale - entry.MinScale) * scaleT);
                        float yaw = HashTo01(Mix(h ^ 0x27D4EB2Fu)) * MathF.PI * 2f;

                        if (!result.TryGetValue(texture, out var buffer))
                        {
                            buffer = new FoliageMeshData();
                            result[texture] = buffer;
                        }

                        EmitCrossedBillboard(buffer, worldPosition - chunkOrigin, normal, scale, yaw);
                    }
                }
            }
        }

        return result.Where(pair => pair.Value.Indices.Count > 0)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
    }

    private static IEnumerable<(Vector3 A, Vector3 B, Vector3 C)> Triangulate(
        IReadOnlyList<IReadOnlyList<Vector3>> contours)
    {
        if (contours is null || contours.Count == 0)
            yield break;

        var tess = new Tess();
        foreach (var contour in contours)
        {
            if (contour.Count < 3)
                continue;
            tess.AddContour(contour.Select(p => new ContourVertex(new Vec3(p.X, p.Y, p.Z))).ToArray());
        }

        tess.Tessellate(WindingRule.NonZero, ElementType.Polygons, 3, normal: new Vec3(0f, 1f, 0f));
        for (int i = 0; i < tess.ElementCount; i++)
        {
            int ia = tess.Elements[i * 3];
            int ib = tess.Elements[i * 3 + 1];
            int ic = tess.Elements[i * 3 + 2];
            if (ia == Tess.Undef || ib == Tess.Undef || ic == Tess.Undef)
                continue;
            var a = FromVec(tess.Vertices[ia].Position);
            var b = FromVec(tess.Vertices[ib].Position);
            var c = FromVec(tess.Vertices[ic].Position);
            if (Vector3.Cross(b - a, c - a).LengthSquared() < 1e-8f)
                continue;
            yield return (a, b, c);
        }
    }

    private static IEnumerable<(Vector3 A, Vector3 B, Vector3 C)> Subdivide(
        Vector3 a, Vector3 b, Vector3 c, float maxArea)
    {
        float area = Vector3.Cross(b - a, c - a).Length() * 0.5f;
        if (area <= maxArea)
        {
            yield return (a, b, c);
            yield break;
        }

        float ab = Vector3.DistanceSquared(a, b);
        float bc = Vector3.DistanceSquared(b, c);
        float ca = Vector3.DistanceSquared(c, a);
        if (ab >= bc && ab >= ca)
        {
            var m = (a + b) * 0.5f;
            foreach (var piece in Subdivide(a, m, c, maxArea))
                yield return piece;
            foreach (var piece in Subdivide(m, b, c, maxArea))
                yield return piece;
        }
        else if (bc >= ca)
        {
            var m = (b + c) * 0.5f;
            foreach (var piece in Subdivide(a, b, m, maxArea))
                yield return piece;
            foreach (var piece in Subdivide(a, m, c, maxArea))
                yield return piece;
        }
        else
        {
            var m = (c + a) * 0.5f;
            foreach (var piece in Subdivide(a, b, m, maxArea))
                yield return piece;
            foreach (var piece in Subdivide(m, b, c, maxArea))
                yield return piece;
        }
    }

    private static void EmitCrossedBillboard(FoliageMeshData buffer, Vector3 rootPosition,
        Vector3 terrainNormal, float scale, float yaw)
    {
        float halfWidth = 0.42f * scale;
        float height = 0.82f * scale;
        EmitQuad(buffer, rootPosition, terrainNormal, halfWidth, height, yaw);
        EmitQuad(buffer, rootPosition, terrainNormal, halfWidth, height, yaw + (MathF.PI * 0.5f));
    }

    private static void EmitQuad(FoliageMeshData buffer, Vector3 rootPosition, Vector3 normal,
        float halfWidth, float height, float angleRadians)
    {
        float cos = MathF.Cos(angleRadians);
        float sin = MathF.Sin(angleRadians);
        var right = new Vector3(cos * halfWidth, 0f, sin * halfWidth);
        var up = new Vector3(0f, height, 0f);

        int baseIndex = buffer.Vertices.Count;
        var bottomLeft = rootPosition - right;
        var bottomRight = rootPosition + right;
        var topRight = bottomRight + up;
        var topLeft = bottomLeft + up;

        buffer.Vertices.Add(bottomLeft);
        buffer.Vertices.Add(bottomRight);
        buffer.Vertices.Add(topRight);
        buffer.Vertices.Add(topLeft);
        for (int i = 0; i < 4; i++)
            buffer.Normals.Add(normal);

        buffer.UVs.Add(new Vector2(0f, 1f));
        buffer.UVs.Add(new Vector2(1f, 1f));
        buffer.UVs.Add(new Vector2(1f, 0f));
        buffer.UVs.Add(new Vector2(0f, 0f));

        buffer.Indices.Add(baseIndex + 0);
        buffer.Indices.Add(baseIndex + 1);
        buffer.Indices.Add(baseIndex + 2);
        buffer.Indices.Add(baseIndex + 0);
        buffer.Indices.Add(baseIndex + 2);
        buffer.Indices.Add(baseIndex + 3);
    }

    private static FoliageScatterSpec PickWeighted(IReadOnlyList<FoliageScatterSpec> entries,
        float pick01)
    {
        float total = 0f;
        for (int i = 0; i < entries.Count; i++)
            total += MathF.Max(0.001f, entries[i].Weight);

        float target = pick01 * total;
        float accumulated = 0f;
        for (int i = 0; i < entries.Count; i++)
        {
            accumulated += MathF.Max(0.001f, entries[i].Weight);
            if (target <= accumulated)
                return entries[i];
        }
        return entries.Count == 0 ? default : entries[^1];
    }

    private static uint HashPos(Vector3 p, int seed)
    {
        int qx = (int)MathF.Round(p.X * 16f);
        int qy = (int)MathF.Round(p.Y * 16f);
        int qz = (int)MathF.Round(p.Z * 16f);
        unchecked
        {
            uint h = (uint)(qx * 374761393) ^ (uint)(qy * 668265263) ^ (uint)(qz * 2147483647) ^ (uint)seed;
            return Mix(h);
        }
    }

    private static uint Mix(uint h)
    {
        unchecked
        {
            h ^= h >> 16;
            h *= 0x7FEB352Du;
            h ^= h >> 15;
            h *= 0x846CA68Bu;
            h ^= h >> 16;
            return h;
        }
    }

    private static float HashTo01(uint h) => (h & 0x00FFFFFFu) / 16777215f;

    private static Vector3 FromVec(Vec3 p) => new(p.X, p.Y, p.Z);
}
