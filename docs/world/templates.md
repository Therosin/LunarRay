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
| `template_grid` | The symbol map |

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
6. Restart, or preview it headlessly:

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
