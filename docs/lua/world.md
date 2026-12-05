---
title: World API
description: Query terrain, biomes, streaming statistics and material tints from Lua.
---

# World API

`World` is bound when the world runtime is created, so it is available in
`on_world_ready` and later — not at the top level of `init.lua`.

## Queries

| Call | Returns | Notes |
|---|---|---|
| `World.Biomes.GetAt(x, z)` | string | Biome name at world coordinates |
| `World.GetTerrainHeight(x, z)` | number | Macro terrain surface height |
| `World.GetHeight()` | int | World height in blocks |
| `World.GetSeaLevel()` | number | Sea level in blocks |
| `World.GetActiveChunkCount()` | int | Currently loaded chunks |
| `World.GetTriangleCount()` | int | Triangles in loaded meshes |
| `World.GetDrawCallCount()` | int | Visible draw calls |
| `World.GetAtlasTileCount()` | int | Composited texture atlas tiles |
| `World.GetRenderDistance()` | int | Chunk radius (2–24) |
| `World.SetRenderDistance(radius)` | — | Clamped to 2–24 |
| `World.Raycast(ox, oy, oz, dx, dy, dz, maxDist?, opts?)` | table? | Unified terrain + entity raycast |
| `World.RaycastFromCamera(maxDist?, opts?)` | table? | Unified terrain + entity raycast from the active camera |

```lua
local biome  = World.Biomes.GetAt(Player.x, Player.z)
local ground = World.GetTerrainHeight(Player.x, Player.z)
print(("%s · ground %.1f · sea %.0f"):format(biome, ground, World.GetSeaLevel()))
```

::: tip Heights are macro heights
`GetTerrainHeight` returns the generated surface height at that column. It does not
account for edits you made with the editor. Use `Player:sample_ground_y(x, z)` for the
collision-aware ground under the player.
:::

## Material tinting

Tint a base material by multiplying its vertex colours. `r`, `g`, `b` are 0–255.

```lua
World.SetMaterialTint("grass", 170, 190, 255)
World.SetMaterialTint("stone", 150, 165, 220)
World.ClearMaterialTint("grass")
```

| Call | Effect |
|---|---|
| `World.SetMaterialTint(material, r, g, b)` | Apply/replace a tint |
| `World.ClearMaterialTint(material)` | Remove it |

Material ids are base materials such as `grass`, `dirt`, `stone`, `sand`, `snow` and
`water` — the folders under `Assets/Materials/`.

Because this touches vertex colours, tint on a timer (e.g. every 250 ms), not every
frame. See [the day/night recipe](/guide/recipes#a-day-night-tint).

## Biome props

Procedural trees, boulders and other biome props are placed deterministically per chunk
column while the seed, `props:` rule order and terrain inputs are unchanged. They are not
entities: inspect, harvest or replace them through `World.Props`.

| Call | Returns | Notes |
|---|---|---|
| `World.Props.IsEnabled()` / `SetEnabled(bool)` | bool / — | Toggle prop rendering and raycasts. Radius queries still work when disabled. |
| `World.Props.GetRenderDistance()` / `SetRenderDistance(units)` | number / — | Clamped to 24–320 |
| `World.Props.GetRemovedCount()` | int | Harvested/removed props recorded as deltas |
| `World.Props.GetActiveChunkCount()` | int | Cached chunk columns with props |
| `World.Props.GetVisibleCount()` | int | Props drawn in the last frame |
| `World.Props.GetInChunk(cx, cz)` | table | Props in one chunk column |
| `World.Props.QueryRadius(x, y, z, radius)` | table | Props within a world-space sphere. Returns an empty table for non-finite inputs, non-positive radii, or a search spanning more than 256 chunk columns. |
| `World.Props.Raycast(ox, oy, oz, dx, dy, dz, maxDist?)` | table? | First prop AABB hit (`distance`, `hitX/Y/Z`) |
| `World.Props.Remove(propId)` | bool | Mark a prop harvested/removed (persisted delta) |
| `World.Props.Restore(propId)` | bool | Undo a removal delta |
| `World.Props.ConvertToEntity(propId, ownerId?)` | entity? | Replace the prop with an editable voxel entity |

Prop tables carry `id`, `ruleId`, `model`, `chunkX`, `chunkZ`, `x`, `y`, `z`, `yaw`,
`voxelScale`, `scale` and `removed`.

```lua
local hit = World.Props.Raycast(Player.x, Player.y + 1.6, Player.z, 0, 0, -1, 12)
if hit then print(("prop %s at %.1f"):format(hit.ruleId, hit.distance)) end

local nearby = World.Props.QueryRadius(Player.x, Player.y, Player.z, 24)
for _, prop in ipairs(nearby) do
  if prop.ruleId == "oak_tree" then
    World.Props.ConvertToEntity(prop.id) -- becomes a real, editable entity
    break
  end
end
```

Only deltas are saved (`prop_deltas.json`); untouched prop scatter regenerates identically
from the world seed on every load.

## Streaming statistics

```lua
Tasks.set_interval(function()
  print(("chunks=%d tris=%d draws=%d atlas=%d"):format(
    World.GetActiveChunkCount(),
    World.GetTriangleCount(),
    World.GetDrawCallCount(),
    World.GetAtlasTileCount()))
end, 5000)
```

Statistics are cheap reads; use them for HUDs and performance overlays. They change as
chunks stream, so a single reading is a snapshot, not an average.
