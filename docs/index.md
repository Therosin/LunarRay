---
layout: home
title: Make worlds with Lua

hero:
  name: LunarRay
  text: Make worlds with Lua
  tagline: An octree world engine and game-making kit. Shape terrain in-game, describe blocks and biomes in YAML, then bring it all to life with Lua — no C# required.
  image:
    src: /hero.svg
    alt: A moon rising over blocky terrain
  actions:
    - theme: brand
      text: Start building
      link: /guide/
    - theme: alt
      text: Play & controls
      link: /guide/controls
    - theme: alt
      text: Lua reference
      link: /lua/

features:
  - icon: 🌙
    title: A world, not a level
    details: Streamed octree terrain with authored biomes, templates and heightfield stamps. Fly, mine, sculpt and paint — then keep playing what you built.
    link: /world/biomes
  - icon: 🧱
    title: Blocks are content
    details: Blocks, covers, ore veins, surface effects and prefabs are YAML files with textures and behaviour. Drop a file in, restart, it exists.
    link: /guide/blocks
  - icon: 🌱
    title: Games are scripts
    details: The player controller, HUD, console and gameplay rules are Lua. Replace them, extend them, or ship your own in a folder.
    link: /lua/
  - icon: ⚒️
    title: Build inside the game
    details: A Sauerbraten-style editor is always one key away. Carve caves, place materials, cycle covers and effects, undo anything.
    link: /guide/editor
---

## What is LunarRay?

LunarRay is an **engine you make games with** — not a finished game. It gives you a
voxel/octree world, a first-person player, streaming terrain, biomes, materials, a
retained-mode Lua UI, and an in-game editor. You supply the game: its rules, its look,
its interface, and the Lua that ties them together.

::: tip The short version
If you can edit a text file and write a little Lua, you can make a game here.
If you prefer C#, the engine itself is open for contributors.
:::

<div class="lunar-grid">
  <div class="lunar-card">
    <strong>Game makers</strong><br>
    Start with <a href="./guide/">the guide</a>, then customise controls, blocks and biomes.
  </div>
  <div class="lunar-card">
    <strong>Scripters</strong><br>
    Go straight to <a href="./lua/">the Lua API</a> and the <a href="./guide/recipes">recipes</a>.
  </div>
  <div class="lunar-card">
    <strong>Engine contributors</strong><br>
    C# internals live in <a href="./engine/">Engine (contributors)</a>.
  </div>
</div>

## Pick a path

| I want to… | Start here |
|---|---|
| Run the engine and walk around | [Install & run](/guide/install) → [Play & controls](/guide/controls) |
| Make my own world with my own rules | [Your first game](/guide/first-game) |
| Build terrain and structures by hand | [The in-game editor](/guide/editor) |
| Add new blocks, ore and grass | [Blocks, covers & materials](/guide/blocks) |
| Change how the player moves | [Your player controller](/guide/player) |
| Draw a HUD or an in-game window | [HUDs & in-game windows](/guide/interface) |
| Understand every setting | [engine.toml reference](/reference/engine-toml) |
| Work on the C# engine | [Architecture](/engine/architecture) |

## The 30-second tour

```lua
-- Scripts/init.lua — runs before the world exists
return {
  game = {
    title = "My Moon Game",
    player_script = "Core/Player.lua",
  },

  world = {
    seed = 42,
    chunk_depth = 4,        -- 16×16×16 chunks
    height = 256,           -- normalised to the chunk grid
    organic_biomes = true,
    spawn = { x = 24, z = 24 },
  },

  on_world_ready = function()
    print("Biome here: " .. World.Biomes.GetAt(Player.x, Player.z))
    Script.LoadScriptFolder("Commands")
    require("GUI.Console").Init({ visible = false })
  end,
}
```

Everything else — blocks, resources, covers, biomes, templates — is data. No compile step
between an idea and seeing it in the world.
