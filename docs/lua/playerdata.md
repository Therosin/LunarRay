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
| `PlayerData.Transfer(fromActor, toActor, section, resource, amount)` | `bool` | Atomically moves a positive numeric balance of `resource` between two actors' sections; notifies after both writes and rejects insufficient/malformed balances, same-actor transfers, and inexact arithmetic (failed validation changes neither side) |
| `PlayerData.NormalizeActorId(actorId)` | `string` | Canonical actor key (trimmed, upper-cased) for script-side guards so whitespace/case aliases share one entry |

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

All of these are **actor-scoped**: every call takes `actorId` first (the bundled main/server
entry points resolve the local/joined actor for you). Full reference:
[Core gameplay modules](/lua/gameplay-systems).

- `require("Core.Inventory")` — stackable items and equipment: `Add(actorId, itemId, amount, opts?)`, `Remove(actorId, itemId, amount)`, `Count(actorId, itemId)`, `Has(actorId, itemId, amount)`, `HasAll(actorId, costMap)`, `ConsumeAll(actorId, costMap)`, `GetAll(actorId)`, `Transfer(fromActor, toActor, itemId, amount)`, and equipment slots `Equip(actorId, slot, itemId)`, `Unequip(actorId, slot)`, `GetEquipment(actorId)`, `GetEquipped(actorId, slot)`. Register item specs with `require("Core.Items").Register(spec)`; the module opens the character window and shares item ids with the hotbar.
- `require("Core.Stats")` — base numeric stats + named modifiers, all actor-first: `GetBase(actorId, statName)`, `SetBase(actorId, statName, value)`, `AddBase(actorId, statName, delta)`, `SetModifier(actorId, sourceId, statName, delta)`, `RemoveSource(actorId, sourceId)`, `Get(actorId, statName)`, `GetAll(actorId)`. Mutations only apply on the authority (`Session.IsAuthoritative()`); elsewhere reads return the cached snapshot.
- `require("Core.Hotbar")` — quickbar slots, actor-first: `GetSlots(actorId)`, `GetSlot(actorId, index)`, `SetSlot(actorId, index, itemId)`, `ClearSlot(actorId, index)`, `GetActiveIndex(actorId)`, `GetActiveItemId(actorId)`, `Select(actorId, index)`, `Cycle(actorId, delta)`.
- `require("Core.Build.Catalog")` — placeable buildables registry (`Register`, `Get`, `List`, `Categories`, `RegisterDefaultPack`); item specs registered here are forwarded to the inventory for compatibility.
- `require("Core.Build.GridBuilder")` — interactive grid/entity placer & preview controller.

Next: [Grid Builder guide](/guide/building) · [Entities API](/lua/entities).
