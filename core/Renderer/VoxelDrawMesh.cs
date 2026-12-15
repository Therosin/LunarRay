using LunarRay.Core.World.Content;
using Raylib_cs;

namespace LunarRay.Core.Renderer;

/// <summary>A material and GPU mesh for an entity or prop. Imported model meshes are borrowed.</summary>
internal readonly record struct VoxelDrawMesh(
    Mesh Mesh, Material Material, bool UsesAtlas, VoxelOpacity Opacity, RaylibSurfaceBatch? Owner = null) : IDisposable
{
    public void Dispose() => Owner?.Dispose();
}
