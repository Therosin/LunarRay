---
title: Grid Builder, Placeables & Hotbar
description: Build voxel grids, mount devices, register Lua placeables, and manage persisted player inventory, equipment and stats.
---

# Grid Builder, Placeables & Hotbar

LunarRay ships an opt-in Lua building and player-progression pack (`package/Scripts/Core/Build/`, `Core/Inventory.lua`, `Core/Hotbar.lua`, `Core/Stats.lua`) plus retained UI in `GUI/Hotbar.lua`, `GUI/BuildCatalog.lua`, and `GUI/TextureModeHud.lua`, sitting on top of two thin C# primitives: **`PlayerData.*`** (schema-free persisted actor storage) and **`World.Preview.*`** (one shared 60 FPS 3D placement/selection channel).

::: tip 100% opt-in & Lua-configured
Remove `require("Core.Build").Init()` from `Scripts/main.lua` to start from a blank slate, or
extend `Core.Build.Catalog` from your own game scripts without touching C#.
:::

## Default controls

| Input | Action | What happens |
|---|---|---|
| <kbd>1</kbd>–<kbd>9</kbd> or scroll | Hotbar slot | Select active buildable, device, tool, or item (pauses automatically in sculpt mode <kbd>B</kbd> or Texture Mode <kbd>T</kbd>) |
| <kbd>Q</kbd> | `build_rotate` | Rotate placement preview 90° clockwise |
| Left click | `build_place` | Place block/entity, extend a voxel grid, mount a device onto a grid, or equip gear |
| Right click | `build_remove` | Remove targeted voxel grid block or deconstruct targeted entity (checks `configure` access) |
| <kbd>I</kbd> | `toggle_inventory` | Open/close the resizable **Build Library & Character/Inventory** window |
| <kbd>T</kbd> | Texture Mode | Toggle Cube 2 / Sauerbraten-style live surface texturing & UV alignment mode |

## Cube 2 / Sauerbraten Texture Mode (<kbd>T</kbd>)

Press <kbd>T</kbd> outside sculpt edit mode to open the Texture Mode HUD strip and paint any
player-spawned entity or 3D model (`.obj`, `.glb`, `.gltf`, device cubes) per face:

| Input | Action | What happens |
|---|---|---|
| Scroll wheel | Live-paint | Cycles through every texture in the active `Textures/*` folder and paints the aimed face live |
| <kbd>[</kbd> / <kbd>]</kbd> or <kbd>Shift</kbd>+Scroll | Switch folder | Steps between `Textures/Blocks`, `Textures/Devices`, etc. |
| Arrow keys | Nudge UVs | Pans `OffsetU` / `OffsetV` on the aimed face (<kbd>Shift</kbd> for fine `1/64` step) |
| <kbd>PgUp</kbd> / <kbd>PgDn</kbd> | Resize UVs | Scales UV tiling up/down (<kbd>Ctrl</kbd> = U only, <kbd>Alt</kbd> = V only) |
| <kbd>R</kbd> | Rotate | Rotates the face texture 90° |
| <kbd>F</kbd> | Cycle scope | Switches target between **single face** (`top`/`bottom`/`front`/`back`/`left`/`right`), **all horizontal sides**, or **all faces** |
| Middle click or <kbd>C</kbd> | Eyedropper | Copies the aimed face's texture and UV alignment into the active brush |
| Left click | Stamp | Stamps the active brush (texture, offset, scale, rotation) onto the aimed target |
| <kbd>Backspace</kbd> | Reset | Clears surface overrides back to the prefab's default visual |

Per-face overrides are saved automatically inside `entities.json` (`SurfaceOverrides`, omitted for untouched objects). For untextured `.obj` models, LunarRay automatically groups triangles by dominant face normal and generates planar box-projected UVs on overridden faces.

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
  verify and consume stacks from `Core.Inventory` automatically.

## Registering custom Lua placeables (`Core.Build.Catalog`)

Every item in the Build Library is registered in Lua and can display plain textures or sprite-sheet
tiles (`icon = "Textures/Blocks/SM0201/t001.png#5,11@16x16"`) in both the Hotbar and Build Library:

```lua
local Catalog = require("Core.Build.Catalog")

Catalog.Register({
  id = "moon_turret",
  name = "Lunar Sentry",
  shortLabel = "TUR",
  icon = "Textures/Blocks/SM0201/t001.png#5,11@16x16",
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

`Core.Inventory`, `Core.Stats`, and `Core.Hotbar` store all data through `PlayerData.*` under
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
