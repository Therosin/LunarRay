using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using LunarRay.Core.Materials;
using LunarRay.Core.Mesher;
using LunarRay.Core.World;
using Raylib_cs;

namespace LunarRay.Core.Renderer;

internal sealed record SurfaceDrawBatch(SurfaceMaterial Material, SurfaceVertex[] Vertices, ushort[] Indices,
    int AtlasPage = -1, Vector4[]? AtlasMetadata = null, Color[]? VertexColors = null, string? MaterialKey = null,
    SurfaceMaterial?[]? BlendMaterials = null, float[]? BlendWeights = null,
    int PrimaryTile = -1, int[]? BlendPalette = null);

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
        var groups = new Dictionary<(int Page, SurfaceOpacity Opacity, int Tile), AtlasGroup>();
        var blendTiles = new Dictionary<SurfaceMaterial, int?>();
        foreach (var batch in input)
        {
            if (batch.Material.Opacity == SurfaceOpacity.Translucent || batch.Vertices.Length > vertexLimit
                || resolve(batch.Material) is not { } placement)
            {
                output.Add(batch);
                continue;
            }
            // The primary tile is uniform per batch now, so materials that resolve to different
            // tiles must not share a group.
            var key = (placement.Page, batch.Material.Opacity, placement.Tile);
            if (!groups.TryGetValue(key, out var group))
            {
                group = new AtlasGroup(batch.Material, placement.Page, placement.Tile);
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
            int secondaryStart = group.SecondaryTiles.Count;
            group.SecondaryTiles.Capacity = Math.Max(group.SecondaryTiles.Capacity, secondaryStart + count);
            group.SecondaryWeights.Capacity = Math.Max(group.SecondaryWeights.Capacity, secondaryStart + count);
            CollectionsMarshal.SetCount(group.SecondaryTiles, secondaryStart + count);
            CollectionsMarshal.SetCount(group.SecondaryWeights, secondaryStart + count);
            for (int v = 0; v < count; v++)
            {
                int tileB = -1;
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
                group.SecondaryTiles[secondaryStart + v] = tileB;
                group.SecondaryWeights[secondaryStart + v] = blend;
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

    private sealed class AtlasGroup(SurfaceMaterial material, int page, int primaryTile)
    {
        internal List<SurfaceVertex> Vertices { get; } = [];
        internal List<ushort> Indices { get; } = [];
        internal List<int> SecondaryTiles { get; } = [];
        internal List<float> SecondaryWeights { get; } = [];
        internal List<Color> Colors { get; } = [];
        internal int PrimaryTile { get; } = primaryTile;

        internal void Flush(List<SurfaceDrawBatch> output)
        {
            if (Indices.Count == 0)
                return;
            int count = Vertices.Count;
            // Choose up to 4 distinct secondary tiles by highest total blend weight.
            var totals = new Dictionary<int, float>();
            for (int i = 0; i < count; i++)
            {
                int tile = SecondaryTiles[i];
                if (tile < 0) continue;
                float w = SecondaryWeights[i];
                if (w <= 0.004f) continue;
                totals[tile] = totals.GetValueOrDefault(tile) + w;
            }
            var palette = totals.OrderByDescending(kv => kv.Value)
                .Take(4)
                .Select(kv => kv.Key)
                .ToArray();
            var paletteSet = new HashSet<int>(palette);
            // Map tile -> slot index.
            var slotOf = new Dictionary<int, int>();
            for (int s = 0; s < palette.Length; s++)
                slotOf[palette[s]] = s;

            var metadata = new Vector4[count];
            for (int i = 0; i < count; i++)
            {
                int tile = SecondaryTiles[i];
                float w = SecondaryWeights[i];
                var vec = new Vector4(0f, 0f, 0f, 0f);
                if (tile >= 0 && paletteSet.Contains(tile) && w > 0.004f)
                {
                    int slot = slotOf[tile];
                    w = MathF.Min(w, 0.55f);
                    switch (slot)
                    {
                        case 0: vec.X = w; break;
                        case 1: vec.Y = w; break;
                        case 2: vec.Z = w; break;
                        default: vec.W = w; break;
                    }
                }
                metadata[i] = vec;
            }

            var paletteArray = new int[4];
            for (int s = 0; s < 4; s++)
                paletteArray[s] = s < palette.Length ? palette[s] : PrimaryTile;

            output.Add(new SurfaceDrawBatch(material, Vertices.ToArray(), Indices.ToArray(), page,
                metadata, Colors.ToArray(), null, null, null, PrimaryTile, paletteArray));
            Vertices.Clear();
            Indices.Clear();
            SecondaryTiles.Clear();
            SecondaryWeights.Clear();
            Colors.Clear();
        }
    }

    internal static IReadOnlyList<SurfaceDrawBatch> Convert(SurfaceMesh mesh, Vector3 origin = default,
        int vertexLimit = MaxVertices, SurfaceMeshMetrics? metrics = null)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        if (vertexLimit is < 3 or > MaxVertices)
            throw new ArgumentOutOfRangeException(nameof(vertexLimit));
        long allocStart = metrics is null ? 0 : GC.GetAllocatedBytesForCurrentThread();
        var result = new List<SurfaceDrawBatch>();
        var ids = new MaterialIdResolver();
        var biomeIndex = mesh.BiomeBlends.Count > 0 ? BuildBiomeIndex(mesh.BiomeBlends, ids) : null;
        foreach (var section in mesh.Sections)
        {
            long tValidate = metrics is null ? 0 : Stopwatch.GetTimestamp();
            Validate(section);
            if (metrics is not null)
                metrics.ConvertValidateTicks += Stopwatch.GetTimestamp() - tValidate;

            long tBlend = metrics is null ? 0 : Stopwatch.GetTimestamp();
            var (blendMaterials, blendWeights) = ResolveBlends(mesh, section, section.Material, origin, biomeIndex, ids, metrics);
            if (metrics is not null)
                metrics.ConvertBlendTicks += Stopwatch.GetTimestamp() - tBlend;

            long tBuild = metrics is null ? 0 : Stopwatch.GetTimestamp();
            if (metrics is not null)
            {
                metrics.ConvertSections++;
                metrics.ConvertVertices += section.Vertices.Count;
            }
            Build(section, section.Material, reverse: false, blendMaterials, blendWeights);
            if (section.BackMaterial is { } back)
                Build(section, back, reverse: true, null, null);
            if (metrics is not null)
                metrics.ConvertBuildTicks += Stopwatch.GetTimestamp() - tBuild;
        }
        if (metrics is not null)
            metrics.ConvertAllocatedBytes += GC.GetAllocatedBytesForCurrentThread() - allocStart;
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
                if (metrics is not null) metrics.ConvertBatches++;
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
        Dictionary<(int X, int Z), List<(BiomeBlendPoint Point, int PrimaryId)>>? biomeIndex,
        MaterialIdResolver ids, SurfaceMeshMetrics? metrics = null)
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

        long tFeather = metrics is null ? 0 : Stopwatch.GetTimestamp();
        int selfId = ids.Id(material);
        float selfFeatherWidth = FeatherWidth(material.Feather);

        // Hoist everything that depends only on the section material: the original code resolved the
        // same boundary materials and widths once per vertex, 269k string key compositions a build.
        var relevantBoundaries = new List<PreparedBoundary>();
        if (feather)
        {
            foreach (var boundary in mesh.FeatherBoundaries)
            {
                if (metrics is not null) metrics.ConvertMaterialKeyCalls += 2;
                int firstId = ids.Id(boundary.First);
                int secondId = ids.Id(boundary.Second);
                if (firstId != selfId && secondId != selfId)
                    continue;
                var other = firstId == selfId ? boundary.Second : boundary.First;
                int otherId = firstId == selfId ? secondId : firstId;
                if (otherId == selfId)
                    continue;
                float width = MathF.Min(selfFeatherWidth, FeatherWidth(other.Feather));
                if (width <= 0.01f)
                    continue;
                relevantBoundaries.Add(new PreparedBoundary(boundary.A, boundary.B, other, width));
            }
        }

        for (int i = 0; i < count; i++)
        {
            var world = section.Vertices[i].Position + origin;
            SurfaceMaterial? bestMaterial = null;
            float bestWeight = 0f;

            if (biome)
            {
                long tBiome = metrics is null ? 0 : Stopwatch.GetTimestamp();
                float bestDistanceSq = float.MaxValue;
                int cellX = (int)MathF.Floor(world.X / BiomeIndexCellSize);
                int cellZ = (int)MathF.Floor(world.Z / BiomeIndexCellSize);
                for (int cx = cellX - 1; cx <= cellX + 1; cx++)
                for (int cz = cellZ - 1; cz <= cellZ + 1; cz++)
                {
                    if (!biomeIndex!.TryGetValue((cx, cz), out var points))
                        continue;
                    foreach (var (point, primaryId) in points)
                    {
                        if (metrics is not null) metrics.ConvertBiomeCandidates++;
                        if (primaryId != selfId)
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
                if (metrics is not null)
                    metrics.ConvertBiomeTicks += Stopwatch.GetTimestamp() - tBiome;
            }

            foreach (var boundary in relevantBoundaries)
            {
                if (metrics is not null) metrics.ConvertBoundaryChecks++;
                float distance = DistanceToSegment(world, boundary.A, boundary.B);
                float weight = 0.5f * MathF.Max(0f, 1f - (distance / boundary.Width));
                if (weight > bestWeight)
                {
                    bestWeight = weight;
                    bestMaterial = boundary.Material;
                }
            }

            if (bestMaterial is { } blendMaterial && bestWeight > 0.004f)
            {
                materials[i] = blendMaterial;
                weights[i] = MathF.Min(bestWeight, 0.55f);
            }
        }
        if (metrics is not null)
            metrics.ConvertFeatherTicks += Stopwatch.GetTimestamp() - tFeather;
        return (materials, weights);
    }

    private readonly record struct PreparedBoundary(Vector3 A, Vector3 B, SurfaceMaterial Material, float Width);

    /// <summary>
    /// Section-local identity for a surface material. Equivalent to
    /// <see cref="LayeredMaterialKey.Compose(SurfaceMaterial)"/> equality, but resolved to an int
    /// once per distinct material instead of rebuilding strings per comparison.
    /// </summary>
    private readonly record struct MaterialIdentity(string BaseId, string? ResourceId, string? CoverId,
        string? EffectId, int FaceGroup)
    {
        internal static MaterialIdentity From(SurfaceMaterial material) => new(
            (material.BaseId ?? string.Empty).Trim(),
            material.ResourceId?.Trim(),
            material.CoverId?.Trim(),
            material.EffectId?.Trim(),
            material.Face switch
            {
                OctreeFace.Top => 0,
                OctreeFace.Bottom => 1,
                _ => 2,
            });
    }

    private sealed class MaterialIdResolver
    {
        private readonly Dictionary<MaterialIdentity, int> _ids = new();

        internal int Id(SurfaceMaterial material)
        {
            var identity = MaterialIdentity.From(material);
            if (_ids.TryGetValue(identity, out int id))
                return id;
            id = _ids.Count;
            _ids[identity] = id;
            return id;
        }
    }

    private const float BiomeIndexCellSize = 2f;
    private const float BiomeIndexMaxDistanceSq = 9f;

    private static Dictionary<(int X, int Z), List<(BiomeBlendPoint Point, int PrimaryId)>> BuildBiomeIndex(
        IReadOnlyList<BiomeBlendPoint> points, MaterialIdResolver ids)
    {
        var index = new Dictionary<(int X, int Z), List<(BiomeBlendPoint, int)>>();
        foreach (var point in points)
        {
            // A point whose weight cannot beat the 0.004 threshold can never be selected.
            if (point.Blend.Weight <= 0.004f)
                continue;
            var key = ((int)MathF.Floor(point.Position.X / BiomeIndexCellSize),
                (int)MathF.Floor(point.Position.Z / BiomeIndexCellSize));
            if (!index.TryGetValue(key, out var bucket))
                index[key] = bucket = [];
            bucket.Add((point, ids.Id(point.Primary)));
        }
        return index;
    }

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
