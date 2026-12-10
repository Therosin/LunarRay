using System.Numerics;
using System.Runtime.InteropServices;
using LunarRay.Core.Materials;
using LunarRay.Core.Mesher;
using LunarRay.Core.World;
using Raylib_cs;

namespace LunarRay.Core.Renderer;

internal sealed record SurfaceDrawBatch(SurfaceMaterial Material, SurfaceVertex[] Vertices, ushort[] Indices,
    int AtlasPage = -1, Vector4[]? AtlasMetadata = null, Color[]? VertexColors = null, string? MaterialKey = null,
    SurfaceMaterial?[]? BlendMaterials = null, float[]? BlendWeights = null);

internal readonly record struct SurfaceAtlasPlacement(int Page, int Tile, Color Tint);

/// <summary>Converts CPU surface sections into batches that fit Raylib's index format.</summary>
internal static class SurfaceDrawBatches
{
    internal const int MaxVertices = ushort.MaxValue + 1;

    internal static IReadOnlyList<SurfaceDrawBatch> PackAtlas(IReadOnlyList<SurfaceDrawBatch> input,
        Func<SurfaceMaterial, SurfaceAtlasPlacement?> resolve, int vertexLimit = MaxVertices)
    {
        if (vertexLimit is < 3 or > MaxVertices)
            throw new ArgumentOutOfRangeException(nameof(vertexLimit));
        var output = new List<SurfaceDrawBatch>();
        var groups = new Dictionary<(int Page, SurfaceOpacity Opacity), AtlasGroup>();
        var blendTiles = new Dictionary<SurfaceMaterial, int?>();
        foreach (var batch in input)
        {
            if (batch.Material.Opacity == SurfaceOpacity.Translucent || batch.Vertices.Length > vertexLimit
                || resolve(batch.Material) is not { } placement)
            {
                output.Add(batch);
                continue;
            }
            var key = (placement.Page, batch.Material.Opacity);
            if (!groups.TryGetValue(key, out var group))
            {
                group = new AtlasGroup(batch.Material, placement.Page);
                groups.Add(key, group);
            }
            if (group.Vertices.Count + batch.Vertices.Length > vertexLimit)
                group.Flush(output);
            int offset = group.Vertices.Count;
            group.Vertices.Capacity = Math.Max(group.Vertices.Capacity, offset + batch.Vertices.Length);
            group.Vertices.AddRange(batch.Vertices);
            group.Indices.Capacity = Math.Max(group.Indices.Capacity, group.Indices.Count + batch.Indices.Length);
            foreach (ushort index in batch.Indices)
                group.Indices.Add(checked((ushort)(offset + index)));
            int count = batch.Vertices.Length;
            int metaStart = group.Metadata.Count;
            group.Metadata.Capacity = Math.Max(group.Metadata.Capacity, metaStart + count);
            CollectionsMarshal.SetCount(group.Metadata, metaStart + count);
            var meta = CollectionsMarshal.AsSpan(group.Metadata).Slice(metaStart, count);
            for (int v = 0; v < count; v++)
            {
                int tileB = placement.Tile;
                float blend = 0f;
                if (batch.BlendMaterials is { } blendMaterials && batch.BlendWeights is { } blendWeights
                    && v < blendMaterials.Length && v < blendWeights.Length
                    && blendMaterials[v] is { } blendMaterial && blendWeights[v] > 0.004f)
                {
                    if (!blendTiles.TryGetValue(blendMaterial, out int? tile))
                    {
                        tile = resolve(blendMaterial) is { } secondary && secondary.Page == placement.Page
                            ? secondary.Tile
                            : null;
                        blendTiles[blendMaterial] = tile;
                    }
                    if (tile is { } blendTile && blendTile != placement.Tile)
                    {
                        tileB = blendTile;
                        blend = MathF.Min(blendWeights[v], 0.55f);
                    }
                }
                meta[v] = new Vector4(placement.Tile, tileB, blend, 2);
            }
            int colorStart = group.Colors.Count;
            group.Colors.Capacity = Math.Max(group.Colors.Capacity, colorStart + count);
            CollectionsMarshal.SetCount(group.Colors, colorStart + count);
            CollectionsMarshal.AsSpan(group.Colors).Slice(colorStart, count).Fill(placement.Tint);
        }
        foreach (var group in groups.Values)
            group.Flush(output);
        return output;
    }

    private sealed class AtlasGroup(SurfaceMaterial material, int page)
    {
        internal List<SurfaceVertex> Vertices { get; } = [];
        internal List<ushort> Indices { get; } = [];
        internal List<Vector4> Metadata { get; } = [];
        internal List<Color> Colors { get; } = [];

        internal void Flush(List<SurfaceDrawBatch> output)
        {
            if (Indices.Count == 0)
                return;
            output.Add(new SurfaceDrawBatch(material, Vertices.ToArray(), Indices.ToArray(), page, Metadata.ToArray(), Colors.ToArray()));
            Vertices.Clear();
            Indices.Clear();
            Metadata.Clear();
            Colors.Clear();
        }
    }

    internal static IReadOnlyList<SurfaceDrawBatch> Convert(SurfaceMesh mesh, Vector3 origin = default,
        int vertexLimit = MaxVertices)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        if (vertexLimit is < 3 or > MaxVertices)
            throw new ArgumentOutOfRangeException(nameof(vertexLimit));
        var result = new List<SurfaceDrawBatch>();
        var biomeIndex = mesh.BiomeBlends.Count > 0 ? BuildBiomeIndex(mesh.BiomeBlends) : null;
        foreach (var section in mesh.Sections)
        {
            Validate(section);
            var (blendMaterials, blendWeights) = ResolveBlends(mesh, section, section.Material, origin, biomeIndex);
            Build(section, section.Material, reverse: false, blendMaterials, blendWeights);
            if (section.BackMaterial is { } back)
                Build(section, back, reverse: true, null, null);
        }
        return result;

        void Build(SurfaceSection source, SurfaceMaterial material, bool reverse,
            SurfaceMaterial?[]? blendMaterials, float[]? blendWeights)
        {
            if (source.Indices.Count == 0)
                return;
            var key = LayeredMaterialKey.Compose(material);
            var vertices = new List<SurfaceVertex>(Math.Min(source.Vertices.Count, vertexLimit));
            var indices = new List<ushort>(Math.Min(source.Indices.Count, vertexLimit * 3));
            var batchMaterials = new List<SurfaceMaterial?>();
            var batchWeights = new List<float>();
            var remap = new int[source.Vertices.Count];
            Array.Fill(remap, -1);
            for (int i = 0; i < source.Indices.Count; i += 3)
            {
                int a = source.Indices[i];
                int b = source.Indices[i + 1];
                int c = source.Indices[i + 2];
                int needed = (remap[a] == -1 ? 1 : 0)
                    + (b == a || remap[b] != -1 ? 0 : 1)
                    + (c == a || c == b || remap[c] != -1 ? 0 : 1);
                if (vertices.Count + needed > vertexLimit)
                    Flush();
                indices.Add(Map(a));
                indices.Add(Map(reverse ? c : b));
                indices.Add(Map(reverse ? b : c));
            }
            Flush();

            ushort Map(int index)
            {
                int local = remap[index];
                if (local != -1)
                    return (ushort)local;
                local = vertices.Count;
                var vertex = source.Vertices[index];
                vertices.Add(reverse ? vertex with { Normal = -vertex.Normal } : vertex);
                batchMaterials.Add(blendMaterials is not null && index < blendMaterials.Length
                    ? blendMaterials[index]
                    : null);
                batchWeights.Add(blendWeights is not null && index < blendWeights.Length ? blendWeights[index] : 0f);
                remap[index] = local;
                return checked((ushort)local);
            }

            void Flush()
            {
                if (indices.Count == 0)
                    return;
                bool hasBlend = false;
                for (int i = 0; i < batchWeights.Count; i++)
                {
                    if (batchWeights[i] > 0.004f)
                    {
                        hasBlend = true;
                        break;
                    }
                }
                result.Add(new SurfaceDrawBatch(material, vertices.ToArray(), indices.ToArray(), -1, null, null, key,
                    hasBlend ? batchMaterials.ToArray() : null, hasBlend ? batchWeights.ToArray() : null));
                indices.Clear();
                vertices.Clear();
                batchMaterials.Clear();
                batchWeights.Clear();
                Array.Fill(remap, -1);
            }
        }
    }

    /// <summary>
    /// Reconstructs per-vertex secondary material and blend weight from the mesher's feather
    /// boundaries and biome-blend samples, in the same local space as the section vertices.
    /// </summary>
    private static (SurfaceMaterial?[]? Materials, float[]? Weights) ResolveBlends(
        SurfaceMesh mesh, SurfaceSection section, SurfaceMaterial material, Vector3 origin,
        Dictionary<(int X, int Z), List<BiomeBlendPoint>>? biomeIndex)
    {
        int count = section.Vertices.Count;
        if (count == 0 || material.Face != OctreeFace.Top)
            return (null, null);

        bool feather = material.Feather != SurfaceFeather.None && mesh.FeatherBoundaries.Count > 0;
        bool biome = material.BiomeBlend && biomeIndex is not null;
        if (!feather && !biome)
            return (null, null);

        var materials = new SurfaceMaterial?[count];
        var weights = new float[count];

        var relevantBoundaries = new List<FeatherBoundary>();
        if (feather)
        {
            foreach (var boundary in mesh.FeatherBoundaries)
            {
                if (SameMaterialKey(boundary.First, material) || SameMaterialKey(boundary.Second, material))
                    relevantBoundaries.Add(boundary);
            }
        }

        float selfFeatherWidth = FeatherWidth(material.Feather);
        for (int i = 0; i < count; i++)
        {
            var world = section.Vertices[i].Position + origin;
            SurfaceMaterial? bestMaterial = null;
            float bestWeight = 0f;

            if (biome)
            {
                float bestDistanceSq = float.MaxValue;
                int cellX = (int)MathF.Floor(world.X / BiomeIndexCellSize);
                int cellZ = (int)MathF.Floor(world.Z / BiomeIndexCellSize);
                for (int cx = cellX - 1; cx <= cellX + 1; cx++)
                for (int cz = cellZ - 1; cz <= cellZ + 1; cz++)
                {
                    if (!biomeIndex!.TryGetValue((cx, cz), out var points))
                        continue;
                    foreach (var point in points)
                    {
                        if (!SameMaterialKey(point.Primary, material) || point.Blend.Weight <= 0.004f)
                            continue;
                        float dx = point.Position.X - world.X;
                        float dz = point.Position.Z - world.Z;
                        float distanceSq = (dx * dx) + (dz * dz);
                        if (distanceSq < bestDistanceSq && distanceSq <= BiomeIndexMaxDistanceSq)
                        {
                            bestDistanceSq = distanceSq;
                            bestMaterial = point.Blend.Secondary;
                            bestWeight = point.Blend.Weight;
                        }
                    }
                }
            }

            foreach (var boundary in relevantBoundaries)
            {
                SurfaceMaterial other;
                if (SameMaterialKey(boundary.First, material))
                    other = boundary.Second;
                else
                    other = boundary.First;
                if (SameMaterialKey(other, material))
                    continue;

                float width = MathF.Min(selfFeatherWidth, FeatherWidth(other.Feather));
                if (width <= 0.01f)
                    continue;
                float distance = DistanceToSegment(world, boundary.A, boundary.B);
                float weight = 0.5f * MathF.Max(0f, 1f - (distance / width));
                if (weight > bestWeight)
                {
                    bestWeight = weight;
                    bestMaterial = other;
                }
            }

            if (bestMaterial is { } blendMaterial && bestWeight > 0.004f)
            {
                materials[i] = blendMaterial;
                weights[i] = MathF.Min(bestWeight, 0.55f);
            }
        }
        return (materials, weights);
    }

    private const float BiomeIndexCellSize = 2f;
    private const float BiomeIndexMaxDistanceSq = 9f;

    private static Dictionary<(int X, int Z), List<BiomeBlendPoint>> BuildBiomeIndex(
        IReadOnlyList<BiomeBlendPoint> points)
    {
        var index = new Dictionary<(int X, int Z), List<BiomeBlendPoint>>();
        foreach (var point in points)
        {
            var key = ((int)MathF.Floor(point.Position.X / BiomeIndexCellSize),
                (int)MathF.Floor(point.Position.Z / BiomeIndexCellSize));
            if (!index.TryGetValue(key, out var bucket))
                index[key] = bucket = [];
            bucket.Add(point);
        }
        return index;
    }

    private static bool SameMaterialKey(SurfaceMaterial a, SurfaceMaterial b)
        => string.Equals(LayeredMaterialKey.Compose(a), LayeredMaterialKey.Compose(b), StringComparison.Ordinal);

    private static float FeatherWidth(SurfaceFeather feather) => feather switch
    {
        SurfaceFeather.Short => 2f,
        SurfaceFeather.Medium => 4f,
        _ => 0f,
    };

    private static float DistanceToSegment(Vector3 point, Vector3 a, Vector3 b)
    {
        var ab = b - a;
        float lengthSq = ab.LengthSquared();
        if (lengthSq <= 1e-8f)
            return Vector3.Distance(point, a);
        float t = Math.Clamp(Vector3.Dot(point - a, ab) / lengthSq, 0f, 1f);
        return Vector3.Distance(point, a + (ab * t));
    }

    private static void Validate(SurfaceSection section)
    {
        if (section.Indices.Count % 3 != 0)
            throw new ArgumentException("A surface section must contain whole triangles.", nameof(section));
        foreach (int index in section.Indices)
            if ((uint)index >= (uint)section.Vertices.Count)
                throw new ArgumentException($"Surface index {index} is out of bounds.", nameof(section));
    }
}
