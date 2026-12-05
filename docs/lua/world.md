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
