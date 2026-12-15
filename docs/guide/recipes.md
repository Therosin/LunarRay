---
title: Recipes
description: Small, complete examples that combine the engine's Lua APIs.
---

# Recipes

Each recipe is self-contained. Put it in a file under `Scripts/` and `require` it from
`main.lua`'s `OnInitAllLoaded()` (where the shipped game loads Commands, Core systems
and HUDs), or paste the logic into that function. A module you `require` there runs once
per world load — its top-level code (timers, observers, `Screen.OnDraw` hooks) starts
working right away, in the loaded world.

```lua
-- Scripts/main.lua — inside OnInitAllLoaded() (shipped: loads Commands/Core/HUDs)
local Night = require("MyGame.night")      -- e.g. the day/night tint below
```

::: tip Why not `init.lua`?
`init.lua` runs **before** any world exists (its job is the boot table and the
Main Menu/loading globals), so world-dependent recipe code placed there can't see the
player/world yet. Some recipes below (the double jump) belong in the player controller
instead — each recipe says where it goes. See [Your first game](/guide/first-game) for
the two-file boot model.
:::

## A day/night tint

This cycles a cold tint across four base materials. For actual time of day, sun and
sky controls, use the [Atmosphere API](/lua/atmosphere).

```lua
-- Scripts/MyGame/night.lua
local Materials = { "grass", "dirt", "stone", "sand" }
local phase = 0.0

local function apply(r, g, b)
  for i = 1, #Materials do
    World.SetMaterialTint(Materials[i], r, g, b)
  end
end

Tasks.set_interval(function()
  phase = (phase + 0.04) % (math.pi * 2)
  -- 0.65..1.0 brightness, biased blue
  local lum = 0.82 + 0.18 * math.sin(phase)
  apply(
    math.floor(255 * lum * 0.86),
    math.floor(255 * lum * 0.92),
    math.floor(255 * math.min(1.0, lum * 1.08))
  )
end, 250)

return {
  clear = function()
    for i = 1, #Materials do World.ClearMaterialTint(Materials[i]) end
  end
}
```

::: tip Keep the call cheap
`SetMaterialTint` updates vertex colours, so tint on a timer — not every frame.
:::

## "You have entered the water"

Condition observers turn predicates into edges. This reacts once per entry.

```lua
Conditions.Observe("in_water", function()
  return Player ~= nil and Player.is_in_fluid
end)

Conditions.On("in_water:Enter", function()
  print("The tide closes over you.")
end)

Conditions.On("in_water:Exit", function()
  print("You break the surface.")
end)
```

Sampling defaults to every 250 ms. Change it with
`Conditions.SetInterval(100)` or create a dedicated observer:

```lua
local fast = Conditions.Create(50)
fast:Observe("drowning_risk", function()
  return Player.is_head_in_fluid and Player.fluid_damage > 0
end)
fast:On("drowning_risk:Enter", function() print("This fluid burns.") end)
```

## A one-time blessing

`GameKeys` are persistent named values with a lifecycle. `Consume()` spends one exactly
once, even if several scripts race for it.

```lua
local blessing = GameKeys.Create("moon_blessing", { jumps = 2 },
  { description = "One-time double-jump gift" })

Conditions.Observe("at_high_altitude", function()
  return Player.y > World.GetSeaLevel() + 60
end)

Conditions.On("at_high_altitude:Enter", function()
  local ok, payload = blessing:Consume()
  if ok then
    local jumps = tonumber(payload.jumps) or 1
    Player.jump_height = Player.jump_height * jumps
    print("The moon grants you " .. jumps .. " jumps.")
  end
end)
```

Read later without reviving it:

```lua
local key = GameKeys.Get("moon_blessing")
if key and key:IsConsumed() then
  print("The blessing is spent.")
end
```

## A player-presence gate

Tokens are reference-counted leases. This one enables a "meditation" mode while any
script holds it, and works no matter how many systems claim it.

```lua
local calm = Tokens.Create("calm", { description = "Meditation / photo mode" })
local claim = nil

local function meditate(on)
  if on then
    if not claim then
      claim = calm:Acquire({ owner = "PhotoMode", reason = "toggle" })
    end
  elseif claim then
    claim()      -- release this script's claim
    claim = nil
  end
end

calm:OnChanged(function(active, count)
  print(("calm=%s claims=%d"):format(tostring(active), count))
end)
```

::: warning Store the release closure
`Acquire()` returns a `release()` function. Keep it and call it once. Calling it twice
is safe — it is idempotent — but losing it leaks the claim.
:::

## Writing a tiny save file

By default, `FS` uses the configured `[storage].data_dir` (usually `data/` next to
the executable). It is the right place for user state.

```lua
local SAVE = "moon_save.txt"

local function save(furthest)
  FS.EnsureDir("saves")
  FS.WriteAllText("saves/" .. SAVE, string.format("%d\n", furthest))
end

local function load()
  if not FS.Exists("saves/" .. SAVE) then return 0 end
  return tonumber(FS.ReadAllText("saves/" .. SAVE)) or 0
end

local furthest = load()

Tasks.set_interval(function()
  local y = math.floor(Player.y)
  if y > furthest then
    furthest = y
    save(furthest)
  end
end, 5000)

print("Best altitude: " .. furthest)
```

## A double jump in the controller

Add one air jump without rewriting movement:

```lua
local air_jumps_left = 0
local MAX_AIR_JUMPS = 1

function on_init(player)
  air_jumps_left = MAX_AIR_JUMPS
end

function on_update(player, input, dt)
  if player.is_grounded then
    air_jumps_left = MAX_AIR_JUMPS
  elseif input.jump_pressed and air_jumps_left > 0 then
    player.vy = math.sqrt(2 * player.gravity * player.jump_height)
    air_jumps_left = air_jumps_left - 1
  end

  -- ... the rest of your ground/air movement ...
end
```

The engine's collision sweep is unchanged; only the launch decision is new.

::: warning Multiplayer replay limitation
This snippet defines `on_init`/`on_update` only. It deliberately omits
`on_capture_state` / `on_restore_state`, so it does **not** replay correctly for remote
players in multiplayer — see [Your player controller](/guide/player) for adding those
hooks if your game needs MP-correct double jumps. Single-player is unaffected.
:::

## A HUD that only appears in edit mode

```lua
local last = ""

Screen.OnDraw(function()
  if not World.IsEditMode() then return end
  local text = ("%.1f %.1f %.1f"):format(Player.x, Player.y, Player.z)
  if text ~= last then last = text end
  Screen.Draw.Text(last, 20, 20, 18, { r = 165, g = 180, b = 252, a = 255 })
end, true)
```

`World.IsEditMode()` follows `World.SetEditMode(active)`. The bundled editor sets it from
`Enable`/`Disable`; custom tools can drive the same flag.

## Composing conditions

`Scripts/lib/Predicates.lua` has combinators:

```lua
local P = require("lib.Predicates")

Conditions.Observe("danger", P.all(
  function() return Player.is_in_fluid end,
  function() return Player.fluid_damage > 0 end
))

Conditions.On("danger:Enter", function()
  print("Get out of the lava.")
end)
```

## A console command with a flag

```lua
local Command = require("Core.Command")
local CommandManager = require("Core.Command.Manager")

CommandManager.Register(Command {
  name = "moon",
  summary = "Set a material tint (console cheat)",
  usage = "moon <material> <r> <g> <b> [+clear]",
  run = function(ctx, args)
    local mat = args:getArg(1)
    if not mat then ctx:Error("Usage: moon <material> <r> <g> <b> [+clear]"); return end

    if args:getFlag("clear", false) then
      World.ClearMaterialTint(mat)
      ctx:Print("Cleared tint on " .. mat)
      return
    end

    local r = tonumber(args:getArg(2)) or 255
    local g = tonumber(args:getArg(3)) or 255
    local b = tonumber(args:getArg(4)) or 255
    World.SetMaterialTint(mat, r, g, b)
    ctx:Print(("Tinted %s to %d,%d,%d"):format(mat, r, g, b))
  end,
})
```

```text
moon grass 180 190 255
moon grass 0 0 0 +clear
```
