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

using LunarRay.Core.World;
using LunarRay.Assets;
using LunarRay.Core.World.Content;
using Raylib_cs;
using LunarRay.Core.Materials;

namespace LunarRay.Core.Renderer;

/// <summary>
/// Dynamically composites orthogonal voxel face layers (Base + Resource + Cover + Effect)
/// onto cached GPU textures without combinatorial YAML material definitions.
/// </summary>
public sealed class LayeredTextureCompositor : IDisposable
{
    public const string LayeredKeyPrefix = LayeredMaterialKey.Prefix;

    // Source images are borrowed until the next lookup. Keep only a working set of
    // decoded sheets and crops, independent of the lifetime of composed GPU tiles.
    internal const long SourceBudget = 24L * 1024 * 1024;
    internal long SourceBytes { get; private set; }
    private readonly LinkedList<string> _recent = new();
    private readonly Dictionary<string, (Image Image, LinkedListNode<string> Node)> _sourceImageCache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Texture2D> _compositedTextureCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Texture2D> _foliageTextureCache = new(StringComparer.OrdinalIgnoreCase);

    public static string ComposeKey(
        string baseBlockId,
        string? resourceId,
        string? coverId,
        string? effectId,
        OctreeFace face)
        => LayeredMaterialKey.Compose(baseBlockId, resourceId, coverId, effectId, face);

    public static bool TryParseKey(
        string key,
        out string baseBlockId,
        out string resourceId,
        out string coverId,
        out string effectId,
        out OctreeFace face)
        => LayeredMaterialKey.TryParse(key, out baseBlockId, out resourceId, out coverId, out effectId, out face);

    /// <summary>
    /// Composites a material key (either orthogonal 'layer:...' or legacy material manifest)
    /// into a CPU RGBA8 buffer of size targetSize x targetSize for TerrainTextureAtlas packing.
    /// Works identically in both GPU and headless modes.
    /// </summary>
    public unsafe bool TryComposeTileRgba32(
        string materialKey,
        WorldContentRegistry? registry,
        int targetSize,
        out byte[] rgbaBytes)
    {
        rgbaBytes = Array.Empty<byte>();
        if (targetSize <= 0 || string.IsNullOrWhiteSpace(materialKey))
            return false;

        if (!TryComposeTileImage(materialKey, registry, targetSize, out var canvas))
            return false;

        try
        {
            int total = targetSize * targetSize;
            rgbaBytes = new byte[total * 4];
            Color* colors = Raylib.LoadImageColors(canvas);
            try
            {
                for (int i = 0; i < total; i++)
                {
                    var c = colors[i];
                    int o = i * 4;
                    rgbaBytes[o] = c.R;
                    rgbaBytes[o + 1] = c.G;
                    rgbaBytes[o + 2] = c.B;
                    rgbaBytes[o + 3] = c.A;
                }
            }
            finally
            {
                Raylib.UnloadImageColors(colors);
            }
            return true;
        }
        finally
        {
            Raylib.UnloadImage(canvas);
        }
    }

    public bool TryComposeTileChannelRgba32(
        string materialKey,
        WorldContentRegistry? registry,
        MaterialTextureChannel channel,
        int targetSize,
        out byte[] rgbaBytes)
    {
        rgbaBytes = Array.Empty<byte>();
        if (targetSize <= 0 || string.IsNullOrWhiteSpace(materialKey) || channel == MaterialTextureChannel.Albedo)
            return false;
        if (registry is null
            || !TryParseKey(materialKey, out var blockId, out var resourceId, out var coverId, out var effectId, out var face)
            || !registry.TryGetBlock(blockId, out var blockDef))
            return false;

        var neutral = channel switch
        {
            MaterialTextureChannel.Normal => new Color((byte)128, (byte)128, (byte)255, (byte)255),
            MaterialTextureChannel.Specular => new Color((byte)255, (byte)255, (byte)255, (byte)255),
            _ => new Color((byte)0, (byte)0, (byte)0, (byte)0),
        };
        Image canvas = Raylib.GenImageColor(targetSize, targetSize, neutral);
        Raylib.ImageFormat(ref canvas, PixelFormat.UncompressedR8G8B8A8);
        bool hasAny = false;

        try
        {
            string? basePath = blockDef.ResolveBaseTexture(face);
            if (!string.IsNullOrWhiteSpace(basePath) && TryGetSourceImageChannel(basePath, channel, out var baseImg))
            {
                Raylib.UnloadImage(canvas);
                canvas = Raylib.ImageCopy(baseImg);
                Raylib.ImageFormat(ref canvas, PixelFormat.UncompressedR8G8B8A8);
                if (canvas.Width != targetSize || canvas.Height != targetSize)
                    Raylib.ImageResizeNN(ref canvas, targetSize, targetSize);
                hasAny = true;
            }

            if (!string.IsNullOrWhiteSpace(resourceId)
                && registry.TryGetResource(resourceId, out var resDef) && resDef.Overlay is not null)
            {
                string? path = resDef.ResolveOverlayTexture(face);
                if (!string.IsNullOrWhiteSpace(path) && TryGetSourceImageChannel(path, channel, out var img))
                {
                    CompositeOverlay(ref canvas, img, resDef.Overlay, targetSize, targetSize);
                    hasAny = true;
                }
            }

            if (!string.IsNullOrWhiteSpace(coverId)
                && registry.TryGetCover(coverId, out var covDef) && covDef.Overlay is not null)
            {
                string? path = covDef.ResolveOverlayTexture(face);
                if (!string.IsNullOrWhiteSpace(path) && TryGetSourceImageChannel(path, channel, out var img))
                {
                    CompositeOverlay(ref canvas, img, covDef.Overlay, targetSize, targetSize);
                    hasAny = true;
                }
            }

            if (!string.IsNullOrWhiteSpace(effectId) && registry.TryGetEffect(effectId, out var fxDef) && fxDef.Overlay is not null)
            {
                string? path = fxDef.ResolveOverlayTexture(face);
                if (!string.IsNullOrWhiteSpace(path) && TryGetSourceImageChannel(path, channel, out var img))
                {
                    CompositeOverlay(ref canvas, img, fxDef.Overlay, targetSize, targetSize);
                    hasAny = true;
                }
            }

            if (!hasAny)
                return false;

            rgbaBytes = ImageToRgba(canvas);
            return true;
        }
        finally
        {
            Raylib.UnloadImage(canvas);
        }
    }

    private bool TryGetSourceImageChannel(string assetPath, MaterialTextureChannel channel, out Image image)
    {
        image = default;
        string? companion = MaterialChannelPaths.CompanionPath(assetPath, channel);
        return companion is not null && TryGetSourceImage(companion, out image);
    }

    private unsafe static byte[] ImageToRgba(Image image)
    {
        int total = image.Width * image.Height;
        var rgba = new byte[total * 4];
        Color* colors = Raylib.LoadImageColors(image);
        try
        {
            for (int i = 0; i < total; i++)
            {
                int o = i * 4;
                rgba[o] = colors[i].R;
                rgba[o + 1] = colors[i].G;
                rgba[o + 2] = colors[i].B;
                rgba[o + 3] = colors[i].A;
            }
        }
        finally
        {
            Raylib.UnloadImageColors(colors);
        }
        return rgba;
    }

    private bool TryComposeTileImage(
        string materialKey,
        WorldContentRegistry? registry,
        int targetSize,
        out Image canvas)
    {
        canvas = default;
        if (registry is not null
            && TryParseKey(materialKey, out var blockId, out var resourceId, out var coverId, out var effectId, out var face)
            && registry.TryGetBlock(blockId, out var blockDef))
        {
            string? basePath = blockDef.ResolveBaseTexture(face);
            Image baseImg = default;
            bool hasBase = !string.IsNullOrWhiteSpace(basePath) && TryGetSourceImage(basePath, out baseImg);
            bool drewAnyLayer = hasBase;

            if (hasBase)
            {
                canvas = Raylib.ImageCopy(baseImg);
                Raylib.ImageFormat(ref canvas, PixelFormat.UncompressedR8G8B8A8);
                if (canvas.Width != targetSize || canvas.Height != targetSize)
                    Raylib.ImageResizeNN(ref canvas, targetSize, targetSize);
            }
            else
            {
                // Support transparent/blank-base blocks driven purely by resource, cover, or effect overlays
                // (e.g. cutout foliage canopies, metal grates, lattice fences, frosted glass).
                canvas = Raylib.GenImageColor(targetSize, targetSize, new Color((byte)0, (byte)0, (byte)0, (byte)0));
                Raylib.ImageFormat(ref canvas, PixelFormat.UncompressedR8G8B8A8);
            }

            if (!string.IsNullOrWhiteSpace(resourceId)
                && registry.TryGetResource(resourceId, out var resDef)
                && resDef.Overlay is not null)
            {
                string? resPath = resDef.ResolveOverlayTexture(face);
                if (!string.IsNullOrWhiteSpace(resPath) && TryGetSourceImage(resPath, out var resImg))
                {
                    CompositeOverlay(ref canvas, resImg, resDef.Overlay, targetSize, targetSize);
                    drewAnyLayer = true;
                }
            }

            if (!string.IsNullOrWhiteSpace(coverId)
                && registry.TryGetCover(coverId, out var covDef)
                && covDef.Overlay is not null)
            {
                string? covPath = covDef.ResolveOverlayTexture(face);
                if (!string.IsNullOrWhiteSpace(covPath) && TryGetSourceImage(covPath, out var covImg))
                {
                    CompositeOverlay(ref canvas, covImg, covDef.Overlay, targetSize, targetSize);
                    drewAnyLayer = true;
                }
            }

            if (!string.IsNullOrWhiteSpace(effectId) && registry.TryGetEffect(effectId, out var fxDef))
            {
                if (hasBase && fxDef.DarkenFactor > 0f && fxDef.DarkenFactor < 0.99f)
                {
                    byte d = (byte)Math.Clamp((int)MathF.Round(fxDef.DarkenFactor * 255f), 40, 255);
                    Raylib.ImageColorTint(ref canvas, new Color(d, d, d, (byte)255));
                }

                if (fxDef.Overlay is not null)
                {
                    string? fxPath = fxDef.ResolveOverlayTexture(face);
                    if (!string.IsNullOrWhiteSpace(fxPath) && TryGetSourceImage(fxPath, out var fxImg))
                    {
                        CompositeOverlay(ref canvas, fxImg, fxDef.Overlay, targetSize, targetSize);
                        drewAnyLayer = true;
                    }
                }
            }

            if (!drewAnyLayer)
            {
                Raylib.UnloadImage(canvas);
                canvas = default;
                return false;
            }

            return true;
        }

        return false;
    }

    internal unsafe CompositeTexture ComposeChannelTexture(string key, WorldContentRegistry registry,
        MaterialTextureChannel channel, bool generateMipmaps, TextureFilter filterMode)
    {
        int size = TerrainTextureAtlas.TileSize;
        string cacheKey = $"{channel}:{key}";
        if (!_compositedTextureCache.TryGetValue(cacheKey, out var texture))
        {
            if (!TryComposeTileChannelRgba32(key, registry, channel, size, out var pixels))
                return default;
            fixed (byte* data = pixels)
            {
                texture = Raylib.LoadTextureFromImage(new Image
                {
                    Data = data, Width = size, Height = size, Mipmaps = 1,
                    Format = PixelFormat.UncompressedR8G8B8A8,
                });
            }
            if (texture.Id == 0)
                return default;
            ConfigureTile(ref texture, generateMipmaps, filterMode);
            _compositedTextureCache.Add(cacheKey, texture);
        }
        return CompositeTexture.Standalone(texture);
    }

    public bool TryGetOrComposeTexture(
        string layeredKey,
        WorldContentRegistry registry,
        bool generateMipmaps,
        TextureFilter filterMode,
        out Texture2D texture)
    {
        if (_compositedTextureCache.TryGetValue(layeredKey, out texture))
            return true;

        texture = default;
        if (!Raylib.IsWindowReady())
            return false;

        if (!TryComposeTileImage(layeredKey, registry, TerrainTextureAtlas.TileSize, out var canvas))
            return false;

        texture = Raylib.LoadTextureFromImage(canvas);
        Raylib.UnloadImage(canvas);

        if (texture.Id == 0)
            return false;

        ConfigureTile(ref texture, generateMipmaps, filterMode);
        _compositedTextureCache[layeredKey] = texture;
        return true;
    }

    private static void ConfigureTile(ref Texture2D texture, bool generateMipmaps, TextureFilter filterMode)
    {
        if (generateMipmaps)
            Raylib.GenTextureMipmaps(ref texture);

        var filter = (!generateMipmaps && filterMode == TextureFilter.Trilinear)
            ? TextureFilter.Bilinear
            : filterMode;
        Raylib.SetTextureFilter(texture, filter);
        Raylib.SetTextureWrap(texture, TextureWrap.Repeat);
    }

    public bool TryGetFoliageTexture(string assetPath, bool generateMipmaps, TextureFilter filterMode, out Texture2D texture)
    {
        if (_foliageTextureCache.TryGetValue(assetPath, out texture))
            return true;

        texture = default;
        if (!Raylib.IsWindowReady() || !TryGetSourceImage(assetPath, out var img))
            return false;

        texture = Raylib.LoadTextureFromImage(img);
        if (texture.Id == 0)
            return false;

        if (generateMipmaps)
            Raylib.GenTextureMipmaps(ref texture);

        var filter = (!generateMipmaps && filterMode == TextureFilter.Trilinear)
            ? TextureFilter.Bilinear
            : filterMode;
        Raylib.SetTextureFilter(texture, filter);
        // Clamp prevents billboard top/bottom pixels from wrapping across the quad edge
        Raylib.SetTextureWrap(texture, TextureWrap.Clamp);

        _foliageTextureCache[assetPath] = texture;
        return true;
    }

    internal bool TryGetSourceImageForTexture(string assetPath, out Image image)
        => TryGetSourceImage(assetPath, out image);

    private static void CompositeOverlay(
        ref Image canvas,
        Image overlay,
        FaceTextureSet overlaySet,
        int targetWidth,
        int targetHeight)
    {
        Rectangle src;
        if (overlaySet.SpriteFrame >= 0 && overlaySet.FrameHeight > 0 && overlay.Height >= overlaySet.FrameHeight)
        {
            int maxFrames = Math.Max(1, overlay.Height / overlaySet.FrameHeight);
            int frame = Math.Clamp(overlaySet.SpriteFrame, 0, maxFrames - 1);
            src = new Rectangle(0, frame * overlaySet.FrameHeight, overlay.Width, overlaySet.FrameHeight);
        }
        else
        {
            src = new Rectangle(0, 0, overlay.Width, overlay.Height);
        }

        var dst = new Rectangle(0, 0, targetWidth, targetHeight);
        Raylib.ImageDraw(ref canvas, overlay, src, dst, Color.White);
    }

    private void CacheSource(string path, Image image)
    {
        long bytes = (long)image.Width * image.Height * 4;
        // A single oversized image must remain alive while the caller uses it.
        while (SourceBytes + bytes > SourceBudget && _recent.First is { } oldest)
        {
            _recent.RemoveFirst();
            _sourceImageCache.Remove(oldest.Value, out var entry);
            SourceBytes -= (long)entry.Image.Width * entry.Image.Height * 4;
            Raylib.UnloadImage(entry.Image);
        }
        _sourceImageCache.Add(path, (image, _recent.AddLast(path)));
        SourceBytes += bytes;
    }

    private bool TryGetSourceImage(string assetPath, out Image image)
    {
        if (_sourceImageCache.TryGetValue(assetPath, out var hit))
        {
            _recent.Remove(hit.Node);
            _recent.AddLast(hit.Node);
            image = hit.Image;
            return true;
        }

        image = default;
        var atlasRef = TextureAtlasRef.Parse(assetPath);
        if (string.IsNullOrWhiteSpace(atlasRef.FilePath))
            return false;

        if (atlasRef.IsAtlasTile)
        {
            if (!TryGetSourceImage(atlasRef.FilePath, out var sheet))
                return false;

            float tileW = (float)sheet.Width / atlasRef.Cols;
            float tileH = (float)sheet.Height / atlasRef.Rows;
            if (tileW < 1f || tileH < 1f)
                return false;

            var cropRect = new Rectangle(
                atlasRef.Col * tileW,
                atlasRef.Row * tileH,
                tileW,
                tileH);
            image = Raylib.ImageFromImage(sheet, cropRect);
            if (image.Width <= 0 || image.Height <= 0)
                return false;

            CacheSource(assetPath, image);
            return true;
        }

        if (!AssetLoader.Exists(atlasRef.FilePath))
            return false;

        var bytes = AssetLoader.ReadAllBytes(atlasRef.FilePath);
        if (bytes.Length == 0)
            return false;

        var ext = Path.GetExtension(atlasRef.FilePath);
        image = Raylib.LoadImageFromMemory(ext, bytes);
        if (image.Width <= 0 || image.Height <= 0)
            return false;

        // Normalize indexed/24-bit PNGs to 32-bit RGBA so ImageDraw alpha-blending works reliably
        Raylib.ImageFormat(ref image, PixelFormat.UncompressedR8G8B8A8);
        CacheSource(assetPath, image);
        return true;
    }

    public void Dispose()
    {
        if (Raylib.IsWindowReady())
        {
            foreach (var tex in _compositedTextureCache.Values)
            {
                if (tex.Id > 0) Raylib.UnloadTexture(tex);
            }
            foreach (var tex in _foliageTextureCache.Values)
            {
                if (tex.Id > 0) Raylib.UnloadTexture(tex);
            }
        }
        _compositedTextureCache.Clear();
        _foliageTextureCache.Clear();

        foreach (var img in _sourceImageCache.Values)
        {
            Raylib.UnloadImage(img.Image);
        }
        _sourceImageCache.Clear();
        _recent.Clear();
        SourceBytes = 0;
    }
}
