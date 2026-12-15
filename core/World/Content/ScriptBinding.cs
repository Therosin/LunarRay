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
using LunarRay.Core.Renderer;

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

    private readonly OctreeChunkStreamer? _streamer;
    private readonly VoxelUpdateSystem? _sim;
    private readonly WorldContentRegistry? _registry;

    public string EventName { get; }
    public string? BlockId { get; }
    public string? ResourceId { get; }
    public string? CoverId { get; }
    public string? EffectId { get; }
    public float WorldX { get; }
    public float WorldY { get; }
    public float WorldZ { get; }
    public int CellX { get; }
    public int CellY { get; }
    public int CellZ { get; }
    public byte FluidLevel { get; }
    public string? SubmergedFluidId { get; }
    public string Face { get; }
    public bool Cancel { get; set; }

    [MoonSharpHidden]
    internal int MutationsApplied { get; private set; }

    public ScriptEventContext(
        string eventName,
        string? blockId,
        string? resourceId,
        string? coverId,
        string? effectId,
        Vector3 worldPosition,
        OctreeFace face)
        : this(
            eventName,
            blockId,
            resourceId,
            coverId,
            effectId,
            worldPosition,
            face,
            cellX: (int)MathF.Floor(worldPosition.X),
            cellY: (int)MathF.Floor(worldPosition.Y),
            cellZ: (int)MathF.Floor(worldPosition.Z),
            fluidLevel: 0,
            submergedFluidId: null,
            streamer: null,
            sim: null,
            registry: null)
    {
    }

    internal ScriptEventContext(
        string eventName,
        string? blockId,
        string? resourceId,
        string? coverId,
        string? effectId,
        Vector3 worldPosition,
        OctreeFace face,
        int cellX,
        int cellY,
        int cellZ,
        byte fluidLevel,
        string? submergedFluidId,
        OctreeChunkStreamer? streamer,
        VoxelUpdateSystem? sim,
        WorldContentRegistry? registry)
    {
        EventName = eventName;
        BlockId = blockId;
        ResourceId = resourceId;
        CoverId = coverId;
        EffectId = effectId;
        WorldX = worldPosition.X;
        WorldY = worldPosition.Y;
        WorldZ = worldPosition.Z;
        CellX = cellX;
        CellY = cellY;
        CellZ = cellZ;
        FluidLevel = fluidLevel;
        SubmergedFluidId = submergedFluidId;
        Face = face.ToString();
        _streamer = streamer;
        _sim = sim;
        _registry = registry;
    }

    public void Log(string message)
    {
        if (!string.IsNullOrWhiteSpace(message))
            _logger.LogInfo($"[{EventName}:{BlockId ?? "none"}] {message}");
    }

    /// <summary>
    /// Inspects a neighbor voxel at (CellX + dx, CellY + dy, CellZ + dz).
    /// Returns a Lua table { x, y, z, solid, block, resource, cover, effect, fluidLevel, submergedFluid },
    /// or nil if the target chunk is unloaded or no streamer is bound.
    /// </summary>
    public DynValue GetNeighbor(Script script, int dx, int dy, int dz)
    {
        if (_streamer is null || script is null)
            return DynValue.Nil;

        int nx = CellX + dx;
        int ny = CellY + dy;
        int nz = CellZ + dz;
        if (!_streamer.TryInspectVoxelLayersAt(
                nx, ny, nz,
                out bool isSolid,
                out var blockId,
                out var resourceId,
                out var coverId,
                out var effectId,
                out var fluidLevel,
                out var submergedFluidId))
        {
            return DynValue.Nil;
        }

        var tbl = new Table(script);
        tbl["x"] = nx;
        tbl["y"] = ny;
        tbl["z"] = nz;
        tbl["solid"] = isSolid;
        tbl["block"] = blockId is not null ? DynValue.NewString(blockId) : DynValue.Nil;
        tbl["resource"] = resourceId is not null ? DynValue.NewString(resourceId) : DynValue.Nil;
        tbl["cover"] = coverId is not null ? DynValue.NewString(coverId) : DynValue.Nil;
        tbl["effect"] = effectId is not null ? DynValue.NewString(effectId) : DynValue.Nil;
        tbl["fluidLevel"] = (int)fluidLevel;
        tbl["submergedFluid"] = submergedFluidId is not null ? DynValue.NewString(submergedFluidId) : DynValue.Nil;
        return DynValue.NewTable(tbl);
    }

    public bool SetBlock(int x, int y, int z, string blockId, int fluidLevel = 0)
    {
        if (_streamer is null || string.IsNullOrWhiteSpace(blockId))
            return false;

        bool isFluid = _registry is not null
            && _registry.TryGetBlock(blockId, out var def)
            && def.IsFluid;

        bool ok = isFluid
            ? _streamer.TrySetFluidVoxelAt(x, y, z, blockId.Trim(), (byte)Math.Clamp(fluidLevel, 0, 7))
            : _streamer.TrySetSolidBlockAt(x, y, z, blockId.Trim());

        if (ok)
        {
            MutationsApplied++;
            _sim?.ScheduleCellAndNeighbors(x, y, z);
        }
        return ok;
    }

    public bool SetCover(int x, int y, int z, string? coverId)
    {
        if (_streamer is null)
            return false;

        bool ok = _streamer.TrySetVoxelCoverAt(x, y, z, coverId);
        if (ok)
        {
            MutationsApplied++;
            _sim?.ScheduleCellAndNeighbors(x, y, z);
        }
        return ok;
    }

    public bool SetEffect(int x, int y, int z, string? effectId)
    {
        if (_streamer is null)
            return false;

        bool ok = _streamer.TrySetVoxelEffectAt(x, y, z, effectId);
        if (ok)
        {
            MutationsApplied++;
            _sim?.ScheduleCellAndNeighbors(x, y, z);
        }
        return ok;
    }

    public bool Clear(int x, int y, int z)
    {
        if (_streamer is null)
            return false;

        bool ok = _streamer.TryClearVoxelAt(x, y, z);
        if (ok)
        {
            MutationsApplied++;
            _sim?.ScheduleCellAndNeighbors(x, y, z);
        }
        return ok;
    }

    public void ScheduleSelf(double delaySec = -1)
        => _sim?.Schedule(CellX, CellY, CellZ, delaySec);

    public void Schedule(int x, int y, int z, double delaySec = -1)
        => _sim?.Schedule(x, y, z, delaySec);

    /// <summary>
    /// Native fast-path helper callable from fluid Lua scripts (e.g. Water.lua / Lava.lua):
    /// performs one cellular fluid step (gravity, downhill slope seeking, horizontal spread,
    /// renewable promotion, drainage, and opposing-fluid reactions).
    /// </summary>
    public int StepFluid()
    {
        if (_streamer is null || _registry is null)
            return 0;

        int mutated = FluidSimulation.StepCell(
            CellX,
            CellY,
            CellZ,
            tickCounter: 0,
            enforceViscosityTick: false,
            _streamer,
            _registry,
            (sx, sy, sz) => _sim?.ScheduleCellAndNeighbors(sx, sy, sz),
            out _,
            out _);

        MutationsApplied += mutated;
        return mutated;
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

    [LuaBindingGroup("Content script context")]
    [LuaBindingType(typeof(ScriptEventContext))]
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

            // Also auto-discover optional voxel cellular update, entity persistence, and AI hooks if declared in the script
            if (!resolved.ContainsKey("on_update") && ns.IsFunction("on_update"))
                resolved["on_update"] = "on_update";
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
