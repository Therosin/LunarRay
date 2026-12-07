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
    [LuaBinding("Net.Interact", "entityId:string;callback:function", "void", "Request authoritative interaction; callback receives ok,error on main thread.")]
    [LuaBinding("Net.EditTerrain", "action:string;depth:integer;blockId:string|nil;callback:function", "void", "Request authoritative terrain place/break; callback receives ok,error.")]
    private void BindActionLua()
    {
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
