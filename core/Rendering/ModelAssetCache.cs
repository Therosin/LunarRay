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

using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using LunarRay.Assets;
using LunarRay.Core.Renderer;
using Raylib_cs;
using LunarRay.Core.Materials;

namespace LunarRay.Core.Rendering;

/// <summary>
/// Metadata and validation status for an engine-loaded model animation clip (.gltf/.glb/.iqm/.m3d).
/// </summary>
public readonly record struct ModelAnimationInfo(
    int Index,
    string Name,
    int FrameCount,
    int BoneCount,
    bool IsValid);

/// <summary>
/// GPU sub-mesh produced from a collapsed or textured Wavefront .obj.
/// </summary>
public readonly record struct ObjGpuSubMesh(
    Mesh Mesh,
    Texture2D? Texture,
    bool OwnsTexture,
    Color Tint,
    bool UsesVertexColor);

/// <summary>
/// Unified cached 3D model asset supporting collapsed Wavefront .obj meshes and animated
/// .gltf/.glb/.iqm/.m3d Raylib models. CPU bounds are always populated; GPU buffers & clips are
/// loaded lazily when an OpenGL context is active.
/// </summary>
public sealed unsafe class LoadedModelAsset : IDisposable
{
    public required string AssetPath { get; init; }
    public required bool IsObjFormat { get; init; }
    public Vector3 BoundsMin { get; internal set; }
    public Vector3 BoundsMax { get; internal set; }
    public Vector3 OriginOffset { get; internal set; }
    public float HorizontalRadius { get; internal set; }

    internal ParsedObjModel? CpuObj { get; init; }
    internal List<ObjGpuSubMesh> ObjSubMeshes { get; } = [];
    internal bool GpuReady { get; set; }

    internal Model RaylibModel;
    internal bool HasRaylibModel { get; set; }
    internal ModelAnimation* RawAnimations { get; set; }
    internal int RawAnimationCount { get; set; }
    private readonly List<ModelAnimationInfo> _animations = [];
    public IReadOnlyList<ModelAnimationInfo> Animations => _animations;
    public int AnimationCount => _animations.Count;

    internal void SetAnimationInfos(IEnumerable<ModelAnimationInfo> infos)
    {
        _animations.Clear();
        _animations.AddRange(infos);
    }

    public bool TryGetAnimationInfo(int clipIndex, out ModelAnimationInfo info)
    {
        if (clipIndex >= 0 && clipIndex < _animations.Count)
        {
            info = _animations[clipIndex];
            return true;
        }
        info = default;
        return false;
    }

    /// <summary>
    /// Applies an animation frame via Raylib CPU skinning (UpdateModelAnimation).
    /// Engine-side primitive; exposed to Lua in a dedicated animation layer later.
    /// </summary>
    public bool TryApplyAnimationFrame(int clipIndex, int frame)
    {
        if (!HasRaylibModel || RawAnimations is null || clipIndex < 0 || clipIndex >= RawAnimationCount)
            return false;
        if (clipIndex >= _animations.Count || !_animations[clipIndex].IsValid || !Raylib.IsWindowReady())
            return false;

        int frameCount = _animations[clipIndex].FrameCount;
        int wrappedFrame = frameCount > 0 ? ((frame % frameCount) + frameCount) % frameCount : 0;
        Raylib.UpdateModelAnimation(RaylibModel, RawAnimations[clipIndex], wrappedFrame);
        return true;
    }

    /// <summary>
    /// Updates bone matrices via Raylib GPU skinning (UpdateModelAnimationBones).
    /// Engine-side primitive; exposed to Lua in a dedicated animation layer later.
    /// </summary>
    public bool TryUpdateAnimationBones(int clipIndex, int frame)
    {
        if (!HasRaylibModel || RawAnimations is null || clipIndex < 0 || clipIndex >= RawAnimationCount)
            return false;
        if (clipIndex >= _animations.Count || !_animations[clipIndex].IsValid || !Raylib.IsWindowReady())
            return false;

        int frameCount = _animations[clipIndex].FrameCount;
        int wrappedFrame = frameCount > 0 ? ((frame % frameCount) + frameCount) % frameCount : 0;
        Raylib.UpdateModelAnimationBones(RaylibModel, RawAnimations[clipIndex], wrappedFrame);
        return true;
    }

    public void UnloadGpu()
    {
        bool windowReady = Raylib.IsWindowReady();

        if (ObjSubMeshes.Count > 0)
        {
            if (windowReady)
            {
                for (int i = 0; i < ObjSubMeshes.Count; i++)
                {
                    var sm = ObjSubMeshes[i];
                    Raylib.UnloadMesh(sm.Mesh);
                    if (sm.OwnsTexture && sm.Texture is { } tex && tex.Id > 0)
                        Raylib.UnloadTexture(tex);
                }
            }
            ObjSubMeshes.Clear();
        }

        if (RawAnimations is not null && RawAnimationCount > 0)
        {
            if (windowReady)
                Raylib.UnloadModelAnimations(RawAnimations, RawAnimationCount);
            RawAnimations = null;
            RawAnimationCount = 0;
        }
        _animations.Clear();

        if (HasRaylibModel)
        {
            if (windowReady)
                Raylib.UnloadModel(RaylibModel);
            RaylibModel = default;
            HasRaylibModel = false;
        }

        GpuReady = false;
    }

    public void Dispose() => UnloadGpu();
}

/// <summary>
/// Shared cache for 3D models (.obj, .gltf, .glb, .iqm, .m3d).
/// Collapses untextured .obj models into a single vertex-colored mesh and loads glTF/GLB
/// meshes plus engine-side skeletal animation clips when present.
/// </summary>
public sealed unsafe class ModelAssetCache : IDisposable
{
    public static ModelAssetCache Shared { get; } = new();

    private readonly object _lock = new();
    private readonly Dictionary<string, LoadedModelAsset> _assets = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Texture2D> _textureCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, CompositeMaterial> _compositesByTextureId = new();
    private readonly MaterialChannelCache _channelCache = new();
    private Material? _defaultLitMaterial;

    public static bool IsSupportedModelExtension(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        string ext = Path.GetExtension(path.Trim());
        return ext.Equals(".obj", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".gltf", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".glb", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".iqm", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".m3d", StringComparison.OrdinalIgnoreCase);
    }

    public static bool SupportsAnimations(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        string ext = Path.GetExtension(path.Trim());
        return ext.Equals(".gltf", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".glb", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".iqm", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".m3d", StringComparison.OrdinalIgnoreCase);
    }

    public LoadedModelAsset? GetOrLoad(
        string modelPath,
        bool ensureGpu = true,
        string? mtlOverridePath = null,
        IReadOnlyDictionary<string, Color>? materialColorOverrides = null,
        Shader? litShader = null)
    {
        if (string.IsNullOrWhiteSpace(modelPath))
            return null;

        string normPath = ObjModelLoader.NormalizePath(modelPath);
        string normMtl = string.IsNullOrWhiteSpace(mtlOverridePath) ? string.Empty : ObjModelLoader.NormalizePath(mtlOverridePath);
        string cacheKey = BuildCacheKey(normPath, normMtl, materialColorOverrides);

        lock (_lock)
        {
            if (_assets.TryGetValue(cacheKey, out var existing))
            {
                if (ensureGpu && !existing.GpuReady && Raylib.IsWindowReady())
                    EnsureGpuUploaded(existing, litShader);
                return existing;
            }

            if (_failed.Contains(cacheKey))
                return null;

            try
            {
                string ext = Path.GetExtension(normPath);
                LoadedModelAsset asset;
                if (ext.Equals(".obj", StringComparison.OrdinalIgnoreCase))
                {
                    var cpu = ObjModelLoader.Load(
                        normPath,
                        string.IsNullOrEmpty(normMtl) ? null : normMtl,
                        materialColorOverrides);

                    var span = cpu.BoundsMax - cpu.BoundsMin;
                    var originOffset = new Vector3(
                        -(cpu.BoundsMin.X + (span.X * 0.5f)),
                        -cpu.BoundsMin.Y,
                        -(cpu.BoundsMin.Z + (span.Z * 0.5f)));
                    float radius = new Vector2(span.X, span.Z).Length() * 0.5f;

                    asset = new LoadedModelAsset
                    {
                        AssetPath = normPath,
                        IsObjFormat = true,
                        BoundsMin = cpu.BoundsMin,
                        BoundsMax = cpu.BoundsMax,
                        OriginOffset = originOffset,
                        HorizontalRadius = MathF.Max(0.1f, radius),
                        CpuObj = cpu,
                    };

                    if (ensureGpu && Raylib.IsWindowReady())
                        EnsureGpuUploaded(asset, litShader);
                }
                else
                {
                    if (!IsSupportedModelExtension(normPath))
                        throw new NotSupportedException($"Unsupported model format '{ext}'.");

                    asset = CreateRaylibAssetStub(normPath);
                    if (ensureGpu && Raylib.IsWindowReady())
                        EnsureGpuUploaded(asset, litShader);
                }

                _assets[cacheKey] = asset;
                return asset;
            }
            catch
            {
                _failed.Add(cacheKey);
                return null;
            }
        }
    }

    private LoadedModelAsset CreateRaylibAssetStub(string normPath)
    {
        return new LoadedModelAsset
        {
            AssetPath = normPath,
            IsObjFormat = false,
            BoundsMin = new Vector3(-0.5f, 0f, -0.5f),
            BoundsMax = new Vector3(0.5f, 1f, 0.5f),
            OriginOffset = Vector3.Zero,
            HorizontalRadius = 0.75f,
        };
    }

    private void EnsureGpuUploaded(LoadedModelAsset asset, Shader? litShader)
    {
        if (asset.GpuReady || !Raylib.IsWindowReady())
            return;

        if (asset.IsObjFormat && asset.CpuObj is not null)
        {
            foreach (var sm in asset.CpuObj.SubMeshes)
            {
                if (sm.VertexCount == 0)
                    continue;

                var mesh = new Mesh(sm.VertexCount, sm.TriangleCount);
                mesh.AllocVertices();
                mesh.AllocNormals();
                mesh.AllocTexCoords();
                mesh.AllocColors();
                mesh.AllocTangents();

                sm.Positions.AsSpan().CopyTo(mesh.VerticesAs<float>());
                sm.Normals.AsSpan().CopyTo(mesh.NormalsAs<float>());
                sm.TexCoords.AsSpan().CopyTo(mesh.TexCoordsAs<float>());
                sm.Colors.AsSpan().CopyTo(mesh.ColorsAs<byte>());
                mesh.TangentsAs<float>().Clear();

                Raylib.UploadMesh(ref mesh, false);

                Texture2D? tex = null;
                if (!string.IsNullOrWhiteSpace(sm.DiffuseMapPath))
                    tex = GetOrLoadTexture(sm.DiffuseMapPath);

                asset.ObjSubMeshes.Add(new ObjGpuSubMesh(
                    mesh,
                    tex,
                    OwnsTexture: false,
                    sm.Tint,
                    UsesVertexColor: sm.MaterialKey == ObjModelLoader.CollapsedVertexColorKey));
            }
            asset.GpuReady = true;
            return;
        }

        string? fullPath = ResolveModelFileOnDisk(asset.AssetPath);
        if (string.IsNullOrEmpty(fullPath))
            return;

        var model = Raylib.LoadModel(fullPath);
        if (model.MeshCount <= 0)
        {
            Raylib.UnloadModel(model);
            return;
        }

        if (litShader is { Id: > 0 } shader && model.Materials is not null)
        {
            for (int i = 0; i < model.MaterialCount; i++)
                model.Materials[i].Shader = shader;
        }

        asset.RaylibModel = model;
        asset.HasRaylibModel = true;

        var bb = Raylib.GetModelBoundingBox(model);
        var span = bb.Max - bb.Min;
        asset.BoundsMin = bb.Min;
        asset.BoundsMax = bb.Max;
        asset.OriginOffset = new Vector3(
            -(bb.Min.X + (span.X * 0.5f)),
            -bb.Min.Y,
            -(bb.Min.Z + (span.Z * 0.5f)));
        asset.HorizontalRadius = MathF.Max(0.1f, new Vector2(span.X, span.Z).Length() * 0.5f);

        // Load skeletal animation clips when present (.gltf/.glb/.iqm/.m3d)
        if (SupportsAnimations(asset.AssetPath))
        {
            int animCount = 0;
            ModelAnimation* rawAnims = Raylib.LoadModelAnimations(fullPath, ref animCount);
            if (rawAnims is not null && animCount > 0)
            {
                asset.RawAnimations = rawAnims;
                asset.RawAnimationCount = animCount;
                var infos = new List<ModelAnimationInfo>(animCount);
                for (int i = 0; i < animCount; i++)
                {
                    var anim = rawAnims[i];
                    string name = ExtractAnimationName(anim, i);
                    bool valid = Raylib.IsModelAnimationValid(model, anim);
                    infos.Add(new ModelAnimationInfo(i, name, anim.FrameCount, anim.BoneCount, valid));
                }
                asset.SetAnimationInfos(infos);
            }
            else if (rawAnims is not null)
            {
                Raylib.UnloadModelAnimations(rawAnims, animCount);
            }
        }

        asset.GpuReady = true;
    }

    public int DrawModelAsset(
        LoadedModelAsset asset,
        Matrix4x4 rowMajorTransform,
        Material? litVertexColorMaterial = null,
        Color? tint = null)
    {
        if (asset is null || !Raylib.IsWindowReady())
            return 0;

        if (!asset.GpuReady)
            EnsureGpuUploaded(asset, litVertexColorMaterial?.Shader);

        if (!asset.GpuReady)
            return 0;

        var transposed = Matrix4x4.Transpose(rowMajorTransform);
        var baseMat = litVertexColorMaterial ?? GetOrCreateDefaultMaterial();
        int draws = 0;

        if (asset.IsObjFormat)
        {
            for (int i = 0; i < asset.ObjSubMeshes.Count; i++)
            {
                var sm = asset.ObjSubMeshes[i];
                var mat = baseMat;
                if (sm.Texture is { Id: > 0 } tex)
                {
                    Raylib.SetMaterialTexture(ref mat, MaterialMapIndex.Albedo, tex);
                    if (_compositesByTextureId.TryGetValue((int)tex.Id, out var composite))
                        composite.ApplyTo(ref mat);
                    else
                        CompositeMaterial.ClearOptionalChannels(ref mat);
                }
                else
                {
                    CompositeMaterial.ClearOptionalChannels(ref mat);
                }
                MaterialChannelBinder.Bind(ref mat);
                Raylib.DrawMesh(sm.Mesh, mat, transposed);
                draws++;
            }
            return draws;
        }

        if (asset.HasRaylibModel && asset.RaylibModel.Meshes is not null && asset.RaylibModel.Materials is not null)
        {
            var m = asset.RaylibModel;
            for (int i = 0; i < m.MeshCount; i++)
            {
                int matIdx = m.MeshMaterial is not null ? Math.Clamp(m.MeshMaterial[i], 0, Math.Max(0, m.MaterialCount - 1)) : 0;
                var mat = m.MaterialCount > 0 ? m.Materials[matIdx] : baseMat;
                MaterialChannelBinder.Bind(ref mat);
                Raylib.DrawMesh(m.Meshes[i], mat, transposed);
                draws++;
            }
        }

        return draws;
    }

    private Material GetOrCreateDefaultMaterial()
    {
        _defaultLitMaterial ??= Raylib.LoadMaterialDefault();
        return _defaultLitMaterial.Value;
    }

    private static CompositeTexture TextureOrEmpty(Texture2D texture)
        => texture.Id > 0 ? CompositeTexture.Standalone(texture) : default;

    private Texture2D? GetOrLoadTexture(string vfsPath)
    {
        string norm = ObjModelLoader.NormalizePath(vfsPath);
        if (_textureCache.TryGetValue(norm, out var existing))
            return existing.Id > 0 ? existing : null;

        Texture2D tex = default;
        if (AssetLoader.Exists(norm))
        {
            byte[] bytes = AssetLoader.ReadAllBytes(norm);
            if (bytes.Length > 0)
            {
                string ext = Path.GetExtension(norm);
                var img = Raylib.LoadImageFromMemory(string.IsNullOrWhiteSpace(ext) ? ".png" : ext, bytes);
                if (img.Width > 0 && img.Height > 0)
                {
                    tex = Raylib.LoadTextureFromImage(img);
                    Raylib.UnloadImage(img);
                    if (tex.Id > 0)
                    {
                        Raylib.SetTextureFilter(tex, TextureFilter.Bilinear);
                        var channels = _channelCache.Resolve(norm, generateMipmaps: true, TextureFilter.Bilinear);
                        _compositesByTextureId[(int)tex.Id] = new CompositeMaterial
                        {
                            Key = norm,
                            Albedo = CompositeTexture.Standalone(tex),
                            Normal = TextureOrEmpty(channels.Normal),
                            Specular = TextureOrEmpty(channels.Specular),
                            Emissive = TextureOrEmpty(channels.Emissive),
                        };
                    }
                }
            }
        }

        _textureCache[norm] = tex;
        return tex.Id > 0 ? tex : null;
    }

    internal static string? ResolveModelFileOnDisk(string vfsPath)
    {
        string norm = ObjModelLoader.NormalizePath(vfsPath).Replace('/', Path.DirectorySeparatorChar);
        string[] candidates =
        [
            norm,
            Path.Combine(Directory.GetCurrentDirectory(), norm),
            Path.Combine(Directory.GetCurrentDirectory(), "Assets", norm),
            Path.Combine(Directory.GetCurrentDirectory(), "package", "Assets", norm),
            Path.Combine(AppContext.BaseDirectory, "Assets", norm),
        ];

        for (int i = 0; i < candidates.Length; i++)
        {
            if (File.Exists(candidates[i]))
                return Path.GetFullPath(candidates[i]);
        }

        // Fallback: extract VFS-resident .glb/.gltf (e.g., packaged inside Assets.zip) to a deterministic temp file
        string forward = ObjModelLoader.NormalizePath(vfsPath);
        if (AssetLoader.Exists(forward))
        {
            byte[] bytes = AssetLoader.ReadAllBytes(forward);
            if (bytes.Length > 0)
            {
                string tempDir = Path.Combine(Path.GetTempPath(), "LunarRay_ModelCache");
                Directory.CreateDirectory(tempDir);
                string fileName = Path.GetFileName(forward);
                string dest = Path.Combine(tempDir, $"{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(forward)))[..12]}_{fileName}");
                if (!File.Exists(dest))
                    File.WriteAllBytes(dest, bytes);
                return dest;
            }
        }

        return null;
    }

    private static string ExtractAnimationName(in ModelAnimation anim, int index)
    {
        fixed (sbyte* ptr = anim.Name)
        {
            int len = 0;
            while (len < 32 && ptr[len] != 0)
                len++;
            if (len == 0)
                return $"clip_{index}";
            return Encoding.UTF8.GetString((byte*)ptr, len).Trim();
        }
    }

    private static string BuildCacheKey(string normPath, string normMtl, IReadOnlyDictionary<string, Color>? overrides)
    {
        if (overrides is null || overrides.Count == 0)
            return string.IsNullOrEmpty(normMtl) ? normPath : $"{normPath}|mtl={normMtl}";

        var sb = new StringBuilder(normPath.Length + 64);
        sb.Append(normPath);
        if (!string.IsNullOrEmpty(normMtl))
            sb.Append("|mtl=").Append(normMtl);
        foreach (var kv in overrides.OrderBy(static p => p.Key, StringComparer.OrdinalIgnoreCase))
            sb.Append('|').Append(kv.Key.ToLowerInvariant()).Append('=').Append(kv.Value.R).Append(',').Append(kv.Value.G).Append(',').Append(kv.Value.B).Append(',').Append(kv.Value.A);
        return sb.ToString();
    }

    public void Clear()
    {
        lock (_lock)
        {
            foreach (var asset in _assets.Values)
                asset.Dispose();
            _assets.Clear();
            _failed.Clear();

            if (Raylib.IsWindowReady())
            {
                foreach (var tex in _textureCache.Values)
                {
                    if (tex.Id > 0)
                        Raylib.UnloadTexture(tex);
                }
            }
            _textureCache.Clear();
            _compositesByTextureId.Clear();
            _channelCache.Clear();
            _defaultLitMaterial = null;
        }
    }

    public void Dispose() => Clear();
}
