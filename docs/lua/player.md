---
title: Player API
description: The Lua-facing player handle and input snapshot used by the controller.
---

# Player API

`Player` is a global handle to the local player. It is bound before `OnWorldReady`
(available from `OnInitAllLoaded` onward) and reflects the simulation state; movement
advances in fixed steps rather than once per render frame.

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
| `ground_accel` | 1–40 | from `engine.toml` |
| `ground_friction` | 0–30 | from `engine.toml` |
| `air_accel` | 0–40 | from `engine.toml` |
| `air_wish_ratio` | 0.05–1 | from `engine.toml` |
| `bhop_max_speed` | 1–4 | from `engine.toml` |
| `bhop_forward_gain` | 0–0.2 | from `engine.toml` |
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
| `mode_label` | string | HUD label (never empty — assigning blank falls back to `Explore`; the bundled `Core/Player.lua` controller overwrites it every step, e.g. `Walking`, `Standing`) |
| `id` | string | Player id (`Player01`) |

## Stamina & resource scales

Controller-owned gameplay resources, mirrored by `Core.Stamina` from `Core.Stats` (the
bundled module calls `ConfigureResources` so stat bonuses reach the controller — and, on a
dedicated server, the authoritative player handle):

| Property | Range (clamped on write) | Meaning |
|---|---|---|
| `stamina` | 0..`stamina_max` | Current stamina |
| `stamina_max` | 1–10000 | Stamina cap (lowering it clamps current stamina) |
| `stamina_regen` | 0–1000 | Stamina regenerated per second |
| `move_speed_scale` | 0.1–10 | Multiplier on move speed |
| `jump_height_scale` | 0.1–10 | Multiplier on jump height |

```lua
player:GetStamina()                 -- -> number, current stamina (same as player.stamina)
player:RefillStamina()              -- restore stamina to its cap (respawn)
player:ConfigureResources(maxStamina, staminaRegen, moveSpeedScale, jumpHeightScale)
```

Non-finite values are ignored (properties) or throw (`ConfigureResources`). The default
`Scripts/Core/Player.lua` controller is the reference consumer: hold sprint to run (draining
stamina), tap-and-release sprint within the tap window to lunge. Your own subclass of
behaviour should read/write these properties rather than inventing parallel counters, so
client prediction and server authority stay in sync.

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

`on_update(player, input, dt)` receives the snapshot below. Use it for shared
movement logic: the graphical client's [`Input` action API](/lua/input) is not
bound on the dedicated server, and extra actions are not transmitted or replayed
as movement input. Client-only UI and effects may use that API; a new
authoritative movement action requires engine and networking support.

| Field | Type | Meaning |
|---|---|---|
| `forward` | -1..1 | W/S axis |
| `strafe` | -1..1 | D/A axis |
| `jump_down` | bool | Held |
| `jump_pressed` | bool | Pressed this simulation step (edge; survives until consumed) |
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
but editor noclip stays local-only. Remote scripted flight is separate and requires the
server's `[controls] allow_client_flight`. Use `World.IsEditMode()` in graphical
client UI code for UI mode gating, not in a shared controller; use
`input.edit_mode` for local free flight.

`dt` is a fixed simulation step (`[runtime] movement_tick_hz`), shared by client prediction
and server authority. A fresh server command supplies pre-step look angles and the
client's `captured`, mouse deltas, sensitivity and inversion. On held-input steps
without a new command, captured state is retained but mouse deltas are zero. The
server rejects non-finite look values, mouse deltas outside ±32768 and sensitivity
outside 0–0.02. These fields are client-provided; `edit_mode` remains false on the
server. The server accepts
`fly_toggle_pressed` only when `[controls] allow_client_flight` grants remote flight.
Authoritative simulation runs every fixed step even when no new input command has arrived;
missing commands continue the last held input (or neutral input once stale).

## Replay state hooks

Multiplayer reconciliation replays unacknowledged inputs through the controller. Expose any
state your controller carries between steps:

```lua
function on_capture_state(player)
  return { coyote = coyote_timer, buffer = jump_buffer }
end

function on_restore_state(player, snapshot)
  coyote_timer = snapshot.coyote or 0.0
  jump_buffer = snapshot.buffer or 0.0
end
```

Return a fresh table of plain values. Without both hooks the client still snaps to
authoritative state, but pending inputs cannot be replayed and the engine logs that
limitation once.

Authoritative collider height and eye height are part of the replicated state and are
applied before replay. The restore hook also runs once when no inputs are pending, so
controller intent such as a flight toggle resynchronises to authoritative flags.

## Binding a controller

The engine resolves the player script in this order:

1. `game.player_script` returned by `init.lua`
2. `[controls].player_script` in `engine.toml`
3. `Core/Player.lua`

Both files must exist in the **scripts** VFS. The controller hooks are `on_init(player)`,
`on_update(player, input, dt)` once per fixed movement step, and the optional
`on_capture_state` / `on_restore_state` pair above. See
[Your player controller](/guide/player) for a full example. The server loads the same
script from its own `scripts` VFS; if it cannot, it logs a warning and uses a simplified
engine fallback.

::: warning The engine does not move the player for you
There is no built-in walking code used while your controller is loaded. If your `on_update`
returns without calling a movement primitive, the player does not move. The default
`Scripts/Core/Player.lua` is the reference implementation. The dedicated server's fallback
model is only selected when the configured controller cannot be loaded.
:::
