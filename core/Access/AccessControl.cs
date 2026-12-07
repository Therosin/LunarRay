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

using LunarRay.Core.Entities;
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Core.Access;

/// <summary>
/// Fine-grained actor permissions for interacting with entities, IO networks, and restricted sandboxes.
/// </summary>
[Flags]
public enum ActorPermission
{
    None = 0,
    Inspect = 1 << 0,
    Operate = 1 << 1,
    Configure = 1 << 2,
    Program = 1 << 3,
    All = Inspect | Operate | Configure | Program,
}

public static class ActorPermissionUtility
{
    public static ActorPermission Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return ActorPermission.None;

        var result = ActorPermission.None;
        var tokens = text.Split([',', '|', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var token in tokens)
        {
            result |= token.ToLowerInvariant() switch
            {
                "none" => ActorPermission.None,
                "inspect" => ActorPermission.Inspect,
                "operate" or "use" or "interact" => ActorPermission.Operate,
                "configure" or "wire" or "edit" => ActorPermission.Configure,
                "program" or "script" or "code" => ActorPermission.Program,
                "all" or "admin" or "*" => ActorPermission.All,
                _ => throw new ArgumentException($"Unknown permission '{token}'. Expected inspect, operate, configure, program, all, or none.", nameof(text)),
            };
        }

        return result;
    }

    public static string ToCanonicalName(ActorPermission permission) => permission switch
    {
        ActorPermission.None => "none",
        ActorPermission.Inspect => "inspect",
        ActorPermission.Operate => "operate",
        ActorPermission.Configure => "configure",
        ActorPermission.Program => "program",
        ActorPermission.All => "all",
        _ => permission.ToString().ToLowerInvariant(),
    };
}

/// <summary>
/// Per-entity ownership, optional logical access group, and explicit actor ACL overrides.
/// Completely decoupled from spatial placement or physical grids.
/// </summary>
public sealed class EntityAccessProfile
{
    private readonly Dictionary<string, ActorPermission> _grants = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ActorPermission> _revokes = new(StringComparer.OrdinalIgnoreCase);

    public string? OwnerId { get; set; }
    public string? AccessGroup { get; set; }
    public ActorPermission? DefaultPermissions { get; set; }

    public IReadOnlyDictionary<string, ActorPermission> Grants => _grants;
    public IReadOnlyDictionary<string, ActorPermission> Revokes => _revokes;

    public void Grant(string actorId, ActorPermission permission)
    {
        if (string.IsNullOrWhiteSpace(actorId) || permission == ActorPermission.None)
            return;

        string key = actorId.Trim();
        _grants[key] = _grants.TryGetValue(key, out var existing) ? (existing | permission) : permission;

        if (_revokes.TryGetValue(key, out var revoked))
        {
            var remaining = revoked & ~permission;
            if (remaining == ActorPermission.None)
                _revokes.Remove(key);
            else
                _revokes[key] = remaining;
        }
    }

    public void Revoke(string actorId, ActorPermission permission)
    {
        if (string.IsNullOrWhiteSpace(actorId) || permission == ActorPermission.None)
            return;

        string key = actorId.Trim();
        _revokes[key] = _revokes.TryGetValue(key, out var existing) ? (existing | permission) : permission;

        if (_grants.TryGetValue(key, out var granted))
        {
            var remaining = granted & ~permission;
            if (remaining == ActorPermission.None)
                _grants.Remove(key);
            else
                _grants[key] = remaining;
        }
    }

    public void ClearActorOverrides(string actorId)
    {
        if (string.IsNullOrWhiteSpace(actorId))
            return;
        string key = actorId.Trim();
        _grants.Remove(key);
        _revokes.Remove(key);
    }

    public bool EvaluateDefault(string actorId, ActorPermission requested)
    {
        if (requested == ActorPermission.None)
            return true;
        if (string.IsNullOrWhiteSpace(actorId))
            return false;

        string key = actorId.Trim();
        if (string.Equals(key, "system", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!string.IsNullOrWhiteSpace(OwnerId) &&
            string.Equals(OwnerId.Trim(), key, StringComparison.OrdinalIgnoreCase))
        {
            // Owner has full access unless explicitly revoked.
            if (_revokes.TryGetValue(key, out var ownerRevoked) && (ownerRevoked & requested) != ActorPermission.None)
                return false;
            return true;
        }

        ActorPermission effective = DefaultPermissions
            ?? (string.IsNullOrWhiteSpace(OwnerId) ? ActorPermission.All : ActorPermission.None);

        if (_grants.TryGetValue(key, out var granted))
            effective |= granted;
        if (_revokes.TryGetValue(key, out var revoked))
            effective &= ~revoked;

        return (effective & requested) == requested;
    }
}

/// <summary>
/// Engine-level actor permission evaluator with optional Lua policy resolver hook.
/// </summary>
public sealed class AccessManager
{
    private static readonly Logger _logger = new("AccessManager");

    private Func<string, EntityNode, ActorPermission, bool?>? _policyResolver;

    public bool HasCustomPolicy => _policyResolver is not null;

    public void SetPolicy(Func<string, EntityNode, ActorPermission, bool?>? resolver)
    {
        _policyResolver = resolver;
    }

    public void ClearPolicy()
    {
        _policyResolver = null;
    }

    public bool Can(string actorId, EntityNode entity, ActorPermission permission)
    {
        if (entity is null || !entity.IsAlive)
            return false;
        if (permission == ActorPermission.None)
            return true;
        if (string.IsNullOrWhiteSpace(actorId))
            return false;

        string normalizedActor = actorId.Trim();
        if (string.Equals(normalizedActor, "system", StringComparison.OrdinalIgnoreCase))
            return true;

        var policy = _policyResolver;
        if (policy is not null)
        {
            try
            {
                bool? decision = policy(normalizedActor, entity, permission);
                if (decision.HasValue)
                    return decision.Value;
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"Custom access policy failed for actor '{normalizedActor}' on entity '{entity.EntityId}': {ex.Message}");
            }
        }

        return entity.Access.EvaluateDefault(normalizedActor, permission);
    }

    public bool Can(string actorId, EntityNode entity, string permissionName)
        => Can(actorId, entity, ActorPermissionUtility.Parse(permissionName));

    public void SetOwner(EntityNode entity, string? ownerId)
    {
        ArgumentNullException.ThrowIfNull(entity);
        entity.Access.OwnerId = string.IsNullOrWhiteSpace(ownerId) ? null : ownerId.Trim();
    }

    public void SetGroup(EntityNode entity, string? groupName)
    {
        ArgumentNullException.ThrowIfNull(entity);
        entity.Access.AccessGroup = string.IsNullOrWhiteSpace(groupName) ? null : groupName.Trim();
    }

    public void Grant(EntityNode entity, string actorId, ActorPermission permission)
    {
        ArgumentNullException.ThrowIfNull(entity);
        entity.Access.Grant(actorId, permission);
    }

    public void Revoke(EntityNode entity, string actorId, ActorPermission permission)
    {
        ArgumentNullException.ThrowIfNull(entity);
        entity.Access.Revoke(actorId, permission);
    }

    public void SetDefaultPermissions(EntityNode entity, ActorPermission? permission)
    {
        ArgumentNullException.ThrowIfNull(entity);
        entity.Access.DefaultPermissions = permission;
    }

    [LuaBindingGroup("Access")]
    [LuaBinding("Access.Can", "actorId:string;entityOrId:any;perm:string", "boolean", "can.")]
    [LuaBinding("Access.SetOwner", "entityOrId:any;ownerId?:string|nil", "void", "set owner.")]
    [LuaBinding("Access.GetOwner", "entityOrId:any", "string|nil", "get owner.")]
    [LuaBinding("Access.SetGroup", "entityOrId:any;group?:string|nil", "void", "set group.")]
    [LuaBinding("Access.GetGroup", "entityOrId:any", "string|nil", "get group.")]
    [LuaBinding("Access.Grant", "entityOrId:any;actorId:string;perm:string", "void", "grant.")]
    [LuaBinding("Access.Revoke", "entityOrId:any;actorId:string;perm:string", "void", "revoke.")]
    [LuaBinding("Access.SetDefault", "entityOrId:any;perm?:string|nil", "void", "set default.")]
    [LuaBinding("Access.SetPolicy", "fn:function", "void", "set policy.")]
    [LuaBinding("Access.ClearPolicy", "", "void", "clear policy.")]
    public void BindLua(LuaState lua, EntityManager entityManager)
    {
        ArgumentNullException.ThrowIfNull(lua);
        ArgumentNullException.ThrowIfNull(entityManager);

        EntityNode ResolveEntity(DynValue entityOrId)
        {
            var entity = entityManager.ResolveLuaEntity(entityOrId);
            if (entity is null || !entity.IsAlive)
                throw new ScriptRuntimeException("Access API expected a valid entity handle or entity ID.");
            return entity;
        }

        static ActorPermission ParsePerm(string perm)
        {
            try
            {
                return ActorPermissionUtility.Parse(perm);
            }
            catch (ArgumentException ex)
            {
                throw new ScriptRuntimeException(ex.Message);
            }
        }

        lua.RegisterFunction("Access.Can", new Func<string, DynValue, string, bool>((actorId, entityOrId, perm) =>
        {
            var entity = entityManager.ResolveLuaEntity(entityOrId);
            if (entity is null || !entity.IsAlive)
                return false;
            return Can(actorId, entity, ParsePerm(perm));
        }));

        lua.RegisterFunction("Access.SetOwner", new Action<DynValue, string?>((entityOrId, ownerId) =>
        {
            SetOwner(ResolveEntity(entityOrId), ownerId);
        }));

        lua.RegisterFunction("Access.GetOwner", new Func<DynValue, string?>(entityOrId =>
        {
            return ResolveEntity(entityOrId).Access.OwnerId;
        }));

        lua.RegisterFunction("Access.SetGroup", new Action<DynValue, string?>((entityOrId, group) =>
        {
            SetGroup(ResolveEntity(entityOrId), group);
        }));

        lua.RegisterFunction("Access.GetGroup", new Func<DynValue, string?>(entityOrId =>
        {
            return ResolveEntity(entityOrId).Access.AccessGroup;
        }));

        lua.RegisterFunction("Access.Grant", new Action<DynValue, string, string>((entityOrId, actorId, perm) =>
        {
            Grant(ResolveEntity(entityOrId), actorId, ParsePerm(perm));
        }));

        lua.RegisterFunction("Access.Revoke", new Action<DynValue, string, string>((entityOrId, actorId, perm) =>
        {
            Revoke(ResolveEntity(entityOrId), actorId, ParsePerm(perm));
        }));

        lua.RegisterFunction("Access.SetDefault", new Action<DynValue, string?>((entityOrId, perm) =>
        {
            var entity = ResolveEntity(entityOrId);
            if (string.IsNullOrWhiteSpace(perm))
                SetDefaultPermissions(entity, null);
            else
                SetDefaultPermissions(entity, ParsePerm(perm));
        }));

        lua.RegisterFunction("Access.SetPolicy", new Action<DynValue>(fn =>
        {
            if (fn is null || fn.IsNil())
            {
                ClearPolicy();
                return;
            }

            if (fn.Type != DataType.Function)
                throw new ScriptRuntimeException("Access.SetPolicy expects a function(actorId, entity, permission) or nil.");

            SetPolicy((actorId, entity, permission) =>
            {
                var handle = entityManager.GetHandle(entity);
                var result = lua.CallCallback(fn, actorId, handle, ActorPermissionUtility.ToCanonicalName(permission));
                if (result is null || result.IsNil())
                    return null;
                return result.CastToBool();
            });
        }));

        lua.RegisterFunction("Access.ClearPolicy", new Action(ClearPolicy));
    }
}
