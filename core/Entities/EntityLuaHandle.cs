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

using System.Numerics;
using LunarRay.Core.AI;
using LunarRay.Core.Animation;
using LunarRay.Core.IO;
using LunarRay.Core.Materials;
using LunarRay.Core.Renderer;
using MoonSharp.Interpreter;
using Raylib_cs;

namespace LunarRay.Core.Entities;

/// <summary>
/// Safe, Lua-facing handle for a live EntityNode instance.
/// Exposed as ctx.entity and returned by Entities.* / World.Raycast().
/// </summary>
[MoonSharpUserData]
public sealed class EntityLuaHandle
{
    private readonly EntityNode _entity;
    private readonly EntityManager _manager;
    private EntityAnimationHandle? _animationHandle;
    private EntityEquipmentLuaHandle? _equipmentHandle;

    [MoonSharpHidden]
    internal EntityNode Node => _entity;

    public EntityAnimationHandle Animation => _animationHandle ??= new EntityAnimationHandle(_entity, _manager);
    public EntityEquipmentLuaHandle Equipment => _equipmentHandle ??= new EntityEquipmentLuaHandle(_entity);

    public EntityLuaHandle(EntityNode entity, EntityManager manager)
    {
        _entity = entity ?? throw new ArgumentNullException(nameof(entity));
        _manager = manager ?? throw new ArgumentNullException(nameof(manager));
    }

    public bool IsValid() => _entity.IsAlive && _manager.Contains(_entity.EntityId);

    public string GetId() => _entity.EntityId;
    public string GetPrefabId() => _entity.PrefabId;
    public string GetName() => _entity.DisplayName;

    public void SetName(string name)
    {
        EnsureValid();
        _entity.DisplayName = string.IsNullOrWhiteSpace(name) ? _entity.PrefabId : name.Trim();
    }

    [LuaMember("Get the entity position.", Returns = "number, number, number")]
    public DynValue GetPosition()
    {
        var p = _entity.Position;
        return DynValue.NewTuple(DynValue.NewNumber(p.X), DynValue.NewNumber(p.Y), DynValue.NewNumber(p.Z));
    }

    public void SetPosition(double x, double y, double z)
    {
        EnsureValid();
        _entity.SetPosition(new Vector3((float)x, (float)y, (float)z));
    }

    [LuaMember("Get the center of the entity.", Returns = "number, number, number")]
    public DynValue GetCenter()
    {
        var c = _entity.WorldCenter;
        return DynValue.NewTuple(DynValue.NewNumber(c.X), DynValue.NewNumber(c.Y), DynValue.NewNumber(c.Z));
    }

    public float GetYaw() => _entity.GetYaw();

    public void SetYaw(double yawDeg)
    {
        EnsureValid();
        _entity.SetYaw((float)yawDeg);
    }

    [LuaMember("Get the entity Euler rotation in degrees (pitch, yaw, roll).", Returns = "number, number, number")]
    public DynValue GetRotation()
    {
        var r = _entity.RotationEulerDeg;
        return DynValue.NewTuple(DynValue.NewNumber(r.X), DynValue.NewNumber(r.Y), DynValue.NewNumber(r.Z));
    }

    public void SetRotation(double x, double y, double z)
    {
        EnsureValid();
        _entity.SetRotationEuler(new Vector3((float)x, (float)y, (float)z));
    }

    public bool IsSolid() => _entity.IsSolid;

    public void SetSolid(bool solid)
    {
        EnsureValid();
        _entity.IsSolid = solid;
    }

    public bool IsVisible() => _entity.Visible;

    public void SetVisible(bool visible)
    {
        EnsureValid();
        if (visible) _entity.Show();
        else _entity.Hide();
    }

    public void SetColor(int r, int g, int b, int a = 255)
    {
        EnsureValid();
        _entity.Color = new Color(
            Math.Clamp(r, 0, 255),
            Math.Clamp(g, 0, 255),
            Math.Clamp(b, 0, 255),
            Math.Clamp(a, 0, 255));
    }

    public bool IsEmissive() => _entity.IsEmissive;

    public void SetEmissive(bool emissive)
    {
        EnsureValid();
        _entity.IsEmissive = emissive;
        _entity.EmissionIntensity = emissive ? MathF.Max(1f, _entity.EmissionIntensity) : 0f;
    }

    public float GetEmissionIntensity() => _entity.EmissionIntensity;

    public void SetEmissionIntensity(double intensity)
    {
        EnsureValid();
        float v = MathF.Max(0f, (float)intensity);
        _entity.EmissionIntensity = v;
        _entity.IsEmissive = v > 0.001f;
    }

    public void SetVisualLabel(string? label)
    {
        EnsureValid();
        _entity.VisualLabel = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
    }

    public void SetVisualTexture(string? texture, string? activeTexture = null)
    {
        EnsureValid();
        _entity.VisualMaterial = null;
        _entity.VisualActiveMaterial = null;
        _entity.VisualTexture = string.IsNullOrWhiteSpace(texture) ? null : texture.Trim();
        if (activeTexture is not null)
            _entity.VisualActiveTexture = string.IsNullOrWhiteSpace(activeTexture) ? null : activeTexture.Trim();
    }

    [LuaMember("Sets a runtime appearance on a box entity. Pass nil to return to the prefab texture.",
        Parameters = "material?:LuaCompositeMaterial|nil;activeMaterial?:LuaCompositeMaterial|nil")]
    public void SetVisualMaterial(LuaCompositeMaterial? material = null, LuaCompositeMaterial? activeMaterial = null)
    {
        EnsureValid();
        if ((material is not null || activeMaterial is not null) && !_entity.AcceptsVisualMaterial)
            throw new ScriptRuntimeException("Visual composite materials currently apply to box entities.");
        _entity.VisualMaterial = material;
        _entity.VisualActiveMaterial = activeMaterial;
    }

    [LuaMember("Returns the current scripted material, or its active variant if requested.", Returns = "LuaCompositeMaterial|nil")]
    public LuaCompositeMaterial? GetVisualMaterial(bool active = false)
    {
        EnsureValid();
        return active ? _entity.VisualActiveMaterial : _entity.VisualMaterial;
    }

    public void SetSurfaceOverride(
        string slot,
        string texture,
        double offsetU = 0.0,
        double offsetV = 0.0,
        double scaleU = 1.0,
        double scaleV = 1.0,
        double rotationDeg = 0.0)
    {
        EnsureValid();
        if (string.IsNullOrWhiteSpace(slot) || string.IsNullOrWhiteSpace(texture))
            return;
        _entity.SetSurfaceOverride(slot, new SurfaceTextureOverride(
            texture.Trim(),
            (float)offsetU,
            (float)offsetV,
            (float)scaleU,
            (float)scaleV,
            (float)rotationDeg));
    }

    public DynValue GetSurfaceOverride(string slot)
    {
        EnsureValid();
        if (string.IsNullOrWhiteSpace(slot) || _entity.SurfaceOverrides is null)
            return DynValue.Nil;
        return _entity.SurfaceOverrides.TryGetValue(slot.Trim(), out var ov)
            ? ToSurfaceTable(ov)
            : DynValue.Nil;
    }

    public DynValue ResolveSurfaceOverride(string faceName)
    {
        EnsureValid();
        if (string.IsNullOrWhiteSpace(faceName))
            return DynValue.Nil;
        return _entity.TryResolveSurfaceOverride(faceName, out var ov)
            ? ToSurfaceTable(ov)
            : DynValue.Nil;
    }

    public bool ClearSurfaceOverride(string? slot = null)
    {
        EnsureValid();
        return _entity.ClearSurfaceOverride(slot);
    }

    public string ResolveLocalFace(double nx, double ny, double nz)
    {
        EnsureValid();
        return _entity.ResolveLocalFaceFromWorldNormal(new Vector3((float)nx, (float)ny, (float)nz));
    }

    private static DynValue ToSurfaceTable(in SurfaceTextureOverride ov)
    {
        var tbl = new Table(null);
        tbl["texture"] = ov.Texture;
        tbl["offsetU"] = ov.OffsetU;
        tbl["offsetV"] = ov.OffsetV;
        tbl["scaleU"] = ov.ScaleU;
        tbl["scaleV"] = ov.ScaleV;
        tbl["rotationDeg"] = ov.RotationDeg;
        return DynValue.NewTable(tbl);
    }

    private static object? ExtractColorObject(DynValue val)
    {
        if (val.Type == DataType.String)
            return val.String;
        if (val.Type != DataType.Table || val.Table is null)
            return null;

        var c = val.Table;
        var rv = c.Get("r"); if (rv.IsNil()) rv = c.Get(1);
        var gv = c.Get("g"); if (gv.IsNil()) gv = c.Get(2);
        var bv = c.Get("b"); if (bv.IsNil()) bv = c.Get(3);
        if (rv.Type == DataType.Number && gv.Type == DataType.Number && bv.Type == DataType.Number)
            return new[] { (float)rv.Number, (float)gv.Number, (float)bv.Number };
        return null;
    }

    private static bool TryReadOffset(Table tbl, Vector3 defaultBase, out Vector3 offset)
    {
        var offVal = tbl.Get("offset");
        if (offVal.Type == DataType.Table && offVal.Table is not null)
        {
            var ot = offVal.Table;
            var x = ot.Get("x"); if (x.IsNil()) x = ot.Get(1);
            var y = ot.Get("y"); if (y.IsNil()) y = ot.Get(2);
            var z = ot.Get("z"); if (z.IsNil()) z = ot.Get(3);
            if (x.Type == DataType.Number || y.Type == DataType.Number || z.Type == DataType.Number)
            {
                offset = new Vector3(
                    x.Type == DataType.Number ? (float)x.Number : defaultBase.X,
                    y.Type == DataType.Number ? (float)y.Number : defaultBase.Y,
                    z.Type == DataType.Number ? (float)z.Number : defaultBase.Z);
                return true;
            }
        }

        var ox = tbl.Get("offsetX"); var oy = tbl.Get("offsetY"); var oz = tbl.Get("offsetZ");
        if (ox.Type == DataType.Number || oy.Type == DataType.Number || oz.Type == DataType.Number)
        {
            offset = new Vector3(
                ox.Type == DataType.Number ? (float)ox.Number : defaultBase.X,
                oy.Type == DataType.Number ? (float)oy.Number : defaultBase.Y,
                oz.Type == DataType.Number ? (float)oz.Number : defaultBase.Z);
            return true;
        }

        offset = defaultBase;
        return false;
    }

    /// <summary>Attaches or updates a dynamic local point light following this entity.</summary>
    public bool SetLight(DynValue opts)
    {
        EnsureValid();
        if (_manager.PointLights is null)
            return false;

        var col = new Vector3(1.0f, 0.88f, 0.65f);
        float intensity = 1.6f;
        float radius = 10.0f;
        Vector3? offset = null;
        bool enabled = true;

        if (opts.Type == DataType.Table && opts.Table is not null)
        {
            var t = opts.Table;
            var c = t.Get("color");
            if (!c.IsNil())
                col = EntityVisualEffect.ParseColorVec3(ExtractColorObject(c), col);
            var iv = t.Get("intensity"); if (iv.Type == DataType.Number) intensity = (float)iv.Number;
            var rv2 = t.Get("radius"); if (rv2.Type == DataType.Number) radius = (float)rv2.Number;
            var ev = t.Get("enabled"); if (!ev.IsNil()) enabled = ev.CastToBool();
            if (TryReadOffset(t, new Vector3(0f, 0.5f, 0f), out var parsedOffset))
                offset = parsedOffset;
        }

        _manager.PointLights.SetEntityLight(_entity, col, intensity, radius, offset, enabled);
        return true;
    }

    public bool ClearLight()
    {
        EnsureValid();
        return _manager.PointLights is not null && _manager.PointLights.ClearEntityLight(_entity.EntityId);
    }

    public bool HasLight()
        => _entity.IsAlive && _manager.PointLights is not null && _manager.PointLights.HasEntityLight(_entity.EntityId);

    public bool SetStaticLight(int level, DynValue? opts = null)
    {
        EnsureValid();
        var offset = Vector3.Zero;
        if (opts is { Type: DataType.Table, Table: not null } && TryReadOffset(opts.Table, Vector3.Zero, out var parsed))
            offset = parsed;
        _manager.SetEntityStaticLight(_entity, level, offset);
        return true;
    }

    public bool ClearStaticLight()
    {
        EnsureValid();
        _manager.ClearEntityStaticLight(_entity);
        return true;
    }

    public bool SetEffect(string id, DynValue opts)
    {
        EnsureValid();
        if (string.IsNullOrWhiteSpace(id) || opts is not { Type: DataType.Table, Table: var tbl })
            return false;

        string key = id.Trim();
        var existing = _entity.VisualEffects.TryGetValue(key, out var cur) ? cur : null;

        string type = existing?.Type ?? "fire";
        if (tbl.Get("type").Type == DataType.String && !string.IsNullOrWhiteSpace(tbl.Get("type").String))
            type = tbl.Get("type").String.Trim();

        TryReadOffset(tbl, existing?.Offset ?? Vector3.Zero, out var offset);
        float width = tbl.Get("width").Type == DataType.Number
            ? MathF.Max(0.02f, (float)tbl.Get("width").Number)
            : (existing?.Width ?? 0.35f);
        float height = tbl.Get("height").Type == DataType.Number
            ? MathF.Max(0.02f, (float)tbl.Get("height").Number)
            : (existing?.Height ?? 0.65f);
        float intensity = tbl.Get("intensity").Type == DataType.Number
            ? Math.Clamp((float)tbl.Get("intensity").Number, 0f, 1.5f)
            : (existing?.Intensity ?? 1.0f);
        var enabledVal = tbl.Get("enabled");
        bool enabled = !enabledVal.IsNil() ? enabledVal.CastToBool() : (existing?.Enabled ?? true);

        var coreColor = existing?.CoreColor ?? FireShader.DefaultCoreColor;
        var midColor = existing?.MidColor ?? FireShader.DefaultMidColor;
        var tipColor = existing?.TipColor ?? FireShader.DefaultTipColor;

        var colorsVal = tbl.Get("colors");
        if (colorsVal.Type == DataType.Table && colorsVal.Table is not null)
        {
            var ct = colorsVal.Table;
            coreColor = EntityVisualEffect.ParseColorVec3(ExtractColorObject(ct.Get("core")), coreColor);
            midColor = EntityVisualEffect.ParseColorVec3(ExtractColorObject(ct.Get("mid")), midColor);
            tipColor = EntityVisualEffect.ParseColorVec3(ExtractColorObject(ct.Get("tip")), tipColor);
        }

        _entity.VisualEffects[key] = new EntityVisualEffect
        {
            Id = key,
            Type = type,
            Offset = offset,
            Width = width,
            Height = height,
            Intensity = intensity,
            Enabled = enabled,
            CoreColor = coreColor,
            MidColor = midColor,
            TipColor = tipColor,
        };
        return true;
    }

    public bool SetEffectEnabled(string id, bool enabled)
    {
        EnsureValid();
        if (string.IsNullOrWhiteSpace(id))
            return false;
        if (_entity.VisualEffects.TryGetValue(id.Trim(), out var effect))
        {
            effect.Enabled = enabled;
            return true;
        }
        return false;
    }

    public bool RemoveEffect(string id)
    {
        EnsureValid();
        return !string.IsNullOrWhiteSpace(id) && _entity.VisualEffects.Remove(id.Trim());
    }

    public bool HasEffect(string id)
        => !string.IsNullOrWhiteSpace(id) && _entity.VisualEffects.ContainsKey(id.Trim());

    public void ClearEffects()
    {
        EnsureValid();
        _entity.VisualEffects.Clear();
    }

    public void SetVisualScale(double sx, double sy, double sz)
    {
        EnsureValid();
        _entity.VisualScale = new Vector3(
            MathF.Max(0.01f, (float)sx),
            MathF.Max(0.01f, (float)sy),
            MathF.Max(0.01f, (float)sz));
    }

    public void SetVisualOffset(double ox, double oy, double oz)
    {
        EnsureValid();
        _entity.VisualOffset = new Vector3((float)ox, (float)oy, (float)oz);
    }

    public bool AddTag(string tag)
    {
        EnsureValid();
        return _entity.AddTag(tag);
    }

    public bool RemoveTag(string tag)
    {
        EnsureValid();
        return _entity.RemoveTag(tag);
    }

    public bool HasTag(string tag) => _entity.HasTag(tag);

    public Table? GetState()
    {
        EnsureValid();
        return _entity.StateTable;
    }

    public string? GetOwner() => _entity.Access.OwnerId;

    public void SetOwner(string? ownerId)
    {
        EnsureValid();
        _entity.Access.OwnerId = string.IsNullOrWhiteSpace(ownerId) ? null : ownerId.Trim();
    }

    public string? GetAccessGroup() => _entity.Access.AccessGroup;

    public void SetAccessGroup(string? groupName)
    {
        EnsureValid();
        _entity.Access.AccessGroup = string.IsNullOrWhiteSpace(groupName) ? null : groupName.Trim();
    }

    public bool HasVoxelGrid() => _entity.VoxelGrid is not null;

    public int GetVoxelCount() => _entity.VoxelGrid?.OccupiedCellCount ?? 0;

    public bool HasVoxel(int x, int y, int z)
        => _entity.VoxelGrid is not null && _entity.VoxelGrid.HasCell(new VoxelGridCell(x, y, z));

    public bool PlaceVoxel(int x, int y, int z, string brushSpec)
    {
        EnsureValid();
        return _manager.PlaceGridVoxel(_entity, new VoxelGridCell(x, y, z), brushSpec);
    }

    public bool RemoveVoxel(int x, int y, int z)
    {
        EnsureValid();
        return _manager.RemoveGridVoxel(_entity, new VoxelGridCell(x, y, z));
    }

    public DynValue GetAnchorCell()
    {
        if (_entity.VoxelGrid is null)
            return DynValue.Nil;
        var a = _entity.VoxelGrid.AnchorCell;
        return DynValue.NewTuple(DynValue.NewNumber(a.X), DynValue.NewNumber(a.Y), DynValue.NewNumber(a.Z));
    }

    /// <summary>
    /// Computes the world-space bottom-center of a voxel grid cell using the same parent-grid transform
    /// as <c>Entities.AttachToGrid</c>, so mounted device previews align exactly with attachment placement.
    /// </summary>
    public DynValue GetCellBaseWorldPosition(int x, int y, int z)
    {
        if (_entity.VoxelGrid is null)
            return DynValue.Nil;
        var localBase = _entity.VoxelGrid.CellToEntityLocalBaseCenter(new VoxelGridCell(x, y, z));
        var worldPos = _entity.TransformLocalPoint(localBase);
        return DynValue.NewTuple(
            DynValue.NewNumber(worldPos.X),
            DynValue.NewNumber(worldPos.Y),
            DynValue.NewNumber(worldPos.Z));
    }

    public string? GetParentGridId()
        => _entity.ParentGrid is not null && _entity.ParentGrid.IsAlive ? _entity.ParentGrid.EntityId : null;

    public bool HasIO() => _entity.IO is not null && _entity.IO.HasAnyPorts;

    public DynValue GetInput(string portName)
    {
        var script = _entity.StateTable?.OwnerScript;
        if (_entity.IO is null || script is null)
            return DynValue.Nil;
        return _entity.IO.GetCommittedInput(portName).ToDynValue(script);
    }

    public DynValue GetInputValues(string portName)
    {
        var script = _entity.StateTable?.OwnerScript;
        if (script is null)
            return DynValue.Nil;

        var tbl = new Table(script);
        if (_entity.IO is not null)
        {
            var vals = _entity.IO.GetCommittedInputValues(portName);
            for (int i = 0; i < vals.Count; i++)
                tbl[i + 1] = vals[i].ToDynValue(script);
        }
        return DynValue.NewTable(tbl);
    }

    public bool SetOutput(string portName, DynValue value)
    {
        EnsureValid();
        if (_entity.IONetwork is null)
            return false;
        return _entity.IONetwork.SetOutput(_entity.EntityId, portName, IOValue.FromDynValue(value));
    }

    public DynValue GetOutput(string portName)
    {
        var script = _entity.StateTable?.OwnerScript;
        if (_entity.IO is null || script is null)
            return DynValue.Nil;
        return _entity.IO.GetLatestOutput(portName).ToDynValue(script);
    }

    public bool Subscribe(string channel)
    {
        EnsureValid();
        return _entity.IONetwork is not null && _entity.IONetwork.Subscribe(_entity.EntityId, channel);
    }

    public bool Unsubscribe(string channel)
    {
        EnsureValid();
        return _entity.IONetwork is not null && _entity.IONetwork.Unsubscribe(_entity.EntityId, channel);
    }

    public bool Publish(string channel, DynValue? payload = null, DynValue? opts = null)
    {
        EnsureValid();
        if (_entity.IONetwork is null)
            return false;
        var (scope, range, includeSelf) = IONetworkManager.ParsePublishOptions(opts);
        return _entity.IONetwork.Publish(_entity.EntityId, channel, IOValue.FromDynValue(payload), scope, range, includeSelf);
    }

    public bool Destroy() => _manager.Destroy(_entity.EntityId);

    public bool EnableAi(DynValue? opts = null)
    {
        if (!IsValid())
            return false;

        string role = "scout";
        float sight = 18f;
        float hearing = 28f;
        float speed = 3.6f;
        string? socialId = null;

        if (opts is { Type: DataType.Table, Table: var tbl })
        {
            if (tbl.Get("role").Type == DataType.String) role = tbl.Get("role").String;
            if (tbl.Get("sightRadius").Type == DataType.Number) sight = (float)tbl.Get("sightRadius").Number;
            if (tbl.Get("hearingRadius").Type == DataType.Number) hearing = (float)tbl.Get("hearingRadius").Number;
            if (tbl.Get("moveSpeed").Type == DataType.Number) speed = (float)tbl.Get("moveSpeed").Number;
            if (tbl.Get("socialId").Type == DataType.String && !string.IsNullOrWhiteSpace(tbl.Get("socialId").String))
                socialId = tbl.Get("socialId").String.Trim();
        }

        _entity.Ai ??= new NpcAgentComponent(_entity.EntityId, new PrefabAiSpec
        {
            Enabled = true,
            Role = role,
            SocialId = socialId,
            SightRadius = sight,
            HearingRadius = hearing,
            MoveSpeed = speed,
        }, now: _manager.Ai.ElapsedSec);
        return true;
    }

    public string GetSocialId() => PerceptionSystem.ResolveSocialId(_entity.Ai, _entity);

    public DynValue GetTraits()
    {
        if (_entity.Ai is null)
            return DynValue.Nil;

        var t = _entity.Ai.Traits;
        var tbl = new Table(null);
        tbl["greed"] = t.Greed;
        tbl["curiosity"] = t.Curiosity;
        tbl["industrious"] = t.Industrious;
        tbl["courage"] = t.Courage;
        tbl["patience"] = t.Patience;
        tbl["teamwork"] = t.Teamwork;
        return DynValue.NewTable(tbl);
    }

    public DynValue GetEmotion()
    {
        if (_entity.Ai is null)
            return DynValue.Nil;

        var e = _entity.Ai.Mind.Emotion;
        var tbl = new Table(null);
        tbl["stress"] = e.Stress;
        tbl["excitement"] = e.Excitement;
        tbl["frustration"] = e.Frustration;
        tbl["boredom"] = e.Boredom;
        return DynValue.NewTable(tbl);
    }

    public void SetAffordances(DynValue opts)
    {
        if (opts is not { Type: DataType.Table, Table: var tbl })
            return;

        var aff = _entity.CustomAffordances ??=
            (_manager.ContentRegistry.TryGetPrefab(_entity.PrefabId, out var prefab) ? prefab.Affordances?.Clone() : null)
            ?? new EntityAffordances();
        if (tbl.Get("curiosity").Type == DataType.Number) aff.Curiosity = (float)tbl.Get("curiosity").Number;
        if (tbl.Get("novelty").Type == DataType.Number) aff.Novelty = (float)tbl.Get("novelty").Number;
        if (tbl.Get("reward").Type == DataType.Number) aff.Reward = (float)tbl.Get("reward").Number;
        if (tbl.Get("gathering").Type == DataType.Number) aff.Gathering = (float)tbl.Get("gathering").Number;
        if (tbl.Get("comfort").Type == DataType.Number) aff.Comfort = (float)tbl.Get("comfort").Number;
        if (tbl.Get("danger").Type == DataType.Number) aff.Danger = (float)tbl.Get("danger").Number;
        if (tbl.Get("interaction").Type == DataType.Number) aff.Interaction = (float)tbl.Get("interaction").Number;
        if (tbl.Get("social").Type == DataType.Number) aff.Social = (float)tbl.Get("social").Number;
    }

    public void EmitStimulus(string kind, DynValue? opts = null)
    {
        if (!IsValid() || string.IsNullOrWhiteSpace(kind))
            return;

        var parsed = EntityManager.ParseStimulusOptions(opts, _entity.EntityId, _entity.EntityId);
        _manager.Ai.EmitStimulus(
            kind: kind.Trim(),
            tags: parsed.Tags,
            worldPos: _entity.WorldCenter,
            radius: parsed.Radius,
            loud: parsed.Loud,
            intensity: parsed.Intensity,
            actorId: parsed.ActorId,
            targetId: parsed.TargetId,
            entityId: parsed.EntityId,
            situationId: parsed.SituationId,
            itemId: parsed.ItemId);
    }

    private void EnsureValid()
    {
        if (!IsValid())
            throw new ScriptRuntimeException($"Entity '{_entity.EntityId}' has been destroyed and is no longer valid.");
    }
}
