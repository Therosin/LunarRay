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
using LunarRay.Core.Access;
using LunarRay.Core.AI;
using LunarRay.Core.IO;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using MoonSharp.Interpreter;
using Raylib_cs;

namespace LunarRay.Core.Entities;

/// <summary>
/// World-space entity instance hosted under World/Objects.
/// Uses flyweight prefab scripts paired with a per-instance Lua state table,
/// AABB collision bounds, access profile, and lightweight 3D rendering.
/// </summary>
public sealed class EntityNode : Node3D
{
    private Vector3 _localSize = Vector3.One;
    private Vector3 _localOffset = new(0f, 0.5f, 0f);
    private Vector3 _worldBoundsMin;
    private Vector3 _worldBoundsMax;
    private readonly HashSet<string> _tags = new(StringComparer.OrdinalIgnoreCase);

    public string EntityId { get; }
    public string PrefabId { get; }
    public string DisplayName { get; set; }
    public bool IsAlive { get; internal set; } = true;
    public bool IsSolid { get; set; } = true;

    public Color Color { get; set; } = new(165, 175, 190, 255);
    public bool IsEmissive { get; set; }
    public bool DrawWireframeBorder { get; set; } = true;
    public string VisualShape { get; set; } = "box";
    public Vector3 VisualScale { get; set; } = Vector3.One;
    public Vector3 VisualOffset { get; set; } = Vector3.Zero;
    public IReadOnlyList<PrefabVoxelEntry>? VoxelVisuals { get; internal set; }

    public Vector3 LocalSize => _localSize;
    public Vector3 LocalOffset => _localOffset;
    public Vector3 WorldBoundsMin => _worldBoundsMin;
    public Vector3 WorldBoundsMax => _worldBoundsMax;
    public Vector3 WorldCenter => (_worldBoundsMin + _worldBoundsMax) * 0.5f;

    public EntityAccessProfile Access { get; } = new();
    public EntityIOComponent? IO { get; internal set; }
    internal IONetworkManager? IONetwork { get; set; }
    public NpcAgentComponent? Ai { get; internal set; }
    public EntityAffordances? CustomAffordances { get; set; }
    public Table? StateTable { get; internal set; }
    public CompiledScriptBinding? PrefabScript { get; internal set; }
    public IReadOnlyCollection<string> Tags => _tags;

    public VoxelGridComponent? VoxelGrid { get; internal set; }
    internal OctreeChunkStreamer? RenderStreamer { get; set; }
    internal WorldContentRegistry? RenderContentRegistry { get; set; }

    public EntityNode? ParentGrid { get; internal set; }
    public VoxelGridCell? AttachedSupportCell { get; internal set; }
    public Vector3 AttachedLocalOffset { get; internal set; }
    public float AttachedLocalYawDeg { get; internal set; }
    internal List<EntityNode> AttachedChildren { get; } = [];

    internal Action<EntityNode>? OnBoundsChanged { get; set; }

    public EntityNode(string entityId, string prefabId, string displayName)
    {
        EntityId = entityId;
        PrefabId = prefabId;
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? prefabId : displayName;
        Name = entityId;
        RecalculateWorldBounds();
    }

    public void SetTransform(Vector3 position, float? yawDeg = null)
    {
        Position = position;
        if (yawDeg.HasValue)
            RotationEulerDeg = new Vector3(RotationEulerDeg.X, NormalizeYaw(yawDeg.Value), RotationEulerDeg.Z);
        NotifyBoundsChanged();
    }

    public void SetPosition(Vector3 position)
    {
        Position = position;
        NotifyBoundsChanged();
    }

    public void SetYaw(float yawDeg)
    {
        RotationEulerDeg = new Vector3(RotationEulerDeg.X, NormalizeYaw(yawDeg), RotationEulerDeg.Z);
        NotifyBoundsChanged();
    }

    public float GetYaw() => RotationEulerDeg.Y;

    public void SetLocalBounds(Vector3 size, Vector3 offset)
    {
        _localSize = new Vector3(
            MathF.Max(0.05f, size.X),
            MathF.Max(0.05f, size.Y),
            MathF.Max(0.05f, size.Z));
        _localOffset = offset;
        NotifyBoundsChanged();
    }

    public bool AddTag(string tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return false;
        return _tags.Add(tag.Trim());
    }

    public bool RemoveTag(string tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return false;
        return _tags.Remove(tag.Trim());
    }

    public bool HasTag(string tag)
        => !string.IsNullOrWhiteSpace(tag) && _tags.Contains(tag.Trim());

    public Vector3 TransformLocalPoint(Vector3 localPoint)
    {
        float rad = RotationEulerDeg.Y * (MathF.PI / 180f);
        float c = MathF.Cos(rad);
        float s = MathF.Sin(rad);
        float rx = (localPoint.X * c) + (localPoint.Z * s);
        float rz = (-localPoint.X * s) + (localPoint.Z * c);
        return new Vector3(
            Position.X + (rx * Scale.X),
            Position.Y + (localPoint.Y * Scale.Y),
            Position.Z + (rz * Scale.Z));
    }

    public void RecalculateWorldBounds()
    {
        float rad = RotationEulerDeg.Y * (MathF.PI / 180f);
        float c = MathF.Cos(rad);
        float s = MathF.Sin(rad);

        var sx = MathF.Abs(Scale.X);
        var sy = MathF.Abs(Scale.Y);
        var sz = MathF.Abs(Scale.Z);

        float hx = (_localSize.X * 0.5f) * sx;
        float hy = (_localSize.Y * 0.5f) * sy;
        float hz = (_localSize.Z * 0.5f) * sz;

        // World-space rotated AABB half-extents for arbitrary yaw rotation
        float worldHx = (MathF.Abs(c) * hx) + (MathF.Abs(s) * hz);
        float worldHz = (MathF.Abs(s) * hx) + (MathF.Abs(c) * hz);

        var center = TransformLocalPoint(_localOffset);
        _worldBoundsMin = new Vector3(center.X - worldHx, center.Y - hy, center.Z - worldHz);
        _worldBoundsMax = new Vector3(center.X + worldHx, center.Y + hy, center.Z + worldHz);
    }

    public void SyncBoundsFromVoxelGrid()
    {
        if (VoxelGrid is null)
            return;
        var (size, offset) = VoxelGrid.ComputeEntityLocalBounds();
        SetLocalBounds(size, offset);
    }

    internal void SyncFromParentGrid()
    {
        if (ParentGrid is null || !ParentGrid.IsAlive)
            return;
        var worldPos = ParentGrid.TransformLocalPoint(AttachedLocalOffset);
        float worldYaw = NormalizeYaw(ParentGrid.GetYaw() + AttachedLocalYawDeg);
        SetTransform(worldPos, worldYaw);
    }

    private void NotifyBoundsChanged()
    {
        RecalculateWorldBounds();
        OnBoundsChanged?.Invoke(this);

        if (AttachedChildren.Count > 0)
        {
            for (int i = 0; i < AttachedChildren.Count; i++)
            {
                if (AttachedChildren[i].IsAlive)
                    AttachedChildren[i].SyncFromParentGrid();
            }
        }
    }

    public override void Draw3D()
    {
        if (!Visible || !IsAlive)
            return;

        // Guard for headless/unit-test execution when no Raylib OpenGL context is active
        if (!Raylib.IsWindowReady())
            return;

        if (VoxelGrid is not null && RenderStreamer is not null)
        {
            if (RenderStreamer.EntityRenderFrustum is { } frustum)
            {
                var (min, max) = VoxelGrid.GetRenderBounds(Position, RotationEulerDeg.Y, Scale);
                if (!frustum.IntersectsAabb(min, max)) return;
            }
            RenderStreamer.VoxelEntityDrawCalls += VoxelGrid.Draw3D(RenderStreamer, RenderContentRegistry, Position, RotationEulerDeg.Y, Scale);
            return;
        }

        if (HasGeometry)
        {
            base.Draw3D();
            return;
        }

        var drawSize = new Vector3(
            MathF.Max(0.02f, _localSize.X * VisualScale.X * Scale.X),
            MathF.Max(0.02f, _localSize.Y * VisualScale.Y * Scale.Y),
            MathF.Max(0.02f, _localSize.Z * VisualScale.Z * Scale.Z));

        var localCenter = _localOffset + VisualOffset;
        var fillColor = IsEmissive ? BoostEmissive(Color) : Color;
        var borderColor = IsEmissive
            ? new Color(255, 250, 210, 240)
            : new Color(24, 28, 36, 210);

        Rlgl.PushMatrix();
        Rlgl.Translatef(Position.X, Position.Y, Position.Z);
        if (MathF.Abs(RotationEulerDeg.Y) > 0.001f)
            Rlgl.Rotatef(RotationEulerDeg.Y, 0f, 1f, 0f);

        if (string.Equals(VisualShape, "voxels", StringComparison.OrdinalIgnoreCase) &&
            VoxelVisuals is { Count: > 0 })
        {
            for (int i = 0; i < VoxelVisuals.Count; i++)
            {
                var v = VoxelVisuals[i];
                var vPos = new Vector3(v.X + 0.5f, v.Y + 0.5f, v.Z + 0.5f) + VisualOffset;
                Raylib.DrawCube(vPos, VisualScale.X, VisualScale.Y, VisualScale.Z, fillColor);
                if (DrawWireframeBorder)
                    Raylib.DrawCubeWires(vPos, VisualScale.X, VisualScale.Y, VisualScale.Z, borderColor);
            }
        }
        else
        {
            Raylib.DrawCube(localCenter, drawSize.X, drawSize.Y, drawSize.Z, fillColor);
            if (DrawWireframeBorder)
                Raylib.DrawCubeWires(localCenter, drawSize.X + 0.004f, drawSize.Y + 0.004f, drawSize.Z + 0.004f, borderColor);
            if (IsEmissive)
                Raylib.DrawCubeWires(localCenter, drawSize.X + 0.03f, drawSize.Y + 0.03f, drawSize.Z + 0.03f, new Color(fillColor.R, fillColor.G, fillColor.B, (byte)135));
        }

        Rlgl.PopMatrix();
    }

    public override void Unload()
    {
        VoxelGrid?.Dispose();
        base.Unload();
    }

    private static Color BoostEmissive(Color c)
    {
        byte r = (byte)Math.Clamp((int)(c.R * 1.35f) + 35, 0, 255);
        byte g = (byte)Math.Clamp((int)(c.G * 1.35f) + 35, 0, 255);
        byte b = (byte)Math.Clamp((int)(c.B * 1.35f) + 35, 0, 255);
        return new Color(r, g, b, c.A);
    }

    private static float NormalizeYaw(float deg)
    {
        float y = deg % 360f;
        return y < 0f ? y + 360f : y;
    }
}
