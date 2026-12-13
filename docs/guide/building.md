---
title: Grid Builder, Placeables & Hotbar
description: Build voxel grids, mount devices, register Lua placeables, and manage persisted player inventory, equipment and stats.
---

# Grid Builder, Placeables & Hotbar

LunarRay ships independent opt-in Lua building and inventory systems — `package/Scripts/Core/Build/` (`init.lua`, `Catalog.lua`, `GridBuilder.lua`, `TextureMode.lua`), the `Core/BuildSystem.lua` entry point, and `Core/InventorySystem.lua` with `Core/Inventory.lua`, `Core/Stats.lua`, `Core/Hotbar.lua` and `Core/HotbarSystem.lua` (shared hotbar arbiter) — plus retained UI in `GUI/BuildCatalog.lua`, `GUI/Inventory.lua`, `GUI/Hotbar.lua`, and `GUI/TextureModeHud.lua`, sitting on top of two thin C# primitives: **`PlayerData.*`** (schema-free persisted actor storage) and **`World.Preview.*`** (one shared 60 FPS 3D placement/selection channel).

::: tip 100% opt-in & Lua-configured
Enable `require("Core.BuildSystem").Init()` and `require("Core.InventorySystem").Init()` independently in `Scripts/main.lua`. Both use the same persisted hotbar. Extend `Core.Build.Catalog` and register inventory items with `Core.InventorySystem.RegisterItem(...)` from your own scripts.
:::

## Default controls

| Input | Action | What happens |
|---|---|---|
| <kbd>1</kbd>–<kbd>9</kbd> or scroll | Hotbar slot | Select active buildable, device, tool, or item (pauses automatically in sculpt mode <kbd>F2</kbd> or Texture Mode <kbd>T</kbd>) |
| <kbd>Q</kbd> | `build_rotate` | Rotate placement preview 90° clockwise |
| Left click | `build_place` | Place block/entity, extend a voxel grid, mount a device onto a grid, or use/equip the selected inventory item |
| Right click | `build_remove` | Remove targeted voxel grid block or deconstruct targeted entity (checks `configure` access) |
| <kbd>I</kbd> | `toggle_inventory` | Open/close the inventory and character window |
| <kbd>B</kbd> | `toggle_build` | Open/close the build library |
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

Register equippable gear with the independent inventory system:

```lua
local InventorySystem = require("Core.InventorySystem")
InventorySystem.RegisterItem({
  id = "helmet_mk2",
  name = "Mk.II Visor",
  shortLabel = "HLM",
  category = "Gear",
  kind = "item",
  equipSlot = "head",
  stats = { armor = 12, max_hp = 15 },
})
```

`Catalog.Register` also forwards `kind = "item"` specs to
`Core.InventorySystem.RegisterItem` when that module is loaded, which keeps legacy build
packs working. That path is a compatibility bridge, not a placeables entry: items are
skipped by `Catalog.List`/`Catalog.Categories` and never show up in the Build Library.
`Catalog.Get(id)` still resolves them so hotbar slots saved by older versions keep
loading. Gear is handled from the Inventory window (`toggle_inventory`): each stack offers
**Equip** (when it declares an `equipSlot`) and **assign to the active hotbar slot**, so
tools and `onUse` items stay reachable through `build_place`. An `onUse` callback receives
`(actor, item, stackId)`; `stackId` is the owned stack key, which is the safe id to pass to
`Core.Inventory` when a legacy pack registered a mixed-case spec. It claims the press unless it
returns `false`; returning nothing (the usual Lua idiom) still counts as handled.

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
local InventorySystem = require("Core.InventorySystem")
local BuildSystem = require("Core.BuildSystem")

InventorySystem.Init({ starterGear = false })
BuildSystem.Init({ creativeMode = false })
```

`starterGear = false` leaves the starting inventory to your game. The builder checks
`Core.Inventory` only for placeables with a `cost` in survival mode. Existing inventory,
equipment, stats, and hotbar data keep their saved sections. The previous `build_pack`
starter-gear marker is still respected.

The inventory owns item definitions, equipment and stats, so an inventory-only install starts
with an empty quickbar until you assign a stack (**-> Slot N** in the Inventory window) or seed
slots yourself, and only `InventorySystem.Init` creates the default `stats` section. A
builder-only install therefore has no `stats` data.

The terrain editor toggles on F2 and the Build Library on B, so the two keys are distinct
out of the box. Rebind either in Settings. A configuration carried over from an older build
may still bind `toggle_edit` to `B` (the pre-split default); the engine logs a
keybinding-conflict warning at startup, so rebind one of them.

Next: [PlayerData & 3D Preview API](/lua/playerdata) · [Saves & InitialData](/guide/persistence).
