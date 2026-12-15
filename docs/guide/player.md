---
title: Your player controller
description: Replace or tune the Lua script that owns movement, jumping, swimming and flight.
---

# Your player controller

The player is an engine entity with collision and fluid sensors. **All movement logic
lives in Lua.** That makes the controller fully editable without rebuilding anything.

```toml
# engine.toml
[controls]
player_script = "Core/Player.lua"   # path inside Scripts/
```

…or override it per game in `init.lua`:

```lua
return { game = { player_script = "MyGame/player.lua" } }
```

## Lifecycle hooks

```lua
function on_init(player)
  -- runs once, after the player exists
end

function on_update(player, input, dt)
  -- runs once per fixed movement step on the main thread
end
```

`dt` is one fixed simulation step (see `[runtime] movement_tick_hz`), not the
render frame time. The same controller runs on the authoritative server in
multiplayer, so movement must be deterministic with respect to its inputs and
`dt`. Use the `input` snapshot for shared movement decisions. The graphical
client's [`Input` action API](/lua/input) is not bound on the dedicated server,
and extra actions are not included in movement commands or replay snapshots.
It is suitable for client-only UI or effects, not authoritative movement.
Adding a new authoritative movement action requires engine and networking support.

## Controller state hooks

Reconciliation replays unacknowledged inputs against authoritative state. Any
state your controller keeps between steps (jump buffers, coyote timers, toggles)
must be exposed so replay starts from the correct point:

```lua
function on_capture_state(player)
  return { coyote = coyote_timer, buffered = jump_buffer }
end

function on_restore_state(player, snapshot)
  coyote_timer = snapshot.coyote or 0.0
  jump_buffer = snapshot.buffered or 0.0
end
```

Return a fresh table of plain values. If your controller does not implement
both hooks, multiplayer reconciliation still snaps to authority but cannot
replay pending inputs; the engine logs that limitation once.

Authoritative collider height and eye height are replicated and applied before
replay, so custom controllers never have to match the bundled standing/crouching
dimensions. The restore hook also runs once when no inputs are left to replay,
so toggles such as flight intent resynchronise to the authoritative flags.

Reconciliation restores authoritative engine state and your controller snapshot,
then replays inputs the server has not acknowledged. Server steps that ran while
no input was available are already baked into the authoritative state; the client
adopts that state rather than re-simulating those gaps, so controller timers may
differ briefly across a packet gap until the next acknowledged input.

On the server, each fresh movement command supplies pre-step look angles,
`input.captured`, mouse deltas, sensitivity, and inversion to the controller.
When no new command arrives, the server retains the last captured/held state
but uses zero mouse deltas, so a look delta is never repeated. These input values
are client-provided; the server rejects non-finite values, mouse deltas outside
±32768, and sensitivity outside 0–0.02. `input.edit_mode` is always false on
the server. `input.fly_toggle_pressed` is accepted only when the server grants
flight permission. `[controls] allow_client_flight` controls whether remote
clients may request scripted flight; it is enforced server-side and advertised
in the join response.

## The player object

| Property | Direction | Meaning |
|---|---|---|
| `x`, `y`, `z` | read/write | Feet position |
| `vx`, `vy`, `vz` | read/write | Velocity |
| `yaw`, `pitch` | read/write | Look angles (radians) |
| `radius` | read/write | Collision radius (0.12–1.5) |
| `height` | read/write | Collision height (0.5–4.0) |
| `eye_height` | read/write | Camera height above feet |
| `walk_speed` | read/write | Base speed |
| `sprint_multiplier` | read/write | Sprint factor |
| `ground_accel` | read/write | Ground acceleration rate |
| `ground_friction` | read/write | Ground friction rate |
| `air_accel` | read/write | Air acceleration rate |
| `air_wish_ratio` | read/write | Air-strafe wish-speed ratio |
| `bhop_max_speed` | read/write | Hop-momentum ceiling (multiple of run speed) |
| `bhop_forward_gain` | read/write | Forward momentum added per ground hop |
| `fly_speed` | read/write | Flight speed |
| `jump_height` | read/write | Jump apex |
| `gravity` | read/write | Downward acceleration |
| `step_height` | read/write | Auto-step-up height |
| `is_grounded` | read | Touching ground |
| `is_in_fluid` | read | Feet in fluid |
| `is_head_in_fluid` | read | Eyes in fluid |
| `submersion` | read | 0..1 depth |
| `fluid_id` | read | `"water"`, `"lava"`, … |
| `fluid_viscosity` | read | Fluid resistance |
| `fluid_damage` | read | Damage/sec of current fluid |
| `hit_wall`, `hit_ceiling` | read | Last collision sweep results |
| `is_flying`, `is_crouching`, `is_sprinting` | read/write | State flags |
| `mode_label` | read/write | HUD text (assigning empty/whitespace falls back to `"Explore"` in the C# host; the bundled controller sets `"Walking"` in `on_init`, so that is what the HUD normally shows) |
| `stamina`, `stamina_max`, `stamina_regen` | read/write | Current stamina, its cap, and regen per second — the controller owns drain/regen; `Core.Stamina` only configures and mirrors it (see below) |
| `move_speed_scale`, `jump_height_scale` | read/write | Multiplicative speed/jump-height bonuses pushed from stats (see below) |

Methods:

| Method | Purpose |
|---|---|
| `player:move_and_slide(dt, step_height?)` | Sweep velocity against the octree, with slope traversal and auto-step |
| `player:move_noclip(dx, dy, dz)` | Move without collision (fly/edit) and refresh fluid sensors |
| `player:sample_ground_y(x, z)` | Terrain surface height at a point |
| `player:snap_to_ground()` | Teleport onto the surface |
| `player:log(message)` | Write to the engine log / console |
| `player:GetStamina()` | Current stamina as simulated by this controller |
| `player:RefillStamina()` | Restore stamina to the current cap (e.g. on respawn) |
| `player:ConfigureResources(maxStamina, staminaRegen, moveSpeedScale, jumpHeightScale)` | Apply stat-driven resource configuration (called by `Core.Stamina`; throws on non-finite args) |

## Stamina & stat bonuses (`Core.Stamina` bridge)

The controller simulates stamina (drain, regen, exhaustion gating) because it must
replay identically during multiplayer reconciliation. The values it runs with come
from stats, bridged by `Scripts/Core/Stamina.lua`:

```text
Core.Stats  max_stamina, stamina_regen, move_speed, jump_height
    ──►  player:ConfigureResources(max, regen, moveScale, jumpScale)
    ──►  controller node (stamina / stamina_max / …_scale)
    ──►  authoritative mirror into Core.Vitals pool (HUD, sync, persistence)
```

- `max_stamina` ≤ 0 (or unregistered) falls back to **100**; `move_speed` and
  `jump_height` are percentages, divided by 100 (`150` → `1.5`×).
- `Core.Stamina.Sync()` re-pushes configuration to every local controller on a
  200 ms tick, and `Stamina.Refill(actor)` calls `RefillStamina()` on respawn.
- The mirror into `Core.Vitals` is **authority-only**: clients run the same
  controller locally for prediction and receive the synced pool for display.

::: warning Custom controllers must apply the scales themselves
The engine only *publishes* `move_speed_scale` / `jump_height_scale` on the player
object — it does not scale your movement math for you. If your controller never
reads them, speed/jump bonuses from equipment and progression silently have no
effect. The bundled controller multiplies its walk/swim speed by
`move_speed_scale`; for jumps, apply the scale in your takeoff speed, e.g.
`vy = sqrt(2 * gravity * jump_height * (player.jump_height_scale or 1.0))`.
Likewise, implement drain/regen against `player.stamina`, `player.stamina_max`,
and `player.stamina_regen` if you want the `Core.Stamina` bridge (and its Vitals
mirror) to work with your controller.
:::

How to verify: equip an item that raises `move_speed` in `Core.Stats`, wait a tick
for `Sync()`, and confirm `player.move_speed_scale` changed — then check your
controller actually multiplies its speed by it.

## The input snapshot

| Field | Type | Meaning |
|---|---|---|
| `forward` | -1..1 | W/S |
| `strafe` | -1..1 | D/A |
| `jump_down` | bool | Space held |
| `jump_pressed` | bool | Space pressed this simulation step |
| `crouch_down` | bool | Crouch/dive held |
| `sprint_down` | bool | Sprint held |
| `fly_toggle_pressed` | bool | Fly key pressed |
| `mouse_dx`, `mouse_dy` | px | Mouse delta this frame |
| `mouse_sensitivity` | number | From `engine.toml` |
| `invert_y` | bool | From `engine.toml` |
| `captured` | bool | Cursor is locked and gameplay input is live |
| `edit_mode` | bool | Local editor flight is active (host/singleplayer only) |

::: tip Respect `captured` and `edit_mode`
When `captured` is false (a UI window is open), ignore look input. When `edit_mode`
is true, the default controller switches to free flight. Your controller should do the
same or the editor becomes unusable.

`input.edit_mode` is deliberately false on remote multiplayer clients even while the
editor UI is active — remote clients never receive local noclip. Scripted flight is a
separate, server-authoritative permission (`[controls] allow_client_flight`). Use
`World.IsEditMode()` in graphical client UI code when you need the editor's UI mode;
it is not a shared controller API. Use `input.edit_mode` for local flight.
:::

## A minimal controller

This is a complete, playable controller. It is intentionally floaty and forgiving.

```lua
-- Scripts/MyGame/player.lua

function on_init(player)
  player.radius = 0.34
  player.height = 1.75
  player.eye_height = 1.56
  player.walk_speed = 7.0
  player.jump_height = 1.6
  player.gravity = 20.0
  player.mode_label = "Moonwalking"
  player:log("Moon controller online")
end

function on_update(player, input, dt)
  -- Look
  if input.captured then
    player.yaw = player.yaw + input.mouse_dx * input.mouse_sensitivity
    local sign = input.invert_y and 1.0 or -1.0
    player.pitch = math.max(-1.52, math.min(1.52,
      player.pitch + input.mouse_dy * input.mouse_sensitivity * sign))
  end

  -- Local edit mode and explicit fly both use noclip flight
  if input.edit_mode or player.is_flying then
    local speed = player.fly_speed
    if input.sprint_down then speed = speed * player.sprint_multiplier end

    local yaw = player.yaw
    local fx, fz = math.cos(yaw), math.sin(yaw)
    local rx, rz = -fz, fx

    local mx = fx * input.forward + rx * input.strafe
    local mz = fz * input.forward + rz * input.strafe
    local my = 0.0
    if input.jump_down then my = my + 1.0 end
    if input.crouch_down then my = my - 1.0 end

    local len = math.sqrt(mx * mx + my * my + mz * mz)
    if len > 0.0001 then
      local k = speed * dt / len
      player:move_noclip(mx * k, my * k, mz * k)
    end
    player.mode_label = "Flying"
    return
  end

  -- Ground / air movement
  local wish_x = math.cos(player.yaw) * input.forward
  local wish_z = math.sin(player.yaw) * input.forward
  local right_x = -math.sin(player.yaw) * input.strafe
  local right_z = math.cos(player.yaw) * input.strafe

  local ax = (wish_x + right_x) * player.walk_speed
  local az = (wish_z + right_z) * player.walk_speed

  -- Snappy on the ground, limited in the air
  local accel = player.is_grounded and 12.0 or 3.0
  player.vx = player.vx + (ax - player.vx) * math.min(1.0, accel * dt)
  player.vz = player.vz + (az - player.vz) * math.min(1.0, accel * dt)

  if player.is_grounded and input.jump_pressed then
    player.vy = math.sqrt(2 * player.gravity * player.jump_height)
  end
  player.vy = math.max(-40.0, player.vy - player.gravity * dt)

  player:move_and_slide(dt, player.step_height)

  player.mode_label = player.is_grounded and "Walking" or "Falling"
end
```

::: warning The minimal controller above omits the state-replay hooks
It keeps no timers between steps, so there is nothing to snapshot — but in
multiplayer, reconciliation then snaps to the authoritative state **without
replaying unacknowledged inputs** (the engine logs this limitation once; see
[Controller state hooks](#controller-state-hooks)). As soon as your controller
keeps state between steps — coyote/jump-buffer timers, a fly toggle, stamina
bookkeeping — add `on_capture_state` / `on_restore_state` returning a fresh table
of plain values, exactly as shown in that section, or prediction will visibly
stutter after every correction.
:::

## Fluids

The player exposes fluid state, so swimming can be a design choice:

```lua
function on_update(player, input, dt)
  if player.is_in_fluid then
    local drag = 1.0 / (1.0 + (player.fluid_viscosity - 1) * 0.5)
    if input.jump_down then
      player.vy = player.vy + (4.0 - player.vy) * math.min(1, 6 * dt)
    else
      player.vy = player.vy + (-2.5 * drag - player.vy) * math.min(1, 4 * dt)
    end
    player:move_and_slide(dt, player.step_height)
    player.mode_label = "Swimming"
    return
  end
  -- ... ground logic
end
```

## Tuning tips

- **Jump height** — `vy = sqrt(2 * gravity * jump_height)` is the physically correct
  launch speed. Reusing it means `jump_height` in `engine.toml` keeps working.
- **Coyote time / jump buffering** — the default controller keeps a small timer for
  both. Copy those few lines if you want forgiving platforming.
- **`move_and_slide` handles slopes** — add horizontal velocity first, then call it.
  Do not move `x/y/z` directly on the ground.
- **`move_noclip` does not collide** — use it only for flying, editing or cutscenes.
- **State** — keep per-controller state in locals/upvalues. `on_init` runs once.

Next: [HUDs & in-game windows](/guide/interface).
