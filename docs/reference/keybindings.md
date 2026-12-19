---
title: Keybindings
description: Default actions and the chord grammar used by engine.toml, Input and the editor.
---

# Keybindings

All actions live in `[keybindings]`. Defaults:

## Movement

| Action | Default | Function |
|---|---|---|
| `move_forward` | `W` | Walk forward |
| `move_backward` | `S` | Walk backward |
| `move_left` | `A` | Strafe left |
| `move_right` | `D` | Strafe right |
| `jump` | `Space` | Jump / swim up |
| `crouch` | `C` | Crouch / dive |
| `sprint` | `LeftShift` | Sprint |
| `toggle_fly` | `V` | Toggle flight (remote servers may deny via `[controls] allow_client_flight`) |

## Cursor and console

| Action | Default | Function |
|---|---|---|
| `cursor_unlock` | `LeftAlt` | Hold to free the cursor |
| `ui_dismiss` | `Escape` | Contextual dismissal: close the topmost UI layer; otherwise pause/resume in a world |
| `toggle_console` | `Grave` | Open/close the console |

## Editor

| Action | Default | Function |
|---|---|---|
| `toggle_edit` | `F2` | Enter/leave edit mode |
| `edit_undo` | `Ctrl+Z` | Undo |
| `edit_redo` | `Ctrl+Y` | Redo |
| `edit_subdivide` | `G` | Cycle surface effect (default game) |
| `edit_paint` | `T` | Cycle cover |
| `edit_face_mode` | `F` | Hold: push/pull face |
| `edit_corner_mode` | `R` | Hold: push/pull corner |
| `palette_1` … `palette_8` | `1` … `8` | Palette slots (sculpt mode) / hotbar slots 1–8 |
| `palette_9` | `9` | Hotbar slot 9 |

## Building & inventory

| Action | Default | Function |
|---|---|---|
| `toggle_inventory` | `I` | Open/close inventory and character window |
| `toggle_crafting` | `K` | Open/close Crafting window (bundled game, `Scripts/main.lua`) |
| `toggle_progression` | `P` | Open/close Progression window (bundled game, `Scripts/main.lua`) |
| `toggle_build` | `B` | Open/close Build Library |
| `build_rotate` | `Q` | Rotate active build preview 90° |
| `build_place` | `MouseLeft` | Place active hotbar buildable or use an inventory item |
| `build_remove` | `MouseRight` | Remove targeted grid voxel or deconstruct entity |

## Devices & wiring

| Action | Default | Function |
|---|---|---|
| `interact` | `E` | Operate looked-at device or open Code Terminal |
| `wire_toggle` | `H` | Toggle 3D wire overlay for looked-at entity's network |
| `wire_select` | `X` | Select looked-at entity as wiring source |
| `wire_connect` | `Z` | Connect/disconnect selected source to target (or open Port Picker) |

## Diagnostics

| Action | Default | Function |
|---|---|---|
| `toggle_hud` | `F1` | Developer HUD |
| `toggle_debug_renderer` | `F10` | Cycle debug render stages: wireframe, leaf depth, leaf boundaries, region boundaries, chunk boundaries, all |
| `lod_override` | `F7` | Cycle fixed render quality: normal bands → raw → Q1 → Q2 → Q4 → tess 0.5× → combined |
| `lod_toggle` | `F8` | Toggle distance-based render LOD |
| `view_dist_down` | `[` | Decrease render distance |
| `view_dist_up` | `]` | Increase render distance |

**F4** toggles the chunk lifecycle overlay directly (it is not a rebindable action).

## Chord grammar

```text
W                 single key
Space             named key
F1                function key
Grave             named key (the ` key)
Ctrl+Z            modifier + key
Ctrl+Shift+M      several modifiers
Shift+MouseLeft   modifier + mouse
MouseMiddle       mouse button
```

Modifiers: `Ctrl` (or `Control`), `Shift`, `Alt`.
Keys: Raylib `KeyboardKey` names, case-insensitive, plus single characters
(`1`, `[`, `]`, `-`, `=`, `,`, `.`, `/`, `\`, `;`, `'`, `` ` ``).
Mouse: `MouseLeft`, `MouseRight`, `MouseMiddle`, `MouseSide`, `MouseExtra` (and
`Mouse0..Mouse5` aliases).
Wheel: `MouseWheelUp`, `MouseWheelDown` (modifier combinations supported, e.g. `Ctrl+MouseWheelUp`).

## Adding actions

Any name is valid. To make it usable from Lua:

```toml
[keybindings]
sonar = "Q"
```

```lua
Input.RegisterPressAction("sonar", function()
  print("ping")
  return true
end)
```

Or bind entirely from Lua:

```lua
Input.RegisterBinding("sonar", "Q")
Input.BindKeyPress("F5", function() print("F5") end)
```

## Priority and claiming

Press/hold/release handlers have priorities. Higher runs first. Returning `true` claims
the input: the remaining handlers for that action are skipped, and so is any other action
bound to the same chord.

## Suppression and window toggles

While any token is claimed on the `Input.Suppress` gate, `KeyBindingManager.Update()`
still runs — pause is the only hard stop. Handlers registered as *suppressible* (the
default) are skipped and claim nothing, and the player controller stops reading input.
Handlers that must keep working under a claim opt out per handler:

```lua
Input.RegisterPressAction("toggle_build", function()
  -- ... open or close the Build Library
  return true
end, 50, { suppressible = false })
```

The bundled window toggles all opt out (`toggle_build`, `toggle_inventory`,
`toggle_crafting`, `toggle_progression`, `toggle_console`): the Build Library and
Inventory claim the suppress gate while they are open, so their own toggles must
stay live to close them, and the console opts out so it still toggles while
another window holds the gate. Their handlers still decline while paused or while
a text field is focused (`Screen.IsTextInputActive()` in `Scripts/main.lua`).

## Contextual dismissal

`ui_dismiss` is an intent, not a pause binding. When pressed, the engine asks LunarUI to
close **one** topmost visible dismissible layer, in draw order (highest `zIndex`, nested
children above their parent). Only when no UI consumes it does the engine fall back to
pause/resume; the main menu and loading screen are intentionally non-dismissible and have
no pause fallback.

If you rebind `ui_dismiss` to a printable key (for example `J`), typing it in a focused
text field inserts the character instead of dismissing. `Ctrl`/`Alt` chords and non-text
keys such as `Escape` still dismiss while typing. A consumed mouse chord does not click
through to the window underneath and cancels pointer capture for that frame.

`UI.Window` is dismissible by default. Panels are not; a custom layer opts in with
`dismissible = true` and implements `Dismiss` returning `true` when it handled the intent.
`Close(reason)` receives `reason = "dismiss"` from this intent. `Closing` can call
`e:PreventDefault()` to veto the close; a window that vetoes still consumes the press, so
it cannot accidentally pause the game. `closeable` only controls the title-bar X.

Scripts that must own the next dismiss press (for example a rebind capture) register a
capture with `Screen.PushDismissCapture(fn, owner?)`; return `true` to consume, and call the
returned function to release. Passing the owning window makes the capture lapse automatically
when that window is hidden, destroyed, removed or the roots are cleared.

## Rebinding at runtime

```lua
Input.RegisterBinding("jump", "E")
Input.UnregisterBinding("jump")
```

`RegisterBinding` replaces the chord for that action. `engine.toml` ships the defaults; the
Settings window writes overrides to `data/user.toml`, which takes precedence. Runtime changes
last for the session.

## Conflict notes

- The optional Lua editor polls wheel/clicks only while edit mode is active, the cursor
  is locked, and the pointer is not over UI (`Screen.IsPointerOverUI()`). It registers no
  permanent key handlers, and its panel hints use `Input.GetBinding(...)`. Its `F2` (`toggle_edit`) toggle is
  gated by pause, `Input.Suppress` **and an active text input** (`isTextInputActive()`
  / `Screen.IsTextInputActive()` in `Core/WorldEditor/init.lua` — typing in a field
  must not toggle edit mode), not by the cursor lock, so holding `Alt` or latching
  `Tab` no longer blocks entering or leaving edit mode.
- `cursor_unlock` (hold Alt) unlocks the cursor while held.
- Focusing a LunarUI text field claims `ui_text_input`, which is bound to both the cursor and
  the `Input.Suppress` gates: the cursor stays free, the player controller stops reading
  input, and suppressible action handlers are skipped. Window toggles opt out, so the console
  still toggles while its command field is focused, and `ui_dismiss` closes the topmost window
  even when the log pane rather than the command field owns focus. The console also holds the
  suppress gate while open, so gameplay actions stay off even when its log pane has focus.
- Two actions configured on the same chord can conflict: a poller and a handler can both react
  to one press, while a handler claiming the chord can prevent another handler from running.
  The engine logs a keybinding-conflict warning when it applies the settings; rebind one action.
