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
using LunarRay.Core.Entities;
using LunarRay.Core.Rendering;
using MoonSharp.Interpreter;
using Raylib_cs;

namespace LunarRay.Core.Animation;

/// <summary>
/// YAML specification for a bone-socket equipment slot inside a prefab's <c>equipment:</c> map.
/// </summary>
public sealed class PrefabEquipmentSlotSpec
{
    public string Bone { get; init; } = string.Empty;
    public string Model { get; init; } = string.Empty;
    public float[]? Offset { get; init; }
    public float[]? Rotation { get; init; }
    public float[]? Scale { get; init; }
    public int[]? Tint { get; init; }
    public bool Visible { get; init; } = true;
}

/// <summary>
/// A skinned modular clothing/hair mesh sharing the entity's skeleton and evaluated animation pose.
/// </summary>
public sealed record SkinnedClothingPart(
    string Slot,
    string ModelPath,
    Color? Tint = null,
    bool Visible = true);

/// <summary>
/// A rigid or animated model attached to a named bone socket on the entity's skeleton
/// (e.g. a sword or bow in <c>hand_r</c>, or a quiver on <c>spine_03</c>).
/// </summary>
public sealed record SocketEquipmentItem(
    string Slot,
    string BoneName,
    string ModelPath,
    Vector3 LocalOffset,
    Vector3 LocalRotationDeg,
    Vector3 LocalScale,
    Color? Tint = null,
    bool Visible = true);

/// <summary>
/// Per-entity modular clothing (skinned attachments) and bone-socket equipment manager.
/// </summary>
public sealed class EntityEquipmentComponent
{
    private readonly Dictionary<string, SkinnedClothingPart> _clothing = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SocketEquipmentItem> _equipment = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, SkinnedClothingPart> Clothing => _clothing;
    public IReadOnlyDictionary<string, SocketEquipmentItem> Equipment => _equipment;
    public bool HasAny => _clothing.Count > 0 || _equipment.Count > 0;

    public void Wear(string slot, string modelPath, Color? tint = null, bool visible = true)
    {
        if (string.IsNullOrWhiteSpace(slot) || string.IsNullOrWhiteSpace(modelPath))
            return;

        if (!ModelAssetCache.TryValidateAssetPath(modelPath, out string normModel, requireSupportedModelExtension: true))
            throw new ArgumentException($"Invalid clothing model path '{modelPath}'.", nameof(modelPath));

        string key = slot.Trim();
        _clothing[key] = new SkinnedClothingPart(key, normModel, tint, visible);
    }

    public bool RemoveClothing(string slot)
        => !string.IsNullOrWhiteSpace(slot) && _clothing.Remove(slot.Trim());

    public void ClearClothing() => _clothing.Clear();

    private static bool IsFinite(Vector3 v)
        => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    public void Equip(
        string slot,
        string boneName,
        string modelPath,
        Vector3? localOffset = null,
        Vector3? localRotationDeg = null,
        Vector3? localScale = null,
        Color? tint = null,
        bool visible = true)
    {
        if (string.IsNullOrWhiteSpace(slot) || string.IsNullOrWhiteSpace(boneName) || string.IsNullOrWhiteSpace(modelPath))
            return;

        if (!ModelAssetCache.TryValidateAssetPath(modelPath, out string normModel, requireSupportedModelExtension: true))
            throw new ArgumentException($"Invalid equipment model path '{modelPath}'.", nameof(modelPath));

        var offset = localOffset ?? Vector3.Zero;
        var rot = localRotationDeg ?? Vector3.Zero;
        var rawScale = localScale ?? Vector3.One;

        if (!IsFinite(offset))
            throw new ArgumentOutOfRangeException(nameof(localOffset), "Equipment offset components must be finite.");
        if (!IsFinite(rot))
            throw new ArgumentOutOfRangeException(nameof(localRotationDeg), "Equipment rotation components must be finite.");
        if (!IsFinite(rawScale))
            throw new ArgumentOutOfRangeException(nameof(localScale), "Equipment scale components must be finite.");

        string key = slot.Trim();
        var scale = new Vector3(
            MathF.Max(0.001f, rawScale.X),
            MathF.Max(0.001f, rawScale.Y),
            MathF.Max(0.001f, rawScale.Z));

        _equipment[key] = new SocketEquipmentItem(
            key,
            boneName.Trim(),
            normModel,
            offset,
            rot,
            scale,
            tint,
            visible);
    }

    public bool Unequip(string slot)
        => !string.IsNullOrWhiteSpace(slot) && _equipment.Remove(slot.Trim());

    public void ClearEquipment() => _equipment.Clear();

    public void ClearAll()
    {
        _clothing.Clear();
        _equipment.Clear();
    }

    public void ApplyPrefabDefaults(
        IReadOnlyDictionary<string, string>? clothing,
        IReadOnlyDictionary<string, PrefabEquipmentSlotSpec>? equipment)
    {
        if (clothing is { Count: > 0 })
        {
            foreach (var kv in clothing)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key)
                    && ModelAssetCache.TryValidateAssetPath(kv.Value, out string normModel, requireSupportedModelExtension: true))
                {
                    Wear(kv.Key, normModel);
                }
            }
        }

        if (equipment is { Count: > 0 })
        {
            foreach (var kv in equipment)
            {
                var spec = kv.Value;
                if (spec is null || string.IsNullOrWhiteSpace(spec.Bone)
                    || !ModelAssetCache.TryValidateAssetPath(spec.Model, out string normModel, requireSupportedModelExtension: true))
                    continue;

                Vector3 offset = spec.Offset is { Length: >= 3 } o ? new(o[0], o[1], o[2]) : Vector3.Zero;
                Vector3 rot = spec.Rotation is { Length: >= 3 } r ? new(r[0], r[1], r[2]) : Vector3.Zero;
                Vector3 scale = spec.Scale is { Length: >= 3 } s ? new(s[0], s[1], s[2])
                    : (spec.Scale is { Length: 1 } s1 ? new(s1[0], s1[0], s1[0]) : Vector3.One);
                Color? tint = spec.Tint is { Length: >= 3 } t
                    ? new Color(
                        Math.Clamp(t[0], 0, 255),
                        Math.Clamp(t[1], 0, 255),
                        Math.Clamp(t[2], 0, 255),
                        t.Length >= 4 ? Math.Clamp(t[3], 0, 255) : 255)
                    : null;

                Equip(kv.Key, spec.Bone, normModel, offset, rot, scale, tint, spec.Visible);
            }
        }
    }

    /// <summary>
    /// Draws all visible skinned clothing pieces and bone-socket equipment attached to an entity.
    /// Expects the base character's pose to have already been applied to <paramref name="baseModelAsset"/>.
    /// </summary>
    public void DrawAttachments(
        LoadedModelAsset baseModelAsset,
        Matrix4x4 baseWorldTransform,
        SkeletalAnimationState? skeletal,
        Material? litMat,
        Color baseTint)
    {
        if (!HasAny || !Raylib.IsWindowReady())
            return;

        // 1. Skinned modular clothing/hair (reuses exact baseWorldTransform + entity's evaluated pose)
        if (_clothing.Count > 0)
        {
            foreach (var part in _clothing.Values)
            {
                if (!part.Visible || string.IsNullOrWhiteSpace(part.ModelPath))
                    continue;

                if (!ModelAssetCache.Shared.IsGpuCached(part.ModelPath) && !ModelAssetCache.Shared.TryConsumeAttachmentUploadBudget())
                    continue;

                var partAsset = ModelAssetCache.Shared.GetOrLoad(part.ModelPath, ensureGpu: true, litShader: litMat?.Shader);
                if (partAsset is null)
                    continue;

                if (partAsset.HasRaylibModel)
                {
                    bool posed = false;
                    if (baseModelAsset.HasSkeleton)
                    {
                        if (baseModelAsset.HasLastAppliedPose)
                            posed = partAsset.TryApplyPoseFromBase(baseModelAsset);
                    }
                    else if (skeletal is { HasActiveClip: true })
                    {
                        posed = skeletal.ApplyPoseForDraw(partAsset, clipSourceAsset: baseModelAsset);
                    }

                    if (!posed && partAsset.HasAppliedNonBindPose)
                        partAsset.TryApplyBindPose();
                }

                ModelAssetCache.Shared.DrawModelAsset(partAsset, baseWorldTransform, litMat, part.Tint ?? baseTint);
            }
        }

        // 2. Bone-socket equipment (locked to named bone transform on baseModelAsset)
        if (_equipment.Count > 0)
        {
            foreach (var item in _equipment.Values)
            {
                if (!item.Visible || string.IsNullOrWhiteSpace(item.ModelPath) || string.IsNullOrWhiteSpace(item.BoneName))
                    continue;

                if (!baseModelAsset.TryGetBoneTransform(item.BoneName, out var boneModelMatrix))
                    continue;

                if (!ModelAssetCache.Shared.IsGpuCached(item.ModelPath) && !ModelAssetCache.Shared.TryConsumeAttachmentUploadBudget())
                    continue;

                var equipAsset = ModelAssetCache.Shared.GetOrLoad(item.ModelPath, ensureGpu: true, litShader: litMat?.Shader);
                if (equipAsset is null)
                    continue;

                if (equipAsset.HasRaylibModel && !ReferenceEquals(equipAsset, baseModelAsset) && equipAsset.HasAppliedNonBindPose)
                    equipAsset.TryApplyBindPose();

                var localMatrix = BuildLocalSocketMatrix(item.LocalOffset, item.LocalRotationDeg, item.LocalScale);
                var equipWorldTransform = localMatrix * boneModelMatrix * baseWorldTransform;
                ModelAssetCache.Shared.DrawModelAsset(equipAsset, equipWorldTransform, litMat, item.Tint ?? baseTint);
            }
        }
    }

    public static Matrix4x4 BuildLocalSocketMatrix(Vector3 offset, Vector3 rotationDeg, Vector3 scale)
    {
        const float deg2Rad = MathF.PI / 180f;
        var rot = Matrix4x4.CreateRotationX(rotationDeg.X * deg2Rad)
                * Matrix4x4.CreateRotationY(rotationDeg.Y * deg2Rad)
                * Matrix4x4.CreateRotationZ(rotationDeg.Z * deg2Rad);
        return Matrix4x4.CreateScale(scale) * rot * Matrix4x4.CreateTranslation(offset);
    }
}

/// <summary>
/// Lua-facing handle exposed as <c>ctx.entity.Equipment</c>.
/// Supports both camelCase and PascalCase methods for wearing modular clothing and equipping bone-socket items.
/// </summary>
[MoonSharpUserData]
public sealed class EntityEquipmentLuaHandle
{
    private readonly EntityNode _entity;

    internal EntityEquipmentLuaHandle(EntityNode entity)
    {
        _entity = entity ?? throw new ArgumentNullException(nameof(entity));
    }

    [LuaMember("Wear a skinned clothing model.", Parameters = "slot:string;modelPath:string;opts?:EquipmentWearOptions|nil")]
    public void Wear(string slot, string modelPath, DynValue? opts = null)
    {
        if (!_entity.IsAlive) return;
        Color? tint = null;
        bool visible = true;
        if (opts is { Type: DataType.Table, Table: var tbl })
        {
            tint = ParseOptionalTint(tbl.Get("tint"));
            var vis = tbl.Get("visible");
            if (!vis.IsNil()) visible = vis.CastToBool();
        }
        try
        {
            _entity.EnsureEquipment().Wear(slot, modelPath, tint, visible);
        }
        catch (ArgumentException ex)
        {
            throw new ScriptRuntimeException(ex.Message);
        }
    }
    [LuaMember("Wear a skinned clothing model.", Parameters = "slot:string;modelPath:string;opts?:EquipmentWearOptions|nil")]
    public void wear(string slot, string modelPath, DynValue? opts = null) => Wear(slot, modelPath, opts);

    public bool RemoveClothing(string slot) => _entity.Equipment?.RemoveClothing(slot) ?? false;
    public bool removeClothing(string slot) => RemoveClothing(slot);

    public void ClearClothing() => _entity.Equipment?.ClearClothing();
    public void clearClothing() => ClearClothing();

    [LuaMember("Get the equipped model path, if present.", Returns = "string|nil")]
    public string? GetClothing(string slot)
        => (_entity.Equipment is not null && !string.IsNullOrWhiteSpace(slot) && _entity.Equipment.Clothing.TryGetValue(slot.Trim(), out var part))
            ? part.ModelPath : null;
    [LuaMember("Get the equipped model path, if present.", Returns = "string|nil")]
    public string? getClothing(string slot) => GetClothing(slot);

    [LuaMember("Attach an equipment model to a bone.", Parameters = "slot:string;boneName:string;modelPath:string;opts?:EquipmentSocketOptions|nil")]
    public void Equip(string slot, string boneName, string modelPath, DynValue? opts = null)
    {
        if (!_entity.IsAlive) return;
        Vector3 offset = Vector3.Zero;
        Vector3 rotation = Vector3.Zero;
        Vector3 scale = Vector3.One;
        Color? tint = null;
        bool visible = true;

        if (opts is { Type: DataType.Table, Table: var tbl })
        {
            offset = ParseVec3(tbl.Get("offset"), Vector3.Zero);
            rotation = ParseVec3(tbl.Get("rotation"), Vector3.Zero);
            scale = ParseScale(tbl.Get("scale"), Vector3.One);
            tint = ParseOptionalTint(tbl.Get("tint"));
            var vis = tbl.Get("visible");
            if (!vis.IsNil()) visible = vis.CastToBool();
        }

        try
        {
            _entity.EnsureEquipment().Equip(slot, boneName, modelPath, offset, rotation, scale, tint, visible);
        }
        catch (ArgumentException ex)
        {
            throw new ScriptRuntimeException(ex.Message);
        }
    }
    [LuaMember("Attach an equipment model to a bone.", Parameters = "slot:string;boneName:string;modelPath:string;opts?:EquipmentSocketOptions|nil")]
    public void equip(string slot, string boneName, string modelPath, DynValue? opts = null) => Equip(slot, boneName, modelPath, opts);

    public bool Unequip(string slot) => _entity.Equipment?.Unequip(slot) ?? false;
    public bool unequip(string slot) => Unequip(slot);

    public void ClearEquipment() => _entity.Equipment?.ClearEquipment();
    public void clearEquipment() => ClearEquipment();

    [LuaMember("Get the equipped model path, if present.", Returns = "string|nil")]
    public string? GetEquipped(string slot)
        => (_entity.Equipment is not null && !string.IsNullOrWhiteSpace(slot) && _entity.Equipment.Equipment.TryGetValue(slot.Trim(), out var item))
            ? item.ModelPath : null;
    [LuaMember("Get the equipped model path, if present.", Returns = "string|nil")]
    public string? getEquipped(string slot) => GetEquipped(slot);

    private static Vector3 ParseVec3(DynValue val, Vector3 fallback)
    {
        if (val.Type != DataType.Table || val.Table is null)
            return fallback;
        var tbl = val.Table;
        float x = ReadNum(tbl, "x", 1, fallback.X);
        float y = ReadNum(tbl, "y", 2, fallback.Y);
        float z = ReadNum(tbl, "z", 3, fallback.Z);
        return new Vector3(x, y, z);
    }

    private static Vector3 ParseScale(DynValue val, Vector3 fallback)
    {
        if (val.Type == DataType.Number)
        {
            float s = (float)val.Number;
            return new Vector3(s, s, s);
        }
        return ParseVec3(val, fallback);
    }

    private static Color? ParseOptionalTint(DynValue val)
    {
        if (val.Type != DataType.Table || val.Table is null)
            return null;
        var tbl = val.Table;
        float rf = ReadNum(tbl, "r", 1, 255f);
        float gf = ReadNum(tbl, "g", 2, 255f);
        float bf = ReadNum(tbl, "b", 3, 255f);
        float af = ReadNum(tbl, "a", 4, 255f);
        if (!float.IsFinite(rf) || !float.IsFinite(gf) || !float.IsFinite(bf) || !float.IsFinite(af))
            throw new ScriptRuntimeException("Equipment tint components must be finite.");

        int r = (int)MathF.Round(rf);
        int g = (int)MathF.Round(gf);
        int b = (int)MathF.Round(bf);
        int a = (int)MathF.Round(af);
        return new Color(Math.Clamp(r, 0, 255), Math.Clamp(g, 0, 255), Math.Clamp(b, 0, 255), Math.Clamp(a, 0, 255));
    }

    private static float ReadNum(Table tbl, string name, int idx, float fallback)
    {
        var v = tbl.Get(name);
        if (v.Type == DataType.Number) return (float)v.Number;
        v = tbl.Get(idx);
        if (v.Type == DataType.Number) return (float)v.Number;
        return fallback;
    }
}
