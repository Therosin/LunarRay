---
title: Input
description: Action bindings, press/hold/release handlers, raw chords and input suppression.
---

# Input

Two namespaces expose the same API: `Input` and `KeyBindingManager`. Use `Input` in game
code, and remember that `engine.toml` action names (for example `toggle_console`) are
already registered.

## Bindings vs. actions

- An **action** is a name: `"jump"`, `"my_dash"`.
- A **binding** maps an action to a chord: `"Space"`, `"Ctrl+Z"`, `"Shift+MouseLeft"`.
- A **handler** subscribes to an action's press, hold or release edge.

## Chord syntax

```text
Key                     -- W, Space, LeftShift, F1, Grave
Modifier[+Modifier]+Key -- Ctrl+Z, Shift+MouseLeft, Alt+Tab
MouseLeft / MouseRight / MouseMiddle / MouseSide / MouseExtra
MouseWheelUp / MouseWheelDown
```

Modifiers are `Ctrl`, `Shift` and `Alt` (also `Control`). Key names accept Raylib's
`KeyboardKey` names case-insensitively, plus single characters (`1`, `[`, `` ` ``).

## Managing bindings

```lua
-- Rebind an existing action
Input.RegisterBinding("toggle_console", "F10")

-- Add a new action used by your handlers
Input.RegisterBinding("dash", "Shift+Space")

Input.UnregisterBinding("dash")
```

| Call | Returns | Meaning |
|---|---|---|
| `Input.RegisterBinding(action, chord)` | bool | Add/replace a binding |
| `Input.RegisterDefaultBinding(action, chord)` | function or nil | Bind only if absent. The returned function releases this registration and leaves later replacements intact. An existing binding or invalid input returns nil. |
| `Input.UnregisterBinding(action)` | bool | Remove a binding |
| `Input.IsDown(actionOrChord)` | bool | Currently held |
| `Input.WasPressed(actionOrChord)` | bool | Pressed this frame |
| `Input.IsPressed(actionOrChord)` | bool | Alias of `WasPressed` (LostMoon parity; `KeyBindingManager.cs:424,532,986`) |
| `Input.WasReleased(actionOrChord)` | bool | Released this frame |
| `Input.GetMouseWheel()` | number | Cached raw wheel delta for the current input frame |
| `Input.GetBinding(actionOrChord)` | string? | Configured display text (for hints) |
| `Input.HandledAny()` | bool | Whether a higher-priority handler claimed input |

`IsDown` / `WasPressed` / `WasReleased` accept an **action name** or a **literal chord**
(`Input.WasPressed("Ctrl+Z")`), so you can query without registering.

`Input.GetBinding("edit_face_mode")` returns the configured chord text (`"F"`,
`"Ctrl+Z"`, `"MouseMiddle"`) or `nil`. Use it for UI hints instead of hardcoding keys;
it re-reads the live binding table, so rebinds are reflected immediately.

## Handlers

```lua
local unsubscribe = Input.RegisterPressAction("dash", function()
  print("dash")
  return true   -- claim the input; lower-priority handlers do not run
end, 100)       -- priority (higher runs first)

-- Later
unsubscribe()
```

| Call | Fires |
|---|---|
| `Input.RegisterPressAction(action, fn, priority?, opts?)` | On press |
| `Input.RegisterHoldAction(action, fn, priority?, opts?)` | Every frame while held |
| `Input.RegisterReleaseAction(action, fn, priority?, opts?)` | On release |
| `Input.RegisterAction(action, fn, priority?, opts?)` | Alias for press |
| `Input.UnregisterPressAction(action)` | Remove all press handlers for the action |
| `Input.UnregisterHoldAction(action)` | Remove all hold handlers |
| `Input.UnregisterReleaseAction(action)` | Remove all release handlers |
| `Input.UnregisterAction(action)` | Remove press, hold **and** release handlers for the action (`KeyBindingManager.cs:239-246,436,541`) |
| `Input.UnregisterAll()` | Clear everything |

Handler return values:

- `true` — the action is **claimed**. Lower-priority handlers are skipped and
  `HandledAny()` stays true for the frame. The press claim is scoped to this
  `Update` pass: it also prevents other actions bound to the same primary key from
  dispatching a press, but it does not hide raw `WasPressed`/`IsDown`/`WasReleased`
  queries or hold/release handlers.
- `false`/`nil` — input continues to other handlers.

LunarUI dismissal runs before action dispatch and reserves the dismiss chord when UI
consumes it (or a text field owns it). That is why a shared chord such as
`ui_dismiss = "Grave"` does not also toggle the console on the same press. Only this
dismiss reservation (and its pause/resume fallback) is frame-wide and hides raw queries
for the primary key/mouse button; ordinary handler claims remain Update-local.

Item `onUse` callbacks in the inventory/build systems use the inverse rule (only an explicit
`false` declines); see the building guide.

Handlers run from the main loop, on the main thread, before the player update.

`priority` and `opts` are optional. `opts.suppressible` (default `true`) only matters while
a UI token holds the `Input.Suppress` gate; pass `{ suppressible = false }` for a handler
that must keep running then — typically a toggle that closes the window holding the lease:

```lua
Input.RegisterPressAction("toggle_my_window", function()
  MyWindow.Toggle()
  return true
end, 50, { suppressible = false })
```

The third argument is the priority, but a table in that slot is accepted as `opts`, so
`Input.RegisterPressAction(action, fn, { suppressible = false })` works too. Press, hold and
release handlers are all skipped while the gate is active, so do not latch state in a
suppressible hold handler and expect a matching release later.

## One-shot key bindings

```lua
Input.BindKeyPress("F5", function() print("F5") end)
Input.BindKeyHold("F6", function() print("holding") end)
Input.BindKeyRelease("F7", function() print("released") end)
```

Each returns a generated action name. These create a private binding; they do not
conflict with configured actions.

## Raw state

```lua
local state = Input.GetRawKeyState("Shift+W")
-- { isDown, isPressed, wasPressedThisFrame, wasReleasedThisFrame }
```

## Suppression and cursor gates

UI input is coordinated with token gates, so unrelated systems do not fight:

```lua
Input.Suppress.BindToken("my_modal")     -- suppress gameplay input while claimed
Input.Suppress.UnbindToken("my_modal")

Input.Suppress.IsActive()
Input.Suppress.GetActiveTokens()         -- array of names
Input.Suppress.OnChanged(function(active) print(active) end)
```

`BindToken` accepts a token handle from `Tokens.Create(...)` or a name string (created
on demand). While any bound token is claimed, `KeyBindingManager.Update()` still runs and
the player controller stops reading input; each handler decides for itself whether it is
skipped. Suppressible handlers (the default) do not run and claim nothing; handlers
registered with `{ suppressible = false }` run as usual.

The same shape exists for the cursor:

```lua
Screen.Cursor.BindToken("my_window")
Screen.Cursor.IsActive()
```

See [Tokens](/lua/state#tokens) for acquiring/releasing a claim.

## A movement key outside the controller

The controller owns WASD through the input snapshot. For an extra gameplay key,
register an action and bind it:

```lua
Input.RegisterBinding("sonar_ping", "Q")
local unhook = Input.RegisterPressAction("sonar_ping", function()
  local ground = World.GetTerrainHeight(Player.x, Player.z)
  print(("Ping · ground %.1f"):format(ground))
  return true
end)
```

::: warning Do not block
Press handlers run inside the frame. Keep them short — set a flag, play a sound,
enqueue work. Do not wait.
:::

## Mouse wheel bindings

Bind `MouseWheelUp` or `MouseWheelDown` alone or with modifiers such as `Ctrl+MouseWheelUp`.
Each completed step dispatches a press with its own claim. `Input.WasPressed` reports
whether at least one unreserved step completed, even before action dispatch.
`Input.IsDown` and `Input.WasReleased` always return false for wheel chords.

Opposite movement cancels signed fractional movement. Changing modifiers, entering
or leaving suppression, skipping dispatch, or handing the wheel to UI discards the
partial step. During continuous suppression, unsuppressible handlers still receive
every completed step.

With the pointer enabled, LunarUI routes wheel movement to the active element
under the pointer and bubbles it through its parents. That route owns the wheel
even at a scroll limit. Pointer capture alone does not redirect wheel events.
`Input.GetMouseWheel()` always returns the frame's raw sample, including when UI
owns it. Raw polling code must still check UI ownership.
