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
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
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
/// Cached standalone skeletal animation clip bank loaded from an external .glb/.gltf/.iqm file
/// (e.g. KayKit shared rig packs like Rig_Medium_MovementBasic.glb).
/// </summary>
public sealed unsafe class LoadedAnimationBank : IDisposable
{
    public required string AssetPath { get; init; }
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

    public bool TryFindAnimationInfo(string clipName, out ModelAnimationInfo info)
    {
        info = default;
        if (string.IsNullOrWhiteSpace(clipName) || _animations.Count == 0)
            return false;

        string trimmed = clipName.Trim();
        for (int i = 0; i < _animations.Count; i++)
        {
            if (string.Equals(_animations[i].Name, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                info = _animations[i];
                return true;
            }
        }
        return false;
    }

    public void Dispose()
    {
        if (RawAnimations is not null && RawAnimationCount > 0)
        {
            // ModelAnimation allocations live in CPU memory (no OpenGL resources), so always free them.
            Raylib.UnloadModelAnimations(RawAnimations, RawAnimationCount);
            RawAnimations = null;
            RawAnimationCount = 0;
        }
        _animations.Clear();
    }
}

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
    internal bool UsesSharedMaterials { get; set; }
    internal ModelAnimation* RawAnimations { get; set; }
    internal int RawAnimationCount { get; set; }
    private readonly List<ModelAnimationInfo> _animations = [];
    private Transform[]? _blendPoseScratch;
    private bool _hasLastAppliedPose;
    private readonly Dictionary<(nint AnimBones, IReadOnlyDictionary<string, string>? BoneMap), int[]> _boneRemapCache = [];
    private Dictionary<string, int>? _boneNameIndex;
    public bool HasAppliedNonBindPose { get; private set; }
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

    public bool TryFindAnimationInfo(string clipName, out ModelAnimationInfo info)
    {
        info = default;
        if (string.IsNullOrWhiteSpace(clipName) || _animations.Count == 0)
            return false;

        string trimmed = clipName.Trim();
        for (int i = 0; i < _animations.Count; i++)
        {
            if (string.Equals(_animations[i].Name, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                info = _animations[i];
                return true;
            }
        }

        if (int.TryParse(trimmed, out int parsedIdx) && parsedIdx >= 0 && parsedIdx < _animations.Count)
        {
            info = _animations[parsedIdx];
            return true;
        }

        return false;
    }

    /// <summary>
    /// Evaluates a sub-frame interpolated pose (Lerp/Slerp between adjacent keyframes) and applies it
    /// to the cached Raylib model immediately before drawing.
    /// </summary>
    public bool TryApplyInterpolatedPose(int clipIndex, float framePos)
    {
        if (!HasRaylibModel || RawAnimations is null || clipIndex < 0 || clipIndex >= RawAnimationCount)
            return false;
        if (clipIndex >= _animations.Count || !_animations[clipIndex].IsValid || !Raylib.IsWindowReady())
            return false;

        ref var anim = ref RawAnimations[clipIndex];
        int frameCount = anim.FrameCount;
        int boneCount = anim.BoneCount;
        if (frameCount <= 0 || boneCount <= 0 || anim.FramePoses is null)
            return false;

        if (frameCount == 1)
        {
            Raylib.UpdateModelAnimation(RaylibModel, anim, 0);
            return true;
        }

        SampleClipIndices(framePos, frameCount, out int f0, out int f1, out float frac);
        if (frac <= 0.0001f || f0 == f1)
        {
            Raylib.UpdateModelAnimation(RaylibModel, anim, f0);
            return true;
        }

        EnsureBlendScratch(boneCount);
        Transform* pose0 = anim.FramePoses[f0];
        Transform* pose1 = anim.FramePoses[f1];
        if (pose0 is null || pose1 is null)
            return false;

        for (int b = 0; b < boneCount; b++)
            _blendPoseScratch![b] = LerpTransform(pose0[b], pose1[b], frac);

        return ApplyScratchPose(anim);
    }

    /// <summary>
    /// Crossfades between two sub-frame interpolated clips (weight 0 = clipA, weight 1 = clipB)
    /// into a reusable scratch pose buffer and applies it to the cached Raylib model.
    /// </summary>
    public bool TryApplyBlendedPose(int clipIndexA, float framePosA, int clipIndexB, float framePosB, float blendWeight)
    {
        if (!HasRaylibModel || RawAnimations is null)
            return false;
        if (clipIndexA < 0 || clipIndexA >= RawAnimationCount || clipIndexB < 0 || clipIndexB >= RawAnimationCount)
            return TryApplyInterpolatedPose(clipIndexB, framePosB);
        return TryApplyBlendedExternalPose(ref RawAnimations[clipIndexA], framePosA, ref RawAnimations[clipIndexB], framePosB, blendWeight);
    }

    /// <summary>
    /// Applies a single sub-frame interpolated clip from either this model or an external LoadedAnimationBank,
    /// automatically remapping bone indices by bone name so shared rig packs work regardless of joint export order.
    /// </summary>
    public bool TryApplyExternalInterpolatedPose(ref ModelAnimation anim, float framePos, IReadOnlyDictionary<string, string>? boneMap = null)
    {
        if (!HasRaylibModel || !Raylib.IsWindowReady())
            return false;

        int modelBoneCount = RaylibModel.BoneCount;
        int frameCount = anim.FrameCount;
        int animBoneCount = anim.BoneCount;
        if (modelBoneCount <= 0 || frameCount <= 0 || animBoneCount <= 0 || anim.FramePoses is null)
            return false;

        SampleClipIndices(framePos, frameCount, out int f0, out int f1, out float frac);
        Transform* pose0 = anim.FramePoses[f0];
        Transform* pose1 = anim.FramePoses[f1];
        if (pose0 is null || pose1 is null)
            return false;

        int[] remap = GetOrBuildBoneRemap(anim, boneMap);
        EnsureBlendScratch(modelBoneCount);

        for (int b = 0; b < modelBoneCount; b++)
        {
            int src = remap[b];
            if (src >= 0 && src < animBoneCount)
                _blendPoseScratch![b] = (frac > 0.0001f && f0 != f1) ? LerpTransform(pose0[src], pose1[src], frac) : pose0[src];
            else if (RaylibModel.BindPose is not null)
                _blendPoseScratch![b] = RaylibModel.BindPose[b];
        }

        return ApplyScratchPose(anim);
    }

    /// <summary>
    /// Crossfades between two sub-frame interpolated clips from any compatible source (embedded or external bank),
    /// remapping both clips onto the target model's bone order by bone name (with optional explicit boneMap overrides).
    /// </summary>
    public bool TryApplyBlendedExternalPose(
        ref ModelAnimation animA,
        float framePosA,
        ref ModelAnimation animB,
        float framePosB,
        float blendWeight,
        IReadOnlyDictionary<string, string>? boneMap = null)
    {
        float w = Math.Clamp(blendWeight, 0f, 1f);
        if (w <= 0.0001f)
            return TryApplyExternalInterpolatedPose(ref animA, framePosA, boneMap);
        if (w >= 0.9999f)
            return TryApplyExternalInterpolatedPose(ref animB, framePosB, boneMap);

        if (!HasRaylibModel || !Raylib.IsWindowReady())
            return false;

        int modelBoneCount = RaylibModel.BoneCount;
        if (modelBoneCount <= 0 || animA.BoneCount <= 0 || animB.BoneCount <= 0 ||
            animA.FrameCount <= 0 || animB.FrameCount <= 0 ||
            animA.FramePoses is null || animB.FramePoses is null)
            return TryApplyExternalInterpolatedPose(ref animB, framePosB, boneMap);

        SampleClipIndices(framePosA, animA.FrameCount, out int a0, out int a1, out float fa);
        SampleClipIndices(framePosB, animB.FrameCount, out int b0, out int b1, out float fb);

        Transform* poseA0 = animA.FramePoses[a0];
        Transform* poseA1 = animA.FramePoses[a1];
        Transform* poseB0 = animB.FramePoses[b0];
        Transform* poseB1 = animB.FramePoses[b1];
        if (poseA0 is null || poseA1 is null || poseB0 is null || poseB1 is null)
            return TryApplyExternalInterpolatedPose(ref animB, framePosB, boneMap);

        int[] remapA = GetOrBuildBoneRemap(animA, boneMap);
        int[] remapB = GetOrBuildBoneRemap(animB, boneMap);
        EnsureBlendScratch(modelBoneCount);

        for (int b = 0; b < modelBoneCount; b++)
        {
            int srcA = remapA[b];
            int srcB = remapB[b];
            Transform bind = RaylibModel.BindPose is not null ? RaylibModel.BindPose[b] : new Transform { Scale = Vector3.One, Rotation = Quaternion.Identity };

            Transform tA = (srcA >= 0 && srcA < animA.BoneCount)
                ? ((fa > 0.0001f && a0 != a1) ? LerpTransform(poseA0[srcA], poseA1[srcA], fa) : poseA0[srcA])
                : bind;
            Transform tB = (srcB >= 0 && srcB < animB.BoneCount)
                ? ((fb > 0.0001f && b0 != b1) ? LerpTransform(poseB0[srcB], poseB1[srcB], fb) : poseB0[srcB])
                : bind;

            _blendPoseScratch![b] = LerpTransform(tA, tB, w);
        }

        return ApplyScratchPose(animB);
    }

    private int[] GetOrBuildBoneRemap(in ModelAnimation anim, IReadOnlyDictionary<string, string>? boneMap = null)
    {
        bool hasCustomMap = boneMap is { Count: > 0 };
        if (hasCustomMap)
        {
            // Runtime maps are caller-owned dictionaries that are replaced/cleared over
            // time; caching them here would retain every obsolete dictionary (strong key)
            // until the shared model unloads. Compute fresh so only active maps are used.
            return BuildBoneRemap(anim, boneMap);
        }
        nint key = (nint)anim.Bones;
        var cacheKey = (key, (IReadOnlyDictionary<string, string>?)null);
        if (key != 0 && _boneRemapCache.TryGetValue(cacheKey, out var cached) && cached.Length == RaylibModel.BoneCount)
            return cached;

        int[] remap = BuildBoneRemap(anim, boneMap: null);

        if (key != 0)
            _boneRemapCache[cacheKey] = remap;
        return remap;
    }

    private int[] BuildBoneRemap(in ModelAnimation anim, IReadOnlyDictionary<string, string>? boneMap = null)
    {
        bool hasCustomMap = boneMap is { Count: > 0 };
        int modelBones = RaylibModel.BoneCount;
        var remap = new int[modelBones];
        if (RaylibModel.Bones is null || anim.Bones is null || anim.BoneCount <= 0)
        {
            for (int i = 0; i < modelBones; i++)
                remap[i] = i < anim.BoneCount ? i : -1;
            return remap;
        }

        var animByName = new Dictionary<string, int>(anim.BoneCount, StringComparer.OrdinalIgnoreCase);
        for (int j = 0; j < anim.BoneCount; j++)
        {
            string name = ExtractBoneName(anim.Bones[j]);
            if (!string.IsNullOrEmpty(name))
                animByName.TryAdd(name, j);
        }

        for (int i = 0; i < modelBones; i++)
        {
            string modelName = ExtractBoneName(RaylibModel.Bones[i]);
            string lookupName = modelName;
            if (hasCustomMap && !string.IsNullOrEmpty(modelName) && boneMap!.TryGetValue(modelName, out var mappedName) && !string.IsNullOrWhiteSpace(mappedName))
                lookupName = mappedName.Trim();

            if (!string.IsNullOrEmpty(lookupName) && animByName.TryGetValue(lookupName, out int mapped))
                remap[i] = mapped;
            else
                remap[i] = -1;
        }

        return remap;
    }

    private static string ExtractBoneName(in BoneInfo bone)
    {
        fixed (sbyte* ptr = bone.Name)
        {
            int len = 0;
            while (len < 32 && ptr[len] != 0)
                len++;
            if (len == 0)
                return string.Empty;
            return Encoding.UTF8.GetString((byte*)ptr, len).Trim();
        }
    }

    private void EnsureBlendScratch(int boneCount)
    {
        if (_blendPoseScratch is null || _blendPoseScratch.Length < boneCount)
            _blendPoseScratch = new Transform[boneCount];
    }

    /// <summary>
    /// Returns the model-space transform matrix for a named bone using the most recently applied
    /// animation pose (or the model's bind pose when no animation has been applied yet).
    /// </summary>
    public bool TryGetBoneTransform(string boneName, out Matrix4x4 boneModelMatrix)
    {
        boneModelMatrix = Matrix4x4.Identity;
        if (!HasRaylibModel || RaylibModel.BoneCount <= 0 || RaylibModel.Bones is null || string.IsNullOrWhiteSpace(boneName))
            return false;

        if (_boneNameIndex is null)
        {
            _boneNameIndex = new Dictionary<string, int>(RaylibModel.BoneCount, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < RaylibModel.BoneCount; i++)
            {
                string name = ExtractBoneName(RaylibModel.Bones[i]);
                if (!string.IsNullOrEmpty(name))
                    _boneNameIndex.TryAdd(name, i);
            }
        }

        if (!_boneNameIndex.TryGetValue(boneName.Trim(), out int idx) || idx < 0 || idx >= RaylibModel.BoneCount)
            return false;

        Transform t;
        if (_hasLastAppliedPose && _blendPoseScratch is not null && idx < _blendPoseScratch.Length)
            t = _blendPoseScratch[idx];
        else if (RaylibModel.BindPose is not null)
            t = RaylibModel.BindPose[idx];
        else
            return false;

        boneModelMatrix = Matrix4x4.CreateScale(t.Scale)
                        * Matrix4x4.CreateFromQuaternion(t.Rotation)
                        * Matrix4x4.CreateTranslation(t.Translation);
        return true;
    }

    /// <summary>
    /// Resets the shared model's skinned vertices back to its bind pose so entities without an
    /// active animation do not inherit another entity's last applied pose.
    /// </summary>
    public bool TryApplyBindPose()
    {
        if (!HasAppliedNonBindPose || !HasRaylibModel || !Raylib.IsWindowReady())
            return false;
        int modelBoneCount = RaylibModel.BoneCount;
        if (modelBoneCount <= 0 || RaylibModel.BindPose is null)
            return false;

        EnsureBlendScratch(modelBoneCount);
        for (int b = 0; b < modelBoneCount; b++)
            _blendPoseScratch![b] = RaylibModel.BindPose[b];

        fixed (Transform* posePtr = _blendPoseScratch)
        {
            Transform* singleFrame = posePtr;
            ModelAnimation bindAnim = default;
            Unsafe.AsRef(in bindAnim.BoneCount) = modelBoneCount;
            Unsafe.AsRef(in bindAnim.FrameCount) = 1;
            *(BoneInfo**)((byte*)&bindAnim + (int)Marshal.OffsetOf<ModelAnimation>(nameof(ModelAnimation.Bones))) = RaylibModel.Bones;
            *(Transform***)((byte*)&bindAnim + (int)Marshal.OffsetOf<ModelAnimation>(nameof(ModelAnimation.FramePoses))) = &singleFrame;
            Raylib.UpdateModelAnimation(RaylibModel, bindAnim, 0);
            HasAppliedNonBindPose = false;
            _hasLastAppliedPose = false;
            return true;
        }
    }

    private bool ApplyScratchPose(in ModelAnimation template)
    {
        fixed (Transform* posePtr = _blendPoseScratch)
        {
            Transform* singleFrame = posePtr;
            ModelAnimation blended = template;
            Unsafe.AsRef(in blended.BoneCount) = RaylibModel.BoneCount;
            Unsafe.AsRef(in blended.FrameCount) = 1;
            *(BoneInfo**)((byte*)&blended + (int)Marshal.OffsetOf<ModelAnimation>(nameof(ModelAnimation.Bones))) = RaylibModel.Bones;
            *(Transform***)((byte*)&blended + (int)Marshal.OffsetOf<ModelAnimation>(nameof(ModelAnimation.FramePoses))) = &singleFrame;
            Raylib.UpdateModelAnimation(RaylibModel, blended, 0);
            _hasLastAppliedPose = true;
            HasAppliedNonBindPose = true;
            return true;
        }
    }

    private static void SampleClipIndices(float framePos, int frameCount, out int f0, out int f1, out float frac)
    {
        if (frameCount <= 1)
        {
            f0 = 0;
            f1 = 0;
            frac = 0f;
            return;
        }

        float clamped = Math.Clamp(framePos, 0f, frameCount - 1);
        f0 = (int)MathF.Floor(clamped);
        f1 = Math.Min(f0 + 1, frameCount - 1);
        frac = clamped - f0;
    }

    private static Transform LerpTransform(in Transform a, in Transform b, float t) => new()
    {
        Translation = Vector3.Lerp(a.Translation, b.Translation, t),
        Rotation = Quaternion.Slerp(a.Rotation, b.Rotation, t),
        Scale = Vector3.Lerp(a.Scale, b.Scale, t),
    };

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
            Raylib.UnloadModelAnimations(RawAnimations, RawAnimationCount);
            RawAnimations = null;
            RawAnimationCount = 0;
        }
        _animations.Clear();
        _boneRemapCache.Clear();
        _boneNameIndex = null;
        _hasLastAppliedPose = false;
        HasAppliedNonBindPose = false;

        if (HasRaylibModel)
        {
            if (windowReady)
            {
                if (UsesSharedMaterials && RaylibModel.Materials is not null)
                {
                    for (int m = 0; m < RaylibModel.MaterialCount; m++)
                    {
                        var maps = RaylibModel.Materials[m].Maps;
                        if (maps is null) continue;
                        maps[(int)MaterialMapIndex.Albedo].Texture = default;
                        maps[(int)MaterialMapIndex.Normal].Texture = default;
                        maps[(int)MaterialMapIndex.Metalness].Texture = default;
                        maps[(int)MaterialMapIndex.Roughness].Texture = default;
                    }
                }
                Raylib.UnloadModel(RaylibModel);
            }
            RaylibModel = default;
            HasRaylibModel = false;
            UsesSharedMaterials = false;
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
    private readonly Dictionary<string, LoadedAnimationBank> _animationBanks = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _loadingBanks = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failed = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failedBanks = new(StringComparer.OrdinalIgnoreCase);
    private int _cacheGeneration;
    private double _lastBudgetFrameTime = -1.0;
    private int _frameAttachmentUploads;
    private const int MaxAttachmentUploadsPerFrame = 1;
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

    /// <summary>
    /// Returns true if the given model path is already GPU-uploaded in the cache (0ms draw cost).
    /// </summary>
    public bool IsGpuCached(string modelPath)
    {
        if (string.IsNullOrWhiteSpace(modelPath))
            return false;
        string normPath = ObjModelLoader.NormalizePath(modelPath);
        lock (_lock)
        {
            return _assets.TryGetValue(normPath, out var existing) && existing.GpuReady;
        }
    }

    /// <summary>
    /// Frame-budget gate for lazy GPU uploads of modular clothing/equipment attachments so
    /// spawning a character with many uncached parts spreads uploads across a few frames instead of hitching.
    /// </summary>
    public bool TryConsumeAttachmentUploadBudget()
    {
        double now = Raylib.IsWindowReady() ? Raylib.GetTime() : 0.0;
        if (Math.Abs(now - _lastBudgetFrameTime) > 1e-6)
        {
            _lastBudgetFrameTime = now;
            _frameAttachmentUploads = 0;
        }

        if (_frameAttachmentUploads >= MaxAttachmentUploadsPerFrame)
            return false;

        _frameAttachmentUploads++;
        return true;
    }

    /// <summary>
    /// Marks this frame's model upload budget as spent when a base model uploads synchronously,
    /// so modular clothing/equipment attachments defer to the next frame instead of stacking on frame 1.
    /// </summary>
    internal void MarkBaseModelUploadedThisFrame()
    {
        double now = Raylib.IsWindowReady() ? Raylib.GetTime() : 0.0;
        if (Math.Abs(now - _lastBudgetFrameTime) > 1e-6)
        {
            _lastBudgetFrameTime = now;
            _frameAttachmentUploads = 0;
        }
        _frameAttachmentUploads = MaxAttachmentUploadsPerFrame;
    }

    /// <summary>
    /// Incrementally warms up uncached models/clothing/equipment referenced by live entities
    /// (ideal to call once per frame during the Loading screen). Returns true if more remain.
    /// </summary>
    public bool WarmupEntityModelsStep(LunarRay.Core.Entities.EntityManager? entities, Shader? litShader, int maxUploads = 2)
    {
        if (entities is null || !Raylib.IsWindowReady() || maxUploads <= 0)
            return false;

        int uploaded = 0;
        foreach (var ent in entities.GetAll())
        {
            if (!ent.IsAlive) continue;

            if (!string.IsNullOrWhiteSpace(ent.VisualModel) && !IsGpuCached(ent.VisualModel))
            {
                GetOrLoad(ent.VisualModel, ensureGpu: true, ent.VisualMtlOverride, ent.VisualMaterialColors, litShader);
                if (++uploaded >= maxUploads)
                    return true;
            }

            if (ent.Equipment is { HasAny: true } eq)
            {
                foreach (var part in eq.Clothing.Values)
                {
                    if (part.Visible && !string.IsNullOrWhiteSpace(part.ModelPath) && !IsGpuCached(part.ModelPath))
                    {
                        GetOrLoad(part.ModelPath, ensureGpu: true, litShader: litShader);
                        if (++uploaded >= maxUploads)
                            return true;
                    }
                }
                foreach (var item in eq.Equipment.Values)
                {
                    if (item.Visible && !string.IsNullOrWhiteSpace(item.ModelPath) && !IsGpuCached(item.ModelPath))
                    {
                        GetOrLoad(item.ModelPath, ensureGpu: true, litShader: litShader);
                        if (++uploaded >= maxUploads)
                            return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Starts background CPU parsing of all external animation banks referenced by registered prefabs.
    /// Safe to call during world startup/loading so skeletal clips are ready without stalling the render thread.
    /// </summary>
    public void WarmupPrefabAnimationBanks(LunarRay.Core.World.Content.WorldContentRegistry registry)
    {
        if (registry is null || !Raylib.IsWindowReady())
            return;

        foreach (var prefab in registry.Prefabs.Values)
        {
            if (prefab.Animation?.Sources is not { Count: > 0 } sources)
                continue;
            for (int i = 0; i < sources.Count; i++)
                PreloadAnimationBankAsync(sources[i]);
        }
    }

    /// <summary>
    /// Non-blocking lookup for a cached external animation bank. If not yet loaded, kicks off
    /// background CPU parsing via <see cref="PreloadAnimationBankAsync"/> and returns null until ready.
    /// </summary>
    public LoadedAnimationBank? TryGetOrBeginLoadAnimationBank(string animationPath)
    {
        if (string.IsNullOrWhiteSpace(animationPath) || !SupportsAnimations(animationPath) || !Raylib.IsWindowReady())
            return null;

        string normPath = ObjModelLoader.NormalizePath(animationPath);
        lock (_lock)
        {
            if (_animationBanks.TryGetValue(normPath, out var existing))
                return existing;
            if (_failedBanks.Contains(normPath))
                return null;
        }

        PreloadAnimationBankAsync(animationPath);
        return null;
    }

    /// <summary>
    /// Parses an external skeletal animation bank (.glb/.gltf/.iqm) on a background thread.
    /// Raylib's LoadModelAnimations performs pure CPU parsing (no OpenGL calls), avoiding main-thread stalls.
    /// </summary>
    public void PreloadAnimationBankAsync(string animationPath)
    {
        if (string.IsNullOrWhiteSpace(animationPath) || !SupportsAnimations(animationPath) || !Raylib.IsWindowReady())
            return;

        string normPath = ObjModelLoader.NormalizePath(animationPath);
        int generation;
        lock (_lock)
        {
            if (_animationBanks.ContainsKey(normPath) || _failedBanks.Contains(normPath) || !_loadingBanks.Add(normPath))
                return;
            generation = _cacheGeneration;
        }

        string? fullPath = ResolveModelFileOnDisk(normPath);
        if (string.IsNullOrEmpty(fullPath))
        {
            lock (_lock)
            {
                _loadingBanks.Remove(normPath);
                _failedBanks.Add(normPath);
            }
            return;
        }

        _ = Task.Run(() =>
        {
            LoadedAnimationBank? loaded = null;
            try
            {
                loaded = LoadAnimationBankFromDisk(normPath, fullPath);
            }
            catch
            {
                loaded = null;
            }

            lock (_lock)
            {
                _loadingBanks.Remove(normPath);
                if (generation != _cacheGeneration)
                {
                    loaded?.Dispose();
                    return;
                }

                if (loaded is not null)
                    _animationBanks[normPath] = loaded;
                else
                    _failedBanks.Add(normPath);
            }
        });
    }

    /// <summary>
    /// Loads and caches an external animation clip bank (.glb/.gltf/.iqm/.m3d) synchronously.
    /// Prefer <see cref="TryGetOrBeginLoadAnimationBank"/> on the render thread to avoid frame hitches.
    /// </summary>
    public LoadedAnimationBank? GetOrLoadAnimationBank(string animationPath)
    {
        if (string.IsNullOrWhiteSpace(animationPath) || !SupportsAnimations(animationPath) || !Raylib.IsWindowReady())
            return null;

        string normPath = ObjModelLoader.NormalizePath(animationPath);
        lock (_lock)
        {
            if (_animationBanks.TryGetValue(normPath, out var existing))
                return existing;
            if (_failedBanks.Contains(normPath))
                return null;
        }

        string? fullPath = ResolveModelFileOnDisk(normPath);
        if (string.IsNullOrEmpty(fullPath))
        {
            lock (_lock) { _failedBanks.Add(normPath); }
            return null;
        }

        var bank = LoadAnimationBankFromDisk(normPath, fullPath);
        lock (_lock)
        {
            if (_animationBanks.TryGetValue(normPath, out var raced))
            {
                bank?.Dispose();
                return raced;
            }
            if (bank is not null)
                _animationBanks[normPath] = bank;
            else
                _failedBanks.Add(normPath);
            return bank;
        }
    }

    private static LoadedAnimationBank? LoadAnimationBankFromDisk(string normPath, string fullPath)
    {
        int animCount = 0;
        ModelAnimation* rawAnims = Raylib.LoadModelAnimations(fullPath, ref animCount);
        if (rawAnims is null || animCount <= 0)
        {
            if (rawAnims is not null)
                Raylib.UnloadModelAnimations(rawAnims, animCount);
            return null;
        }

        var bank = new LoadedAnimationBank
        {
            AssetPath = normPath,
            RawAnimations = rawAnims,
            RawAnimationCount = animCount,
        };
        var infos = new List<ModelAnimationInfo>(animCount);
        for (int i = 0; i < animCount; i++)
        {
            var anim = rawAnims[i];
            string name = ExtractAnimationName(anim, i);
            infos.Add(new ModelAnimationInfo(i, name, anim.FrameCount, anim.BoneCount, IsValid: anim.BoneCount > 0 && anim.FrameCount > 0));
        }
        bank.SetAnimationInfos(infos);
        return bank;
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

        if (fullPath.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase))
            DeduplicateGltfTextures(asset, fullPath);

        var bb = Raylib.GetModelBoundingBox(model);
        var span = bb.Max - bb.Min;
        asset.BoundsMin = bb.Min;
        asset.BoundsMax = bb.Max;
        asset.OriginOffset = new Vector3(
            -(bb.Min.X + (span.X * 0.5f)),
            -bb.Min.Y,
            -(bb.Min.Z + (span.Z * 0.5f)));
        asset.HorizontalRadius = MathF.Max(0.1f, new Vector2(span.X, span.Z).Length() * 0.5f);

        // Load skeletal animation clips when present (.gltf/.glb/.iqm/.m3d); skip .gltf files with no animations array.
        if (SupportsAnimations(asset.AssetPath) && (!fullPath.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase) || GltfHasAnimations(fullPath)))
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
        MarkBaseModelUploadedThisFrame();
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

    private static bool GltfHasAnimations(string fullPath)
    {
        try
        {
            using var fs = File.OpenRead(fullPath);
            using var doc = JsonDocument.Parse(fs);
            return doc.RootElement.TryGetProperty("animations", out var anims)
                && anims.ValueKind == JsonValueKind.Array
                && anims.GetArrayLength() > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Deduplicates GPU textures loaded by Raylib for external .gltf image URIs so modular
    /// character/clothing parts referencing the same PNGs share a single Texture2D in VRAM.
    /// </summary>
    private void DeduplicateGltfTextures(LoadedModelAsset asset, string fullPath)
    {
        if (!asset.HasRaylibModel || asset.RaylibModel.Materials is null || asset.RaylibModel.MaterialCount <= 0)
            return;

        try
        {
            using var fs = File.OpenRead(fullPath);
            using var doc = JsonDocument.Parse(fs);
            var root = doc.RootElement;
            if (!root.TryGetProperty("materials", out var mats) || mats.ValueKind != JsonValueKind.Array ||
                !root.TryGetProperty("textures", out var texs) || texs.ValueKind != JsonValueKind.Array ||
                !root.TryGetProperty("images", out var imgs) || imgs.ValueKind != JsonValueKind.Array)
                return;

            string dir = Path.GetDirectoryName(asset.AssetPath)?.Replace('\\', '/') ?? string.Empty;

            string? ResolveImageVfsPath(JsonElement matElem, string propName, string? nestedProp = null)
            {
                JsonElement target = matElem;
                if (nestedProp is not null)
                {
                    if (!target.TryGetProperty(nestedProp, out target) || target.ValueKind != JsonValueKind.Object)
                        return null;
                }
                if (!target.TryGetProperty(propName, out var texRef) || texRef.ValueKind != JsonValueKind.Object)
                    return null;
                if (!texRef.TryGetProperty("index", out var idxProp) || !idxProp.TryGetInt32(out int texIdx))
                    return null;
                if (texIdx < 0 || texIdx >= texs.GetArrayLength())
                    return null;
                var texObj = texs[texIdx];
                if (!texObj.TryGetProperty("source", out var srcProp) || !srcProp.TryGetInt32(out int imgIdx))
                    return null;
                if (imgIdx < 0 || imgIdx >= imgs.GetArrayLength())
                    return null;
                if (!imgs[imgIdx].TryGetProperty("uri", out var uriProp) || uriProp.ValueKind != JsonValueKind.String)
                    return null;
                string? uri = uriProp.GetString();
                if (string.IsNullOrWhiteSpace(uri) || uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    return null;
                return ObjModelLoader.NormalizePath(string.IsNullOrEmpty(dir) ? uri : $"{dir}/{uri}");
            }

            // Raylib material[0] is the default material; glTF materials start at index 1 when MaterialCount == mats + 1.
            int matCount = mats.GetArrayLength();
            int offset = asset.RaylibModel.MaterialCount == matCount + 1 ? 1 : 0;

            void ShareSlot(ref Material mat, MaterialMapIndex slot, string? vfsKey)
            {
                if (string.IsNullOrEmpty(vfsKey) || mat.Maps is null)
                    return;
                var current = mat.Maps[(int)slot].Texture;
                if (current.Id <= 0)
                    return;

                if (_textureCache.TryGetValue(vfsKey, out var cached) && cached.Id > 0)
                {
                    if (cached.Id != current.Id)
                    {
                        Raylib.UnloadTexture(current);
                        mat.Maps[(int)slot].Texture = cached;
                    }
                    asset.UsesSharedMaterials = true;
                }
                else
                {
                    _textureCache[vfsKey] = current;
                    asset.UsesSharedMaterials = true;
                }
            }

            for (int i = 0; i < matCount && (i + offset) < asset.RaylibModel.MaterialCount; i++)
            {
                var matElem = mats[i];
                ref var rlMat = ref asset.RaylibModel.Materials[i + offset];
                ShareSlot(ref rlMat, MaterialMapIndex.Albedo, ResolveImageVfsPath(matElem, "baseColorTexture", "pbrMetallicRoughness"));
                ShareSlot(ref rlMat, MaterialMapIndex.Normal, ResolveImageVfsPath(matElem, "normalTexture"));
                ShareSlot(ref rlMat, MaterialMapIndex.Metalness, ResolveImageVfsPath(matElem, "metallicRoughnessTexture"));
            }
        }
        catch
        {
            // Keep Raylib's directly loaded textures if JSON inspection fails.
        }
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
                if (Path.GetExtension(forward).Equals(".gltf", StringComparison.OrdinalIgnoreCase))
                    ExtractGltfBufferSiblings(forward, bytes, tempDir);
                return dest;
            }
        }

        return null;
    }

    /// <summary>
    /// Co-extracts external buffer files referenced by a VFS-resident .gltf (e.g. the sibling
    /// <c>.bin</c> geometry blob) next to the extracted temp file, so Raylib can resolve the
    /// glTF's relative URIs when loose files are unavailable (Assets.zip packaging).
    /// Best-effort: failures never block loading the .gltf itself.
    /// </summary>
    private static void ExtractGltfBufferSiblings(string gltfVfsPath, byte[] gltfBytes, string tempDir)
    {
        try
        {
            string? vfsDir = null;
            int slash = gltfVfsPath.LastIndexOf('/');
            if (slash >= 0)
                vfsDir = gltfVfsPath[..slash];

            var uris = new HashSet<string>(StringComparer.Ordinal)
            {
                Path.GetFileNameWithoutExtension(gltfVfsPath) + ".bin",
            };
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(gltfBytes);
                if (doc.RootElement.TryGetProperty("buffers", out var buffers)
                    && buffers.ValueKind == System.Text.Json.JsonValueKind.Array)
                {
                    foreach (var buffer in buffers.EnumerateArray())
                    {
                        if (buffer.TryGetProperty("uri", out var uriProp)
                            && uriProp.ValueKind == System.Text.Json.JsonValueKind.String
                            && !string.IsNullOrWhiteSpace(uriProp.GetString()))
                        {
                            string uri = uriProp.GetString()!.Trim();
                            if (!uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                                uris.Add(uri);
                        }
                    }
                }
            }
            catch
            {
                // Tolerate malformed JSON: the same-basename .bin fallback above still applies.
            }

            string tempRoot = Path.GetFullPath(tempDir);
            foreach (string uri in uris)
            {
                if (uri.Contains("..", StringComparison.Ordinal))
                    continue;
                string vfsPath = vfsDir is null ? uri : vfsDir + "/" + uri.TrimStart('/');
                if (!AssetLoader.Exists(vfsPath))
                    continue;
                string dest = Path.GetFullPath(Path.Combine(tempDir, uri.Replace('/', Path.DirectorySeparatorChar)));
                if (!dest.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (File.Exists(dest))
                    continue;
                string? destDir = Path.GetDirectoryName(dest);
                if (destDir is not null)
                    Directory.CreateDirectory(destDir);
                File.WriteAllBytes(dest, AssetLoader.ReadAllBytes(vfsPath));
            }
        }
        catch
        {
            // Best-effort sibling extraction; the caller still returns the .gltf path.
        }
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
            _cacheGeneration++;
            foreach (var asset in _assets.Values)
                asset.Dispose();
            _assets.Clear();
            foreach (var bank in _animationBanks.Values)
                bank.Dispose();
            _animationBanks.Clear();
            _loadingBanks.Clear();
            _failed.Clear();
            _failedBanks.Clear();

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
