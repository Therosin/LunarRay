using System.Numerics;
using LunarRay.Core.Mesher;
using LunarRay.Core.World;
using Raylib_cs;

namespace LunarRay.Core.Renderer;

/// <summary>One published chunk's terrain surface and its optional foliage billboards.</summary>
internal sealed class TerrainChunkGraphics : IDisposable
{
    private IReadOnlyList<FoliageDrawMesh> _foliage;
    private VoxelLightEngine? _appliedLightEngine;
    private bool _hasAppliedLightStamp;
    private long _appliedLightStamp;

    internal TerrainChunkGraphics(SurfaceUpload<RaylibSurfaceBatch> surface,
        IReadOnlyList<FoliageDrawMesh> foliage)
    {
        Surface = surface;
        _foliage = foliage;
    }

    internal SurfaceUpload<RaylibSurfaceBatch> Surface { get; }
    internal IReadOnlyList<FoliageDrawMesh> Foliage => _foliage;

    internal bool MatchesAppliedLighting(VoxelLightEngine engine, long stamp)
        => _hasAppliedLightStamp && ReferenceEquals(_appliedLightEngine, engine) && _appliedLightStamp == stamp;

    internal void SetAppliedLighting(VoxelLightEngine engine, long stamp)
    {
        _appliedLightEngine = engine;
        _appliedLightStamp = stamp;
        _hasAppliedLightStamp = true;
    }

    /// <summary>
    /// Replaces the foliage meshes of this representation, disposing the previous set. Foliage is
    /// keyed to the terrain representation it was built from, so replacing it never touches the
    /// terrain upload. Graphics-thread only.
    /// </summary>
    internal void AdoptFoliage(IReadOnlyList<FoliageDrawMesh> foliage)
    {
        var previous = _foliage;
        _foliage = foliage;
        for (int i = previous.Count - 1; i >= 0; i--)
            previous[i].Dispose();
    }

    public void Dispose()
    {
        Surface.Dispose();
        var foliage = _foliage;
        _foliage = Array.Empty<FoliageDrawMesh>();
        for (int i = foliage.Count - 1; i >= 0; i--)
            foliage[i].Dispose();
    }
}

/// <summary>GPU billboard meshes for one foliage texture, in chunk-local space.</summary>
internal sealed class FoliageDrawMesh : IDisposable
{
    private readonly List<Mesh> _meshes;

    private FoliageDrawMesh(List<Mesh> meshes, Material material, int triangleCount,
        Vector3 min, Vector3 max)
    {
        _meshes = meshes;
        Material = material;
        TriangleCount = triangleCount;
        Min = min;
        Max = max;
    }

    internal Material Material { get; }
    internal int TriangleCount { get; }
    internal Vector3 Min { get; }
    internal Vector3 Max { get; }
    internal IReadOnlyList<Mesh> Meshes => _meshes;

    internal static FoliageDrawMesh? Create(string texturePath, FoliageMeshData data,
        TerrainMaterialCache materials)
    {
        if (data.Vertices.Count == 0 || data.Indices.Count < 3
            || !materials.TryGetOrCreateFoliageMaterial(texturePath, out var material))
            return null;

        var meshes = new List<Mesh>();
        var vertices = new List<Vector3>(512);
        var normals = new List<Vector3>(512);
        var uvs = new List<Vector2>(512);
        var indices = new List<ushort>(768);
        var remap = new Dictionary<int, ushort>(512);
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        int triangles = 0;

        void Commit()
        {
            if (vertices.Count == 0 || indices.Count == 0)
                return;
            var mesh = new Mesh(vertices.Count, indices.Count / 3);
            mesh.AllocVertices();
            mesh.AllocNormals();
            mesh.AllocTexCoords();
            mesh.AllocColors();
            mesh.AllocIndices();

            var vertexSpan = mesh.VerticesAs<float>();
            var normalSpan = mesh.NormalsAs<float>();
            var uvSpan = mesh.TexCoordsAs<float>();
            var colorSpan = mesh.ColorsAs<byte>();
            var indexSpan = mesh.IndicesAs<ushort>();

            for (int i = 0; i < vertices.Count; i++)
            {
                int vi = i * 3;
                vertexSpan[vi] = vertices[i].X;
                vertexSpan[vi + 1] = vertices[i].Y;
                vertexSpan[vi + 2] = vertices[i].Z;
                normalSpan[vi] = normals[i].X;
                normalSpan[vi + 1] = normals[i].Y;
                normalSpan[vi + 2] = normals[i].Z;
                int ti = i * 2;
                uvSpan[ti] = uvs[i].X;
                uvSpan[ti + 1] = uvs[i].Y;
                int ci = i * 4;
                colorSpan[ci] = 255;
                colorSpan[ci + 1] = 255;
                colorSpan[ci + 2] = 255;
                colorSpan[ci + 3] = 255;
            }
            for (int i = 0; i < indices.Count; i++)
                indexSpan[i] = indices[i];

            Raylib.UploadMesh(ref mesh, false);
            meshes.Add(mesh);
            vertices.Clear();
            normals.Clear();
            uvs.Clear();
            indices.Clear();
            remap.Clear();
        }

        ushort Map(int source)
        {
            if (remap.TryGetValue(source, out ushort mapped))
                return mapped;
            mapped = (ushort)vertices.Count;
            remap[source] = mapped;
            var vertex = data.Vertices[source];
            vertices.Add(vertex);
            normals.Add(data.Normals[source]);
            uvs.Add(data.UVs[source]);
            min = Vector3.Min(min, vertex);
            max = Vector3.Max(max, vertex);
            return mapped;
        }

        try
        {
            for (int i = 0; i + 2 < data.Indices.Count; i += 3)
            {
                int a = data.Indices[i];
                int b = data.Indices[i + 1];
                int c = data.Indices[i + 2];
                int needed = (remap.ContainsKey(a) ? 0 : 1) + (remap.ContainsKey(b) ? 0 : 1)
                    + (remap.ContainsKey(c) ? 0 : 1);
                if (vertices.Count > 0 && vertices.Count + needed > ushort.MaxValue)
                    Commit();
                indices.Add(Map(a));
                indices.Add(Map(b));
                indices.Add(Map(c));
                triangles++;
            }
            Commit();

            return meshes.Count == 0
                ? null
                : new FoliageDrawMesh(meshes, material, triangles, min, max);
        }
        catch
        {
            // A partially built mesh group must not leak GPU meshes when an upload throws.
            if (Raylib.IsWindowReady())
            {
                for (int i = 0; i < meshes.Count; i++)
                    Raylib.UnloadMesh(meshes[i]);
            }
            meshes.Clear();
            throw;
        }
    }

    public void Dispose()
    {
        if (Raylib.IsWindowReady())
        {
            for (int i = 0; i < _meshes.Count; i++)
                Raylib.UnloadMesh(_meshes[i]);
        }
        _meshes.Clear();
    }
}
