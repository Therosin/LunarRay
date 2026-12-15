/**
 * Copyright (C) 2026 Theros <https://github.com/therosin>
 *
 * This file is part of LunarRay.
 *
 * LunarRay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 */

using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using LunarRay.Assets;
using Raylib_cs;

namespace LunarRay.Core.Rendering;

/// <summary>
/// Parsed Wavefront .mtl material entry.
/// </summary>
public readonly record struct ParsedMtlMaterial(
    string Name,
    Vector3 DiffuseRgb,
    float Alpha,
    string? DiffuseMapPath)
{
    public Color ToColor()
    {
        byte r = (byte)Math.Clamp((int)MathF.Round(DiffuseRgb.X * 255f), 0, 255);
        byte g = (byte)Math.Clamp((int)MathF.Round(DiffuseRgb.Y * 255f), 0, 255);
        byte b = (byte)Math.Clamp((int)MathF.Round(DiffuseRgb.Z * 255f), 0, 255);
        byte a = (byte)Math.Clamp((int)MathF.Round(Alpha * 255f), 0, 255);
        return new Color(r, g, b, a);
    }
}

/// <summary>
/// Flat triangle batch generated from a parsed Wavefront .obj.
/// Untextured sub-meshes collapse all solid Kd materials into a single batch with baked vertex colors.
/// </summary>
public sealed class ObjSubMeshData
{
    public required string MaterialKey { get; init; }
    public string? DiffuseMapPath { get; init; }
    public Color Tint { get; init; } = Color.White;
    public required float[] Positions { get; init; }
    public required float[] Normals { get; init; }
    public required float[] TexCoords { get; init; }
    public required byte[] Colors { get; init; }
    public int VertexCount => Positions.Length / 3;
    public int TriangleCount => VertexCount / 3;
}

/// <summary>
/// CPU representation of a parsed .obj model after material collapsing and bounding calculation.
/// Safe to construct headlessly without an active OpenGL context.
/// </summary>
public sealed class ParsedObjModel
{
    public required IReadOnlyList<ObjSubMeshData> SubMeshes { get; init; }
    public required Vector3 BoundsMin { get; init; }
    public required Vector3 BoundsMax { get; init; }
    public bool IsCollapsedVertexColor { get; init; }
    public int RawFaceCount { get; init; }
}

/// <summary>
/// Pure C# Wavefront .obj + .mtl parser with automatic material collapsing:
/// - All untextured solid-color materials (Kd) collapse into a single vertex-colored sub-mesh (1 draw call).
/// - Textured materials deduplicate by normalized (map_Kd, Kd, alpha) so Blender '.001' clones share one batch.
/// - Supports custom .mtl overrides and per-material RGBA color overrides.
/// </summary>
public static partial class ObjModelLoader
{
    public const string CollapsedVertexColorKey = "__vertex_color";

    [GeneratedRegex(@"\.\d+$", RegexOptions.Compiled)]
    private static partial Regex TrailingBlenderSuffixRegex();

    private sealed class SubMeshAccumulator
    {
        public required string MaterialKey { get; init; }
        public string? DiffuseMapPath { get; init; }
        public Color Tint { get; init; } = Color.White;
        public List<float> Positions { get; } = [];
        public List<float> Normals { get; } = [];
        public List<float> TexCoords { get; } = [];
        public List<byte> Colors { get; } = [];
    }

    public static string NormalizeMaterialName(string name)
        => TrailingBlenderSuffixRegex().Replace(name.Trim(), string.Empty);

    public static Dictionary<string, ParsedMtlMaterial> ParseMtl(string mtlText, string? baseAssetDir = null)
    {
        var result = new Dictionary<string, ParsedMtlMaterial>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(mtlText))
            return result;

        string? currentName = null;
        var kd = Vector3.One;
        float alpha = 1f;
        string? mapKd = null;

        void CommitCurrent()
        {
            if (string.IsNullOrWhiteSpace(currentName))
                return;

            var mat = new ParsedMtlMaterial(currentName, kd, alpha, mapKd);
            result[currentName] = mat;

            string normalized = NormalizeMaterialName(currentName);
            if (!result.ContainsKey(normalized))
                result[normalized] = mat with { Name = normalized };
        }

        using var reader = new StringReader(mtlText);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;

            int spaceIdx = line.IndexOfAny([' ', '\t']);
            string keyword = spaceIdx > 0 ? line[..spaceIdx] : line;
            string rest = spaceIdx > 0 ? line[(spaceIdx + 1)..].Trim() : string.Empty;

            if (keyword.Equals("newmtl", StringComparison.OrdinalIgnoreCase))
            {
                CommitCurrent();
                currentName = rest;
                kd = Vector3.One;
                alpha = 1f;
                mapKd = null;
            }
            else if (currentName is not null)
            {
                if (keyword.Equals("Kd", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryParseVec3(rest, out var parsedKd))
                        kd = parsedKd;
                }
                else if (keyword.Equals("d", StringComparison.OrdinalIgnoreCase))
                {
                    if (float.TryParse(rest, NumberStyles.Float, CultureInfo.InvariantCulture, out float d))
                        alpha = Math.Clamp(d, 0f, 1f);
                }
                else if (keyword.Equals("Tr", StringComparison.OrdinalIgnoreCase))
                {
                    if (float.TryParse(rest, NumberStyles.Float, CultureInfo.InvariantCulture, out float tr))
                        alpha = Math.Clamp(1f - tr, 0f, 1f);
                }
                else if (keyword.Equals("map_Kd", StringComparison.OrdinalIgnoreCase))
                {
                    string texToken = ExtractMapPathToken(rest);
                    if (!string.IsNullOrWhiteSpace(texToken)
                        && ModelAssetCache.TryResolveRelativeAssetPath(baseAssetDir, texToken, out string resolvedMapKd))
                        mapKd = resolvedMapKd;
                }
            }
        }

        CommitCurrent();
        return result;
    }

    public static ParsedObjModel Load(
        string objAssetPath,
        string? mtlOverridePath = null,
        IReadOnlyDictionary<string, Color>? materialColorOverrides = null)
    {
        if (string.IsNullOrWhiteSpace(objAssetPath))
            throw new ArgumentException("OBJ asset path is required.", nameof(objAssetPath));

        if (!ModelAssetCache.TryValidateAssetPath(objAssetPath, out string normalizedPath))
            throw new FileNotFoundException($"OBJ model '{objAssetPath}' is invalid or outside mounted assets.", objAssetPath);

        string? objText = DefaultReadText(normalizedPath);
        if (objText is null)
            throw new FileNotFoundException($"OBJ model '{normalizedPath}' was not found.", normalizedPath);

        string? baseDir = GetParentAssetDir(normalizedPath);
        return ParseObj(objText, baseDir, mtlOverridePath, materialColorOverrides, DefaultReadText);
    }

    public static ParsedObjModel ParseObj(
        string objText,
        string? baseAssetDir = null,
        string? mtlOverridePath = null,
        IReadOnlyDictionary<string, Color>? materialColorOverrides = null,
        Func<string, string?>? textReader = null)
    {
        var readText = textReader ?? DefaultReadText;
        var positions = new List<Vector3>(256);
        var normals = new List<Vector3>(256);
        var texCoords = new List<Vector2>(256);
        var materials = new Dictionary<string, ParsedMtlMaterial>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(mtlOverridePath))
            TryLoadMtlInto(materials, mtlOverridePath, baseAssetDir, readText, allowTopLevelFallback: true);

        var accumulators = new Dictionary<string, SubMeshAccumulator>(StringComparer.Ordinal);
        string currentMtl = string.Empty;
        int rawFaces = 0;

        var faceVerts = new List<(int V, int Vt, int Vn)>(8);

        using var reader = new StringReader(objText ?? string.Empty);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;

            int spaceIdx = line.IndexOfAny([' ', '\t']);
            if (spaceIdx <= 0)
                continue;

            string keyword = line[..spaceIdx];
            string rest = line[(spaceIdx + 1)..].Trim();

            if (keyword == "v")
            {
                if (TryParseVec3(rest, out var v))
                    positions.Add(v);
            }
            else if (keyword == "vn")
            {
                if (TryParseVec3(rest, out var n))
                {
                    float lenSq = n.LengthSquared();
                    normals.Add(lenSq > 1e-8f ? Vector3.Normalize(n) : Vector3.UnitY);
                }
            }
            else if (keyword == "vt")
            {
                if (TryParseVec2(rest, out var uv))
                    texCoords.Add(new Vector2(uv.X, 1f - uv.Y));
            }
            else if (keyword.Equals("mtllib", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(mtlOverridePath) && !string.IsNullOrWhiteSpace(rest))
                    TryLoadMtlInto(materials, rest, baseAssetDir, readText, allowTopLevelFallback: false);
            }
            else if (keyword.Equals("usemtl", StringComparison.OrdinalIgnoreCase))
            {
                currentMtl = rest;
            }
            else if (keyword == "f")
            {
                ParseFaceTokens(rest, positions.Count, texCoords.Count, normals.Count, faceVerts);
                if (faceVerts.Count < 3)
                    continue;

                rawFaces++;
                ResolveFaceMaterial(currentMtl, materials, materialColorOverrides, out var bucketKey, out var diffuseMap, out var vertColor, out var tint);
                if (!accumulators.TryGetValue(bucketKey, out var acc))
                {
                    acc = new SubMeshAccumulator
                    {
                        MaterialKey = bucketKey,
                        DiffuseMapPath = diffuseMap,
                        Tint = tint,
                    };
                    accumulators[bucketKey] = acc;
                }

                // Fan-triangulate triangles, quads, and convex polygons
                var v0 = faceVerts[0];
                for (int i = 1; i + 1 < faceVerts.Count; i++)
                {
                    var v1 = faceVerts[i];
                    var v2 = faceVerts[i + 1];

                    var p0 = positions[v0.V];
                    var p1 = positions[v1.V];
                    var p2 = positions[v2.V];

                    Vector3 fallbackN = Vector3.Cross(p1 - p0, p2 - p0);
                    float nLenSq = fallbackN.LengthSquared();
                    fallbackN = nLenSq > 1e-10f ? Vector3.Normalize(fallbackN) : Vector3.UnitY;

                    EmitVertex(acc, p0, v0.Vn >= 0 ? normals[v0.Vn] : fallbackN, v0.Vt >= 0 ? texCoords[v0.Vt] : Vector2.Zero, vertColor);
                    EmitVertex(acc, p1, v1.Vn >= 0 ? normals[v1.Vn] : fallbackN, v1.Vt >= 0 ? texCoords[v1.Vt] : Vector2.Zero, vertColor);
                    EmitVertex(acc, p2, v2.Vn >= 0 ? normals[v2.Vn] : fallbackN, v2.Vt >= 0 ? texCoords[v2.Vt] : Vector2.Zero, vertColor);
                }
            }
        }

        var boundsMin = new Vector3(float.PositiveInfinity);
        var boundsMax = new Vector3(float.NegativeInfinity);
        var subMeshes = new List<ObjSubMeshData>(accumulators.Count);

        foreach (var acc in accumulators.Values)
        {
            if (acc.Positions.Count == 0)
                continue;

            for (int i = 0; i + 2 < acc.Positions.Count; i += 3)
            {
                float x = acc.Positions[i];
                float y = acc.Positions[i + 1];
                float z = acc.Positions[i + 2];
                boundsMin = Vector3.Min(boundsMin, new Vector3(x, y, z));
                boundsMax = Vector3.Max(boundsMax, new Vector3(x, y, z));
            }

            subMeshes.Add(new ObjSubMeshData
            {
                MaterialKey = acc.MaterialKey,
                DiffuseMapPath = acc.DiffuseMapPath,
                Tint = acc.Tint,
                Positions = acc.Positions.ToArray(),
                Normals = acc.Normals.ToArray(),
                TexCoords = acc.TexCoords.ToArray(),
                Colors = acc.Colors.ToArray(),
            });
        }

        if (subMeshes.Count == 0)
        {
            boundsMin = Vector3.Zero;
            boundsMax = Vector3.Zero;
        }

        return new ParsedObjModel
        {
            SubMeshes = subMeshes,
            BoundsMin = boundsMin,
            BoundsMax = boundsMax,
            IsCollapsedVertexColor = subMeshes.Count == 1 && subMeshes[0].MaterialKey == CollapsedVertexColorKey,
            RawFaceCount = rawFaces,
        };
    }

    private static void ResolveFaceMaterial(
        string currentMtl,
        Dictionary<string, ParsedMtlMaterial> materials,
        IReadOnlyDictionary<string, Color>? overrides,
        out string bucketKey,
        out string? diffuseMap,
        out Color vertexColor,
        out Color tint)
    {
        Color color = Color.White;
        diffuseMap = null;

        if (!string.IsNullOrWhiteSpace(currentMtl))
        {
            string norm = NormalizeMaterialName(currentMtl);
            if (materials.TryGetValue(currentMtl, out var mtl) || materials.TryGetValue(norm, out mtl))
            {
                color = mtl.ToColor();
                diffuseMap = mtl.DiffuseMapPath;
            }

            if (overrides is not null && (overrides.TryGetValue(currentMtl, out var ov) || overrides.TryGetValue(norm, out ov)))
            {
                color = ov;
            }
        }

        if (string.IsNullOrWhiteSpace(diffuseMap))
        {
            bucketKey = CollapsedVertexColorKey;
            vertexColor = color;
            tint = Color.White;
        }
        else
        {
            string normTex = NormalizePath(diffuseMap);
            bucketKey = $"tex:{normTex}|{color.R},{color.G},{color.B},{color.A}";
            diffuseMap = normTex;
            vertexColor = color;
            tint = Color.White;
        }
    }

    private static void EmitVertex(SubMeshAccumulator acc, Vector3 pos, Vector3 norm, Vector2 uv, Color color)
    {
        acc.Positions.Add(pos.X);
        acc.Positions.Add(pos.Y);
        acc.Positions.Add(pos.Z);

        acc.Normals.Add(norm.X);
        acc.Normals.Add(norm.Y);
        acc.Normals.Add(norm.Z);

        acc.TexCoords.Add(uv.X);
        acc.TexCoords.Add(uv.Y);

        acc.Colors.Add(color.R);
        acc.Colors.Add(color.G);
        acc.Colors.Add(color.B);
        acc.Colors.Add(color.A);
    }

    private static void TryLoadMtlInto(
        Dictionary<string, ParsedMtlMaterial> target,
        string mtlRef,
        string? baseAssetDir,
        Func<string, string?> readText,
        bool allowTopLevelFallback)
    {
        string? resolvedPath = null;
        string? text = null;

        if (ModelAssetCache.TryResolveRelativeAssetPath(baseAssetDir, mtlRef, out string relPath))
        {
            text = readText(relPath);
            if (text is not null)
                resolvedPath = relPath;
        }

        if (text is null
            && allowTopLevelFallback
            && ModelAssetCache.TryValidateAssetPath(mtlRef, out string topPath)
            && !string.Equals(topPath, resolvedPath, StringComparison.OrdinalIgnoreCase))
        {
            text = readText(topPath);
            if (text is not null)
                resolvedPath = topPath;
        }

        if (text is null || resolvedPath is null)
            return;

        string? mtlDir = GetParentAssetDir(resolvedPath);
        foreach (var kv in ParseMtl(text, mtlDir))
            target[kv.Key] = kv.Value;
    }

    private static void ParseFaceTokens(string rest, int vCount, int vtCount, int vnCount, List<(int V, int Vt, int Vn)> output)
    {
        output.Clear();
        var span = rest.AsSpan();
        int i = 0;
        while (i < span.Length)
        {
            while (i < span.Length && char.IsWhiteSpace(span[i])) i++;
            if (i >= span.Length) break;
            int start = i;
            while (i < span.Length && !char.IsWhiteSpace(span[i])) i++;
            var token = span[start..i];

            int s1 = token.IndexOf('/');
            int vIdx, vtIdx = -1, vnIdx = -1;
            if (s1 < 0)
            {
                if (!TryResolveIndex(token, vCount, out vIdx)) continue;
            }
            else
            {
                if (!TryResolveIndex(token[..s1], vCount, out vIdx)) continue;
                var after1 = token[(s1 + 1)..];
                int s2 = after1.IndexOf('/');
                if (s2 < 0)
                {
                    if (!after1.IsEmpty)
                        TryResolveIndex(after1, vtCount, out vtIdx);
                }
                else
                {
                    var vtSpan = after1[..s2];
                    var vnSpan = after1[(s2 + 1)..];
                    if (!vtSpan.IsEmpty)
                        TryResolveIndex(vtSpan, vtCount, out vtIdx);
                    if (!vnSpan.IsEmpty)
                        TryResolveIndex(vnSpan, vnCount, out vnIdx);
                }
            }

            output.Add((vIdx, vtIdx, vnIdx));
        }
    }

    private static bool TryResolveIndex(ReadOnlySpan<char> token, int count, out int index)
    {
        index = -1;
        if (!int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out int raw) || raw == 0)
            return false;

        int resolved = raw > 0 ? raw - 1 : count + raw;
        if (resolved < 0 || resolved >= count)
            return false;

        index = resolved;
        return true;
    }

    private static bool TryParseVec3(string text, out Vector3 vec)
    {
        vec = Vector3.Zero;
        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3)
            return false;
        if (!float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) ||
            !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y) ||
            !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float z))
            return false;
        vec = new Vector3(x, y, z);
        return true;
    }

    private static bool TryParseVec2(string text, out Vector2 vec)
    {
        vec = Vector2.Zero;
        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            return false;
        if (!float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float u) ||
            !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float v))
            return false;
        vec = new Vector2(u, v);
        return true;
    }

    private static string ExtractMapPathToken(string rest)
    {
        var parts = rest.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? string.Empty : parts[^1];
    }

    private static string? DefaultReadText(string path)
    {
        if (!ModelAssetCache.TryValidateAssetPath(path, out string norm))
            return null;

        if (AssetLoader.Exists(norm))
            return AssetLoader.ReadAllText(norm);

        string relPlatform = norm.Replace('/', Path.DirectorySeparatorChar);
        string[] assetRoots =
        [
            Path.Combine(Directory.GetCurrentDirectory(), "Assets"),
            Path.Combine(Directory.GetCurrentDirectory(), "package", "Assets"),
            Path.Combine(AppContext.BaseDirectory, "Assets"),
            Path.Combine(AppContext.BaseDirectory, "package", "Assets"),
        ];

        for (int i = 0; i < assetRoots.Length; i++)
        {
            string root = Path.GetFullPath(assetRoots[i]);
            string candidate = Path.GetFullPath(Path.Combine(root, relPlatform));
            if (ModelAssetCache.IsPathUnderRoot(candidate, root) && File.Exists(candidate))
                return File.ReadAllText(candidate);
        }

        return null;
    }

    internal static string NormalizePath(string path)
        => path.Replace('\\', '/').Trim().TrimStart('/');

    internal static string? GetParentAssetDir(string assetPath)
    {
        string norm = NormalizePath(assetPath);
        int idx = norm.LastIndexOf('/');
        return idx > 0 ? norm[..idx] : null;
    }

    internal static string CombineAssetPath(string? baseDir, string relativeOrAssetPath)
    {
        string clean = NormalizePath(relativeOrAssetPath);
        if (string.IsNullOrWhiteSpace(baseDir) || clean.StartsWith("Models/", StringComparison.OrdinalIgnoreCase) || clean.StartsWith("Textures/", StringComparison.OrdinalIgnoreCase))
            return clean;
        return $"{baseDir.TrimEnd('/')}/{clean}";
    }
}
