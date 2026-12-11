using System.Numerics;
using System.Runtime.CompilerServices;
using LunarRay.Core.Mesher;
using Raylib_cs;

namespace LunarRay.Core.Renderer;

/// <summary>Uploads a CPU draw batch and owns its Raylib mesh on the graphics thread.</summary>
internal sealed class RaylibSurfaceBatch : IDisposable
{
    private Mesh _mesh;
    private readonly int _graphicsThreadId;
    private bool _disposed;
    internal SurfaceMaterial Material { get; }
    internal int AtlasPage { get; }
    internal int PrimaryTile { get; }
    internal int[]? BlendPalette { get; }
    internal BoundingBox Bounds { get; }
    internal string? MaterialKey { get; }
    internal Mesh Mesh => _disposed ? throw new ObjectDisposedException(nameof(RaylibSurfaceBatch)) : _mesh;

    private RaylibSurfaceBatch(Mesh mesh, SurfaceMaterial material, int atlasPage, int primaryTile, int[]? blendPalette, BoundingBox bounds, int graphicsThreadId, string? materialKey)
    {
        _mesh = mesh;
        Material = material;
        AtlasPage = atlasPage;
        PrimaryTile = primaryTile;
        BlendPalette = blendPalette;
        Bounds = bounds;
        _graphicsThreadId = graphicsThreadId;
        MaterialKey = materialKey;
    }

    /// <summary>Raylib's native Matrix field order places translation in the last column.</summary>
    internal static Matrix4x4 Translate(Vector3 origin) => Matrix4x4.Transpose(Matrix4x4.CreateTranslation(origin));

    internal static unsafe RaylibSurfaceBatch Upload(SurfaceDrawBatch batch, int graphicsThreadId)
    {
        RequireGraphicsThread(graphicsThreadId);
        if (!Raylib.IsWindowReady())
            throw new InvalidOperationException("Terrain upload requires an open graphics context.");
        var mesh = new Mesh(batch.Vertices.Length, batch.Indices.Length / 3);
        try
        {
            mesh.Vertices = Allocate<float>(batch.Vertices.Length * 3);
            mesh.Normals = Allocate<float>(batch.Vertices.Length * 3);
            mesh.TexCoords = Allocate<float>(batch.Vertices.Length * 2);
            mesh.Indices = Allocate<ushort>(batch.Indices.Length);
            mesh.Colors = Allocate<byte>(batch.Vertices.Length * 4);
            if (batch.AtlasMetadata is { } atlas)
            {
                mesh.Tangents = Allocate<float>(batch.Vertices.Length * 4);
                atlas.AsSpan().CopyTo(new Span<Vector4>(mesh.Tangents, batch.Vertices.Length));
            }
            if (batch.VertexColors is { } colors)
                colors.AsSpan().CopyTo(new Span<Color>(mesh.Colors, batch.Vertices.Length));
            else
                new Span<byte>(mesh.Colors, batch.Vertices.Length * 4).Fill(255);
            batch.Indices.AsSpan().CopyTo(new Span<ushort>(mesh.Indices, batch.Indices.Length));
            var min = new Vector3(float.PositiveInfinity);
            var max = new Vector3(float.NegativeInfinity);
            // SurfaceVertex is a blittable 8-float struct with no enforced StructLayout,
            // so guard the unsafe pointer pass behind an explicit size check and fall back
            // to the managed loop if the layout ever changes.
            if (Unsafe.SizeOf<SurfaceVertex>() != 8 * sizeof(float))
            {
                var positions = new Span<Vector3>(mesh.Vertices, batch.Vertices.Length);
                var normals = new Span<Vector3>(mesh.Normals, batch.Vertices.Length);
                var texCoords = new Span<Vector2>(mesh.TexCoords, batch.Vertices.Length);
                for (int i = 0; i < batch.Vertices.Length; i++)
                {
                    var vertex = batch.Vertices[i];
                    positions[i] = vertex.Position;
                    normals[i] = vertex.Normal;
                    texCoords[i] = vertex.UV;
                    min = Vector3.Min(min, vertex.Position);
                    max = Vector3.Max(max, vertex.Position);
                }
            }
            else
            {
                unsafe
                {
                    fixed (SurfaceVertex* source = batch.Vertices)
                    {
                        float* dstPos = (float*)mesh.Vertices;
                        float* dstNorm = (float*)mesh.Normals;
                        float* dstUV = (float*)mesh.TexCoords;
                        int count = batch.Vertices.Length;
                        for (int i = 0; i < count; i++)
                        {
                            SurfaceVertex* s = source + i;
                            float* dp = dstPos + i * 3;
                            dp[0] = s->Position.X;
                            dp[1] = s->Position.Y;
                            dp[2] = s->Position.Z;
                            float* dn = dstNorm + i * 3;
                            dn[0] = s->Normal.X;
                            dn[1] = s->Normal.Y;
                            dn[2] = s->Normal.Z;
                            float* du = dstUV + i * 2;
                            du[0] = s->UV.X;
                            du[1] = s->UV.Y;
                            if (s->Position.X < min.X) min.X = s->Position.X;
                            if (s->Position.Y < min.Y) min.Y = s->Position.Y;
                            if (s->Position.Z < min.Z) min.Z = s->Position.Z;
                            if (s->Position.X > max.X) max.X = s->Position.X;
                            if (s->Position.Y > max.Y) max.Y = s->Position.Y;
                            if (s->Position.Z > max.Z) max.Z = s->Position.Z;
                        }
                    }
                }
            }
            Raylib.UploadMesh(ref mesh, false);
            if (mesh.VboId is null || mesh.VboId[0] == 0)
                throw new InvalidOperationException("Raylib did not create a vertex buffer for the terrain mesh.");
            return new RaylibSurfaceBatch(mesh, batch.Material, batch.AtlasPage, batch.PrimaryTile, batch.BlendPalette, new BoundingBox(min, max), graphicsThreadId, batch.MaterialKey);
        }
        catch
        {
            Raylib.UnloadMesh(mesh);
            throw;
        }

        static T* Allocate<T>(int count) where T : unmanaged
        {
            var buffer = (T*)Raylib.MemAlloc(checked((uint)(count * sizeof(T))));
            if (buffer is null)
                throw new OutOfMemoryException();
            return buffer;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        RequireGraphicsThread(_graphicsThreadId);
        Raylib.UnloadMesh(_mesh);
        _mesh = default;
        _disposed = true;
    }

    private static void RequireGraphicsThread(int graphicsThreadId)
    {
        if (Environment.CurrentManagedThreadId != graphicsThreadId)
            throw new InvalidOperationException("Raylib mesh resources belong to the graphics thread.");
    }
}
