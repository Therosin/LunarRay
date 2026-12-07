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

namespace LunarRay.Core.World;

public static class BiomeAssetCatalog
{
    private static readonly Logger _logger = new("Content");

    public static IReadOnlyDictionary<string, BiomeAssetDefinition> LoadFromAssetsVfs()
    {
        var files = AssetLoader.List("World/Biomes")
            .Where(static f => f.EndsWith(".yml", StringComparison.OrdinalIgnoreCase)
                             || f.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(static f => f, StringComparer.Ordinal)
            .ToArray();

        var map = new Dictionary<string, BiomeAssetDefinition>(StringComparer.Ordinal);
        for (int i = 0; i < files.Length; i++)
        {
            var file = files[i];
            BiomeAssetDefinition? loaded;
            try
            {
                loaded = AssetLoader.LoadYaml<BiomeAssetDefinition>(file);
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Failed to parse biome definition '{file}': {ex.Message}");
                continue;
            }
            if (loaded is null)
                continue;

            var name = string.IsNullOrWhiteSpace(loaded.Name)
                ? Path.GetFileNameWithoutExtension(file)
                : loaded.Name.Trim();

            if (string.IsNullOrWhiteSpace(name))
                continue;

            map[name] = new BiomeAssetDefinition
            {
                Name = name,
                Category = string.IsNullOrWhiteSpace(loaded.Category) ? "Temperate" : loaded.Category.Trim(),
                Material = string.IsNullOrWhiteSpace(loaded.Material) ? "grass" : loaded.Material.Trim(),
                RelativeToSeaLevel = loaded.RelativeToSeaLevel,
                Terrain = loaded.Terrain ?? new BiomeTerrainProfile(),
                MacroGridSize = loaded.MacroGridSize <= 0 ? 128 : loaded.MacroGridSize,
                BiomeRegionWorldSize = loaded.BiomeRegionWorldSize <= 0 ? 256 : loaded.BiomeRegionWorldSize,
                MacroSmoothPasses = Math.Clamp(loaded.MacroSmoothPasses, 0, 6),
                MacroWarpStrength = Math.Clamp(loaded.MacroWarpStrength, 0f, 32f),
                TemplateScatterCount = loaded.TemplateScatterCount < 0 ? 0 : loaded.TemplateScatterCount,
                TemplateCategories = loaded.TemplateCategories?.Where(static s => !string.IsNullOrWhiteSpace(s)).Select(static s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [],
                Templates = loaded.Templates?.Where(static s => !string.IsNullOrWhiteSpace(s)).Select(static s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [],
                StampCategories = loaded.StampCategories?.Where(static s => !string.IsNullOrWhiteSpace(s)).Select(static s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [],
                Stamps = loaded.Stamps?.Where(static s => !string.IsNullOrWhiteSpace(s)).Select(static s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [],
                SymbolHeights = loaded.SymbolHeights is null
                    ? new Dictionary<string, float>(StringComparer.Ordinal)
                    : new Dictionary<string, float>(loaded.SymbolHeights, StringComparer.Ordinal),
                Rules = loaded.Rules ?? [],
                SurfaceLayers = loaded.SurfaceLayers ?? [],
                Props = loaded.Props ?? [],
                Caves = loaded.Caves is null
                    ? new BiomeCaveSettings()
                    : new BiomeCaveSettings
                    {
                        Enabled = loaded.Caves.Enabled,
                        Density = Math.Clamp(loaded.Caves.Density, 0f, 2f),
                        MinY = Math.Max(1f, loaded.Caves.MinY),
                        MinDepthBelowSurface = Math.Max(0f, loaded.Caves.MinDepthBelowSurface),
                        SurfaceOpeningChance = Math.Clamp(loaded.Caves.SurfaceOpeningChance, 0f, 1f),
                        CheeseStrength = Math.Clamp(loaded.Caves.CheeseStrength, 0f, 1.5f),
                        SpaghettiStrength = Math.Clamp(loaded.Caves.SpaghettiStrength, 0f, 1.5f),
                        NoodleStrength = Math.Clamp(loaded.Caves.NoodleStrength, 0f, 1.5f),
                        AquiferChance = Math.Clamp(loaded.Caves.AquiferChance, 0f, 1f),
                        AllowLava = loaded.Caves.AllowLava,
                        LavaMaxY = Math.Max(1f, loaded.Caves.LavaMaxY),
                    },
            };
        }

        return map;
    }
}
