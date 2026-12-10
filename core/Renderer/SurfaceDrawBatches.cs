using System.Numerics;
using System.Runtime.InteropServices;
using LunarRay.Core.Materials;
using LunarRay.Core.Mesher;
using Raylib_cs;

namespace LunarRay.Core.Renderer;

internal sealed record SurfaceDrawBatch(SurfaceMaterial Material, SurfaceVertex[] Vertices, ushort[] Indices,
    int AtlasPage = -1, Vector4[]? AtlasMetadata = null, Color[]? VertexColors = null, string? MaterialKey = null);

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
            CollectionsMarshal.AsSpan(group.Metadata).Slice(metaStart, count).Fill(new Vector4(placement.Tile, placement.Tile, 0, 2));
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

    internal static IReadOnlyList<SurfaceDrawBatch> Convert(SurfaceMesh mesh, int vertexLimit = MaxVertices)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        if (vertexLimit is < 3 or > MaxVertices)
            throw new ArgumentOutOfRangeException(nameof(vertexLimit));
        var result = new List<SurfaceDrawBatch>();
        foreach (var section in mesh.Sections)
        {
            Validate(section);
            Build(section, section.Material, reverse: false);
            if (section.BackMaterial is { } back)
                Build(section, back, reverse: true);
        }
        return result;

        void Build(SurfaceSection source, SurfaceMaterial material, bool reverse)
        {
            if (source.Indices.Count == 0)
                return;
            var key = LayeredMaterialKey.Compose(material);
            var vertices = new List<SurfaceVertex>(Math.Min(source.Vertices.Count, vertexLimit));
            var indices = new List<ushort>(Math.Min(source.Indices.Count, vertexLimit * 3));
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
                remap[index] = local;
                return checked((ushort)local);
            }

            void Flush()
            {
                if (indices.Count == 0)
                    return;
                result.Add(new SurfaceDrawBatch(material, vertices.ToArray(), indices.ToArray(), -1, null, null, key));
                indices.Clear();
                vertices.Clear();
                Array.Fill(remap, -1);
            }
        }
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
