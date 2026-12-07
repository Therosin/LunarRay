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
| `World.IsChunkLoaded(x, y, z)` | bool | True when the chunk containing `(x, y, z)` is `Active` in memory |
| `World.GetWorldTime()` / `SetWorldTime(sec)` | number / — | Persistent simulation clock (auto-advances across shutdowns up to `offline_catchup_max_seconds`) |
| `World.GetOfflineElapsedSeconds()` | number | Raw uncapped wall-clock downtime elapsed between last world save and load |
| `World.GetAppliedOfflineCatchupSeconds()` | number | Clamped offline catch-up seconds automatically added to `WorldTimeSeconds` on load |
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

## Chunkloaders & simulation anchors

By default, terrain chunks load around active players. To keep machinery, NPC villages, or server-side simulation regions live with no players nearby — or to run lightweight background AI when chunks unload — combine `World.Anchors`, chunk lifecycle callbacks, and `World.GetWorldTime()`:

```lua
-- Pin a 3x3 chunk region around an active factory and save it with the world
World.Anchors.Set("north_smelter", 120, 90, -48, 1, {
  owner = "villagers",
  persist = true,
})

-- React when regions load or unload (Tier 0 physical vs Tier 1 abstract AI)
local unsubLoad = World.OnChunkLoaded(function(cx, cy, cz)
  print(("Chunk %d,%d,%d active"):format(cx, cy, cz))
end)
local unsubUnload = World.OnChunkUnloaded(function(cx, cy, cz)
  print(("Chunk %d,%d,%d unloaded"):format(cx, cy, cz))
end)

-- Poll whether a specific NPC position has physical terrain loaded
if World.IsChunkLoaded(npcX, npcY, npcZ) then
  -- Step physical collision / octree interaction
else
  -- Run low-cost abstract progress using World.GetWorldTime()
end
```

| Call | Returns | Notes |
|---|---|---|
| `World.Anchors.Set(id, x, y, z, radius?, opts?)` | table | Pin chunks around `(x, y, z)`; `radius` (`0..24`, default `1`); `opts`: `{ owner?, persist? }` |
| `World.Anchors.Remove(id)` | bool | Remove a single anchor by ID |
| `World.Anchors.Clear(owner?)` | int | Remove all anchors (or all matching `owner`) |
| `World.Anchors.Has(id)` / `Get(id)` | bool / table? | Inspect one anchor (`id`, `x`, `y`, `z`, `radius`, `owner`, `persist`) |
| `World.Anchors.List()` | table[] | All currently registered anchors |
| `World.IsChunkLoaded(x, y, z)` | bool | True when the chunk at `(x, y, z)` is active |
| `World.OnChunkLoaded(fn(cx, cy, cz))` | function | Returns unsubscribe function |
| `World.OnChunkUnloaded(fn(cx, cy, cz))` | function | Returns unsubscribe function |
| `World.GetWorldTime()` / `SetWorldTime(sec)` | number / — | Persisted simulation clock (continues ticking on `LunarRay.Server` at 0 players, and auto-advances across process shutdowns up to `offline_catchup_max_seconds`, default `86400`s / 24h) |
| `World.GetOfflineElapsedSeconds()` | number | Raw wall-clock seconds elapsed while the world was shut down between last save and load (uncapped, so scripts can compute decay, catch-up summaries, or custom offline logic) |
| `World.GetAppliedOfflineCatchupSeconds()` | number | Clamped offline catch-up seconds actually added to `WorldTimeSeconds` on load |

- **Full-radius vertical & voxel coverage:** anchors preserve their anchor-height vertical band across their entire configured chunk radius (keeping underground or elevated bases loaded even when `radius > 3`) and keep cellular voxel simulation (`VoxelUpdateSystem`) active across all loaded anchor chunk columns regardless of player distance.
- **Unattended server idling & shutdown catch-up:** when `0` players are connected on `LunarRay.Server`, unanchored chunks unload to save memory and the tick loop throttles to `--idle-tickrate` (default `2 Hz`) while preserving full 20 Hz IO logic steps, substepped NPC locomotion, and `World.GetWorldTime()`. Across server shutdowns, `World.GetWorldTime()` automatically catches up on load up to `[simulation] offline_catchup_max_seconds` (default `86400`s / 24h), while `World.GetOfflineElapsedSeconds()` always reports the full elapsed downtime.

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
