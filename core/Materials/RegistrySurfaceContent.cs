using System.Numerics;
using LunarRay.Core.Mesher;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;

namespace LunarRay.Core.Materials;

/// <summary>Projects the content registry into the CPU mesher's geometry and appearance queries.</summary>
public sealed class RegistrySurfaceContent(
    WorldContentRegistry? registry, Func<Vector3, BiomeSurfaceBlend?>? sampleBiome = null) : ISurfaceContent
{
    private readonly WorldContentRegistry? _registry = registry;
    public WorldContentRegistry? Registry => _registry;

    public BlockSurface Block(string? id) => new((SurfaceOpacity)(_registry?.ResolveOpacity(id) ?? VoxelOpacity.Opaque),
        _registry?.TryGetBlock(id, out var block) == true && block.IsFluid);

    public SurfaceFeather Feather(string? block, string? resource, string? cover)
        => (SurfaceFeather)(_registry?.ResolveSurfaceFeather(block, resource, cover) ?? SurfaceFeatherMode.None);

    public bool AllowsBiomeBlend(string? block, string? resource, string? cover)
        => _registry?.AllowsBiomeBlend(block, resource, cover) == true;

    public float FoliageDensity(string? cover)
        => _registry?.TryGetCover(cover, out var definition) == true && definition.Foliage.Count > 0 ? definition.FoliageDensity : 0;

    public BiomeSurfaceBlend? SampleBiome(Vector3 worldPosition) => sampleBiome?.Invoke(worldPosition);

    public int BlockLightEmission(string? id) => _registry?.ResolveLightEmission(id) ?? 0;

    public float WaterRecess => OctreeBiomeTerrainGenerator.WaterSurfaceRecess;

    public static string CompositorKey(SurfaceMaterial material) => LayeredMaterialKey.Compose(material);
}
