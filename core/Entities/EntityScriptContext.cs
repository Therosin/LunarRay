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
using MoonSharp.Interpreter;

namespace LunarRay.Core.Entities;

[MoonSharpUserData]
public sealed class AiActionView
{
    public string Task { get; }
    public string Label { get; }
    public float Score { get; }
    public string? TargetId { get; }
    public float TargetX { get; }
    public float TargetY { get; }
    public float TargetZ { get; }
    public float Duration { get; }

    public AiActionView(UtilityActionCandidate candidate)
    {
        Task = candidate.Task.ToString();
        Label = candidate.Label;
        Score = candidate.Score;
        TargetId = candidate.TargetEntityId;
        TargetX = candidate.TargetCoord?.X ?? 0f;
        TargetY = candidate.TargetCoord?.Y ?? 0f;
        TargetZ = candidate.TargetCoord?.Z ?? 0f;
        Duration = candidate.DurationSec;
    }
}

/// <summary>
/// Context passed into flyweight prefab Lua callbacks: fn(ctx).
/// Carries the entity handle plus that entity's isolated per-instance state table (ctx.state).
/// </summary>
[MoonSharpUserData]
public sealed class EntityScriptContext
{
    private static readonly Logger _logger = new("LuaEntityEvent");
    private readonly List<UtilityActionCandidate>? _addedCandidates;

    public string EventName { get; }
    public EntityLuaHandle Entity { get; }
    public Table? State { get; }
    public string? Actor { get; }
    public float Dt { get; }
    public string? Port { get; }
    public DynValue? Value { get; }
    public DynValue? OldValue { get; }
    public string? Channel { get; }
    public DynValue? Payload { get; }
    public string? SenderId { get; }
    public AiActionView? Action { get; }
    public string? SituationId { get; }
    public string? Text { get; }
    public string? Tone { get; }
    public string? PoolId { get; }
    public bool Cancel { get; set; }
    internal UtilityActionCandidate? OverriddenAction { get; private set; }

    public EntityScriptContext(
        string eventName,
        EntityLuaHandle entity,
        Table? state,
        string? actor = null,
        float dt = 0f,
        string? port = null,
        DynValue? value = null,
        DynValue? oldValue = null,
        string? channel = null,
        DynValue? payload = null,
        string? senderId = null,
        AiActionView? action = null,
        List<UtilityActionCandidate>? candidateCollector = null,
        string? situationId = null,
        string? text = null,
        string? tone = null,
        string? poolId = null)
    {
        EventName = eventName;
        Entity = entity;
        State = state;
        Actor = actor;
        Dt = dt;
        Port = port;
        Value = value;
        OldValue = oldValue;
        Channel = channel;
        Payload = payload;
        SenderId = senderId;
        Action = action;
        _addedCandidates = candidateCollector;
        SituationId = situationId;
        Text = text;
        Tone = tone;
        PoolId = poolId;
    }

    public void AddCandidate(string task, string label, double score, DynValue? opts = null)
    {
        if (_addedCandidates is null)
            return;
        _addedCandidates.Add(ParseCandidate(task, label, (float)score, opts));
    }

    public void OverrideAction(string task, string label, DynValue? opts = null)
    {
        OverriddenAction = ParseCandidate(task, label, Action?.Score ?? 100f, opts);
    }

    private static UtilityActionCandidate ParseCandidate(string task, string label, float score, DynValue? opts)
    {
        if (!Enum.TryParse<NpcTaskKind>(task, ignoreCase: true, out var parsedTask))
            parsedTask = NpcTaskKind.Wander;

        string? targetId = null;
        Vector3? targetCoord = null;
        float duration = 3.0f;

        if (opts is { Type: DataType.Table, Table: var tbl })
        {
            if (tbl.Get("targetId").Type == DataType.String)
                targetId = tbl.Get("targetId").String;
            if (tbl.Get("duration").Type == DataType.Number)
                duration = MathF.Max(0.2f, (float)tbl.Get("duration").Number);

            var xVal = tbl.Get("x");
            var yVal = tbl.Get("y");
            var zVal = tbl.Get("z");
            if (xVal.Type == DataType.Number && yVal.Type == DataType.Number && zVal.Type == DataType.Number)
                targetCoord = new Vector3((float)xVal.Number, (float)yVal.Number, (float)zVal.Number);
        }

        return new UtilityActionCandidate
        {
            Task = parsedTask,
            Label = string.IsNullOrWhiteSpace(label) ? parsedTask.ToString() : label,
            Score = score,
            TargetEntityId = targetId,
            TargetCoord = targetCoord,
            DurationSec = duration,
        };
    }

    public void Log(string message)
    {
        if (!string.IsNullOrWhiteSpace(message))
            _logger.LogInfo($"[{EventName}:{Entity.GetPrefabId()}:{Entity.GetId()}] {message}");
    }
}
