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
using LunarRay.Core.Entities;
using LunarRay.Lua;
using MoonSharp.Interpreter;
using Raylib_cs;

namespace LunarRay.Core.IO;

/// <summary>
/// Pure 3D diagnostic/editing wire renderer decoupled from gameplay wiring tools and policies.
/// Lua (or C#) explicitly tells the overlay which entity set to display and when to clear it.
/// </summary>
public sealed class WireOverlayRenderer
{
    private const int ArcSegments = 8;

    private readonly IONetworkManager _network;
    private readonly EntityManager _entities;
    private readonly HashSet<string> _visibleEntityIds = new(StringComparer.OrdinalIgnoreCase);

    public string? SelectedSourceEntityId { get; set; }
    public bool IsVisible => _visibleEntityIds.Count > 0;
    public int VisibleEntityCount => _visibleEntityIds.Count;

    public WireOverlayRenderer(IONetworkManager network, EntityManager entities)
    {
        _network = network ?? throw new ArgumentNullException(nameof(network));
        _entities = entities ?? throw new ArgumentNullException(nameof(entities));
    }

    public void Show(IEnumerable<string> entityIds)
    {
        _visibleEntityIds.Clear();
        if (entityIds is null)
            return;

        foreach (var id in entityIds)
        {
            if (!string.IsNullOrWhiteSpace(id) && _entities.Contains(id))
                _visibleEntityIds.Add(id.Trim());
        }
    }

    public void AddEntities(IEnumerable<string> entityIds)
    {
        if (entityIds is null)
            return;

        foreach (var id in entityIds)
        {
            if (!string.IsNullOrWhiteSpace(id) && _entities.Contains(id))
                _visibleEntityIds.Add(id.Trim());
        }
    }

    public void Clear()
    {
        _visibleEntityIds.Clear();
    }

    public bool Contains(string? entityId)
        => !string.IsNullOrWhiteSpace(entityId) && _visibleEntityIds.Contains(entityId.Trim());

    public IReadOnlyList<string> GetVisibleEntityIds()
    {
        // Prune any destroyed entities lazily
        if (_visibleEntityIds.Count > 0)
            _visibleEntityIds.RemoveWhere(id => !_entities.Contains(id));
        return _visibleEntityIds.OrderBy(static id => id, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public void Draw3D(float elapsedSeconds)
    {
        if (!Raylib.IsWindowReady())
            return;

        // Highlight selected wiring source entity if present
        if (!string.IsNullOrWhiteSpace(SelectedSourceEntityId))
        {
            if (_entities.TryGet(SelectedSourceEntityId, out var sel) && sel.IsAlive)
            {
                var size = (sel.WorldBoundsMax - sel.WorldBoundsMin) + new Vector3(0.08f);
                Raylib.DrawCubeWires(sel.WorldCenter, size.X, size.Y, size.Z, new Color(255, 215, 70, 245));
            }
            else
            {
                SelectedSourceEntityId = null;
            }
        }

        if (_visibleEntityIds.Count == 0)
            return;

        var wires = _network.GetAllWires();
        for (int i = 0; i < wires.Count; i++)
        {
            var wire = wires[i];
            if (!_visibleEntityIds.Contains(wire.SourceEntityId) || !_visibleEntityIds.Contains(wire.TargetEntityId))
                continue;

            if (!_entities.TryGet(wire.SourceEntityId, out var src) || !src.IsAlive || src.IO is null)
                continue;
            if (!_entities.TryGet(wire.TargetEntityId, out var dst) || !dst.IsAlive || dst.IO is null)
                continue;

            var p0 = src.IO.ResolveWorldPortAnchor(src, IOPortDirection.Output, wire.SourcePort);
            var p2 = dst.IO.ResolveWorldPortAnchor(dst, IOPortDirection.Input, wire.TargetPort);

            // Self-loop arcs cleanly above the entity so oscillator wires stay clearly visible
            Vector3 p1;
            if (ReferenceEquals(src, dst))
            {
                p1 = p0 + new Vector3(0f, 0.9f, 0f);
                p0 += new Vector3(-0.18f, 0.12f, 0f);
                p2 += new Vector3(0.18f, 0.12f, 0f);
            }
            else
            {
                float dist = Vector3.Distance(p0, p2);
                float lift = Math.Clamp(0.22f + (dist * 0.12f), 0.22f, 1.4f);
                p1 = ((p0 + p2) * 0.5f) + new Vector3(0f, lift, 0f);
            }

            bool active = wire.LastValue.IsActive;
            Color wireColor = ResolveWireColor(wire.LastValue, active);

            Vector3 prev = p0;
            for (int s = 1; s <= ArcSegments; s++)
            {
                float t = (float)s / ArcSegments;
                Vector3 next = EvalQuadraticBezier(p0, p1, p2, t);
                Raylib.DrawLine3D(prev, next, wireColor);
                prev = next;
            }

            // Endpoint markers (small green output node -> small blue/amber input node)
            Raylib.DrawSphere(p0, 0.055f, new Color(90, 230, 145, 240));
            Raylib.DrawSphere(p2, 0.055f, active ? new Color(255, 220, 95, 245) : new Color(120, 155, 210, 220));

            // Directional flow pulse moving source -> target
            float pulseT = active
                ? (elapsedSeconds * 0.85f) % 1.0f
                : 0.72f;
            var pulsePos = EvalQuadraticBezier(p0, p1, p2, pulseT);
            Raylib.DrawSphere(pulsePos, active ? 0.075f : 0.045f, active ? Color.White : wireColor);
        }

        // Subtle node highlight around every visible network entity
        foreach (var id in _visibleEntityIds)
        {
            if (!_entities.TryGet(id, out var ent) || !ent.IsAlive)
                continue;
            if (string.Equals(id, SelectedSourceEntityId, StringComparison.OrdinalIgnoreCase))
                continue;
            var size = (ent.WorldBoundsMax - ent.WorldBoundsMin) + new Vector3(0.04f);
            Raylib.DrawCubeWires(ent.WorldCenter, size.X, size.Y, size.Z, new Color(85, 215, 245, 165));
        }
    }

    public void BindLua(LuaState lua, EntityManager entityManager)
    {
        ArgumentNullException.ThrowIfNull(lua);
        ArgumentNullException.ThrowIfNull(entityManager);

        lua.RegisterFunction("IO.WireOverlay.Show", new Action<DynValue>(entityIdList =>
        {
            if (entityIdList is null || entityIdList.IsNil())
            {
                Clear();
                return;
            }
            if (entityIdList.Type != DataType.Table || entityIdList.Table is null)
                throw new ScriptRuntimeException("IO.WireOverlay.Show expects an array of entity IDs or handles.");

            var ids = new List<string>();
            foreach (var v in entityIdList.Table.Values)
            {
                if (v.Type == DataType.String && !string.IsNullOrWhiteSpace(v.String))
                    ids.Add(v.String);
                else if (v.Type == DataType.UserData && v.UserData?.Object is EntityLuaHandle h && h.IsValid())
                    ids.Add(h.GetId());
            }
            Show(ids);
        }));

        lua.RegisterFunction("IO.WireOverlay.Clear", new Action(Clear));
        lua.RegisterFunction("IO.WireOverlay.IsVisible", new Func<bool>(() => IsVisible));

        lua.RegisterFunction("IO.WireOverlay.Contains", new Func<DynValue, bool>(entityOrId =>
        {
            var ent = entityManager.ResolveLuaEntity(entityOrId);
            if (ent is not null)
                return Contains(ent.EntityId);
            return entityOrId.Type == DataType.String && Contains(entityOrId.String);
        }));

        lua.RegisterFunction("IO.WireOverlay.GetVisibleEntities", new Func<DynValue>(() =>
        {
            var ids = GetVisibleEntityIds();
            var tbl = lua.CreateTable();
            for (int i = 0; i < ids.Count; i++)
                tbl[i + 1] = ids[i];
            return DynValue.NewTable(tbl);
        }));

        lua.RegisterFunction("IO.WireOverlay.SetSelectedSource", new Action<DynValue?>(entityOrId =>
        {
            if (entityOrId is null || entityOrId.IsNil())
            {
                SelectedSourceEntityId = null;
                return;
            }
            var ent = entityManager.ResolveLuaEntity(entityOrId);
            SelectedSourceEntityId = ent is not null ? ent.EntityId : (entityOrId.Type == DataType.String ? entityOrId.String : null);
        }));

        lua.RegisterFunction("IO.WireOverlay.GetSelectedSource", new Func<string?>(() => SelectedSourceEntityId));
    }

    private static Vector3 EvalQuadraticBezier(Vector3 p0, Vector3 p1, Vector3 p2, float t)
    {
        float u = 1f - t;
        return (u * u * p0) + (2f * u * t * p1) + (t * t * p2);
    }

    private static Color ResolveWireColor(IOValue value, bool active)
    {
        if (!active)
            return new Color(95, 130, 175, 195);

        return value.Kind switch
        {
            IOValueKind.Boolean => new Color(65, 245, 255, 255),
            IOValueKind.Number => new Color(255, 195, 65, 255),
            IOValueKind.String => new Color(205, 135, 255, 255),
            IOValueKind.Table => new Color(125, 245, 165, 255),
            _ => new Color(110, 150, 195, 210),
        };
    }
}
