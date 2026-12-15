/**
 * Copyright (C) 2026 Theros <https://github.com/therosin>
 *
 * This file is part of LunarRay.
 *
 * LunarRay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 */

using Raylib_cs;
using LunarRay.Core.World.Content;

namespace LunarRay.Core.Materials;

/// <summary>
/// A resolved texture binding for one composite material channel. Atlas tiles and standalone
/// textures use the same representation; consumers decide whether the tile index or UV rectangle
/// is relevant to their draw path.
/// </summary>
public readonly record struct CompositeTexture(
    Texture2D Texture,
    Rectangle UvRect,
    int AtlasTileIndex = -1)
{
    public bool HasTexture => Texture.Id > 0;
    public bool IsAtlasTile => AtlasTileIndex >= 0;

    public static CompositeTexture Standalone(Texture2D texture, Rectangle? uvRect = null)
        => new(texture, uvRect ?? new Rectangle(0f, 0f, 1f, 1f), -1);

    public static CompositeTexture Atlas(Texture2D page, int tileIndex)
        => new(page, new Rectangle(0f, 0f, 1f, 1f), tileIndex);
}

/// <summary>
/// The shared, resolved appearance of a material. Produced by the layered material system and
/// consumed by terrain, prefab and entity render paths alike.
/// </summary>
public sealed class CompositeMaterial
{
    public string Key { get; init; } = string.Empty;
    public CompositeTexture Albedo { get; init; }
    public CompositeTexture Normal { get; init; }
    public CompositeTexture Specular { get; init; }
    public CompositeTexture Emissive { get; init; }
    public VoxelOpacity Opacity { get; init; } = VoxelOpacity.Opaque;
    public Color Tint { get; init; } = Color.White;

    public bool HasNormal => Normal.HasTexture;
    public bool HasSpecular => Specular.HasTexture;
    public bool HasEmissive => Emissive.HasTexture;
    public bool IsAtlas => Albedo.IsAtlasTile;

    public void ApplyTo(ref Material material)
    {
        if (Albedo.HasTexture)
            Raylib.SetMaterialTexture(ref material, MaterialMapIndex.Albedo, Albedo.Texture);
        // Always write optional channels so a previous submesh cannot leak its maps into this one.
        Raylib.SetMaterialTexture(ref material, MaterialMapIndex.Normal,
            Normal.HasTexture ? Normal.Texture : default);
        Raylib.SetMaterialTexture(ref material, MaterialMapIndex.Specular,
            Specular.HasTexture ? Specular.Texture : default);
        Raylib.SetMaterialTexture(ref material, MaterialMapIndex.Emission,
            Emissive.HasTexture ? Emissive.Texture : default);
    }

    /// <summary>Clears authored normal/specular/emissive maps from a reused material.</summary>
    public static void ClearOptionalChannels(ref Material material)
    {
        Raylib.SetMaterialTexture(ref material, MaterialMapIndex.Normal, default);
        Raylib.SetMaterialTexture(ref material, MaterialMapIndex.Specular, default);
        Raylib.SetMaterialTexture(ref material, MaterialMapIndex.Emission, default);
    }
}

/// <summary>Main-thread cache for resolved composite materials.</summary>
public sealed class CompositeMaterialCache
{
    private readonly Dictionary<string, CompositeMaterial> _materials = new(StringComparer.Ordinal);

    public CompositeMaterial GetOrAdd(string key, Func<CompositeMaterial> factory)
    {
        if (_materials.TryGetValue(key, out var existing))
            return existing;
        var material = factory();
        _materials[key] = material;
        return material;
    }

    public bool TryGet(string key, out CompositeMaterial material)
        => _materials.TryGetValue(key, out material!);

    public void Clear() => _materials.Clear();
}
