/**
 * Copyright (C) 2026 Theros <https://github.com/therosin>
 *
 * This file is part of LunarRay.
 *
 * LunarRay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * LunarRay is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with LunarRay.  If not, see <https://www.gnu.org/licenses/>.
 */

using System.Collections.Generic;
using System.Numerics;
using LunarRay.Assets;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using Raylib_cs;
using LunarRay.Core.Materials;

namespace LunarRay.Core.Renderer;

/// <summary>
/// Owns the streamer's shared GPU material and texture caches: block materials layered by the
/// <see cref="LayeredTextureCompositor"/>, legacy per-material textures resolved from YAML manifests,
/// wind-swaying foliage materials, and per-material vertex-color overrides used by the
/// untextured fallback path. Lifecycle is owned by <see cref="OctreeChunkStreamer"/>; call
/// <see cref="ClearCachedGpuResources"/> only from the main thread with a live GPU context.
/// </summary>
public sealed class TerrainMaterialCache
{
    private readonly TerrainLightingShader _terrainShader;
    private readonly FoliageShader _foliageShader;
    private readonly LayeredTextureCompositor _textureCompositor;

    public WorldContentRegistry? ContentRegistry { get; set; }
    public bool EnableLightingShader { get; set; } = true;
    public bool GenerateMipmaps { get; set; } = true;
    public TextureFilter TextureFilterMode { get; set; } = TextureFilter.Anisotropic4X;

    private readonly Dictionary<string, Material> _materialCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Material> _foliageMaterialCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Texture2D> _legacyTextureCache = new(StringComparer.Ordinal);
    private readonly HashSet<string> _texturedMaterials = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Color> _materialVertexColorOverrides = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MaterialAssetManifest?> _materialManifestCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly MaterialChannelCache _channelCache = new();
    private readonly CompositeMaterialCache _composites = new();

    public TerrainMaterialCache(
        TerrainLightingShader terrainShader,
        FoliageShader foliageShader,
        LayeredTextureCompositor textureCompositor)
    {
        _terrainShader = terrainShader;
        _foliageShader = foliageShader;
        _textureCompositor = textureCompositor;
    }

    public void SetVertexColorOverride(string materialId, Color color)
    {
        if (_materialVertexColorOverrides.TryGetValue(materialId, out var existing) && existing.Equals(color))
            return;
        _materialVertexColorOverrides[materialId] = color;
        VertexColorRevision++;
    }

    /// <summary>Increments whenever a material vertex-colour override changes.</summary>
    public long VertexColorRevision { get; private set; }

    public bool TryGetVertexColorOverride(string materialId, out Color color)
        => _materialVertexColorOverrides.TryGetValue(materialId, out color);

    public bool RemoveVertexColorOverride(string materialId)
    {
        if (!_materialVertexColorOverrides.Remove(materialId))
            return false;
        VertexColorRevision++;
        return true;
    }

    internal bool IsTexturedMaterial(string materialKey) => _texturedMaterials.Contains(materialKey);

    /// <summary>Unloads cached legacy textures and drops all cached GPU materials (main thread, live GPU only).</summary>
    public void ClearCachedGpuResources()
    {
        foreach (var tex in _legacyTextureCache.Values)
        {
            if (tex.Id > 0)
                Raylib.UnloadTexture(tex);
        }
        _legacyTextureCache.Clear();
        _channelCache.Clear();
        _composites.Clear();
        _texturedMaterials.Clear();
        _materialCache.Clear();
        _foliageMaterialCache.Clear();
    }

    internal bool TryGetOrCreateFoliageMaterial(string texturePath, out Material material)
    {
        if (_foliageMaterialCache.TryGetValue(texturePath, out material))
            return true;

        material = default;
        if (!_textureCompositor.TryGetFoliageTexture(texturePath, GenerateMipmaps, TextureFilterMode, out var tex))
            return false;

        if (!_foliageShader.IsReady)
            _foliageShader.TryInitialize();

        material = Raylib.LoadMaterialDefault();
        if (_foliageShader.IsReady)
            material.Shader = _foliageShader.Shader;
        Raylib.SetMaterialTexture(ref material, MaterialMapIndex.Albedo, tex);
        _foliageMaterialCache[texturePath] = material;
        return true;
    }

    internal Material GetOrCreateMaterial(string materialId)
    {
        var key = NormalizeMaterialRenderKey(materialId);
        if (_materialCache.TryGetValue(key, out var cached))
            return cached;

        if (EnableLightingShader && !_terrainShader.IsReady)
            _terrainShader.TryInitialize();

        var material = Raylib.LoadMaterialDefault();
        if (EnableLightingShader && _terrainShader.IsReady)
            material.Shader = _terrainShader.Shader;

        // Layered orthogonal key -> compose Base + Resource + Cover + Effect dynamically
        if (key.StartsWith(LayeredTextureCompositor.LayeredKeyPrefix, StringComparison.Ordinal)
            && ContentRegistry is not null
            && _textureCompositor.TryGetOrComposeTexture(key, ContentRegistry, GenerateMipmaps, TextureFilterMode, out var layeredTex))
        {
            // Translucent and unpacked batches need the same layered maps as atlas slots.
            CompositeTexture Channel(MaterialTextureChannel channel) =>
                _textureCompositor.ComposeChannelTexture(key, ContentRegistry, channel, GenerateMipmaps, TextureFilterMode);
            var composite = new CompositeMaterial
            {
                Key = key,
                Albedo = CompositeTexture.Standalone(layeredTex),
                Normal = Channel(MaterialTextureChannel.Normal),
                Specular = Channel(MaterialTextureChannel.Specular),
                Emissive = Channel(MaterialTextureChannel.Emissive),
            };
            composite.ApplyTo(ref material);
            _texturedMaterials.Add(key);
        }
        else if (TryGetOrCreateLegacyTexture(key, out var legacyTex))
        {
            Raylib.SetMaterialTexture(ref material, MaterialMapIndex.Albedo, legacyTex);
            if (TryResolveLegacyTextureAssetPath(key, out var texturePath))
            {
                var composite = _composites.GetOrAdd(
                    $"fallback:{texturePath}",
                    () =>
                    {
                        var channels = _channelCache.Resolve(
                            texturePath, GenerateMipmaps, TextureFilterMode,
                            cropAtlasTile: TextureAtlasRef.Parse(texturePath).IsAtlasTile);
                        return new CompositeMaterial
                        {
                            Key = texturePath,
                            Albedo = CompositeTexture.Standalone(legacyTex),
                            Normal = TextureOrEmpty(channels.Normal),
                            Specular = TextureOrEmpty(channels.Specular),
                            Emissive = TextureOrEmpty(channels.Emissive),
                        };
                    });
                composite.ApplyTo(ref material);
            }
            _texturedMaterials.Add(key);
        }

        _materialCache[key] = material;
        return material;
    }

    private bool TryGetOrCreateLegacyTexture(string materialRenderKey, out Texture2D texture)
    {
        if (_legacyTextureCache.TryGetValue(materialRenderKey, out texture))
            return true;

        if (!TryResolveLegacyTextureAssetPath(materialRenderKey, out var texturePath))
            return false;

        if (!_textureCompositor.TryGetSourceImageForTexture(texturePath, out var image))
            return false;

        texture = Raylib.LoadTextureFromImage(image);
        if (texture.Id == 0)
            return false;

        if (GenerateMipmaps)
            Raylib.GenTextureMipmaps(ref texture);

        var filter = (!GenerateMipmaps && TextureFilterMode == TextureFilter.Trilinear)
            ? TextureFilter.Bilinear
            : TextureFilterMode;
        Raylib.SetTextureFilter(texture, filter);
        Raylib.SetTextureWrap(texture, TextureWrap.Repeat);

        _legacyTextureCache[materialRenderKey] = texture;
        return true;
    }

    private bool TryResolveLegacyTextureAssetPath(string materialRenderKey, out string texturePath)
    {
        texturePath = string.Empty;
        if (string.IsNullOrWhiteSpace(materialRenderKey))
            return false;

        ParseMaterialRenderKey(materialRenderKey, out var materialId, out var requestedVariant);
        if (!_materialManifestCache.TryGetValue(materialId, out var manifest))
        {
            var manifestPath = $"Materials/{materialId}/material.yml";
            if (AssetLoader.Exists(manifestPath))
                manifest = AssetLoader.LoadYaml<MaterialAssetManifest>(manifestPath);
            _materialManifestCache[materialId] = manifest;
        }

        if (manifest is null)
            return false;

        string?[] candidates = requestedVariant switch
        {
            "top" => [manifest.Resolve(OctreeFace.Top), manifest.Resolve(OctreeFace.Front), manifest.Resolve(OctreeFace.Bottom)],
            "bottom" => [manifest.Resolve(OctreeFace.Bottom), manifest.Resolve(OctreeFace.Front), manifest.Resolve(OctreeFace.Top)],
            _ => [manifest.Resolve(OctreeFace.Front), manifest.Resolve(OctreeFace.Top), manifest.Resolve(OctreeFace.Bottom)],
        };
        for (int i = 0; i < candidates.Length; i++)
        {
            var c = candidates[i];
            if (string.IsNullOrWhiteSpace(c))
                continue;
            var atlasRef = TextureAtlasRef.Parse(c);
            if (!string.IsNullOrWhiteSpace(atlasRef.FilePath) && AssetLoader.Exists(atlasRef.FilePath))
            {
                texturePath = c;
                return true;
            }
        }

        return false;
    }

    private static string NormalizeMaterialRenderKey(string materialRenderKey)
        => string.IsNullOrWhiteSpace(materialRenderKey) ? "default" : materialRenderKey.Trim();

    private static void ParseMaterialRenderKey(string materialRenderKey, out string materialId, out string requestedVariant)
    {
        var normalized = NormalizeMaterialRenderKey(materialRenderKey);
        if (LayeredTextureCompositor.TryParseKey(normalized, out var baseId, out _, out _, out _, out var face))
        {
            materialId = baseId;
            requestedVariant = face == OctreeFace.Top ? "top" : (face == OctreeFace.Bottom ? "bottom" : "sides");
            return;
        }

        var parts = normalized.Split("::", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        materialId = parts.Length > 0 ? parts[0] : "default";
        requestedVariant = parts.Length > 1 ? parts[1].ToLowerInvariant() : "sides";
    }

    internal Color ResolveMaterialVertexColor(string materialKey, VoxelOpacity opacity)
    {
        ParseMaterialRenderKey(materialKey, out var baseMaterialId, out _);

        byte alpha = 255;
        if (opacity == VoxelOpacity.Translucent && ContentRegistry is not null && ContentRegistry.TryGetBlock(baseMaterialId, out var blockDef))
        {
            alpha = (byte)Math.Clamp((int)MathF.Round(blockDef.Alpha * 255f), 40, 255);
        }

        if (TryGetVertexColorOverride(baseMaterialId, out var custom))
            return new Color(custom.R, custom.G, custom.B, alpha);

        var normalized = NormalizeMaterialRenderKey(materialKey);
        if (_texturedMaterials.Contains(normalized))
            return new Color((byte)255, (byte)255, (byte)255, alpha);

        if (string.Equals(baseMaterialId, "grass", StringComparison.OrdinalIgnoreCase))
            return new Color((byte)116, (byte)168, (byte)92, alpha);
        if (string.Equals(baseMaterialId, "dirt", StringComparison.OrdinalIgnoreCase))
            return new Color((byte)165, (byte)128, (byte)98, alpha);
        if (string.Equals(baseMaterialId, "stone", StringComparison.OrdinalIgnoreCase))
            return new Color((byte)150, (byte)152, (byte)160, alpha);
        if (string.Equals(baseMaterialId, "sand", StringComparison.OrdinalIgnoreCase))
            return new Color((byte)224, (byte)206, (byte)158, alpha);
        if (string.Equals(baseMaterialId, "snow", StringComparison.OrdinalIgnoreCase))
            return new Color((byte)238, (byte)244, (byte)252, alpha);
        if (string.Equals(baseMaterialId, "water", StringComparison.OrdinalIgnoreCase))
            return new Color((byte)42, (byte)128, (byte)192, alpha);

        return new Color((byte)188, (byte)190, (byte)194, alpha);
    }

    internal Color ResolveAtlasVertexTint(string materialKey, VoxelOpacity opacity)
    {
        ParseMaterialRenderKey(materialKey, out var baseMaterialId, out _);
        byte alpha = 255;
        if (opacity == VoxelOpacity.Translucent && ContentRegistry is not null && ContentRegistry.TryGetBlock(baseMaterialId, out var blockDef))
            alpha = (byte)Math.Clamp((int)MathF.Round(blockDef.Alpha * 255f), 40, 255);

        if (TryGetVertexColorOverride(baseMaterialId, out var custom))
            return new Color(custom.R, custom.G, custom.B, alpha);

        return new Color((byte)255, (byte)255, (byte)255, alpha);
    }

    private sealed class MaterialAssetManifest
    {
        public string? Type { get; set; }
        public TextureSourceSpec? All { get; set; }
        public TextureSourceSpec? Top { get; set; }
        public TextureSourceSpec? Sides { get; set; }
        public TextureSourceSpec? Bottom { get; set; }
        public int AtlasCols { get; set; }
        public int AtlasRows { get; set; }
        public int[]? Tile { get; set; }
        public int[]? TopTile { get; set; }
        public int[]? SidesTile { get; set; }
        public int[]? BottomTile { get; set; }

        public string? Resolve(OctreeFace face) => new FaceTextureSet
        {
            All = All,
            Top = Top,
            Sides = Sides,
            Bottom = Bottom,
            AtlasCols = AtlasCols,
            AtlasRows = AtlasRows,
            Tile = Tile,
            TopTile = TopTile,
            SidesTile = SidesTile,
            BottomTile = BottomTile,
        }.ResolveForFace(face);
    }
    private static CompositeTexture TextureOrEmpty(Texture2D texture)
        => texture.Id > 0 ? CompositeTexture.Standalone(texture) : default;

}
