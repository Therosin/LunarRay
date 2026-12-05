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

using LunarRay.Assets;
using LunarRay.Core.World.Content;
using Raylib_cs;

namespace LunarRay.Core.World;

/// <summary>
/// Dynamically composites orthogonal voxel face layers (Base + Resource + Cover + Effect)
/// onto cached GPU textures without combinatorial YAML material definitions.
/// </summary>
public sealed class LayeredTextureCompositor : IDisposable
{
    public const string LayeredKeyPrefix = "layer:";

    private readonly Dictionary<string, Image> _sourceImageCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Texture2D> _compositedTextureCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Texture2D> _foliageTextureCache = new(StringComparer.OrdinalIgnoreCase);

    public static string ComposeKey(
        string baseBlockId,
        string? resourceId,
        string? coverId,
        string? effectId,
        OctreeFace face)
    {
        string faceTag = face switch
        {
            OctreeFace.Top => "top",
            OctreeFace.Bottom => "bottom",
            _ => "sides",
        };
        return string.Concat(
            LayeredKeyPrefix,
            "b=", baseBlockId.Trim(),
            ";r=", resourceId?.Trim() ?? string.Empty,
            ";c=", coverId?.Trim() ?? string.Empty,
            ";e=", effectId?.Trim() ?? string.Empty,
            ";f=", faceTag);
    }

    public static bool TryParseKey(
        string key,
        out string baseBlockId,
        out string resourceId,
        out string coverId,
        out string effectId,
        out OctreeFace face)
    {
        baseBlockId = string.Empty;
        resourceId = string.Empty;
        coverId = string.Empty;
        effectId = string.Empty;
        face = OctreeFace.Front;

        if (string.IsNullOrWhiteSpace(key) || !key.StartsWith(LayeredKeyPrefix, StringComparison.Ordinal))
            return false;

        var body = key.AsSpan(LayeredKeyPrefix.Length);
        var parts = body.ToString().Split(';');
        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var k = part[..eq];
            var v = part[(eq + 1)..];
            switch (k)
            {
                case "b": baseBlockId = v; break;
                case "r": resourceId = v; break;
                case "c": coverId = v; break;
                case "e": effectId = v; break;
                case "f":
                    face = v switch
                    {
                        "top" => OctreeFace.Top,
                        "bottom" => OctreeFace.Bottom,
                        _ => OctreeFace.Front,
                    };
                    break;
            }
        }

        return !string.IsNullOrWhiteSpace(baseBlockId);
    }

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
            if (string.IsNullOrWhiteSpace(basePath) || !TryGetSourceImage(basePath, out var baseImg))
                return false;

            canvas = Raylib.ImageCopy(baseImg);
            Raylib.ImageFormat(ref canvas, PixelFormat.UncompressedR8G8B8A8);
            if (canvas.Width != targetSize || canvas.Height != targetSize)
                Raylib.ImageResizeNN(ref canvas, targetSize, targetSize);

            if (!string.IsNullOrWhiteSpace(resourceId)
                && registry.TryGetResource(resourceId, out var resDef)
                && resDef.Overlay is not null)
            {
                string? resPath = resDef.ResolveOverlayTexture(face);
                if (!string.IsNullOrWhiteSpace(resPath) && TryGetSourceImage(resPath, out var resImg))
                    CompositeOverlay(ref canvas, resImg, resDef.Overlay, targetSize, targetSize);
            }

            if (!string.IsNullOrWhiteSpace(coverId)
                && registry.TryGetCover(coverId, out var covDef)
                && covDef.Overlay is not null)
            {
                string? covPath = covDef.ResolveOverlayTexture(face);
                if (!string.IsNullOrWhiteSpace(covPath) && TryGetSourceImage(covPath, out var covImg))
                    CompositeOverlay(ref canvas, covImg, covDef.Overlay, targetSize, targetSize);
            }

            if (!string.IsNullOrWhiteSpace(effectId) && registry.TryGetEffect(effectId, out var fxDef))
            {
                if (fxDef.DarkenFactor > 0f && fxDef.DarkenFactor < 0.99f)
                {
                    byte d = (byte)Math.Clamp((int)MathF.Round(fxDef.DarkenFactor * 255f), 40, 255);
                    Raylib.ImageColorTint(ref canvas, new Color(d, d, d, (byte)255));
                }

                if (fxDef.Overlay is not null)
                {
                    string? fxPath = fxDef.ResolveOverlayTexture(face);
                    if (!string.IsNullOrWhiteSpace(fxPath) && TryGetSourceImage(fxPath, out var fxImg))
                        CompositeOverlay(ref canvas, fxImg, fxDef.Overlay, targetSize, targetSize);
                }
            }

            return true;
        }

        return false;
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

        if (!TryParseKey(layeredKey, out var blockId, out var resourceId, out var coverId, out var effectId, out var face))
            return false;

        if (!registry.TryGetBlock(blockId, out var blockDef))
            return false;

        string? basePath = blockDef.ResolveBaseTexture(face);
        if (string.IsNullOrWhiteSpace(basePath) || !TryGetSourceImage(basePath, out var baseImg))
            return false;

        // Copy base image so cached source stays immutable
        var canvas = Raylib.ImageCopy(baseImg);
        Raylib.ImageFormat(ref canvas, PixelFormat.UncompressedR8G8B8A8);
        int width = canvas.Width;
        int height = canvas.Height;

        // Layer 2: Resource overlay (e.g. copper/iron/coal ore inside stone; skipped if resource has no visual overlay)
        if (!string.IsNullOrWhiteSpace(resourceId)
            && registry.TryGetResource(resourceId, out var resDef)
            && resDef.Overlay is not null)
        {
            string? resPath = resDef.ResolveOverlayTexture(face);
            if (!string.IsNullOrWhiteSpace(resPath) && TryGetSourceImage(resPath, out var resImg))
            {
                CompositeOverlay(ref canvas, resImg, resDef.Overlay, width, height);
            }
        }

        // Layer 3: Cover overlay (e.g. grass top + grass_side rim, or snow top + snow_side rim)
        if (!string.IsNullOrWhiteSpace(coverId)
            && registry.TryGetCover(coverId, out var covDef)
            && covDef.Overlay is not null)
        {
            string? covPath = covDef.ResolveOverlayTexture(face);
            if (!string.IsNullOrWhiteSpace(covPath) && TryGetSourceImage(covPath, out var covImg))
            {
                CompositeOverlay(ref canvas, covImg, covDef.Overlay, width, height);
            }
        }

        // Layer 4: Effect overlay or darkening tint (e.g. wet darkening, crack spritesheet frame)
        if (!string.IsNullOrWhiteSpace(effectId) && registry.TryGetEffect(effectId, out var fxDef))
        {
            if (fxDef.DarkenFactor > 0f && fxDef.DarkenFactor < 0.99f)
            {
                byte d = (byte)Math.Clamp((int)MathF.Round(fxDef.DarkenFactor * 255f), 40, 255);
                Raylib.ImageColorTint(ref canvas, new Color(d, d, d, (byte)255));
            }

            if (fxDef.Overlay is not null)
            {
                string? fxPath = fxDef.ResolveOverlayTexture(face);
                if (!string.IsNullOrWhiteSpace(fxPath) && TryGetSourceImage(fxPath, out var fxImg))
                {
                    CompositeOverlay(ref canvas, fxImg, fxDef.Overlay, width, height);
                }
            }
        }

        texture = Raylib.LoadTextureFromImage(canvas);
        Raylib.UnloadImage(canvas);

        if (texture.Id == 0)
            return false;

        if (generateMipmaps)
            Raylib.GenTextureMipmaps(ref texture);

        var filter = (!generateMipmaps && filterMode == TextureFilter.Trilinear)
            ? TextureFilter.Bilinear
            : filterMode;
        Raylib.SetTextureFilter(texture, filter);
        Raylib.SetTextureWrap(texture, TextureWrap.Repeat);

        _compositedTextureCache[layeredKey] = texture;
        return true;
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

    private bool TryGetSourceImage(string assetPath, out Image image)
    {
        if (_sourceImageCache.TryGetValue(assetPath, out image))
            return true;

        image = default;
        if (!AssetLoader.Exists(assetPath))
            return false;

        var bytes = AssetLoader.ReadAllBytes(assetPath);
        if (bytes.Length == 0)
            return false;

        var ext = Path.GetExtension(assetPath);
        image = Raylib.LoadImageFromMemory(ext, bytes);
        if (image.Width <= 0 || image.Height <= 0)
            return false;

        // Normalize indexed/24-bit PNGs to 32-bit RGBA so ImageDraw alpha-blending works reliably
        Raylib.ImageFormat(ref image, PixelFormat.UncompressedR8G8B8A8);
        _sourceImageCache[assetPath] = image;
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
            Raylib.UnloadImage(img);
        }
        _sourceImageCache.Clear();
    }
}
