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

using System.Globalization;
using LunarRay.Assets;
using LunarRay.Core.AI;
using LunarRay.Core.Animation;
using LunarRay.Lua;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;
using LunarRay.Core.Renderer;

namespace LunarRay.Core.World.Content;

public enum VoxelOpacity
{
    Opaque = 0,
    Cutout = 1,
    Translucent = 2,
}

public enum VoxelCollision
{
    Solid = 0,
    Fluid = 1,
    None = 2,
}

public enum SurfaceFeatherMode
{
    None = 0,
    Short = 1,
    Medium = 2,
}

/// <summary>
/// Parsed reference to either a standalone texture asset or a single grid cell inside a
/// sprite sheet / texture atlas (e.g. <c>Textures/Atlases/sheet.png#5,11@16x16</c> or
/// <c>Textures/Atlases/sheet.png#5,11</c> which defaults to a 16x16 grid).
/// Coordinates are 0-indexed from the top-left corner (<c>col, row</c>).
/// </summary>
public readonly record struct TextureAtlasRef(
    string FilePath,
    bool IsAtlasTile,
    int Col,
    int Row,
    int Cols,
    int Rows)
{
    public const int DefaultGridSize = 16;

    public static TextureAtlasRef Parse(string? rawSpec)
    {
        if (string.IsNullOrWhiteSpace(rawSpec))
            return new TextureAtlasRef(string.Empty, false, 0, 0, 1, 1);

        string trimmed = rawSpec.Trim();
        int hashIdx = trimmed.IndexOf('#');
        if (hashIdx < 0)
            return new TextureAtlasRef(trimmed, false, 0, 0, 1, 1);

        string path = trimmed[..hashIdx].Trim();
        string frag = trimmed[(hashIdx + 1)..].Trim();
        if (string.IsNullOrEmpty(frag))
            return new TextureAtlasRef(path, false, 0, 0, 1, 1);

        int cols = DefaultGridSize;
        int rows = DefaultGridSize;

        int atIdx = frag.IndexOf('@');
        string coordPart = atIdx >= 0 ? frag[..atIdx].Trim() : frag;
        if (atIdx >= 0)
        {
            string gridPart = frag[(atIdx + 1)..].Trim();
            int xIdx = gridPart.IndexOfAny(['x', 'X', ',']);
            if (xIdx > 0
                && int.TryParse(gridPart[..xIdx].Trim(), out int parsedCols)
                && int.TryParse(gridPart[(xIdx + 1)..].Trim(), out int parsedRows))
            {
                cols = Math.Max(1, parsedCols);
                rows = Math.Max(1, parsedRows);
            }
            else if (int.TryParse(gridPart, out int square))
            {
                cols = Math.Max(1, square);
                rows = Math.Max(1, square);
            }
        }

        int commaIdx = coordPart.IndexOf(',');
        if (commaIdx > 0
            && int.TryParse(coordPart[..commaIdx].Trim(), out int col)
            && int.TryParse(coordPart[(commaIdx + 1)..].Trim(), out int row))
        {
            col = Math.Clamp(col, 0, cols - 1);
            row = Math.Clamp(row, 0, rows - 1);
            return new TextureAtlasRef(path, true, col, row, cols, rows);
        }

        return new TextureAtlasRef(path, false, 0, 0, 1, 1);
    }

    public static string Format(string filePath, int col, int row, int cols = DefaultGridSize, int rows = DefaultGridSize)
    {
        int c = Math.Max(1, cols);
        int r = Math.Max(1, rows);
        return $"{filePath.Trim()}#{Math.Clamp(col, 0, c - 1)},{Math.Clamp(row, 0, r - 1)}@{c}x{r}";
    }

    public (float U0, float V0, float U1, float V1) ComputeUvRect(int textureWidth, int textureHeight)
    {
        if (!IsAtlasTile || Cols <= 1 && Rows <= 1)
            return (0f, 0f, 1f, 1f);

        float invCols = 1f / Math.Max(1, Cols);
        float invRows = 1f / Math.Max(1, Rows);
        // Half-texel inset prevents bleeding from adjacent tiles in the sheet.
        float insetU = textureWidth > 0 ? (0.5f / textureWidth) : 0f;
        float insetV = textureHeight > 0 ? (0.5f / textureHeight) : 0f;

        float u0 = (Col * invCols) + insetU;
        float v0 = (Row * invRows) + insetV;
        float u1 = ((Col + 1) * invCols) - insetU;
        float v1 = ((Row + 1) * invRows) - insetV;
        return (u0, v0, u1, v1);
    }
}

/// <summary>
/// Unified texture source specification accepting either a standalone PNG/atlas path string
/// (<c>Textures/Blocks/stone.png</c> or inline <c>Textures/sheet.png#5,11@16x16</c>) OR a structured YAML
/// mapping (<c>texture</c>/<c>atlas</c>, <c>atlasCols</c>, <c>atlasRows</c>, <c>tile: [col, row]</c>).
/// </summary>
public sealed class TextureSourceSpec
{
    public string? Texture { get; init; }
    public int AtlasCols { get; init; }
    public int AtlasRows { get; init; }
    public int[]? Tile { get; init; }

    public bool HasValue => !string.IsNullOrWhiteSpace(Texture);

    public static implicit operator TextureSourceSpec?(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? null : new TextureSourceSpec { Texture = raw.Trim() };

    public string? Resolve(int fallbackCols = 0, int fallbackRows = 0, int[]? fallbackTile = null)
    {
        if (string.IsNullOrWhiteSpace(Texture))
            return null;

        string trimmed = Texture.Trim();
        if (trimmed.IndexOf('#') >= 0)
            return trimmed;

        int[]? effectiveTile = Tile is { Length: >= 2 } ? Tile : fallbackTile;
        if (effectiveTile is { Length: >= 2 })
        {
            int cols = AtlasCols > 0 ? AtlasCols : (fallbackCols > 0 ? fallbackCols : TextureAtlasRef.DefaultGridSize);
            int rows = AtlasRows > 0 ? AtlasRows : (fallbackRows > 0 ? fallbackRows : cols);
            return TextureAtlasRef.Format(trimmed, effectiveTile[0], effectiveTile[1], cols, rows);
        }

        return trimmed;
    }

    public override string ToString() => Resolve() ?? string.Empty;
}

public sealed class TextureSourceSpecYamlConverter : IYamlTypeConverter
{
    public bool Accepts(Type type) => type == typeof(TextureSourceSpec);

    public object? ReadYaml(IParser parser, Type type)
    {
        if (parser.TryConsume<Scalar>(out var scalar))
        {
            if (string.IsNullOrWhiteSpace(scalar.Value)
                || scalar.Value == "~"
                || string.Equals(scalar.Value, "null", StringComparison.OrdinalIgnoreCase))
                return null;

            return new TextureSourceSpec { Texture = scalar.Value.Trim() };
        }

        if (parser.TryConsume<MappingStart>(out _))
        {
            string? texture = null;
            int atlasCols = 0;
            int atlasRows = 0;
            int[]? tile = null;

            while (!parser.TryConsume<MappingEnd>(out _))
            {
                if (!parser.TryConsume<Scalar>(out var keyScalar))
                {
                    parser.SkipThisAndNestedEvents();
                    continue;
                }

                string key = keyScalar.Value.Trim().Replace("_", string.Empty).Replace("-", string.Empty).ToLowerInvariant();
                switch (key)
                {
                    case "texture":
                    case "atlas":
                    case "path":
                    case "file":
                        if (parser.TryConsume<Scalar>(out var texScalar))
                            texture = string.IsNullOrWhiteSpace(texScalar.Value) ? null : texScalar.Value.Trim();
                        else
                            parser.SkipThisAndNestedEvents();
                        break;

                    case "atlascols":
                    case "cols":
                        if (parser.TryConsume<Scalar>(out var colsScalar))
                        {
                            if (int.TryParse(colsScalar.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int c))
                                atlasCols = c;
                        }
                        else
                        {
                            parser.SkipThisAndNestedEvents();
                        }
                        break;

                    case "atlasrows":
                    case "rows":
                        if (parser.TryConsume<Scalar>(out var rowsScalar))
                        {
                            if (int.TryParse(rowsScalar.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int r))
                                atlasRows = r;
                        }
                        else
                        {
                            parser.SkipThisAndNestedEvents();
                        }
                        break;

                    case "tile":
                    case "sprite":
                    case "cell":
                        if (parser.TryConsume<SequenceStart>(out _))
                        {
                            var coords = new List<int>(2);
                            while (!parser.TryConsume<SequenceEnd>(out _))
                            {
                                if (parser.TryConsume<Scalar>(out var item))
                                {
                                    if (int.TryParse(item.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
                                        coords.Add(v);
                                }
                                else
                                {
                                    parser.SkipThisAndNestedEvents();
                                }
                            }
                            if (coords.Count >= 2)
                                tile = [coords[0], coords[1]];
                        }
                        else if (parser.TryConsume<Scalar>(out var tileScalar))
                        {
                            var parts = tileScalar.Value.Split([',', ' ', 'x', 'X'], StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length >= 2
                                && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int tx)
                                && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int ty))
                            {
                                tile = [tx, ty];
                            }
                        }
                        else
                        {
                            parser.SkipThisAndNestedEvents();
                        }
                        break;

                    default:
                        parser.SkipThisAndNestedEvents();
                        break;
                }
            }

            return new TextureSourceSpec
            {
                Texture = texture,
                AtlasCols = atlasCols,
                AtlasRows = atlasRows,
                Tile = tile,
            };
        }

        parser.SkipThisAndNestedEvents();
        return null;
    }

    public void WriteYaml(IEmitter emitter, object? value, Type type)
        => throw new NotSupportedException();
}

public sealed class FaceTextureSet
{
    public TextureSourceSpec? All { get; init; }
    public TextureSourceSpec? Top { get; init; }
    public TextureSourceSpec? Sides { get; init; }
    public TextureSourceSpec? Bottom { get; init; }
    public int SpriteFrame { get; init; } = -1;
    public int FrameHeight { get; init; } = 32;
    public int AtlasCols { get; init; }
    public int AtlasRows { get; init; }
    public int[]? Tile { get; init; }
    public int[]? TopTile { get; init; }
    public int[]? SidesTile { get; init; }
    public int[]? BottomTile { get; init; }

    public string? ResolveForFace(OctreeFace face)
    {
        TextureSourceSpec? spec = face switch
        {
            OctreeFace.Top => FirstNonEmpty(Top, All),
            OctreeFace.Bottom => FirstNonEmpty(Bottom, All),
            _ => FirstNonEmpty(Sides, All),
        };
        if (spec is null)
            return null;

        int[]? fallbackTile = face switch
        {
            OctreeFace.Top => TopTile ?? Tile,
            OctreeFace.Bottom => BottomTile ?? Tile,
            _ => SidesTile ?? Tile,
        };
        return spec.Resolve(AtlasCols, AtlasRows, fallbackTile);
    }

    private static TextureSourceSpec? FirstNonEmpty(TextureSourceSpec? primary, TextureSourceSpec? fallback)
    {
        if (primary is { HasValue: true })
            return primary;
        if (fallback is { HasValue: true })
            return fallback;
        return null;
    }
}

public sealed class FoliageScatterEntry
{
    public TextureSourceSpec? Texture { get; init; }
    public int AtlasCols { get; init; }
    public int AtlasRows { get; init; }
    public int[]? Tile { get; init; }
    public float Weight { get; init; } = 1f;
    public float MinScale { get; init; } = 0.65f;
    public float MaxScale { get; init; } = 1.05f;

    public string? ResolveTexture()
        => Texture?.Resolve(AtlasCols, AtlasRows, Tile);
}

public sealed class FluidProperties
{
    public int MaxLevel { get; init; } = 7;
    public int SpreadRange { get; init; } = 7;
    public int Viscosity { get; init; } = 1;
    public bool Renewable { get; init; } = true;
    public float DamagePerSec { get; init; }
    public TextureSourceSpec? FlowingTexture { get; init; }

    public string? ResolveFlowingTexture()
        => FlowingTexture?.Resolve();
}

/// <summary>
/// Content-driven cellular simulation metadata for any Block, Resource, Cover, or Effect.
/// Declares when a cell should be discovered/woken (e.g. on_load, on_load_exposed,
/// on_neighbor_changed) and its default update cadence in seconds.
/// </summary>
public sealed class VoxelSimulationSpec
{
    public List<string> Activation { get; init; } = [];
    public float Interval { get; init; } = 0.14f;

    public bool HasActivation(string mode)
    {
        if (Activation is null || Activation.Count == 0 || string.IsNullOrWhiteSpace(mode))
            return false;
        for (int i = 0; i < Activation.Count; i++)
        {
            if (string.Equals(Activation[i]?.Trim(), mode, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}

public sealed class BlockDefinition
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string BaseMaterial { get; init; } = string.Empty;
    public FaceTextureSet? Textures { get; init; }
    public string Opacity { get; init; } = "opaque";
    public string Collision { get; init; } = "solid";
    public bool CanHostCover { get; init; } = true;
    public bool CanContainResource { get; init; }
    public float Alpha { get; init; } = 1f;
    public string Feather { get; init; } = "short";
    public bool BiomeBlend { get; init; } = true;
    public bool Emissive { get; init; }
    public int LightEmission { get; init; }
    public FluidProperties? Fluid { get; init; }
    public VoxelSimulationSpec? Simulation { get; init; }
    public ScriptSpec? Script { get; init; }

    public VoxelOpacity ParsedOpacity => ParseOpacity(Opacity);
    public VoxelCollision ParsedCollision => ParseCollision(Collision);
    public SurfaceFeatherMode ParsedFeather => ParseFeather(Feather, SurfaceFeatherMode.Short);
    public bool IsFluid => Fluid is not null || ParsedCollision == VoxelCollision.Fluid;
    public CompiledScriptBinding? CompiledScript { get; internal set; }

    public string? ResolveBaseTexture(OctreeFace face)
        => Textures?.ResolveForFace(face);

    public static SurfaceFeatherMode ParseFeather(string? value, SurfaceFeatherMode fallback) => value?.Trim().ToLowerInvariant() switch
    {
        "none" or "off" or "sharp" or "0" => SurfaceFeatherMode.None,
        "short" or "narrow" or "1" => SurfaceFeatherMode.Short,
        "medium" or "med" or "wide" or "2" => SurfaceFeatherMode.Medium,
        _ => fallback,
    };

    private static VoxelOpacity ParseOpacity(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "cutout" or "alpha" or "alphatest" => VoxelOpacity.Cutout,
        "translucent" or "transparent" or "fluid" => VoxelOpacity.Translucent,
        _ => VoxelOpacity.Opaque,
    };

    private static VoxelCollision ParseCollision(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "fluid" or "swim" or "liquid" => VoxelCollision.Fluid,
        "none" or "passable" => VoxelCollision.None,
        _ => VoxelCollision.Solid,
    };
}

public sealed class ResourceDefinition
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public FaceTextureSet? Overlay { get; init; }
    public List<string> AllowedBlocks { get; init; } = [];
    public string DropItem { get; init; } = string.Empty;
    public int MinYield { get; init; } = 1;
    public int MaxYield { get; init; } = 1;
    public VoxelSimulationSpec? Simulation { get; init; }
    public ScriptSpec? Script { get; init; }

    public CompiledScriptBinding? CompiledScript { get; internal set; }

    public string? ResolveOverlayTexture(OctreeFace face)
        => Overlay?.ResolveForFace(face);
}

public sealed class CoverDefinition
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public FaceTextureSet? Overlay { get; init; }
    public float FoliageDensity { get; init; }
    public List<FoliageScatterEntry> Foliage { get; init; } = [];
    public string Feather { get; init; } = "medium";
    public bool BiomeBlend { get; init; } = true;
    public VoxelSimulationSpec? Simulation { get; init; }
    public ScriptSpec? Script { get; init; }

    public SurfaceFeatherMode ParsedFeather => BlockDefinition.ParseFeather(Feather, SurfaceFeatherMode.Medium);
    public CompiledScriptBinding? CompiledScript { get; internal set; }

    public string? ResolveOverlayTexture(OctreeFace face)
        => Overlay?.ResolveForFace(face);
}

public sealed class EffectDefinition
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public FaceTextureSet? Overlay { get; init; }
    public float DarkenFactor { get; init; } = 1f;
    public VoxelSimulationSpec? Simulation { get; init; }
    public ScriptSpec? Script { get; init; }

    public CompiledScriptBinding? CompiledScript { get; internal set; }

    public string? ResolveOverlayTexture(OctreeFace face)
        => Overlay?.ResolveForFace(face);
}

public sealed class PrefabVoxelEntry
{
    public int X { get; init; }
    public int Y { get; init; }
    public int Z { get; init; }
    public string Block { get; init; } = "stone";
    public string? Resource { get; init; }
    public string? Cover { get; init; }
}

public sealed class PrefabBoundsSpec
{
    public float[]? Size { get; init; }
    public float[]? Offset { get; init; }
}

public sealed class PrefabVisualSpec
{
    public string Shape { get; init; } = "box";
    public int[]? Color { get; init; }
    public bool Emissive { get; init; }
    public bool? WireframeBorder { get; init; }
    public TextureSourceSpec? Texture { get; init; }
    public TextureSourceSpec? ActiveTexture { get; init; }
    public string? EmissiveTexture { get; init; }
    public int AtlasCols { get; init; }
    public int AtlasRows { get; init; }
    public int[]? Tile { get; init; }
    public int[]? ActiveTile { get; init; }
    public string? Label { get; init; }
    public string? Model { get; init; }
    public string? Mtl { get; init; }
    public float[]? Scale { get; init; }
    public float[]? Offset { get; init; }
    public Dictionary<string, int[]>? MaterialColors { get; init; }

    public string? ResolveTextureSpec()
        => Texture?.Resolve(AtlasCols, AtlasRows, Tile);

    public string? ResolveActiveTextureSpec()
    {
        if (ActiveTexture is { HasValue: true })
            return ActiveTexture.Resolve(AtlasCols, AtlasRows, ActiveTile);

        return ActiveTile is { Length: >= 2 }
            ? Texture?.Resolve(AtlasCols, AtlasRows, ActiveTile)
            : null;
    }
}

public sealed class PrefabIOPortSpec
{
    public string Type { get; init; } = "boolean";
    public string Mode { get; init; } = "single";
    public object? Default { get; init; }
    public float[]? Anchor { get; init; }
}

public sealed class PrefabIOSpec
{
    public Dictionary<string, PrefabIOPortSpec> Inputs { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, PrefabIOPortSpec> Outputs { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class PrefabEffectColorsSpec
{
    public object? Core { get; init; }
    public object? Mid { get; init; }
    public object? Tip { get; init; }
}

public sealed class PrefabVisualEffectSpec
{
    public string Id { get; init; } = "default";
    public string Type { get; init; } = "fire";
    public float[]? Offset { get; init; }
    public float Width { get; init; } = 0.35f;
    public float Height { get; init; } = 0.65f;
    public float Intensity { get; init; } = 1.0f;
    public bool Enabled { get; init; } = true;
    public PrefabEffectColorsSpec? Colors { get; init; }
}

public sealed class PrefabLightSpec
{
    public object? Color { get; init; }
    public float Radius { get; init; } = 10f;
    public float Intensity { get; init; } = 1.5f;
    public float[]? Offset { get; init; }
    public bool Enabled { get; init; } = true;
    public int StaticLevel { get; init; }
}

public sealed class PrefabDefinition
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Kind { get; init; } = "octree_stamp";
    public bool Solid { get; init; } = true;
    public float VoxelScale { get; init; } = 1.0f;
    public string? Model { get; init; }
    public bool? EnforceConnectivity { get; init; }
    public int[]? AnchorCell { get; init; }
    public int GridRootSize { get; init; } = 16;
    public List<string> Tags { get; init; } = [];
    public PrefabBoundsSpec? Bounds { get; init; }
    public PrefabVisualSpec? Visual { get; init; }
    public List<PrefabVisualEffectSpec> Effects { get; init; } = [];
    public PrefabLightSpec? Light { get; init; }
    public PrefabIOSpec? Io { get; init; }
    public List<PrefabVoxelEntry> Voxels { get; init; } = [];
    public ScriptSpec? Script { get; init; }
    public EntityAffordances? Affordances { get; init; }
    public PrefabAiSpec? Ai { get; init; }
    public PrefabAnimationSpec? Animation { get; init; }
    public Dictionary<string, string>? Clothing { get; init; }
    public Dictionary<string, PrefabEquipmentSlotSpec>? Equipment { get; init; }

    public bool IsEntityPrefab => string.Equals(Kind?.Trim(), "entity", StringComparison.OrdinalIgnoreCase)
                               || IsGridPrefab;
    public bool IsGridPrefab => string.Equals(Kind?.Trim(), "grid", StringComparison.OrdinalIgnoreCase);
    public bool EffectiveEnforceConnectivity => EnforceConnectivity ?? IsGridPrefab;
    public CompiledScriptBinding? CompiledScript { get; internal set; }
}

/// <summary>
/// Central orthogonal registry for Blocks, Resources, Covers, Effects, and Prefabs loaded from Assets VFS.
/// </summary>
public sealed class WorldContentRegistry
{
    private static readonly Logger _logger = new("Content");
    private readonly Dictionary<string, BlockDefinition> _blocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ResourceDefinition> _resources = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CoverDefinition> _covers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, EffectDefinition> _effects = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PrefabDefinition> _prefabs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SituationDefinition> _situations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DialoguePoolDefinition> _dialoguePools = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, BlockDefinition> Blocks => _blocks;
    public IReadOnlyDictionary<string, ResourceDefinition> Resources => _resources;
    public IReadOnlyDictionary<string, CoverDefinition> Covers => _covers;
    public IReadOnlyDictionary<string, EffectDefinition> Effects => _effects;
    public IReadOnlyDictionary<string, PrefabDefinition> Prefabs => _prefabs;
    public IReadOnlyDictionary<string, SituationDefinition> Situations => _situations;
    public IReadOnlyDictionary<string, DialoguePoolDefinition> DialoguePools => _dialoguePools;

    public static WorldContentRegistry LoadFromAssetsVfs(LuaState? lua = null)
    {
        var registry = new WorldContentRegistry();
        registry.LoadFolder("Blocks", registry._blocks, static d => d.Id, lua, "block");
        registry.LoadFolder("Resources", registry._resources, static d => d.Id, lua, "resource");
        registry.LoadFolder("Covers", registry._covers, static d => d.Id, lua, "cover");
        registry.LoadFolder("Effects", registry._effects, static d => d.Id, lua, "effect");
        registry.LoadFolder("Prefabs", registry._prefabs, static d => d.Id, lua, "prefab");
        registry.LoadFolder("Characters/Prefabs", registry._prefabs, static d => d.Id, lua, "character prefab");
        registry.LoadAiCatalogs();
        return registry;
    }

    public bool TryGetBlock(string? id, out BlockDefinition def)
    {
        if (!string.IsNullOrWhiteSpace(id) && _blocks.TryGetValue(id.Trim(), out def!))
            return true;
        def = null!;
        return false;
    }

    public bool TryGetResource(string? id, out ResourceDefinition def)
    {
        if (!string.IsNullOrWhiteSpace(id) && _resources.TryGetValue(id.Trim(), out def!))
            return true;
        def = null!;
        return false;
    }

    public bool TryGetCover(string? id, out CoverDefinition def)
    {
        if (!string.IsNullOrWhiteSpace(id) && _covers.TryGetValue(id.Trim(), out def!))
            return true;
        def = null!;
        return false;
    }

    public bool TryGetEffect(string? id, out EffectDefinition def)
    {
        if (!string.IsNullOrWhiteSpace(id) && _effects.TryGetValue(id.Trim(), out def!))
            return true;
        def = null!;
        return false;
    }

    public bool TryGetPrefab(string? id, out PrefabDefinition def)
    {
        if (!string.IsNullOrWhiteSpace(id) && _prefabs.TryGetValue(id.Trim(), out def!))
            return true;
        def = null!;
        return false;
    }

    public VoxelOpacity ResolveOpacity(string? blockId)
        => TryGetBlock(blockId, out var b) ? b.ParsedOpacity : VoxelOpacity.Opaque;

    public int ResolveLightEmission(string? blockId)
    {
        if (!TryGetBlock(blockId, out var b))
            return 0;
        if (b.LightEmission > 0)
            return Math.Clamp(b.LightEmission, 0, 15);
        return b.Emissive ? 12 : 0;
    }

    public SurfaceFeatherMode ResolveSurfaceFeather(string? blockId, string? resourceId, string? coverId)
    {
        // Exposed ore veins always stay crisp
        if (!string.IsNullOrWhiteSpace(resourceId))
            return SurfaceFeatherMode.None;
        if (!string.IsNullOrWhiteSpace(coverId) && TryGetCover(coverId, out var cover))
            return cover.ParsedFeather;
        if (!string.IsNullOrWhiteSpace(blockId) && TryGetBlock(blockId, out var block))
            return block.ParsedFeather;
        return SurfaceFeatherMode.Short;
    }

    public bool AllowsBiomeBlend(string? blockId, string? resourceId, string? coverId)
    {
        if (!string.IsNullOrWhiteSpace(resourceId))
            return false;
        if (!string.IsNullOrWhiteSpace(coverId) && TryGetCover(coverId, out var cover))
            return cover.BiomeBlend;
        if (!string.IsNullOrWhiteSpace(blockId) && TryGetBlock(blockId, out var block))
            return block.BiomeBlend;
        return false;
    }

    public SurfaceFeatherMode ResolveSurfaceFeatherFromMaterialKey(string? materialKey)
    {
        if (string.IsNullOrWhiteSpace(materialKey))
            return SurfaceFeatherMode.None;
        if (LayeredTextureCompositor.TryParseKey(materialKey, out var blockId, out var resourceId, out var coverId, out _, out _))
            return ResolveSurfaceFeather(blockId, resourceId, coverId);
        return ResolveSurfaceFeather(materialKey, null, null);
    }

    public bool AllowsBiomeBlendFromMaterialKey(string? materialKey)
    {
        if (string.IsNullOrWhiteSpace(materialKey))
            return false;
        if (LayeredTextureCompositor.TryParseKey(materialKey, out var blockId, out var resourceId, out var coverId, out _, out _))
            return AllowsBiomeBlend(blockId, resourceId, coverId);
        return AllowsBiomeBlend(materialKey, null, null);
    }

    public bool IsOpaqueBlock(string? blockId)
        => ResolveOpacity(blockId) == VoxelOpacity.Opaque;

    public bool IsTranslucentBlock(string? blockId)
        => ResolveOpacity(blockId) == VoxelOpacity.Translucent;

    /// <summary>
    /// Returns true if any content layer on the voxel has a compiled 'on_update' handler
    /// or declares a fluid/simulation behavior. Outputs the minimum configured interval in seconds.
    /// </summary>
    public bool HasVoxelUpdateHandler(
        string? blockId,
        string? resourceId,
        string? coverId,
        string? effectId,
        out float defaultInterval,
        string? submergedFluidId = null)
    {
        bool found = false;
        float minInterval = float.MaxValue;

        static void Consider(VoxelSimulationSpec? sim, CompiledScriptBinding? script, bool isFluid, ref bool found, ref float minInterval)
        {
            if ((script is not null && script.HasEvent("on_update")) || sim is not null || isFluid)
            {
                found = true;
                float interval = sim is not null && sim.Interval > 0f ? sim.Interval : 0.14f;
                if (interval < minInterval)
                    minInterval = interval;
            }
        }

        if (TryGetBlock(blockId, out var b))
            Consider(b.Simulation, b.CompiledScript, b.IsFluid, ref found, ref minInterval);
        if (!string.IsNullOrWhiteSpace(submergedFluidId) && TryGetBlock(submergedFluidId, out var sf))
            Consider(sf.Simulation, sf.CompiledScript, sf.IsFluid, ref found, ref minInterval);
        if (TryGetResource(resourceId, out var r))
            Consider(r.Simulation, r.CompiledScript, false, ref found, ref minInterval);
        if (TryGetCover(coverId, out var c))
            Consider(c.Simulation, c.CompiledScript, false, ref found, ref minInterval);
        if (TryGetEffect(effectId, out var e))
            Consider(e.Simulation, e.CompiledScript, false, ref found, ref minInterval);

        defaultInterval = found ? minInterval : 0.14f;
        return found;
    }

    /// <summary>
    /// Returns true if any layer on the voxel declares chunk-load discovery ('on_load' or 'on_load_exposed',
    /// or fluid blocks by default). Sets <paramref name="requireExposed"/> to false if any layer
    /// requests unconditional 'on_load', or true if only 'on_load_exposed' applies.
    /// </summary>
    public bool HasOnLoadDiscovery(
        string? blockId,
        string? resourceId,
        string? coverId,
        string? effectId,
        out bool requireExposed,
        string? submergedFluidId = null)
    {
        bool any = false;
        bool unconditional = false;

        static void Check(VoxelSimulationSpec? sim, bool isFluid, ref bool any, ref bool unconditional)
        {
            if (sim is not null)
            {
                if (sim.HasActivation("on_load"))
                {
                    any = true;
                    unconditional = true;
                }
                else if (sim.HasActivation("on_load_exposed"))
                {
                    any = true;
                }
            }
            else if (isFluid)
            {
                // Backwards-compatible default for fluid blocks without an explicit simulation block
                any = true;
            }
        }

        if (TryGetBlock(blockId, out var b))
            Check(b.Simulation, b.IsFluid, ref any, ref unconditional);
        if (!string.IsNullOrWhiteSpace(submergedFluidId) && TryGetBlock(submergedFluidId, out var sf))
            Check(sf.Simulation, sf.IsFluid, ref any, ref unconditional);
        if (TryGetResource(resourceId, out var r))
            Check(r.Simulation, false, ref any, ref unconditional);
        if (TryGetCover(coverId, out var c))
            Check(c.Simulation, false, ref any, ref unconditional);
        if (TryGetEffect(effectId, out var e))
            Check(e.Simulation, false, ref any, ref unconditional);

        requireExposed = any && !unconditional;
        return any;
    }

    /// <summary>
    /// Returns true if any layer on the voxel should be woken when an adjacent voxel changes.
    /// </summary>
    public bool HasNeighborActivation(
        string? blockId,
        string? resourceId,
        string? coverId,
        string? effectId,
        string? submergedFluidId = null)
    {
        static bool Check(VoxelSimulationSpec? sim, CompiledScriptBinding? script, bool isFluid)
        {
            if (sim is not null)
                return sim.HasActivation("on_neighbor_changed");
            return isFluid || (script is not null && script.HasEvent("on_update"));
        }

        if (TryGetBlock(blockId, out var b) && Check(b.Simulation, b.CompiledScript, b.IsFluid))
            return true;
        if (!string.IsNullOrWhiteSpace(submergedFluidId) && TryGetBlock(submergedFluidId, out var sf) && Check(sf.Simulation, sf.CompiledScript, sf.IsFluid))
            return true;
        if (TryGetResource(resourceId, out var r) && Check(r.Simulation, r.CompiledScript, false))
            return true;
        if (TryGetCover(coverId, out var c) && Check(c.Simulation, c.CompiledScript, false))
            return true;
        if (TryGetEffect(effectId, out var e) && Check(e.Simulation, e.CompiledScript, false))
            return true;

        return false;
    }

    /// <summary>
    /// Dispatches a lifecycle event across Block -> Resource -> Cover -> Effect in order.
    /// Stops early if a handler sets ctx.Cancel = true.
    /// </summary>
    public bool DispatchVoxelEvent(string eventName, ScriptEventContext context)
    {
        if (context is null || string.IsNullOrWhiteSpace(eventName))
            return false;

        bool invokedAny = false;

        if (TryGetBlock(context.BlockId, out var block) && block.CompiledScript is not null)
        {
            invokedAny |= block.CompiledScript.TryInvoke(eventName, context);
            if (context.Cancel) return invokedAny;
        }

        if (TryGetResource(context.ResourceId, out var res) && res.CompiledScript is not null)
        {
            invokedAny |= res.CompiledScript.TryInvoke(eventName, context);
            if (context.Cancel) return invokedAny;
        }

        if (TryGetCover(context.CoverId, out var cov) && cov.CompiledScript is not null)
        {
            invokedAny |= cov.CompiledScript.TryInvoke(eventName, context);
            if (context.Cancel) return invokedAny;
        }

        if (TryGetEffect(context.EffectId, out var fx) && fx.CompiledScript is not null)
        {
            invokedAny |= fx.CompiledScript.TryInvoke(eventName, context);
        }

        return invokedAny;
    }

    public void RegisterBlock(BlockDefinition def, LuaState? lua = null)
    {
        if (def is null || string.IsNullOrWhiteSpace(def.Id)) return;
        string key = def.Id.Trim();
        _blocks[key] = def;
        if (lua is not null && def.Script is not null)
            def.CompiledScript = CompiledScriptBinding.TryCompile(lua, $"block_{key}", def.Script);
    }

    public void RegisterResource(ResourceDefinition def, LuaState? lua = null)
    {
        if (def is null || string.IsNullOrWhiteSpace(def.Id)) return;
        string key = def.Id.Trim();
        _resources[key] = def;
        if (lua is not null && def.Script is not null)
            def.CompiledScript = CompiledScriptBinding.TryCompile(lua, $"resource_{key}", def.Script);
    }

    public void RegisterCover(CoverDefinition def, LuaState? lua = null)
    {
        if (def is null || string.IsNullOrWhiteSpace(def.Id)) return;
        string key = def.Id.Trim();
        _covers[key] = def;
        if (lua is not null && def.Script is not null)
            def.CompiledScript = CompiledScriptBinding.TryCompile(lua, $"cover_{key}", def.Script);
    }

    public void RegisterEffect(EffectDefinition def, LuaState? lua = null)
    {
        if (def is null || string.IsNullOrWhiteSpace(def.Id)) return;
        string key = def.Id.Trim();
        _effects[key] = def;
        if (lua is not null && def.Script is not null)
            def.CompiledScript = CompiledScriptBinding.TryCompile(lua, $"effect_{key}", def.Script);
    }

    public void RegisterSituation(SituationDefinition def)
    {
        if (def is null || string.IsNullOrWhiteSpace(def.Id)) return;
        _situations[def.Id.Trim()] = def;
    }

    public void RegisterDialoguePool(DialoguePoolDefinition def)
    {
        if (def is null || string.IsNullOrWhiteSpace(def.Id)) return;
        _dialoguePools[def.Id.Trim()] = def;
    }

    private void LoadAiCatalogs()
    {
        foreach (var file in AssetLoader.List("AI/Situations"))
        {
            if (!IsYamlFile(file)) continue;
            try
            {
                var bundle = AssetLoader.LoadYaml<SituationCatalogFile>(file);
                if (bundle?.Situations is { Count: > 0 })
                {
                    for (int i = 0; i < bundle.Situations.Count; i++)
                        RegisterSituation(bundle.Situations[i]);
                    continue;
                }
                var single = AssetLoader.LoadYaml<SituationDefinition>(file);
                if (single is not null && !string.IsNullOrWhiteSpace(single.Id))
                    RegisterSituation(single);
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Failed to load AI situation file '{file}': {ex.Message}");
                continue;
            }
        }

        foreach (var file in AssetLoader.List("AI/Dialogue"))
        {
            if (!IsYamlFile(file)) continue;
            try
            {
                var bundle = AssetLoader.LoadYaml<DialogueCatalogFile>(file);
                if (bundle?.Pools is { Count: > 0 })
                {
                    for (int i = 0; i < bundle.Pools.Count; i++)
                        RegisterDialoguePool(bundle.Pools[i]);
                    continue;
                }
                var single = AssetLoader.LoadYaml<DialoguePoolDefinition>(file);
                if (single is not null && !string.IsNullOrWhiteSpace(single.Id))
                    RegisterDialoguePool(single);
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Failed to load AI dialogue pool file '{file}': {ex.Message}");
                continue;
            }
        }
    }

    private static bool IsYamlFile(string path)
        => path.EndsWith(".yml", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase);

    public void RegisterPrefab(PrefabDefinition def, LuaState? lua = null)
    {
        if (def is null || string.IsNullOrWhiteSpace(def.Id)) return;
        string key = def.Id.Trim();
        _prefabs[key] = def;
        if (lua is not null && def.Script is not null)
            def.CompiledScript = CompiledScriptBinding.TryCompile(lua, $"prefab_{key}", def.Script);
    }

    private void LoadFolder<T>(
        string folder,
        Dictionary<string, T> target,
        Func<T, string> getId,
        LuaState? lua,
        string scriptPrefix) where T : class
    {
        var files = AssetLoader.List(folder)
            .Where(static f => f.EndsWith(".yml", StringComparison.OrdinalIgnoreCase)
                             || f.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(static f => f, StringComparer.Ordinal)
            .ToArray();

        for (int i = 0; i < files.Length; i++)
        {
            var file = files[i];
            T? loaded;
            try
            {
                loaded = AssetLoader.LoadYaml<T>(file);
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Failed to load {scriptPrefix} definition '{file}': {ex.Message}");
                continue;
            }

            if (loaded is null)
                continue;

            string id = getId(loaded);
            if (string.IsNullOrWhiteSpace(id))
                id = Path.GetFileNameWithoutExtension(file);
            id = id.Trim();
            if (string.IsNullOrWhiteSpace(id))
                continue;

            target[id] = loaded;

            if (lua is not null)
            {
                switch (loaded)
                {
                    case BlockDefinition b when b.Script is not null:
                        b.CompiledScript = CompiledScriptBinding.TryCompile(lua, $"{scriptPrefix}_{id}", b.Script);
                        break;
                    case ResourceDefinition r when r.Script is not null:
                        r.CompiledScript = CompiledScriptBinding.TryCompile(lua, $"{scriptPrefix}_{id}", r.Script);
                        break;
                    case CoverDefinition c when c.Script is not null:
                        c.CompiledScript = CompiledScriptBinding.TryCompile(lua, $"{scriptPrefix}_{id}", c.Script);
                        break;
                    case EffectDefinition e when e.Script is not null:
                        e.CompiledScript = CompiledScriptBinding.TryCompile(lua, $"{scriptPrefix}_{id}", e.Script);
                        break;
                    case PrefabDefinition p when p.Script is not null:
                        p.CompiledScript = CompiledScriptBinding.TryCompile(lua, $"{scriptPrefix}_{id}", p.Script);
                        break;
                }
            }
        }
    }
}
