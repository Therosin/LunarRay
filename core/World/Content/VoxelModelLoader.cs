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
using System.Numerics;
using LunarRay.Assets;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;
using LunarRay.Core.Mesher;
using LunarRay.Core.Renderer;

namespace LunarRay.Core.World.Content;

public sealed class VoxelModelLayerYaml
{
    public string? Name { get; init; }
    public int[]? Gridsize { get; init; }
    public string? Content { get; init; }
}

public sealed class VoxelModelYaml
{
    public int[]? Gridsize { get; init; }
    public Dictionary<int, string?>? Brushes { get; init; }
    public Dictionary<string, VoxelModelLayerYaml>? Layers { get; init; }
}

public sealed class VoxelModelLayer
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required int Width { get; init; }
    public required int Depth { get; init; }
    public required int[][] Rows { get; init; }
    public IReadOnlyDictionary<(int X, int Z), Vector3[]>? CornerGeometry { get; init; }
}

public sealed class VoxelModelData
{
    public required int BaseWidth { get; init; }
    public required int BaseDepth { get; init; }
    public required IReadOnlyDictionary<int, string> Brushes { get; init; }
    public required IReadOnlyList<VoxelModelLayer> Layers { get; init; }

    public int Height => Layers.Count;
}

public sealed record BuiltVoxelOctree(
    EditableOctreeWorld World,
    int RootSize,
    int BaseDepth,
    Vector3 ContentMin,
    Vector3 ContentMax,
    int FilledCellCount);

/// <summary>
/// Parses tools/AssetStudio.html multi-resolution layer YAML models and stamps them losslessly
/// into a local EditableOctreeWorld ready for OctreeMesher + TerrainTextureAtlas rendering,
/// local raycasting, and in-game sculpting.
/// </summary>
public static class VoxelModelLoader
{
    private static readonly IDeserializer _yamlDeserializer = new DeserializerBuilder()
        .WithNamingConvention(NullNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    public static VoxelModelData? LoadFromAssetsVfs(string vfsPath)
    {
        if (string.IsNullOrWhiteSpace(vfsPath) || !AssetLoader.Exists(vfsPath))
            return null;

        string yaml = AssetLoader.ReadAllText(vfsPath);
        return ParseYaml(yaml);
    }

    public static VoxelModelData ParseYaml(string yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml))
            throw new FormatException("Voxel model YAML is empty.");

        // AssetStudio uses lowercase 'gridsize'/'brushes' and PascalCase 'Layers'.
        // Deserialize via raw dictionary so key casing (Layers vs layers) is handled flexibly.
        var raw = _yamlDeserializer.Deserialize<Dictionary<object, object?>>(yaml)
            ?? throw new FormatException("Voxel model YAML root must be a mapping.");

        int baseW = 0;
        int baseD = 0;
        if (TryGetIgnoreCase(raw, "gridsize", out var gsObj) && TryParseIntPair(gsObj, out int gw, out int gd))
        {
            baseW = gw;
            baseD = gd;
        }

        var brushes = new Dictionary<int, string>();
        if (TryGetIgnoreCase(raw, "brushes", out var brushesObj) && brushesObj is IDictionary<object, object?> brushDict)
        {
            foreach (var kv in brushDict)
            {
                if (!int.TryParse(kv.Key?.ToString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
                    continue;
                if (id <= 0)
                    continue;
                string? name = kv.Value?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(name) && !string.Equals(name, "null", StringComparison.OrdinalIgnoreCase))
                    brushes[id] = name;
            }
        }

        var layers = new List<VoxelModelLayer>();
        if (!TryGetIgnoreCase(raw, "Layers", out var layersObj) || layersObj is not IDictionary<object, object?> layersDict)
            throw new FormatException("Voxel model YAML must contain a 'Layers' mapping.");

        foreach (var kv in layersDict)
        {
            string layerId = kv.Key?.ToString()?.Trim() ?? $"layer_{layers.Count}";
            if (kv.Value is not IDictionary<object, object?> layerMap)
                continue;

            string layerName = TryGetIgnoreCase(layerMap, "name", out var nObj) && !string.IsNullOrWhiteSpace(nObj?.ToString())
                ? nObj.ToString()!.Trim()
                : layerId;

            int declaredW = 0;
            int declaredD = 0;
            if (TryGetIgnoreCase(layerMap, "gridsize", out var lgsObj) && TryParseIntPair(lgsObj, out int lw, out int ld))
            {
                declaredW = lw;
                declaredD = ld;
            }

            if (!TryGetIgnoreCase(layerMap, "content", out var contentObj) || contentObj is null)
                throw new FormatException($"Layer '{layerName}' is missing 'content'.");

            var rows = ParseLayerContent(contentObj.ToString() ?? string.Empty, declaredW, baseW, layerName);
            int actualD = rows.Length;
            int actualW = actualD > 0 ? rows[0].Length : 0;
            if (actualW <= 0 || actualD <= 0)
                throw new FormatException($"Layer '{layerName}' has empty content.");

            if (declaredW > 0 && declaredD > 0 && (actualW != declaredW || actualD != declaredD))
                throw new FormatException($"Layer '{layerName}' content ({actualW}x{actualD}) does not match declared gridsize [{declaredW}, {declaredD}].");

            if (baseW <= 0 || baseD <= 0)
            {
                baseW = actualW;
                baseD = actualD;
            }

            layers.Add(new VoxelModelLayer
            {
                Id = layerId,
                Name = layerName,
                Width = actualW,
                Depth = actualD,
                Rows = rows,
            });
        }

        if (layers.Count == 0)
            throw new FormatException("Voxel model YAML has no layers.");

        if (TryGetIgnoreCase(raw, "CornerGeometry", out var cornerGeoObj) && cornerGeoObj is not null)
        {
            if (cornerGeoObj is not IDictionary<object, object?> geoLayersDict)
                throw new FormatException("Voxel model 'CornerGeometry' must be a mapping.");

            var layersById = new Dictionary<string, int>(layers.Count, StringComparer.Ordinal);
            for (int i = 0; i < layers.Count; i++)
                layersById[layers[i].Id] = i;

            var seenGeoLayers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var layerKv in geoLayersDict)
            {
                string geoLayerId = layerKv.Key?.ToString()?.Trim() ?? string.Empty;
                if (!layersById.TryGetValue(geoLayerId, out int layerIdx))
                    throw new FormatException($"CornerGeometry references unknown layer '{geoLayerId}'.");
                if (!seenGeoLayers.Add(geoLayerId))
                    throw new FormatException($"Duplicate CornerGeometry entry for layer '{geoLayerId}'.");
                if (layerKv.Value is null)
                    continue;
                if (layerKv.Value is not IDictionary<object, object?> cellsDict)
                    throw new FormatException($"CornerGeometry for layer '{geoLayerId}' must be a mapping of cell coordinates.");

                var targetLayer = layers[layerIdx];
                var cellGeo = ParseLayerCornerGeometry(cellsDict, targetLayer);
                if (cellGeo.Count > 0)
                {
                    layers[layerIdx] = new VoxelModelLayer
                    {
                        Id = targetLayer.Id,
                        Name = targetLayer.Name,
                        Width = targetLayer.Width,
                        Depth = targetLayer.Depth,
                        Rows = targetLayer.Rows,
                        CornerGeometry = cellGeo,
                    };
                }
            }
        }

        return new VoxelModelData
        {
            BaseWidth = baseW,
            BaseDepth = baseD,
            Brushes = brushes,
            Layers = layers,
        };
    }

    /// <summary>
    /// Converts a parsed AssetStudio model into a local EditableOctreeWorld.
    /// Multi-resolution layers (2x / 4x subdivided in X/Z) are mapped losslessly to stacked
    /// sub-voxels at deeper octree depths so full detail is preserved.
    /// </summary>
    public static BuiltVoxelOctree BuildOctree(VoxelModelData model, BrushRegistry brushes, int minRootSize = 1)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(brushes);

        var layerSpans = new (float Y0, float Height)[model.Layers.Count];
        float totalHeight = 0f;
        for (int i = 0; i < model.Layers.Count; i++)
        {
            var l = model.Layers[i];
            float lh = ComputeLayerCellHeight(l.Width, l.Depth, model.BaseWidth, model.BaseDepth);
            layerSpans[i] = (totalHeight, lh);
            totalHeight += lh;
        }

        int maxDim = Math.Max(minRootSize, Math.Max(model.BaseWidth, Math.Max(model.BaseDepth, Math.Max(1, (int)MathF.Ceiling(totalHeight)))));
        int rootSize = NextPowerOfTwo(Math.Max(1, maxDim));
        int baseDepth = BitOperations.Log2((uint)rootSize);

        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        var resolvedCache = new Dictionary<int, BrushSpec>();

        int filledCount = 0;
        var minBound = new Vector3(float.PositiveInfinity);
        var maxBound = new Vector3(float.NegativeInfinity);

        for (int layerIdx = 0; layerIdx < model.Layers.Count; layerIdx++)
        {
            var layer = model.Layers[layerIdx];
            var (y0, lh) = layerSpans[layerIdx];
            float y1 = y0 + lh;
            float cellSpanX = (float)model.BaseWidth / Math.Max(1, layer.Width);
            float cellSpanZ = (float)model.BaseDepth / Math.Max(1, layer.Depth);
            bool layerHasDeformation = layer.CornerGeometry is { Count: > 0 };

            float step;
            int targetDepth;
            if (TryFindCoarsestAlignedLeafSize(cellSpanX, lh, cellSpanZ, y0, rootSize, out float alignedStep, out int depthOffset))
            {
                step = alignedStep;
                targetDepth = Math.Clamp(baseDepth + depthOffset, 0, baseDepth + 3);
            }
            else if (layerHasDeformation)
            {
                throw new FormatException(
                    $"Layer '{layer.Name}' has CornerGeometry with unsupported grid ratio or Y alignment ({layer.Width}x{layer.Depth} at y={y0} for base {model.BaseWidth}x{model.BaseDepth}); deformed layers require power-of-two cell alignment.");
            }
            else
            {
                int factorX = Math.Max(1, (int)MathF.Round((float)layer.Width / Math.Max(1, model.BaseWidth)));
                int factorZ = Math.Max(1, (int)MathF.Round((float)layer.Depth / Math.Max(1, model.BaseDepth)));
                int subFactor = NextPowerOfTwo(Math.Max(factorX, factorZ));
                step = 1f / subFactor;
                targetDepth = baseDepth + BitOperations.Log2((uint)subFactor);
            }

            for (int iz = 0; iz < layer.Depth; iz++)
            {
                var row = layer.Rows[iz];
                for (int ix = 0; ix < layer.Width; ix++)
                {
                    int brushId = row[ix];
                    if (brushId <= 0)
                        continue;

                    if (!resolvedCache.TryGetValue(brushId, out var spec))
                    {
                        string brushName = model.Brushes.TryGetValue(brushId, out var mapped)
                            ? mapped
                            : (brushes.TryGetBySlot(brushId)?.Label ?? "stone");
                        spec = brushes.Resolve(brushName);
                        resolvedCache[brushId] = spec;
                    }

                    float x0 = ix * cellSpanX;
                    float z0 = iz * cellSpanZ;
                    float x1 = (ix + 1) * cellSpanX;
                    float z1 = (iz + 1) * cellSpanZ;

                    // Stamp across the full [x0..x1] x [y0..y1] x [z0..z1] cubic footprint at subDepth
                    // so subdivided layers stay cubic (1/subFactor tall) and coarse/asymmetric layers
                    // fill their entire extent without gaps.
                    Vector3[]? worldCorners = null;
                    if (layer.CornerGeometry is not null && layer.CornerGeometry.TryGetValue((ix, iz), out var studioCorners))
                    {
                        if (brushes.IsFluidBlock(spec.BlockId))
                            throw new FormatException($"Layer '{layer.Name}' fluid cell '{ix},{iz}' cannot have CornerGeometry.");

                        worldCorners = new Vector3[8];
                        for (int k = 0; k < 8; k++)
                        {
                            var sc = studioCorners[k];
                            var cornerPos = new Vector3(
                                x0 + (sc.X * cellSpanX),
                                y0 + (sc.Y * lh),
                                z0 + (sc.Z * cellSpanZ));
                            if (!float.IsFinite(cornerPos.X) || !float.IsFinite(cornerPos.Y) || !float.IsFinite(cornerPos.Z))
                                throw new FormatException($"Layer '{layer.Name}' cell '{ix},{iz}' produced non-finite world corner.");
                            worldCorners[k] = cornerPos;
                            minBound = Vector3.Min(minBound, cornerPos);
                            maxBound = Vector3.Max(maxBound, cornerPos);
                        }
                    }
                    else
                    {
                        minBound = Vector3.Min(minBound, new Vector3(x0, y0, z0));
                        maxBound = Vector3.Max(maxBound, new Vector3(x1, y1, z1));
                    }

                    int maxSubCoord = Math.Max(1, (int)MathF.Round(rootSize / step));
                    int startSubX = Math.Clamp((int)MathF.Floor((x0 / step) + 1e-4f), 0, maxSubCoord - 1);
                    int endSubX = Math.Clamp((int)MathF.Ceiling((x1 / step) - 1e-4f), startSubX + 1, maxSubCoord);
                    int startSubY = Math.Clamp((int)MathF.Floor((y0 / step) + 1e-4f), 0, maxSubCoord - 1);
                    int endSubY = Math.Clamp((int)MathF.Ceiling((y1 / step) - 1e-4f), startSubY + 1, maxSubCoord);
                    int startSubZ = Math.Clamp((int)MathF.Floor((z0 / step) + 1e-4f), 0, maxSubCoord - 1);
                    int endSubZ = Math.Clamp((int)MathF.Ceiling((z1 / step) - 1e-4f), startSubZ + 1, maxSubCoord);

                    for (int sz = startSubZ; sz < endSubZ; sz++)
                    {
                        float sampleZ = Math.Clamp((sz + 0.5f) * step, 0.0001f, rootSize - 0.0001f);
                        for (int sx = startSubX; sx < endSubX; sx++)
                        {
                            float sampleX = Math.Clamp((sx + 0.5f) * step, 0.0001f, rootSize - 0.0001f);
                            for (int sy = startSubY; sy < endSubY; sy++)
                            {
                                float sampleY = Math.Clamp((sy + 0.5f) * step, 0.0001f, rootSize - 0.0001f);
                                var leaf = SetVoxelAtDepth(world.Root, rootSize, targetDepth, sampleX, sampleY, sampleZ, spec);
                                if (worldCorners is not null)
                                {
                                    var subOrigin = new Vector3(sx * step, sy * step, sz * step);
                                    float u0 = Math.Clamp((subOrigin.X - x0) / cellSpanX, 0f, 1f);
                                    float u1 = Math.Clamp((subOrigin.X + step - x0) / cellSpanX, 0f, 1f);
                                    float v0 = Math.Clamp((subOrigin.Y - y0) / lh, 0f, 1f);
                                    float v1 = Math.Clamp((subOrigin.Y + step - y0) / lh, 0f, 1f);
                                    float w0 = Math.Clamp((subOrigin.Z - z0) / cellSpanZ, 0f, 1f);
                                    float w1 = Math.Clamp((subOrigin.Z + step - z0) / cellSpanZ, 0f, 1f);

                                    for (int i = 0; i < 8; i++)
                                    {
                                        int a = i & 1;
                                        int b = (i >> 1) & 1;
                                        int d = (i >> 2) & 1;
                                        Vector3 target = SampleTrilinear(
                                            worldCorners,
                                            a == 0 ? u0 : u1,
                                            b == 0 ? v0 : v1,
                                            d == 0 ? w0 : w1);
                                        Vector3 subDefault = subOrigin + (step * new Vector3(a, b, d));
                                        Vector3 disp = (target - subDefault) / step;
                                        if (!float.IsFinite(disp.X) || !float.IsFinite(disp.Y) || !float.IsFinite(disp.Z))
                                            throw new FormatException($"Layer '{layer.Name}' cell '{ix},{iz}' produced non-finite corner displacement.");
                                        if (disp.LengthSquared() > 1e-12f)
                                            leaf.AddCornerDisplacement((OctreeCorner)(i ^ 2), disp);
                                    }

                                    if (leaf.HasAnyGeometryDeformation)
                                        ValidateDeformedLeaf(leaf, subOrigin, step, layer.Name, ix, iz);
                                }
                                filledCount++;
                            }
                        }
                    }
                }
            }
        }

        CollapseUniformSubtrees(world.Root);

        if (filledCount == 0)
        {
            minBound = Vector3.Zero;
            maxBound = new Vector3(model.BaseWidth, MathF.Max(1f, totalHeight), model.BaseDepth);
        }

        return new BuiltVoxelOctree(world, rootSize, baseDepth, minBound, maxBound, filledCount);
    }

    public static BuiltVoxelOctree BuildFromVoxelEntries(
        IReadOnlyList<PrefabVoxelEntry> voxels,
        BrushRegistry brushes,
        int minRootSize = 1)
    {
        ArgumentNullException.ThrowIfNull(voxels);
        ArgumentNullException.ThrowIfNull(brushes);

        int minX = 0, minY = 0, minZ = 0;
        int maxX = 1, maxY = 1, maxZ = 1;
        if (voxels.Count > 0)
        {
            minX = voxels.Min(static v => v.X);
            minY = voxels.Min(static v => v.Y);
            minZ = voxels.Min(static v => v.Z);
            maxX = voxels.Max(static v => v.X) + 1;
            maxY = voxels.Max(static v => v.Y) + 1;
            maxZ = voxels.Max(static v => v.Z) + 1;
        }

        int spanX = Math.Max(1, maxX - minX);
        int spanY = Math.Max(1, maxY - minY);
        int spanZ = Math.Max(1, maxZ - minZ);
        int rootSize = NextPowerOfTwo(Math.Max(minRootSize, Math.Max(spanX, Math.Max(spanY, spanZ))));
        int baseDepth = BitOperations.Log2((uint)rootSize);

        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        int filled = 0;

        for (int i = 0; i < voxels.Count; i++)
        {
            var v = voxels[i];
            int lx = v.X - minX;
            int ly = v.Y - minY;
            int lz = v.Z - minZ;

            var spec = new BrushSpec(
                SlotId: 0,
                Label: v.Block,
                BlockId: string.IsNullOrWhiteSpace(v.Block) ? "stone" : v.Block.Trim(),
                ResourceId: string.IsNullOrWhiteSpace(v.Resource) ? null : v.Resource.Trim(),
                CoverId: string.IsNullOrWhiteSpace(v.Cover) ? null : v.Cover.Trim());

            SetVoxelAtDepth(world.Root, rootSize, baseDepth, lx + 0.5f, ly + 0.5f, lz + 0.5f, spec);
            filled++;
        }

        CollapseUniformSubtrees(world.Root);

        return new BuiltVoxelOctree(
            world,
            rootSize,
            baseDepth,
            Vector3.Zero,
            new Vector3(spanX, spanY, spanZ),
            filled);
    }

    public static EditableOctreeNode SetVoxelAtDepth(
        EditableOctreeNode root,
        int rootSize,
        int targetDepth,
        float x,
        float y,
        float z,
        BrushSpec? brush)
    {
        EditableOctreeNode node = root;
        float minX = 0f, minY = 0f, minZ = 0f;
        float size = rootSize;

        for (int d = 0; d < targetDepth; d++)
        {
            if (!node.IsInternal)
                node.Subdivide();

            float half = size * 0.5f;
            int childIdx = 0;
            if (x >= minX + half) { childIdx |= 1; minX += half; }
            if (y >= minY + half) { childIdx |= 2; minY += half; }
            if (z >= minZ + half) { childIdx |= 4; minZ += half; }

            node = node.GetChildOrThrow((byte)childIdx);
            size = half;
        }

        if (brush is null)
        {
            node.ForceLeafState(OctreeCellState.Empty);
        }
        else
        {
            node.ForceLeafState(OctreeCellState.Solid);
            node.ClearCornerDisplacements();
            node.SetLayeredState(brush.BlockId, brush.ResourceId, brush.CoverId, brush.EffectId);
        }

        return node;
    }

    public static void CollapseUniformSubtrees(EditableOctreeNode node)
    {
        if (!node.IsInternal)
            return;

        for (byte i = 0; i < 8; i++)
            CollapseUniformSubtrees(node.GetChildOrThrow(i));

        // TryMergeUniformChildren enforces undeformed leaves with identical payloads.
        node.TryMergeUniformChildren();
    }

    private static float ComputeLayerCellHeight(int layerW, int layerD, int baseW, int baseD)
    {
        float spanX = (float)baseW / Math.Max(1, layerW);
        float spanZ = (float)baseD / Math.Max(1, layerD);
        return MathF.Min(spanX, spanZ);
    }

    private static bool TryFindCoarsestAlignedLeafSize(
        float cellSpanX,
        float lh,
        float cellSpanZ,
        float y0,
        int rootSize,
        out float step,
        out int depthOffset)
    {
        static bool IsAligned(float value, float s, int minUnits = 1)
        {
            float ratio = value / s;
            float units = MathF.Round(ratio);
            return units >= minUnits && MathF.Abs(ratio - units) < 1e-4f;
        }

        // Try LunarRay's valid octree grid sizes from WorldEditLimits: { 4, 2, 1, 0.5, 0.25, 0.125 }.
        for (int sInt = Math.Min(4, rootSize); sInt >= 1; sInt >>= 1)
        {
            float s = sInt;
            if (IsAligned(cellSpanX, s) && IsAligned(lh, s) && IsAligned(cellSpanZ, s) && IsAligned(y0, s, minUnits: 0))
            {
                step = s;
                depthOffset = -BitOperations.Log2((uint)sInt);
                return true;
            }
        }

        for (int shift = 1; shift <= 3; shift++)
        {
            float s = 1f / (1 << shift);
            if (IsAligned(cellSpanX, s) && IsAligned(lh, s) && IsAligned(cellSpanZ, s) && IsAligned(y0, s, minUnits: 0))
            {
                step = s;
                depthOffset = shift;
                return true;
            }
        }

        step = 1f;
        depthOffset = 0;
        return false;
    }

    public static int NextPowerOfTwo(int v)
    {
        if (v <= 1) return 1;
        int p = 1;
        while (p < v && p < (1 << 16))
            p <<= 1;
        return p;
    }

    private static int[][] ParseLayerContent(string content, int declaredW, int baseW, string layerName)
    {
        var lines = content.Replace("\r", string.Empty, StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (lines.Length == 0)
            return [];

        bool hasColon = lines.Any(static l => l.Contains(':'));
        bool singleCol = declaredW == 1 || (declaredW == 0 && baseW == 1);
        var rows = new int[lines.Length][];
        int expectedW = -1;

        for (int r = 0; r < lines.Length; r++)
        {
            string line = lines[r];
            int[] parsedRow;
            if (hasColon || (singleCol && line.All(char.IsDigit)))
            {
                var parts = line.Split(':');
                parsedRow = new int[parts.Length];
                for (int c = 0; c < parts.Length; c++)
                {
                    if (!int.TryParse(parts[c].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) || id < 0)
                        throw new FormatException($"Layer '{layerName}' row {r} has invalid brush ID '{parts[c]}'.");
                    parsedRow[c] = id;
                }
            }
            else
            {
                parsedRow = new int[line.Length];
                for (int c = 0; c < line.Length; c++)
                {
                    char ch = line[c];
                    parsedRow[c] = ch switch
                    {
                        '_' => 0,
                        '#' => 3,
                        >= '0' and <= '9' => ch - '0',
                        _ => throw new FormatException($"Layer '{layerName}' row {r} has invalid legacy cell '{ch}'."),
                    };
                }
            }

            if (expectedW < 0) expectedW = parsedRow.Length;
            else if (parsedRow.Length != expectedW)
                throw new FormatException($"Layer '{layerName}' has inconsistent row width at row {r}.");

            rows[r] = parsedRow;
        }

        return rows;
    }

    private static Dictionary<(int X, int Z), Vector3[]> ParseLayerCornerGeometry(
        IDictionary<object, object?> cellsDict,
        VoxelModelLayer layer)
    {
        var result = new Dictionary<(int X, int Z), Vector3[]>();

        foreach (var cellKv in cellsDict)
        {
            string keyStr = cellKv.Key?.ToString()?.Trim() ?? string.Empty;
            if (!TryParseCellCoords(keyStr, out int cx, out int cz))
                throw new FormatException($"Layer '{layer.Name}' CornerGeometry has invalid cell coordinate '{keyStr}'.");

            if (cx < 0 || cx >= layer.Width || cz < 0 || cz >= layer.Depth || layer.Rows[cz][cx] <= 0)
                throw new FormatException($"Layer '{layer.Name}' CornerGeometry refers to an empty or missing cell '{cx},{cz}'.");

            if (cellKv.Value is not IDictionary<object, object?> cellMap ||
                !TryGetIgnoreCase(cellMap, "corners", out var cornersObj) ||
                cornersObj is not IList<object> cornerList ||
                cornerList.Count != 8)
            {
                throw new FormatException($"Layer '{layer.Name}' cell '{cx},{cz}' CornerGeometry must define exactly 8 corners.");
            }

            var corners = new Vector3[8];
            bool isDefault = true;
            for (int i = 0; i < 8; i++)
            {
                if (cornerList[i] is not IList<object> coords || coords.Count != 3 ||
                    !TryParseFiniteFloat(coords[0], out float px) ||
                    !TryParseFiniteFloat(coords[1], out float py) ||
                    !TryParseFiniteFloat(coords[2], out float pz) ||
                    px < 0f || px > 1f || py < 0f || py > 1f || pz < 0f || pz > 1f)
                {
                    throw new FormatException($"Layer '{layer.Name}' cell '{cx},{cz}' has invalid corner position at index {i}.");
                }

                corners[i] = new Vector3(px, py, pz);
                float dx = px - (i & 1);
                float dy = py - ((i >> 1) & 1);
                float dz = pz - ((i >> 2) & 1);
                if (MathF.Abs(dx) >= 1e-7f || MathF.Abs(dy) >= 1e-7f || MathF.Abs(dz) >= 1e-7f)
                    isDefault = false;
            }

            if (!isDefault && !result.TryAdd((cx, cz), corners))
                throw new FormatException($"Layer '{layer.Name}' CornerGeometry has duplicate cell '{cx},{cz}'.");
        }

        return result;
    }

    private static void ValidateDeformedLeaf(
        EditableOctreeNode leaf,
        Vector3 origin,
        float size,
        string layerName,
        int cellX,
        int cellZ)
    {
        var patches = new OctreeCellGeometry.SurfacePatch[6];
        for (int f = 0; f < patches.Length; f++)
            patches[f] = OctreeCellGeometry.Face(leaf, origin, size, (OctreeFace)f);

        if (OctreeCellGeometry.IsVerticalCell(patches[0], patches[1]))
        {
            var top = patches[0];
            var bottom = patches[1];
            if (top.A.Y < bottom.A.Y || top.B.Y < bottom.D.Y || top.C.Y < bottom.C.Y || top.D.Y < bottom.B.Y)
                throw new FormatException($"Layer '{layerName}' cell '{cellX},{cellZ}' has crossed heightfield surfaces.");
            return;
        }

        var center = Vector3.Zero;
        for (int i = 0; i < 8; i++)
            center += OctreeCellGeometry.Corner(leaf, origin, size, (OctreeCorner)i) / 8f;

        for (int f = 0; f < patches.Length; f++)
        {
            var patch = patches[f];
            for (int u = 0; u <= 2; u++)
            for (int v = 0; v <= 2; v++)
            {
                float s = u / 2f;
                float t = v / 2f;
                var normal = patch.Normal(s, t);
                if (Vector3.Dot(normal, patch.Point(s, t) - center) < -1e-9f * size * size * size)
                    throw new FormatException($"Layer '{layerName}' cell '{cellX},{cellZ}' has folded or non-star-shaped geometry on face {(OctreeFace)f}.");
            }
        }
    }

    private static Vector3 SampleTrilinear(Vector3[] corners, float u, float v, float w)
    {
        Vector3 p = Vector3.Zero;
        for (int i = 0; i < 8; i++)
        {
            float wx = (i & 1) != 0 ? u : 1f - u;
            float wy = (i & 2) != 0 ? v : 1f - v;
            float wz = (i & 4) != 0 ? w : 1f - w;
            p += corners[i] * (wx * wy * wz);
        }
        return p;
    }

    private static bool TryParseCellCoords(string key, out int x, out int z)
    {
        x = 0;
        z = 0;
        int comma = key.IndexOf(',');
        if (comma <= 0 || comma >= key.Length - 1 || key.IndexOf(',', comma + 1) >= 0)
            return false;

        return int.TryParse(key.AsSpan(0, comma).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out x) &&
               int.TryParse(key.AsSpan(comma + 1).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out z);
    }

    private static bool TryParseFiniteFloat(object? obj, out float value)
    {
        value = 0f;
        if (obj is null)
            return false;

        if (!float.TryParse(obj.ToString()?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            return false;

        return float.IsFinite(value);
    }

    private static bool TryGetIgnoreCase(IDictionary<object, object?> dict, string key, out object? value)
    {
        foreach (var kv in dict)
        {
            if (string.Equals(kv.Key?.ToString(), key, StringComparison.OrdinalIgnoreCase))
            {
                value = kv.Value;
                return true;
            }
        }
        value = null;
        return false;
    }

    private static bool TryParseIntPair(object? obj, out int x, out int z)
    {
        x = 0;
        z = 0;
        if (obj is IList<object> list && list.Count >= 2 &&
            int.TryParse(list[0]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out x) &&
            int.TryParse(list[1]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out z))
        {
            return x > 0 && z > 0;
        }
        return false;
    }
}
