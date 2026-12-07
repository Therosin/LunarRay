---
title: Blocks, covers & materials
description: How block types are defined in YAML, how texture sets and fluid properties work, and how to give blocks Lua behaviour.
---

# Blocks, covers & materials

A block is a YAML file in `Assets/Blocks/`. The engine loads every `.yml`/`.yaml` in
that folder at startup, so adding a block means adding a file.

## A complete block

```yaml
# Assets/Blocks/moonstone.yml
id: moonstone
name: Moonstone
baseMaterial: stone
opacity: opaque
collision: solid
canHostCover: true
canContainResource: true
alpha: 1.0
feather: short
biomeBlend: false
textures:
  all: .local/textures/modern/default_stone.png
```

Restart, and `moonstone` can be used by biome surface layers, templates and editor
palettes (after adding a brush) or painted by the generator.

## Fields

| Field | Values | Meaning |
|---|---|---|
| `id` | string | Unique id used by all other content and scripts |
| `name` | string | Human-readable name |
| `baseMaterial` | material id | Render material folder under `Assets/Materials/<id>/`; biomes also use this as their `material` |
| `textures` | map | Texture paths inside the **assets** VFS |
| `opacity` | `opaque`, `cutout`, `translucent` | Render pass and sorting behaviour |
| `collision` | `solid`, `fluid`, `none` | How the player and physics treat the block |
| `canHostCover` | bool | Whether covers (grass, snow) can sit on it |
| `canContainResource` | bool | Whether ore/resources can be embedded in it |
| `alpha` | 0–1 | Overall transparency for translucent blocks |
| `feather` | `none`, `short`, `medium` | How far the block blends into its surroundings |
| `biomeBlend` | bool | Allow organic biome colour blending on this block |
| `fluid` | map | Fluid simulation + damage properties |
| `script` | map | Lua behaviour (see below) |

### Textures & Sprite Sheet Atlases

```yaml
textures:
  all: Textures/Blocks/default_stone.png
```

or per face:

```yaml
textures:
  top: Textures/Blocks/default_tree_top.png
  bottom: Textures/Blocks/default_tree_top.png
  sides: Textures/Blocks/default_wood.png
```

You can also slice any grid sprite sheet / texture atlas (`16×16` default or any `cols×rows`) without splitting PNGs — using either explicit YAML keys or inline `#col,row@colsxrows` syntax (`0`-indexed):

```yaml
textures:
  all: Textures/Blocks/SM0201/t000.png
  atlasCols: 16
  atlasRows: 16
  topTile: [2, 0]
  sidesTile: [2, 1]
  bottomTile: [2, 2]

# Or inline on any texture string across blocks, resources, covers, foliage, and prefabs:
#   all: Textures/Blocks/DirtySpaceRedux/64/t001.png#5,11@16x16
```

Paths are **relative to the assets folder** (`Assets/`).

### Feathering

`feather` controls the small-scale surface ramp between materials:

- `none` — crisp edge. Use for crafted blocks, ore and anything that must stay sharp.
- `short` — one ring, roughly 1–2 blocks of transition.
- `medium` — two rings, roughly 3–4 blocks, for natural ground.

Wide biome-border blending is separate and is controlled by `biomeBlend`; resources
always stay crisp. This is why a copper vein keeps a hard edge while grass fades into
dirt over several metres.

### Fluids

```yaml
id: lava
name: Lava
opacity: translucent
collision: fluid
alpha: 0.92
textures:
  all: .local/textures/modern/default_lava.png
fluid:
  maxLevel: 7
  spreadRange: 3
  viscosity: 4
  renewable: false
  damagePerSec: 8
  flowingTexture: .local/textures/modern/default_lava_flowing_animated.png
```

| Fluid field | Meaning |
|---|---|
| `maxLevel` | Number of fill levels simulated (higher = deeper ponds) |
| `spreadRange` | How many cells the fluid may travel sideways |
| `viscosity` | Resistance; also slows the player swimming in it |
| `renewable` | Whether source cells may refill |
| `damagePerSec` | Damage dealt while submerged (0 = harmless) |
| `flowingTexture` | Animated texture used while moving |

Fluid simulation is a global toggle: `[performance].fluid_simulation` in `engine.toml`.

### Opacity, collision and pass order

- `opaque` — solid render pass; nothing behind it is drawn.
- `cutout` — alpha-tested pass; leaves and glass-like blocks.
- `translucent` — sorted pass, after opaque and cutout; water, lava, stained glass.
- `collision: none` — decorative blocks the player passes through.
- `collision: fluid` — triggers swim sensors, buoyancy and optional damage.

## Material folders

`baseMaterial` points at a render material manifest:

```text
Assets/Materials/grass/
├─ material.yml
├─ top.png
├─ sides.png
└─ bottom.png
```

```yaml
# Assets/Materials/grass/material.yml
type: block
top: Materials/grass/top.png
sides: Materials/grass/sides.png
bottom: Materials/grass/bottom.png
```

Biomes choose a material (`material: grass`), and generated surfaces inherit it. The
mesher composes per-face texture atlases from the block's `textures` plus any resource,
cover and effect overlays.

You can reuse an existing material folder for a new block — that is what the
`moonstone` example above does with `baseMaterial: stone`.

## Block scripts

Any block, resource, cover, effect or prefab can carry Lua. Inline is easiest:

```yaml
id: dirt
name: Dirt
baseMaterial: dirt
opacity: opaque
collision: solid
canHostCover: true
canContainResource: true
textures:
  all: .local/textures/modern/default_dirt.png
script:
  source: |
    function on_destroy(ctx)
      ctx:Log("Dirt broken at " .. string.format(
        "(%.1f, %.1f, %.1f)", ctx.WorldX, ctx.WorldY, ctx.WorldZ))
    end
  events:
    on_destroy: on_destroy
```

Or keep the code in a file:

```yaml
script:
  file: Scripts/Content/moonstone.lua   # looked up in scripts VFS first, then assets
  events:
    on_before_place: guard_place
    on_place: announce
```

### Events

| Event | When | Can cancel? |
|---|---|---|
| `on_before_destroy` | Before a block is removed | Yes — set `ctx.Cancel = true` |
| `on_destroy` | After removal, with the old layers | No |
| `on_before_place` | Before a new block is written | Yes — set `ctx.Cancel = true` |
| `on_place` | After placement | No |

Dispatch order is **block → resource → cover → effect**. A cancel stops the chain and
the operation.

::: warning The `events` map is required
The engine compiles your script and then looks up each event's function name through
`events`. A function named `on_destroy` is not called automatically unless
`events.on_destroy` points at it. This keeps handler names free for your own use.
:::

### The context object

Every handler receives one argument, `ctx`:

| Field | Type | Meaning |
|---|---|---|
| `EventName` | string | e.g. `on_destroy` |
| `BlockId` | string? | Block at that cell |
| `ResourceId` | string? | Embedded resource |
| `CoverId` | string? | Surface cover |
| `EffectId` | string? | Surface effect |
| `WorldX`, `WorldY`, `WorldZ` | number | Centre of the cell, world space |
| `Face` | string | Face that was targeted |
| `Cancel` | bool | Set to `true` during `on_before_*` to abort |
| `:Log(message)` | method | Writes to the engine log (and thus the console) |

```lua
function guard_place(ctx)
  if ctx.CoverId == "grass" then
    ctx:Log("The moon rejects grass here.")
    ctx.Cancel = true
  end
end
```

### What scripts can reach

Each script is compiled once into its own namespace, but engine globals are visible:
`World`, `Tasks`, `GameKeys`, `Conditions`, `Screen`, `Player`, `print`, and your
modules via `require`. Per-block state should live in upvalues or a `GameKeys` entry,
not in a shared global.

```lua
local mined = 0

function on_destroy(ctx)
  mined = mined + 1
  if mined == 10 then
    print("A vein has collapsed somewhere...")
  end
end
```

## A practical workflow

1. Copy an existing block YAML.
2. Change `id` and `name`.
3. Point `textures` at your image (or reuse the bundled pack).
4. Choose `opacity`, `collision` and `feather` to match the material.
5. Add it to a biome's `surfaceLayers` (see [Biomes](/world/biomes)) or to the editor
   palette.
6. Restart and test.

Next: [resources, effects and prefabs](/guide/content).
