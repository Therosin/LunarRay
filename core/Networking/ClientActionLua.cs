/**
 * Copyright (C) 2026 Theros <https://github.com/therosin>
 *
 * This file is part of LunarRay.
 *
 * LunarRay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 */

using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Core.Networking;

public sealed partial class MultiplayerClientSession
{
    [LuaBindingGroup("Net")]
    [LuaBinding("Net.GetLocalActorId", "", "string|nil", "Authenticated actor from the completed world join, or nil before join.")]
    [LuaBinding("Net.Interact", "entityId:string;callback:function", "void", "Request authoritative interaction; callback receives ok,error on main thread.")]
    [LuaBinding("Net.EditTerrain", "action:string;depth:integer;blockId:string|nil;callback:function", "void", "Request authoritative terrain place/break; callback receives ok,error.")]
    [LuaBinding("Net.EditTerrainOp", "opts:table;callback:function", "void", "Request an authoritative terrain editor operation; callback receives ok,error.")]
    private void BindActionLua()
    {
        Lua.RegisterFunction("Net.GetLocalActorId", new Func<string?>(() => LocalJoinInfo?.ActorId));
        Lua.RegisterFunction("Net.Interact", new Action<string, DynValue>((id, callback) =>
        {
            ValidateCallback(callback);
            _ = CompleteAction(InteractAsync(id), callback);
        }));
        Lua.RegisterFunction("Net.EditTerrain", new Action<string, int, string?, DynValue>((action, depth, block, callback) =>
        {
            ValidateCallback(callback);
            _ = CompleteAction(EditTerrainAsync(action, depth, block), callback);
        }));
        Lua.RegisterFunction("Net.EditTerrainOp", new Action<DynValue, DynValue>((opts, callback) =>
        {
            ValidateCallback(callback);
            if (opts is null || opts.Type != DataType.Table || opts.Table is null)
                throw new ScriptRuntimeException("Net.EditTerrainOp expects an options table.");

            var table = opts.Table;
            string? action = ReadString(table, "action", "actionId");
            if (string.IsNullOrWhiteSpace(action))
                throw new ScriptRuntimeException("Net.EditTerrainOp requires an action string.");
            int depth = ReadInt(table, "depth", 0);

            var request = new ServerWorldHost.TerrainEditRequest(
                Action: action,
                Depth: depth,
                BlockId: ReadString(table, "block", "blockId"),
                ResourceId: ReadString(table, "resource", "resourceId"),
                CoverId: ReadString(table, "cover", "coverId"),
                EffectId: ReadString(table, "effect", "effectId"),
                SingleFace: ReadBool(table, "singleFace", false),
                Delta: ReadFloat(table, "delta", 0f),
                DeltaX: ReadFloat(table, "deltaX", ReadFloat(table, "dx", 0f)),
                DeltaY: ReadFloat(table, "deltaY", ReadFloat(table, "dy", 0f)),
                DeltaZ: ReadFloat(table, "deltaZ", ReadFloat(table, "dz", 0f)),
                Corner: ReadString(table, "corner"));
            _ = CompleteAction(EditTerrainRequestAsync(request), callback);
        }));
    }

    private static string? ReadString(Table table, params string[] keys)
    {
        foreach (string key in keys)
        {
            var value = table.Get(key);
            if (value.Type == DataType.String && !string.IsNullOrWhiteSpace(value.String))
                return value.String;
        }
        return null;
    }

    private static int ReadInt(Table table, string key, int fallback)
    {
        var value = table.Get(key);
        return value.Type == DataType.Number && double.IsFinite(value.Number) ? (int)value.Number : fallback;
    }

    private static float ReadFloat(Table table, string key, float fallback)
    {
        var value = table.Get(key);
        return value.Type == DataType.Number && double.IsFinite(value.Number) ? (float)value.Number : fallback;
    }

    private static bool ReadBool(Table table, string key, bool fallback)
    {
        var value = table.Get(key);
        return value.Type == DataType.Boolean ? value.Boolean : fallback;
    }

    private static void ValidateCallback(DynValue callback)
    {
        if (callback.Type != DataType.Function) throw new ScriptRuntimeException("Action requires a callback function.");
    }

    private async Task CompleteAction(Task<ServerWorldHost.ActionResponse> task, DynValue callback)
    {
        ServerWorldHost.ActionResponse result;
        try { result = await task.ConfigureAwait(false); }
        catch (Exception ex) { result = new(false, ex.Message); }
        LuaMainThread.Post(() =>
        {
            if (_disposed) return;
            try { Lua.CallCallback(callback, result.Ok, result.Error); }
            catch (Exception ex) { new Logger("Network").LogError($"Lua action callback failed: {ex.Message}"); }
        });
    }
}
