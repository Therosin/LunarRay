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
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Core;

/// <summary>
/// Samples named boolean conditions on a caller-driven cadence and turns their edges into
/// callbacks: <c>name:Enter</c> on false→true, <c>name:Exit</c> on true→false, and the bare
/// <c>name</c> on later true samples. Host owns the clock; call <see cref="Advance"/>
/// from the main update loop.
/// <para>
/// This is an observation layer, not a state machine: conditions are sampled (a pulse shorter than
/// the interval is invisible), predicate failures freeze the last value, and handler failures are isolated.
/// Definitions keep insertion order, and a handler may add or remove conditions during dispatch.
/// </para>
/// </summary>
public sealed class ConditionObserver : IDisposable
{
    private sealed class Condition
    {
        internal string Name = string.Empty;
        internal Func<bool> Evaluate = null!;
        internal bool Current;
        internal bool Last;
        internal bool Dirty;
        internal bool Failed;
    }

    private sealed class Subscription
    {
        internal Action Handler = null!;
        internal bool Once;
    }

    private readonly List<Condition> _conditions = new();
    private readonly Dictionary<string, Condition> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Subscription>> _handlers = new(StringComparer.Ordinal);
    private readonly Action<string>? _log;
    private double _accumulatedMs;
    private double _intervalMs;
    private bool _disposed;

    public ConditionObserver(double intervalMs = 250, Action<string>? log = null)
    {
        IntervalMs = intervalMs;
        _log = log;
    }

    /// <summary>Sampling period in milliseconds. Advance accumulates time and evaluates at most once per call.</summary>
    public double IntervalMs
    {
        get => _intervalMs;
        set
        {
            if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "The observation interval must be a finite positive number of milliseconds.");
            }

            _intervalMs = value;
        }
    }

    /// <summary>Number of defined conditions.</summary>
    public int Count => _conditions.Count;

    public bool IsDisposed => _disposed;

    /// <summary>Defines or replaces a condition, keeping its handlers and resetting its history.</summary>
    public void Observe(string name, Func<bool> condition)
    {
        EnsureAlive();
        ValidateName(name);
        if (condition is null)
            throw new ArgumentNullException(nameof(condition));

        if (_byName.TryGetValue(name, out var existing))
        {
            existing.Evaluate = condition;
            existing.Current = false;
            existing.Last = false;
            existing.Dirty = false;
            existing.Failed = false;
            return;
        }

        var entry = new Condition { Name = name, Evaluate = condition };
        _conditions.Add(entry);
        _byName.Add(name, entry);
    }

    /// <summary>Removes the condition, leaving its subscriptions in place.</summary>
    public bool Remove(string name)
    {
        EnsureAlive();
        ValidateName(name);
        if (!_byName.Remove(name, out var condition))
            return false;

        _conditions.Remove(condition);
        return true;
    }

    /// <summary>Last sampled value; never evaluates.</summary>
    public bool Is(string name)
    {
        EnsureAlive();
        return _byName.TryGetValue(name, out var condition) && condition.Current;
    }

    /// <summary>True when the condition is defined, regardless of its value.</summary>
    public bool Has(string name)
    {
        EnsureAlive();
        return _byName.ContainsKey(name);
    }

    /// <summary>True when the last evaluation changed the value; reading does not clear it.</summary>
    public bool Changed(string name)
    {
        EnsureAlive();
        return _byName.TryGetValue(name, out var condition) && condition.Dirty;
    }

    /// <summary>Independent copy of every condition and its last value; evaluates nothing.</summary>
    public Dictionary<string, bool> Snapshot()
    {
        EnsureAlive();
        var result = new Dictionary<string, bool>(_conditions.Count, StringComparer.Ordinal);
        foreach (var condition in _conditions)
            result[condition.Name] = condition.Current;
        return result;
    }

    /// <summary>Forgets the condition's history without removing it or firing an exit.</summary>
    public bool Reset(string name)
    {
        EnsureAlive();
        ValidateName(name);
        if (!_byName.TryGetValue(name, out var condition))
            return false;

        condition.Current = false;
        condition.Last = false;
        condition.Dirty = false;
        condition.Failed = false;
        return true;
    }

    /// <summary>Removes every condition and subscription, leaving the observer reusable.</summary>
    public void Clear()
    {
        EnsureAlive();
        _conditions.Clear();
        _byName.Clear();
        _handlers.Clear();
    }

    /// <summary>Subscribes to <c>name</c>, <c>name:Enter</c> or <c>name:Exit</c>. Dispose to unsubscribe.</summary>
    public IDisposable On(string eventName, Action handler)
    {
        EnsureAlive();
        ValidateName(eventName);
        if (handler is null)
            throw new ArgumentNullException(nameof(handler));

        return Add(eventName, handler, once: false);
    }

    /// <summary>Subscribes for exactly one invocation, including when the handler throws.</summary>
    public IDisposable Once(string eventName, Action handler)
    {
        EnsureAlive();
        ValidateName(eventName);
        if (handler is null)
            throw new ArgumentNullException(nameof(handler));

        return Add(eventName, handler, once: true);
    }

    /// <summary>Number of subscriptions on one event name.</summary>
    public int HandlerCount(string eventName)
    {
        EnsureAlive();
        return _handlers.TryGetValue(eventName, out var list) ? list.Count : 0;
    }

    /// <summary>Accumulates elapsed time; evaluates once when the interval is due. Returns dispatched events.</summary>
    public int Advance(double elapsedMs)
    {
        EnsureAlive();
        if (double.IsNaN(elapsedMs) || double.IsInfinity(elapsedMs))
            throw new ArgumentOutOfRangeException(nameof(elapsedMs));

        if (elapsedMs < 0)
            elapsedMs = 0;

        _accumulatedMs += elapsedMs;
        if (_accumulatedMs < _intervalMs)
            return 0;

        // One evaluation per call: a long stall must not replay dozens of samples.
        _accumulatedMs = 0;
        return EvaluateAll();
    }

    /// <summary>Samples one condition immediately and dispatches its edges.</summary>
    public bool EvaluateNow(string name)
    {
        EnsureAlive();
        ValidateName(name);
        if (!_byName.TryGetValue(name, out var condition))
            return false;

        Sample(condition);
        Dispatch(condition);
        return condition.Current;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _conditions.Clear();
        _byName.Clear();
        _handlers.Clear();
    }

    private IDisposable Add(string eventName, Action handler, bool once)
    {
        var subscription = new Subscription { Handler = handler, Once = once };
        if (!_handlers.TryGetValue(eventName, out var list))
        {
            list = new List<Subscription>();
            _handlers.Add(eventName, list);
        }

        list.Add(subscription);
        return new Unsubscribe(() => RemoveSubscription(eventName, subscription));
    }

    private void RemoveSubscription(string eventName, Subscription subscription)
    {
        if (_disposed || !_handlers.TryGetValue(eventName, out var list))
            return;

        list.Remove(subscription);
        if (list.Count == 0)
            _handlers.Remove(eventName);
    }

    private int EvaluateAll()
    {
        // Snapshot so handlers may add or remove conditions without invalidating iteration.
        var snapshot = _conditions.ToArray();
        var dispatched = 0;
        foreach (var condition in snapshot)
        {
            if (!_byName.ContainsKey(condition.Name))
                continue;

            Sample(condition);
            dispatched += Dispatch(condition);
        }

        return dispatched;
    }

    private void Sample(Condition condition)
    {
        condition.Last = condition.Current;
        condition.Dirty = false;
        try
        {
            condition.Current = condition.Evaluate();
            condition.Failed = false;
            condition.Dirty = condition.Current != condition.Last;
        }
        catch (Exception exception)
        {
            if (!condition.Failed)
                _log?.Invoke($"condition '{condition.Name}' threw: {exception.GetType().Name}: {exception.Message}");

            condition.Failed = true; // keep last value; report only the first consecutive failure
        }
    }

    private int Dispatch(Condition condition)
    {
        if (condition.Dirty)
        {
            return condition.Current
                ? Trigger(condition.Name + ":Enter")
                : Trigger(condition.Name + ":Exit");
        }

        return condition.Current ? Trigger(condition.Name) : 0;
    }

    private int Trigger(string eventName)
    {
        if (!_handlers.TryGetValue(eventName, out var list) || list.Count == 0)
            return 0;

        var dispatched = 0;
        var snapshot = list.ToArray();
        foreach (var subscription in snapshot)
        {
            if (subscription.Once)
                RemoveSubscription(eventName, subscription);

            dispatched++;
            try
            {
                subscription.Handler();
            }
            catch (Exception exception)
            {
                _log?.Invoke($"'{eventName}' handler threw: {exception.GetType().Name}: {exception.Message}");
            }
        }

        return dispatched;
    }

    private void EnsureAlive()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(ConditionObserver));
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOf('\0') >= 0)
            throw new ArgumentException("Condition and event names must be nonempty and contain no NUL.", nameof(name));
    }

    private sealed class Unsubscribe : IDisposable
    {
        private Action? _release;

        internal Unsubscribe(Action release) => _release = release;

        public void Dispose()
        {
            var release = _release;
            _release = null;
            release?.Invoke();
        }
    }
}

/// <summary>
/// Lua-facing wrapper for an individual <see cref="ConditionObserver"/> created via <c>Conditions.Create(intervalMs)</c>.
/// </summary>
[MoonSharpUserData]
public sealed class LuaConditionObserver
{
    private readonly ConditionObserver _observer;
    private readonly Script _script;
    private readonly Action<LuaConditionObserver>? _onDisposed;

    internal ConditionObserver Inner => _observer;

    internal LuaConditionObserver(ConditionObserver observer, Script script, Action<LuaConditionObserver>? onDisposed = null)
    {
        _observer = observer;
        _script = script;
        _onDisposed = onDisposed;
    }

    public double IntervalMs
    {
        get => _observer.IntervalMs;
        set => _observer.IntervalMs = value;
    }

    public int Count => _observer.Count;

    public void Observe(string name, DynValue predicate)
    {
        if (predicate is null || predicate.Type != DataType.Function)
            throw new ScriptRuntimeException("Conditions.Observe expects a function predicate.");

        _observer.Observe(name, () => predicate.Function.Call().CastToBool());
    }

    public bool Remove(string name) => _observer.Remove(name);
    public bool Is(string name) => _observer.Is(name);
    public bool Has(string name) => _observer.Has(name);
    public bool Changed(string name) => _observer.Changed(name);
    public bool Reset(string name) => _observer.Reset(name);
    public void Clear() => _observer.Clear();
    public bool EvaluateNow(string name) => _observer.EvaluateNow(name);
    public int HandlerCount(string eventName) => _observer.HandlerCount(eventName);
    public int Advance(double elapsedMs) => _observer.Advance(elapsedMs);

    public Table Snapshot()
    {
        var tbl = new Table(_script);
        foreach (var kv in _observer.Snapshot())
            tbl[kv.Key] = kv.Value;
        return tbl;
    }

    public DynValue On(string eventName, DynValue handler)
    {
        if (handler is null || handler.Type != DataType.Function)
            throw new ScriptRuntimeException("Conditions.On expects a function handler.");

        var sub = _observer.On(eventName, () => handler.Function.Call());
        return DynValue.NewCallback((_, _) =>
        {
            sub.Dispose();
            return DynValue.Nil;
        });
    }

    public DynValue Once(string eventName, DynValue handler)
    {
        if (handler is null || handler.Type != DataType.Function)
            throw new ScriptRuntimeException("Conditions.Once expects a function handler.");

        var sub = _observer.Once(eventName, () => handler.Function.Call());
        return DynValue.NewCallback((_, _) =>
        {
            sub.Dispose();
            return DynValue.Nil;
        });
    }

    public void Dispose()
    {
        _observer.Dispose();
        _onDisposed?.Invoke(this);
    }
}

/// <summary>
/// Hosts the engine's primary <see cref="ConditionObserver"/> plus any child observers created from Lua
/// via <c>Conditions.Create(intervalMs)</c>, advancing all of them cleanly from the main loop.
/// </summary>
public sealed class ConditionObserverHost : IDisposable
{
    private static readonly Logger _logger = new("ConditionObserver");

    private readonly ConditionObserver _defaultObserver;
    private readonly List<LuaConditionObserver> _childObservers = new();
    private bool _disposed;

    public ConditionObserver Default => _defaultObserver;

    public ConditionObserverHost(double defaultIntervalMs = 250)
    {
        _defaultObserver = new ConditionObserver(defaultIntervalMs, msg => _logger.LogWarning(msg));
    }

    [LuaBindingGroup("Conditions")]
    [LuaBinding("Conditions.Observe", "name:string;predicate:function", "void", "observe.")]
    [LuaBinding("Conditions.Remove", "name:string", "boolean", "remove.")]
    [LuaBinding("Conditions.Is", "name:string", "boolean", "is.")]
    [LuaBinding("Conditions.Has", "arg1:string", "boolean", "has.")]
    [LuaBinding("Conditions.Changed", "arg1:string", "boolean", "changed.")]
    [LuaBinding("Conditions.Reset", "arg1:string", "boolean", "reset.")]
    [LuaBinding("Conditions.Clear", "", "void", "clear.")]
    [LuaBinding("Conditions.EvaluateNow", "name:string", "boolean", "evaluate now.")]
    [LuaBinding("Conditions.HandlerCount", "event:string", "integer", "handler count.")]
    [LuaBinding("Conditions.Snapshot", "", "table", "snapshot.")]
    [LuaBinding("Conditions.On", "event:string;fn:function", "function", "on.")]
    [LuaBinding("Conditions.Once", "event:string;fn:function", "function", "once.")]
    [LuaBinding("Conditions.GetInterval", "", "number", "get interval.")]
    [LuaBinding("Conditions.SetInterval", "ms:number", "void", "set interval.")]
    [LuaBinding("Conditions.Count", "", "integer", "count.")]
    [LuaBinding("Conditions.Create", "intervalMs?:number|nil", "LuaConditionObserver", "create.")]
    [LuaBindingType(typeof(LuaConditionObserver))]
    public void BindLua(LuaState lua)
    {
        if (lua is null) throw new ArgumentNullException(nameof(lua));

        lua.RegisterType<LuaConditionObserver>();
        var script = lua.Global.Script;
        var root = new LuaConditionObserver(_defaultObserver, script);

        lua.RegisterFunction("Conditions.Observe", new Action<string, DynValue>(root.Observe));
        lua.RegisterFunction("Conditions.Remove", new Func<string, bool>(root.Remove));
        lua.RegisterFunction("Conditions.Is", new Func<string, bool>(root.Is));
        lua.RegisterFunction("Conditions.Has", new Func<string, bool>(root.Has));
        lua.RegisterFunction("Conditions.Changed", new Func<string, bool>(root.Changed));
        lua.RegisterFunction("Conditions.Reset", new Func<string, bool>(root.Reset));
        lua.RegisterFunction("Conditions.Clear", new Action(root.Clear));
        lua.RegisterFunction("Conditions.EvaluateNow", new Func<string, bool>(root.EvaluateNow));
        lua.RegisterFunction("Conditions.HandlerCount", new Func<string, int>(root.HandlerCount));
        lua.RegisterFunction("Conditions.Snapshot", new Func<Table>(root.Snapshot));
        lua.RegisterFunction("Conditions.On", new Func<string, DynValue, DynValue>(root.On));
        lua.RegisterFunction("Conditions.Once", new Func<string, DynValue, DynValue>(root.Once));
        lua.RegisterFunction("Conditions.GetInterval", new Func<double>(() => _defaultObserver.IntervalMs));
        lua.RegisterFunction("Conditions.SetInterval", new Action<double>(ms => _defaultObserver.IntervalMs = ms));
        lua.RegisterFunction("Conditions.Count", new Func<int>(() => _defaultObserver.Count));

        // Create a dedicated observer with its own cadence (auto-advanced every frame by ConditionObserverHost.Advance)
        lua.RegisterFunction("Conditions.Create", new Func<double?, LuaConditionObserver>(intervalMs =>
        {
            var obs = new ConditionObserver(intervalMs ?? 250, msg => _logger.LogWarning(msg));
            LuaConditionObserver? handle = null;
            handle = new LuaConditionObserver(obs, script, h => _childObservers.Remove(h));
            _childObservers.Add(handle);
            return handle;
        }));
    }

    /// <summary>Advances the default observer and all live Lua-created child observers.</summary>
    public int Advance(double elapsedMs)
    {
        if (_disposed)
            return 0;

        int total = _defaultObserver.Advance(elapsedMs);
        if (_childObservers.Count > 0)
        {
            var snapshot = _childObservers.ToArray();
            for (int i = 0; i < snapshot.Length; i++)
            {
                if (!snapshot[i].Inner.IsDisposed)
                    total += snapshot[i].Inner.Advance(elapsedMs);
            }
        }
        return total;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _defaultObserver.Dispose();
        var children = _childObservers.ToArray();
        _childObservers.Clear();
        for (int i = 0; i < children.Length; i++)
            children[i].Inner.Dispose();
    }
}
