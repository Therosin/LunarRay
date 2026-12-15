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

    [LuaMember("Sets a runtime appearance on a box entity. Pass nil to return to the prefab texture.")]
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
            if (c.Type == DataType.Table && c.Table is not null)
            {
                var ct = c.Table;
                var rv = ct.Get("r"); if (rv.IsNil()) rv = ct.Get(1);
                var gv = ct.Get("g"); if (gv.IsNil()) gv = ct.Get(2);
                var bv = ct.Get("b"); if (bv.IsNil()) bv = ct.Get(3);
                if (rv.Type == DataType.Number && gv.Type == DataType.Number && bv.Type == DataType.Number)
                {
                    float r = (float)rv.Number, g = (float)gv.Number, b = (float)bv.Number;
                    if (r > 1.001f || g > 1.001f || b > 1.001f) { r /= 255f; g /= 255f; b /= 255f; }
                    col = new Vector3(r, g, b);
                }
            }
            var iv = t.Get("intensity"); if (iv.Type == DataType.Number) intensity = (float)iv.Number;
            var rv2 = t.Get("radius"); if (rv2.Type == DataType.Number) radius = (float)rv2.Number;
            var ev = t.Get("enabled"); if (!ev.IsNil()) enabled = ev.CastToBool();
            var ox = t.Get("offsetX"); var oy = t.Get("offsetY"); var oz = t.Get("offsetZ");
            if (ox.Type == DataType.Number || oy.Type == DataType.Number || oz.Type == DataType.Number)
            {
                offset = new Vector3(
                    ox.Type == DataType.Number ? (float)ox.Number : 0f,
                    oy.Type == DataType.Number ? (float)oy.Number : 0.5f,
                    oz.Type == DataType.Number ? (float)oz.Number : 0f);
            }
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

        if (opts is { Type: DataType.Table, Table: var tbl })
        {
            if (tbl.Get("role").Type == DataType.String) role = tbl.Get("role").String;
            if (tbl.Get("sightRadius").Type == DataType.Number) sight = (float)tbl.Get("sightRadius").Number;
            if (tbl.Get("hearingRadius").Type == DataType.Number) hearing = (float)tbl.Get("hearingRadius").Number;
            if (tbl.Get("moveSpeed").Type == DataType.Number) speed = (float)tbl.Get("moveSpeed").Number;
        }

        _entity.Ai ??= new NpcAgentComponent(_entity.EntityId, new PrefabAiSpec
        {
            Enabled = true,
            Role = role,
            SightRadius = sight,
            HearingRadius = hearing,
            MoveSpeed = speed,
        }, now: _manager.Ai.ElapsedSec);
        return true;
    }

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

        float radius = 20f;
        float intensity = 0.5f;
        bool loud = false;
        List<string>? tags = null;

        if (opts is { Type: DataType.Table, Table: var tbl })
        {
            if (tbl.Get("radius").Type == DataType.Number) radius = (float)tbl.Get("radius").Number;
            if (tbl.Get("intensity").Type == DataType.Number) intensity = (float)tbl.Get("intensity").Number;
            if (tbl.Get("loud").Type == DataType.Boolean) loud = tbl.Get("loud").Boolean;
            var tagsVal = tbl.Get("tags");
            if (tagsVal.Type == DataType.Table)
            {
                tags = [];
                foreach (var item in tagsVal.Table.Values)
                {
                    if (item.Type == DataType.String && !string.IsNullOrWhiteSpace(item.String))
                        tags.Add(item.String);
                }
            }
        }

        _manager.Ai.EmitStimulus(
            kind: kind.Trim(),
            tags: tags,
            worldPos: _entity.WorldCenter,
            radius: radius,
            loud: loud,
            intensity: intensity,
            actorId: _entity.EntityId,
            entityId: _entity.EntityId);
    }

    private void EnsureValid()
    {
        if (!IsValid())
            throw new ScriptRuntimeException($"Entity '{_entity.EntityId}' has been destroyed and is no longer valid.");
    }
}
