---
layout: home
title: Make worlds with Lua

hero:
  name: LunarRay
  text: Shape worlds. Build systems. Make games with Lua.
  tagline: An open-source, Lua-driven 3D octree world engine and game-making toolkit. Sculpt adaptive terrain, author YAML content & voxel prefabs, wire programmable devices, and define your own game in Lua.
  image:
    src: /hero.svg
    alt: A moon rising over blocky terrain
  actions:
    - theme: brand
      text: Start building
      link: /guide/
    - theme: alt
      text: Open AssetStudio
      link: /tools/asset-studio
    - theme: alt
      text: Lua reference
      link: /lua/

features:
  - icon: 🌙
    title: Dynamic adaptive worlds
    details: Streamed octree terrain with procedural biomes, templates and heightfield stamps. Carve, sculpt and paint at multiple detail levels — then keep playing what you built.
    link: /world/biomes
  - icon: 🧱
    title: Data-driven content & voxel prefabs
    details: Blocks, covers, resources, effects, scripted entities and multi-resolution AssetStudio voxel prefabs are human-readable YAML. Drop a file in and build.
    link: /guide/entities
  - icon: ⚡
    title: Programmable worlds & IO networks
    details: Wire devices through typed IO ports, channel pub/sub messaging and isolated, resource-budgeted Lua sandboxes with an in-game Code Terminal.
    link: /guide/devices
  - icon: 🌱
    title: Lua-first & built-in tools
    details: Movement, HUDs, LunarUI windows, commands, brushes and wiring UX are all Lua — paired with an optional Lua terrain editor and standalone AssetStudio.
    link: /lua/
---

## What is LunarRay?

LunarRay is an **engine you make games with** — not a finished game. **The engine provides
the capabilities. You define the game.** It gives you adaptive octree worlds, a first-person
player, streaming terrain, YAML content & voxel prefabs, scripted entities, typed IO
networks, isolated Lua sandboxes, LunarUI, an optional Lua terrain editor, and AssetStudio. You supply
the rules, the look, the interface, and the Lua that ties them together.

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
| Build scripted entities & voxel prefabs | [Entities, voxel prefabs & access](/guide/entities) |
| Wire devices & programmable blocks | [Devices, wiring & programmable blocks](/guide/devices) |
| Design voxel prefabs in the browser | [AssetStudio](/tools/asset-studio) |
| Change how the player moves | [Your player controller](/guide/player) |
| Draw a HUD or an in-game window | [HUDs & in-game windows](/guide/interface) |
| Understand every setting | [engine.toml reference](/reference/engine-toml) |
| Work on the C# engine | [Architecture](/engine/architecture) |

## The 30-second tour

Boot is two files. `Scripts/init.lua` runs first — before any world exists — and returns
the game/world settings. `Scripts/main.lua` runs later, in the same shared Lua
environment, once a world has loaded; its `OnInitAllLoaded()` loads the commands,
gameplay systems and HUDs:

```lua
-- Scripts/init.lua — runs before the world exists; return the boot table
return {
  game = {
    title = "My Moon Game",
    player_script = "Core/Player.lua",
    main_script = "main.lua",     -- runs after a world loads (the default)
    defer_world_load = true,      -- shipped default: show the Main Menu first
  },

  world = {
    id = "default",
    seed = 42,
    chunk_depth = 4,        -- 16×16×16 chunks
    height = 256,           -- normalised to the chunk grid
    organic_biomes = true,
    spawn = { x = 24, z = 24 },
  },
}
```

```lua
-- Scripts/main.lua — runs after a world loads, in the same shared environment
function OnInitAllLoaded()
  Script.LoadScriptFolder("Commands")
  require("GUI.Console").Init({ visible = false })
end

function OnWorldReady(worldId)
  print("Biome here: " .. World.Biomes.GetAt(Player.x, Player.z))
end
```

On first launch you land on the **Main Menu** (the shipped `init.lua` sets
`defer_world_load = true`): pick/make a world, enter a name/seed, then choose
**Play / Continue World** or **New World (Reset Save)**. Terrain streams in after that.

Everything else — blocks, resources, covers, biomes, templates — is data. No compile step
between an idea and seeing it in the world.
