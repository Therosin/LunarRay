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
├─ engine.toml         settings: window, graphics, controls, world
├─ Scripts/            your game's Lua — boot, player, UI, commands
│  ├─ init.lua         game boot: overrides + on_world_ready
│  ├─ Core/            player controller and command framework
│  ├─ GUI/             console + UI components
│  └─ lib/             LunarUI, argument parsing, helpers
└─ Assets/             your game's data — no code
   ├─ Blocks/          solid, cutout and fluid blocks
   ├─ Covers/          grass, snow, dry grass (surface layers)
   ├─ Resources/       ore veins inside blocks
   ├─ Effects/         surface effects (cracks, wetness)
   ├─ Prefabs/         small authored voxel structures
   └─ World/
      ├─ Biomes/       biome rules + macro symbol maps
      ├─ Templates/    32×32 authored terrain fragments
      └─ Stamps/       heightfield images blended into terrain
```

## How a session starts

```mermaid
flowchart LR
  A[engine.toml] --> B[Scripts/init.lua]
  B --> C[World generated]
  C --> D[on_world_ready]
  D --> E[Console, HUD, commands]
  E --> F[Game loop]
```

1. `engine.toml` supplies defaults.
2. `Scripts/init.lua` runs **before** the window and world exist. It may `require()`
   modules and returns a table of overrides.
3. The world is generated from biomes, templates and stamps.
4. `on_world_ready()` runs. The built-in game loads commands and the console here.
5. The loop starts: Lua player controller, input, timers, UI, world streaming.

## Two ways to read this site

- **[Guide](/guide/)** — task-oriented, example-first, written for non-programmers.
  Start at [Install & run](/guide/install).
- **[Lua](/lua/)** — the scripting surface with exact signatures.
  Start at [Lua overview](/lua/).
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
