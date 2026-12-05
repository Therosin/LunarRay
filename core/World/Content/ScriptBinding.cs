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
using LunarRay.Assets;
using LunarRay.FileSystem;
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Core.World.Content;

/// <summary>
/// YAML script specification shared by Blocks, Resources, Covers, and Prefabs.
/// Supports either an external VFS file ('file') or inline Lua code ('source'),
/// plus an explicit event-to-function dispatch map ('events').
/// </summary>
public sealed class ScriptSpec
{
    public string? File { get; init; }
    public string? Source { get; init; }
    public Dictionary<string, string> Events { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public bool HasScript => !string.IsNullOrWhiteSpace(File) || !string.IsNullOrWhiteSpace(Source);
}

/// <summary>
/// Context object passed to Lua event handlers: lua_func(ctx).
/// </summary>
[MoonSharpUserData]
public sealed class ScriptEventContext
{
    private static readonly Logger _logger = new("LuaBlockEvent");

    public string EventName { get; }
    public string? BlockId { get; }
    public string? ResourceId { get; }
    public string? CoverId { get; }
    public string? EffectId { get; }
    public float WorldX { get; }
    public float WorldY { get; }
    public float WorldZ { get; }
    public string Face { get; }
    public bool Cancel { get; set; }

    public ScriptEventContext(
        string eventName,
        string? blockId,
        string? resourceId,
        string? coverId,
        string? effectId,
        Vector3 worldPosition,
        OctreeFace face)
    {
        EventName = eventName;
        BlockId = blockId;
        ResourceId = resourceId;
        CoverId = coverId;
        EffectId = effectId;
        WorldX = worldPosition.X;
        WorldY = worldPosition.Y;
        WorldZ = worldPosition.Z;
        Face = face.ToString();
    }

    public void Log(string message)
    {
        if (!string.IsNullOrWhiteSpace(message))
            _logger.LogInfo($"[{EventName}:{BlockId ?? "none"}] {message}");
    }
}

/// <summary>
/// Flyweight compiled Lua script binding: compiled once per Block/Resource/Cover/Prefab type
/// into an isolated LuaNamespace with O(1) cached event handler lookup.
/// </summary>
public sealed class CompiledScriptBinding
{
    private static readonly Logger _logger = new("CompiledScriptBinding");

    private readonly LuaState _lua;
    private readonly string _namespaceName;
    private readonly Dictionary<string, string> _eventHandlers;

    public string NamespaceName => _namespaceName;
    public IReadOnlyDictionary<string, string> EventHandlers => _eventHandlers;

    private CompiledScriptBinding(LuaState lua, string namespaceName, Dictionary<string, string> eventHandlers)
    {
        _lua = lua;
        _namespaceName = namespaceName;
        _eventHandlers = eventHandlers;
    }

    public static CompiledScriptBinding? TryCompile(LuaState lua, string ownerKey, ScriptSpec? spec)
    {
        if (lua is null || spec is null || !spec.HasScript)
            return null;

        string? code = null;
        string moduleName = ownerKey;

        if (!string.IsNullOrWhiteSpace(spec.File))
        {
            var path = spec.File.Trim();
            var scriptsVfs = LuaFSBinder.UseVFS("scripts");
            if (scriptsVfs is not null && scriptsVfs.Exists(path))
            {
                code = scriptsVfs.ReadAllText(path);
                moduleName = $"scripts/{path}";
            }
            else if (AssetLoader.Exists(path))
            {
                code = AssetLoader.ReadAllText(path);
                moduleName = $"assets/{path}";
            }
            else
            {
                _logger.LogWarning($"Script file '{path}' for '{ownerKey}' was not found in scripts or assets VFS.");
                return null;
            }
        }
        else if (!string.IsNullOrWhiteSpace(spec.Source))
        {
            code = spec.Source;
            moduleName = $"{ownerKey}:inline";
        }

        if (string.IsNullOrWhiteSpace(code))
            return null;

        try
        {
            lua.RegisterType<ScriptEventContext>();
            string nsName = SanitizeNamespaceName(ownerKey);
            var ns = lua.GetNamespace(nsName);
            ns.DoString(code, moduleName);

            var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (spec.Events is not null)
            {
                foreach (var kv in spec.Events)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                        continue;

                    string fnName = kv.Value.Trim();
                    if (ns.IsFunction(fnName))
                    {
                        resolved[kv.Key.Trim()] = fnName;
                    }
                    else
                    {
                        _logger.LogWarning($"Event '{kv.Key}' on '{ownerKey}' references missing Lua function '{fnName}'.");
                    }
                }
            }

            // Also auto-discover optional entity persistence and AI hooks if declared in the script
            if (!resolved.ContainsKey("on_save") && ns.IsFunction("on_save"))
                resolved["on_save"] = "on_save";
            if (!resolved.ContainsKey("on_load") && ns.IsFunction("on_load"))
                resolved["on_load"] = "on_load";
            if (!resolved.ContainsKey("on_ai_candidates") && ns.IsFunction("on_ai_candidates"))
                resolved["on_ai_candidates"] = "on_ai_candidates";
            if (!resolved.ContainsKey("on_ai_decision") && ns.IsFunction("on_ai_decision"))
                resolved["on_ai_decision"] = "on_ai_decision";
            if (!resolved.ContainsKey("on_situation_entered") && ns.IsFunction("on_situation_entered"))
                resolved["on_situation_entered"] = "on_situation_entered";
            if (!resolved.ContainsKey("on_npc_speak") && ns.IsFunction("on_npc_speak"))
                resolved["on_npc_speak"] = "on_npc_speak";

            return new CompiledScriptBinding(lua, nsName, resolved);
        }
        catch (Exception ex)
        {
            _logger.LogError($"Failed to compile Lua script for '{ownerKey}': {ex.Message}");
            return null;
        }
    }

    public bool HasEvent(string eventName)
        => !string.IsNullOrWhiteSpace(eventName) && _eventHandlers.ContainsKey(eventName);

    public bool TryInvoke(string eventName, ScriptEventContext context)
        => TryInvoke(eventName, (object)context);

    public bool TryInvoke(string eventName, object context)
        => TryInvokeReturning(eventName, out _, context);

    public bool TryInvokeReturning(string eventName, out DynValue result, params object[] args)
    {
        result = DynValue.Nil;
        if (string.IsNullOrWhiteSpace(eventName))
            return false;

        if (!_eventHandlers.TryGetValue(eventName, out var fnName))
            return false;

        try
        {
            result = _lua.CallFunction(fnName, _namespaceName, args);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError($"Lua event '{eventName}' -> '{fnName}' in '{_namespaceName}' failed: {ex.Message}");
            return false;
        }
    }

    private static string SanitizeNamespaceName(string key)
    {
        var chars = key.Select(static c => char.IsLetterOrDigit(c) || c == '_' ? c : '_').ToArray();
        return new string(chars);
    }
}
