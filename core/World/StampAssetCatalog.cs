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
using Raylib_cs;

namespace LunarRay.Core.World;

public enum StampBlendOperation
{
    Add = 0,
    Subtract = 1,
    Max = 2,
    Min = 3,
    Blend = 4,
    Replace = 5,
}

public enum StampRotationMode
{
    Random = 0,
    Cardinal = 1,
    None = 2,
}

public sealed class StampAssetDefinition
{
    public string Name { get; init; } = "Stamp";
    public string Description { get; init; } = string.Empty;
    public string Category { get; init; } = "Temperate";
    public StampConfig Stamp { get; init; } = new();
}

public sealed class StampConfig
{
    public string Source { get; init; } = string.Empty;
    public string? Mask { get; init; }
    public string Operation { get; init; } = "add"; // add | subtract | max | min | blend | replace
    public float Strength { get; init; } = 1.0f;
    public float Amplitude { get; init; } = 24.0f;
    public float WorldSize { get; init; } = 96.0f;
    public float CellSpacing { get; init; } = 180.0f;
    public float SpawnChance { get; init; } = 0.55f;
    public float EdgeFade { get; init; } = 0.22f;
    public float WarpStrength { get; init; } = 0.12f;
    public string Rotation { get; init; } = "random"; // random | cardinal | none
    public bool Mirror { get; init; } = true;
    public float Weight { get; init; } = 1.0f;
    public float[]? HorizontalScale { get; init; }
    public float[]? VerticalScale { get; init; }
}

/// <summary>
/// Boot-loaded compact 16-bit normalized heightfield stamp primitive (Gaea-style terrain ingredient).
/// Immutable and thread-safe for concurrent sampling across chunk worker threads.
/// </summary>
public sealed class ParsedStampAsset
{
    public string Name { get; init; } = "Stamp";
    public string Description { get; init; } = string.Empty;
    public string Category { get; init; } = "Temperate";
    public int Width { get; init; }
    public int Height { get; init; }
    public ushort[] Heights { get; init; } = Array.Empty<ushort>();
    public ushort[]? Mask { get; init; }
    public StampBlendOperation Operation { get; init; } = StampBlendOperation.Add;
    public StampRotationMode RotationMode { get; init; } = StampRotationMode.Random;
    public bool AllowMirror { get; init; } = true;
    public float Strength { get; init; } = 1.0f;
    public float Amplitude { get; init; } = 24.0f;
    public float WorldSize { get; init; } = 96.0f;
    public float CellSpacing { get; init; } = 180.0f;
    public float SpawnChance { get; init; } = 0.55f;
    public float EdgeFade { get; init; } = 0.22f;
    public float WarpStrength { get; init; } = 0.12f;
    public float Weight { get; init; } = 1.0f;
    public float MinHorizontalScale { get; init; } = 0.85f;
    public float MaxHorizontalScale { get; init; } = 1.25f;
    public float MinVerticalScale { get; init; } = 0.85f;
    public float MaxVerticalScale { get; init; } = 1.20f;

    /// <summary>
    /// Bilinearly samples the normalized 16-bit heightfield and optional mask at UV in [0, 1].
    /// </summary>
    public void SampleBilinear(float u, float v, out float height01, out float mask01)
    {
        if (Width <= 0 || Height <= 0 || Heights.Length == 0 || u < 0f || u > 1f || v < 0f || v > 1f)
        {
            height01 = 0f;
            mask01 = 0f;
            return;
        }

        float fx = u * (Width - 1);
        float fy = v * (Height - 1);
        int x0 = Math.Clamp((int)MathF.Floor(fx), 0, Width - 1);
        int y0 = Math.Clamp((int)MathF.Floor(fy), 0, Height - 1);
        int x1 = Math.Min(x0 + 1, Width - 1);
        int y1 = Math.Min(y0 + 1, Height - 1);
        float tx = fx - x0;
        float ty = fy - y0;

        int i00 = (y0 * Width) + x0;
        int i10 = (y0 * Width) + x1;
        int i01 = (y1 * Width) + x0;
        int i11 = (y1 * Width) + x1;

        const float invMax = 1f / 65535f;
        float h0 = Heights[i00] + ((Heights[i10] - Heights[i00]) * tx);
        float h1 = Heights[i01] + ((Heights[i11] - Heights[i01]) * tx);
        height01 = (h0 + ((h1 - h0) * ty)) * invMax;

        if (Mask is not null && Mask.Length == Heights.Length)
        {
            float m0 = Mask[i00] + ((Mask[i10] - Mask[i00]) * tx);
            float m1 = Mask[i01] + ((Mask[i11] - Mask[i01]) * tx);
            mask01 = (m0 + ((m1 - m0) * ty)) * invMax;
        }
        else
        {
            // Automatic smooth border feathering when no explicit mask PNG is provided
            float borderDist = MathF.Min(MathF.Min(u, 1f - u), MathF.Min(v, 1f - v));
            float fade = Math.Clamp(EdgeFade, 0.02f, 0.49f);
            float t = Math.Clamp(borderDist / fade, 0f, 1f);
            mask01 = t * t * (3f - (2f * t));
        }
    }
}

public sealed class StampCatalog
{
    public static StampCatalog Empty { get; } = new();

    public IReadOnlyList<ParsedStampAsset> Stamps { get; init; } = [];
    public IReadOnlyDictionary<string, IReadOnlyList<ParsedStampAsset>> ByCategory { get; init; }
        = new Dictionary<string, IReadOnlyList<ParsedStampAsset>>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, ParsedStampAsset> ByName { get; init; }
        = new Dictionary<string, ParsedStampAsset>(StringComparer.OrdinalIgnoreCase);
}

public static class StampAssetCatalog
{
    private static readonly Logger _logger = new("StampAssetCatalog");

    public static StampCatalog LoadFromAssetsVfs()
    {
        var files = AssetLoader.List("World/Stamps")
            .Where(static f => f.EndsWith(".yml", StringComparison.OrdinalIgnoreCase)
                             || f.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(static f => f, StringComparer.Ordinal)
            .ToArray();

        if (files.Length == 0)
            return StampCatalog.Empty;

        var parsed = new List<ParsedStampAsset>(files.Length);
        for (int i = 0; i < files.Length; i++)
        {
            try
            {
                var def = AssetLoader.LoadYaml<StampAssetDefinition>(files[i]);
                if (def is null || string.IsNullOrWhiteSpace(def.Stamp?.Source))
                    continue;

                if (!TryLoadGrayscaleHeightfield(def.Stamp.Source, out int width, out int height, out var heights, out var sourceAlphaMask))
                {
                    _logger.LogWarning($"Stamp '{files[i]}' failed to load source heightmap '{def.Stamp.Source}'.");
                    continue;
                }

                ushort[]? mask = sourceAlphaMask;
                if (!string.IsNullOrWhiteSpace(def.Stamp.Mask))
                {
                    if (TryLoadGrayscaleHeightfield(def.Stamp.Mask, out int mw, out int mh, out var explicitMask, out _))
                    {
                        if (mw == width && mh == height)
                            mask = explicitMask;
                        else
                            mask = ResampleUShortGrid(explicitMask, mw, mh, width, height);
                    }
                    else
                    {
                        _logger.LogWarning($"Stamp '{files[i]}' mask '{def.Stamp.Mask}' could not be loaded; using automatic edge fade.");
                    }
                }

                var (hMin, hMax) = ParseScaleRange(def.Stamp.HorizontalScale, 0.85f, 1.25f);
                var (vMin, vMax) = ParseScaleRange(def.Stamp.VerticalScale, 0.85f, 1.20f);

                parsed.Add(new ParsedStampAsset
                {
                    Name = string.IsNullOrWhiteSpace(def.Name) ? Path.GetFileNameWithoutExtension(files[i]) : def.Name.Trim(),
                    Description = def.Description ?? string.Empty,
                    Category = string.IsNullOrWhiteSpace(def.Category) ? "Temperate" : def.Category.Trim(),
                    Width = width,
                    Height = height,
                    Heights = heights,
                    Mask = mask,
                    Operation = ParseOperation(def.Stamp.Operation),
                    RotationMode = ParseRotationMode(def.Stamp.Rotation),
                    AllowMirror = def.Stamp.Mirror,
                    Strength = Math.Clamp(def.Stamp.Strength, 0f, 3f),
                    Amplitude = Math.Clamp(def.Stamp.Amplitude, 1f, 200f),
                    WorldSize = Math.Clamp(def.Stamp.WorldSize, 16f, 512f),
                    CellSpacing = Math.Clamp(def.Stamp.CellSpacing, 32f, 1024f),
                    SpawnChance = Math.Clamp(def.Stamp.SpawnChance, 0.01f, 1f),
                    EdgeFade = Math.Clamp(def.Stamp.EdgeFade, 0.02f, 0.49f),
                    WarpStrength = Math.Clamp(def.Stamp.WarpStrength, 0f, 0.5f),
                    Weight = def.Stamp.Weight > 0f ? def.Stamp.Weight : 1f,
                    MinHorizontalScale = hMin,
                    MaxHorizontalScale = hMax,
                    MinVerticalScale = vMin,
                    MaxVerticalScale = vMax,
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Failed to parse stamp '{files[i]}': {ex.Message}");
            }
        }

        return BuildCatalog(parsed);
    }

    public static StampCatalog BuildCatalog(IReadOnlyList<ParsedStampAsset> stamps)
    {
        if (stamps is null || stamps.Count == 0)
            return StampCatalog.Empty;

        var byName = new Dictionary<string, ParsedStampAsset>(StringComparer.OrdinalIgnoreCase);
        var byCategoryMutable = new Dictionary<string, List<ParsedStampAsset>>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < stamps.Count; i++)
        {
            var s = stamps[i];
            byName[s.Name] = s;
            if (!byCategoryMutable.TryGetValue(s.Category, out var list))
            {
                list = new List<ParsedStampAsset>();
                byCategoryMutable[s.Category] = list;
            }
            list.Add(s);
        }

        var byCategory = new Dictionary<string, IReadOnlyList<ParsedStampAsset>>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in byCategoryMutable)
            byCategory[kv.Key] = kv.Value;

        return new StampCatalog
        {
            Stamps = stamps,
            ByName = byName,
            ByCategory = byCategory,
        };
    }

    public static unsafe bool TryLoadGrayscaleHeightfield(
        string vfsPath,
        out int width,
        out int height,
        out ushort[] heights,
        out ushort[]? alphaMask)
    {
        width = 0;
        height = 0;
        heights = Array.Empty<ushort>();
        alphaMask = null;

        if (string.IsNullOrWhiteSpace(vfsPath) || !AssetLoader.Exists(vfsPath))
            return false;

        byte[] rawBytes = AssetLoader.ReadAllBytes(vfsPath);
        if (rawBytes.Length == 0)
            return false;

        string ext = Path.GetExtension(vfsPath);
        if (string.IsNullOrWhiteSpace(ext))
            ext = ".png";

        Image img = Raylib.LoadImageFromMemory(ext, rawBytes);
        if (img.Width <= 0 || img.Height <= 0)
            return false;

        try
        {
            width = img.Width;
            height = img.Height;
            int total = width * height;
            heights = new ushort[total];

            Color* pixels = Raylib.LoadImageColors(img);
            try
            {
                bool hasVaryingAlpha = false;
                for (int i = 0; i < total; i++)
                {
                    var c = pixels[i];
                    // Luminance in 0..255 scaled cleanly to 16-bit 0..65535
                    float lum = ((0.299f * c.R) + (0.587f * c.G) + (0.114f * c.B)) / 255f;
                    heights[i] = (ushort)Math.Clamp((int)MathF.Round(lum * 65535f), 0, 65535);
                    if (c.A < 252)
                        hasVaryingAlpha = true;
                }

                if (hasVaryingAlpha)
                {
                    alphaMask = new ushort[total];
                    for (int i = 0; i < total; i++)
                        alphaMask[i] = (ushort)(pixels[i].A * 257);
                }
            }
            finally
            {
                Raylib.UnloadImageColors(pixels);
            }

            return true;
        }
        finally
        {
            Raylib.UnloadImage(img);
        }
    }

    private static ushort[] ResampleUShortGrid(ushort[] src, int sw, int sh, int dw, int dh)
    {
        var dst = new ushort[dw * dh];
        for (int y = 0; y < dh; y++)
        {
            float v = dh > 1 ? (float)y / (dh - 1) : 0f;
            float sy = v * (sh - 1);
            int y0 = Math.Clamp((int)MathF.Floor(sy), 0, sh - 1);
            int y1 = Math.Min(y0 + 1, sh - 1);
            float ty = sy - y0;

            for (int x = 0; x < dw; x++)
            {
                float u = dw > 1 ? (float)x / (dw - 1) : 0f;
                float sx = u * (sw - 1);
                int x0 = Math.Clamp((int)MathF.Floor(sx), 0, sw - 1);
                int x1 = Math.Min(x0 + 1, sw - 1);
                float tx = sx - x0;

                float a = src[(y0 * sw) + x0] + ((src[(y0 * sw) + x1] - src[(y0 * sw) + x0]) * tx);
                float b = src[(y1 * sw) + x0] + ((src[(y1 * sw) + x1] - src[(y1 * sw) + x0]) * tx);
                dst[(y * dw) + x] = (ushort)Math.Clamp((int)MathF.Round(a + ((b - a) * ty)), 0, 65535);
            }
        }
        return dst;
    }

    private static (float Min, float Max) ParseScaleRange(float[]? range, float defaultMin, float defaultMax)
    {
        if (range is null || range.Length == 0)
            return (defaultMin, defaultMax);
        if (range.Length == 1)
        {
            float s = Math.Clamp(range[0], 0.2f, 4f);
            return (s, s);
        }
        float a = Math.Clamp(range[0], 0.2f, 4f);
        float b = Math.Clamp(range[1], 0.2f, 4f);
        return a <= b ? (a, b) : (b, a);
    }

    private static StampBlendOperation ParseOperation(string? raw)
    {
        return (raw ?? "add").Trim().ToLowerInvariant() switch
        {
            "subtract" or "sub" or "carve" => StampBlendOperation.Subtract,
            "max" or "raise" => StampBlendOperation.Max,
            "min" or "lower" => StampBlendOperation.Min,
            "blend" or "lerp" => StampBlendOperation.Blend,
            "replace" or "set" => StampBlendOperation.Replace,
            _ => StampBlendOperation.Add,
        };
    }

    private static StampRotationMode ParseRotationMode(string? raw)
    {
        return (raw ?? "random").Trim().ToLowerInvariant() switch
        {
            "none" or "fixed" => StampRotationMode.None,
            "cardinal" or "90" => StampRotationMode.Cardinal,
            _ => StampRotationMode.Random,
        };
    }
}
