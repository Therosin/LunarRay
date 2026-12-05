---
title: Entities, voxel prefabs & access
description: Author scripted entities, multi-resolution AssetStudio voxel prefabs, buildable grids and permission rules.
---

# Entities, voxel prefabs & access

Terrain chunks hold the world. **Entities** hold the interactive things sitting in it —
switches, doors, machines, vehicles, NPC props, or multi-resolution voxel structures.

Every entity is defined in YAML under `Assets/Prefabs/` (or spawned directly from Lua) and
driven by ordinary Lua scripts. The C# engine owns spatial indexing, unified raycasting,
solid collision, voxel meshing, and permission enforcement; your game owns the behaviour.

## Authoring an entity prefab

Drop a `.yml` file into `package/Assets/Prefabs/` with `kind: entity`:

```yaml
# package/Assets/Prefabs/lamp.yml
id: lamp
name: Indicator Lamp
kind: entity
solid: true
size: [0.8, 0.8, 0.8]
color: [65, 65, 78, 255]
tags: [device, light]
access:
  default: operate
io:
  inputs:
    on:
      type: boolean
      mode: single
      default: false
script:
  file: Devices/Prefabs/Lamp.lua
```

### Flyweight scripts with per-instance state

Prefab scripts are compiled **once per prefab** (flyweight), never once per spawned entity.
Each live entity gets its own `ctx.state` Lua table so hundreds of switches or lamps share
one compiled script without leaking state between instances:

```lua
-- package/Scripts/Devices/Prefabs/Lamp.lua
function on_spawn(ctx)
  ctx.state.lit = false
end

function on_input_changed(ctx)
  if ctx.port ~= "on" then return end
  local lit = ctx.value == true
  ctx.state.lit = lit
  if lit then
    ctx.entity:SetColor(255, 224, 130, 255)
    ctx.entity:SetEmissive(true)
  else
    ctx.entity:SetColor(65, 65, 78, 255)
    ctx.entity:SetEmissive(false)
  end
end
```

Supported lifecycle callbacks: `on_spawn`, `on_update`, `on_interact`, `on_input_changed`,
`on_message`, and `on_destroy`. See [Entities & Access API](/lua/entities).

## Multi-resolution voxel prefabs (AssetStudio)

Instead of a simple box, an entity can be backed by its own **adaptive octree voxel model**
authored in [AssetStudio](/tools/asset-studio).

AssetStudio exports YAML containing a `palette`, optional `voxel_scale`, and one or more
resolution layers (`×1`, `×2`, `×4`):

```yaml
id: lantern_post
name: Lantern Post
kind: entity
solid: true
voxel_scale: 0.5
palette:
  "1": stone
  "2": wood
  "3": glowstone
layers:
  - resolution: 1
    voxels:
      - [0, 0, 0, "1"]
      - [0, 1, 0, "2"]
      - [0, 2, 0, "3"]
```

You can reference the YAML from a prefab (`model: Prefabs/lantern_post.yml`) or spawn raw
AssetStudio YAML directly from Lua:

```lua
local modelText = Assets.ReadAllText("Prefabs/lantern_post.yml")
local ent = Entities.SpawnModelYaml(modelText, 12, 65, 12, { owner = "player:Player01" })
```

Voxel entities render with the **same texture atlas and lighting shader** as terrain, so
blocks, covers, resources, and fine subdivided detail match the world seamlessly.

## Buildable grids & structural connectivity

Any game can let players construct free-standing structures — towers, bridges, stations,
or modular rigs — as **buildable voxel grids**:

```lua
local grid = Entities.SpawnBuildableGrid("stone", 10, 65, 10, {
  owner = "player:Player01",
  anchor = { 0, 0, 0 },
  connectivity = true, -- prune cells disconnected from the anchor on the next tick
})

grid:PlaceVoxel(1, 0, 0, "wood")
grid:PlaceVoxel(2, 0, 0, "stone+copper")
```

- **Structural pruning:** When `connectivity` is enabled, removing a supporting voxel queues
  a next-tick BFS check from the grid's anchor cell at integer base-cell resolution. Any
  cells no longer reachable from the anchor are pruned cleanly (and entities attached to
  those cells are detached or destroyed).
- **Sub-entity attachment:** Mount devices onto a grid cell with
  `Entities.AttachToGrid(child, grid, cx, cy, cz)`. Attached entities move and rotate with
  their parent grid, and ancestor-cycle checks prevent circular attachments.

## Access control & custom policies

Every entity carries an `Access` profile with an **owner**, an optional **access group**
(for factions, squads, or NPC zones), per-actor grants, and a default permission level:

| Permission | Typical use |
|---|---|
| `none` | No access |
| `inspect` | View wires, read diagnostics |
| `operate` | Press buttons, flip switches, open doors |
| `configure` | Wire/unwire ports, edit grid blocks |
| `program` | Edit Programmable Block Lua source |
| `admin` | Full control and ownership changes |

Permissions are hierarchical (`admin` includes `program`, `configure`, `operate`, `inspect`).
Owners always pass every check.

When your game needs faction membership, keycards, or quest flags, register a **Lua policy
hook** with `Access.SetPolicy`:

```lua
local badge = GameKeys.Create("vault_keycard", false)

Access.SetPolicy(function(actor, entity, perm)
  if entity:GetAccessGroup() == "vault" and perm == "operate" then
    return badge:GetValue() == true
  end
  return nil -- fall through to standard owner/grant/default checks
end)
```

Next: [Devices, wiring & programmable blocks](/guide/devices) · [AssetStudio](/tools/asset-studio) · [Entities API](/lua/entities).
