---
title: Templates
description: Author 32×32 symbolic terrain fragments that biomes scatter, rotate and mirror.
---

# Templates

A template is a small, authored map of the terrain's **structure**. It is not a whole
biome and it has no absolute position: the biome scatters it, rotates it and mirrors
it, then fills the gaps generatively.

```text
Template (32×32 symbols)
      ↓ scattered into
Biome macro grid (128×128 symbols)
      ↓ sampled by
Octree chunks
```

Files live in `Assets/World/Templates/` as `.yaml` or `.yml`.

## A complete template

```yaml
name: Highland Strip
description: A strip of highland hills surrounded by ocean.
category: Temperate

options:
  size: 32
  weight: 1.0

caves:
  # Top-level cave hint (not under generator:) — see Cave hints below.
  suppress_caves: false

generator:
  # Keep '.' (ocean) cells exactly where they are.
  # When false, they are treated as unfilled and may become land.
  force_ocean_generation: true

  overrides:
    # Supported terrain overrides:
    - type: terrain_height
      minHeight: 10
      maxHeight: 30
    - type: terrain_relief
      minRelief: 0.5
      maxRelief: 1.4

template_grid: |
  . . . . . . . . . . . . . . . . . . . . . . . . . . . . . . . .
  . . . . . . . . . . . . . . . . . . . . . . . . 0 0 0 0 0 0 0 0
  ...
```

## The symbol grid

- The grid is `options.size` × `options.size` cells. The default is **32**.
- Rows are separated by newlines; cells are separated by spaces.
- Every row must contain exactly `size` cells. A malformed grid is skipped with a log
  warning.
- Symbols are free-form. `0`–`4` and `.` are conventions; a biome maps whatever symbols
  you use through `symbolHeights`.
- `.` means "ocean/empty" by convention and is the only symbol affected by
  `force_ocean_generation`.

::: tip Design symbols for your biome
A template only supplies symbols. The biome decides what they *mean*. That is why the
same `0..4` fragment can be gentle plains in one biome and a plateau in another — see
`symbolHeights` in [Biomes](/world/biomes#symbols-and-heights).
:::

## Fields

| Field | Meaning |
|---|---|
| `name` | Unique template name; biomes reference it by this |
| `description` | Free text, shown in tooling and previews |
| `category` | Group matched by a biome's `templateCategories` |
| `options.size` | Grid edge length in cells |
| `options.weight` | Selection weight when a biome has several templates |
| `generator.force_ocean_generation` | Fix `.` cells so WFC/fill cannot claim them |
| `generator.overrides` | Local shaping hints applied inside the placed fragment |
| `caves.*` | Top-level cave hint for cells this template occupies — see [Cave hints](#cave-hints) |
| `template_grid` | The symbol map |

## Cave hints

Templates carry an optional **top-level** `caves:` hint (sibling of `generator:`,
snake_case keys; `TemplateCaveHint` in `BiomeGenerationDefinitions.cs`, parsed in
`TemplateAssetCatalog.cs`). It lets a fragment veto or invite the host biome's
cave generation where it is placed — see the biome acts on `caves:` in
[Biomes](/world/biomes#caves-and-aquifers).

```yaml
caves:
  allow_seeds: false
  suppress_caves: true
# (package/Assets/World/Templates/MarshIslands.yaml)
```

| Key | Default | Effect where this template is placed |
|---|---|---|
| `suppress_caves` | `false` | No cave carving at all in those cells, and no cave seeds spawn there |
| `allow_seeds` | `true` | `false`: cave seeds do not spawn inside the fragment (existing noise carving is unaffected unless `suppress_caves` is also set) |
| `seed_weight` | `1.0` | Scales this fragment's cave seed-spawn chance |
| `prefer_surface_opening` | `false` | Seeds placed here prefer starting as surface openings |

Aggregation (`BiomeMacroWorld.SampleTemplateCaveHint`): when several placements
overlap a cell, `suppress_caves` wins if **any** placed fragment sets it,
`allow_seeds` is dropped if any fragment disallows seeds, `prefer_surface_opening`
wins if any sets it, and the seed weight is the maximum. Cave carving itself
checks the aggregated hint per cell (`CaveMacroWorld`), so suppression is exact,
not sampled.

## Placement behaviour

For each biome region the generator:

1. Resolves the allowed templates from explicit names plus categories (falling back to
   the biome's own category, then to every template).
2. Picks `templateScatterCount` templates by weight.
3. Places each at a seeded position, optionally rotated by 90° and mirrored.
4. Marks fixed cells (non-`.` cells, plus `.` when `force_ocean_generation` is on).
5. Fills the rest with symbols derived from the biome's terrain profile and a
   deterministic symbolic fill.

The same seed, biome and template files always place the same fragments in the same
places.

## Overrides

Overrides adjust the height of the cells that the template occupies.

### `terrain_height`

```yaml
- type: terrain_height
  minHeight: 10
  maxHeight: 30
```

Chooses a deterministic height between the bounds per cell, giving the fragment a
consistent elevation band rather than following the surrounding terrain.

### `terrain_relief`

```yaml
- type: terrain_relief
  minRelief: 0.5
  maxRelief: 1.4
```

Scales the fragment's variation around the biome's `baseHeight`. Values below `1` flatten
it; above `1` exaggerate it.

::: warning `tree_density` is parsed but not applied
Older sample templates include `tree_density` overrides. They load, but no runtime
system consumes them yet. Use `terrain_height` and `terrain_relief` for effects that
currently work.
:::

## Creating a template

1. Decide the shape and its symbol vocabulary.
2. Draw it on a 32×32 grid (spreadsheet, text editor, anything).
3. Paste it under `template_grid: |`, rows separated by newlines.
4. Give it a `category` your biome selects.
5. Add the name or category to the biome.
6. Optionally add a top-level `caves:` hint (e.g. `suppress_caves: true` for
   marsh/water fragments that must stay cave-free — see [Cave hints](#cave-hints)).
7. Restart, or preview it headlessly:

```sh
dotnet run --project LunarRay.csproj -- --preview-template "Highland Strip" --seed 1337 --size 512
```

Preview images are written to `previews/`.

## Authoring advice

- **Keep fragments legible.** A template is a structural gesture — a ridge, a basin, a
  coastline — not a finished landscape.
- **Leave seams open.** Edges usually blend better when symbols are similar to the
  surrounding fill.
- **Use `.` deliberately.** It is the only symbol `force_ocean_generation` controls.
- **Weight, don't duplicate.** Use `options.weight` to make a hero fragment rarer.
- **Match categories.** A typo in `category` silently removes the template from the
  biome's selection.
