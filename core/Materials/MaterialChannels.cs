/**
 * Copyright (C) 2026 Theros <https://github.com/therosin>
 *
 * This file is part of LunarRay and is licensed under GPL-3.0-or-later.
 */

using Raylib_cs;
using LunarRay.Core.World.Content;

namespace LunarRay.Core.Materials;

public enum MaterialTextureChannel
{
    Albedo,
    Emissive,
    Normal,
    Specular,
}

/// <summary>Companion texture convention shared by authored atlas sets and individual materials.</summary>
public static class MaterialChannelPaths
{
    public static string Suffix(MaterialTextureChannel channel) => channel switch
    {
        MaterialTextureChannel.Emissive => "_EM",
        MaterialTextureChannel.Normal => "_NRM",
        MaterialTextureChannel.Specular => "_SPC",
        _ => string.Empty,
    };

    public static string? CompanionPath(string assetPath, MaterialTextureChannel channel)
    {
        if (channel == MaterialTextureChannel.Albedo || string.IsNullOrWhiteSpace(assetPath))
            return null;

        var atlasRef = TextureAtlasRef.Parse(assetPath);
        if (string.IsNullOrWhiteSpace(atlasRef.FilePath))
            return null;

        string file = InsertSuffix(atlasRef.FilePath, Suffix(channel));
        return atlasRef.IsAtlasTile
            ? TextureAtlasRef.Format(file, atlasRef.Col, atlasRef.Row, atlasRef.Cols, atlasRef.Rows)
            : file;
    }

    private static string InsertSuffix(string filePath, string suffix)
    {
        int slash = Math.Max(filePath.LastIndexOf('/'), filePath.LastIndexOf('\\'));
        int dot = filePath.LastIndexOf('.');
        return dot > slash
            ? filePath[..dot] + suffix + filePath[dot..]
            : filePath + suffix;
    }
}

/// <summary>Optional companion GPU textures for one authored material.</summary>
public sealed class MaterialChannelSet
{
    public Texture2D Albedo;
    public Texture2D Emissive;
    public Texture2D Normal;
    public Texture2D Specular;
    public bool HasEmissive => Emissive.Id > 0;
    public bool HasNormal => Normal.Id > 0;
    public bool HasSpecular => Specular.Id > 0;
}

/// <summary>Shared, main-thread companion texture cache for authored materials and atlas sheets.</summary>
public sealed class MaterialChannelCache : IDisposable
{
    private readonly Dictionary<string, MaterialChannelSet> _sets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Texture2D> _companions = new(StringComparer.OrdinalIgnoreCase);

    public MaterialChannelSet Resolve(string basePath, bool generateMipmaps, TextureFilter filter, bool cropAtlasTile = false)
    {
        string key = $"{basePath}|crop={cropAtlasTile}";
        if (_sets.TryGetValue(key, out var existing))
            return existing;

        var set = new MaterialChannelSet
        {
            Emissive = LoadCompanion(basePath, MaterialTextureChannel.Emissive, generateMipmaps, filter, cropAtlasTile),
            Normal = LoadCompanion(basePath, MaterialTextureChannel.Normal, generateMipmaps, filter, cropAtlasTile),
            Specular = LoadCompanion(basePath, MaterialTextureChannel.Specular, generateMipmaps, filter, cropAtlasTile),
        };
        _sets[key] = set;
        return set;
    }

    private Texture2D LoadCompanion(string basePath, MaterialTextureChannel channel, bool generateMipmaps, TextureFilter filter, bool cropAtlasTile)
    {
        return LoadTexture(MaterialChannelPaths.CompanionPath(basePath, channel), generateMipmaps, filter, cropAtlasTile);
    }

    internal Texture2D LoadTexture(string? companion, bool generateMipmaps, TextureFilter filter, bool cropAtlasTile)
    {
        if (string.IsNullOrWhiteSpace(companion))
            return default;

        string cacheKey = $"{companion}|crop={cropAtlasTile}";
        if (_companions.TryGetValue(cacheKey, out var cached))
            return cached;

        var atlasRef = TextureAtlasRef.Parse(companion);
        if (!cropAtlasTile)
            atlasRef = atlasRef with { IsAtlasTile = false };
        if (string.IsNullOrWhiteSpace(atlasRef.FilePath) || !LunarRay.Assets.AssetLoader.Exists(atlasRef.FilePath))
            return default;

        var bytes = LunarRay.Assets.AssetLoader.ReadAllBytes(atlasRef.FilePath);
        if (bytes.Length == 0)
            return default;

        var image = Raylib.LoadImageFromMemory(Path.GetExtension(atlasRef.FilePath), bytes);
        if (image.Width <= 0 || image.Height <= 0)
            return default;

        try
        {
            if (atlasRef.IsAtlasTile)
            {
                float tileW = (float)image.Width / atlasRef.Cols;
                float tileH = (float)image.Height / atlasRef.Rows;
                var tile = Raylib.ImageFromImage(image, new Rectangle(atlasRef.Col * tileW, atlasRef.Row * tileH, tileW, tileH));
                Raylib.UnloadImage(image);
                image = tile;
            }

            var texture = Raylib.LoadTextureFromImage(image);
            if (texture.Id > 0)
            {
                Raylib.SetTextureWrap(texture, TextureWrap.Repeat);
                Raylib.SetTextureFilter(texture, filter);
                if (generateMipmaps)
                    Raylib.GenTextureMipmaps(ref texture);
            }
            _companions[cacheKey] = texture;
            return texture;
        }
        finally
        {
            Raylib.UnloadImage(image);
        }
    }

    public void Clear()
    {
        if (Raylib.IsWindowReady())
        {
            foreach (var tex in _companions.Values)
                if (tex.Id > 0) Raylib.UnloadTexture(tex);
        }
        _companions.Clear();
        _sets.Clear();
    }

    public void Dispose() => Clear();
}
