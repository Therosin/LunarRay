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

    [MoonSharpHidden]
    internal EntityNode Node => _entity;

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

    public string? GetParentGridId()
        => _entity.ParentGrid is not null && _entity.ParentGrid.IsAlive ? _entity.ParentGrid.EntityId : null;

    public bool Destroy() => _manager.Destroy(_entity.EntityId);

    private void EnsureValid()
    {
        if (!IsValid())
            throw new ScriptRuntimeException($"Entity '{_entity.EntityId}' has been destroyed and is no longer valid.");
    }
}
