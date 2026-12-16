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
public sealed class WireOverlayRenderer : IDisposable
{
    private const int ArcSegments = 24;
    private const int TubeSides = 8;
    private const int MaxPacketsPerWire = 8;
    private const float CoreRadius = 0.0068f;
    private const float CladdingRadius = 0.0135f;

    private readonly record struct WirePacket(float Progress, float Intensity);

    private sealed class WireVisualState
    {
        public long LastSeenRevision = -1;
        public int PendingBurstCount;
        public float LastPacketSpawnTime = -10f;
        public float LastOutputFlashTime = -10f;
        public float LastInputFlashTime = -10f;
        public float TrafficLevel;
        public float WavePhase;
        public readonly List<WirePacket> Packets = new(MaxPacketsPerWire);
    }

    private readonly IONetworkManager _network;
    private readonly EntityManager _entities;
    private readonly HashSet<string> _visibleEntityIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, WireVisualState> _wireStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly WireFiberShader _fiberShader = new();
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
        float steadyWaveSpeed = halfTickHz * 0.35f;

        var wires = _network.GetAllWires();
        Span<Vector3> pts = stackalloc Vector3[ArcSegments + 1];
        Span<Vector3> normals = stackalloc Vector3[ArcSegments + 1];
        Span<Vector3> binormals = stackalloc Vector3[ArcSegments + 1];
        Span<Vector4> packetUniforms = stackalloc Vector4[MaxPacketsPerWire];
        bool hasShader = _fiberShader.TryInitialize();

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

            state.TrafficLevel *= MathF.Exp(-dt * 1.4f);
            if (wire.SignalRevision != state.LastSeenRevision)
            {
                long deltaRevs = Math.Max(1L, wire.SignalRevision - state.LastSeenRevision);
                state.LastSeenRevision = wire.SignalRevision;
                state.PendingBurstCount = Math.Min(state.PendingBurstCount + (int)deltaRevs, 16);
                state.TrafficLevel = Math.Clamp(state.TrafficLevel + (0.28f * MathF.Min(deltaRevs, 4f)), 0f, 1f);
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

            state.WavePhase += dt * steadyWaveSpeed * (1f + (state.TrafficLevel * 1.25f));
            if (state.WavePhase > 1000f)
                state.WavePhase -= 1000f;

            bool active = wire.LastValue.IsActive;
            Color signalColor = ResolveWireColor(wire.LastValue, active);
            Vector3 signalVec = new(signalColor.R / 255f, signalColor.G / 255f, signalColor.B / 255f);

            BuildCurveFrames(p0, p1, p2, pts, normals, binormals);

            float baseTailLen = (wire.LastValue.Kind is IOValueKind.String or IOValueKind.Table) ? 0.12f : 0.16f;
            int packetCount = Math.Min(state.Packets.Count, MaxPacketsPerWire);
            for (int pk = 0; pk < packetCount; pk++)
            {
                var pkt = state.Packets[pk];
                float tailLen = MathF.Min(0.32f, baseTailLen * pkt.Intensity);
                packetUniforms[pk] = new Vector4(pkt.Progress, tailLen, pkt.Intensity, 0f);
            }

            float wireSeed = ComputeWireSeed(wire.WireId);

            if (hasShader)
            {
                Rlgl.DisableBackfaceCulling();
                try
                {
                    if (active || packetCount > 0)
                    {
                        _fiberShader.Begin(signalVec, active, state.WavePhase, state.TrafficLevel, wireSeed,
                            packetUniforms, packetCount, pass: 0);
                        try
                        {
                            DrawContinuousTube(pts, normals, binormals, CoreRadius, Color.White);
                        }
                        finally
                        {
                            _fiberShader.End();
                        }
                    }

                    Rlgl.DisableDepthMask();
                    Raylib.BeginBlendMode(BlendMode.Alpha);
                    _fiberShader.Begin(signalVec, active, state.WavePhase, state.TrafficLevel, wireSeed,
                        packetUniforms, packetCount, pass: 1);
                    try
                    {
                        DrawContinuousTube(pts, normals, binormals, CladdingRadius, Color.White);
                    }
                    finally
                    {
                        _fiberShader.End();
                        Raylib.EndBlendMode();
                        Rlgl.EnableDepthMask();
                    }
                }
                finally
                {
                    Rlgl.EnableBackfaceCulling();
                }
            }
            else
            {
                DrawFallbackContinuousTube(pts, normals, binormals, packetUniforms[..packetCount],
                    signalColor, active, state.WavePhase, state.TrafficLevel, wireSeed);
            }

            // Tangent-aligned port plug collars with departure/arrival LED flash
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

    internal static float EvaluateIllumination(
        float t,
        bool active,
        float wavePhase,
        float traffic,
        float wireSeed,
        ReadOnlySpan<Vector4> packets)
    {
        float clampedT = Math.Clamp(t, 0f, 1f);
        float clampedTraffic = Math.Clamp(traffic, 0f, 1f);

        float baseIllum = active ? 0.68f : 0f;
        float trafficMod = 0f;
        if (active)
        {
            float freq = 0.95f + ((1.85f - 0.95f) * clampedTraffic);
            float w1 = 0.5f + 0.5f * MathF.Sin(((clampedT * freq) - wavePhase) * 6.2831853f + wireSeed);
            float w2 = 0.5f + 0.5f * MathF.Sin(((clampedT * (freq * 1.65f)) - (wavePhase * 1.35f)) * 6.2831853f + (wireSeed * 2.1f));
            float wave = (w1 * 0.72f) + (w2 * 0.28f);
            float modAmp = 0.14f + ((0.34f - 0.14f) * clampedTraffic);
            trafficMod = wave * modAmp;
        }

        float packetSum = 0f;
        for (int i = 0; i < packets.Length; i++)
        {
            float headT = packets[i].X;
            float tailLen = MathF.Max(packets[i].Y, 0.04f);
            float inten = packets[i].Z;
            float d = headT - clampedT;

            float profile;
            if (d < 0f)
            {
                float lead = 0.028f * (0.85f + (0.15f * inten));
                profile = MathF.Exp(-(d * d) / (lead * lead));
            }
            else
            {
                float tailEdge = tailLen * 1.35f;
                float edgeRatio = Math.Clamp((clampedT - (headT - tailEdge)) / MathF.Max(tailEdge, 1e-5f), 0f, 1f);
                float smoothFade = edgeRatio * edgeRatio * (3f - (2f * edgeRatio));
                profile = MathF.Exp(-d / (tailLen * 0.42f)) * smoothFade;
            }
            packetSum += profile * inten * 0.95f;
        }

        return baseIllum + trafficMod + packetSum;
    }

    private static void BuildCurveFrames(
        Vector3 p0,
        Vector3 p1,
        Vector3 p2,
        Span<Vector3> pts,
        Span<Vector3> normals,
        Span<Vector3> binormals)
    {
        Vector3 prevTangent = Vector3.UnitY;
        Vector3 normal = Vector3.UnitX;

        for (int s = 0; s <= ArcSegments; s++)
        {
            float t = (float)s / ArcSegments;
            pts[s] = EvalQuadraticBezier(p0, p1, p2, t);
            Vector3 tangent = SafeNormalize(EvalBezierTangent(p0, p1, p2, t), prevTangent);

            if (s == 0)
            {
                Vector3 upRef = MathF.Abs(tangent.Y) < 0.92f ? Vector3.UnitY : Vector3.UnitX;
                normal = SafeNormalize(Vector3.Cross(tangent, upRef), Vector3.UnitZ);
            }
            else
            {
                Vector3 projected = normal - (Vector3.Dot(normal, tangent) * tangent);
                if (projected.LengthSquared() < 1e-6f)
                {
                    Vector3 upRef = MathF.Abs(tangent.Y) < 0.92f ? Vector3.UnitY : Vector3.UnitX;
                    projected = Vector3.Cross(tangent, upRef);
                }
                normal = SafeNormalize(projected, normal);
            }

            normals[s] = normal;
            binormals[s] = SafeNormalize(Vector3.Cross(tangent, normal), Vector3.UnitZ);
            prevTangent = tangent;
        }
    }

    private static void DrawContinuousTube(
        ReadOnlySpan<Vector3> pts,
        ReadOnlySpan<Vector3> normals,
        ReadOnlySpan<Vector3> binormals,
        float radius,
        Color color)
    {
        Span<Vector2> ringUnit = stackalloc Vector2[TubeSides];
        for (int k = 0; k < TubeSides; k++)
        {
            float angle = (k * 6.2831853f) / TubeSides;
            ringUnit[k] = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
        }

        Rlgl.SetTexture(0);
        Rlgl.Begin(DrawMode.Quads);
        Rlgl.Color4ub(color.R, color.G, color.B, color.A);

        for (int s = 0; s < ArcSegments; s++)
        {
            float t0 = (float)s / ArcSegments;
            float t1 = (float)(s + 1) / ArcSegments;

            Vector3 c0 = pts[s];
            Vector3 n0 = normals[s];
            Vector3 b0 = binormals[s];

            Vector3 c1 = pts[s + 1];
            Vector3 n1 = normals[s + 1];
            Vector3 b1 = binormals[s + 1];

            for (int k = 0; k < TubeSides; k++)
            {
                int kNext = (k + 1) % TubeSides;
                Vector2 u0 = ringUnit[k];
                Vector2 u1 = ringUnit[kNext];

                Vector3 off00 = ((n0 * u0.X) + (b0 * u0.Y)) * radius;
                Vector3 off01 = ((n0 * u1.X) + (b0 * u1.Y)) * radius;
                Vector3 off10 = ((n1 * u0.X) + (b1 * u0.Y)) * radius;
                Vector3 off11 = ((n1 * u1.X) + (b1 * u1.Y)) * radius;

                Vector3 v00 = c0 + off00;
                Vector3 v01 = c0 + off01;
                Vector3 v10 = c1 + off10;
                Vector3 v11 = c1 + off11;

                float rFrac0 = (float)k / TubeSides;
                float rFrac1 = (float)(k + 1) / TubeSides;

                Rlgl.TexCoord2f(t0, rFrac0); Rlgl.Vertex3f(v00.X, v00.Y, v00.Z);
                Rlgl.TexCoord2f(t1, rFrac0); Rlgl.Vertex3f(v10.X, v10.Y, v10.Z);
                Rlgl.TexCoord2f(t1, rFrac1); Rlgl.Vertex3f(v11.X, v11.Y, v11.Z);
                Rlgl.TexCoord2f(t0, rFrac1); Rlgl.Vertex3f(v01.X, v01.Y, v01.Z);
            }
        }

        Rlgl.End();
    }

    private static void DrawFallbackContinuousTube(
        ReadOnlySpan<Vector3> pts,
        ReadOnlySpan<Vector3> normals,
        ReadOnlySpan<Vector3> binormals,
        ReadOnlySpan<Vector4> packets,
        Color signalColor,
        bool active,
        float wavePhase,
        float traffic,
        float wireSeed)
    {
        Span<Vector2> ringUnit = stackalloc Vector2[TubeSides];
        for (int k = 0; k < TubeSides; k++)
        {
            float angle = (k * 6.2831853f) / TubeSides;
            ringUnit[k] = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
        }

        Color idleCladding = new(42, 58, 82, 130);
        Rlgl.DisableBackfaceCulling();
        Rlgl.SetTexture(0);
        Rlgl.Begin(DrawMode.Quads);

        for (int s = 0; s < ArcSegments; s++)
        {
            float t0 = (float)s / ArcSegments;
            float t1 = (float)(s + 1) / ArcSegments;

            float il0 = EvaluateIllumination(t0, active, wavePhase, traffic, wireSeed, packets);
            float il1 = EvaluateIllumination(t1, active, wavePhase, traffic, wireSeed, packets);

            Color col0 = il0 > 0.02f
                ? ScaleAndBrighten(signalColor, Math.Clamp(il0 * 0.9f, 0.35f, 1.3f), Math.Clamp((il0 - 0.85f) * 0.6f, 0f, 0.88f), 220)
                : idleCladding;
            Color col1 = il1 > 0.02f
                ? ScaleAndBrighten(signalColor, Math.Clamp(il1 * 0.9f, 0.35f, 1.3f), Math.Clamp((il1 - 0.85f) * 0.6f, 0f, 0.88f), 220)
                : idleCladding;

            float radius = (active || packets.Length > 0) ? CoreRadius : CladdingRadius;
            for (int k = 0; k < TubeSides; k++)
            {
                int kNext = (k + 1) % TubeSides;
                Vector2 u0 = ringUnit[k];
                Vector2 u1 = ringUnit[kNext];

                Vector3 v00 = pts[s] + (((normals[s] * u0.X) + (binormals[s] * u0.Y)) * radius);
                Vector3 v01 = pts[s] + (((normals[s] * u1.X) + (binormals[s] * u1.Y)) * radius);
                Vector3 v10 = pts[s + 1] + (((normals[s + 1] * u0.X) + (binormals[s + 1] * u0.Y)) * radius);
                Vector3 v11 = pts[s + 1] + (((normals[s + 1] * u1.X) + (binormals[s + 1] * u1.Y)) * radius);

                Rlgl.Color4ub(col0.R, col0.G, col0.B, col0.A);
                Rlgl.Vertex3f(v00.X, v00.Y, v00.Z);
                Rlgl.Color4ub(col1.R, col1.G, col1.B, col1.A);
                Rlgl.Vertex3f(v10.X, v10.Y, v10.Z);
                Rlgl.Vertex3f(v11.X, v11.Y, v11.Z);
                Rlgl.Color4ub(col0.R, col0.G, col0.B, col0.A);
                Rlgl.Vertex3f(v01.X, v01.Y, v01.Z);
            }
        }

        Rlgl.End();
        Rlgl.EnableBackfaceCulling();
    }

    private static float ComputeWireSeed(string wireId)
    {
        unchecked
        {
            uint hash = 2166136261u;
            for (int i = 0; i < wireId.Length; i++)
            {
                hash ^= wireId[i];
                hash *= 16777619u;
            }
            return (hash % 6283u) * 0.001f;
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

    private static void DrawPortPlug(Vector3 anchor, Vector3 outDir, Color ledColor, float flash)
    {
        var collarEnd = anchor + (outDir * 0.060f);
        Raylib.DrawCylinderEx(anchor, collarEnd, 0.024f, 0.018f, 8, new Color((byte)48, (byte)56, (byte)70, (byte)245));

        var ringStart = anchor + (outDir * 0.044f);
        var ringEnd = anchor + (outDir * 0.070f);
        Color ringColor = flash > 0.01f
            ? ScaleAndBrighten(ledColor, 1f, 0.75f * flash, 255)
            : ledColor;
        float ringRadius = 0.025f + (0.008f * flash);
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

    private static Vector3 EvalBezierTangent(Vector3 p0, Vector3 p1, Vector3 p2, float t)
        => (2f * (1f - t) * (p1 - p0)) + (2f * t * (p2 - p1));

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

    public void Dispose()
    {
        _fiberShader.Dispose();
    }
}
