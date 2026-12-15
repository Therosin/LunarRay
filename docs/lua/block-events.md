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
| `ctx:GetNeighbor(dx, dy, dz)` | Returns `{ x, y, z, solid, block, resource, cover, effect, fluidLevel, submergedFluid }` for the cell at `(CellX+dx, CellY+dy, CellZ+dz)` (`block`/`resource`/`cover`/`effect`/`submergedFluid` are `nil` when absent), or **`nil`** if that chunk is unloaded (or no streamer is bound) |
| `ctx:SetBlock(x, y, z, blockId, fluidLevel?)` | Sets block/fluid at the **absolute** world cell `(x, y, z)` — pass `ctx.CellX + dx` etc. for a relative cell; returns `bool` |
| `ctx:Clear(x, y, z)` | Clears voxel at absolute cell `(x, y, z)`; returns `bool` |
| `ctx:SetCover(x, y, z, coverId?)` / `ctx:SetEffect(x, y, z, effectId?)` | Mutates overlay layer at absolute cell; returns `bool` |
| `ctx:Schedule(x, y, z, delaySeconds?)` / `ctx:ScheduleSelf(delaySeconds?)` | Queues delayed `on_update` (absolute cell; delay optional) |
| `ctx:StepFluid()` | Runs one native fluid step for this cell (gravity, downhill spread, drainage, reactions); takes **no arguments**, returns `int` (cells mutated) |

## Dispatch order

```text
block → resource → cover → effect
```

Each owner's compiled script is checked for the event (via its `events` map, or
auto-discovery for the callbacks listed below). The first `ctx.Cancel = true` stops the chain.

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

## The `events` map (required for place/destroy, optional for auto-discovered hooks)

For the edit events — `on_place`, `on_destroy`, `on_before_place`, `on_before_destroy` —
dispatch resolves the event to a function name **only** through `events`:

```yaml
script:
  source: |
    function announce(ctx) ... end
  events:
    on_place: announce
```

A function named `on_place` is **not** called unless the map says so. The map also lets
you have helper functions with any names, and map several events to one handler. (An
`events` entry naming a missing function is logged and ignored.)

No map entry is needed for these callbacks — if a function with the same name exists in
the script, it is auto-discovered at compile time:

- `on_update` (cellular simulation)
- `on_save`, `on_load` (persistence)
- `on_ai_candidates`, `on_ai_decision` (Utility AI)
- `on_situation_entered`, `on_npc_speak` (NPC dialogue/situations)

An explicit `events` entry for one of these still wins over the auto-discovered name.

## Prefabs and scripts

Prefab definitions support a `script` block. Biome prop rules can scatter voxel models;
that does not imply the same block event callbacks as an interactive world edit. See
[Entities](/lua/entities) for entity prefab callbacks.

## Reference

- Authoring walkthrough: [Blocks, covers & materials](/guide/blocks#block-scripts)
- Content types: [Resources, effects & prefabs](/guide/content)
- Lua environment: [Lua overview](/lua/)
