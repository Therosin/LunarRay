---
title: Entities, Brushes & Access
description: Spawn and query entities, manipulate voxel grids, register brushes, raycast the world, and enforce permissions.
---

# Entities, Brushes & Access

`Entities`, `Brushes`, and `Access` are bound when the world runtime starts (available from
`OnInitAllLoaded` / `OnWorldReady` onward).

## `Entities`

### Spawning & lifecycle

| Call | Returns | Notes |
|---|---|---|
| `Entities.Spawn(prefabId, x, y, z, opts?)` | `EntityHandle` | `opts`: `{ yaw?, owner?, group?, name?, id? }` |
| `Entities.SpawnBuildableGrid(brushSpec, x, y, z, opts?)` | `EntityHandle` | Creates an editable voxel grid entity with an auto-centered anchor (`opts`: `{ yaw?, rootSize?, voxelScale?, enforceConnectivity?, owner?, name?, id?, group? }`) |
| `Entities.SpawnModelYaml(yamlText, x, y, z, opts?)` | `EntityHandle` | Spawns an AssetStudio multi-resolution voxel model from YAML text |
| `Entities.AttachToGrid(child, grid, sx, sy, sz, opts?)` | `bool` | Attaches `child` to grid cell `(sx, sy, sz)`; blocks ancestor cycles |
| `Entities.Destroy(entityOrId)` | `bool` | Destroys entity, detaches wires, and cleans up owned sandboxes |
| `Entities.Interact(entityOrId, actorId?)` | `ok, err?` | Checks `operate` access then fires prefab `on_interact` |
| `Entities.SnapToGrid(x, y, z, nx?, ny?, nz?)` | `gx, gy, gz` | Snaps a hit position/normal onto the 1m entity placement grid |

### Queries

| Call | Returns |
|---|---|
| `Entities.Get(entityId)` | `EntityHandle?` |
| `Entities.Count()` | `int` |
| `Entities.GetAll()` | `EntityHandle[]` |
| `Entities.QueryRadius(x, y, z, radius)` | `EntityHandle[]` |
| `Entities.FindByPrefab(prefabId)` | `EntityHandle[]` |
| `Entities.FindByTag(tag)` | `EntityHandle[]` |
| `Entities.GetPrefabIds()` | `string[]` |

## `EntityHandle` methods

Returned by `Entities.Spawn*`, `Entities.Get`, `World.Raycast*`, and `ctx.entity`:

```lua
-- Identity & transform
ent:IsValid() -> bool
ent:GetId() / GetPrefabId() / GetName() / SetName(name)
ent:GetPosition() -> x, y, z
ent:SetPosition(x, y, z)
ent:GetCenter() -> x, y, z
ent:GetYaw() / SetYaw(deg)

-- Physics, visuals & tags
ent:IsSolid() / SetSolid(bool)
ent:IsVisible() / SetVisible(bool)
ent:SetColor(r, g, b, a?)
ent:IsEmissive() / SetEmissive(bool)
ent:SetVisualScale(sx, sy, sz)
ent:SetVisualOffset(ox, oy, oz)
ent:SetVisualLabel(label?)
ent:SetVisualTexture(texture?, activeTexture?)  -- supports #col,row@colsxrows atlas slices
ent:SetSurfaceOverride(slot, texture, offsetU?, offsetV?, scaleU?, scaleV?, rotationDeg?)
ent:GetSurfaceOverride(slot) -> table?           -- exact slot: all|top|bottom|sides|front|back|left|right
ent:ResolveSurfaceOverride(faceName) -> table?   -- resolves exact face -> sides -> all
ent:ClearSurfaceOverride(slot?) -> bool          -- clears one slot, or all if nil
ent:ResolveLocalFace(nx, ny, nz) -> string       -- yaw-aware world normal -> "top"|"bottom"|"front"|"back"|"left"|"right"
ent:AddTag(tag) / RemoveTag(tag) / HasTag(tag)
ent:GetState() -> table          -- per-instance flyweight state table

-- Ownership & access
ent:GetOwner() / SetOwner(actorId?)
ent:GetAccessGroup() / SetAccessGroup(group?)

-- Voxel grid operations (when HasVoxelGrid() is true)
ent:HasVoxelGrid() -> bool
ent:GetVoxelCount() -> int
ent:HasVoxel(x, y, z) -> bool
ent:PlaceVoxel(x, y, z, brushSpec) -> bool
ent:RemoveVoxel(x, y, z) -> bool
ent:GetAnchorCell() -> x, y, z | nil
ent:GetCellBaseWorldPosition(x, y, z) -> wx, wy, wz | nil
ent:GetParentGridId() -> string?

-- IO & messaging shortcuts
ent:HasIO() -> bool
ent:GetInput(port) -> value
ent:GetInputValues(port) -> array
ent:SetOutput(port, value) -> bool
ent:GetOutput(port) -> value
ent:Subscribe(channel) -> bool
ent:Unsubscribe(channel) -> bool
ent:Publish(channel, payload?, opts?) -> bool

-- NPC / AI hooks
ent:EnableAi(opts?) -> bool          -- opts?: { role?, sightRadius?, hearingRadius?, moveSpeed? }
ent:GetTraits() -> table | nil      -- { greed, curiosity, industrious, courage, patience, teamwork }
ent:GetEmotion() -> table | nil     -- { stress, excitement, frustration, boredom }
ent:SetAffordances(opts)            -- { curiosity?, novelty?, reward?, gathering?, comfort?, danger?, interaction?, social? }
ent:EmitStimulus(kind, opts?)       -- opts?: { radius?, intensity?, loud?, tags? }

ent:Destroy() -> bool
```

Notes:

- `GetName()` returns the entity's **display name** (`DisplayName`); `SetName(name)` sets it
  (blank falls back to the prefab id). The entity *type* is `GetPrefabId()` — there is no
  separate `GetType()` on the handle.
- `ent.Animation` and `ent.Equipment` expose the entity's animation controller and worn-item
  equipment handles — see [Animation](/lua/animation) and [Equipment](/lua/equipment).

## Flyweight prefab script callbacks

Scripts referenced by `script:` in a `kind: entity` prefab YAML are compiled once per
prefab. Each callback receives a context table `ctx`:

| Callback | Extra `ctx` fields | When it runs |
|---|---|---|
| `on_spawn(ctx)` | — | Immediately after entity creation |
| `on_update(ctx)` | `ctx.dt` | Each frame (only invoked if defined) |
| `on_interact(ctx)` | `ctx.actor` | `Entities.Interact(...)` passes `operate` check |
| `on_input_changed(ctx)` | `ctx.port`, `ctx.value`, `ctx.oldValue` | Committed IO port input changes on a logic tick |
| `on_message(ctx)` | `ctx.channel`, `ctx.payload`, `ctx.senderId` | Channel pub/sub message delivered to entity |
| `on_ai_candidates(ctx)` | `ctx:AddCandidate(task, label, score, opts?)` | Inject custom Utility AI action candidates |
| `on_ai_decision(ctx)` | `ctx.action`, `ctx.cancel`, `ctx:OverrideAction(task, label, opts?)` | Inspect, cancel, or override Utility AI decision |
| `on_situation_entered(ctx)` | `ctx.situationId` | NPC entered a YAML situation |
| `on_npc_speak(ctx)` | `ctx.text`, `ctx.tone`, `ctx.poolId` | DialogueDirector selected a spoken line |
| `on_save(ctx)` | — | Optional: return a plain serializable Lua table to persist custom state |
| `on_load(ctx, data)` | — | Optional: invoked after restore with entities, IO, and sandboxes live |
| `on_destroy(ctx)` | — | Just before entity teardown |

Every callback receives `ctx.entity` (`EntityHandle`), `ctx.eventName`, and `ctx.state`
(that entity's persistent Lua table). Lua-visible field names are the lowercase-first forms
used by the bundled scripts (`ctx.entity`, `ctx.state`, `ctx.dt`, `ctx.port`, `ctx.value`,
`ctx.actor`, `ctx.oldValue`, `ctx.channel`, `ctx.payload`, `ctx.senderId`, `ctx.action`,
`ctx.situationId`, `ctx.text`, `ctx.tone`, `ctx.poolId`, `ctx.cancel`); MoonSharp also
resolves the C# PascalCase spellings (`ctx.SenderId`, `ctx.OldValue`, …). Methods keep their
PascalCase names (`ctx:AddCandidate(...)`, `ctx:OverrideAction(...)`, `ctx:Log(msg)`).

`ctx.action` (in `on_ai_decision`) is an `AiActionView` with read-only fields `Task`, `Label`,
`Score`, `TargetId`, `TargetX`, `TargetY`, `TargetZ`, `Duration`. `AddCandidate`/`OverrideAction`
`opts` may carry `{ targetId?, duration?, x?, y?, z? }`.

## Unified raycasting (`World.Raycast`)

Both terrain chunks and entities (including subdivided voxel grids) are tested in one call:

```lua
local hit = World.RaycastFromCamera(12.0) -- opts?: { includeTerrain?, includeEntities?, ignoreEntityId? }
if hit and hit.kind == "entity" then
  print("Aimed at entity:", hit.entity:GetName(), hit.distance)
elseif hit and hit.kind == "terrain" then
  print("Aimed at terrain:", hit.hitX, hit.hitY, hit.hitZ)
end
```

`World.Raycast(ox, oy, oz, dx, dy, dz, maxDist?, opts?)` accepts any origin and direction.
Hit tables contain `kind` (`"terrain"` or `"entity"`), `distance`, `hitX`, `hitY`, `hitZ`,
`normalX`, `normalY`, `normalZ`, plus `entity` (and `hitCellX`/`hitCellY`/`hitCellZ` plus
`adjacentCellX`/`adjacentCellY`/`adjacentCellZ` for voxel entities).

## `Brushes`

Dynamic brush palette loaded from `[brushes]` in `engine.toml` and extensible from Lua:

| Call | Returns | Notes |
|---|---|---|
| `Brushes.Count()` | `int` | Total registered brushes |
| `Brushes.GetRevision()` | `int` | Revision counter that changes whenever the palette changes (cache key for UI/binding lists) |
| `Brushes.GetAll()` | `table[]` | Each entry: `{ slot, label, block, resource?, cover?, effect?, name?, icon?, iconOverlays? }` — `resource`/`cover`/`effect` are present only when set; `name`/`icon` only when the block resolves them; `iconOverlays` is a 1-based array of layer textures |
| `Brushes.GetQuickSlots()` | `table[]` | Brushes mapped to quick keys `1`–`8` |
| `Brushes.Resolve(spec)` | `table` | Parses `"stone+copper+grass"` or an alias |
| `Brushes.Register(label, spec?)` | `table` | Registers or updates a brush at runtime |

```lua
Brushes.Register("snowy_cobble", "cobble+snow")
```

## `Access`

Permission queries and custom Lua access policies:

| Call | Signature |
|---|---|
| `Access.Can(actorId, entityOrId, perm)` | `-> bool` (independent bitmask flags: `none`, `inspect`, `operate`, `configure`, `program`, or `all`/`admin`; combinable e.g. `"inspect,operate"`) |
| `Access.GetOwner(entityOrId)` / `Access.SetOwner(entityOrId, actorId?)` | Owner identity (owners default to `all` unless explicitly revoked) |
| `Access.GetGroup(entityOrId)` / `Access.SetGroup(entityOrId, group?)` | Access group (faction/zone) |
| `Access.Grant(entityOrId, actorId, perm)` | Grant permission flag(s) to an actor |
| `Access.Revoke(entityOrId, actorId, perm)` | Explicitly deny permission flag(s) for an actor (including owners) |
| `Access.SetDefault(entityOrId, perm?)` | Default permission flag(s) for non-owners |
| `Access.SetPolicy(fn(actorId, entity, perm))` | Return `true` to allow, `false` to deny, `nil` to fall through |
| `Access.ClearPolicy()` | Remove custom policy hook |

Next: [IO Network & Messaging](/lua/io) · [Sandbox API](/lua/sandbox) ·
[Animation](/lua/animation) · [Equipment](/lua/equipment) · [Materials](/lua/materials).
