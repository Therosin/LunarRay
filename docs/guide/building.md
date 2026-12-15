---
title: Grid Builder, Placeables & Hotbar
description: Build voxel grids, mount devices, register Lua placeables, and manage persisted player inventory, equipment and stats.
---

# Grid Builder, Placeables & Hotbar

Enable `require("Core.BuildSystem").Init()` and `require("Core.Inventory").Init()` independently in `Scripts/main.lua`. They share one hotbar. Use `Core.Build.Catalog` for placeables and `Core.Items` for gear. The [field workshop](/lua/progression) combines inventory, harvesting, crafting and progression; see also [Gameplay systems](/lua/gameplay-systems) for crafting, harvesting, containers and status effects built on the same modules.

## Default controls

| Input | Action | What happens |
|---|---|---|
| <kbd>1</kbd>–<kbd>9</kbd> or scroll | Hotbar slot | Select active buildable, device, tool, or item (pauses automatically in sculpt mode <kbd>F2</kbd> or Texture Mode <kbd>T</kbd>) |
| <kbd>Q</kbd> | `build_rotate` | Rotate placement preview 90° clockwise |
| Left click | `build_place` | Place block/entity, extend a voxel grid, mount a device onto a grid, or use/equip the selected inventory item |
| Right click | `build_remove` | Remove targeted voxel grid block or deconstruct targeted entity (checks `configure` access) |
| <kbd>I</kbd> | `toggle_inventory` | Open/close the inventory and character window |
| <kbd>K</kbd> | `toggle_crafting` | Open/close the crafting window |
| <kbd>P</kbd> | `toggle_progression` | Open/close the progression window |
| <kbd>B</kbd> | `toggle_build` | Open/close the build library |
| <kbd>T</kbd> | Texture Mode | Toggle Cube 2 / Sauerbraten-style live surface texturing & UV alignment mode |

## Cube 2 / Sauerbraten Texture Mode (<kbd>T</kbd>)

Press <kbd>T</kbd> outside sculpt edit mode to open the Texture Mode HUD strip and paint any
player-spawned entity or 3D model (`.obj`, `.glb`, `.gltf`, device cubes) per face:

| Input | Action | What happens |
|---|---|---|
| Scroll wheel | Live-paint | Cycles through every texture in the active `Textures/*` folder and paints the aimed face live |
| <kbd>Shift</kbd>+Scroll | Switch folder | Steps between `Textures/Blocks`, `Textures/Devices`, etc. |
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

## First placement, end to end

Before registering anything custom, confirm the bundled loop works in your build:

1. Press <kbd>B</kbd> to open the build library and pick any entry (e.g. a grid
   block or a device).
2. Aim at open terrain and left-click: a grid block starts a new buildable voxel
   grid, an `entity`-kind entry spawns snapped to the 1 m grid (or mounts onto a
   grid cell if you aim at one).
3. **Verify:** the block/device is visibly placed where the preview showed. In
   survival mode (`buildmode survival`) its `cost` stacks are consumed — if nothing
   places, run `give grid_stone 32` in the console and retry, and check the hotbar
   slot you picked is the active one.
4. Press <kbd>I</kbd> / <kbd>K</kbd> / <kbd>P</kbd> to sanity-check the neighbouring
   windows (inventory, crafting, progression) open and close cleanly.

For the full loop — harvesting the materials, crafting with them, and spending
progression unlocks — follow [Progression & unlocks](/lua/progression).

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

Register equippable gear with the independent inventory system:

```lua
local Items = require("Core.Items")
Items.Register({
  id = "helmet_mk2",
  name = "Mk.II Visor",
  shortLabel = "HLM",
  category = "Gear",
  kind = "item",
  equipSlot = "head",
  stats = { armor = 12, max_hp = 15 },
})
```

The backpack, equipment, containers, crafting outputs and hotbar use the same slot widget.
Set `icon` to an asset path or atlas tile. Optional `iconOverlays` draw over it in order,
just like a brush with a resource or cover. Omit `icon` to show the short label and color.

```lua
Items.Register({
  id = "copper_sample",
  name = "Copper Sample",
  icon = "Textures/Blocks/default_stone.png",
  iconOverlays = { "Textures/Resources/default_mineral_copper.png" },
})
```

Select an owned stack in Inventory and choose **Use / Equip** or **Assign Hotbar**. For a consumable, define `onUse(actor, item, context)` and check ownership on the authority. Use `item.id` for the registered item key. Return `false, reason` to reject use. Network requests carry only the item ID.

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

Both systems can be enabled separately. The inventory owns item definitions, equipment, stats,
and optional starter gear; the builder owns placeable definitions and placement. The shared
hotbar keeps its saved slots when either system is disabled. For example:

```lua
local Inventory = require("Core.Inventory")
local BuildSystem = require("Core.BuildSystem")

Inventory.Init({ starterGear = false })
BuildSystem.Init({ creativeMode = false })
```

`starterGear = false` leaves the starting equipment to your game. The optional `Core.Fieldwork` pack grants its own kit. Survival placement checks `Core.Inventory` for entries that declare a cost.

The terrain editor toggles on F2 and the Build Library on B, so the two keys are distinct
out of the box. Rebind either in Settings. A configuration carried over from an older build
may still bind `toggle_edit` to `B` (the pre-split default); the engine logs a
keybinding-conflict warning at startup, so rebind one of them.

Next: [PlayerData & 3D Preview API](/lua/playerdata) · [Saves & InitialData](/guide/persistence).
