---
title: Biomes
description: Author a biome — categories, macro symbols, terrain shaping, landform rules and surface layers.
---

# Biomes

A biome is one YAML file in `Assets/World/Biomes/`. At startup the engine loads every
`.yml`/`.yaml` there and, unless `init.lua` pins a list, uses **all of them**.

```lua
world = {
  -- omit or empty = auto-discover every biome file
  -- biomes = { "Plains", "Highlands" },
  biome_region_size = 256,
  organic_biomes = true,
}
```

## A complete biome

```yaml
name: Plains
category: Temperate
material: grass
relativeToSeaLevel: true

macroGridSize: 128
biomeRegionWorldSize: 256
macroSmoothPasses: 4
macroWarpStrength: 8.5
templateScatterCount: 5

templateCategories:
  - Temperate
templates:
  - Broad Valley
  - Highland Strip

symbolHeights:
  ".": -3
  "0": 2
  "1": 5
  "2": 9
  "3": 14
  "4": 20

terrain:
  baseHeight: 5
  relief: 4.0
  featureWidth: 78
  roughness: 0.52
  ridgeSharpness: 0.08
  octaves: 4
  lacunarity: 2.05
  terraces: 0

rules:
  - type: valley_floor
    height: 6
    amplitude: 2.2

surfaceLayers:
  - block: stone
    minSlope: 1.35
    allowOres: true
  - block: gravel
    maxHeight: -1.5
    noiseMin: 0.72
    noiseScale: 10
  - block: sand
    maxHeight: 1.5
    maxSlope: 1.15
  - block: dirt
    cover: grass
    minHeight: 1.5
```

## Identity and scale

| Field | Meaning |
|---|---|
| `name` | Unique biome id; referenced by `init.lua` and the provider |
| `category` | Template filter group (matched by `templateCategories`) |
| `material` | Default material **id** (texture/atlas resolution key, e.g. `grass`, `stone`, `sand`) — not a folder; there is no `Assets/Materials/`. Blank/absent falls back to `grass` (`BiomeAssetCatalog`) |
| `relativeToSeaLevel` | `true` adds sea level to all authored heights |
| `macroGridSize` | Symbol grid cells per region (power of two, 32–512) |
| `biomeRegionWorldSize` | World units covered by one macro region |
| `macroSmoothPasses` | Symbol-smoothing passes before sampling |
| `macroWarpStrength` | Organic distortion of the region's structure |
| `templateScatterCount` | Number of template placements attempted per region |

## Symbols and heights

The macro grid stores **symbols**, not numbers. A symbol can be:

- `.` — water/ocean marker by convention,
- a digit or number (`0`…`4`),
- any custom string used by a template.

`symbolHeights` maps a symbol to a height in blocks:

```yaml
symbolHeights:
  ".": -3     # below sea level
  "0": 2
  "1": 5
  "2": 9
  "3": 14
  "4": 20
```

With `relativeToSeaLevel: true`, add sea level to every value. Unknown symbols fall
back to `terrain.baseHeight` (and numeric symbols scale by `terrain.relief`).

::: tip Symbol heights drive the shape
If a biome feels flat, widen the spread between `symbolHeights`. If mountains look
terraced, add more distinct numbers or smooth the macro grid.
:::

## Templates

Templates are 32×32 authored fragments. A biome can select them by **category** (all
matching templates, weighted) and/or by explicit **name**:

```yaml
templateCategories:
  - Temperate
templates:
  - Broad Valley
  - Highland Strip
```

The explicit list is optional; categories are the usual path. Templates are placed with
rotation and mirroring and can force ocean cells. See [Templates](/world/templates).

## Stamps

Heightfield stamps can be selected by category or name:

```yaml
stampCategories:
  - Canyon
stamps:
  - Canyon Fork
  - Tabletop Mesa
```

Stamps add large-scale features independent of the symbol grid. See [Stamps](/world/stamps).

## Terrain profile

The terrain profile fills unfilled macro cells and adds continuous detail.

| Field | Range / default | Effect |
|---|---|---|
| `baseHeight` | number | Baseline surface height |
| `relief` | number | Vertical range of generated variation |
| `featureWidth` | blocks | Horizontal size of features (larger = broader) |
| `roughness` | 0..1 | Noise persistence; higher = busier |
| `ridgeSharpness` | 0..1 | Ridge emphasis; higher = sharper peaks |
| `octaves` | int | Noise octaves |
| `lacunarity` | float | Frequency multiplier per octave |
| `terraces` | int | 0 = off; positive = stepped plateaus |

Plain-English aliases are intentional: `featureWidth`, `roughness`, `ridgeSharpness`
and `terraces` override the lower-level `frequency`, `persistence`, `ridgeStrength`
and `terraceSteps` when present.

## Landform rules

Rules are applied after stamps and micro-detail, in order.

```yaml
rules:
  - type: valley_floor
    height: 6
    amplitude: 2.2
  - type: canyon_cut
    height: 18
    width: 115
    depth: 26
  - type: clamp_min
    height: 1.5
```

| `type` | Uses | Effect |
|---|---|---|
| `clamp_min` | `height` | Raise anything below the line |
| `clamp_max` | `height` | Lower anything above the line |
| `noise_offset` / `wave` | `height`, `amplitude`, `frequency` | Add smooth noise displacement |
| `plateau` / `mesa_plateau` | `height`, `amplitude` | Flatten peaks above a line |
| `valley_floor` | `height`, `amplitude` | Lift low ground toward a floor |
| `canyon_cut` | `height`, `width`, `depth`, `amplitude` | Carve winding flat-bottomed canyons |

Heights in rules are offset by sea level when `relativeToSeaLevel` is true.

## Surface layers

Order matters: the **first matching layer wins**. Layers are evaluated top to bottom.

```yaml
surfaceLayers:
  - block: stone
    cover: snow
    minHeight: 50
    maxSlope: 1.25
    noiseJitter: 4.5
    allowOres: true

  - block: stone
    minSlope: 1.25
    allowOres: true

  - block: gravel
    maxHeight: -1.5
    noiseMin: 0.72
    noiseScale: 10

  - block: sand
    maxHeight: 1.5
    maxSlope: 1.10

  - block: dirt
    cover: grass
    minHeight: 1.5
```

| Field | Meaning |
|---|---|
| `block` | Block id from `Assets/Blocks/` |
| `cover` | Optional cover id |
| `minHeight`, `maxHeight` | Elevation band, relative to sea level when enabled |
| `minSlope`, `maxSlope` | Slope band (higher = steeper) |
| `noiseMin`, `noiseMax` | Smooth noise gate for patchy layers |
| `noiseScale` | Noise feature size |
| `noiseJitter` | Extra scatter on the band edges (snow lines, etc.) |
| `allowOres` | Let resources generate inside this layer |
| `strataBlocks` | Ordered repetition for cliff strata (e.g. sand/gravel/stone bands) |

A layer that matches no condition does nothing; always finish with a catch-all (usually
dirt + grass) so no cell is left unassigned.

### Slope intuition

Slope is measured from the terrain derivative. As a rough guide:

- `< 0.7` — gentle ground
- `0.7 – 1.0` — rolling hills
- `> 1.2` — cliffs and steep faces

Stone/snow layers are usually gated on high slope, sand on low elevation, and grass on
the middle band.

## Caves and aquifers

An optional top-level `caves:` block opts a biome into underground generation.
It is **off by default** (`enabled: false` in `BiomeCaveSettings`); when disabled,
no caves are seeded or carved in that biome. Example (`Canyonlands.yml`):

```yaml
caves:
  enabled: true
  density: 0.62
  minY: 4
  minDepthBelowSurface: 4
  surfaceOpeningChance: 0.38
  cheeseStrength: 0.58
  spaghettiStrength: 0.74
  noodleStrength: 0.48
  aquiferChance: 0.14
  allowLava: true
  lavaMaxY: 14
```

| Field | Default | Clamped to | Meaning |
|---|---|---|---|
| `enabled` | `false` | — | Master switch; biome opts in explicitly |
| `density` | `0.55` | 0–2 | Overall cave density: carve strength and seed-spawn chance scale with it |
| `minY` | `4` | ≥ 1 | Lowest Y caves/floors may reach (bedrock floor) |
| `minDepthBelowSurface` | `4` | ≥ 0 | Keep 3D-noise caves this far below the surface (surface openings fade in over it) |
| `surfaceOpeningChance` | `0.25` | 0–1 | Chance a seeded cave starts as a surface opening instead of a buried seed |
| `cheeseStrength` | `0.55` | 0–1.5 | Large irregular chambers from thresholded 3D noise |
| `spaghettiStrength` | `0.70` | 0–1.5 | Intersecting near-zero noise bands — long winding passages |
| `noodleStrength` | `0.45` | 0–1.5 | Narrower, higher-frequency passages |
| `aquiferChance` | `0.22` | 0–1 | Chance a deep cave region floors with a flat aquifer basin (fluid pools settled on the bedrock floor) |
| `allowLava` | `false` | — | Let aquifer basins fill with lava instead of water |
| `lavaMaxY` | `18` | ≥ 1 | Lava only where the basin top is at or below this Y |

How it plays out (`CaveMacroWorld`):

1. **Seeds** — per-region rolls place cave seeds (chance scales with `density` and
   the placing template's seed weight); a seed may prefer a surface opening.
2. **Carving** — below the surface, cheese chambers are carved first, then
   spaghetti and noodle bands where not already carved, all faded by depth,
   `minY` floor and `density`.
3. **Aquifers** — deep enough regions (`depthBelowSurface > 8`) may floor with a
   flat basin at `minY + 3.5` that fills with water, or lava when `allowLava`
   and the basin is at/below `lavaMaxY`.

Templates can veto this locally with their top-level `caves:` hint
(`suppress_caves`, `allow_seeds`, …) — see [Templates](/world/templates#cave-hints).

::: tip Tuning
Too many surface holes? Lower `surfaceOpeningChance` or raise
`minDepthBelowSurface`. Want lava lakes? `allowLava: true` with a low
`lavaMaxY` keeps lava deep. No caves at all? Check `enabled: true` first — it
defaults off.
:::

## Props

Optional `props:` rules scatter deterministic, chunk-seeded voxel models (trees, boulders,
cairns) across the biome surface. Placement repeats across sessions only while the world
seed, **rule order/ids**, biome definition and terrain inputs stay unchanged — inserting or
reordering rules changes the per-rule hash stream, so harvested-prop IDs from older saves
may no longer match. Untouched props are **never persisted**; only harvested/removed IDs
land in `prop_deltas.json`.

```yaml
props:
  - id: oak_tree
    model: Prefabs/Props/oak_tree.yml
    density: 0.45
    minHeight: 2.0
    maxHeight: 36.0
    maxSlope: 0.55
    voxelScale: 0.85
    scaleMin: 0.85
    scaleMax: 1.25
    minSpacing: 8.0
    randomYaw: true
```

| Field | Default | Meaning |
|---|---|---|
| `id` | `prop_<index>` | Stable rule id used in deterministic prop IDs |
| `model` | — | VFS path to an AssetStudio `.yml` model |
| `density` | `0.25` | Expected placement candidates per chunk column (`0–6`). Biome, height, spacing, and slope checks can reject candidates. |
| `minHeight`, `maxHeight` | `1.8`, `140` | Elevation band, relative to sea level when `relativeToSeaLevel` is set |
| `maxSlope` | `0.65` | Reject steeper ground |
| `voxelScale` | `0.72` | Base voxel scale for the placed model |
| `scaleMin`, `scaleMax` | `0.85`, `1.25` | Extra per-instance uniform scale range |
| `minSpacing` | `6.5` | Minimum horizontal spacing between props in the same column |
| `randomYaw` | `true` | Randomize Y rotation per instance |

Placed props render through the Opaque → Cutout → Translucent passes using shared GPU
prototypes, cast shadows inside `shadow_distance`, and are matched against the local
terrain biome/slope **at generation time**. Scatter results are cached per chunk column,
so editing terrain later does not remove an already-generated prop; the cache refreshes on
world load or seed change. Materials keep vertex AO and double-sided alpha testing, so
`opacity: cutout` leaf blocks (e.g. `leaves`) read as crisp foliage.

From Lua, inspect or harvest them with `World.Props.*` — see the
[World API](../lua/world.md#biome-props). `World.Props.ConvertToEntity(propId)` replaces a
procedural prop with a live editable voxel entity at the same transform and records the delta.
Conversion entities carry a `prop_delta:<id>` tag, so if the delta file write fails the next
load re-applies the removal from the entity itself instead of regenerating the prop.

## Category conventions

Categories are arbitrary strings, but the bundled content uses:

| Category | Used by |
|---|---|
| `Temperate` | Plains, Highlands |
| `Foothills` | Foothills |
| `Canyon` | Canyonlands |
| `Alpine` | Mountains, alpine stamps |
| `Coastal` | Islands-related templates |
| `Volcanic` | Volcanic biome, `VolcanicCalderaField` template, lava/caldera stamps |
| `Wetlands` | Wetlands biome, `MarshIslands` template, marsh/floodplain stamps |

`templateCategories` and `stampCategories` must match the `category` in those files.

## Adding a biome

1. Copy `Plains.yml` to `MyBiome.yml`.
2. Rename `name` and set `material`.
3. Choose `templateCategories` (or explicit `templates`).
4. Set `symbolHeights` with the spread you want.
5. Tune `terrain` and `rules`.
6. Write `surfaceLayers` from highest/steepest to the catch-all.
7. Optionally add `props:` scatter rules (see [Props](#props)).
8. Restart. Omit `world.biomes` in `init.lua` to auto-discover it, or add its name.

::: tip Preview without walking
The engine has an offline preview CLI used for asset iteration:

```sh
dotnet run --project LunarRay.csproj -- --preview-biome Plains --seed 1337 --size 512 --res 512
```

Output PNGs land in `previews/` by default; `--out` changes the folder. The same CLI
supports `--preview-template`, `--preview-stamp` and `--preview-world`.
:::

## Advanced reference

The following fields are still accepted for finer control and are what
`BiomeTerrainProfile` reads directly:

| YAML key | Default | Maps to |
|---|---|---|
| `frequency` | 0.02 | Feature frequency (unless `featureWidth` is set) |
| `persistence` | 0.5 | Noise persistence (unless `roughness` is set) |
| `ridgeStrength` | 0 | Ridge strength (unless `ridgeSharpness` is set) |
| `terraceSteps` | 0 | Terrace steps (unless `terraces` is set) |

Biome `rules` are applied to the composed height, not to individual symbols. That is
why a `canyon_cut` can cut through a stamp and a template at the same time.
