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

public sealed partial class ServerWorldHost
{
    private readonly Dictionary<string, (DynValue Handler, string Owner)> _commands = new(StringComparer.OrdinalIgnoreCase);

    [LuaBindingGroup("Server")]
    [LuaBinding("Server.RegisterCommand", "name:string;handler:function;owner?:string", "void", "Register or replace a trusted server console command; callback receives command,raw,args.")]
    private void BindServerCommands()
    {
        Lua.RegisterFunction("Server.RegisterCommand", new Action<string, DynValue, string?>((name, handler, owner) =>
        {
            if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsWhiteSpace) || handler.Type != DataType.Function)
                throw new ScriptRuntimeException("Command requires one name and a function.");
            _commands[name] = (handler, owner ?? "");
        }));
    }

    public bool TryExecuteLuaCommand(string raw, out string? error)
    {
        error = null;
        if (_disposed) return false;
        string[] parts = raw.Trim().TrimStart('/', '!').Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !_commands.TryGetValue(parts[0], out var command)) return false;
        var context = ServerEvent("command", parts[0]);
        context.Set("raw", DynValue.NewString(raw));
        var args = new Table(Lua.Global.Script);
        foreach (string part in parts.Skip(1)) args.Append(DynValue.NewString(part));
        context.Set("args", DynValue.NewTable(args));
        try { Lua.Global.Script.Call(command.Handler, DynValue.NewTable(context)); }
        catch (Exception ex) { error = ex.Message; _logger.LogError($"Server command '{parts[0]}' failed: {error}"); }
        return true;
    }
}
