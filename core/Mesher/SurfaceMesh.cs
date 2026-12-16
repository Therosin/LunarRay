using System.Numerics;
using LunarRay.Core.World;

namespace LunarRay.Core.Mesher;

public enum SurfaceOpacity { Opaque, Cutout, Translucent }
public enum SurfaceFeather { None, Short, Medium }
public enum SurfaceTextureSpace { World, Local }

public readonly record struct SurfaceMaterial(
    string BaseId, string? ResourceId, string? CoverId, string? EffectId, OctreeFace Face,
    SurfaceOpacity Opacity, SurfaceFeather Feather, bool BiomeBlend);

public readonly record struct BlockSurface(SurfaceOpacity Opacity, bool IsFluid);
public readonly record struct BiomeSurfaceBlend(SurfaceMaterial Secondary, float Weight);

/// <summary>Content data available to a mesh worker. Callbacks must be stable for the build.</summary>
public interface ISurfaceContent
{
    BlockSurface Block(string? id);
    SurfaceFeather Feather(string? block, string? resource, string? cover);
    bool AllowsBiomeBlend(string? block, string? resource, string? cover);
    float FoliageDensity(string? cover);
    BiomeSurfaceBlend? SampleBiome(Vector3 worldPosition) => null;
    int BlockLightEmission(string? id) => 0;
    float WaterRecess => 0.12f;
}

public readonly record struct MeshRegion(Vector3 Origin, float Size);
public readonly record struct MeshNeighbor(MeshRegion Region, SurfaceOctree? Snapshot, bool IsOutsideWorld = false,
    float TessellationScale = 1f);
public readonly record struct SurfaceVertex(Vector3 Position, Vector3 Normal, Vector2 UV);
public sealed record SurfaceSection(SurfaceMaterial Material, SurfaceMaterial? BackMaterial,
    IReadOnlyList<SurfaceVertex> Vertices, IReadOnlyList<int> Indices);
/// <summary>Oriented loops in world space. Inner loops exclude holes from eligible foliage area.</summary>
public sealed record FoliageRegion(string CoverId, float Density, IReadOnlyList<IReadOnlyList<Vector3>> WorldContours);
public sealed record FeatherBoundary(Vector3 A, Vector3 B, SurfaceMaterial First, SurfaceMaterial Second);
public sealed record BiomeBlendPoint(Vector3 Position, SurfaceMaterial Primary, BiomeSurfaceBlend Blend);
public readonly record struct SurfaceBuildStats(int VisitedBranches, int ClipOperations, int Triangles, long AllocatedBytes = 0);
public sealed record SurfaceMesh(IReadOnlyList<SurfaceSection> Sections, IReadOnlyList<FoliageRegion> Foliage,
    IReadOnlyList<FeatherBoundary> FeatherBoundaries, IReadOnlyList<BiomeBlendPoint> BiomeBlends,
    IReadOnlyList<MeshRegion> UnresolvedNeighbors, SurfaceBuildStats Stats);
