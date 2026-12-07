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
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Core;

public readonly record struct TokenClaimInfo(long Id, string Owner, string Reason);

/// <summary>
/// Generic, named, reference-counted lease with individual claim handles and observable state.
/// A token tracks active claims without knowing what consumer behavior those claims control.
/// Releasing a specific claim handle is idempotent and can never drop another owner's claim.
/// </summary>
public sealed class LeaseToken
{
    private static readonly Logger _logger = new("Token");

    private sealed class Claim
    {
        internal long Id;
        internal string Owner = string.Empty;
        internal string Reason = string.Empty;
        internal bool Released;
    }

    private readonly object _sync = new();
    private readonly List<Claim> _claims = new();
    private readonly List<Action> _onAcquire = new();
    private readonly List<Action> _onRelease = new();
    private readonly List<Action<bool, int>> _onChanged = new();
    private long _nextClaimId;

    public string Name { get; }
    public string Description { get; set; }

    public bool IsActive
    {
        get { lock (_sync) return _claims.Count > 0; }
    }

    public int Count
    {
        get { lock (_sync) return _claims.Count; }
    }

    public LeaseToken(string name, string? description = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Token name cannot be empty.", nameof(name));
        Name = name.Trim();
        Description = description?.Trim() ?? string.Empty;
    }

    /// <summary>Acquires a new individual claim on this token. Dispose the returned handle to release only this claim.</summary>
    public IDisposable Acquire(string? owner = null, string? reason = null)
    {
        Claim claim;
        bool becameActive;
        int newCount;

        lock (_sync)
        {
            claim = new Claim
            {
                Id = ++_nextClaimId,
                Owner = owner?.Trim() ?? string.Empty,
                Reason = reason?.Trim() ?? string.Empty,
            };
            _claims.Add(claim);
            newCount = _claims.Count;
            becameActive = newCount == 1;
        }

        if (becameActive)
            InvokeActions(_onAcquire, "OnAcquire");
        InvokeChanged(isActive: true, newCount);

        return new ClaimReleaseHandle(this, claim);
    }

    /// <summary>Executes <paramref name="action"/> while holding a claim, guaranteeing release even if an exception is thrown.</summary>
    public void Use(Action action, string? owner = null, string? reason = null)
    {
        if (action is null) throw new ArgumentNullException(nameof(action));
        using var _ = Acquire(owner, reason);
        action();
    }

    /// <summary>Executes <paramref name="func"/> while holding a claim, guaranteeing release even if an exception is thrown.</summary>
    public T Use<T>(Func<T> func, string? owner = null, string? reason = null)
    {
        if (func is null) throw new ArgumentNullException(nameof(func));
        using var _ = Acquire(owner, reason);
        return func();
    }

    /// <summary>Releases all currently active claims on this token.</summary>
    public void ReleaseAll()
    {
        bool becameInactive;
        lock (_sync)
        {
            if (_claims.Count == 0)
                return;
            for (int i = 0; i < _claims.Count; i++)
                _claims[i].Released = true;
            _claims.Clear();
            becameInactive = true;
        }

        if (becameInactive)
            InvokeActions(_onRelease, "OnRelease");
        InvokeChanged(isActive: false, 0);
    }

    public IReadOnlyList<TokenClaimInfo> GetClaims()
    {
        lock (_sync)
        {
            var result = new TokenClaimInfo[_claims.Count];
            for (int i = 0; i < _claims.Count; i++)
                result[i] = new TokenClaimInfo(_claims[i].Id, _claims[i].Owner, _claims[i].Reason);
            return result;
        }
    }

    /// <summary>Subscribes to activation (0 → 1 transition). Dispose to unsubscribe.</summary>
    public IDisposable OnAcquire(Action handler) => AddListener(_onAcquire, handler);

    /// <summary>Subscribes to deactivation (1 → 0 transition). Dispose to unsubscribe.</summary>
    public IDisposable OnRelease(Action handler) => AddListener(_onRelease, handler);

    /// <summary>Subscribes to every claim count change with (isActive, count). Dispose to unsubscribe.</summary>
    public IDisposable OnChanged(Action<bool, int> handler)
    {
        if (handler is null) throw new ArgumentNullException(nameof(handler));
        lock (_sync) _onChanged.Add(handler);
        return new UnsubAction(() => { lock (_sync) _onChanged.Remove(handler); });
    }

    private void ReleaseClaim(Claim claim)
    {
        bool becameInactive;
        int newCount;

        lock (_sync)
        {
            if (claim.Released)
                return;
            claim.Released = true;
            if (!_claims.Remove(claim))
                return;
            newCount = _claims.Count;
            becameInactive = newCount == 0;
        }

        if (becameInactive)
            InvokeActions(_onRelease, "OnRelease");
        InvokeChanged(isActive: newCount > 0, newCount);
    }

    private IDisposable AddListener(List<Action> list, Action handler)
    {
        if (handler is null) throw new ArgumentNullException(nameof(handler));
        lock (_sync) list.Add(handler);
        return new UnsubAction(() => { lock (_sync) list.Remove(handler); });
    }

    private void InvokeActions(List<Action> list, string eventLabel)
    {
        Action[] snapshot;
        lock (_sync)
        {
            if (list.Count == 0) return;
            snapshot = list.ToArray();
        }

        for (int i = 0; i < snapshot.Length; i++)
        {
            try { snapshot[i](); }
            catch (Exception ex) { _logger.LogError($"Token '{Name}' {eventLabel} handler threw: {ex.Message}"); }
        }
    }

    private void InvokeChanged(bool isActive, int count)
    {
        Action<bool, int>[] snapshot;
        lock (_sync)
        {
            if (_onChanged.Count == 0) return;
            snapshot = _onChanged.ToArray();
        }

        for (int i = 0; i < snapshot.Length; i++)
        {
            try { snapshot[i](isActive, count); }
            catch (Exception ex) { _logger.LogError($"Token '{Name}' OnChanged handler threw: {ex.Message}"); }
        }
    }

    public override string ToString() => $"LeaseToken({Name}, count={Count})";

    private sealed class ClaimReleaseHandle : IDisposable
    {
        private LeaseToken? _token;
        private Claim? _claim;

        internal ClaimReleaseHandle(LeaseToken token, Claim claim)
        {
            _token = token;
            _claim = claim;
        }

        public void Dispose()
        {
            var token = _token;
            var claim = _claim;
            _token = null;
            _claim = null;
            if (token is not null && claim is not null)
                token.ReleaseClaim(claim);
        }
    }

    private sealed class UnsubAction : IDisposable
    {
        private Action? _release;
        internal UnsubAction(Action release) => _release = release;
        public void Dispose() { var r = _release; _release = null; r?.Invoke(); }
    }
}

/// <summary>
/// Reusable consumer gate that aggregates any number of bound <see cref="LeaseToken"/>s.
/// Active whenever at least one bound token has an active claim (e.g. Screen.Cursor, Input.Suppress, Simulation.Pause).
/// </summary>
public sealed class TokenGate : IDisposable
{
    private static readonly Logger _logger = new("TokenGate");

    private readonly object _sync = new();
    private readonly Dictionary<LeaseToken, IDisposable> _bound = new();
    private readonly List<Action<bool>> _onChanged = new();
    private bool _lastActive;

    public string Name { get; }

    public bool IsActive
    {
        get
        {
            lock (_sync)
            {
                foreach (var token in _bound.Keys)
                {
                    if (token.IsActive)
                        return true;
                }
                return false;
            }
        }
    }

    public int BoundTokenCount
    {
        get { lock (_sync) return _bound.Count; }
    }

    public TokenGate(string name)
    {
        Name = string.IsNullOrWhiteSpace(name) ? "Gate" : name.Trim();
    }

    public bool BindToken(LeaseToken token)
    {
        if (token is null) throw new ArgumentNullException(nameof(token));

        bool changed = false;
        bool nowActive = false;

        lock (_sync)
        {
            if (_bound.ContainsKey(token))
                return false;

            var sub = token.OnChanged((_, _) => RecalculateAndNotify());
            _bound.Add(token, sub);
            nowActive = ComputeActiveLocked();
            if (nowActive != _lastActive)
            {
                _lastActive = nowActive;
                changed = true;
            }
        }

        if (changed)
            NotifyChanged(nowActive);
        return true;
    }

    public bool UnbindToken(LeaseToken token)
    {
        if (token is null) return false;

        IDisposable? sub = null;
        bool changed = false;
        bool nowActive = false;

        lock (_sync)
        {
            if (!_bound.Remove(token, out sub))
                return false;

            nowActive = ComputeActiveLocked();
            if (nowActive != _lastActive)
            {
                _lastActive = nowActive;
                changed = true;
            }
        }

        sub?.Dispose();
        if (changed)
            NotifyChanged(nowActive);
        return true;
    }

    public IReadOnlyList<string> GetActiveTokenNames()
    {
        lock (_sync)
        {
            var active = new List<string>();
            foreach (var token in _bound.Keys)
            {
                if (token.IsActive)
                    active.Add(token.Name);
            }
            active.Sort(StringComparer.OrdinalIgnoreCase);
            return active;
        }
    }

    public IDisposable OnChanged(Action<bool> handler)
    {
        if (handler is null) throw new ArgumentNullException(nameof(handler));
        lock (_sync) _onChanged.Add(handler);
        return new UnsubAction(() => { lock (_sync) _onChanged.Remove(handler); });
    }

    public void Clear()
    {
        IDisposable[] subs;
        bool changed = false;

        lock (_sync)
        {
            subs = _bound.Values.ToArray();
            _bound.Clear();
            if (_lastActive)
            {
                _lastActive = false;
                changed = true;
            }
        }

        for (int i = 0; i < subs.Length; i++)
            subs[i].Dispose();

        if (changed)
            NotifyChanged(false);
    }

    public void Dispose() => Clear();

    /// <summary>
    /// Exposes this gate to Lua under <paramref name="prefix"/> (e.g. "Screen.Cursor" or "Input.Suppress"):
    /// BindToken(tokenOrName), UnbindToken(tokenOrName), IsActive(), GetActiveTokens(), OnChanged(fn).
    /// </summary>
    [LuaBindingGroup("Token gates")]
    [LuaBinding("Input.Suppress.BindToken", "tokenOrName:any", "boolean", "bind token.")]
    [LuaBinding("Input.Suppress.UnbindToken", "tokenOrName:any", "boolean", "unbind token.")]
    [LuaBinding("Input.Suppress.IsActive", "", "boolean", "is active.")]
    [LuaBinding("Input.Suppress.GetActiveTokens", "", "table", "get active tokens.")]
    [LuaBinding("Input.Suppress.OnChanged", "fn:function", "function", "on changed.")]
    [LuaBinding("Screen.Cursor.BindToken", "tokenOrName:any", "boolean", "bind token.")]
    [LuaBinding("Screen.Cursor.UnbindToken", "tokenOrName:any", "boolean", "unbind token.")]
    [LuaBinding("Screen.Cursor.IsActive", "", "boolean", "is active.")]
    [LuaBinding("Screen.Cursor.GetActiveTokens", "", "table", "get active tokens.")]
    [LuaBinding("Screen.Cursor.OnChanged", "fn:function", "function", "on changed.")]
    public void BindLua(LuaState lua, string prefix, TokenRegistry? registry = null)
    {
        if (lua is null) throw new ArgumentNullException(nameof(lua));
        var reg = registry ?? Tokens.Default;
        var script = lua.Global.Script;

        LeaseToken? ResolveToken(DynValue arg)
        {
            if (arg is null || arg.IsNil()) return null;
            if (arg.Type == DataType.UserData && arg.UserData.Object is LuaLeaseToken lt)
                return lt.Inner;
            if (arg.Type == DataType.String)
                return reg.GetOrCreate(arg.String);
            return null;
        }

        lua.RegisterFunction($"{prefix}.BindToken", new Func<DynValue, bool>(arg =>
        {
            var token = ResolveToken(arg);
            if (token is null)
            {
                _logger.LogError($"{prefix}.BindToken expects a LeaseToken or token name string.");
                return false;
            }
            return BindToken(token);
        }));

        lua.RegisterFunction($"{prefix}.UnbindToken", new Func<DynValue, bool>(arg =>
        {
            var token = ResolveToken(arg);
            return token is not null && UnbindToken(token);
        }));

        lua.RegisterFunction($"{prefix}.IsActive", new Func<bool>(() => IsActive));

        lua.RegisterFunction($"{prefix}.GetActiveTokens", new Func<Table>(() =>
        {
            var tbl = new Table(script);
            var names = GetActiveTokenNames();
            for (int i = 0; i < names.Count; i++)
                tbl[i + 1] = names[i];
            return tbl;
        }));

        lua.RegisterFunction($"{prefix}.OnChanged", new Func<DynValue, DynValue>(fn =>
        {
            if (fn is null || fn.Type != DataType.Function)
                throw new ScriptRuntimeException($"{prefix}.OnChanged expects a function(isActive).");
            var closure = fn.Function;
            var sub = OnChanged(active =>
            {
                try { closure.Call(active); }
                catch (Exception ex) { _logger.LogError($"{prefix}.OnChanged Lua error: {ex.Message}"); }
            });
            return DynValue.NewCallback((_, _) => { sub.Dispose(); return DynValue.Nil; });
        }));
    }

    private void RecalculateAndNotify()
    {
        bool changed = false;
        bool nowActive;
        lock (_sync)
        {
            nowActive = ComputeActiveLocked();
            if (nowActive != _lastActive)
            {
                _lastActive = nowActive;
                changed = true;
            }
        }

        if (changed)
            NotifyChanged(nowActive);
    }

    private bool ComputeActiveLocked()
    {
        foreach (var token in _bound.Keys)
        {
            if (token.IsActive)
                return true;
        }
        return false;
    }

    private void NotifyChanged(bool isActive)
    {
        Action<bool>[] snapshot;
        lock (_sync)
        {
            if (_onChanged.Count == 0) return;
            snapshot = _onChanged.ToArray();
        }

        for (int i = 0; i < snapshot.Length; i++)
        {
            try { snapshot[i](isActive); }
            catch (Exception ex) { _logger.LogError($"TokenGate '{Name}' OnChanged handler threw: {ex.Message}"); }
        }
    }

    private sealed class UnsubAction : IDisposable
    {
        private Action? _release;
        internal UnsubAction(Action release) => _release = release;
        public void Dispose() { var r = _release; _release = null; r?.Invoke(); }
    }
}

/// <summary>
/// Lua-facing handle for a <see cref="LeaseToken"/>.
/// </summary>
[MoonSharpUserData]
public sealed class LuaLeaseToken
{
    private readonly LeaseToken _token;
    private readonly Script _script;

    internal LeaseToken Inner => _token;

    internal LuaLeaseToken(LeaseToken token, Script script)
    {
        _token = token;
        _script = script;
    }

    public string name => _token.Name;
    public string description => _token.Description;

    public bool IsActive() => _token.IsActive;
    public int GetCount() => _token.Count;
    public void ReleaseAll() => _token.ReleaseAll();

    /// <summary>Acquires an individual claim and returns an idempotent release() closure.</summary>
    public DynValue Acquire(DynValue? opts = null)
    {
        string? owner = null;
        string? reason = null;
        if (opts is not null && !opts.IsNil())
        {
            if (opts.Type == DataType.String)
            {
                reason = opts.String;
            }
            else if (opts.Type == DataType.Table)
            {
                owner = opts.Table.Get("owner").CastToString();
                reason = opts.Table.Get("reason").CastToString();
            }
        }

        var handle = _token.Acquire(owner, reason);
        return DynValue.NewCallback((_, _) =>
        {
            handle.Dispose();
            return DynValue.Nil;
        });
    }

    /// <summary>Runs fn(...) while holding a claim, guaranteeing release even if fn throws a Lua error.</summary>
    public DynValue Use(ScriptExecutionContext ctx, CallbackArguments args)
    {
        if (args.Count < 1 || args[0].Type != DataType.Function)
            throw new ScriptRuntimeException("token:Use expects a callback function as its first argument.");

        var fn = args[0].Function;
        var callArgs = new object[Math.Max(0, args.Count - 1)];
        for (int i = 1; i < args.Count; i++)
            callArgs[i - 1] = args[i];

        using var _ = _token.Acquire(reason: "Use");
        return fn.Call(callArgs);
    }

    public Table GetClaims()
    {
        var tbl = new Table(_script);
        var claims = _token.GetClaims();
        for (int i = 0; i < claims.Count; i++)
        {
            tbl[i + 1] = new Table(_script)
            {
                ["id"] = claims[i].Id,
                ["owner"] = claims[i].Owner,
                ["reason"] = claims[i].Reason,
            };
        }
        return tbl;
    }

    public DynValue OnAcquire(DynValue fn)
    {
        if (fn is null || fn.Type != DataType.Function)
            throw new ScriptRuntimeException("token:OnAcquire expects a function.");
        var closure = fn.Function;
        var sub = _token.OnAcquire(() => closure.Call(this));
        return DynValue.NewCallback((_, _) => { sub.Dispose(); return DynValue.Nil; });
    }

    public DynValue OnRelease(DynValue fn)
    {
        if (fn is null || fn.Type != DataType.Function)
            throw new ScriptRuntimeException("token:OnRelease expects a function.");
        var closure = fn.Function;
        var sub = _token.OnRelease(() => closure.Call(this));
        return DynValue.NewCallback((_, _) => { sub.Dispose(); return DynValue.Nil; });
    }

    public DynValue OnChanged(DynValue fn)
    {
        if (fn is null || fn.Type != DataType.Function)
            throw new ScriptRuntimeException("token:OnChanged expects a function(isActive, count).");
        var closure = fn.Function;
        var sub = _token.OnChanged((active, count) => closure.Call(active, count, this));
        return DynValue.NewCallback((_, _) => { sub.Dispose(); return DynValue.Nil; });
    }

    public override string ToString() => _token.ToString();
}

/// <summary>
/// Thread-safe named registry of <see cref="LeaseToken"/> instances.
/// <see cref="GetOrCreate"/> is hot-reload safe: calling Tokens.Create("console") again returns
/// the existing live token so bound TokenGates never become disconnected.
/// </summary>
public sealed class TokenRegistry
{
    private readonly object _sync = new();
    private readonly Dictionary<string, LeaseToken> _tokens = new(StringComparer.OrdinalIgnoreCase);

    public int Count
    {
        get { lock (_sync) return _tokens.Count; }
    }

    public LeaseToken GetOrCreate(string name, string? description = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Token name cannot be empty.", nameof(name));

        string key = name.Trim();
        lock (_sync)
        {
            if (_tokens.TryGetValue(key, out var existing))
            {
                if (!string.IsNullOrWhiteSpace(description))
                    existing.Description = description.Trim();
                return existing;
            }

            var created = new LeaseToken(key, description);
            _tokens[key] = created;
            return created;
        }
    }

    public LeaseToken? Get(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        lock (_sync) return _tokens.TryGetValue(name.Trim(), out var t) ? t : null;
    }

    public bool Has(string name)
        => !string.IsNullOrWhiteSpace(name) && Get(name) is not null;

    public bool Remove(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        LeaseToken? removed;
        lock (_sync)
        {
            if (!_tokens.Remove(name.Trim(), out removed))
                return false;
        }
        removed?.ReleaseAll();
        return true;
    }

    public IReadOnlyList<LeaseToken> List()
    {
        lock (_sync)
            return _tokens.Values.OrderBy(static t => t.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public void ClearAll()
    {
        LeaseToken[] all;
        lock (_sync)
        {
            all = _tokens.Values.ToArray();
            _tokens.Clear();
        }
        for (int i = 0; i < all.Length; i++)
            all[i].ReleaseAll();
    }

    [LuaBindingGroup("Tokens")]
    [LuaBinding("Tokens.Create", "name:string;opts?:any|nil", "LuaLeaseToken", "create.")]
    [LuaBinding("Tokens.Get", "name:string", "LuaLeaseToken|nil", "get.")]
    [LuaBinding("Tokens.Has", "name:string", "boolean", "has.")]
    [LuaBinding("Tokens.List", "", "table", "list.")]
    [LuaBindingType(typeof(LuaLeaseToken))]
    public void BindLua(LuaState lua)
    {
        if (lua is null) throw new ArgumentNullException(nameof(lua));
        lua.RegisterType<LuaLeaseToken>();
        var script = lua.Global.Script;

        lua.RegisterFunction("Tokens.Create", new Func<string, DynValue?, LuaLeaseToken>((name, opts) =>
        {
            string? desc = null;
            if (opts is not null && !opts.IsNil())
            {
                if (opts.Type == DataType.String) desc = opts.String;
                else if (opts.Type == DataType.Table) desc = opts.Table.Get("description").CastToString();
            }
            return new LuaLeaseToken(GetOrCreate(name, desc), script);
        }));

        lua.RegisterFunction("Tokens.Get", new Func<string, DynValue>(name =>
        {
            var token = Get(name);
            return token is null ? DynValue.Nil : UserData.Create(new LuaLeaseToken(token, script));
        }));

        lua.RegisterFunction("Tokens.Has", new Func<string, bool>(Has));

        lua.RegisterFunction("Tokens.List", new Func<Table>(() =>
        {
            var tbl = new Table(script);
            var list = List();
            for (int i = 0; i < list.Count; i++)
            {
                var t = list[i];
                tbl[i + 1] = new Table(script)
                {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["active"] = t.IsActive,
                    ["count"] = t.Count,
                };
            }
            return tbl;
        }));
    }
}

/// <summary>
/// Engine-wide default facade over <see cref="TokenRegistry"/>.
/// </summary>
public static class Tokens
{
    public static TokenRegistry Default { get; } = new();

    public static LeaseToken Create(string name, string? description = null) => Default.GetOrCreate(name, description);
    public static LeaseToken? Get(string name) => Default.Get(name);
    public static bool Has(string name) => Default.Has(name);
    public static bool Remove(string name) => Default.Remove(name);
    public static IReadOnlyList<LeaseToken> List() => Default.List();
    public static void ClearAll() => Default.ClearAll();
    public static void BindLua(LuaState lua) => Default.BindLua(lua);
}
