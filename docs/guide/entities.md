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

**Where prefabs are discovered:** the content registry loads **two** folders into the
same prefab registry — `Assets/Prefabs/` and `Assets/Characters/Prefabs/`
(`WorldContentRegistry.LoadFromAssetsVfs`). Characters (animated, clothed,
equipment-bearing NPCs) conventionally live in the second folder; plain devices and
props in the first. Either folder's prefab can reference the other's fields below.

**`kind` values:** `entity` (a placed world object) and `grid` (a buildable voxel
grid prefab — connectivity pruning defaults **on** for this kind). Both are entity
prefabs under the hood; see [Buildable grids](#buildable-grids-structural-connectivity).

## Authoring an entity prefab

Drop a `.yml` file into `package/Assets/Prefabs/` with `kind: entity`:

```yaml
# package/Assets/Prefabs/lamp.yml
id: lamp
name: Indicator Lamp
kind: entity
solid: true
tags: [device, logic, output]
bounds:
  size: [0.7, 0.7, 0.7]
  offset: [0.0, 0.35, 0.0]
visual:
  shape: box
  color: [86, 92, 102, 255]
  emissive: false
  wireframe_border: true
io:
  inputs:
    on:
      type: boolean
      mode: single
      default: false
      anchor: [0.0, 0.35, 0.0]
script:
  file: Devices/Prefabs/Lamp.lua
  events:
    on_spawn: on_spawn
    on_input_changed: on_input_changed
```

### Flyweight scripts with per-instance state

Prefab scripts are compiled **once per prefab** (flyweight), never once per spawned entity.
Each live entity gets its own `ctx.state` Lua table so hundreds of switches or lamps share
one compiled script without leaking state between instances:

```lua
-- package/Scripts/Devices/Prefabs/Lamp.lua
local function applyLamp(ent, isOn)
  if isOn then
    ent:SetColor(255, 224, 118, 255)
    ent:SetEmissive(true)
  else
    ent:SetColor(86, 92, 102, 255)
    ent:SetEmissive(false)
  end
end

function on_spawn(ctx)
  ctx.state.on = false
  applyLamp(ctx.entity, false)
end

function on_input_changed(ctx)
  local isOn = ctx.value == true
  ctx.state.on = isOn
  applyLamp(ctx.entity, isOn)
end
```

Supported lifecycle callbacks: `on_spawn`, `on_update`, `on_interact`, `on_input_changed`,
`on_message`, `on_save`, `on_load`, and `on_destroy`. Map them under `script.events` in your
prefab YAML. See [Entities & Access API](/lua/entities).

### Optional prefab fields

Beyond `bounds`/`visual`/`io`/`script`, a prefab may declare:

| Field | What it does |
|---|---|
| `animation:` | Skeletal animation model, clip sources, and named states (clip, loop, blend, fps) — see [Animation](/lua/animation) |
| `clothing:` | Map of slot → skinned clothing model worn by the character (e.g. `body:`, `legs:`) — see [Equipment](/lua/equipment) |
| `equipment:` | Map of slot → socketed item (`bone`, `model`, `offset`, `rotation`, `scale`) attached to a named bone |
| `ai:` | NPC brain configuration (role, senses, speed, trait biases) — see [NPCs & AI](/guide/npcs) |
| `affordances:` | What NPCs perceive this entity to offer (reward, curiosity, interaction, …) |
| `anchorCell:` | `[x, y, z]` root cell of a `kind: grid` prefab that structural pruning measures connectivity from |
| `gridRootSize:` | Root size (cells) of a buildable grid prefab; default `16` |
| `enforceConnectivity:` | Prune cells disconnected from the anchor (defaults to `true` for `kind: grid`, `false` otherwise — unless you set it explicitly) |

A complete worked example is the shipped ranger character,
`package/Assets/Characters/Prefabs/ranger.yml` (`id: ranger_npc`): a `.gltf` body
with modular clothing slots, a bow socketed to `hand_l` and a quiver to `spine_03`,
UAL animation states (`idle`/`walking`/`running`/`interact`/`dying`), and an `ai:`
block whose `on_ai_decision` callback switches `ctx.entity.Animation:play(...)` by
task. Copy that file's shape for animated characters; the
[animation](/lua/animation) and [equipment](/lua/equipment) pages document each
field.

## Multi-resolution voxel prefabs (AssetStudio)

Instead of a simple box, an entity can be backed by its own **adaptive octree voxel model**
authored in [AssetStudio](/tools/asset-studio).

AssetStudio exports YAML containing a base `gridsize`, a numeric `brushes` palette, and a
`Layers` mapping where each layer declares its `name`, optional higher-resolution `gridsize`
(`×1`, `×2`, `×4`), and `content` rows of colon-separated brush IDs:

```yaml
# package/Assets/Prefabs/lantern_post.yml (AssetStudio export)
gridsize: [3, 3]

brushes:
  0: null
  1: "stone"
  2: "wood"
  3: "stone+copper"

Layers:
  layer_0:
    name: "Base"
    gridsize: [3, 3]
    content: |
      00:01:00
      01:01:01
      00:01:00
  layer_1:
    name: "Post"
    gridsize: [3, 3]
    content: |
      00:00:00
      00:02:00
      00:00:00
  layer_2:
    name: "Lantern (2x detail)"
    gridsize: [6, 6]
    content: |
      00:00:00:00:00:00
      00:00:03:03:00:00
      00:03:03:03:03:00
      00:03:03:03:03:00
      00:00:03:03:00:00
      00:00:00:00:00:00
```

You can reference the exported file from a `kind: entity` prefab (`model: Prefabs/lantern_post.yml`,
optional `voxel_scale: 0.5`) or spawn raw AssetStudio YAML directly from Lua:

```lua
local modelText = Assets.ReadAllText("Prefabs/lantern_post.yml")
local ent = Entities.SpawnModelYaml(modelText, 12, 65, 12, {
  voxelScale = 0.5,
  owner = "player:Player01",
})
```

Voxel entities render with the **same texture atlas and lighting shader** as terrain, so
blocks, covers, resources, and fine subdivided detail match the world seamlessly.

## Buildable grids & structural connectivity

Any game can let players construct free-standing structures — towers, bridges, stations,
or modular rigs — as **buildable voxel grids**:

```lua
local grid = Entities.SpawnBuildableGrid("stone", 10, 65, 10, {
  owner = "player:Player01",
  voxelScale = 1.0,
  enforceConnectivity = true, -- prune cells disconnected from the anchor on the next tick
})

-- SpawnBuildableGrid creates its own centered anchor cell automatically:
local ax, ay, az = grid:GetAnchorCell()
grid:PlaceVoxel(ax + 1, ay, az, "wood")
grid:PlaceVoxel(ax + 2, ay, az, "stone+copper")
```

- **Automatic anchor:** `SpawnBuildableGrid` places its root anchor cell at the bottom center
  of the grid (`(rootSize / 2, 0, rootSize / 2)`). Query it at runtime with `grid:GetAnchorCell()`.
- **Structural pruning:** When `enforceConnectivity` is enabled (the default), removing a
  supporting voxel queues a next-tick BFS check from the grid's anchor cell at integer
  base-cell resolution. Any cells no longer reachable from the anchor are pruned cleanly (and
  entities attached to those cells are destroyed).
- **Sub-entity attachment:** Mount devices onto a grid cell with
  `Entities.AttachToGrid(child, grid, cx, cy, cz, { yaw = ... })`. Attached entities move and
  rotate with their parent grid, and ancestor-cycle checks prevent circular attachments.

## Access control & custom policies

Every entity carries an `Access` profile with an **owner**, an optional **access group**
(for factions, squads, or NPC zones), per-actor grants/revokes, and a default permission mask:

| Flag | Typical use |
|---|---|
| `none` | No access (`0`) |
| `inspect` | View wires, read diagnostics |
| `operate` | Press buttons, flip switches, open doors (aliases: `use`, `interact`) |
| `configure` | Wire/unwire ports, edit grid blocks (aliases: `wire`, `edit`) |
| `program` | Edit Programmable Block Lua source (aliases: `script`, `code`) |
| `all` | Shorthand combining `inspect \| operate \| configure \| program` (aliases: `admin`, `*`) |

Permissions are **independent bitmask flags**, not strictly hierarchical — granting
`configure` does not implicitly grant `operate` or `inspect`. Multiple flags can be combined
in a single string (for example `"inspect,operate"` or `"all"`).

- **Owners:** An entity's owner has full access by default, **except** for any flags
  explicitly revoked with `Access.Revoke(entity, ownerId, perm)`.
- **Non-owners:** Effective permissions start from the entity's `DefaultPermissions` (or
  `all` if unowned, `none` if owned), then apply explicit per-actor `Grant` and `Revoke`
  overrides (`Revoke` wins over `Grant`).
- **System actor:** The reserved `"system"` actor always passes default permission checks.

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
