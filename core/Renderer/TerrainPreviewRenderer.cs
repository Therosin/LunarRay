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
using System.Numerics;
using Raylib_cs;

namespace LunarRay.Core.Renderer;

public sealed record TerrainPreviewRequest(
    string Mode, // "world" | "biome" | "template" | "stamp"
    string TargetName,
    int Seed,
    int WorldSpanBlocks,
    int ImageResolution,
    int WorldHeight,
    float SeaLevel,
    float? SliceZOffset,
    string OutputDirectory);

public sealed record TerrainPreviewReport(
    bool Success,
    string? FailureReason,
    string HeightmapPath,
    string SlicePath,
    float MinY,
    float MaxY,
    float MeanY,
    float MaxSlope,
    float PercentUnderwater,
    float SeaLevel,
    int WorldHeight);

/// <summary>
/// Headless CPU terrain preview renderer (zero OpenGL window required).
/// Reuses the exact BiomeMacroWorld heightfield pipeline to export:
///   1) A hillshaded, contour-lined top-down elevation PNG with slice marker, and
///   2) An annotated vertical cross-section slice PNG with chunk Y-grid, sea level, and 2-block player scale bar.
/// </summary>
public static class TerrainPreviewRenderer
{
    public static TerrainPreviewReport Render(
        TerrainPreviewRequest request,
        IReadOnlyDictionary<string, BiomeAssetDefinition> biomeCatalog,
        TemplateCatalog templateCatalog,
        StampCatalog stampCatalog,
        IBiomeProvider? worldProvider = null)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));

        int worldHeight = GameBootConfig.NormalizeWorldHeight(request.WorldHeight, 16);
        float seaLevel = Math.Clamp(request.SeaLevel, 4f, worldHeight - 32f);
        OctreeBiomeTerrainGenerator.ConfigureWorldScale(worldHeight, seaLevel);

        int imgSize = Math.Clamp(request.ImageResolution, 64, 1024);
        int span = Math.Clamp(request.WorldSpanBlocks, 32, 4096);
        float step = (float)span / imgSize;
        float originX = -(span * 0.5f);
        float originZ = -(span * 0.5f);

        Func<float, float, float>? sampler;
        string filePrefix;

        string mode = (request.Mode ?? "world").Trim().ToLowerInvariant();
        if (mode == "biome")
        {
            if (!TryFindBiome(biomeCatalog, request.TargetName, out var biome))
                return Fail($"Biome '{request.TargetName}' not found. Available: {string.Join(", ", biomeCatalog.Keys.OrderBy(static k => k))}", seaLevel, worldHeight);

            sampler = (wx, wz) => BiomeMacroWorld.SampleSingleBiome(wx, wz, request.Seed, biome, templateCatalog, stampCatalog).Height;
            filePrefix = $"biome_{SanitizeFile(biome.Name)}_s{request.Seed}";
        }
        else if (mode == "template")
        {
            if (!templateCatalog.ByName.TryGetValue(request.TargetName, out var template))
                return Fail($"Template '{request.TargetName}' not found. Available: {string.Join(", ", templateCatalog.ByName.Keys.OrderBy(static k => k))}", seaLevel, worldHeight);

            float cellWorld = (float)span / Math.Max(1, template.Size);
            sampler = (wx, wz) => SampleTemplateDirectly(template, wx - originX, wz - originZ, cellWorld, seaLevel);
            filePrefix = $"template_{SanitizeFile(template.Name)}";
        }
        else if (mode == "stamp")
        {
            if (!stampCatalog.ByName.TryGetValue(request.TargetName, out var stamp))
                return Fail($"Stamp '{request.TargetName}' not found. Available: {string.Join(", ", stampCatalog.ByName.Keys.OrderBy(static k => k))}", seaLevel, worldHeight);

            float plateauBase = stamp.Operation == StampBlendOperation.Subtract
                ? seaLevel + MathF.Max(24f, stamp.Amplitude * 1.15f)
                : seaLevel + 10f;
            sampler = (wx, wz) => BiomeMacroWorld.SampleSingleStamp(stamp, wx, wz, plateauBase, request.Seed, centerX: 0f, centerZ: 0f);
            filePrefix = $"stamp_{SanitizeFile(stamp.Name)}_s{request.Seed}";
        }
        else
        {
            var provider = worldProvider ?? new OrganicBiomeProvider(
                biomeCatalog.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray(),
                cellSize: 256,
                seed: request.Seed);

            sampler = (wx, wz) => BiomeMacroWorld.SampleTerrain(wx, wz, request.Seed, provider, biomeCatalog, templateCatalog, stampCatalog).Height;
            filePrefix = $"world_s{request.Seed}";
        }

        // Sample 2D elevation grid
        var heights = new float[imgSize * imgSize];
        float minY = float.PositiveInfinity;
        float maxY = float.NegativeInfinity;
        double sumY = 0;
        int underwaterCount = 0;

        for (int py = 0; py < imgSize; py++)
        {
            float wz = originZ + ((py + 0.5f) * step);
            int row = py * imgSize;
            for (int px = 0; px < imgSize; px++)
            {
                float wx = originX + ((px + 0.5f) * step);
                float h = Math.Clamp(sampler(wx, wz), 0f, worldHeight);
                heights[row + px] = h;
                if (h < minY) minY = h;
                if (h > maxY) maxY = h;
                sumY += h;
                if (h < seaLevel) underwaterCount++;
            }
        }

        float meanY = (float)(sumY / Math.Max(1, heights.Length));
        float pctUnderwater = (underwaterCount * 100f) / Math.Max(1, heights.Length);

        // Compute max local slope (rise per world block)
        float maxSlope = 0f;
        for (int py = 1; py < imgSize - 1; py++)
        {
            int row = py * imgSize;
            for (int px = 1; px < imgSize - 1; px++)
            {
                float dhx = MathF.Abs(heights[row + px + 1] - heights[row + px - 1]) / (2f * step);
                float dhz = MathF.Abs(heights[((py + 1) * imgSize) + px] - heights[((py - 1) * imgSize) + px]) / (2f * step);
                float slope = MathF.Sqrt((dhx * dhx) + (dhz * dhz));
                if (slope > maxSlope) maxSlope = slope;
            }
        }

        int slicePy = request.SliceZOffset.HasValue
            ? Math.Clamp((int)MathF.Round((request.SliceZOffset.Value - originZ) / step), 0, imgSize - 1)
            : imgSize / 2;

        Directory.CreateDirectory(request.OutputDirectory);
        string heightmapPath = Path.Combine(request.OutputDirectory, $"{filePrefix}_heightmap.png");
        string slicePath = Path.Combine(request.OutputDirectory, $"{filePrefix}_slice.png");

        ExportHeightmapPng(heights, imgSize, step, seaLevel, worldHeight, slicePy, heightmapPath);
        ExportVerticalSlicePng(heights, imgSize, slicePy, seaLevel, worldHeight, minY, maxY, slicePath);

        return new TerrainPreviewReport(
            Success: true,
            FailureReason: null,
            HeightmapPath: Path.GetFullPath(heightmapPath),
            SlicePath: Path.GetFullPath(slicePath),
            MinY: minY,
            MaxY: maxY,
            MeanY: meanY,
            MaxSlope: maxSlope,
            PercentUnderwater: pctUnderwater,
            SeaLevel: seaLevel,
            WorldHeight: worldHeight);
    }

    private static unsafe void ExportHeightmapPng(
        float[] heights,
        int imgSize,
        float worldStep,
        float seaLevel,
        int worldHeight,
        int sliceRow,
        string outputPath)
    {
        Image img = Raylib.GenImageColor(imgSize, imgSize, Color.Black);
        try
        {
            var sunDir = Vector3.Normalize(new Vector3(-0.62f, 0.65f, -0.44f));

            for (int py = 0; py < imgSize; py++)
            {
                int row = py * imgSize;
                int ym = Math.Max(0, py - 1) * imgSize;
                int yp = Math.Min(imgSize - 1, py + 1) * imgSize;

                for (int px = 0; px < imgSize; px++)
                {
                    int xm = Math.Max(0, px - 1);
                    int xp = Math.Min(imgSize - 1, px + 1);

                    float h = heights[row + px];
                    float dhx = (heights[row + xp] - heights[row + xm]) / (2f * worldStep);
                    float dhz = (heights[yp + px] - heights[ym + px]) / (2f * worldStep);
                    float slope = MathF.Sqrt((dhx * dhx) + (dhz * dhz));

                    var normal = Vector3.Normalize(new Vector3(-dhx * 1.4f, 1.0f, -dhz * 1.4f));
                    float shade = Math.Clamp(0.46f + (MathF.Max(0f, Vector3.Dot(normal, sunDir)) * 0.72f), 0.32f, 1.18f);

                    Color baseCol = EvaluateElevationColor(h, slope, seaLevel, worldHeight);

                    // Subtle contour lines every 8 blocks above sea level so elevation & cliffs read immediately
                    bool isContour = false;
                    if (h >= seaLevel)
                    {
                        int band = (int)MathF.Floor((h - seaLevel) / 8f);
                        int bandRight = (int)MathF.Floor((heights[row + xp] - seaLevel) / 8f);
                        int bandDown = (int)MathF.Floor((heights[yp + px] - seaLevel) / 8f);
                        if (band != bandRight || band != bandDown)
                            isContour = true;
                    }

                    float mult = isContour ? shade * 0.72f : shade;
                    byte r = (byte)Math.Clamp((int)(baseCol.R * mult), 0, 255);
                    byte g = (byte)Math.Clamp((int)(baseCol.G * mult), 0, 255);
                    byte b = (byte)Math.Clamp((int)(baseCol.B * mult), 0, 255);

                    // Crisp shoreline highlight
                    if (MathF.Abs(h - seaLevel) < 0.65f)
                    {
                        r = 242; g = 232; b = 186;
                    }

                    // Dashed red cross-section line indicating exactly where _slice.png cuts
                    if (Math.Abs(py - sliceRow) <= 0 && ((px / 6) % 2 == 0))
                    {
                        r = 255; g = 55; b = 55;
                    }

                    Raylib.ImageDrawPixel(ref img, px, py, new Color(r, g, b, (byte)255));
                }
            }

            Raylib.ExportImage(img, outputPath);
        }
        finally
        {
            Raylib.UnloadImage(img);
        }
    }

    private static void ExportVerticalSlicePng(
        float[] heights,
        int imgSize,
        int sliceRow,
        float seaLevel,
        int worldHeight,
        float minY,
        float maxY,
        string outputPath)
    {
        const int width = 768;
        const int height = 384;
        const int padLeft = 48;
        const int padRight = 16;
        const int padTop = 20;
        const int padBottom = 24;

        int plotW = width - padLeft - padRight;
        int plotH = height - padTop - padBottom;

        // Frame the vertical plot cleanly around [0 .. displayMaxY] so features fill the view with true proportions
        float displayMaxY = MathF.Max(worldHeight, maxY + 8f);
        float displayMinY = 0f;

        int WorldYToPixel(float wy)
        {
            float t = Math.Clamp((wy - displayMinY) / MathF.Max(1f, displayMaxY - displayMinY), 0f, 1f);
            return padTop + plotH - (int)MathF.Round(t * plotH);
        }

        Image img = Raylib.GenImageColor(width, height, new Color(26, 32, 42, 255));
        try
        {
            // Sky plot backdrop
            Raylib.ImageDrawRectangle(ref img, padLeft, padTop, plotW, plotH, new Color(152, 192, 228, 255));

            // Horizontal 16-block (1 chunk) elevation ruler gridlines
            for (int yBlock = 0; yBlock <= (int)displayMaxY; yBlock += 16)
            {
                int py = WorldYToPixel(yBlock);
                Raylib.ImageDrawLine(ref img, padLeft, py, padLeft + plotW, py, new Color(128, 162, 196, 255));
                // Left margin tick mark
                Raylib.ImageDrawLine(ref img, padLeft - 6, py, padLeft, py, new Color(210, 220, 235, 255));
            }

            // Sea-level water background fill
            int seaPy = WorldYToPixel(seaLevel);
            if (seaPy < padTop + plotH)
            {
                Raylib.ImageDrawRectangle(ref img, padLeft, seaPy, plotW, (padTop + plotH) - seaPy, new Color(46, 124, 186, 255));
            }

            // Draw terrain vertical columns along the slice
            int rowOffset = sliceRow * imgSize;
            for (int dx = 0; dx < plotW; dx++)
            {
                float sampleFx = ((float)dx / Math.Max(1, plotW - 1)) * (imgSize - 1);
                int s0 = Math.Clamp((int)MathF.Floor(sampleFx), 0, imgSize - 1);
                int s1 = Math.Min(s0 + 1, imgSize - 1);
                float h = heights[rowOffset + s0] + ((heights[rowOffset + s1] - heights[rowOffset + s0]) * (sampleFx - s0));

                int surfPy = WorldYToPixel(h);
                int bottomPy = padTop + plotH;
                int x = padLeft + dx;

                // Deep stone bedrock fill
                if (surfPy < bottomPy)
                {
                    Raylib.ImageDrawLine(ref img, x, surfPy, x, bottomPy, new Color(96, 98, 106, 255));

                    // Sub-surface dirt/sandstone crust (top 5 blocks)
                    int crustBottomPy = Math.Min(bottomPy, WorldYToPixel(MathF.Max(0f, h - 5f)));
                    Color crustColor = h < seaLevel + 2f
                        ? new Color(196, 178, 130, 255)
                        : (h > seaLevel + 42f ? new Color(138, 142, 148, 255) : new Color(136, 98, 66, 255));
                    Raylib.ImageDrawLine(ref img, x, surfPy, x, crustBottomPy, crustColor);

                    // Surface cap pixel (snow / grass / sand)
                    Color capColor = h < seaLevel + 1.5f
                        ? new Color(224, 208, 152, 255)
                        : (h > seaLevel + 42f ? new Color(242, 246, 252, 255) : new Color(96, 168, 72, 255));
                    int capBottomPy = Math.Min(bottomPy, surfPy + 2);
                    Raylib.ImageDrawLine(ref img, x, surfPy, x, capBottomPy, capColor);
                }
            }

            // Crisp bright cyan sea-level reference line
            Raylib.ImageDrawLine(ref img, padLeft, seaPy, padLeft + plotW, seaPy, new Color(90, 235, 255, 255));

            // 2-block-tall magenta player-scale marker at center of slice
            int midSample = imgSize / 2;
            float centerH = heights[rowOffset + midSample];
            int playerX = padLeft + (plotW / 2);
            int playerFeetPy = WorldYToPixel(centerH);
            int playerHeadPy = Math.Max(padTop, WorldYToPixel(centerH + 2.0f));
            int playerH = Math.Max(3, playerFeetPy - playerHeadPy);
            Raylib.ImageDrawRectangle(ref img, playerX - 2, playerHeadPy, 5, playerH, new Color(255, 50, 220, 255));

            // Peak height dashed amber guide line
            int peakPy = WorldYToPixel(maxY);
            for (int x = padLeft; x < padLeft + plotW; x += 8)
                Raylib.ImageDrawLine(ref img, x, peakPy, Math.Min(padLeft + plotW, x + 4), peakPy, new Color(255, 210, 90, 255));

            // Plot border
            Raylib.ImageDrawRectangleLines(ref img, new Rectangle(padLeft, padTop, plotW, plotH), 1, new Color(210, 222, 238, 255));

            Raylib.ExportImage(img, outputPath);
        }
        finally
        {
            Raylib.UnloadImage(img);
        }
    }

    private static Color EvaluateElevationColor(float h, float slope, float seaLevel, int worldHeight)
    {
        float rel = h - seaLevel;
        if (rel < -12f) return new Color(22, 56, 114, 255);
        if (rel < -3f) return new Color(34, 92, 162, 255);
        if (rel < 0f) return new Color(56, 138, 198, 255);
        if (rel < 2.5f) return new Color(220, 204, 152, 255);

        // Exposed steep cliffs -> warm canyon/rock stone
        if (slope > 0.75f)
        {
            return rel > 42f
                ? new Color(156, 162, 170, 255)
                : new Color(168, 120, 88, 255);
        }

        float highSpan = MathF.Max(40f, (worldHeight - seaLevel) * 0.45f);
        if (rel < 14f) return new Color(92, 166, 74, 255);
        if (rel < 28f) return new Color(122, 154, 72, 255);
        if (rel < highSpan * 0.85f) return new Color(168, 134, 94, 255);
        if (rel < highSpan * 1.15f) return new Color(152, 148, 146, 255);
        return new Color(238, 244, 250, 255);
    }

    private static float SampleTemplateDirectly(ParsedTemplateAsset template, float localX, float localZ, float cellWorld, float seaLevel)
    {
        int gx = Math.Clamp((int)MathF.Floor(localX / cellWorld), 0, template.Size - 1);
        int gz = Math.Clamp((int)MathF.Floor(localZ / cellWorld), 0, template.Size - 1);
        string sym = template.Symbols[(gz * template.Size) + gx];
        if (string.Equals(sym, ".", StringComparison.Ordinal))
            return seaLevel - 6f;
        if (float.TryParse(sym, out float num))
            return seaLevel + 3f + (num * 9f);
        return seaLevel + 4f;
    }

    private static bool TryFindBiome(IReadOnlyDictionary<string, BiomeAssetDefinition> catalog, string name, out BiomeAssetDefinition biome)
    {
        if (catalog.TryGetValue(name, out biome!))
            return true;
        foreach (var kv in catalog)
        {
            if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                biome = kv.Value;
                return true;
            }
        }
        biome = null!;
        return false;
    }

    private static string SanitizeFile(string value)
    {
        var chars = value.Trim().Select(static c => char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_').ToArray();
        return chars.Length == 0 ? "preview" : new string(chars).ToLowerInvariant();
    }

    private static TerrainPreviewReport Fail(string reason, float seaLevel, int worldHeight)
        => new(false, reason, string.Empty, string.Empty, 0f, 0f, 0f, 0f, 0f, seaLevel, worldHeight);
}
