using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using LunarRay.Core.Mesher;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;

namespace LunarRay.Core.Materials;

public sealed record BlockLookup(SurfaceOpacity Opacity, SurfaceFeatherMode Feather, bool BiomeBlend, bool IsFluid);
public sealed record CoverLookup(SurfaceFeatherMode Feather, bool BiomeBlend, float FoliageDensity, int FoliageCount,
    IReadOnlyList<FoliageScatterSpec> Foliage);

public sealed class CapturedSurfaceContent : ISurfaceContent
{
    private readonly IReadOnlyDictionary<string, BlockLookup> _blocks;
    private readonly IReadOnlyDictionary<string, CoverLookup> _covers;
    private readonly bool _hasRegistry;
    private readonly IBiomeProvider? _biomeProvider;
    private readonly IReadOnlyDictionary<string, BiomeAssetDefinition>? _biomeCatalog;
    public int WorldSeed { get; }
    public int CapturedWorldHeight { get; }
    public float CapturedSeaLevel { get; }

    internal CapturedSurfaceContent(
        IEnumerable<KeyValuePair<string, BlockLookup>>? blocks,
        IEnumerable<KeyValuePair<string, CoverLookup>>? covers,
        IBiomeProvider? biomeProvider,
        IReadOnlyDictionary<string, BiomeAssetDefinition>? biomeCatalog,
        int worldSeed,
        int capturedWorldHeight,
        float capturedSeaLevel)
    {
        _blocks = blocks is null
            ? new Dictionary<string, BlockLookup>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, BlockLookup>(blocks, StringComparer.OrdinalIgnoreCase);
        _covers = covers is null
            ? new Dictionary<string, CoverLookup>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, CoverLookup>(covers, StringComparer.OrdinalIgnoreCase);
        _hasRegistry = blocks is not null;
        _biomeProvider = biomeProvider;
        _biomeCatalog = biomeCatalog;
        WorldSeed = worldSeed;
        CapturedWorldHeight = capturedWorldHeight;
        CapturedSeaLevel = capturedSeaLevel;
    }

    private BlockLookup? FindBlock(string? id)
        => !string.IsNullOrWhiteSpace(id) && _blocks.TryGetValue(id.Trim(), out var b) ? b : null;
    private CoverLookup? FindCover(string? id)
        => !string.IsNullOrWhiteSpace(id) && _covers.TryGetValue(id.Trim(), out var c) ? c : null;

    public BlockSurface Block(string? id)
    {
        var b = FindBlock(id);
        return new BlockSurface(b?.Opacity ?? SurfaceOpacity.Opaque, b?.IsFluid ?? false);
    }

    public SurfaceFeather Feather(string? block, string? resource, string? cover)
    {
        if (!string.IsNullOrWhiteSpace(resource))
            return SurfaceFeather.None;
        var c = FindCover(cover);
        if (c is not null)
            return (SurfaceFeather)c.Feather;
        var b = FindBlock(block);
        if (b is not null)
            return (SurfaceFeather)b.Feather;
        return _hasRegistry ? SurfaceFeather.Short : SurfaceFeather.None;
    }

    public bool AllowsBiomeBlend(string? block, string? resource, string? cover)
    {
        if (!string.IsNullOrWhiteSpace(resource))
            return false;
        var c = FindCover(cover);
        if (c is not null)
            return c.BiomeBlend;
        var b = FindBlock(block);
        if (b is not null)
            return b.BiomeBlend;
        return false;
    }

    public float FoliageDensity(string? cover)
    {
        var c = FindCover(cover);
        return c is not null && c.FoliageCount > 0 ? c.FoliageDensity : 0f;
    }

    public BiomeSurfaceBlend? SampleBiome(Vector3 worldPosition)
    {
        if (_biomeProvider is not IBiomeWeightProvider || _biomeCatalog is null || _biomeCatalog.Count == 0)
            return null;

        var sample = OctreeBiomeTerrainGenerator.SampleSecondaryBiomeSurface(
            _biomeProvider, _biomeCatalog, worldPosition.X, worldPosition.Y, worldPosition.Z, 0f, WorldSeed, CapturedSeaLevel, CapturedWorldHeight);
        if (sample.BlendWeight <= 0.004f || string.IsNullOrWhiteSpace(sample.SecondaryTopMaterialKey))
            return null;
        if (!LayeredMaterialKey.TryParse(sample.SecondaryTopMaterialKey, out var block, out var resource,
                out var cover, out var effect, out var face))
            return null;

        static string? Clean(string value) => string.IsNullOrWhiteSpace(value) ? null : value;
        string? blockId = Clean(block);
        string? resourceId = Clean(resource);
        string? coverId = Clean(cover);
        var opacity = Block(blockId).Opacity;
        var feather = Feather(blockId, resourceId, coverId);
        bool biomeBlend = AllowsBiomeBlend(blockId, resourceId, coverId);
        return new BiomeSurfaceBlend(
            new SurfaceMaterial(blockId ?? string.Empty, resourceId, coverId, Clean(effect), face, opacity, feather, biomeBlend),
            sample.BlendWeight);
    }

    public float WaterRecess => OctreeBiomeTerrainGenerator.WaterSurfaceRecess;
}

public sealed class SurfaceContentContext
{
    public ISurfaceContent Content { get; }
    public string ContentFingerprint { get; }

    private readonly Func<string> _currentFingerprint;

    private SurfaceContentContext(
        CapturedSurfaceContent content,
        string contentFingerprint,
        Func<string> currentFingerprint)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (string.IsNullOrWhiteSpace(contentFingerprint))
            throw new ArgumentException("Content fingerprint is required.", nameof(contentFingerprint));
        ArgumentNullException.ThrowIfNull(currentFingerprint);
        Content = content;
        ContentFingerprint = contentFingerprint.Trim();
        _currentFingerprint = currentFingerprint;
    }

    /// <summary>
    /// Captures on the owner thread. Callers must serialize registry, catalog and world-scale
    /// mutations with capture and publication validation. Fingerprint comparisons detect changes
    /// during capture but cannot make concurrent collection mutation safe or detect an ABA change.
    /// </summary>
    public static SurfaceContentContext Capture(
        WorldContentRegistry? registry,
        IBiomeProvider? biomeProvider,
        IReadOnlyDictionary<string, BiomeAssetDefinition>? biomeCatalog,
        int worldSeed)
    {
        if (biomeProvider is not null && biomeProvider is not OrganicBiomeProvider
            && biomeProvider is not RegionGridBiomeProvider
            && biomeProvider is not SimpleNoiseBiomeProvider
            && biomeProvider is not NoOpBiomeProvider)
        {
            throw new ArgumentException("Only built-in immutable biome providers may be captured.",
                nameof(biomeProvider));
        }

        int worldHeight = OctreeBiomeTerrainGenerator.WorldHeight;
        float seaLevel = OctreeBiomeTerrainGenerator.SeaLevel;
        string fingerprint = ComputeFingerprint(registry, biomeProvider, biomeCatalog, worldSeed, worldHeight, seaLevel);

        // Frozen projections (once per context, not per mesh).
        var blocks = registry?.Blocks.Select(kv => new KeyValuePair<string, BlockLookup>(
            kv.Key, new BlockLookup((SurfaceOpacity)kv.Value.ParsedOpacity, kv.Value.ParsedFeather, kv.Value.BiomeBlend, kv.Value.IsFluid))).ToList();
        var covers = registry?.Covers.Select(kv => new KeyValuePair<string, CoverLookup>(
            kv.Key, new CoverLookup(kv.Value.ParsedFeather, kv.Value.BiomeBlend, kv.Value.FoliageDensity, kv.Value.Foliage.Count,
                CaptureFoliage(kv.Value)))).ToList();

        var comparer = CatalogComparer(biomeCatalog);
        var catalogSnapshot = biomeCatalog is null ? null : biomeCatalog.ToDictionary(
            kv => kv.Key, kv => CloneBiome(kv.Value), comparer);

        var content = new CapturedSurfaceContent(blocks, covers, biomeProvider, catalogSnapshot, worldSeed, worldHeight, seaLevel);
        string capturedFingerprint = FingerprintProjection(blocks, covers, biomeProvider, catalogSnapshot, worldSeed, worldHeight, seaLevel);
        if (!string.Equals(fingerprint, capturedFingerprint, StringComparison.Ordinal)
            || !string.Equals(fingerprint, ComputeFingerprint(registry, biomeProvider, biomeCatalog, worldSeed,
                OctreeBiomeTerrainGenerator.WorldHeight, OctreeBiomeTerrainGenerator.SeaLevel), StringComparison.Ordinal))
            throw new InvalidOperationException("Surface content changed during capture.");
        return new SurfaceContentContext(content, capturedFingerprint, () =>
            ComputeFingerprint(registry, biomeProvider, biomeCatalog, worldSeed,
                OctreeBiomeTerrainGenerator.WorldHeight, OctreeBiomeTerrainGenerator.SeaLevel));
    }

    private static IEqualityComparer<string> CatalogComparer(IReadOnlyDictionary<string, BiomeAssetDefinition>? catalog)
    {
        if (catalog is null) return StringComparer.Ordinal;
        if (catalog is not Dictionary<string, BiomeAssetDefinition> dictionary
            || (dictionary.Comparer != StringComparer.Ordinal && dictionary.Comparer != StringComparer.OrdinalIgnoreCase
                && dictionary.Comparer != EqualityComparer<string>.Default))
            throw new ArgumentException("Unsupported biome catalog comparer.", nameof(catalog));
        if (catalog.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != catalog.Count)
            throw new ArgumentException("Biome names must be unique ignoring case.", nameof(catalog));
        return dictionary.Comparer;
    }

    private static BiomeAssetDefinition CloneBiome(BiomeAssetDefinition d) => new()
    {
        Name = d.Name,
        Category = d.Category,
        Material = d.Material,
        RelativeToSeaLevel = d.RelativeToSeaLevel,
        Terrain = d.Terrain,
        MacroGridSize = d.MacroGridSize,
        BiomeRegionWorldSize = d.BiomeRegionWorldSize,
        MacroSmoothPasses = d.MacroSmoothPasses,
        MacroWarpStrength = d.MacroWarpStrength,
        TemplateScatterCount = d.TemplateScatterCount,
        TemplateCategories = d.TemplateCategories?.ToList() ?? new(),
        Templates = d.Templates?.ToList() ?? new(),
        StampCategories = d.StampCategories?.ToList() ?? new(),
        Stamps = d.Stamps?.ToList() ?? new(),
        SymbolHeights = d.SymbolHeights is null ? new(StringComparer.Ordinal) : new(d.SymbolHeights, StringComparer.Ordinal),
        Rules = d.Rules?.ToList() ?? new(),
        SurfaceLayers = d.SurfaceLayers?.Select(CloneLayer).ToList() ?? new(),
        Props = d.Props?.ToList() ?? new(),
        Caves = d.Caves,
    };

    private static BiomeSurfaceLayerDefinition CloneLayer(BiomeSurfaceLayerDefinition l) => new()
    {
        Block = l.Block,
        Cover = l.Cover,
        MinHeight = l.MinHeight,
        MaxHeight = l.MaxHeight,
        MinSlope = l.MinSlope,
        MaxSlope = l.MaxSlope,
        NoiseMin = l.NoiseMin,
        NoiseMax = l.NoiseMax,
        NoiseScale = l.NoiseScale,
        NoiseJitter = l.NoiseJitter,
        StrataBlocks = l.StrataBlocks?.ToList() ?? new(),
        AllowOres = l.AllowOres,
    };

    public bool IsCurrent() => string.Equals(ContentFingerprint, _currentFingerprint(), StringComparison.Ordinal);

    public void Validate()
    {
        if (!IsCurrent())
            throw new InvalidOperationException("Surface content fingerprint is stale.");
    }

    /// <summary>
    /// Canonical, immutable projection of one cover's foliage entries. The renderer freezes the
    /// same shape (texture string plus weight and scale) for its workers, so a change here is
    /// exactly a change the cached products cannot reuse.
    /// </summary>
    private static IReadOnlyList<FoliageScatterSpec> CaptureFoliage(CoverDefinition cover)
    {
        if (cover.Foliage.Count == 0) return Array.Empty<FoliageScatterSpec>();
        var entries = new List<FoliageScatterSpec>(cover.Foliage.Count);
        foreach (var entry in cover.Foliage)
        {
            string? texture = entry.ResolveTexture();
            if (string.IsNullOrWhiteSpace(texture)) continue;
            entries.Add(new FoliageScatterSpec(texture.Trim(), entry.Weight, entry.MinScale, entry.MaxScale));
        }
        return entries;
    }

    public bool IsValid() => IsCurrent();

    public string GetCurrentFingerprint() => _currentFingerprint();

    public static string ComputeFingerprint(
        WorldContentRegistry? registry,
        IBiomeProvider? biomeProvider,
        IReadOnlyDictionary<string, BiomeAssetDefinition>? biomeCatalog,
        int worldSeed,
        int worldHeight,
        float seaLevel)
    {
        var blocks = registry?.Blocks.Select(kv => new KeyValuePair<string, BlockLookup>(
            kv.Key, new BlockLookup((SurfaceOpacity)kv.Value.ParsedOpacity, kv.Value.ParsedFeather, kv.Value.BiomeBlend, kv.Value.IsFluid))).ToList();
        var covers = registry?.Covers.Select(kv => new KeyValuePair<string, CoverLookup>(
            kv.Key, new CoverLookup(kv.Value.ParsedFeather, kv.Value.BiomeBlend, kv.Value.FoliageDensity, kv.Value.Foliage.Count,
                CaptureFoliage(kv.Value)))).ToList();
        return FingerprintProjection(blocks, covers, biomeProvider, biomeCatalog, worldSeed, worldHeight, seaLevel);
    }

    private static string FingerprintProjection(
        IReadOnlyCollection<KeyValuePair<string, BlockLookup>>? blocks,
        IReadOnlyCollection<KeyValuePair<string, CoverLookup>>? covers,
        IBiomeProvider? biomeProvider, IReadOnlyDictionary<string, BiomeAssetDefinition>? biomeCatalog,
        int worldSeed, int worldHeight, float seaLevel)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write("surface-content-v3");
        w.Write(worldHeight);
        w.Write(seaLevel);
        w.Write(worldSeed);

        w.Write(blocks is not null);
        if (blocks is not null)
        {
            w.Write(blocks.Count);
            foreach (var kv in blocks.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                var b = kv.Value;
                w.Write(kv.Key); w.Write((int)b.Opacity); w.Write((int)b.Feather);
                w.Write(b.BiomeBlend); w.Write(b.IsFluid);
            }
            w.Write(covers!.Count);
            foreach (var kv in covers.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                var c = kv.Value;
                w.Write(kv.Key); w.Write((int)c.Feather);
                w.Write(c.BiomeBlend); w.Write(c.FoliageDensity); w.Write(c.FoliageCount);
                // Entry contents, not just the count: editing a texture, weight or scale must
                // change the fingerprint or the renderer keeps its stale capture.
                foreach (var entry in c.Foliage)
                {
                    w.Write(entry.Texture);
                    w.Write(entry.Weight);
                    w.Write(entry.MinScale);
                    w.Write(entry.MaxScale);
                }
            }
        }

        if (biomeProvider is null)
            w.Write("<none>");
        else if (biomeProvider is OrganicBiomeProvider organic)
        {
            w.Write("Organic");
            w.Write(organic.Biomes.Count);
            foreach (var b in organic.Biomes) w.Write(b);
            w.Write(organic.Seed);
            w.Write(organic.CellSize);
            w.Write(organic.WarpAmplitude);
            w.Write(organic.BlendSharpness);
        }
        else if (biomeProvider is RegionGridBiomeProvider region)
        {
            w.Write("RegionGrid"); w.Write(region.RegionSize);
        }
        else if (biomeProvider is SimpleNoiseBiomeProvider simple)
        {
            w.Write("SimpleNoise"); w.Write(simple.Frequency);
        }
        else if (biomeProvider is NoOpBiomeProvider)
        {
            w.Write("NoOp");
        }

        if (biomeCatalog is null)
            w.Write("<null>");
        else
        {
            w.Write(ReferenceEquals(CatalogComparer(biomeCatalog), StringComparer.OrdinalIgnoreCase));
            w.Write(biomeCatalog.Count);
            foreach (var kv in biomeCatalog.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                var d = kv.Value;
                w.Write("BC"); w.Write(kv.Key); w.Write(d.Category); w.Write(d.Material);
                w.Write(d.RelativeToSeaLevel); w.Write(d.MacroGridSize); w.Write(d.BiomeRegionWorldSize);
                w.Write(d.MacroSmoothPasses); w.Write(d.MacroWarpStrength); w.Write(d.TemplateScatterCount);
                w.Write(d.SurfaceLayers.Count); w.Write(d.Props.Count); w.Write(d.Rules.Count);
                foreach (var layer in d.SurfaceLayers)
                {
                    w.Write(layer.Block ?? string.Empty); w.Write(layer.Cover ?? string.Empty);
                    WriteNullable(w, layer.MinHeight);
                    WriteNullable(w, layer.MaxHeight);
                    WriteNullable(w, layer.MinSlope);
                    WriteNullable(w, layer.MaxSlope);
                    WriteNullable(w, layer.NoiseMin);
                    WriteNullable(w, layer.NoiseMax);
                    w.Write(layer.NoiseScale); w.Write(layer.NoiseJitter);
                    w.Write(layer.StrataBlocks.Count);
                    foreach (var s in layer.StrataBlocks) w.Write(s);
                    w.Write(layer.AllowOres);
                }
            }
        }

        w.Flush();
        byte[] hash = SHA256.HashData(ms.ToArray());
        return Convert.ToHexString(hash);
    }

    private static void WriteNullable(BinaryWriter writer, float? value)
    {
        writer.Write(value.HasValue);
        if (value.HasValue) writer.Write(value.Value);
    }
}
