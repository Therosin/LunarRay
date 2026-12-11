---
title: Player API
description: The Lua-facing player handle and input snapshot used by the controller.
---

# Player API

`Player` is a global handle to the local player. It is bound before `on_world_ready`
and updated every frame.

```lua
print(Player.x, Player.y, Player.z)
Player.is_flying = true
```

Think of `Player` as the **collision entity**. Movement decisions belong to your
controller; the handle provides state and two movement primitives.

## Position and velocity

| Property | Unit | Access |
|---|---|---|
| `x`, `y`, `z` | world units | read/write |
| `vx`, `vy`, `vz` | units/sec | read/write |
| `yaw` | radians | read/write |
| `pitch` | radians | read/write, clamped ±1.52 |

`y` is the **feet** position. The camera sits at `y + eye_height`.

## Shape and tuning

| Property | Range | Default |
|---|---|---|
| `radius` | 0.12–1.5 | 0.34 |
| `height` | 0.5–4.0 | 1.75 |
| `eye_height` | 0.3–3.8 | 1.56 |
| `walk_speed` | 0.5–50 | from `engine.toml` |
| `sprint_multiplier` | 1–10 | from `engine.toml` |
| `fly_speed` | 1–120 | from `engine.toml` |
| `jump_height` | 0.2–12 | from `engine.toml` |
| `gravity` | 1–100 | from `engine.toml` |
| `step_height` | 0–1.5 | from `engine.toml` |

Values are clamped on write.

## State

| Property | Type | Meaning |
|---|---|---|
| `is_grounded` | bool | Standing on a surface |
| `hit_wall` | bool | Last sweep hit a wall |
| `hit_ceiling` | bool | Last sweep hit a ceiling |
| `is_in_fluid` | bool | Feet/body in fluid |
| `is_head_in_fluid` | bool | Eyes submerged |
| `submersion` | 0..1 | How deep |
| `fluid_id` | string | `water`, `lava`, … (empty when dry) |
| `fluid_viscosity` | int | Current fluid resistance |
| `fluid_damage` | number | Damage/sec of the current fluid |
| `is_flying` | bool | Flight state |
| `is_crouching` | bool | Crouch state |
| `is_sprinting` | bool | Sprint state |
| `mode_label` | string | HUD label (never empty; defaults to `Explore`) |
| `id` | string | Player id (`Player01`) |

## Methods

```lua
player:move_and_slide(dt, step_height?)
player:move_noclip(dx, dy, dz)
player:sample_ground_y(x, z)
player:snap_to_ground()
player:log(message)
```

| Method | Behaviour |
|---|---|
| `move_and_slide` | Sweeps current velocity against the octree with slope traversal and auto-step. Optional step height overrides the property for this call. |
| `move_noclip` | Moves by a delta with no collision, then refreshes fluid sensors. Use for flight/edit/cutscenes. |
| `sample_ground_y` | Terrain surface height at a point (world query, not a raycast). |
| `snap_to_ground` | Places the player on the surface at the current x/z. |
| `log` | Writes a message to the engine log and console. |

## Input snapshot

`on_update(player, input, dt)` receives:

| Field | Type | Meaning |
|---|---|---|
| `forward` | -1..1 | W/S axis |
| `strafe` | -1..1 | D/A axis |
| `jump_down` | bool | Held |
| `jump_pressed` | bool | Pressed this frame |
| `crouch_down` | bool | Held |
| `sprint_down` | bool | Held |
| `fly_toggle_pressed` | bool | Fly action pressed |
| `mouse_dx`, `mouse_dy` | pixels | Look delta |
| `mouse_sensitivity` | number | From settings |
| `invert_y` | bool | From settings |
| `captured` | bool | Gameplay input is live (cursor locked, no UI capturing) |
| `edit_mode` | bool | Local editor flight is active (host/singleplayer only) |

```lua
function on_update(player, input, dt)
  if input.captured then
    player.yaw = player.yaw + input.mouse_dx * input.mouse_sensitivity
  end

  if input.edit_mode then
    -- free flight so the local editor is usable
    return
  end
  -- ... movement
end
```

`input.edit_mode` is never set on remote multiplayer clients: they may use the editor UI,
but movement stays authoritative and non-flying. Use `World.IsEditMode()` for UI mode
gating; use `input.edit_mode` only for local free flight.

## Binding a controller

The engine resolves the player script in this order:

1. `game.player_script` returned by `init.lua`
2. `[controls].player_script` in `engine.toml`
3. `Core/Player.lua`

Both files must exist in the **scripts** VFS. The controller hooks are `on_init(player)`
and `on_update(player, input, dt)`; see [Your player controller](/guide/player) for a
full example.

::: warning The engine does not move the player for you
There is no built-in walking code to fall back on. If your `on_update` returns without
calling a movement primitive, the player does not move. The default
`Scripts/Core/Player.lua` is the reference implementation.
:::
