---
title: The in-game editor
description: Carve, place, paint and sculpt the octree world while it is running.
---

# The in-game editor

The sample game bundles a complete terrain editor as an optional Lua module
(`Core.WorldEditor`). Press <kbd>F2</kbd> and the world becomes editable; press it again to
go back to playing. There is no separate tool, no export step, and undo works across
every operation.

Terrain editing itself is an engine capability (`World.Edit.*`). The module owns the
input, tool state and UI, so a game can omit it (`require`/`Init` from
`Scripts/main.lua`) or build its own editor on the same primitives.

::: tip The short version
<kbd>F2</kbd> to edit · scroll up = carve, down = place · <kbd>Ctrl</kbd>+scroll = detail ·
hold <kbd>F</kbd>/<kbd>R</kbd> + scroll = sculpt · <kbd>Ctrl</kbd>+<kbd>Z</kbd> undo.
:::

## Entering edit mode

Press <kbd>F2</kbd>. A compact panel appears at the bottom of the screen
(`Scripts/GUI/WorldEditor/init.lua`, with `components/ToolCards.lua` and
`components/Footer.lua`):

```text
World Editor                                       [LOCAL]
[Carve / Place]    [Face]    [Corner]    [Paint]
Cover   Effect   Undo   Redo   Exit
Grid 1m (d4)       Brush Stone       Step 0.125m
```

Reading the panel, row by row:

- **Header** — the title plus a `LOCAL`/`REMOTE` badge: `REMOTE` on a multiplayer
  client whose edits are sent to the server for validation (see the multiplayer note
  below).
- **Tool cards** — `Carve / Place`, `Face`, `Corner`, `Paint`. Click one to select it
  persistently.
- **Action bar** — `Cover`, `Effect`, `Undo`, `Redo`, `Exit` buttons. These buttons
  carry **no key hints** (the labels are plain button text); the keys still work —
  Cover <kbd>T</kbd>, Effect <kbd>G</kbd>, Undo <kbd>Ctrl</kbd>+<kbd>Z</kbd>, Redo
  <kbd>Ctrl</kbd>+<kbd>Y</kbd>, Exit <kbd>F2</kbd>.
- **Footer** — the current grid size/depth, brush name, and sculpt step.

Key hints: only **some** cards show one. The `Face` and `Corner` cards display your
configured binding (default <kbd>F</kbd> / <kbd>R</kbd>), because those hints follow
bindings; `Carve / Place` shows the static text `Scroll` and `Paint` shows the static
text `LMB/RMB`. So if you rebind Face/Corner, their card hints follow — the other
cards' hints do not change.

The cyan box is the current grid cell. A yellow outline marks the face you are aiming
at. Holding <kbd>F</kbd> or <kbd>R</kbd> highlights the corresponding tool and switches
the operation; releasing the key restores the tool you last clicked. Your reach is
`edit_reach` (default **64 units**), so you can work on a cliff from the air.

## The palette & unlimited brushes

Keys <kbd>1</kbd>–<kbd>8</kbd> select the first eight quick-slot brushes:

| Key | Default brush | Layers applied |
|---|---|---|
| <kbd>1</kbd> | dirt + grass | `dirt` block, `grass` cover |
| <kbd>2</kbd> | dirt | `dirt` |
| <kbd>3</kbd> | stone | `stone` |
| <kbd>4</kbd> | stone + copper | `stone` block, `copper` resource |
| <kbd>5</kbd> | sand | `sand` |
| <kbd>6</kbd> | wood | `wood` |
| <kbd>7</kbd> | water | `water` fluid |
| <kbd>8</kbd> | lava | `lava` fluid |

The brush registry is **unlimited and data-driven**. You can customize quick slots, define
named composite brushes in `engine.toml` (`[brushes]`), or register brushes dynamically
from Lua with `Brushes.Register(...)` — no C# edits required (see
[Adding brushes](#adding-brushes)).

## Carving and placing

Point at a surface and scroll.

- **Scroll up** — carve the targeted cell (remove it).
- **Scroll down** — place the selected brush into the adjacent cell.

Placing water or lava starts the fluid simulation: it spreads, falls and levels out.
Placing a solid block nearby wakes neighbouring fluid so it can flow around your dam.

## Detail: how fine the grid is

The world is an octree. A chunk is divided into cells of `chunkWorldSize / 2^depth`.
With the default `chunk_depth = 4`, a chunk is 16 world units wide:

| Depth | Cell size | Use for |
|---|---|---|
| 2 | 4.0 | Mass terrain moves |
| 3 | 2.0 | Broad shaping |
| 4 | 1.0 | Default building |
| 5 | 0.5 | Stairs, trims |
| 6 | 0.25 | Fine detail |
| 7 | 0.125 | Micro detail |

**Hold <kbd>Ctrl</kbd> and scroll** to move between depths. The selection box shrinks
with the grid, and the panel's Grid readout shows the current size.

::: warning Small cells add geometry
Very fine edits near a surface subdivide the octree around them. That is exactly what
makes sharp overhangs possible, but a whole mountain at depth 7 will cost more to mesh
than the same shape at depth 4.
:::

## Sculpting faces

Hold <kbd>F</kbd> and scroll. This **pushes or pulls the face you are aiming at**,
rather than adding or removing a whole cell.

- Scroll up pushes the face away from you.
- Scroll down pulls it toward you.

Hold <kbd>R</kbd> and scroll instead, and you move the nearest **corner** of that face,
which is how you make sloped roofs, ramps and irregular rock.

Faces and corners use the selected brush's block id, so sculpted surfaces continue the
material you are holding.

## Painting materials

Clicking paints instead of carving:

| Input | Effect |
|---|---|
| Left click | Paint the targeted **face** with the brush block |
| Right click | Paint the **whole block** — block, resource and cover from the brush |
| <kbd>T</kbd> | Cycle the cover of the targeted block |
| <kbd>G</kbd> | Cycle the surface effect of the targeted block |

Cover cycling walks the covers loaded from `Assets/Covers/`; effect cycling walks
`Assets/Effects/`. If nothing seems to change, aim at a different block — not every
material accepts every layer (for example, ore-bearing blocks and glass have their own
rules).

## Undo, redo and safety

Every edit is a command with a deterministic inverse. The streamer keeps an undo stack.

- <kbd>Ctrl</kbd>+<kbd>Z</kbd> — undo
- <kbd>Ctrl</kbd>+<kbd>Y</kbd> — redo

A batch operation (like painting a whole block) is one history entry. The panel's
Undo/Redo buttons enable whenever the local history has an entry. The same command model
is what validation uses to replay edits and verify the resulting world hash — see
[Editor commands](/engine/editor).

::: warning Multiplayer
Remote clients can use the editor UI, but every mutation is sent to the server as an
authoritative request (`Net.EditTerrainOp`) and revalidated there. Undo/redo history is
local to a host, so those buttons are disabled on remote clients. Enabling the editor
never grants noclip or server-side flight by itself.
:::

The Lua module API, tool-state model and custom-editor examples are on the
[World editor module](/lua/world-editor) page.

## Keyboard summary

| Input | Action |
|---|---|
| <kbd>F2</kbd> | Toggle edit mode |
| Click a tool card | Select Carve/Place, Face, Corner or Paint persistently |
| <kbd>Ctrl</kbd>+scroll | Grid detail |
| Scroll | Carve / place |
| <kbd>F</kbd>+scroll | Push/pull face |
| <kbd>R</kbd>+scroll | Push/pull corner |
| Left / right click | Paint face / block |
| <kbd>T</kbd> / <kbd>G</kbd> | Cycle cover / effect |
| <kbd>1</kbd>–<kbd>8</kbd> | Palette |
| <kbd>Ctrl</kbd>+<kbd>Z</kbd> / <kbd>Y</kbd> | Undo / redo |

## Adding brushes

Add or customize brushes directly in `engine.toml` under `[brushes]` using block, resource,
cover, and effect IDs joined with `+`. The first eight palette entries correspond to
the editor's number keys:

```toml
[brushes]
palette = ["dirt+grass", "dirt", "stone", "stone+copper", "sand", "wood", "water", "lava"]

# Named aliases (unlimited — usable in Lua, voxel prefabs, and buildable grids)
snowy_stone = "stone+snow"
mossy_cobble = "cobble+grass"
```

Or register new brushes at runtime from Lua without restarting:

```lua
Brushes.Register("snowy_cobble", "cobble+snow")
```

See [Brushes API](/lua/entities#brushes) and [`[brushes]` in engine.toml](/reference/engine-toml#brushes).

## Where edits live

Edits change the running world's octree. Use the `save` console command to persist them;
autosave and saving on clean exit are enabled by default. Only modified chunks are
stored, and undo/redo history is limited to the current session. See
[Saves & InitialData](/guide/persistence) for the save location and reset behavior.
