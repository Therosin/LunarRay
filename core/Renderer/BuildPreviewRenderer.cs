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

using LunarRay.Core.World;
using System.Numerics;
using LunarRay.Core.Entities;
using LunarRay.Lua;
using MoonSharp.Interpreter;
using Raylib_cs;

namespace LunarRay.Core.Renderer;

public readonly record struct BuildPreviewState(
    bool Visible,
    Vector3 Center,
    Vector3 Size,
    float YawDeg,
    bool Valid,
    Color FillColor,
    Color WireColor,
    bool ShowForwardArrow,
    string? Label);

/// <summary>
/// Lightweight, game-agnostic 3D placement ghost & grid-cell highlight renderer driven from Lua (<c>World.Preview.*</c>).
/// Drawn inside <c>BeginMode3D</c> so Lua builders, prefab placers, and tools can render crisp 60 FPS
/// oriented wireframe/translucent placement previews without hardcoding any gameplay rules in C#.
/// </summary>
public sealed class BuildPreviewRenderer
{
    private static readonly Color DefaultValidFill = new(70, 225, 165, 72);
    private static readonly Color DefaultValidWire = new(115, 255, 200, 235);
    private static readonly Color DefaultInvalidFill = new(235, 75, 75, 76);
    private static readonly Color DefaultInvalidWire = new(255, 120, 120, 235);

    private readonly EntityManager? _entityManager;
    private BuildPreviewState _state;

    public bool IsVisible => _state.Visible;
    public BuildPreviewState State => _state;

    public BuildPreviewRenderer(EntityManager? entityManager = null)
    {
        _entityManager = entityManager;
    }

    public void SetBox(
        Vector3 center,
        Vector3 size,
        float yawDeg = 0f,
        bool valid = true,
        Color? fillColor = null,
        Color? wireColor = null,
        bool showForwardArrow = true,
        string? label = null)
    {
        var clampedSize = new Vector3(
            MathF.Max(0.05f, size.X),
            MathF.Max(0.05f, size.Y),
            MathF.Max(0.05f, size.Z));

        _state = new BuildPreviewState(
            Visible: true,
            Center: center,
            Size: clampedSize,
            YawDeg: NormalizeYaw(yawDeg),
            Valid: valid,
            FillColor: fillColor ?? (valid ? DefaultValidFill : DefaultInvalidFill),
            WireColor: wireColor ?? (valid ? DefaultValidWire : DefaultInvalidWire),
            ShowForwardArrow: showForwardArrow,
            Label: string.IsNullOrWhiteSpace(label) ? null : label.Trim());
    }

    public bool SetGridCell(
        string entityId,
        int cellX,
        int cellY,
        int cellZ,
        bool valid = true,
        Color? fillColor = null,
        Color? wireColor = null,
        bool showForwardArrow = false,
        string? label = null)
    {
        if (_entityManager is null || !_entityManager.TryGet(entityId, out var gridEntity) ||
            !gridEntity.IsAlive || gridEntity.VoxelGrid is null)
        {
            Clear();
            return false;
        }

        var grid = gridEntity.VoxelGrid;
        float yawDeg = gridEntity.GetYaw();
        float rad = yawDeg * (MathF.PI / 180f);

        // Match VoxelGridComponent.Draw3D's exact SRT order (model offset -> scale -> yaw -> position)
        // so nonuniformly scaled rotated grids align identically with rendered voxels.
        var srt = Matrix4x4.CreateTranslation(grid.ModelOriginOffset)
                * Matrix4x4.CreateScale(gridEntity.Scale * grid.VoxelScale)
                * Matrix4x4.CreateRotationY(rad)
                * Matrix4x4.CreateTranslation(gridEntity.Position);
        var worldCenter = Vector3.Transform(new Vector3(cellX + 0.5f, cellY + 0.5f, cellZ + 0.5f), srt);
        var worldSize = new Vector3(
            grid.VoxelScale * MathF.Abs(gridEntity.Scale.X),
            grid.VoxelScale * MathF.Abs(gridEntity.Scale.Y),
            grid.VoxelScale * MathF.Abs(gridEntity.Scale.Z));

        SetBox(worldCenter, worldSize, yawDeg, valid, fillColor, wireColor, showForwardArrow, label);
        return true;
    }

    public void Clear()
    {
        _state = default;
    }

    public void Draw3D()
    {
        if (!_state.Visible || !Raylib.IsWindowReady())
            return;

        var s = _state;
        float rad = s.YawDeg * (MathF.PI / 180f);
        float c = MathF.Cos(rad);
        float sn = MathF.Sin(rad);

        var right = new Vector3(c, 0f, -sn);
        var up = Vector3.UnitY;
        var forward = new Vector3(sn, 0f, c);

        float hx = s.Size.X * 0.5f;
        float hy = s.Size.Y * 0.5f;
        float hz = s.Size.Z * 0.5f;

        // Draw translucent filled box using axis-aligned or rotated RLGL matrix
        Rlgl.PushMatrix();
        Rlgl.Translatef(s.Center.X, s.Center.Y, s.Center.Z);
        Rlgl.Rotatef(s.YawDeg, 0f, 1f, 0f);
        Raylib.DrawCube(Vector3.Zero, s.Size.X, s.Size.Y, s.Size.Z, s.FillColor);
        Rlgl.PopMatrix();

        // Draw crisp oriented 12-edge wireframe in world space
        Vector3 Corner(float sx, float sy, float sz)
            => s.Center + (right * (sx * hx)) + (up * (sy * hy)) + (forward * (sz * hz));

        var p000 = Corner(-1, -1, -1);
        var p100 = Corner(1, -1, -1);
        var p101 = Corner(1, -1, 1);
        var p001 = Corner(-1, -1, 1);
        var p010 = Corner(-1, 1, -1);
        var p110 = Corner(1, 1, -1);
        var p111 = Corner(1, 1, 1);
        var p011 = Corner(-1, 1, 1);

        // Bottom ring
        Raylib.DrawLine3D(p000, p100, s.WireColor);
        Raylib.DrawLine3D(p100, p101, s.WireColor);
        Raylib.DrawLine3D(p101, p001, s.WireColor);
        Raylib.DrawLine3D(p001, p000, s.WireColor);
        // Top ring
        Raylib.DrawLine3D(p010, p110, s.WireColor);
        Raylib.DrawLine3D(p110, p111, s.WireColor);
        Raylib.DrawLine3D(p111, p011, s.WireColor);
        Raylib.DrawLine3D(p011, p010, s.WireColor);
        // Verticals
        Raylib.DrawLine3D(p000, p010, s.WireColor);
        Raylib.DrawLine3D(p100, p110, s.WireColor);
        Raylib.DrawLine3D(p101, p111, s.WireColor);
        Raylib.DrawLine3D(p001, p011, s.WireColor);

        if (s.ShowForwardArrow)
        {
            float arrowLen = MathF.Max(0.45f, MathF.Max(s.Size.X, s.Size.Z) * 0.65f);
            var tip = s.Center + (forward * arrowLen);
            var wingL = tip - (forward * 0.16f) - (right * 0.12f);
            var wingR = tip - (forward * 0.16f) + (right * 0.12f);
            var arrowColor = s.Valid ? Color.Yellow : s.WireColor;
            Raylib.DrawLine3D(s.Center, tip, arrowColor);
            Raylib.DrawLine3D(tip, wingL, arrowColor);
            Raylib.DrawLine3D(tip, wingR, arrowColor);
        }
    }

    [LuaBindingGroup("Build preview")]
    [LuaBinding("World.Preview.SetBox", "opts:any", "void", "set box.")]
    [LuaBinding("World.Preview.SetGridCell", "entOrId:any;cx:integer;cy:integer;cz:integer;opts?:any|nil", "boolean", "set grid cell.")]
    [LuaBinding("World.Preview.Clear", "", "void", "clear.")]
    [LuaBinding("World.Preview.IsVisible", "", "boolean", "is visible.")]
    [LuaBinding("World.Preview.GetState", "", "any", "get state.")]
    public void BindLua(LuaState lua)
    {
        ArgumentNullException.ThrowIfNull(lua);

        lua.RegisterFunction("World.Preview.SetBox", new Action<DynValue>(opts =>
        {
            if (opts is null || opts.Type != DataType.Table)
            {
                Clear();
                return;
            }

            var t = opts.Table;
            float x = ReadFloat(t, "x", 0f);
            float y = ReadFloat(t, "y", 0f);
            float z = ReadFloat(t, "z", 0f);
            float sx = ReadFloat(t, "sx", ReadFloat(t, "sizeX", 1f));
            float sy = ReadFloat(t, "sy", ReadFloat(t, "sizeY", 1f));
            float sz = ReadFloat(t, "sz", ReadFloat(t, "sizeZ", 1f));
            float yaw = ReadFloat(t, "yaw", 0f);
            bool valid = ReadBool(t, "valid", true);
            bool showArrow = ReadBool(t, "showArrow", true);
            string? label = ReadString(t, "label");
            Color? fill = ReadColor(t, "color");
            Color? wire = ReadColor(t, "wireColor");

            SetBox(new Vector3(x, y, z), new Vector3(sx, sy, sz), yaw, valid, fill, wire, showArrow, label);
        }));

        lua.RegisterFunction("World.Preview.SetGridCell", new Func<DynValue, int, int, int, DynValue?, bool>((entOrId, cx, cy, cz, opts) =>
        {
            string? id = ResolveEntityId(entOrId);
            if (string.IsNullOrWhiteSpace(id))
            {
                Clear();
                return false;
            }

            bool valid = true;
            bool showArrow = false;
            string? label = null;
            Color? fill = null;
            Color? wire = null;
            if (opts is not null && opts.Type == DataType.Table)
            {
                var t = opts.Table;
                valid = ReadBool(t, "valid", true);
                showArrow = ReadBool(t, "showArrow", false);
                label = ReadString(t, "label");
                fill = ReadColor(t, "color");
                wire = ReadColor(t, "wireColor");
            }

            return SetGridCell(id, cx, cy, cz, valid, fill, wire, showArrow, label);
        }));

        lua.RegisterFunction("World.Preview.Clear", new Action(Clear));
        lua.RegisterFunction("World.Preview.IsVisible", new Func<bool>(() => IsVisible));
        lua.RegisterFunction("World.Preview.GetState", new Func<DynValue>(() =>
        {
            if (!_state.Visible)
                return DynValue.Nil;

            var tbl = lua.CreateTable();
            tbl["visible"] = true;
            tbl["x"] = _state.Center.X;
            tbl["y"] = _state.Center.Y;
            tbl["z"] = _state.Center.Z;
            tbl["sx"] = _state.Size.X;
            tbl["sy"] = _state.Size.Y;
            tbl["sz"] = _state.Size.Z;
            tbl["yaw"] = _state.YawDeg;
            tbl["valid"] = _state.Valid;
            tbl["showArrow"] = _state.ShowForwardArrow;
            if (_state.Label is not null)
                tbl["label"] = _state.Label;
            return DynValue.NewTable(tbl);
        }));
    }

    private static string? ResolveEntityId(DynValue? val)
    {
        if (val is null || val.IsNil())
            return null;
        if (val.Type == DataType.String)
            return val.String;
        if (val.Type == DataType.UserData && val.UserData.Object is EntityLuaHandle handle)
            return handle.GetId();
        return null;
    }

    private static float NormalizeYaw(float yaw)
    {
        float n = yaw % 360f;
        return n < 0f ? n + 360f : n;
    }

    private static float ReadFloat(Table t, string key, float fallback)
    {
        var v = t.Get(key);
        return v.Type == DataType.Number && double.IsFinite(v.Number) ? (float)v.Number : fallback;
    }

    private static bool ReadBool(Table t, string key, bool fallback)
    {
        var v = t.Get(key);
        return v.Type == DataType.Boolean ? v.Boolean : fallback;
    }

    private static string? ReadString(Table t, string key)
    {
        var v = t.Get(key);
        return v.Type == DataType.String ? v.String : null;
    }

    private static Color? ReadColor(Table t, string key)
    {
        var v = t.Get(key);
        if (v.Type != DataType.Table)
            return null;
        var ct = v.Table;
        int r = ReadColorComp(ct, "r", 1, 255);
        int g = ReadColorComp(ct, "g", 2, 255);
        int b = ReadColorComp(ct, "b", 3, 255);
        int a = ReadColorComp(ct, "a", 4, 255);
        return new Color(Math.Clamp(r, 0, 255), Math.Clamp(g, 0, 255), Math.Clamp(b, 0, 255), Math.Clamp(a, 0, 255));
    }

    private static int ReadColorComp(Table ct, string name, int index, int fallback)
    {
        var v = ct.Get(name);
        if (v.IsNil()) v = ct.Get(index);
        return v.Type == DataType.Number ? (int)Math.Round(v.Number) : fallback;
    }
}
