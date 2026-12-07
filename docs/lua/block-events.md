---
title: Block events
description: The Lua event contract for blocks, resources, covers and effects.
---

# Block events

Content YAML can attach a Lua script to blocks, resources, covers, effects and prefabs.
Scripts are compiled once at startup and invoked for editor/gameplay cell changes.

```yaml
script:
  source: |
    function on_destroy(ctx)
      print("removed " .. tostring(ctx.BlockId))
    end
  events:
    on_destroy: on_destroy
```

Or from a file:

```yaml
script:
  file: Scripts/Content/copper.lua
  events:
    on_before_place: guard
    on_place: announce
```

## Event table

| Event | When | Cancel |
|---|---|---|
| `on_before_destroy` | Before a solid cell is carved | `ctx.Cancel = true` |
| `on_destroy` | After the cell is cleared | — |
| `on_before_place` | Before a block is written | `ctx.Cancel = true` |
| `on_place` | After the block and layers are written | — |
| `on_update` | Scheduled cellular simulation tick for cells belonging to this content type | — |

Cancelling stops the dispatch chain and aborts the edit.

## Generic cellular simulation (`on_update` & `simulation:`)

Blocks, resources, covers, and effects can drive autonomous per-voxel simulation directly from Lua via `VoxelUpdateSystem` (used by `Assets/Blocks/water.yml` + `Scripts/Content/Water.lua` and `lava.yml` + `Lava.lua`):

```yaml
simulation:
  interval: 0.25         # seconds per step
  auto_discover: true    # queue loaded chunk cells automatically on world stream
script:
  file: Content/Water.lua
  events:
    on_update: on_update
```

`ScriptEventContext` exposes neighbor queries, direct zero-alloc voxel mutation, and delayed self/neighbor scheduling:

| Field / Method | Notes |
|---|---|
| `CellX`, `CellY`, `CellZ` | Current world voxel coordinates |
| `FluidLevel`, `SubmergedFluidId` | Fluid depth (`0` = source) and occupying fluid ID |
| `ctx:GetNeighbor(dx, dy, dz)` | Returns `{ blockId, resourceId, coverId, effectId, fluidLevel, submergedFluidId, isSolid, isFluid }` |
| `ctx:SetBlock(dx, dy, dz, blockId, fluidLevel?)` | Sets block/fluid at relative cell |
| `ctx:Clear(dx, dy, dz)` | Clears voxel at relative cell |
| `ctx:SetCover(dx, dy, dz, coverId?)` / `ctx:SetEffect(dx, dy, dz, effectId?)` | Mutates overlay layer |
| `ctx:Schedule(dx, dy, dz, delaySeconds)` / `ctx:ScheduleSelf(delaySeconds)` | Queues delayed `on_update` |
| `ctx:StepFluid(maxSpreadDist?, minFalloff?)` | Invokes engine fluid step from Lua |

## Dispatch order

```text
block → resource → cover → effect
```

Each owner's compiled script is checked for the event in its `events` map. The first
`ctx.Cancel = true` stops the chain.

## The context

`ctx` is the only argument:

| Field | Type | Notes |
|---|---|---|
| `EventName` | string | Current event |
| `BlockId` | string? | Block at the cell (or being placed) |
| `ResourceId` | string? | Embedded resource |
| `CoverId` | string? | Surface cover |
| `EffectId` | string? | Surface effect |
| `WorldX`, `WorldY`, `WorldZ` | number | Cell centre |
| `Face` | string | Targeted face |
| `Cancel` | bool | Settable during `on_before_*` |
| `:Log(message)` | method | Engine log, tagged with event and block |

```lua
local mined = 0

function on_destroy(ctx)
  mined = mined + 1
  if mined % 10 == 0 then
    print(("You have broken %d blocks."):format(mined))
  end
end
```

## Execution environment

- Each content script compiles into its own namespace, so top-level locals are private
  to that script.
- Engine globals (`World`, `Player`, `Tasks`, `Screen`, `GameKeys`, `Conditions`,
  `require`, `print`) are visible.
- Handlers run on the main thread at the moment of the edit.
- Errors are caught and logged; the edit continues unless a handler explicitly cancels.
- Handler lookup is cached after startup — editing a script requires a restart.

## The `events` map is not optional

Compilation only creates the namespace. Dispatch resolves the event to a function name
through `events`:

```yaml
script:
  source: |
    function announce(ctx) ... end
  events:
    on_place: announce
```

A function named `on_place` is **not** called unless the map says so. This lets you have
helper functions with any names, and map several events to one handler.

## Prefabs and scripts

Prefab definitions support a `script` block. Biome prop rules can scatter voxel models;
that does not imply the same block event callbacks as an interactive world edit. See
[Entities](/lua/entities) for entity prefab callbacks.

## Reference

- Authoring walkthrough: [Blocks, covers & materials](/guide/blocks#block-scripts)
- Content types: [Resources, effects & prefabs](/guide/content)
- Lua environment: [Lua overview](/lua/)
