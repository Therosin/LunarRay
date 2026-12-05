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

using MoonSharp.Interpreter;

namespace LunarRay.Core.Entities;

/// <summary>
/// Context passed into flyweight prefab Lua callbacks: fn(ctx).
/// Carries the entity handle plus that entity's isolated per-instance state table (ctx.state).
/// </summary>
[MoonSharpUserData]
public sealed class EntityScriptContext
{
    private static readonly Logger _logger = new("LuaEntityEvent");

    public string EventName { get; }
    public EntityLuaHandle Entity { get; }
    public Table? State { get; }
    public string? Actor { get; }
    public float Dt { get; }
    public bool Cancel { get; set; }

    public EntityScriptContext(
        string eventName,
        EntityLuaHandle entity,
        Table? state,
        string? actor = null,
        float dt = 0f)
    {
        EventName = eventName;
        Entity = entity;
        State = state;
        Actor = actor;
        Dt = dt;
    }

    public void Log(string message)
    {
        if (!string.IsNullOrWhiteSpace(message))
            _logger.LogInfo($"[{EventName}:{Entity.GetPrefabId()}:{Entity.GetId()}] {message}");
    }
}
