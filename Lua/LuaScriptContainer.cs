// LuaScript.cs — minimal wrapper for a Lua chunk with its own _ENV table.
// Simplified: single shared Script (VM) + per‑script environment table.
// MIT licence – 2025 Theros

using System;
using System.IO;
using MoonSharp.Interpreter;

namespace LunarRay.Lua;

/// <summary>
/// Lightweight wrapper around a Lua chunk. Each instance owns an environment table
/// (its _ENV) but runs inside the shared <see cref="Script"/> supplied by the host.
/// </summary>
public sealed class LuaScriptContainer
{
    public string Name { get; }
    public Script Vm { get; }
    public Table Env { get; }

    public LuaScriptContainer(string name, Script vm, Table env)
    {
        Name = name;
        Vm = vm;
        Env = env;
    }

    // -----------------------------------------------------------------  VALUE (nested)

    public DynValue GetValue(string dotted)
    {
        if (string.IsNullOrWhiteSpace(dotted)) return DynValue.Nil;
        var parts = dotted.Split('.');
        var tbl = Env;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            var dv = tbl.Get(parts[i]);
            if (dv.Type != DataType.Table || dv.Table == null) return DynValue.Nil;
            tbl = dv.Table;
        }
        return tbl.Get(parts[^1]);
    }

    public T? GetValue<T>(string dotted)
    {
        var dv = GetValue(dotted);
        return dv.IsNil() ? default : dv.ToObject<T>();
    }

    public bool TryGetValue(string dotted, out DynValue dv)
    {
        dv = GetValue(dotted);
        return !dv.IsNil();
    }

    public bool TryGetValue<T>(string dotted, out T value)
    {
        value = default!;
        if (!TryGetValue(dotted, out var dv) || dv.IsNil()) return false;
        try { value = dv.ToObject<T>(); return true; } catch { return false; }
    }

    public void SetValue(string dotted, object? value)
    {
        var parts = dotted.Split('.');
        var tbl = Env;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            var nxt = tbl.Get(parts[i]).Table;
            if (nxt == null)
            {
                nxt = new Table(Vm);
                tbl.Set(parts[i], DynValue.NewTable(nxt));
            }
            tbl = nxt;
        }
        var dyn = value is DynValue d ? d : DynValue.FromObject(Vm, value);
        tbl.Set(parts[^1], dyn);
    }

    // -----------------------------------------------------------------  FUNCTION HELPERS

    public bool IsFunction(string dotted) => GetValue(dotted).Type == DataType.Function;

    public DynValue CallFunction(string dotted, params object[] args)
    {
        var fn = GetValue(dotted);
        if (fn.Type != DataType.Function) throw new Exception($"function '{dotted}' not found in script '{Name}'");
        return Vm.Call(fn, args);
    }

    public T CallFunction<T>(string dotted, params object[] args) => CallFunction(dotted, args).ToObject<T>();

    // -----------------------------------------------------------------  CONTEXT SHIMS (flat)

    public bool Has(string key) => !Env.Get(key).IsNil();
    public DynValue Get(string key) => Env.Get(key);
    public T? Get<T>(string key) => Get(key).IsNil() ? default : Get(key).ToObject<T>();
    public void Set(string key, object? value) => Env.Set(key, value == null ? DynValue.Nil : DynValue.FromObject(Vm, value));

    public void SetValue(string dotted, DynValue value) => SetValue(dotted, (object?)value);

    public T GetValueOrDefault<T>(string dotted, T defaultValue = default!)
        => TryGetValue<T>(dotted, out var v) ? v : defaultValue;

    // -----------------------------------------------------------------  CALL (method style)
    // Not adding IsMethod; simple env functions are enough.

    public override string ToString() => $"LuaScriptContainer({Name})";

    // -----------------------------------------------------------------  LOADERS (unchanged)

    public static LuaScriptContainer FromFile(string path, Script vm, Table sharedCtx, params string[] whitelist)
    {
        if (!File.Exists(path)) throw new FileNotFoundException(path);
        var env = CreateEnv(vm, sharedCtx, whitelist);
        vm.DoFile(path, env);
        var name = env.Get("name").CastToString() ?? Path.GetFileNameWithoutExtension(path);
        return new LuaScriptContainer(name, vm, env);
    }

    public static LuaScriptContainer FromString(string code, Script vm, Table sharedCtx, string moduleName = "Inline", params string[] whitelist)
    {
        var env = CreateEnv(vm, sharedCtx, whitelist);
        vm.DoString(code, env, moduleName);
        var nm = env.Get("name").CastToString() ?? moduleName;
        return new LuaScriptContainer(nm, vm, env);
    }

    private static Table CreateEnv(Script vm, Table shared, string[] whitelist)
    {
        var env = new Table(vm) { ["context"] = shared };
        foreach (var k in whitelist) env[k] = vm.Globals.Get(k);
        env.MetaTable = new Table(vm) { ["__index"] = vm.Globals };
        return env;
    }
}
