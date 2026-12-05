---
title: Your first game
description: A step-by-step tour of init.lua — the file that turns the engine into your game.
---

# Your first game

A LunarRay "game" starts as one file: `Scripts/init.lua`. It runs **before** the window
and the world exist, and it returns a table describing what you want.

## The smallest possible game

```lua
-- Scripts/init.lua
return {
  game = {
    title = "My Moon Game",
  },

  world = {
    seed = 42,
    height = 192,
    spawn = { x = 0, z = 0 },
  },

  on_world_ready = function()
    print("Hello from my game!")
  end,
}
```

Restart the engine. The window title changes, the world is generated from seed `42`,
and the message appears in the log/console.

::: tip You do not need to return anything
A boot script that returns `nil` is valid. The engine keeps the defaults from
`engine.toml`. Returning a table only overrides the keys you set.
:::

## Every boot field

```lua
return {
  game = {
    -- Window title (also settable in engine.toml [window].title)
    title = "My Moon Game",

    -- Which Lua file controls the player, inside the scripts VFS
    player_script = "Core/Player.lua",
  },

  world = {
    -- Deterministic generation seed
    seed = 1337,

    -- Chunk subdivision: 2..6. 4 = 16×16×16 cells of 1 unit.
    -- Higher = finer terrain and more chunks.
    chunk_depth = 4,

    -- World height in blocks. Clamped to 128..512 and rounded up to the
    -- chunk resolution. Omit to inherit engine.toml.
    height = 256,

    -- Sea level in blocks. Omit for floor(height / 3).
    -- sea_level = 85,

    -- Macro biome scale in world units (64..1024)
    biome_region_size = 256,

    -- true = organic warped borders, false = square region grid
    organic_biomes = true,

    -- Omit or leave empty to auto-discover every YAML in Assets/World/Biomes/
    -- biomes = { "Plains", "Highlands", "Islands" },

    -- Where the player starts (y is sampled from the terrain)
    spawn = { x = 24, z = 24 },
  },

  -- Runs after the world, content, biomes and player exist.
  on_world_ready = function()
    -- Your game's opening moves go here.
  end,
}
```

::: warning Height and chunk depth interact
World height is rounded up to a multiple of the chunk resolution (`2^chunk_depth`).
A requested height of `200` with `chunk_depth = 4` becomes `208`. Sea level defaults to
one third of the final height.
:::

## Splitting your game into modules

`require()` resolves against the scripts folder, so a normal folder layout works:

```text
Scripts/
├─ init.lua
└─ MyGame/
   ├─ rules.lua
   └─ hud.lua
```

```lua
-- Scripts/MyGame/rules.lua
local Rules = {}

Rules.starting_health = 100

function Rules.on_spawn()
  print("A new delver arrives.")
end

return Rules
```

```lua
-- Scripts/init.lua
local Rules = require("MyGame.rules")

return {
  on_world_ready = function()
    Rules.on_spawn()
  end,
}
```

Modules are cached: `require` runs a file once. Use `Script.ReloadScript` or the console
command `reload MyGame/rules.lua` to re-run a single file after editing.

## Adding the built-in console

The engine's console is not mandatory — it is Lua, loaded by `init.lua`. You can drop it,
or replace it with your own UI.

```lua
on_world_ready = function()
  -- Load every self-registering command in Scripts/Commands/
  local result = Script.LoadScriptFolder("Commands")
  print(string.format("Loaded %d command(s)", result.count or 0))

  -- Build and register the console window
  require("GUI.Console").Init({ visible = false })
end,
```

Press <kbd>&#96;</kbd> to open it, type `help`, and you have a working developer console.

## Changing the title at runtime

`game.title` is applied before the window is created, so use it for the startup title:

```lua
game = { title = "Moonfall — a LunarRay game" },
```

For a title that reflects game state later, the console command `lua` can call engine
functions, but window titles are not exposed to Lua. Use `init.lua` for this.

## A checklist for a real game

1. **Name it** — set `game.title`.
2. **Pin its world** — seed, height, chunk depth and spawn.
3. **Choose its palette** — which biomes are allowed, which blocks exist.
4. **Define its rules** — health, resources, progression, in Lua modules.
5. **Own the feel** — edit `Scripts/Core/Player.lua`.
6. **Give it an interface** — HUD via `Screen.Draw`, windows via LunarUI.
7. **Add commands** — developer tools for yourself, gameplay shortcuts for players.
8. **Build its places** — use the editor; content is data, so it ships with your folder.

Next: [play and controls](/guide/controls), or jump to [the in-game editor](/guide/editor).
