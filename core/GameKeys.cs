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

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Core;

public enum GameKeyState
{
    Normal = 0,
    Burned = 1,
    Consumed = 2,
}

public readonly record struct GameKeySnapshot(
    string Id,
    string Name,
    string Description,
    GameKeyState State,
    object? Value);

/// <summary>
/// Persistent named game state with an enforceable lifecycle:
///   - <see cref="GameKeyState.Normal"/>: readable, mutable, can transition to Burned or Consumed.
///   - <see cref="GameKeyState.Burned"/>: permanently immutable, value remains readable.
///   - <see cref="GameKeyState.Consumed"/>: permanently spent, stored value is scrubbed and unreadable.
/// Both terminal states preserve the key's identity and deterministic <see cref="Id"/>.
/// Values are restricted to JSON-serializable primitives/tables and deep-cloned on read/write so
/// burned keys cannot be mutated through shared table references.
/// </summary>
public sealed class GameKey
{
    private static readonly Logger _logger = new("GameKeys");

    private readonly object _sync = new();
    private readonly List<Action<object?, object?>> _onChanged = new();
    private readonly List<Action<object?>> _onBurned = new();
    private readonly List<Action> _onConsumed = new();

    private object? _value;
    private GameKeyState _state;
    private bool _reserved;

    public string Id { get; }
    public string Name { get; }
    public string Description { get; set; }

    public GameKeyState State
    {
        get { lock (_sync) return _state; }
    }

    public bool IsNormal => State == GameKeyState.Normal;
    public bool IsBurned => State == GameKeyState.Burned;
    public bool IsConsumed => State == GameKeyState.Consumed;

    public bool IsReserved
    {
        get { lock (_sync) return _reserved; }
    }

    public GameKey(string name, object? initialValue = null, string? description = null, string? explicitId = null, GameKeyState initialState = GameKeyState.Normal)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("GameKey name cannot be empty.", nameof(name));

        Name = name.Trim();
        Id = !string.IsNullOrWhiteSpace(explicitId) ? explicitId.Trim() : ComputeDeterministicId(Name);
        Description = description?.Trim() ?? string.Empty;
        _state = initialState;
        _value = initialState == GameKeyState.Consumed ? null : CloneSerializableValue(initialValue);
    }

    /// <summary>Computes a stable, load-order-independent 16-char FNV-1a hex ID for a normalized key name.</summary>
    public static string ComputeDeterministicId(string name)
    {
        string normalized = name.Trim().ToLowerInvariant();
        byte[] bytes = Encoding.UTF8.GetBytes(normalized);
        ulong hash = 14695981039346656037UL;
        for (int i = 0; i < bytes.Length; i++)
        {
            hash ^= bytes[i];
            hash *= 1099511628211UL;
        }
        return hash.ToString("x16");
    }

    public bool TryGetValue(out object? value)
    {
        lock (_sync)
        {
            if (_state == GameKeyState.Consumed)
            {
                value = null;
                return false;
            }

            value = CloneSerializableValue(_value);
            return true;
        }
    }

    public object? GetValue()
        => TryGetValue(out var v) ? v : null;

    public bool TrySetValue(object? newValue, out string? error)
    {
        object? sanitized;
        try
        {
            sanitized = CloneSerializableValue(newValue);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }

        object? previous;
        lock (_sync)
        {
            if (_reserved)
            {
                error = $"GameKey '{Name}' is currently reserved by an active Burn/Consume transaction.";
                return false;
            }
            if (_state == GameKeyState.Burned)
            {
                error = $"GameKey '{Name}' is burned and immutable.";
                return false;
            }
            if (_state == GameKeyState.Consumed)
            {
                error = $"GameKey '{Name}' is consumed and cannot be modified.";
                return false;
            }

            previous = _value;
            _value = sanitized;
        }

        error = null;
        InvokeChanged(CloneSerializableValue(sanitized), CloneSerializableValue(previous));
        return true;
    }

    /// <summary>
    /// Atomically burns this key (optionally running <paramref name="callback"/> with its value).
    /// While executing, the key is reserved against concurrent/recursive modification.
    /// If <paramref name="callback"/> throws, the reservation rolls back and the key remains Normal.
    /// </summary>
    public bool TryBurn<TResult>(Func<object?, TResult>? callback, out TResult? result, out string? error)
    {
        result = default;
        object? valueSnapshot;

        lock (_sync)
        {
            if (!TryReserveLocked("burn", out error))
                return false;
            valueSnapshot = CloneSerializableValue(_value);
        }

        bool committed = false;
        try
        {
            if (callback is not null)
                result = callback(valueSnapshot);

            lock (_sync)
            {
                _state = GameKeyState.Burned;
                _reserved = false;
            }
            committed = true;
        }
        finally
        {
            if (!committed)
            {
                lock (_sync) _reserved = false;
            }
        }

        error = null;
        InvokeBurned(CloneSerializableValue(valueSnapshot));
        return true;
    }

    /// <summary>
    /// Atomically consumes this key (optionally running <paramref name="callback"/> with its value).
    /// While executing, the key is reserved against concurrent/recursive consumption.
    /// On success, the key transitions to Consumed and scrubs its stored value from memory.
    /// If <paramref name="callback"/> throws, the reservation rolls back and the key remains Normal.
    /// </summary>
    public bool TryConsume<TResult>(Func<object?, TResult>? callback, out TResult? result, out object? consumedValue, out string? error)
    {
        result = default;
        consumedValue = null;
        object? valueSnapshot;

        lock (_sync)
        {
            if (!TryReserveLocked("consume", out error))
                return false;
            valueSnapshot = CloneSerializableValue(_value);
        }

        bool committed = false;
        try
        {
            if (callback is not null)
                result = callback(valueSnapshot);

            lock (_sync)
            {
                _state = GameKeyState.Consumed;
                _value = null; // Scrub stored value so consumed data cannot leak
                _reserved = false;
            }
            committed = true;
            consumedValue = valueSnapshot;
        }
        finally
        {
            if (!committed)
            {
                lock (_sync) _reserved = false;
            }
        }

        error = null;
        InvokeConsumed();
        return true;
    }

    public GameKeySnapshot ToSnapshot()
    {
        lock (_sync)
        {
            return new GameKeySnapshot(
                Id,
                Name,
                Description,
                _state,
                _state == GameKeyState.Consumed ? null : CloneSerializableValue(_value));
        }
    }

    public IDisposable OnChanged(Action<object?, object?> handler)
    {
        if (handler is null) throw new ArgumentNullException(nameof(handler));
        lock (_sync) _onChanged.Add(handler);
        return new UnsubAction(() => { lock (_sync) _onChanged.Remove(handler); });
    }

    public IDisposable OnBurned(Action<object?> handler)
    {
        if (handler is null) throw new ArgumentNullException(nameof(handler));
        lock (_sync) _onBurned.Add(handler);
        return new UnsubAction(() => { lock (_sync) _onBurned.Remove(handler); });
    }

    public IDisposable OnConsumed(Action handler)
    {
        if (handler is null) throw new ArgumentNullException(nameof(handler));
        lock (_sync) _onConsumed.Add(handler);
        return new UnsubAction(() => { lock (_sync) _onConsumed.Remove(handler); });
    }

    public override string ToString() => $"GameKey({Name}, id={Id}, state={State})";

    private bool TryReserveLocked(string op, out string? error)
    {
        if (_reserved)
        {
            error = $"GameKey '{Name}' is already reserved by an in-progress transaction and cannot {op} recursively.";
            return false;
        }
        if (_state == GameKeyState.Burned)
        {
            error = $"GameKey '{Name}' is already burned and cannot {op}.";
            return false;
        }
        if (_state == GameKeyState.Consumed)
        {
            error = $"GameKey '{Name}' is already consumed and cannot {op}.";
            return false;
        }

        _reserved = true;
        error = null;
        return true;
    }

    private void InvokeChanged(object? current, object? previous)
    {
        Action<object?, object?>[] snapshot;
        lock (_sync)
        {
            if (_onChanged.Count == 0) return;
            snapshot = _onChanged.ToArray();
        }
        for (int i = 0; i < snapshot.Length; i++)
        {
            try { snapshot[i](current, previous); }
            catch (Exception ex) { _logger.LogError($"GameKey '{Name}' OnChanged handler threw: {ex.Message}"); }
        }
    }

    private void InvokeBurned(object? value)
    {
        Action<object?>[] snapshot;
        lock (_sync)
        {
            if (_onBurned.Count == 0) return;
            snapshot = _onBurned.ToArray();
        }
        for (int i = 0; i < snapshot.Length; i++)
        {
            try { snapshot[i](value); }
            catch (Exception ex) { _logger.LogError($"GameKey '{Name}' OnBurned handler threw: {ex.Message}"); }
        }
    }

    private void InvokeConsumed()
    {
        Action[] snapshot;
        lock (_sync)
        {
            if (_onConsumed.Count == 0) return;
            snapshot = _onConsumed.ToArray();
        }
        for (int i = 0; i < snapshot.Length; i++)
        {
            try { snapshot[i](); }
            catch (Exception ex) { _logger.LogError($"GameKey '{Name}' OnConsumed handler threw: {ex.Message}"); }
        }
    }

    // ---- Serialization-safe deep clone & Lua conversion helpers ----

    internal static object? CloneSerializableValue(object? value, int depth = 0)
    {
        if (depth > 32)
            throw new ArgumentException("GameKey value exceeds maximum nesting depth (32).");

        if (value is null) return null;
        if (value is bool or string) return value;
        if (value is sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal)
        {
            double d = Convert.ToDouble(value);
            if (double.IsNaN(d) || double.IsInfinity(d))
                throw new ArgumentException("GameKey numeric values must be finite.");
            return d;
        }
        if (value is IReadOnlyDictionary<string, object?> map)
        {
            var copy = new Dictionary<string, object?>(map.Count, StringComparer.Ordinal);
            foreach (var kv in map)
                copy[kv.Key] = CloneSerializableValue(kv.Value, depth + 1);
            return copy;
        }
        if (value is IReadOnlyList<object?> list)
        {
            var copy = new List<object?>(list.Count);
            for (int i = 0; i < list.Count; i++)
                copy.Add(CloneSerializableValue(list[i], depth + 1));
            return copy;
        }

        throw new ArgumentException($"Unsupported GameKey value type '{value.GetType().Name}'. Only nil, boolean, finite number, string, and plain tables are allowed.");
    }

    internal static object? FromLuaDynValue(DynValue? dv, HashSet<Table>? visited = null, int depth = 0)
    {
        if (depth > 32)
            throw new ScriptRuntimeException("GameKey value exceeds maximum table nesting depth (32).");
        if (dv is null || dv.IsNil())
            return null;

        switch (dv.Type)
        {
            case DataType.Boolean:
                return dv.Boolean;
            case DataType.Number:
                if (double.IsNaN(dv.Number) || double.IsInfinity(dv.Number))
                    throw new ScriptRuntimeException("GameKey numeric values must be finite.");
                return dv.Number;
            case DataType.String:
                return dv.String;
            case DataType.Table:
                var tbl = dv.Table;
                visited ??= new HashSet<Table>();
                if (!visited.Add(tbl))
                    throw new ScriptRuntimeException("GameKey table values cannot contain circular references.");

                try
                {
                    // Detect pure 1..N array vs string-keyed map
                    int pairCount = 0;
                    bool isArray = true;
                    foreach (var pair in tbl.Pairs)
                    {
                        pairCount++;
                        if (pair.Key.Type != DataType.Number || pair.Key.Number != pairCount)
                            isArray = false;
                    }

                    if (isArray && pairCount > 0)
                    {
                        var list = new List<object?>(pairCount);
                        for (int i = 1; i <= pairCount; i++)
                            list.Add(FromLuaDynValue(tbl.Get(i), visited, depth + 1));
                        return list;
                    }

                    var dict = new Dictionary<string, object?>(pairCount, StringComparer.Ordinal);
                    foreach (var pair in tbl.Pairs)
                    {
                        string key = pair.Key.Type switch
                        {
                            DataType.String => pair.Key.String,
                            DataType.Number => pair.Key.Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            DataType.Boolean => pair.Key.Boolean ? "true" : "false",
                            _ => throw new ScriptRuntimeException($"Unsupported GameKey table key type '{pair.Key.Type}'."),
                        };
                        dict[key] = FromLuaDynValue(pair.Value, visited, depth + 1);
                    }
                    return dict;
                }
                finally
                {
                    visited.Remove(tbl);
                }
            default:
                throw new ScriptRuntimeException($"Unsupported GameKey value type '{dv.Type}'. Only nil, boolean, number, string, and plain tables are allowed.");
        }
    }

    internal static DynValue ToLuaDynValue(Script script, object? value)
    {
        if (value is null) return DynValue.Nil;
        if (value is bool b) return DynValue.NewBoolean(b);
        if (value is double d) return DynValue.NewNumber(d);
        if (value is string s) return DynValue.NewString(s);

        if (value is IReadOnlyList<object?> list)
        {
            var tbl = new Table(script);
            for (int i = 0; i < list.Count; i++)
                tbl[i + 1] = ToLuaDynValue(script, list[i]);
            return DynValue.NewTable(tbl);
        }

        if (value is IReadOnlyDictionary<string, object?> dict)
        {
            var tbl = new Table(script);
            foreach (var kv in dict)
                tbl[kv.Key] = ToLuaDynValue(script, kv.Value);
            return DynValue.NewTable(tbl);
        }

        return DynValue.FromObject(script, value);
    }

    private sealed class UnsubAction : IDisposable
    {
        private Action? _release;
        internal UnsubAction(Action release) => _release = release;
        public void Dispose() { var r = _release; _release = null; r?.Invoke(); }
    }
}

/// <summary>
/// Lua-facing handle for a <see cref="GameKey"/>.
/// </summary>
[MoonSharpUserData]
public sealed class LuaGameKey
{
    private readonly GameKey _key;
    private readonly Script _script;

    internal GameKey Inner => _key;

    internal LuaGameKey(GameKey key, Script script)
    {
        _key = key;
        _script = script;
    }

    public string GetId() => _key.Id;
    public string GetName() => _key.Name;
    public string GetDescription() => _key.Description;
    public string GetState() => _key.State.ToString().ToLowerInvariant();
    public bool IsNormal() => _key.IsNormal;
    public bool IsBurned() => _key.IsBurned;
    public bool IsConsumed() => _key.IsConsumed;
    public bool IsReserved() => _key.IsReserved;

    public DynValue GetValue()
        => _key.TryGetValue(out var val) ? GameKey.ToLuaDynValue(_script, val) : DynValue.Nil;

    public DynValue SetValue(DynValue newValue)
    {
        object? sanitized = GameKey.FromLuaDynValue(newValue);
        if (_key.TrySetValue(sanitized, out var err))
            return DynValue.True;
        return DynValue.NewTuple(DynValue.False, DynValue.NewString(err ?? "Cannot set GameKey value."));
    }

    /// <summary>
    /// Permanently freezes the key as Burned (value remains readable).
    /// Optional callback fn(value) runs with the key reserved; if fn throws, the key stays Normal and the error propagates.
    /// </summary>
    public DynValue Burn(DynValue? callback = null)
    {
        Closure? closure = null;
        if (callback is not null && !callback.IsNil())
        {
            if (callback.Type != DataType.Function)
                throw new ScriptRuntimeException("key:Burn expects an optional function(value) callback.");
            closure = callback.Function;
        }

        Func<object?, DynValue>? runner = closure is null
            ? null
            : val => closure.Call(GameKey.ToLuaDynValue(_script, val));

        if (_key.TryBurn(runner, out var result, out var err))
            return DynValue.NewTuple(DynValue.True, result ?? DynValue.Nil);

        return DynValue.NewTuple(DynValue.False, DynValue.NewString(err ?? "Cannot burn GameKey."));
    }

    /// <summary>
    /// Permanently spends the key as Consumed and scrubs its value.
    /// Optional callback fn(value) runs with the key reserved; if fn throws, the key stays Normal and the error propagates.
    /// When called without a callback, returns (true, consumedValue).
    /// </summary>
    public DynValue Consume(DynValue? callback = null)
    {
        Closure? closure = null;
        if (callback is not null && !callback.IsNil())
        {
            if (callback.Type != DataType.Function)
                throw new ScriptRuntimeException("key:Consume expects an optional function(value) callback.");
            closure = callback.Function;
        }

        Func<object?, DynValue>? runner = closure is null
            ? null
            : val => closure.Call(GameKey.ToLuaDynValue(_script, val));

        if (_key.TryConsume(runner, out var result, out var consumedVal, out var err))
        {
            var payload = closure is not null
                ? (result ?? DynValue.Nil)
                : GameKey.ToLuaDynValue(_script, consumedVal);
            return DynValue.NewTuple(DynValue.True, payload);
        }

        return DynValue.NewTuple(DynValue.False, DynValue.NewString(err ?? "Cannot consume GameKey."));
    }

    public DynValue OnChanged(DynValue fn)
    {
        if (fn is null || fn.Type != DataType.Function)
            throw new ScriptRuntimeException("key:OnChanged expects a function(newValue, oldValue, key).");
        var closure = fn.Function;
        var sub = _key.OnChanged((cur, prev) => closure.Call(
            GameKey.ToLuaDynValue(_script, cur),
            GameKey.ToLuaDynValue(_script, prev),
            this));
        return DynValue.NewCallback((_, _) => { sub.Dispose(); return DynValue.Nil; });
    }

    public DynValue OnBurned(DynValue fn)
    {
        if (fn is null || fn.Type != DataType.Function)
            throw new ScriptRuntimeException("key:OnBurned expects a function(value, key).");
        var closure = fn.Function;
        var sub = _key.OnBurned(val => closure.Call(GameKey.ToLuaDynValue(_script, val), this));
        return DynValue.NewCallback((_, _) => { sub.Dispose(); return DynValue.Nil; });
    }

    public DynValue OnConsumed(DynValue fn)
    {
        if (fn is null || fn.Type != DataType.Function)
            throw new ScriptRuntimeException("key:OnConsumed expects a function(key).");
        var closure = fn.Function;
        var sub = _key.OnConsumed(() => closure.Call(this));
        return DynValue.NewCallback((_, _) => { sub.Dispose(); return DynValue.Nil; });
    }

    public override string ToString() => _key.ToString();
}

/// <summary>
/// Thread-safe registry of persistent <see cref="GameKey"/> entries.
/// <see cref="GetOrCreate"/> is idempotent: existing keys (including Burned/Consumed ones) are never overwritten or revived.
/// </summary>
public sealed class GameKeyRegistry
{
    private readonly object _sync = new();
    private readonly Dictionary<string, GameKey> _byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, GameKey> _byId = new(StringComparer.OrdinalIgnoreCase);

    public int Count
    {
        get { lock (_sync) return _byName.Count; }
    }

    /// <summary>
    /// Creates a new key if absent, or returns the existing key untouched (preserving its value and Burned/Consumed state).
    /// </summary>
    public GameKey GetOrCreate(string name, object? initialValue = null, string? description = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("GameKey name cannot be empty.", nameof(name));

        string key = name.Trim();
        lock (_sync)
        {
            if (_byName.TryGetValue(key, out var existing))
            {
                if (string.IsNullOrWhiteSpace(existing.Description) && !string.IsNullOrWhiteSpace(description))
                    existing.Description = description.Trim();
                return existing;
            }

            var created = new GameKey(key, initialValue, description);
            _byName[key] = created;
            _byId[created.Id] = created;
            return created;
        }
    }

    /// <summary>Restores a previously persisted snapshot record (for future save/load & packaged world state).</summary>
    public GameKey RestoreSnapshot(GameKeySnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot.Name))
            throw new ArgumentException("Snapshot name cannot be empty.", nameof(snapshot));

        string key = snapshot.Name.Trim();
        lock (_sync)
        {
            var restored = new GameKey(key, snapshot.Value, snapshot.Description, snapshot.Id, snapshot.State);
            _byName[key] = restored;
            _byId[restored.Id] = restored;
            return restored;
        }
    }

    public GameKey? Get(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        lock (_sync) return _byName.TryGetValue(name.Trim(), out var k) ? k : null;
    }

    public GameKey? GetById(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        lock (_sync) return _byId.TryGetValue(id.Trim(), out var k) ? k : null;
    }

    public bool Has(string name)
        => !string.IsNullOrWhiteSpace(name) && Get(name) is not null;

    public IReadOnlyList<GameKey> List()
    {
        lock (_sync)
            return _byName.Values.OrderBy(static k => k.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public IReadOnlyList<GameKeySnapshot> ExportSnapshots()
    {
        lock (_sync)
            return _byName.Values
                .OrderBy(static k => k.Name, StringComparer.OrdinalIgnoreCase)
                .Select(static k => k.ToSnapshot())
                .ToArray();
    }

    public void ClearAll()
    {
        lock (_sync)
        {
            _byName.Clear();
            _byId.Clear();
        }
    }

    [LuaBindingGroup("Game keys")]
    [LuaBinding("GameKeys.Create", "name:string;initialValue?:any|nil;opts?:any|nil", "LuaGameKey", "create.")]
    [LuaBinding("GameKeys.Get", "name:string", "LuaGameKey|nil", "get.")]
    [LuaBinding("GameKeys.GetById", "id:string", "LuaGameKey|nil", "get by id.")]
    [LuaBinding("GameKeys.Has", "name:string", "boolean", "has.")]
    [LuaBinding("GameKeys.List", "", "table", "list.")]
    [LuaBindingType(typeof(LuaGameKey))]
    public void BindLua(LuaState lua)
    {
        if (lua is null) throw new ArgumentNullException(nameof(lua));
        lua.RegisterType<LuaGameKey>();
        var script = lua.Global.Script;

        lua.RegisterFunction("GameKeys.Create", new Func<string, DynValue?, DynValue?, LuaGameKey>((name, initialValue, opts) =>
        {
            string? desc = null;
            if (opts is not null && !opts.IsNil())
            {
                if (opts.Type == DataType.String) desc = opts.String;
                else if (opts.Type == DataType.Table) desc = opts.Table.Get("description").CastToString();
            }
            object? sanitized = GameKey.FromLuaDynValue(initialValue);
            return new LuaGameKey(GetOrCreate(name, sanitized, desc), script);
        }));

        lua.RegisterFunction("GameKeys.Get", new Func<string, DynValue>(name =>
        {
            var key = Get(name);
            return key is null ? DynValue.Nil : UserData.Create(new LuaGameKey(key, script));
        }));

        lua.RegisterFunction("GameKeys.GetById", new Func<string, DynValue>(id =>
        {
            var key = GetById(id);
            return key is null ? DynValue.Nil : UserData.Create(new LuaGameKey(key, script));
        }));

        lua.RegisterFunction("GameKeys.Has", new Func<string, bool>(Has));

        lua.RegisterFunction("GameKeys.List", new Func<Table>(() =>
        {
            var tbl = new Table(script);
            var list = List();
            for (int i = 0; i < list.Count; i++)
            {
                var snap = list[i].ToSnapshot();
                var entry = new Table(script)
                {
                    ["id"] = snap.Id,
                    ["name"] = snap.Name,
                    ["description"] = snap.Description,
                    ["state"] = snap.State.ToString().ToLowerInvariant(),
                };
                if (snap.State != GameKeyState.Consumed)
                    entry["value"] = GameKey.ToLuaDynValue(script, snap.Value);
                tbl[i + 1] = entry;
            }
            return tbl;
        }));
    }
}

/// <summary>
/// Engine-wide default facade over <see cref="GameKeyRegistry"/>.
/// </summary>
public static class GameKeys
{
    public static GameKeyRegistry Default { get; } = new();

    public static GameKey Create(string name, object? initialValue = null, string? description = null)
        => Default.GetOrCreate(name, initialValue, description);
    public static GameKey? Get(string name) => Default.Get(name);
    public static GameKey? GetById(string id) => Default.GetById(id);
    public static bool Has(string name) => Default.Has(name);
    public static IReadOnlyList<GameKey> List() => Default.List();
    public static IReadOnlyList<GameKeySnapshot> ExportSnapshots() => Default.ExportSnapshots();
    public static void ClearAll() => Default.ClearAll();
    public static void BindLua(LuaState lua) => Default.BindLua(lua);
}
