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
    private const int ArcSegments = 16;
    private const int MaxPacketsPerWire = 8;

    private readonly record struct WirePacket(float Progress, float Intensity);

    private sealed class WireVisualState
    {
        public long LastSeenRevision = -1;
        public int PendingBurstCount;
        public float LastPacketSpawnTime = -10f;
        public float LastOutputFlashTime = -10f;
        public float LastInputFlashTime = -10f;
        public readonly List<WirePacket> Packets = new(MaxPacketsPerWire);
    }

    private readonly IONetworkManager _network;
    private readonly EntityManager _entities;
    private readonly HashSet<string> _visibleEntityIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WireVisualState> _wireStates = new(StringComparer.OrdinalIgnoreCase);
    private float _lastDrawTime = -1f;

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
        _wireStates.Clear();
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

        float dt = _lastDrawTime >= 0f ? Math.Clamp(elapsedSeconds - _lastDrawTime, 0f, 0.1f) : 0.016f;
        _lastDrawTime = elapsedSeconds;

        // Half logic-tick cadence (e.g. 20 Hz logic -> 10 Hz visual pulse / wave rate)
        float halfTickHz = MathF.Max(1f, _network.LogicTickHz * 0.5f);
        float minPacketInterval = 1f / halfTickHz;
        float steadyWaveSpeed = halfTickHz * 0.35f; // smooth flowing shimmer along constant ON wires

        var wires = _network.GetAllWires();
        Span<Vector3> pts = stackalloc Vector3[ArcSegments + 1];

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
            float dist;
            if (ReferenceEquals(src, dst))
            {
                p1 = p0 + new Vector3(0f, 0.9f, 0f);
                p0 += new Vector3(-0.18f, 0.12f, 0f);
                p2 += new Vector3(0.18f, 0.12f, 0f);
                dist = 1.6f;
            }
            else
            {
                dist = Vector3.Distance(p0, p2);
                float lift = Math.Clamp(0.22f + (dist * 0.12f), 0.22f, 1.4f);
                p1 = ((p0 + p2) * 0.5f) + new Vector3(0f, lift, 0f);
            }

            // Track per-wire signal transitions and advance traveling light packets
            if (!_wireStates.TryGetValue(wire.WireId, out var state))
            {
                state = new WireVisualState { LastSeenRevision = wire.SignalRevision };
                _wireStates[wire.WireId] = state;
            }

            if (wire.SignalRevision != state.LastSeenRevision)
            {
                long deltaRevs = Math.Max(1L, wire.SignalRevision - state.LastSeenRevision);
                state.LastSeenRevision = wire.SignalRevision;
                state.PendingBurstCount = Math.Min(state.PendingBurstCount + (int)deltaRevs, 16);
            }

            if (state.PendingBurstCount > 0 && (elapsedSeconds - state.LastPacketSpawnTime) >= minPacketInterval)
            {
                // Multiple transmissions within one visual interval produce a brighter, more elongated packet
                float burstIntensity = Math.Clamp(1.0f + ((state.PendingBurstCount - 1) * 0.35f), 1.0f, 2.2f);
                state.PendingBurstCount = 0;

                if (state.Packets.Count >= MaxPacketsPerWire)
                    state.Packets.RemoveAt(0);
                state.Packets.Add(new WirePacket(0f, burstIntensity));
                state.LastPacketSpawnTime = elapsedSeconds;
                state.LastOutputFlashTime = elapsedSeconds;
            }

            float packetSpeed = Math.Clamp(2.2f / MathF.Max(0.85f, dist * 0.40f), 0.70f, 2.4f);
            for (int pk = state.Packets.Count - 1; pk >= 0; pk--)
            {
                var pkt = state.Packets[pk];
                float nextT = pkt.Progress + (dt * packetSpeed);
                if (nextT >= 1.0f)
                {
                    state.Packets.RemoveAt(pk);
                    state.LastInputFlashTime = elapsedSeconds;
                }
                else
                {
                    state.Packets[pk] = pkt with { Progress = nextT };
                }
            }

            bool active = wire.LastValue.IsActive;
            Color signalColor = ResolveWireColor(wire.LastValue, active);

            for (int s = 0; s <= ArcSegments; s++)
            {
                float t = (float)s / ArcSegments;
                pts[s] = EvalQuadraticBezier(p0, p1, p2, t);
            }

            // 1. Fiber-optic outer translucent cladding + steady glowing core (when ON)
            Color claddingColor = active
                ? new Color((byte)(signalColor.R * 0.45f), (byte)(signalColor.G * 0.45f), (byte)(signalColor.B * 0.45f), (byte)155)
                : new Color((byte)42, (byte)58, (byte)82, (byte)165);

            for (int s = 0; s < ArcSegments; s++)
            {
                var a = pts[s];
                var b = pts[s + 1];
                Raylib.DrawCylinderEx(a, b, 0.020f, 0.020f, 6, claddingColor);

                if (active)
                {
                    // Steady ON signal: luminous inner fiber core with gentle half-tick-rate flowing pulse wave
                    float segT = (s + 0.5f) / ArcSegments;
                    float wave = 0.5f + 0.5f * MathF.Sin((segT * 6.283185f * 1.4f) - (elapsedSeconds * steadyWaveSpeed * 6.283185f));
                    float boost = 0.68f + (0.32f * wave);
                    Color coreColor = ScaleAndBrighten(signalColor, boost, 0.25f * wave, 240);
                    float coreRadius = 0.0095f + (0.003f * wave);
                    Raylib.DrawCylinderEx(a, b, coreRadius, coreRadius, 5, coreColor);
                }
            }

            // 2. Traveling logic-tick data packets (elongated glowing fiber-optic light streaks)
            //    Idle / Boolean false wires remain dim and un-animated; packets appear on signal transitions.
            float baseTailLen = (wire.LastValue.Kind is IOValueKind.String or IOValueKind.Table) ? 0.12f : 0.16f;
            for (int pk = 0; pk < state.Packets.Count; pk++)
            {
                var pkt = state.Packets[pk];
                float tailLen = MathF.Min(0.32f, baseTailLen * pkt.Intensity);
                DrawFiberPulseStreak(p0, p1, p2, pkt.Progress, tailLength: tailLen, signalColor, pkt.Intensity);
            }

            // 3. Tangent-aligned port plug collars with departure/arrival LED flash
            var startDir = SafeNormalize(pts[1] - pts[0], Vector3.UnitY);
            var endDir = SafeNormalize(pts[ArcSegments] - pts[ArcSegments - 1], -Vector3.UnitY);
            float outFlash = Math.Clamp(1f - ((elapsedSeconds - state.LastOutputFlashTime) / 0.18f), 0f, 1f);
            float inFlash = Math.Clamp(1f - ((elapsedSeconds - state.LastInputFlashTime) / 0.18f), 0f, 1f);

            DrawPortPlug(p0, startDir, new Color((byte)80, (byte)230, (byte)145, (byte)245), outFlash);
            DrawPortPlug(p2, -endDir, active ? new Color((byte)255, (byte)215, (byte)90, (byte)245) : new Color((byte)110, (byte)150, (byte)210, (byte)235), inFlash);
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

    [LuaBindingGroup("Wire overlay")]
    [LuaBinding("IO.WireOverlay.Show", "entityIdList:any", "void", "show.")]
    [LuaBinding("IO.WireOverlay.Clear", "", "void", "clear.")]
    [LuaBinding("IO.WireOverlay.IsVisible", "", "boolean", "is visible.")]
    [LuaBinding("IO.WireOverlay.Contains", "entityOrId:any", "boolean", "contains.")]
    [LuaBinding("IO.WireOverlay.GetVisibleEntities", "", "any", "get visible entities.")]
    [LuaBinding("IO.WireOverlay.SetSelectedSource", "entityOrId?:any|nil", "void", "set selected source.")]
    [LuaBinding("IO.WireOverlay.GetSelectedSource", "", "string|nil", "get selected source.")]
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

    private static void DrawFiberPulseStreak(
        Vector3 p0,
        Vector3 p1,
        Vector3 p2,
        float headT,
        float tailLength,
        Color baseColor,
        float intensity)
    {
        const int StreakSteps = 4;
        float startT = MathF.Max(0f, headT - tailLength);
        float span = headT - startT;
        if (span <= 0.002f)
            return;

        float widthScale = Math.Clamp(0.85f + (0.15f * intensity), 1.0f, 1.35f);
        Vector3 prev = EvalQuadraticBezier(p0, p1, p2, startT);
        for (int i = 1; i <= StreakSteps; i++)
        {
            float frac = (float)i / StreakSteps; // 0 = tail tip, 1 = bright head
            float t = startT + (span * frac);
            Vector3 next = EvalQuadraticBezier(p0, p1, p2, t);

            // Soft local outer bloom halo hugging the fiber (no dynamic point lights)
            float haloR0 = (0.018f + (0.014f * ((float)(i - 1) / StreakSteps))) * widthScale;
            float haloR1 = (0.018f + (0.014f * frac)) * widthScale;
            byte haloA = (byte)Math.Clamp((int)(80f * frac * MathF.Min(1.4f, intensity)), 15, 115);
            Raylib.DrawCylinderEx(prev, next, haloR0, haloR1, 6, new Color(baseColor.R, baseColor.G, baseColor.B, haloA));

            // White-hot luminous packet core tapering toward the tail
            float coreR0 = (0.006f + (0.009f * ((float)(i - 1) / StreakSteps))) * widthScale;
            float coreR1 = (0.006f + (0.009f * frac)) * widthScale;
            float whiteBoost = Math.Clamp(0.35f + (0.55f * frac) + (0.12f * (intensity - 1f)), 0f, 0.98f);
            Color coreCol = ScaleAndBrighten(baseColor, 1f, whiteBoost, (byte)Math.Clamp((int)(255f * (0.45f + 0.55f * frac)), 80, 255));
            Raylib.DrawCylinderEx(prev, next, coreR0, coreR1, 6, coreCol);

            prev = next;
        }
    }

    private static void DrawPortPlug(Vector3 anchor, Vector3 outDir, Color ledColor, float flash)
    {
        var collarEnd = anchor + (outDir * 0.075f);
        Raylib.DrawCylinderEx(anchor, collarEnd, 0.034f, 0.026f, 8, new Color((byte)48, (byte)56, (byte)70, (byte)245));

        var ringStart = anchor + (outDir * 0.055f);
        var ringEnd = anchor + (outDir * 0.088f);
        Color ringColor = flash > 0.01f
            ? ScaleAndBrighten(ledColor, 1f, 0.75f * flash, 255)
            : ledColor;
        float ringRadius = 0.036f + (0.010f * flash);
        Raylib.DrawCylinderEx(ringStart, ringEnd, ringRadius, ringRadius * 0.85f, 8, ringColor);
    }

    private static Color ScaleAndBrighten(Color c, float scale, float whiteBlend, byte alpha)
    {
        float r = Math.Clamp((c.R * scale) + ((255f - c.R) * whiteBlend), 0f, 255f);
        float g = Math.Clamp((c.G * scale) + ((255f - c.G) * whiteBlend), 0f, 255f);
        float b = Math.Clamp((c.B * scale) + ((255f - c.B) * whiteBlend), 0f, 255f);
        return new Color((byte)r, (byte)g, (byte)b, alpha);
    }

    private static Vector3 SafeNormalize(Vector3 v, Vector3 fallback)
    {
        float lenSq = v.LengthSquared();
        return lenSq > 1e-8f ? v / MathF.Sqrt(lenSq) : fallback;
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
