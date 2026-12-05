---
title: Grid Builder, Placeables & Hotbar
description: Build voxel grids, mount devices, register Lua placeables, and manage persisted player inventory, equipment and stats.
---

# Grid Builder, Placeables & Hotbar

LunarRay ships an opt-in Lua building and player-progression pack (`package/Scripts/Build/`)
sitting on top of two thin C# primitives: **`PlayerData.*`** (schema-free persisted actor
storage) and **`World.Preview.*`** (60 FPS 3D placement ghosts).

::: tip 100% opt-in & Lua-configured
Remove `require("Build").Init()` from `Scripts/init.lua` to start from a blank slate, or
extend `Build.Catalog` from your own game scripts without touching C#.
:::

## Default controls

| Input | Action | What happens |
|---|---|---|
| <kbd>1</kbd>–<kbd>9</kbd> or scroll | Hotbar slot | Select active buildable, device, tool, or item (pauses automatically in sculpt mode <kbd>B</kbd>) |
| <kbd>Q</kbd> | `build_rotate` | Rotate placement preview 90° clockwise |
| Left click | `build_place` | Place block/entity, extend a voxel grid, mount a device onto a grid, or equip gear |
| Right click | `build_remove` | Remove targeted voxel grid block or deconstruct targeted entity (checks `configure` access) |
| <kbd>I</kbd> | `toggle_inventory` | Open/close the **Build Library & Character/Inventory** window |

## Building on terrain & extending grids

- **Grid blocks (`kind = "grid_block"`):** Aiming at terrain starts a new buildable voxel
  grid (`Entities.SpawnBuildableGrid`). Aiming at any face of an existing grid highlights
  the adjacent cell (`World.Preview.SetGridCell`) and extends the grid with `PlaceVoxel`.
- **Entities & devices (`kind = "entity"`):** Aiming at terrain spawns snapped to the 1m
  grid. Aiming at a buildable grid cell mounts the device directly onto that cell
  (`Entities.AttachToGrid`) so it moves with the grid and cleans up if its support block is
  removed.
- **Creative vs. Survival mode:** Toggle with `buildmode creative` / `buildmode survival`
  (or `GridBuilder.SetCreativeMode(false)`). In survival mode, entries with a `cost` table
  verify and consume stacks from `lib.Inventory` automatically.

## Registering custom Lua placeables (`Build.Catalog`)

Every item in the Build Library is registered in Lua:

```lua
local Catalog = require("Build.Catalog")

Catalog.Register({
  id = "moon_turret",
  name = "Lunar Sentry",
  shortLabel = "TUR",
  category = "Devices",
  kind = "entity",
  modelPath = "Prefabs/sentry.yml",   -- AssetStudio YAML or prefabId = "..."
  voxelScale = 0.5,
  cost = { grid_stone = 4, grid_copper = 2 },
  color = { r = 120, g = 210, b = 255, a = 255 },
})
```

Registering equippable gear with stat bonuses works the same way:

```lua
Catalog.Register({
  id = "helmet_mk2",
  name = "Mk.II Visor",
  shortLabel = "HLM",
  category = "Gear",
  kind = "item",
  equipSlot = "head",
  stats = { armor = 12, max_hp = 15 },
})
```

## Persisted inventory, equipment & stats

`lib.Inventory`, `lib.Stats`, and `lib.Hotbar` store all data through `PlayerData.*` under
`data/worlds/<worldId>/players/` — so inventory stacks, hotbar loadouts, equipped gear,
derived stat bonuses, and NPC inventories automatically save on exit/autosave and ship
inside `Assets/InitialData/worlds/<worldId>/players/`.

Console helpers:

```text
catalog [category]
give grid_stone 32
buildmode survival
```

Next: [PlayerData & 3D Preview API](/lua/playerdata) · [Saves & InitialData](/guide/persistence).
