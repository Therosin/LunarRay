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
using Raylib_cs;

namespace LunarRay.Core;

/// <summary>
/// Abstraction over Raylib keyboard & mouse polling so <see cref="KeyBindingRegistry"/>
/// can be driven live by Raylib and tested deterministically without a GPU window.
/// </summary>
public interface IInputBackend
{
    bool IsKeyDown(KeyboardKey key);
    bool IsKeyPressed(KeyboardKey key);
    bool IsKeyReleased(KeyboardKey key);
    bool IsMouseButtonDown(MouseButton button);
    bool IsMouseButtonPressed(MouseButton button);
    bool IsMouseButtonReleased(MouseButton button);
    float GetMouseWheelMove();
}

public sealed class RaylibInputBackend : IInputBackend
{
    public static RaylibInputBackend Instance { get; } = new();

    private RaylibInputBackend() { }

    public bool IsKeyDown(KeyboardKey key) => Raylib.IsWindowReady() && Raylib.IsKeyDown(key);
    public bool IsKeyPressed(KeyboardKey key) => Raylib.IsWindowReady() && Raylib.IsKeyPressed(key);
    public bool IsKeyReleased(KeyboardKey key) => Raylib.IsWindowReady() && Raylib.IsKeyReleased(key);
    public bool IsMouseButtonDown(MouseButton button) => Raylib.IsWindowReady() && Raylib.IsMouseButtonDown(button);
    public bool IsMouseButtonPressed(MouseButton button) => Raylib.IsWindowReady() && Raylib.IsMouseButtonPressed(button);
    public bool IsMouseButtonReleased(MouseButton button) => Raylib.IsWindowReady() && Raylib.IsMouseButtonReleased(button);
    public float GetMouseWheelMove() => Raylib.IsWindowReady() ? Raylib.GetMouseWheelMove() : 0f;
}

/// <summary>
/// Normalized keyboard or mouse input chord with optional Ctrl/Shift/Alt modifiers
/// (e.g. "E", "Space", "Ctrl+Z", "Shift+F", "MouseLeft", "[").
/// </summary>
public readonly record struct InputChord(
    KeyboardKey? Key,
    MouseButton? Mouse,
    bool Ctrl = false,
    bool Shift = false,
    bool Alt = false)
{
    public int ModifierCount => (Ctrl ? 1 : 0) + (Shift ? 1 : 0) + (Alt ? 1 : 0);
    public bool IsValid => Key.HasValue || Mouse.HasValue;

    public static InputChord FromKey(KeyboardKey key, bool ctrl = false, bool shift = false, bool alt = false)
        => new(key, null, ctrl, shift, alt);

    public static InputChord FromMouse(MouseButton button, bool ctrl = false, bool shift = false, bool alt = false)
        => new(null, button, ctrl, shift, alt);

    public override string ToString()
    {
        var parts = new List<string>(4);
        if (Ctrl) parts.Add("Ctrl");
        if (Shift) parts.Add("Shift");
        if (Alt) parts.Add("Alt");
        if (Key.HasValue) parts.Add(Key.Value.ToString());
        else if (Mouse.HasValue) parts.Add("Mouse" + Mouse.Value);
        return string.Join('+', parts);
    }
}

/// <summary>
/// Action-oriented keyboard & mouse binding registry with modifier chords, multi-handler priority/claiming,
/// snapshot-safe per-frame updates, and Lua bindings (<c>Input.*</c> + <c>KeyBindingManager.*</c> alias).
/// </summary>
public sealed class KeyBindingRegistry
{
    private static readonly Logger _logger = new("KeyBindingManager");

    private sealed class HandlerEntry
    {
        internal Func<bool> Callback = null!;
        internal int Priority;
        internal long Sequence;
        public bool Suppressible = true;
    }

    private readonly IInputBackend _backend;
    private readonly Dictionary<string, InputChord> _bindings = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<HandlerEntry>> _pressHandlers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<HandlerEntry>> _holdHandlers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<HandlerEntry>> _releaseHandlers = new(StringComparer.OrdinalIgnoreCase);
    private long _nextSequence;
    private bool _handledAny;
    private bool _reservationPending;
    private HashSet<KeyboardKey>? _reservedPressKeys;
    private HashSet<MouseButton>? _reservedPressMouse;

    public bool HandledAny => _handledAny;
    public TokenGate SuppressGate { get; } = new("Input.Suppress");

    public KeyBindingRegistry(IInputBackend? backend = null)
    {
        _backend = backend ?? RaylibInputBackend.Instance;
    }

    // -------- Action & Binding Registration (C#) --------

    public void RegisterBinding(string action, KeyboardKey key, bool ctrl = false, bool shift = false, bool alt = false)
        => RegisterBinding(action, InputChord.FromKey(key, ctrl, shift, alt));

    public void RegisterBinding(string action, MouseButton button, bool ctrl = false, bool shift = false, bool alt = false)
        => RegisterBinding(action, InputChord.FromMouse(button, ctrl, shift, alt));

    public void RegisterBinding(string action, InputChord chord)
    {
        if (string.IsNullOrWhiteSpace(action) || !chord.IsValid) return;
        _bindings[action.Trim()] = chord;
    }

    public bool RegisterBinding(string action, string chordSpec)
    {
        if (string.IsNullOrWhiteSpace(action) || !TryParseChord(chordSpec, out var chord))
            return false;

        _bindings[action.Trim()] = chord;
        return true;
    }

    /// <summary>Loads all configured action bindings from EngineSettings ([keybindings] in engine.toml).</summary>
    public int ApplySettings(EngineSettings settings)
    {
        if (settings is null) return 0;
        int loaded = 0;
        foreach (var kv in settings.EffectiveKeyBindings)
        {
            if (RegisterBinding(kv.Key, kv.Value))
                loaded++;
            else
                _logger.LogWarning($"Ignoring invalid keybinding '{kv.Key} = {kv.Value}' in engine.toml.");
        }
        WarnChordConflicts(settings.EffectiveKeyBindings);
        return loaded;
    }

    private static readonly HashSet<string> _warnedChordConflicts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Logs a conflict whenever two configured actions share one chord. A config carried over
    /// from an older build can collide with a newer default (for example <c>toggle_edit = "B"</c>
    /// from before <c>toggle_build</c> existed). A poller and a handler then both react to one
    /// press; a handler claiming a chord can prevent another handler from running.
    /// </summary>
    private static void WarnChordConflicts(IReadOnlyDictionary<string, string> bindings)
    {
        var owners = new Dictionary<InputChord, string>();
        foreach (var kv in bindings)
        {
            if (!TryParseChord(kv.Value, out var chord))
                continue;
            if (owners.TryGetValue(chord, out string? other))
            {
                // Order-independent key, so re-applying settings never warns twice for one pair.
                string pair = string.CompareOrdinal(other, kv.Key) <= 0
                    ? $"{other}|{kv.Key}"
                    : $"{kv.Key}|{other}";
                if (_warnedChordConflicts.Add($"{pair}|{chord}"))
                    _logger.LogWarning(
                        $"Keybinding conflict: '{other}' and '{kv.Key}' both use {kv.Value}; rebind one in Settings.");
            }
            else
            {
                owners[chord] = kv.Key;
            }
        }
    }

    public bool UnregisterBinding(string action)
        => !string.IsNullOrWhiteSpace(action) && _bindings.Remove(action.Trim());

    public IDisposable RegisterAction(string action, Func<bool> handler, int priority = 0, bool suppressible = true)
        => RegisterPressAction(action, handler, priority, suppressible);

    public IDisposable RegisterAction(string action, Action handler, int priority = 0, bool suppressible = true)
        => RegisterPressAction(action, handler, priority, suppressible);

    public IDisposable RegisterPressAction(string action, Func<bool> handler, int priority = 0, bool suppressible = true)
        => AddHandler(_pressHandlers, action, handler, priority, suppressible);

    public IDisposable RegisterPressAction(string action, Action handler, int priority = 0, bool suppressible = true)
        => AddHandler(_pressHandlers, action, () => { handler?.Invoke(); return false; }, priority, suppressible);

    public IDisposable RegisterHoldAction(string action, Func<bool> handler, int priority = 0, bool suppressible = true)
        => AddHandler(_holdHandlers, action, handler, priority, suppressible);

    public IDisposable RegisterHoldAction(string action, Action handler, int priority = 0, bool suppressible = true)
        => AddHandler(_holdHandlers, action, () => { handler?.Invoke(); return false; }, priority, suppressible);

    public IDisposable RegisterReleaseAction(string action, Func<bool> handler, int priority = 0, bool suppressible = true)
        => AddHandler(_releaseHandlers, action, handler, priority, suppressible);

    public IDisposable RegisterReleaseAction(string action, Action handler, int priority = 0, bool suppressible = true)
        => AddHandler(_releaseHandlers, action, () => { handler?.Invoke(); return false; }, priority, suppressible);

    public void UnregisterPressAction(string action)
    {
        if (!string.IsNullOrWhiteSpace(action)) _pressHandlers.Remove(action.Trim());
    }

    public void UnregisterHoldAction(string action)
    {
        if (!string.IsNullOrWhiteSpace(action)) _holdHandlers.Remove(action.Trim());
    }

    public void UnregisterReleaseAction(string action)
    {
        if (!string.IsNullOrWhiteSpace(action)) _releaseHandlers.Remove(action.Trim());
    }

    public void UnregisterAction(string action)
    {
        if (string.IsNullOrWhiteSpace(action)) return;
        string key = action.Trim();
        _pressHandlers.Remove(key);
        _holdHandlers.Remove(key);
        _releaseHandlers.Remove(key);
    }

    public void ClearAll()
    {
        _bindings.Clear();
        _pressHandlers.Clear();
        _holdHandlers.Clear();
        _releaseHandlers.Clear();
        _handledAny = false;
        _reservationPending = false;
        _reservedPressKeys = null;
        _reservedPressMouse = null;
    }

    // -------- Frame Update (Snapshot-Safe + Modifier Specificity) --------

    /// <summary>
    /// Clears per-frame claim state. Call once at the frame's input point; reserved chords
    /// (for example a chord consumed by LunarUI dismissal) are claimed for this frame and
    /// are not visible to Update dispatch or action state queries.
    /// </summary>
    public void BeginFrame()
    {
        _handledAny = false;
        _reservationPending = false;
        _reservedPressKeys = null;
        _reservedPressMouse = null;
    }

    /// <summary>
    /// Reserves one primary key/mouse button for the current frame after the UI input pass.
    /// Action dispatch and raw WasPressed/IsDown/WasReleased queries for any modifier
    /// variant of that primary input will not fire this frame.
    /// </summary>
    public void ReservePressChord(InputChord chord)
    {
        if (!chord.IsValid)
            return;
        if (chord.Key.HasValue)
            (_reservedPressKeys ??= new HashSet<KeyboardKey>()).Add(chord.Key.Value);
        else if (chord.Mouse.HasValue)
            (_reservedPressMouse ??= new HashSet<MouseButton>()).Add(chord.Mouse.Value);
        _reservationPending = true;
    }

    public void Update()
    {
        // Direct callers keep the previous one-Update-per-frame semantics. Program calls
        // BeginFrame first, then reserves any UI-consumed chord before Update.
        if (!_reservationPending)
            BeginFrame();
        else
            _handledAny = false;
        _reservationPending = false;

        if (_bindings.Count == 0)
            return;

        // Snapshot and sort by modifier count descending so chords like Ctrl+Z run before plain Z
        var snapshot = _bindings.ToArray();
        Array.Sort(snapshot, static (a, b) => b.Value.ModifierCount.CompareTo(a.Value.ModifierCount));

        bool suppressed = SuppressGate.IsActive;
        HashSet<KeyboardKey>? claimedPressKeys = null;
        HashSet<MouseButton>? claimedPressMouse = null;

        for (int i = 0; i < snapshot.Length; i++)
        {
            string action = snapshot[i].Key;
            var chord = snapshot[i].Value;

            // Check modifier requirements
            if (!AreModifiersSatisfied(chord))
                continue;

            bool reserved = IsReserved(chord);
            bool pressed = IsPrimaryPressed(chord);
            bool down = IsPrimaryDown(chord);
            bool released = IsPrimaryReleased(chord);

            if (pressed && !reserved && !IsClaimed(chord, claimedPressKeys, claimedPressMouse))
            {
                if (DispatchHandlers(_pressHandlers, action, suppressed))
                {
                    _handledAny = true;
                    MarkClaimed(chord, ref claimedPressKeys, ref claimedPressMouse);
                }
            }

            if (down && !reserved)
            {
                if (DispatchHandlers(_holdHandlers, action, suppressed))
                    _handledAny = true;
            }

            if (released && !reserved)
            {
                if (DispatchHandlers(_releaseHandlers, action, suppressed))
                    _handledAny = true;
            }
        }
    }

    // -------- State Queries --------

    public bool TryGetBinding(string action, out InputChord chord)
    {
        if (!string.IsNullOrWhiteSpace(action))
        {
            string trimmed = action.Trim();
            if (_bindings.TryGetValue(trimmed, out chord))
                return true;

            if (TryParseChord(trimmed, out chord))
                return true;
        }

        chord = default;
        return false;
    }

    public bool IsDown(string actionOrChord)
        => TryGetBinding(actionOrChord, out var chord) && !IsReserved(chord)
            && AreModifiersSatisfied(chord) && IsPrimaryDown(chord);

    public bool WasPressed(string actionOrChord)
        => TryGetBinding(actionOrChord, out var chord) && !IsReserved(chord)
            && AreModifiersSatisfied(chord) && IsPrimaryPressed(chord);

    public bool WasReleased(string actionOrChord)
        => TryGetBinding(actionOrChord, out var chord) && !IsReserved(chord)
            && AreModifiersSatisfied(chord) && IsPrimaryReleased(chord);

    public float GetMouseWheelMove() => _backend.GetMouseWheelMove();

    /// <summary>
    /// Manually invokes press handlers registered for a specific action.
    /// </summary>
    /// <remarks>
    /// Dispatches with <c>suppressed: false</c>, so it deliberately bypasses the
    /// <see cref="SuppressGate"/>. Intended for engine code that already decided the action may
    /// run (e.g. a focused-window fallback); do not expose it to Lua or call it from gameplay
    /// paths without checking the gate yourself.
    /// </remarks>
    public bool TriggerActionPress(string action)
    {
        if (string.IsNullOrWhiteSpace(action))
            return false;
        return DispatchHandlers(_pressHandlers, action.Trim(), suppressed: false);
    }

    // -------- Lua Bindings (Input.* + KeyBindingManager.* alias) --------

    [LuaBindingGroup("Input")]
    [LuaBinding("Input.RegisterBinding", "action:string;chordSpec:string", "boolean", "register binding.")]
    [LuaBinding("KeyBindingManager.RegisterBinding", "action:string;chordSpec:string", "boolean", "register binding.")]
    [LuaBinding("Input.UnregisterBinding", "action:string", "boolean", "unregister binding.")]
    [LuaBinding("KeyBindingManager.UnregisterBinding", "arg1:string", "boolean", "unregister binding.")]
    [LuaBinding("Input.RegisterAction", "action:string;fn:function;prio?:integer|nil;opts?:table|nil", "function", "register action.")]
    [LuaBinding("KeyBindingManager.RegisterAction", "action:string;fn:function;prio?:integer|nil;opts?:table|nil", "function", "register action.")]
    [LuaBinding("Input.RegisterPressAction", "action:string;fn:function;prio?:integer|nil;opts?:table|nil", "function", "register press action.")]
    [LuaBinding("KeyBindingManager.RegisterPressAction", "action:string;fn:function;prio?:integer|nil;opts?:table|nil", "function", "register press action.")]
    [LuaBinding("Input.RegisterHoldAction", "action:string;fn:function;prio?:integer|nil;opts?:table|nil", "function", "register hold action.")]
    [LuaBinding("KeyBindingManager.RegisterHoldAction", "action:string;fn:function;prio?:integer|nil;opts?:table|nil", "function", "register hold action.")]
    [LuaBinding("Input.RegisterReleaseAction", "action:string;fn:function;prio?:integer|nil;opts?:table|nil", "function", "register release action.")]
    [LuaBinding("KeyBindingManager.RegisterReleaseAction", "action:string;fn:function;prio?:integer|nil;opts?:table|nil", "function", "register release action.")]
    [LuaBinding("Input.BindKeyPress", "chordSpec:string;fn:function", "string|nil", "bind key press.")]
    [LuaBinding("KeyBindingManager.BindKeyPress", "chordSpec:string;fn:function", "string|nil", "bind key press.")]
    [LuaBinding("Input.BindKeyHold", "chordSpec:string;fn:function", "string|nil", "bind key hold.")]
    [LuaBinding("KeyBindingManager.BindKeyHold", "chordSpec:string;fn:function", "string|nil", "bind key hold.")]
    [LuaBinding("Input.BindKeyRelease", "chordSpec:string;fn:function", "string|nil", "bind key release.")]
    [LuaBinding("KeyBindingManager.BindKeyRelease", "chordSpec:string;fn:function", "string|nil", "bind key release.")]
    [LuaBinding("Input.IsDown", "actionOrChord:string", "boolean", "is down.")]
    [LuaBinding("KeyBindingManager.IsDown", "arg1:string", "boolean", "is down.")]
    [LuaBinding("Input.WasPressed", "actionOrChord:string", "boolean", "was pressed.")]
    [LuaBinding("KeyBindingManager.WasPressed", "arg1:string", "boolean", "was pressed.")]
    [LuaBinding("Input.WasReleased", "actionOrChord:string", "boolean", "was released.")]
    [LuaBinding("KeyBindingManager.WasReleased", "arg1:string", "boolean", "was released.")]
    [LuaBinding("Input.IsPressed", "arg1:string", "boolean", "is pressed.")]
    [LuaBinding("KeyBindingManager.IsPressed", "arg1:string", "boolean", "is pressed.")]
    [LuaBinding("Input.GetMouseWheel", "", "number", "get mouse wheel.")]
    [LuaBinding("KeyBindingManager.GetMouseWheel", "", "number", "get mouse wheel.")]
    [LuaBinding("Input.HandledAny", "", "boolean", "handled any.")]
    [LuaBinding("KeyBindingManager.HandledAny", "", "boolean", "handled any.")]
    [LuaBinding("Input.UnregisterPressAction", "action:string", "void", "unregister press action.")]
    [LuaBinding("KeyBindingManager.UnregisterPressAction", "arg1:string", "void", "unregister press action.")]
    [LuaBinding("Input.UnregisterHoldAction", "action:string", "void", "unregister hold action.")]
    [LuaBinding("KeyBindingManager.UnregisterHoldAction", "arg1:string", "void", "unregister hold action.")]
    [LuaBinding("Input.UnregisterReleaseAction", "action:string", "void", "unregister release action.")]
    [LuaBinding("KeyBindingManager.UnregisterReleaseAction", "arg1:string", "void", "unregister release action.")]
    [LuaBinding("Input.UnregisterAction", "arg1:string", "void", "unregister action.")]
    [LuaBinding("KeyBindingManager.UnregisterAction", "arg1:string", "void", "unregister action.")]
    [LuaBinding("Input.UnregisterAll", "", "void", "unregister all.")]
    [LuaBinding("KeyBindingManager.UnregisterAll", "", "void", "unregister all.")]
    [LuaBinding("Input.GetRawKeyState", "chordSpec:string", "any", "get raw key state.")]
    [LuaBinding("KeyBindingManager.GetRawKeyState", "chordSpec:string", "any", "get raw key state.")]
    [LuaBinding("Input.GetBinding", "actionOrChord:string", "string|nil", "Resolve an action or chord to its configured display text.")]
    [LuaBinding("KeyBindingManager.GetBinding", "actionOrChord:string", "string|nil", "Resolve an action or chord to its configured display text.")]
    public void BindLua(LuaState lua, TokenRegistry? tokenRegistry = null)
    {
        if (lua is null) throw new ArgumentNullException(nameof(lua));
        var script = lua.Global.Script;
        SuppressGate.BindLua(lua, "Input.Suppress", tokenRegistry ?? Tokens.Default);

        void RegisterBoth(string method, Delegate del)
        {
            lua.RegisterFunction("Input." + method, del);
            lua.RegisterFunction("KeyBindingManager." + method, del);
        }

        RegisterBoth("RegisterBinding", new Func<string, string, bool>((action, chordSpec) =>
        {
            if (RegisterBinding(action, chordSpec))
                return true;
            _logger.LogError($"Unknown key/chord: '{chordSpec}' for action '{action}'.");
            return false;
        }));

        RegisterBoth("UnregisterBinding", new Func<string, bool>(UnregisterBinding));

        RegisterBoth("RegisterAction", new Func<string, DynValue, DynValue?, DynValue?, DynValue>((action, fn, prio, opts) =>
        {
            var (priority, suppressible) = ReadRegistrationArgs(prio, opts);
            return WrapUnsub(RegisterPressAction(action, () => SafeLuaBool(fn), priority, suppressible));
        }));

        RegisterBoth("RegisterPressAction", new Func<string, DynValue, DynValue?, DynValue?, DynValue>((action, fn, prio, opts) =>
        {
            var (priority, suppressible) = ReadRegistrationArgs(prio, opts);
            return WrapUnsub(RegisterPressAction(action, () => SafeLuaBool(fn), priority, suppressible));
        }));

        RegisterBoth("RegisterHoldAction", new Func<string, DynValue, DynValue?, DynValue?, DynValue>((action, fn, prio, opts) =>
        {
            var (priority, suppressible) = ReadRegistrationArgs(prio, opts);
            return WrapUnsub(RegisterHoldAction(action, () => SafeLuaBool(fn), priority, suppressible));
        }));

        RegisterBoth("RegisterReleaseAction", new Func<string, DynValue, DynValue?, DynValue?, DynValue>((action, fn, prio, opts) =>
        {
            var (priority, suppressible) = ReadRegistrationArgs(prio, opts);
            return WrapUnsub(RegisterReleaseAction(action, () => SafeLuaBool(fn), priority, suppressible));
        }));

        RegisterBoth("BindKeyPress", new Func<string, DynValue, DynValue>((chordSpec, fn) =>
        {
            if (!TryParseChord(chordSpec, out var chord))
            {
                _logger.LogError($"Unknown key/chord: '{chordSpec}'.");
                return DynValue.Nil;
            }
            string action = $"LuaKey_{chordSpec}_{Guid.NewGuid():N}";
            RegisterBinding(action, chord);
            RegisterPressAction(action, () => SafeLuaBool(fn));
            return DynValue.NewString(action);
        }));

        RegisterBoth("BindKeyHold", new Func<string, DynValue, DynValue>((chordSpec, fn) =>
        {
            if (!TryParseChord(chordSpec, out var chord))
            {
                _logger.LogError($"Unknown key/chord: '{chordSpec}'.");
                return DynValue.Nil;
            }
            string action = $"LuaKeyHold_{chordSpec}_{Guid.NewGuid():N}";
            RegisterBinding(action, chord);
            RegisterHoldAction(action, () => SafeLuaBool(fn));
            return DynValue.NewString(action);
        }));

        RegisterBoth("BindKeyRelease", new Func<string, DynValue, DynValue>((chordSpec, fn) =>
        {
            if (!TryParseChord(chordSpec, out var chord))
            {
                _logger.LogError($"Unknown key/chord: '{chordSpec}'.");
                return DynValue.Nil;
            }
            string action = $"LuaKeyRelease_{chordSpec}_{Guid.NewGuid():N}";
            RegisterBinding(action, chord);
            RegisterReleaseAction(action, () => SafeLuaBool(fn));
            return DynValue.NewString(action);
        }));

        RegisterBoth("IsDown", new Func<string, bool>(IsDown));
        RegisterBoth("WasPressed", new Func<string, bool>(WasPressed));
        RegisterBoth("WasReleased", new Func<string, bool>(WasReleased));
        RegisterBoth("IsPressed", new Func<string, bool>(WasPressed)); // LostMoon parity alias
        RegisterBoth("GetMouseWheel", new Func<float>(GetMouseWheelMove));
        RegisterBoth("GetBinding", new Func<string, DynValue>(actionOrChord =>
            TryGetBinding(actionOrChord, out var chord) ? DynValue.NewString(chord.ToString()) : DynValue.Nil));
        RegisterBoth("HandledAny", new Func<bool>(() => _handledAny));

        RegisterBoth("UnregisterPressAction", new Action<string>(UnregisterPressAction));
        RegisterBoth("UnregisterHoldAction", new Action<string>(UnregisterHoldAction));
        RegisterBoth("UnregisterReleaseAction", new Action<string>(UnregisterReleaseAction));
        RegisterBoth("UnregisterAction", new Action<string>(UnregisterAction));
        RegisterBoth("UnregisterAll", new Action(ClearAll));

        RegisterBoth("GetRawKeyState", new Func<string, DynValue>(chordSpec =>
        {
            if (!TryParseChord(chordSpec, out var chord))
                return DynValue.Nil;

            bool mods = AreModifiersSatisfied(chord);
            bool down = mods && IsPrimaryDown(chord);
            bool pressed = mods && IsPrimaryPressed(chord);
            bool released = mods && IsPrimaryReleased(chord);

            var tbl = new Table(script)
            {
                ["isDown"] = down,
                ["isPressed"] = down,
                ["wasPressedThisFrame"] = pressed,
                ["wasReleasedThisFrame"] = released,
            };
            return DynValue.NewTable(tbl);
        }));
    }

    // -------- Chord & Key Parsing --------

    public static bool TryParseChord(string? raw, out InputChord chord)
    {
        chord = default;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string trimmed = raw.Trim();
        // Handle literal "+" key gracefully
        if (trimmed == "+")
        {
            chord = InputChord.FromKey(KeyboardKey.Equal);
            return true;
        }

        var parts = trimmed.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            return false;

        bool ctrl = false, shift = false, alt = false;
        string primaryToken = parts[^1];

        for (int i = 0; i < parts.Length - 1; i++)
        {
            string mod = NormalizeToken(parts[i]);
            switch (mod)
            {
                case "ctrl":
                case "control":
                case "leftctrl":
                case "rightctrl":
                case "leftcontrol":
                case "rightcontrol":
                    ctrl = true;
                    break;
                case "shift":
                case "leftshift":
                case "rightshift":
                    shift = true;
                    break;
                case "alt":
                case "leftalt":
                case "rightalt":
                    alt = true;
                    break;
                default:
                    return false;
            }
        }

        if (TryParseMouseButton(primaryToken, out var mouseBtn))
        {
            chord = InputChord.FromMouse(mouseBtn, ctrl, shift, alt);
            return true;
        }

        if (TryParseKeyboardKey(primaryToken, out var key))
        {
            chord = InputChord.FromKey(key, ctrl, shift, alt);
            return true;
        }

        return false;
    }

    public static bool TryParseMouseButton(string? token, out MouseButton button)
    {
        button = default;
        if (string.IsNullOrWhiteSpace(token)) return false;

        switch (NormalizeToken(token))
        {
            case "mouse0":
            case "mouseleft":
            case "leftmouse":
            case "lmb":
                button = MouseButton.Left;
                return true;
            case "mouse1":
            case "mouseright":
            case "rightmouse":
            case "rmb":
                button = MouseButton.Right;
                return true;
            case "mouse2":
            case "mousemiddle":
            case "middlemouse":
            case "mmb":
                button = MouseButton.Middle;
                return true;
            case "mouse3":
            case "mouse4":
            case "mouseside":
                button = MouseButton.Side;
                return true;
            case "mouse4extra":
            case "mouse5":
            case "mouseextra":
                button = MouseButton.Extra;
                return true;
            default:
                return false;
        }
    }

    public static bool TryParseKeyboardKey(string? token, out KeyboardKey key)
    {
        key = default;
        if (string.IsNullOrWhiteSpace(token)) return false;

        string raw = token.Trim();
        // Single-character punctuation & digit shortcuts
        switch (raw)
        {
            case "0": key = KeyboardKey.Zero; return true;
            case "1": key = KeyboardKey.One; return true;
            case "2": key = KeyboardKey.Two; return true;
            case "3": key = KeyboardKey.Three; return true;
            case "4": key = KeyboardKey.Four; return true;
            case "5": key = KeyboardKey.Five; return true;
            case "6": key = KeyboardKey.Six; return true;
            case "7": key = KeyboardKey.Seven; return true;
            case "8": key = KeyboardKey.Eight; return true;
            case "9": key = KeyboardKey.Nine; return true;
            case "[": key = KeyboardKey.LeftBracket; return true;
            case "]": key = KeyboardKey.RightBracket; return true;
            case "-": key = KeyboardKey.Minus; return true;
            case "=": key = KeyboardKey.Equal; return true;
            case ",": key = KeyboardKey.Comma; return true;
            case ".": key = KeyboardKey.Period; return true;
            case "/": key = KeyboardKey.Slash; return true;
            case "\\": key = KeyboardKey.Backslash; return true;
            case ";": key = KeyboardKey.Semicolon; return true;
            case "'": key = KeyboardKey.Apostrophe; return true;
            case "`": key = KeyboardKey.Grave; return true;
        }

        string norm = NormalizeToken(raw);
        switch (norm)
        {
            case "ctrl":
            case "control":
            case "leftctrl":
                key = KeyboardKey.LeftControl; return true;
            case "rightctrl":
                key = KeyboardKey.RightControl; return true;
            case "shift":
                key = KeyboardKey.LeftShift; return true;
            case "alt":
                key = KeyboardKey.LeftAlt; return true;
            case "esc":
            case "escape":
                key = KeyboardKey.Escape; return true;
            case "return":
            case "enter":
                key = KeyboardKey.Enter; return true;
            case "del":
            case "delete":
                key = KeyboardKey.Delete; return true;
            case "pgup":
            case "pageup":
                key = KeyboardKey.PageUp; return true;
            case "pgdn":
            case "pagedown":
                key = KeyboardKey.PageDown; return true;
            case "tilde":
            case "backquote":
                key = KeyboardKey.Grave; return true;
        }

        foreach (var name in Enum.GetNames<KeyboardKey>())
        {
            if (string.Equals(NormalizeToken(name), norm, StringComparison.Ordinal))
            {
                key = Enum.Parse<KeyboardKey>(name);
                return true;
            }
        }

        return false;
    }

    // -------- Internals --------

    private IDisposable AddHandler(Dictionary<string, List<HandlerEntry>> map, string action, Func<bool> callback, int priority, bool suppressible = true)
    {
        if (string.IsNullOrWhiteSpace(action) || callback is null)
            return NoOpDisposable.Instance;

        string key = action.Trim();
        if (!map.TryGetValue(key, out var list))
        {
            list = new List<HandlerEntry>(2);
            map[key] = list;
        }

        var entry = new HandlerEntry { Callback = callback, Priority = priority, Sequence = ++_nextSequence, Suppressible = suppressible };
        list.Add(entry);
        list.Sort(static (a, b) =>
        {
            int cmp = b.Priority.CompareTo(a.Priority);
            return cmp != 0 ? cmp : a.Sequence.CompareTo(b.Sequence);
        });

        return new UnsubscribeAction(() =>
        {
            if (map.TryGetValue(key, out var cur))
            {
                cur.Remove(entry);
                if (cur.Count == 0)
                    map.Remove(key);
            }
        });
    }

    private bool DispatchHandlers(Dictionary<string, List<HandlerEntry>> map, string action, bool suppressed)
    {
        if (!map.TryGetValue(action, out var list) || list.Count == 0)
            return false;

        var snapshot = list.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
        {
            // Suppression is per-handler: a suppressed handler is skipped entirely and claims nothing.
            if (suppressed && snapshot[i].Suppressible)
                continue;

            try
            {
                if (snapshot[i].Callback())
                    return true; // Claimed: stop propagation to lower-priority handlers
            }
            catch (Exception ex)
            {
                _logger.LogError($"Handler for action '{action}' threw: {ex.Message}");
            }
        }

        return false;
    }

    private bool AreModifiersSatisfied(InputChord chord)
    {
        if (chord.Ctrl && !(_backend.IsKeyDown(KeyboardKey.LeftControl) || _backend.IsKeyDown(KeyboardKey.RightControl)))
            return false;
        if (chord.Shift && !(_backend.IsKeyDown(KeyboardKey.LeftShift) || _backend.IsKeyDown(KeyboardKey.RightShift)))
            return false;
        if (chord.Alt && !(_backend.IsKeyDown(KeyboardKey.LeftAlt) || _backend.IsKeyDown(KeyboardKey.RightAlt)))
            return false;
        return true;
    }

    private bool IsPrimaryDown(InputChord chord)
        => chord.Key.HasValue ? _backend.IsKeyDown(chord.Key.Value)
         : chord.Mouse.HasValue && _backend.IsMouseButtonDown(chord.Mouse.Value);

    private bool IsPrimaryPressed(InputChord chord)
        => chord.Key.HasValue ? _backend.IsKeyPressed(chord.Key.Value)
         : chord.Mouse.HasValue && _backend.IsMouseButtonPressed(chord.Mouse.Value);

    private bool IsPrimaryReleased(InputChord chord)
        => chord.Key.HasValue ? _backend.IsKeyReleased(chord.Key.Value)
         : chord.Mouse.HasValue && _backend.IsMouseButtonReleased(chord.Mouse.Value);

    private bool IsReserved(InputChord chord)
        => (chord.Key.HasValue && _reservedPressKeys is not null && _reservedPressKeys.Contains(chord.Key.Value))
        || (chord.Mouse.HasValue && _reservedPressMouse is not null && _reservedPressMouse.Contains(chord.Mouse.Value));

    private static bool IsClaimed(InputChord chord, HashSet<KeyboardKey>? keys, HashSet<MouseButton>? mouse)
        => (chord.Key.HasValue && keys is not null && keys.Contains(chord.Key.Value))
        || (chord.Mouse.HasValue && mouse is not null && mouse.Contains(chord.Mouse.Value));

    private static void MarkClaimed(InputChord chord, ref HashSet<KeyboardKey>? keys, ref HashSet<MouseButton>? mouse)
    {
        if (chord.Key.HasValue)
        {
            keys ??= new HashSet<KeyboardKey>();
            keys.Add(chord.Key.Value);
        }
        else if (chord.Mouse.HasValue)
        {
            mouse ??= new HashSet<MouseButton>();
            mouse.Add(chord.Mouse.Value);
        }
    }

    private static string NormalizeToken(string token)
        => token.Trim().Replace(" ", "").Replace("-", "").Replace("_", "").ToLowerInvariant();

    /// <summary>
    /// Reads the priority/opts pair for a Lua registration. A table in the priority slot is
    /// tolerated as opts (<c>Input.RegisterPressAction(action, fn, { suppressible = false })</c>)
    /// instead of failing the conversion and silently registering nothing.
    /// </summary>
    private static (int Priority, bool Suppressible) ReadRegistrationArgs(DynValue? prio, DynValue? opts)
    {
        if (prio is { Type: DataType.Table } && (opts is null || opts.IsNil()))
            return (0, ReadSuppressible(prio));
        return (ReadPriority(prio), ReadSuppressible(opts));
    }

    /// <summary>Reads the optional Lua priority, defaulting to 0 for absent or unusable values.</summary>
    private static int ReadPriority(DynValue? prio)
    {
        if (prio is null || prio.IsNil())
            return 0;
        if (prio.Type != DataType.Number)
        {
            _logger.LogWarning("Input.Register*Action: priority must be a number; using 0.");
            return 0;
        }
        double value = prio.Number;
        if (value < int.MinValue || value > int.MaxValue)
        {
            _logger.LogWarning($"Input.Register*Action: priority {value} is out of range; using 0.");
            return 0;
        }
        return (int)value;
    }

    /// <summary>
    /// Reads <c>opts.suppressible</c> from a Lua options table, defaulting to true. Only a real
    /// boolean opts out; anything else warns rather than being truthy-cast.
    /// </summary>
    private static bool ReadSuppressible(DynValue? opts)
    {
        if (opts is null || opts.IsNil())
            return true;
        if (opts.Type != DataType.Table)
        {
            _logger.LogWarning("Input.Register*Action: opts must be a table; ignoring it.");
            return true;
        }
        var value = opts.Table.Get("suppressible");
        if (value.IsNil())
            return true;
        if (value.Type != DataType.Boolean)
        {
            _logger.LogWarning("Input.Register*Action: opts.suppressible must be a boolean; using true.");
            return true;
        }
        return value.Boolean;
    }

    private static bool SafeLuaBool(DynValue func)
    {
        try
        {
            var result = func?.Function?.Call() ?? DynValue.Nil;
            return result.Type == DataType.Boolean && result.Boolean;
        }
        catch (ScriptRuntimeException ex)
        {
            _logger.LogError($"Lua input handler error: {ex.DecoratedMessage}");
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError($"Lua input handler exception: {ex.Message}");
            return false;
        }
    }

    private static DynValue WrapUnsub(IDisposable sub)
        => DynValue.NewCallback((_, _) => { sub.Dispose(); return DynValue.Nil; });

    private sealed class UnsubscribeAction : IDisposable
    {
        private Action? _release;
        internal UnsubscribeAction(Action release) => _release = release;
        public void Dispose() { var r = _release; _release = null; r?.Invoke(); }
    }

    private sealed class NoOpDisposable : IDisposable
    {
        internal static readonly NoOpDisposable Instance = new();
        public void Dispose() { }
    }
}

/// <summary>
/// Engine-wide default facade over <see cref="KeyBindingRegistry"/>.
/// </summary>
public static class KeyBindingManager
{
    public static KeyBindingRegistry Default { get; } = new();

    public static bool HandledAny => Default.HandledAny;
    public static TokenGate SuppressGate => Default.SuppressGate;
    public static void RegisterBinding(string action, KeyboardKey key, bool ctrl = false, bool shift = false, bool alt = false)
        => Default.RegisterBinding(action, key, ctrl, shift, alt);
    public static void RegisterBinding(string action, MouseButton button, bool ctrl = false, bool shift = false, bool alt = false)
        => Default.RegisterBinding(action, button, ctrl, shift, alt);
    public static void RegisterBinding(string action, InputChord chord) => Default.RegisterBinding(action, chord);
    public static bool RegisterBinding(string action, string chordSpec) => Default.RegisterBinding(action, chordSpec);
    public static int ApplySettings(EngineSettings settings) => Default.ApplySettings(settings);
    public static bool UnregisterBinding(string action) => Default.UnregisterBinding(action);

    public static IDisposable RegisterAction(string action, Func<bool> handler, int priority = 0, bool suppressible = true) => Default.RegisterAction(action, handler, priority, suppressible);
    public static IDisposable RegisterAction(string action, Action handler, int priority = 0, bool suppressible = true) => Default.RegisterAction(action, handler, priority, suppressible);
    public static IDisposable RegisterPressAction(string action, Func<bool> handler, int priority = 0, bool suppressible = true) => Default.RegisterPressAction(action, handler, priority, suppressible);
    public static IDisposable RegisterPressAction(string action, Action handler, int priority = 0, bool suppressible = true) => Default.RegisterPressAction(action, handler, priority, suppressible);
    public static IDisposable RegisterHoldAction(string action, Func<bool> handler, int priority = 0, bool suppressible = true) => Default.RegisterHoldAction(action, handler, priority, suppressible);
    public static IDisposable RegisterHoldAction(string action, Action handler, int priority = 0, bool suppressible = true) => Default.RegisterHoldAction(action, handler, priority, suppressible);
    public static IDisposable RegisterReleaseAction(string action, Func<bool> handler, int priority = 0, bool suppressible = true) => Default.RegisterReleaseAction(action, handler, priority, suppressible);
    public static IDisposable RegisterReleaseAction(string action, Action handler, int priority = 0, bool suppressible = true) => Default.RegisterReleaseAction(action, handler, priority, suppressible);

    public static void UnregisterPressAction(string action) => Default.UnregisterPressAction(action);
    public static void UnregisterHoldAction(string action) => Default.UnregisterHoldAction(action);
    public static void UnregisterReleaseAction(string action) => Default.UnregisterReleaseAction(action);
    public static void UnregisterAction(string action) => Default.UnregisterAction(action);
    public static void ClearAll() => Default.ClearAll();

    public static void BeginFrame() => Default.BeginFrame();
    public static void ReservePressChord(InputChord chord) => Default.ReservePressChord(chord);
    public static void Update() => Default.Update();
    public static bool TryGetBinding(string action, out InputChord chord) => Default.TryGetBinding(action, out chord);
    public static bool IsDown(string actionOrChord) => Default.IsDown(actionOrChord);
    public static bool WasPressed(string actionOrChord) => Default.WasPressed(actionOrChord);
    public static bool WasReleased(string actionOrChord) => Default.WasReleased(actionOrChord);
    public static bool IsPressed(string actionOrChord) => Default.WasPressed(actionOrChord);
    public static bool TriggerActionPress(string action) => Default.TriggerActionPress(action);
    public static void BindLua(LuaState lua, TokenRegistry? tokenRegistry = null) => Default.BindLua(lua, tokenRegistry);
}
