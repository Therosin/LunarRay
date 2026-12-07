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
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace LunarRay.Core.World;

public sealed class TemplateCatalog
{
    public IReadOnlyList<ParsedTemplateAsset> Templates { get; init; } = [];
    public IReadOnlyDictionary<string, IReadOnlyList<ParsedTemplateAsset>> ByCategory { get; init; }
        = new Dictionary<string, IReadOnlyList<ParsedTemplateAsset>>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, ParsedTemplateAsset> ByName { get; init; }
        = new Dictionary<string, ParsedTemplateAsset>(StringComparer.OrdinalIgnoreCase);
}

public sealed class ParsedTemplateAsset
{
    public string Name { get; init; } = "Template";
    public string Description { get; init; } = string.Empty;
    public string Category { get; init; } = "Temperate";
    public int Size { get; init; } = 32;
    public float Weight { get; init; } = 1f;
    public bool ForceOceanGeneration { get; init; }
    public IReadOnlyList<TemplateGeneratorOverride> Overrides { get; init; } = [];
    public TemplateCaveHint Caves { get; init; } = new();
    public string[] Symbols { get; init; } = Array.Empty<string>();
}

public static class TemplateAssetCatalog
{
    private static readonly Logger _logger = new("Content");
    private static readonly IDeserializer _yaml = new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    public static TemplateCatalog LoadFromAssetsVfs()
    {
        var files = AssetLoader.List("World/Templates")
            .Where(static f => f.EndsWith(".yml", StringComparison.OrdinalIgnoreCase)
                             || f.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(static f => f, StringComparer.Ordinal)
            .ToArray();

        var parsed = new List<ParsedTemplateAsset>(files.Length);
        for (int i = 0; i < files.Length; i++)
        {
            TemplateAssetDefinition? src;
            try
            {
                src = _yaml.Deserialize<TemplateAssetDefinition>(AssetLoader.ReadAllText(files[i]));
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Failed to parse terrain template '{files[i]}': {ex.Message}");
                continue;
            }
            if (src is null)
                continue;

            int size = src.Options?.Size ?? 32;
            if (size <= 0)
                size = 32;

            var symbols = ParseSymbolGrid(src.TemplateGrid, size);
            if (symbols.Length != (size * size))
            {
                _logger.LogWarning($"Terrain template '{files[i]}' has an invalid template_grid; expected {size} rows of {size} symbols.");
                continue;
            }

            parsed.Add(new ParsedTemplateAsset
            {
                Name = string.IsNullOrWhiteSpace(src.Name) ? Path.GetFileNameWithoutExtension(files[i]) : src.Name.Trim(),
                Description = src.Description ?? string.Empty,
                Category = string.IsNullOrWhiteSpace(src.Category) ? "Temperate" : src.Category.Trim(),
                Size = size,
                Weight = src.Options?.Weight > 0f ? src.Options.Weight : 1f,
                ForceOceanGeneration = src.Generator?.ForceOceanGeneration ?? false,
                Overrides = src.Generator?.Overrides?.ToList() ?? [],
                Caves = src.Caves ?? new TemplateCaveHint(),
                Symbols = symbols,
            });
        }

        var byName = new Dictionary<string, ParsedTemplateAsset>(StringComparer.OrdinalIgnoreCase);
        var byCategoryMutable = new Dictionary<string, List<ParsedTemplateAsset>>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < parsed.Count; i++)
        {
            var t = parsed[i];
            byName[t.Name] = t;
            if (!byCategoryMutable.TryGetValue(t.Category, out var list))
            {
                list = new List<ParsedTemplateAsset>();
                byCategoryMutable[t.Category] = list;
            }
            list.Add(t);
        }

        var byCategory = new Dictionary<string, IReadOnlyList<ParsedTemplateAsset>>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in byCategoryMutable)
            byCategory[kv.Key] = kv.Value;

        return new TemplateCatalog
        {
            Templates = parsed,
            ByName = byName,
            ByCategory = byCategory,
        };
    }

    private static string[] ParseSymbolGrid(string? grid, int size)
    {
        if (string.IsNullOrWhiteSpace(grid) || size <= 0)
            return Array.Empty<string>();

        var lines = grid.Replace("\r", string.Empty, StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length != size)
            return Array.Empty<string>();

        var output = new string[size * size];
        for (int z = 0; z < size; z++)
        {
            var cells = lines[z].Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (cells.Length != size)
                return Array.Empty<string>();

            for (int x = 0; x < size; x++)
            {
                output[(z * size) + x] = string.IsNullOrWhiteSpace(cells[x]) ? "." : cells[x].Trim();
            }
        }

        return output;
    }
}
