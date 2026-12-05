---
title: The in-game editor
description: Carve, place, paint and sculpt the octree world while it is running.
---

# The in-game editor

LunarRay's editor is always in the executable. Press <kbd>B</kbd> and the world becomes
editable; press it again to go back to playing. There is no separate tool, no export
step, and undo works across every operation.

::: tip The short version
<kbd>B</kbd> to edit · scroll up = carve, down = place · <kbd>Ctrl</kbd>+scroll = detail ·
hold <kbd>F</kbd>/<kbd>R</kbd> + scroll = sculpt · <kbd>Ctrl</kbd>+<kbd>Z</kbd> undo.
:::

## Entering edit mode

Press <kbd>B</kbd>. The HUD turns cyan and starts reporting:

```text
EDIT | Grid: 1 (d4) | Brush: stone | Undo/Redo: 0/0
Target: (23.5, 41.0, 18.5) | Block: dirt | Cover: grass
```

The cyan box is the current grid cell. A yellow outline marks the face you are aiming
at. Your reach is `edit_reach` (default **64 units**), so you can work on a cliff from
the air.

## The palette

Keys <kbd>1</kbd>–<kbd>8</kbd> select a brush:

| Key | Brush | Layers applied |
|---|---|---|
| <kbd>1</kbd> | dirt + grass | `dirt` block, `grass` cover |
| <kbd>2</kbd> | dirt | `dirt` |
| <kbd>3</kbd> | stone | `stone` |
| <kbd>4</kbd> | stone + copper | `stone` block, `copper` resource |
| <kbd>5</kbd> | sand | `sand` |
| <kbd>6</kbd> | wood | `wood` |
| <kbd>7</kbd> | water | `water` fluid |
| <kbd>8</kbd> | lava | `lava` fluid |

The palette is built in. Blocks you add in `Assets/Blocks/` exist for generation and
YAML content, but to put one on the brush bar you extend the palette in
`Program.cs` (see [Adding a brush](#adding-a-brush)).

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
with the grid, and the HUD shows the current size.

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

A batch operation (like painting a whole block) is one history entry. The HUD shows
`Undo/Redo` counts. The same command model is what validation uses to replay edits and
verify the resulting world hash — see [Editor commands](/engine/editor).

## Keyboard summary

| Input | Action |
|---|---|
| <kbd>B</kbd> | Toggle edit mode |
| <kbd>Ctrl</kbd>+scroll | Grid detail |
| Scroll | Carve / place |
| <kbd>F</kbd>+scroll | Push/pull face |
| <kbd>R</kbd>+scroll | Push/pull corner |
| Left / right click | Paint face / block |
| <kbd>T</kbd> / <kbd>G</kbd> | Cycle cover / effect |
| <kbd>1</kbd>–<kbd>8</kbd> | Palette |
| <kbd>Ctrl</kbd>+<kbd>Z</kbd> / <kbd>Y</kbd> | Undo / redo |

## Adding a brush

Open `Program.cs` and find the palette near the top:

```csharp
private static readonly EditPaletteEntry[] Palette =
[
    new("dirt+grass", "dirt", null, "grass"),
    new("dirt", "dirt"),
    new("stone", "stone"),
    new("stone+copper", "stone", "copper"),
    new("sand", "sand"),
    new("wood", "wood"),
    new("water", "water"),
    new("lava", "lava"),
];
```

Add an entry using an asset id from `Assets/Blocks/`, `Assets/Resources/` and
`Assets/Covers/`:

```csharp
new("glass", "glass"),
new("snowy stone", "stone", null, "snow"),
```

The list is fixed at eight entries because <kbd>1</kbd>–<kbd>8</kbd> index it directly;
replace an entry rather than growing the list.

## Where edits live

Edits exist in the running world's octree. LunarRay does not currently ship a world-save
format; the deterministic command history is the foundation for one. For now, treat
hand-built structures as something to recreate or record — or contribute the save layer
(see [Chunk streaming](/engine/streaming) for the journal primitives that already exist).
