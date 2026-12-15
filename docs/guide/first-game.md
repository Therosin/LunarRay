---
title: Your first game
description: A step-by-step tour of init.lua and main.lua — the two files that turn the engine into your game.
---

# Your first game

A LunarRay "game" starts as **two files**, and they run at different moments:

- **`Scripts/init.lua`** runs first, before any world exists. It defines the
  menu/loading hooks and returns a table describing the game and world you want.
- **`Scripts/main.lua`** runs later, in the **same shared Lua environment**, once a world
  has loaded from the Main Menu. Its global `OnInitAllLoaded()` is where you start your
  systems, HUDs and commands; the engine then calls the global `OnWorldReady(worldId)`
  once the starting terrain has streamed in.

::: warning Start from the shipped files — don't replace `init.lua` wholesale
The shipped `init.lua` wires up the Main Menu and loading screen
(`OnInitPreloaded` → `MainMenu.Show`, plus `OnGameStateChanged`, `OnLoadProgress` and
`OnReturnToMenu`). If you replace the whole file with just a settings table, those hooks
are gone: no menu, no loading progress, no return-to-menu. Edit the returned table (and
the globals) in place instead — see the examples below.
:::

## The smallest possible game

Edit the returned table in `Scripts/init.lua` — keep the shipped globals — and add your
"world ready" print to `Scripts/main.lua`:

```lua
-- Scripts/init.lua (edit the returned table; keep the globals above it)
return {
  game = { title = "My Moon Game" },
  world = {
    seed = 42,
    height = 192,
    spawn = { x = 0, z = 0 },
  },
}
```

```lua
-- Scripts/main.lua
function OnWorldReady(worldId)
  print("Hello from my game!")
end
```

Restart the engine. You get the Main Menu first (the shipped file sets
`defer_world_load = true`); choose a world, press **Play**, and once terrain has streamed
in, `main.lua` runs and the message appears in the log/console.

::: tip You do not need to return anything
A boot script that returns `nil` is valid. The engine keeps the defaults from
`engine.toml`. Returning a table only overrides the keys you set.
:::

## Every boot field

These are exactly the keys `init.lua`'s returned table may set (parsed by
`core/GameBootConfig.cs`). Anything else in the table is ignored by the boot parser —
put your own keys in Lua globals or modules instead.

```lua
return {
  -- Top level
  defer_world_load = true,    -- true = show the Main Menu first (shipped default)

  game = {
    -- Window title (also settable in engine.toml [window].title)
    title = "My Moon Game",

    -- Which Lua file controls the player, inside the scripts VFS
    player_script = "Core/Player.lua",

    -- Which Lua file runs after a world loads, inside the scripts VFS.
    -- Default "main.lua"; its OnInitAllLoaded() starts your systems.
    main_script = "main.lua",

    -- Same switch, nested under game: true = Main Menu before any world loads
    defer_world_load = true,
  },

  world = {
    -- Saved-world folder id under <data_dir>/worlds/<id>
    id = "default",

    -- Deterministic generation seed
    seed = 1337,

    -- Chunk subdivision: 2..6. 4 = 16×16×16 cells of 1 unit.
    -- Higher = finer terrain and more chunks.
    chunk_depth = 4,

    -- World height in blocks. Clamped to 128..512 and rounded up to the
    -- chunk resolution. `world_height` is accepted as an alias.
    -- Omit to inherit engine.toml [world].world_height.
    height = 256,
    -- world_height = 256,          -- alias for height

    -- Sea level in blocks. Omit for floor(height / 3).
    -- sea_level = 85,

    -- Macro biome scale in world units (64..1024)
    biome_region_size = 256,

    -- true = organic warped borders, false = square region grid.
    -- `organic_biome_blending` is accepted as an alias.
    organic_biomes = true,

    -- Omit or leave empty to auto-discover every YAML in Assets/World/Biomes/
    -- biomes = { "Plains", "Highlands", "Islands" },

    -- Where the player starts (y is sampled from the terrain)
    spawn = { x = 24, z = 24 },
  },

  -- Optional: runs once VFS/window/audio/screen are ready, before any world
  -- loads. The shipped init.lua instead defines the global OnInitPreloaded()
  -- (which shows the Main Menu) — do one or the other, not both by accident.
  on_init_preloaded = function()
    -- ...pre-world setup...
  end,
}
```

| Field | Where | Meaning |
|---|---|---|
| `defer_world_load` | top level or `game.` | `true` defers world loading to the Main Menu / `Game.LoadWorld(...)` instead of loading immediately at boot |
| `game.title` | `game` | Window title, applied before the window is created |
| `game.player_script` | `game` | Player controller script in the scripts VFS (default inherits `[controls] player_script`) |
| `game.main_script` | `game` | Script executed after a world loads, in the shared environment (default `"main.lua"`) |
| `world.id` | `world` | World id / save folder name (default `"default"`) |
| `world.seed` | `world` | Deterministic generation seed |
| `world.chunk_depth` | `world` | 2–6; `4` = 16×16×16 chunks |
| `world.height` / `world.world_height` | `world` | World height, clamped 128–512, rounded up to chunk resolution |
| `world.sea_level` | `world` | Sea level; defaults to `floor(height / 3)` |
| `world.biome_region_size` | `world` | Macro biome scale in world units (64–1024) |
| `world.organic_biomes` / `world.organic_biome_blending` | `world` | `true` = warped organic borders, `false` = square region grid |
| `world.biomes` | `world` | Biome ids to use; omit/empty to auto-discover `Assets/World/Biomes/*.yml` |
| `world.spawn` | `world` | `spawn.x` / `spawn.z`; `y` is sampled from terrain |
| `on_init_preloaded` | top level | Optional function (or the `OnInitPreloaded()` global) fired once, pre-world |

::: warning Height and chunk depth interact
World height is rounded up to a multiple of the chunk resolution (`2^chunk_depth`).
A requested height of `200` with `chunk_depth = 4` becomes `208`. Sea level defaults to
one third of the final height.
:::

## The globals `init.lua` defines (keep these)

`init.lua` and `main.lua` share one global environment, so globals you define in
`init.lua` are visible in `main.lua`. The engine calls these globals when they exist —
the shipped `init.lua` defines all of them:

| Global | Called when | Shipped behaviour |
|---|---|---|
| `OnInitPreloaded()` | Once VFS, window, audio, `Screen`, `Settings` and `Game` are ready; **no world loaded yet** | `MainMenu.Show()` |
| `OnGameStateChanged(state)` | Game state changes (`"loading"`, `"playing"`, `"paused"`, `"menu"`) | Shows/hides Main Menu and Loading Screen |
| `OnLoadProgress(stage, progress, detail)` | During deferred loading / warmup (`progress` in `[0, 1]`) | `LoadingScreen.SetProgress(...)` |
| `OnWorldReady(worldId)` | Player chunk + starting ring streamed and uploaded | (empty in shipped file — your hook for "in a loaded world") |
| `OnReturnToMenu()` | `Game.ReturnToMenu()` unloads the world | `OnGameStateChanged("menu")` |
| `OnInitAllLoaded()` | Defined in **`main.lua`**; after `main.lua` executes, once world/content/player exist | Loads Commands, Core systems and HUDs (see below) |
| `OnWorldUnloading()` | Defined in `main.lua`; when returning to the menu | Tears down HUDs/systems |

Note there is **no boot-table `on_world_ready` field** — the parser ignores unknown keys,
so a table entry by that name never runs. "World ready" code goes in the global
`OnWorldReady(worldId)` (defined in either file) for terrain-streamed events, and in
`OnInitAllLoaded()` (in `main.lua`) for system start-up.

## Splitting your game into modules

`require()` resolves against the scripts folder, so a normal folder layout works:

```text
Scripts/
├─ init.lua
├─ main.lua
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

Load it when systems start — in `main.lua`, inside `OnInitAllLoaded()`:

```lua
-- Scripts/main.lua
local Rules = require("MyGame.rules")

local previousOnInitAllLoaded = OnInitAllLoaded -- nil in a fresh main.lua

function OnInitAllLoaded()
  if previousOnInitAllLoaded then previousOnInitAllLoaded() end
  Rules.on_spawn()
end
```

Simplify: if `main.lua` is yours to edit (copy the shipped one first), just add your
`require` and calls inside its existing `OnInitAllLoaded()` body. Modules are cached:
`require` runs a file once. Use `Script.ReloadScript` or the console command
`reload MyGame/rules.lua` to re-run a single file after editing.

## Adding the built-in console

The engine's console is not mandatory — it is Lua. In the shipped game it is loaded by
`main.lua`'s `OnInitAllLoaded()` (the same place the Commands folder and Core systems
load). If you write your own `main.lua`, load it there:

```lua
-- Scripts/main.lua — inside OnInitAllLoaded()
local result = Script.LoadScriptFolder("Commands")
print(string.format("Loaded %d command(s)", result.count or 0))
require("GUI.Console").Init({ visible = false })
```

Press <kbd>&#96;</kbd> to open it, type `help`, and you have a working developer console.
If you removed those lines from `main.lua`, the <kbd>&#96;</kbd> key does nothing — see
[Troubleshooting](/guide/troubleshooting).

## Changing the title at runtime

`game.title` is applied before the window is created, so use it for the startup title:

```lua
return { game = { title = "Moonfall — a LunarRay game" } }
```

Window titles are not exposed to Lua later, so startup is the time to set it. (The
Main Menu also has its own hard-coded "LUNARRAY" heading in
`Scripts/GUI/MainMenu/init.lua` — edit that file if you want your game's name there.)

## A checklist for a real game

1. **Name it** — set `game.title` in `init.lua`; rename the Main Menu heading in
   `Scripts/GUI/MainMenu/init.lua` if you want it on the menu too.
2. **Pin its world** — `world.id`, seed, height, chunk depth and spawn in `init.lua`.
3. **Choose its palette** — which biomes are allowed (`world.biomes`), which blocks exist.
4. **Define its rules** — health, resources, progression, in `Scripts/Core/` modules,
   started from `main.lua`'s `OnInitAllLoaded()`. See [Gameplay systems](/lua/gameplay-systems)
   for the shipped Core modules you can build on.
5. **Own the feel** — edit `Scripts/Core/Player.lua` (or point `game.player_script` elsewhere).
6. **Give it an interface** — HUD via `Screen.Draw`, windows via LunarUI, screens under
   `Scripts/GUI/`.
7. **Add commands** — developer tools for yourself, gameplay shortcuts for players
   (`Scripts/Commands/`).
8. **Build its places** — use the editor; content is data, so it ships with your folder.

Next: [play and controls](/guide/controls), or jump to [the in-game editor](/guide/editor).
