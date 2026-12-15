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
using LunarRay.Core.Animation;
using LunarRay.Core.Entities;
using LunarRay.Core.Persistence;
using LunarRay.Core.Rendering;
using Raylib_cs;
using System.Runtime.CompilerServices;

namespace LunarRay.Core.Networking;

/// <summary>Public presentation/collision state. Private Lua state and access grants never leave the server.</summary>
public sealed record ReplicatedEntity
{
    public required string Id { get; init; }
    public required string Prefab { get; init; }
    public required string Name { get; init; }
    public float[] Position { get; init; } = [0, 0, 0];
    public float Yaw { get; init; }
    public float[]? Rotation { get; init; }
    public float[] Scale { get; init; } = [1, 1, 1];
    public float[] Size { get; init; } = [1, 1, 1];
    public float[] Offset { get; init; } = [0, 0, 0];
    public bool Solid { get; init; }
    public bool Visible { get; init; }
    public byte[] Color { get; init; } = [255, 255, 255, 255];
    public bool Emissive { get; init; }
    public float EmissionIntensity { get; init; }
    public string Shape { get; init; } = "box";
    public string? Texture { get; init; }
    public string? ActiveTexture { get; init; }
    public string? EmissiveTexture { get; init; }
    public string? Label { get; init; }
    public string? Model { get; init; }
    public string? Mtl { get; init; }
    public float[] VisualScale { get; init; } = [1, 1, 1];
    public float[] VisualOffset { get; init; } = [0, 0, 0];
    public string[] Tags { get; init; } = [];
    public Dictionary<string, SurfaceTextureOverride>? Surfaces { get; init; }
    public ReplicatedGrid? Grid { get; init; }
    public string? ParentId { get; init; }
    public int[]? SupportCell { get; init; }
    public float[]? AttachedOffset { get; init; }
    public float AttachedYaw { get; init; }
    public ReplicatedAnimationState? Animation { get; init; }
    public Dictionary<string, ReplicatedClothingPart>? Clothing { get; init; }
    public Dictionary<string, ReplicatedSocketEquipment>? Equipment { get; init; }

    internal static float[] Array(Vector3 v) => [v.X, v.Y, v.Z];
    internal static Vector3 Vector(float[] v) => v is {Length: 3} && v.All(float.IsFinite)
        ? new(v[0], v[1], v[2]) : throw new InvalidDataException("Invalid replicated vector.");

    public static ReplicatedEntity Capture(EntityNode entity) => new()
    {
        Id = entity.EntityId, Prefab = entity.PrefabId, Name = entity.DisplayName,
        Position = Array(entity.Position), Yaw = entity.GetYaw(),
        Rotation = (MathF.Abs(entity.RotationEulerDeg.X) > 1e-4f || MathF.Abs(entity.RotationEulerDeg.Z) > 1e-4f)
            ? Array(entity.RotationEulerDeg) : null,
        Scale = Array(entity.Scale),
        Size = Array(entity.LocalSize), Offset = Array(entity.LocalOffset), Solid = entity.IsSolid,
        Visible = entity.Visible, Color = [entity.Color.R, entity.Color.G, entity.Color.B, entity.Color.A],
        Emissive = entity.IsEmissive, EmissionIntensity = entity.EmissionIntensity,
        Shape = entity.VisualShape, Texture = entity.VisualTexture,
        ActiveTexture = entity.VisualActiveTexture, EmissiveTexture = entity.VisualEmissiveTexture,
        Label = entity.VisualLabel, Model = entity.VisualModel, Mtl = entity.VisualMtlOverride,
        VisualScale = Array(entity.VisualScale), VisualOffset = Array(entity.VisualOffset),
        Tags = entity.Tags.Order(StringComparer.Ordinal).ToArray(),
        Surfaces = entity.SurfaceOverrides is null ? null : new(entity.SurfaceOverrides),
        Grid = entity.VoxelGrid is null ? null : ReplicatedGrid.Capture(entity.VoxelGrid),
        ParentId = entity.ParentGrid?.EntityId,
        SupportCell = entity.AttachedSupportCell is { } cell ? [cell.X, cell.Y, cell.Z] : null,
        AttachedOffset = entity.ParentGrid is null ? null : Array(entity.AttachedLocalOffset),
        AttachedYaw = entity.AttachedLocalYawDeg,
        Animation = entity.SkeletalAnimation is { } anim ? ReplicatedAnimationState.Capture(anim) : null,
        Clothing = entity.Equipment is { Clothing.Count: > 0 } eqC
            ? eqC.Clothing.ToDictionary(kv => kv.Key, kv => ReplicatedClothingPart.Capture(kv.Value), StringComparer.OrdinalIgnoreCase)
            : null,
        Equipment = entity.Equipment is { Equipment.Count: > 0 } eqS
            ? eqS.Equipment.ToDictionary(kv => kv.Key, kv => ReplicatedSocketEquipment.Capture(kv.Value), StringComparer.OrdinalIgnoreCase)
            : null,
    };

    internal VoxelGridComponent? Validate(ReplicatedEntity? previous = null)
    {
        if (string.IsNullOrWhiteSpace(Id) || string.IsNullOrWhiteSpace(Prefab) || Name is null
            || Color is not {Length:4} || !float.IsFinite(Yaw) || !float.IsFinite(AttachedYaw) || Tags is null)
            throw new InvalidDataException("Invalid replicated entity.");
        _ = Vector(Position); _ = Vector(Scale); _ = Vector(Size); _ = Vector(Offset);
        _ = Vector(VisualScale); _ = Vector(VisualOffset);
        if (AttachedOffset is not null) _ = Vector(AttachedOffset);
        if (Rotation is not null) _ = Vector(Rotation);
        if (!float.IsFinite(EmissionIntensity)) throw new InvalidDataException("Invalid replicated emission intensity.");
        if (SupportCell is not null && SupportCell.Length != 3) throw new InvalidDataException("Invalid support cell.");
        ValidateAttachments();
        if (Grid is null) return null;
        if (Grid.HasSameGridBytes(previous?.Grid)) return null;
        return Grid.Restore();
    }

    internal bool SamePublicState(ReplicatedEntity other) => Id == other.Id && Prefab == other.Prefab && Name == other.Name
        && Yaw == other.Yaw && Solid == other.Solid && Visible == other.Visible && Emissive == other.Emissive
        && EmissionIntensity == other.EmissionIntensity
        && Shape == other.Shape && Texture == other.Texture && ActiveTexture == other.ActiveTexture && EmissiveTexture == other.EmissiveTexture
        && Label == other.Label && Model == other.Model && Mtl == other.Mtl && ParentId == other.ParentId && AttachedYaw == other.AttachedYaw
        && Position.SequenceEqual(other.Position) && Scale.SequenceEqual(other.Scale) && Size.SequenceEqual(other.Size)
        && (Rotation ?? []).SequenceEqual(other.Rotation ?? [])
        && Offset.SequenceEqual(other.Offset) && Color.SequenceEqual(other.Color) && VisualScale.SequenceEqual(other.VisualScale)
        && VisualOffset.SequenceEqual(other.VisualOffset) && Tags.SequenceEqual(other.Tags)
        && (SupportCell ?? []).SequenceEqual(other.SupportCell ?? []) && (AttachedOffset ?? []).SequenceEqual(other.AttachedOffset ?? [])
        && (Surfaces?.Count ?? 0) == (other.Surfaces?.Count ?? 0)
        && (Surfaces is null || Surfaces.All(p => other.Surfaces?.GetValueOrDefault(p.Key) == p.Value))
        && (Grid is null ? other.Grid is null : other.Grid is not null && Grid.SameState(other.Grid))
        && Equals(Animation, other.Animation)
        && SameDict(Clothing, other.Clothing)
        && SameDict(Equipment, other.Equipment);

    private static bool SameDict<T>(Dictionary<string, T>? a, Dictionary<string, T>? b)
    {
        int ca = a?.Count ?? 0;
        int cb = b?.Count ?? 0;
        if (ca != cb) return false;
        if (ca == 0) return true;
        foreach (var kv in a!)
        {
            if (!b!.TryGetValue(kv.Key, out var otherVal) || !Equals(kv.Value, otherVal))
                return false;
        }
        return true;
    }

    private void ValidateAttachments()
        => ProcessAttachments(materialize: false, out _, out _);

    private (List<SkinnedClothingPart>? Clothing, List<SocketEquipmentItem>? Equipment) DecodeValidatedAttachments()
    {
        ProcessAttachments(materialize: true, out var clothing, out var equipment);
        return (clothing, equipment);
    }

    private void ProcessAttachments(
        bool materialize,
        out List<SkinnedClothingPart>? stagedClothing,
        out List<SocketEquipmentItem>? stagedEquipment)
    {
        stagedClothing = null;
        if (Clothing is not null)
        {
            if (materialize)
                stagedClothing = new List<SkinnedClothingPart>(Clothing.Count);
            foreach (var kv in Clothing)
            {
                var p = kv.Value;
                if (string.IsNullOrWhiteSpace(kv.Key) || p is null)
                    throw new InvalidDataException("Invalid replicated clothing entry.");
                if (!ModelAssetCache.TryValidateAssetPath(p.Model, out string normModel, requireSupportedModelExtension: true))
                    throw new InvalidDataException($"Invalid replicated clothing model path '{p.Model}'.");
                if (p.Tint is not null && p.Tint.Length != 4)
                    throw new InvalidDataException("Invalid replicated clothing tint.");

                if (stagedClothing is not null)
                {
                    Color? tint = p.Tint is { Length: 4 } t ? new Color(t[0], t[1], t[2], t[3]) : null;
                    stagedClothing.Add(new SkinnedClothingPart(kv.Key.Trim(), normModel, tint, p.Visible));
                }
            }
        }

        stagedEquipment = null;
        if (Equipment is not null)
        {
            if (materialize)
                stagedEquipment = new List<SocketEquipmentItem>(Equipment.Count);
            foreach (var kv in Equipment)
            {
                var s = kv.Value;
                if (string.IsNullOrWhiteSpace(kv.Key) || s is null || string.IsNullOrWhiteSpace(s.Bone))
                    throw new InvalidDataException("Invalid replicated equipment entry.");
                if (!ModelAssetCache.TryValidateAssetPath(s.Model, out string normModel, requireSupportedModelExtension: true))
                    throw new InvalidDataException($"Invalid replicated equipment model path '{s.Model}'.");
                if (s.Tint is not null && s.Tint.Length != 4)
                    throw new InvalidDataException("Invalid replicated equipment tint.");

                var offset = Vector(s.Offset);
                var rotation = Vector(s.Rotation);
                var rawScale = Vector(s.Scale);
                if (stagedEquipment is not null)
                {
                    var scale = new Vector3(
                        MathF.Max(0.001f, rawScale.X),
                        MathF.Max(0.001f, rawScale.Y),
                        MathF.Max(0.001f, rawScale.Z));
                    Color? tint = s.Tint is { Length: 4 } t ? new Color(t[0], t[1], t[2], t[3]) : null;
                    stagedEquipment.Add(new SocketEquipmentItem(kv.Key.Trim(), s.Bone.Trim(), normModel, offset, rotation, scale, tint, s.Visible));
                }
            }
        }
    }

    public EntityNode Apply(EntityManager manager, ReplicatedEntity? previous = null, VoxelGridComponent? prevalidatedGrid = null)
    {
        if (Color.Length != 4 || !float.IsFinite(Yaw)) throw new InvalidDataException("Invalid replicated entity.");
        // Decode before replacing or mutating the previous instance: a malformed payload leaves it intact.
        var position = Vector(Position); var scale = Vector(Scale); var size = Vector(Size);
        var offset = Vector(Offset); var visualScale = Vector(VisualScale); var visualOffset = Vector(VisualOffset);
        Vector3? rotation = Rotation is not null ? Vector(Rotation) : null;
        var entity = manager.Get(Id);
        bool inPlace = entity is not null && entity.PrefabId == Prefab && entity.IsReplica;
        List<SkinnedClothingPart>? stagedClothing = null;
        List<SocketEquipmentItem>? stagedEquipment = null;
        bool applyAttachments;
        if (inPlace && previous is not null)
        {
            ValidateAttachments();
            bool unchanged = SameDict(Clothing, previous.Clothing) && SameDict(Equipment, previous.Equipment);
            applyAttachments = !unchanged;
            if (applyAttachments)
                (stagedClothing, stagedEquipment) = DecodeValidatedAttachments();
        }
        else
        {
            applyAttachments = true;
            (stagedClothing, stagedEquipment) = DecodeValidatedAttachments();
        }
        bool sameGrid = Grid is not null && Grid.HasSameGridBytes(previous?.Grid);
        VoxelGridComponent? grid;
        if (sameGrid && inPlace)
        {
            prevalidatedGrid?.Dispose();
            grid = entity!.VoxelGrid;
        }
        else
        {
            grid = prevalidatedGrid ?? Grid?.Restore();
        }
        if (!inPlace)
        {
            if (entity is not null)
                foreach (var child in entity.AttachedChildren.ToArray())
                {
                    child.ParentGrid = null;
                    child.AttachedSupportCell = null;
                    entity.AttachedChildren.Remove(child);
                }
            entity = manager.RestoreEntity(Id, Prefab, Name, position, Yaw, scale, size, offset,
                Solid, Visible, new Color(Color[0], Color[1], Color[2], Color[3]), Emissive, Shape,
                visualScale, visualOffset, Tags, null, null, null, null, null, grid, replica: true);
        }
        else
        {
            entity!.DisplayName = Name;
            entity.IsSolid = Solid;
            if (Visible) entity.Show(); else entity.Hide();
            entity.Color = new Color(Color[0], Color[1], Color[2], Color[3]);
            entity.IsEmissive = Emissive; entity.VisualShape = Shape;
            entity.Scale = scale; entity.SetLocalBounds(size, offset);
            if (!ReferenceEquals(entity.VoxelGrid, grid)) entity.VoxelGrid?.Dispose();
            entity.VoxelGrid = grid;
            entity.VisualScale = visualScale; entity.VisualOffset = visualOffset;
            foreach (string tag in entity.Tags.ToArray()) entity.RemoveTag(tag);
            foreach (string tag in Tags) entity.AddTag(tag);
            entity.SetTransform(position, Yaw);
        }
        entity.VisualTexture = Texture; entity.VisualActiveTexture = ActiveTexture;
        entity.VisualEmissiveTexture = EmissiveTexture; entity.VisualLabel = Label;
        entity.VisualModel = Model; entity.VisualMtlOverride = Mtl;
        entity.EmissionIntensity = EmissionIntensity;
        if (rotation is { } rot)
            entity.SetRotationEuler(rot);
        else if (MathF.Abs(entity.RotationEulerDeg.X) > 1e-4f || MathF.Abs(entity.RotationEulerDeg.Z) > 1e-4f)
            entity.SetRotationEuler(new Vector3(0f, Yaw, 0f));

        if (manager.ContentRegistry.TryGetPrefab(Prefab, out var prefabDef) && prefabDef.Animation is not null)
            entity.EnsureSkeletalAnimation().Configure(prefabDef.Animation);

        if (Animation is not null)
        {
            entity.EnsureSkeletalAnimation().ApplyReplicated(
                Animation.State, Animation.Clip, Animation.Loop, Animation.Speed,
                Animation.Blend, Animation.Revision, Animation.Playing, Animation.Time);
        }

        if (applyAttachments)
        {
            if (stagedClothing is { Count: > 0 } || stagedEquipment is { Count: > 0 })
            {
                var eq = entity.EnsureEquipment();
                eq.ClearAll();
                if (stagedClothing is not null)
                {
                    for (int i = 0; i < stagedClothing.Count; i++)
                    {
                        var p = stagedClothing[i];
                        eq.Wear(p.Slot, p.ModelPath, p.Tint, p.Visible);
                    }
                }
                if (stagedEquipment is not null)
                {
                    for (int i = 0; i < stagedEquipment.Count; i++)
                    {
                        var s = stagedEquipment[i];
                        eq.Equip(s.Slot, s.BoneName, s.ModelPath, s.LocalOffset, s.LocalRotationDeg, s.LocalScale, s.Tint, s.Visible);
                    }
                }
            }
            else
            {
                entity.Equipment?.ClearAll();
            }
        }

        entity.ClearSurfaceOverride();
        if (Surfaces is not null)
            foreach (var pair in Surfaces) entity.SetSurfaceOverride(pair.Key, pair.Value);
        return entity;
    }
}

public sealed record ReplicatedAnimationState(
    string? State,
    string? Clip,
    bool Loop,
    float Speed,
    float Blend,
    int Revision,
    bool Playing,
    float Time = 0f)
{
    public static ReplicatedAnimationState Capture(LunarRay.Core.Animation.SkeletalAnimationState anim) => new(
        anim.ActiveState,
        anim.ActiveClip,
        anim.Loop,
        anim.Speed,
        anim.BlendDuration,
        anim.Revision,
        anim.HasActiveClip,
        anim.Time);

    // Exclude Time from equality so ticking clips do not trigger per-tick snapshot diffs,
    // while late joiners still receive the server's current Time on initial sync.
    public bool Equals(ReplicatedAnimationState? other) => other is not null
        && State == other.State
        && Clip == other.Clip
        && Loop == other.Loop
        && Speed == other.Speed
        && Blend == other.Blend
        && Revision == other.Revision
        && Playing == other.Playing;

    public override int GetHashCode() => HashCode.Combine(State, Clip, Loop, Speed, Blend, Revision, Playing);
}

public sealed record ReplicatedClothingPart(
    string Model,
    byte[]? Tint,
    bool Visible)
{
    public static ReplicatedClothingPart Capture(LunarRay.Core.Animation.SkinnedClothingPart part) => new(
        part.ModelPath,
        part.Tint is { } c ? [c.R, c.G, c.B, c.A] : null,
        part.Visible);

    public bool Equals(ReplicatedClothingPart? other) => other is not null
        && Model == other.Model
        && Visible == other.Visible
        && (Tint is null ? other.Tint is null : other.Tint is not null && Tint.SequenceEqual(other.Tint));

    public override int GetHashCode() => HashCode.Combine(Model, Visible, Tint?.Length ?? 0);
}

public sealed record ReplicatedSocketEquipment(
    string Bone,
    string Model,
    float[] Offset,
    float[] Rotation,
    float[] Scale,
    byte[]? Tint,
    bool Visible)
{
    public static ReplicatedSocketEquipment Capture(LunarRay.Core.Animation.SocketEquipmentItem item) => new(
        item.BoneName,
        item.ModelPath,
        ReplicatedEntity.Array(item.LocalOffset),
        ReplicatedEntity.Array(item.LocalRotationDeg),
        ReplicatedEntity.Array(item.LocalScale),
        item.Tint is { } c ? [c.R, c.G, c.B, c.A] : null,
        item.Visible);

    public bool Equals(ReplicatedSocketEquipment? other) => other is not null
        && Bone == other.Bone
        && Model == other.Model
        && Visible == other.Visible
        && Offset.SequenceEqual(other.Offset)
        && Rotation.SequenceEqual(other.Rotation)
        && Scale.SequenceEqual(other.Scale)
        && (Tint is null ? other.Tint is null : other.Tint is not null && Tint.SequenceEqual(other.Tint));

    public override int GetHashCode() => HashCode.Combine(Bone, Model, Visible);
}

public sealed record ReplicatedGrid(byte[] Octree, int RootSize, int BaseDepth, float VoxelScale,
    float[] Origin, int[] Anchor, bool Connectivity, float[] Min, float[] Max)
{
    private sealed class Encoded { public long Revision = -1; public byte[] Bytes = []; }
    private static readonly ConditionalWeakTable<VoxelGridComponent, Encoded> Encodings = new();
    private static byte[] Encode(VoxelGridComponent grid)
    {
        var encoding = Encodings.GetOrCreateValue(grid);
        if (encoding.Revision != grid.MeshRevision)
        {
            encoding.Bytes = OctreeBinaryCodec.Serialize(grid.World);
            encoding.Revision = grid.MeshRevision;
        }
        return encoding.Bytes;
    }
    public static ReplicatedGrid Capture(VoxelGridComponent grid) => new(
        Encode(grid), grid.RootSize, grid.BaseDepth, grid.VoxelScale,
        ReplicatedEntity.Array(grid.ModelOriginOffset), [grid.AnchorCell.X, grid.AnchorCell.Y, grid.AnchorCell.Z],
        grid.EnforceConnectivity, ReplicatedEntity.Array(grid.ContentMinVoxel), ReplicatedEntity.Array(grid.ContentMaxVoxel));

    internal bool HasSameGridBytes(ReplicatedGrid? other) => other is not null
        && Octree.AsSpan().SequenceEqual(other.Octree) && RootSize == other.RootSize
        && BaseDepth == other.BaseDepth && VoxelScale == other.VoxelScale && Connectivity == other.Connectivity
        && Origin.SequenceEqual(other.Origin) && Anchor.SequenceEqual(other.Anchor)
        && Min.SequenceEqual(other.Min) && Max.SequenceEqual(other.Max);

    internal bool SameState(ReplicatedGrid other) => ReferenceEquals(Octree, other.Octree) && RootSize == other.RootSize
        && BaseDepth == other.BaseDepth && VoxelScale == other.VoxelScale && Connectivity == other.Connectivity
        && Origin.SequenceEqual(other.Origin) && Anchor.SequenceEqual(other.Anchor) && Min.SequenceEqual(other.Min) && Max.SequenceEqual(other.Max);

    public VoxelGridComponent Restore()
    {
        if (Anchor.Length != 3 || RootSize < 1 || BaseDepth < 0 || !float.IsFinite(VoxelScale) || VoxelScale <= 0)
            throw new InvalidDataException("Invalid replicated grid.");
        return new(OctreeBinaryCodec.Deserialize(Octree), RootSize, BaseDepth, VoxelScale,
            ReplicatedEntity.Vector(Origin), new(Anchor[0], Anchor[1], Anchor[2]), Connectivity,
            ReplicatedEntity.Vector(Min), ReplicatedEntity.Vector(Max));
    }
}
