---
title: PlayerData & 3D Preview
description: Schema-free persisted per-actor storage and lightweight 3D placement ghost rendering from Lua.
---

# PlayerData & 3D Preview

## `PlayerData`

Generic, schema-free, namespaced storage per actor (`"player:Player01"`, NPCs, factions).
Values are immutable `IOValue` trees persisted automatically under
`data/worlds/<worldId>/players/*.json` during `Save.SaveWorld()` / autosave / exit, and
restored on `Save.LoadWorld()` or materialized from `Assets/InitialData/`.

| Call | Returns | Notes |
|---|---|---|
| `PlayerData.Get(actorId, section?)` | value / table | Returns one section or a table of all sections for `actorId` |
| `PlayerData.Set(actorId, section, value)` | `bool` | Replaces a section (passing `nil` removes it) |
| `PlayerData.Patch(actorId, section, patchTbl)` | `table` | Shallow-merges keys into a section table |
| `PlayerData.Delete(actorId, section?)` | `bool` | Deletes one section or the entire actor profile |
| `PlayerData.Has(actorId, section?)` | `bool` | Existence check |
| `PlayerData.ListActors()` | `string[]` | All actor IDs with stored data |
| `PlayerData.ListSections(actorId)` | `string[]` | All section names stored for `actorId` |
| `PlayerData.OnChanged(fn(actor, sec, new, old))` | `unsubscribe` | Subscribe to section mutations |

```lua
PlayerData.Set("player:Player01", "stats", { hp = 100, armor = 10 })
PlayerData.Patch("player:Player01", "stats", { xp = 250 })
local stats = PlayerData.Get("player:Player01", "stats")
```

## `World.Preview` (3D placement ghost)

Renders a translucent oriented box, wireframe outline, and optional forward yaw arrow inside
the 3D pass so Lua builders and tools can show crisp placement previews:

| Call | Effect |
|---|---|
| `World.Preview.SetBox(opts)` | `{ x, y, z, sx?, sy?, sz?, yaw?, valid?, color?, wireColor?, showArrow?, label? }` |
| `World.Preview.SetGridCell(entityOrId, cx, cy, cz, opts?)` | Highlights a voxel cell transformed by the grid's position, yaw, and `voxelScale` |
| `World.Preview.SetSelection(selection, opts?)` | Draws an octree grid selection (`mode = "default" \| "face" \| "corner"`) |
| `World.Preview.Clear()` | Hides the preview |
| `World.Preview.IsVisible()` | `-> bool` |
| `World.Preview.GetState()` | `-> table?` |

Also available: `World.IsEditMode() -> bool` and `World.SetEditMode(active)`, so Lua
hotbars and builders can yield cleanly while the terrain editor (<kbd>F2</kbd>) is active.
The preview renderer has a single shared slot; only the active mode should write to it.

## Bundled Lua modules built on `PlayerData`

- `require("Core.Inventory")` — stackable items (`Add`, `Remove`, `Count`, `HasAll`, `ConsumeAll`) and equipment slots (`Equip`, `Unequip`, `GetEquipment`).
- `require("Core.Stats")` — base numeric stats + named additive modifiers (`SetBase`, `SetModifier`, `RemoveSource`, `Get`, `GetAll`).
- `require("Core.Hotbar")` — 9-slot quickbar (`SetSlot`, `GetSlot`, `Select`, `Cycle`, `GetActiveItemId`).
- `require("Core.Inventory")` — optional inventory/equipment module (register items with `Core.Items.Register`) that opens the character window and owns item ids on the shared hotbar.
- `require("Core.Build.Catalog")` — placeable buildables registry (`Register`, `Get`, `List`, `Categories`, `RegisterDefaultPack`); item specs registered here are forwarded to the inventory for compatibility.
- `require("Core.Build.GridBuilder")` — interactive grid/entity placer & preview controller.

Next: [Grid Builder guide](/guide/building) · [Entities API](/lua/entities).
