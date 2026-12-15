---
title: What is LunarRay?
description: LunarRay is a Lua-powered octree world engine — the toolkit you use to build your own game.
---

# What is LunarRay?

LunarRay is **an engine for making games**, not a game you play. It ships with a world,
a player and a lot of knobs. What it does *not* ship with is your game — that part is
yours, and it is written mostly in **Lua** and **YAML**.

::: tip One sentence
Fly around an endless block world, sculpt it with in-game tools, then script the rules,
interface and behaviour in Lua.
:::

## Engine vs. game

| The engine gives you | You bring |
|---|---|
| Streamed octree terrain, collision, fluids | The world's rules and progression |
| Biomes, templates, stamps, materials | The biomes *your* world uses |
| A first-person player with Lua movement | The movement feel you want |
| Block/resource/cover/effect content types | The blocks your game is made of |
| Lua scripting, UI, console, input, timers | Menus, HUD, commands and gameplay |
| An optional Lua terrain editor | The places worth building |

Nothing is compiled to add content. A block is a YAML file. A game rule is a Lua file.
A biome is a YAML file. The only C# you touch is the engine's own internals — and only
if you choose to contribute there.

## The three layers

```text
package/
├─ engine.toml         settings: window, rendering, controls, world, simulation, …
├─ Scripts/            your game's Lua — boot, player, UI, commands
│  ├─ init.lua         boot: returns settings; defines OnInitPreloaded/menu hooks
│  ├─ main.lua         runs after a world loads: OnInitAllLoaded() starts systems/HUDs
│  ├─ Server/main.lua  dedicated-server entry point (same Core systems, server-side)
│  ├─ Core/            player, session, inventory, crafting, devices, build, editor, …
│  ├─ GUI/             MainMenu, LoadingScreen, Console, HUDs, windows, components
│  ├─ Commands/        self-registering console commands
│  ├─ Content/         block scripts (Water, Lava)
│  └─ lib/             LunarUI, argument parsing, helpers
└─ Assets/             your game's data — no code
   ├─ Blocks/          solid, cutout and fluid blocks
   ├─ Covers/          grass, snow, dry grass (surface layers)
   ├─ Resources/       ore veins inside blocks
   ├─ Effects/         surface effects (cracks, wetness)
   ├─ Prefabs/         voxel stamps, entity and grid prefabs
   ├─ Characters/      character models + Prefabs/ (NPCs with animation/clothing/equipment/AI)
   ├─ Animations/Characters/  skeletal animation clips for characters
   ├─ Clothing/, Objects/    clothing meshes, equipment and prop models
   ├─ AI/              Situations/ and Dialogue/ catalogues
   ├─ Audio/, Textures/      sounds; block/cover/fluid/foliage/UI textures & atlases
   └─ World/
      ├─ Biomes/       biome rules + macro symbol maps
      ├─ Templates/    32×32 authored terrain fragments
      └─ Stamps/       heightfield images blended into terrain
```

## How a session starts

Boot is a **two-file model** — `init.lua` before a world exists, `main.lua` after one
loads. They share one Lua environment, so globals defined in `init.lua` are still there
when `main.lua` runs.

```mermaid
flowchart LR
  A[engine.toml] --> B[Scripts/init.lua<br/>returns boot table]
  B --> C[OnInitPreloaded<br/>Main Menu shown]
  C --> D[You pick a world<br/>Play / New World]
  D --> E[World generated<br/>+ streamed]
  E --> F[Scripts/main.lua<br/>OnInitAllLoaded]
  F --> G[Console, HUD, commands<br/>OnWorldReady]
  G --> H[Game loop]
```

1. `engine.toml` supplies defaults.
2. `Scripts/init.lua` runs first, in the shared global Lua environment. It may `require()`
   modules, defines the menu/loading globals (`OnInitPreloaded`, `OnGameStateChanged`,
   `OnLoadProgress`, `OnWorldReady(worldId)`, `OnReturnToMenu`), and returns a table of
   overrides. The shipped file sets `defer_world_load = true`, so the engine fires
   `OnInitPreloaded()` — which shows the **Main Menu** — instead of loading a world
   immediately.
3. From the Main Menu you enter a world name/seed and choose **Play / Continue World** or
   **New World (Reset Save)**. The world is generated from biomes, templates and stamps
   and streams in around the spawn.
4. Once a world has loaded, the engine executes `Scripts/main.lua`
   (`game.main_script`, default `"main.lua"`) **in the same shared environment** and then
   calls the global `OnInitAllLoaded()`. That is where the built-in game loads
   `Scripts/Commands/`, initialises the Core gameplay systems and builds the HUDs/console.
5. After the spawn chunk and starting ring have streamed in, the engine calls the global
   `OnWorldReady(worldId)`. Then the loop runs: Lua player controller, input, timers, UI,
   world streaming.

::: warning Don't replace `init.lua` wholesale
Replacing `Scripts/init.lua` with a minimal settings-only file deletes the Main Menu and
loading-screen hooks (`OnInitPreloaded` → `MainMenu.Show`, `OnGameStateChanged`,
`OnLoadProgress`, `OnReturnToMenu`). Edit the shipped file's returned table instead, and
keep its globals — or re-define them yourself. See [Your first game](/guide/first-game).
:::

## Two ways to read this site

- **[Guide](/guide/)** — task-oriented, example-first, written for non-programmers.
  Start at [Install & run](/guide/install).
- **[Lua](/lua/)** — the scripting surface with exact signatures.
  Start at [Lua overview](/lua/) — including [Gameplay systems](/lua/gameplay-systems)
  for the bundled Core modules, [Animation](/lua/animation) and
  [Equipment & clothing](/lua/equipment) for characters.
- **World generation** — authoring biomes and terrain within the guide. Start at the [world overview](/world/).
- **Reference** — every setting and key. Start at [engine.toml](/reference/engine-toml).
- **Engine (contributors)** — C# architecture and internals.
  Start at [Architecture](/engine/architecture).

## What makes it "LunarRay"?

- **Octree terrain** instead of a fixed voxel grid: blocks can be subdivided to 1/128
  of a chunk, which is what makes sculpted cliffs, overhangs and fine detail possible.
- **Hard materials, soft edges**: blocks and covers blend organically at biome borders
  while crafted blocks and ore stay crisp.
- **Lua owns gameplay**: the default player controller is a Lua script, not a C# black
  box. You can replace it without rebuilding the engine.
- **Editable while running**: the bundled Lua editor and the game share one process. The
  console can evaluate Lua and reload scripts live.

Next: [install it and take a walk](/guide/install).
