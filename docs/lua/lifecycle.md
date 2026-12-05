---
title: Boot & lifecycle
description: The exact order of startup, what init.lua can override, and how to hot-reload scripts.
---

# Boot & lifecycle

## Startup order

```text
engine.toml
  ↓
Lua state + bindings (FS, Assets, Tasks, Tokens, GameKeys, Conditions, Input, Screen)
  ↓
VFS mount: scripts/, assets/
  ↓
Scripts/init.lua                                ← returns overrides
  ↓
window created (title from overrides)
  ↓
world runtime (biomes, content, streamer)
  ↓
scene tree (managers, world, player, NPCs)
  ↓
player bound to the world and the Lua controller
  ↓
init.lua on_world_ready()                       ← Player and World are live
  ↓
main loop
```

`init.lua` runs **before the window exists**. That is why it can only return data — do
not try to open windows, query the player or draw there. Put that work in
`on_world_ready`.

## What `init.lua` returns

```lua
return {
  game = {
    title = "My Game",
    player_script = "Core/Player.lua",
  },

  world = {
    seed = 1337,
    chunk_depth = 4,
    height = 256,
    sea_level = 85,
    biome_region_size = 256,
    organic_biomes = true,
    biomes = {},                   -- empty = auto-discover
    spawn = { x = 24, z = 24 },
  },

  on_world_ready = function()
    -- world, content and Player are available here
  end,
}
```

Anything omitted inherits `engine.toml`. The complete field list is in
[Your first game](/guide/first-game#every-boot-field).

## The main loop

Every frame, in order:

1. Cursor/input leases resolved; gameplay keys may be suppressed by UI.
2. Player input snapshot built; Lua `on_update(player, input, dt)` runs.
3. `LuaMainThread.RunQueued()` — timer and background callbacks.
4. Scene tree update; condition observers sample.
5. Editor input and world edits.
6. 3D render.
7. HUD and `Screen.OnDraw` callbacks.
8. LunarUI roots render; input is routed to them.

Consequences:

- A timer callback never interrupts your `on_update`; it runs at step 3.
- Draw callbacks see the same frame's player position.
- Conditions sample once per configured interval, not every frame by default.

## `on_world_ready`

Runs once, after:

- the world runtime exists (`World.*` is bound),
- content is loaded (blocks, covers, resources, effects, prefabs),
- biomes are registered (`World.Biomes.GetAt` works),
- the player exists and `Player` is bound.

```lua
on_world_ready = function()
  local biome = World.Biomes.GetAt(Player.x, Player.z)
  print("Spawning in " .. biome)

  Script.LoadScriptFolder("Commands")
  require("GUI.Console").Init({ visible = false })
end,
```

::: warning Streaming is asynchronous
The world is ready, but chunks around you may still be generating. Terrain height
queries are valid; meshes may pop in for a second. Use `Tasks.set_timeout` if a system
needs a warm world.
:::

## Loading scripts

| Call | Behaviour |
|---|---|
| `require("MyGame.rules")` | Runs a module once and caches its return value |
| `Script.LoadScript("Commands/Home.lua")` | Runs a file once (cached), returns its result |
| `Script.ReloadScript("Commands/Home.lua")` | Re-runs a file and invalidates matching module caches |
| `Script.LoadScriptFolder("Commands", true)` | Re-runs every `.lua` under a folder |

`Script.LoadScriptFolder` returns:

```lua
{
  count = 3,
  loaded = { "Commands/Home.lua", ... },
  errors = { { path = "Commands/Bad.lua", error = "..." }, ... },
}
```

Loading a folder **re-executes** files rather than only loading new ones, which is what
makes `reload` work for self-registering commands.

## Path resolution

For `require` and `Script.*`, paths are relative to the **scripts** VFS root (`Scripts/`):

| You write | Resolves to |
|---|---|
| `require("lib.LunarUI")` | `lib/LunarUI.lua` |
| `require("GUI.Console")` | `GUI/Console/init.lua` |
| `Script.LoadScript("Core/Player.lua")` | `Core/Player.lua` |
| `Script.LoadScriptFolder("Commands")` | every `.lua` under `Commands/` |

A leading `scripts/` is stripped, so both `"Core/Player.lua"` and
`"scripts/Core/Player.lua"` work.

## Hot reloading

From the console:

```text
reload                         -- Scripts/Commands (default)
reload Commands/Tp.lua         -- one file
reload MyGame                  -- folder
```

From Lua:

```lua
Script.ReloadScript("MyGame/rules.lua")
local r = Script.LoadScriptFolder("MyGame", true)
print(r.count, #r.errors)
```

What hot-reloads:

- Files you explicitly reload and their `require` caches.
- Command registrations (they replace cleanly).

What does **not** hot-reload:

- `init.lua` (restart the game).
- Block/cover/resource/effect scripts (compiled at startup).
- Asset YAML (blocks, biomes, templates).
- The player controller after binding (restart or re-bind in C#).

## Error handling

A failure in `init.lua` is logged and the engine falls back to `engine.toml` defaults,
then continues starting. Errors in `on_world_ready`, timers, draw hooks and content event
handlers are caught and logged; they do not take down the process.

That makes the console the first place to look when something silently does nothing.

## Shutdown

At exit the engine stops timers, releases cursor/input claims, clears tokens, game keys,
the scene tree and the Lua VM. If your script opens a window, it should listen for the
window closing and release its own token — see
[Cursor and focus](/guide/interface#cursor-and-focus).
