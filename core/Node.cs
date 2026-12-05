/**
 * Copyright (C) 2025 Theros <https://github.com/therosin>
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
using MoonSharp.Interpreter;
using LunarRay.Lua;
using LunarRay;

namespace LunarRay.Core;

[MoonSharpUserData]
public class Node
{
    public string? Name { get; set; }
    public Node? Parent { get; private set; }
    public List<Node> Children { get; } = new();

    public bool Active { get; private set; } = true;
    public bool Visible { get; private set; } = true;

    // Events can just be Action delegates or a small signal class
    public event Action<Node>? OnEnterTree;
    public event Action<Node>? OnExitTree;
    public event Action<float>? OnUpdate;
    public event Action<float>? OnDraw;

    // Additional lifecycle events (Unity/Godot‑like)
    public event Action<Node>? OnReady;      // first time the node enters the tree
    public event Action? OnEnable;           // Active switched on
    public event Action? OnDisable;          // Active switched off
    public event Action? OnDestroy;          // when destroyed (QueueFree resolved)
    public event Action<float>? OnFixedUpdate;
    public event Action<float>? OnLateUpdate;

    // --- Lua scripting support ---
    private string? _luaNamespaceName;
    private bool _hasReady;
    private bool _hasUpdate;
    private bool _hasFixedUpdate;
    private bool _hasLateUpdate;
    private bool _hasDraw;
    private bool _hasEnable;
    private bool _hasDisable;
    private bool _hasExitTree;
    private bool _hasShutdown;

    // --- Internal state ---
    private bool _inTree;
    private bool _isReady;
    private bool _queuedForFree;

    public virtual void AddChild(Node child)
    {
        if (child is null) throw new ArgumentNullException(nameof(child));
        if (ReferenceEquals(child, this)) throw new InvalidOperationException("A node cannot be added as its own child.");

        // Prevent cycles by rejecting ancestors as children.
        for (Node? p = this; p is not null; p = p.Parent)
        {
            if (ReferenceEquals(p, child))
                throw new InvalidOperationException("Cannot add an ancestor as a child.");
        }

        if (ReferenceEquals(child.Parent, this) && Children.Contains(child))
            return;

        if (child.Parent is not null)
            child.Parent.RemoveChild(child);

        if (Children.Contains(child))
            return;

        child.Parent = this;
        Children.Add(child);
        OnChildEnterTree(child);
        child._inTree = true;
        child.InvokeReadyOnce();
    }

    public virtual void Update(float dt)
    {
        if (!Active) return;
        OnUpdateInternal(dt);
        // update children and process deferred frees
        for (int i = 0; i < Children.Count; i++)
        {
            var c = Children[i];
            c.Update(dt);
            if (c._queuedForFree)
            {
                RemoveChild(c);
                c.InvokeShutdown();
                c.OnDestroy?.Invoke();
                i--;
            }
        }
    }

    // Physics‑like update
    public virtual void FixedUpdate(float dt)
    {
        if (!Active) return;
        OnFixedUpdateInternal(dt);
        foreach (var c in Children) c.FixedUpdate(dt);
    }

    // Late update
    public virtual void LateUpdate(float dt)
    {
        if (!Active) return;
        OnLateUpdateInternal(dt);
        foreach (var c in Children) c.LateUpdate(dt);
    }

    public virtual void Draw(float dt)
    {
        if (!Visible) return;
        OnDrawInternal(dt);
        foreach (var c in Children) c.Draw(dt);
    }

    /// <summary>
    /// Attach a Lua script to this node. The script may define functions:
    ///   ready(this), update(this, dt), fixed_update(this, dt), late_update(this, dt), draw(this, dt),
    ///   on_enable(this), on_disable(this), exit_tree(this)
    /// </summary>
    public virtual void AttachLuaScript<T>(LuaState state, string scriptPathOrCode, bool isFile = true, string? namespaceName = null)
    {
        if (state == null) throw new ArgumentNullException(nameof(state));
        _luaNamespaceName = namespaceName ?? $"node_{Name ?? GetHashCode().ToString()}";

        // Prepare namespace and inject this node as 'this'
        var ns = state.GetNamespace(_luaNamespaceName);
        ns.SetValue("this", this);

        if (isFile) state.LoadFile(scriptPathOrCode, _luaNamespaceName);
        else ns.DoString(scriptPathOrCode);

        state.RegisterType<T>();

        // Cache which lifecycle functions exist
        _hasReady = state.IsFunction("ready", _luaNamespaceName);
        _hasUpdate = state.IsFunction("update", _luaNamespaceName);
        _hasFixedUpdate = state.IsFunction("fixed_update", _luaNamespaceName);
        _hasLateUpdate = state.IsFunction("late_update", _luaNamespaceName);
        _hasDraw = state.IsFunction("draw", _luaNamespaceName);
        _hasEnable = state.IsFunction("on_enable", _luaNamespaceName);
        _hasDisable = state.IsFunction("on_disable", _luaNamespaceName);
        _hasExitTree = state.IsFunction("exit_tree", _luaNamespaceName);
        _hasShutdown = state.IsFunction("shutdown", _luaNamespaceName);

        // Optionally invoke ready immediately if we are already in tree
        if (_inTree) InvokeReadyOnce();
    }

    // ---------- Helpers (Unity/Godot‑style) ----------

    public virtual void SetActive(bool active)
    {
        if (Active == active) return;
        Active = active;
        if (active) OnEnableInternal();
        else OnDisableInternal();
    }

    public virtual void Show() => Visible = true;
    public virtual void Hide() => Visible = false;

    public virtual bool RemoveChild(Node child)
    {
        var idx = Children.IndexOf(child);
        if (idx < 0) return false;
        Children.RemoveAt(idx);
        OnChildExitTree(child);
        child._inTree = false;
        // Lua exit_tree
        if (child._hasExitTree && child._luaNamespaceName is string ns && Program.lua is LuaState state)
        {
            try { state.CallFunction("exit_tree", ns, child); } catch { }
        }
        child.Parent = null;
        return true;
    }

    public virtual void RemoveFromParent()
    {
        Parent?.RemoveChild(this);
    }

    public virtual void ClearChildren()
    {
        // Copy to avoid modification during iteration
        var copy = Children.ToArray();
        foreach (var c in copy) RemoveChild(c);
    }

    public virtual Node? FindChild(string name, bool recursive = true)
    {
        foreach (var c in Children)
        {
            if (string.Equals(c.Name, name, StringComparison.Ordinal)) return c;
            if (recursive)
            {
                var r = c.FindChild(name, true);
                if (r != null) return r;
            }
        }
        return null;
    }

    public virtual Node? GetNode(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        Node? cur = this;
        foreach (var p in parts)
        {
            cur = cur?.FindChild(p, recursive: false);
            if (cur == null) return null;
        }
        return cur;
    }

    public virtual void QueueFree() => _queuedForFree = true;

    // Immediate destruction. Removes from parent (if any), triggers exit_tree, shutdown (Lua) and OnDestroy.
    public virtual void Destroy()
    {
        _queuedForFree = false;
        if (Parent != null)
        {
            Parent.RemoveChild(this); // triggers exit_tree
        }
        InvokeShutdown();
        OnDestroyInternal();
    }

    // ---------- Internals ----------

    protected virtual void InvokeReadyOnce()
    {
        if (_isReady) return;
        _isReady = true;
        OnReadyInternal();
    }

    protected virtual void InvokeShutdown()
    {
        OnShutdownInternal();
    }

    // ---------- Overridable hooks (to extend events) ----------

    protected virtual void OnChildEnterTree(Node child)
        => OnEnterTree?.Invoke(child);

    protected virtual void OnChildExitTree(Node child)
        => OnExitTree?.Invoke(child);

    protected virtual void OnReadyInternal()
    {
        OnReady?.Invoke(this);
        if (_hasReady && _luaNamespaceName is string ns && Program.lua is LuaState state)
        {
            try { state.CallFunction("ready", ns, this); } catch { }
        }
    }

    protected virtual void OnEnableInternal()
    {
        OnEnable?.Invoke();
        if (_hasEnable && _luaNamespaceName is string ns && Program.lua is LuaState state)
        {
            try { state.CallFunction("on_enable", ns, this); } catch { }
        }
    }

    protected virtual void OnDisableInternal()
    {
        OnDisable?.Invoke();
        if (_hasDisable && _luaNamespaceName is string ns && Program.lua is LuaState state)
        {
            try { state.CallFunction("on_disable", ns, this); } catch { }
        }
    }

    protected virtual void OnUpdateInternal(float dt)
    {
        OnUpdate?.Invoke(dt);
        if (_hasUpdate && _luaNamespaceName is string ns && Program.lua is LuaState state)
        {
            try { state.CallFunction("update", ns, this, dt); } catch { }
        }
    }

    protected virtual void OnFixedUpdateInternal(float dt)
    {
        OnFixedUpdate?.Invoke(dt);
        if (_hasFixedUpdate && _luaNamespaceName is string ns && Program.lua is LuaState state)
        {
            try { state.CallFunction("fixed_update", ns, this, dt); } catch { }
        }
    }

    protected virtual void OnLateUpdateInternal(float dt)
    {
        OnLateUpdate?.Invoke(dt);
        if (_hasLateUpdate && _luaNamespaceName is string ns && Program.lua is LuaState state)
        {
            try { state.CallFunction("late_update", ns, this, dt); } catch { }
        }
    }

    protected virtual void OnDrawInternal(float dt)
    {
        OnDraw?.Invoke(dt);
        if (_hasDraw && _luaNamespaceName is string ns && Program.lua is LuaState state)
        {
            try { state.CallFunction("draw", ns, this, dt); } catch { }
        }
    }

    protected virtual void OnShutdownInternal()
    {
        if (_hasShutdown && _luaNamespaceName is string ns && Program.lua is LuaState state)
        {
            try { state.CallFunction("shutdown", ns, this); } catch { }
        }
    }

    protected virtual void OnDestroyInternal()
        => OnDestroy?.Invoke();
}
