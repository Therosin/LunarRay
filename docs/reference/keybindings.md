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
| `cursor_toggle` | `Tab` | Toggle the cursor latch |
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
the input and skips lower-priority handlers. This is how the console can own a key while
a UI is focused.

## Rebinding at runtime

```lua
Input.RegisterBinding("jump", "E")
Input.UnregisterBinding("jump")
```

`RegisterBinding` replaces the chord for that action. `engine.toml` is the persistent
home for bindings; runtime changes last for the session.

## Conflict notes

- The optional Lua editor polls wheel/clicks only while edit mode is active, the cursor
  is locked, and the pointer is not over UI (`Screen.IsPointerOverUI()`). It registers no
  permanent key handlers, and its panel hints use `Input.GetBinding(...)`.
- `cursor_unlock` and `cursor_toggle` are separate leases; either can unlock the cursor.
- When gameplay input is suppressed by a UI token, action handlers and player input stop.
  The console uses its focused text field's LunarUI key events to close while typing.
