---
title: Timers
description: One-shot, repeating and per-frame Lua callbacks, and how they reach the main thread.
---

# Timers

`Tasks` schedules Lua callbacks. All callbacks are marshalled to the **main thread**
before they run, so it is safe to touch `Player`, `World` and UI.

```lua
local id = Tasks.set_timeout(function()
  print("one second later")
end, 1000)

Tasks.set_interval(function()
  print("every two seconds")
end, 2000)

Tasks.on_frame(function(dt)
  -- every frame; dt is seconds
end)
```

## API

| Call | Returns | Notes |
|---|---|---|
| `Tasks.set_timeout(fn, ms)` | id | One-shot; `ms < 1` is clamped to 1 ms |
| `Tasks.set_interval(fn, ms)` | id | Repeating; `ms < 1` is clamped to 1 ms |
| `Tasks.on_frame(fn(dt))` | id | Runs each scheduler tick, `dt` in seconds |
| `Tasks.cancel(id)` | — | Cancels a timer or frame task |

Invalid callbacks (not functions) return `0` and do nothing.

## Timing characteristics

- `set_timeout` / `set_interval` fire from the task scheduler thread, then **post** the
  Lua call to the main thread. The callback runs at the next main-loop drain, so it can
  be one frame late.
- `on_frame` is also posted; it runs once per scheduler tick with the elapsed time since
  the previous tick.
- Timers are wall-clock based (`DateTime.UtcNow` for intervals), not simulation time.
- All timers stop at shutdown.

Do not treat these as a fixed-step simulation clock. For simulation, use the `dt` passed
to your controller or `on_frame`, and accumulate it yourself.

## Error handling

Exceptions inside `Tasks` callbacks are caught and **discarded** (not logged). That
keeps a broken timer from killing the loop, but it also hides mistakes. While
developing, wrap risky code:

```lua
Tasks.set_interval(function()
  local ok, err = pcall(function()
    -- your code
  end)
  if not ok then print("[timer] " .. tostring(err)) end
end, 1000)
```

## Cancelling

```lua
local id = Tasks.set_interval(tick, 500)

Tasks.set_timeout(function()
  Tasks.cancel(id)
end, 5000)
```

`set_timeout` ids can be cancelled too, before they fire. Ids are re-used across the
process lifetime only after a restart; store the id you were given.

**Per-VM ownership:** each Lua VM (the main game VM, a dedicated-server VM) owns its own
task registry. `Tasks.cancel(id)` only cancels tasks created by the *calling* VM — ids from
another VM are ignored — and disposing/reloading a VM cancels all of its pending tasks,
including callbacks already queued for the main thread. Store-and-cancel is therefore safe
across hot-reloads, but do not assume an id minted in one VM means anything in another.

## Patterns

### Delayed start

The world exists at `OnWorldReady`, but streaming beyond the spawn target may still be warming up:

```lua
Tasks.set_timeout(function()
  print(("warm: %d chunks"):format(World.GetActiveChunkCount()))
end, 1500)
```

### Throttled sampling

```lua
local acc = 0
Tasks.on_frame(function(dt)
  acc = acc + dt
  if acc < 0.5 then return end
  acc = 0
  -- expensive check twice a second
end)
```

### Cooldown

```lua
local ready_at = 0

local function try_use(now)
  if now < ready_at then return false end
  ready_at = now + 2.0
  return true
end
```

## Timers vs. conditions vs. draw hooks

| Need | Tool |
|---|---|
| "Do this in 2 seconds" | `Tasks.set_timeout` |
| "Poll this every N ms" | `Tasks.set_interval` |
| "Every render frame, with dt" | `Tasks.on_frame` |
| "Every fixed movement step, with dt" | the player controller's `on_update` |
| "Draw every frame" | `Screen.OnDraw` |
| "React when a boolean flips" | `Conditions` |
