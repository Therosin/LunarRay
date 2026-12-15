---
title: Blocks, covers & materials
description: How block types are defined in YAML, how texture sets and fluid properties work, and how to give blocks Lua behaviour.
---

# Blocks, covers & materials

A block is a YAML file in `Assets/Blocks/`. The engine loads every `.yml`/`.yaml` in
that folder at startup, so adding a block means adding a file.

## A complete block

```yaml
# Assets/Blocks/moonstone.yml — copy Assets/Blocks/stone.yml and change id/name
id: moonstone
name: Moonstone
baseMaterial: stone
opacity: opaque
collision: solid
canHostCover: true
canContainResource: true
feather: short
biomeBlend: false
textures:
  all: Textures/Atlas/LunarRay/earth.png#0,1@2x2
```

Restart, and `moonstone` can be used by biome surface layers, templates and editor
palettes (after adding a brush) or painted by the generator.

## Fields

| Field | Values | Meaning |
|---|---|---|
| `id` | string | Unique id used by all other content and scripts |
| `name` | string | Human-readable name |
| `baseMaterial` | material id | Material key for tint/vertex-colour fallback (and the legacy manifest lookup in [Material folders](#material-folders)); current rendering comes from `textures` + overlays, not this field |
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

The shipped `Assets/Blocks/stone.yml` uses a single atlas tile — copy that shape:

```yaml
# Assets/Blocks/stone.yml (shipped)
textures:
  all: Textures/Atlas/LunarRay/earth.png#0,1@2x2
```

Single-image blocks work too — e.g. `Textures/Blocks/default_stone.png` (shipped under
`Assets/Textures/Blocks/`):

```yaml
textures:
  all: Textures/Blocks/default_stone.png
```

or per face (`top` / `bottom` / `sides`):

```yaml
textures:
  top: Textures/Blocks/default_stone.png
  bottom: Textures/Blocks/default_stone.png
  sides: Textures/Blocks/default_stone.png
```

You can also slice any grid sprite sheet / texture atlas without splitting PNGs, using the
inline `#col,row@colsxrows` suffix (`0`-indexed), as the shipped stone block does
(`earth.png#0,1@2x2` = column 0, row 1 of a 2×2 atlas):

```yaml
textures:
  all: Textures/Atlas/LunarRay/earth.png#0,1@2x2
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
baseMaterial: lava
opacity: translucent
collision: fluid
alpha: 0.92
textures:
  all: Textures/Atlas/LunarRay/wilds.png#0,1@2x2
fluid:
  maxLevel: 7
  spreadRange: 3
  viscosity: 4
  renewable: false
  damagePerSec: 8
  flowingTexture: Textures/Fluids/default_lava_flowing_animated.png
simulation:            # generic cellular-update scheduler for this block
  activation:
    - on_load_exposed
    - on_neighbor_changed
  interval: 0.75       # seconds between updates for this block (water uses 0.25)
script:
  file: Content/Lava.lua   # Scripts/Content/Lava.lua — delegates to ctx:StepFluid()
  events:
    on_update: update
```

The block above mirrors the shipped `Assets/Blocks/lava.yml`; `water.yml` has the same
shape with `interval: 0.25`, `Textures/Atlas/LunarRay/wilds.png#1,1@2x2`, and
`Content/Water.lua`.

| Fluid field | Meaning |
|---|---|
| `maxLevel` | Number of fill levels simulated (higher = deeper ponds) |
| `spreadRange` | How many cells the fluid may travel sideways |
| `viscosity` | Resistance; also slows the player swimming in it |
| `renewable` | Whether source cells may refill |
| `damagePerSec` | Damage dealt while submerged (0 = harmless) |
| `flowingTexture` | Animated texture used while moving |
| `simulation.activation` | When the block's cellular update wakes: e.g. `on_load_exposed`, `on_neighbor_changed` |
| `simulation.interval` | Seconds between this block's updates (water `0.25`, lava `0.75` in the shipped files) |
| `script.events.on_update` | Lua handler run by the simulation scheduler; the shipped `Scripts/Content/Water.lua`/`Lava.lua` just call `ctx:StepFluid()` — override the file/event to customise flow. See [Block events](/lua/block-events) |

Fluid/cellular simulation is a global toggle: `[simulation] enabled` in `engine.toml`
(legacy `[performance] fluid_simulation` still maps onto it — see
[engine.toml](/reference/engine-toml)).

### Opacity, collision and pass order

- `opaque` — solid render pass; nothing behind it is drawn.
- `cutout` — alpha-tested pass; leaves and glass-like blocks.
- `translucent` — sorted pass, after opaque and cutout; water, lava, stained glass.
- `collision: none` — decorative blocks the player passes through.
- `collision: fluid` — triggers swim sensors, buoyancy and optional damage.

## How block rendering actually picks textures

You do **not** create a per-material folder for a block. Current rendering is driven by
the block's own `textures` plus any resource, cover and effect overlays, composed into
layered per-face textures by the terrain material cache / layered texture compositor
(`core/Renderer/TerrainMaterialCache.cs`). That's why `Assets/Blocks/stone.yml` gets its
look from one line — `Textures/Atlas/LunarRay/earth.png#0,1@2x2` — and why a leaf can be
"grass-covered cracked stone with a copper vein" without becoming separate objects.

`baseMaterial` is therefore **not** the texture source for a block. It survives as the
material key used for vertex-colour/tint fallback (e.g. `stone`, `grass`, `water` get
built-in fallback colours) and for the legacy manifest lookup:

::: warning Legacy material manifests (fallback only)
If a `Materials/<id>/material.yml` manifest exists under `Assets/`, the terrain material
cache consults it as a legacy fallback when no layered texture was composed for that
material key. The shipped `package/Assets/` contains **no** such folder — don't author
new blocks expecting a manifest folder to drive their look. Put textures on the block's
`textures` (and overlays on resources/covers/effects) instead.
:::

Reusing `baseMaterial: stone` in the `moonstone` example above just says "fall back to
stone's key if no texture resolves" — the visible surface still comes from the block's
own `textures`.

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
  all: Textures/Atlas/LunarRay/earth.png#0,0@2x2
script:
  source: |
    function on_destroy(ctx)
      ctx:Log("Dirt broken at " .. string.format(
        "(%.1f, %.1f, %.1f)", ctx.WorldX, ctx.WorldY, ctx.WorldZ))
    end
  events:
    on_destroy: on_destroy
```

Or keep the code in a file under `Scripts/` (looked up in the scripts VFS first, then
assets) — the shipped fluids do exactly this with `Content/Water.lua` / `Content/Lava.lua`.
The file below is yours to create at `Scripts/Content/moonstone.lua`:

```yaml
script:
  file: Content/moonstone.lua   # Scripts/Content/moonstone.lua — create this file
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
