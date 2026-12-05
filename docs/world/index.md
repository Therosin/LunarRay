---
title: World overview
description: How LunarRay turns authored fragments and heightfields into an endless streamed octree world.
---

# World overview

The world is generated from four ingredients, smallest to largest:

| Layer | File | Role |
|---|---|---|
| **Stamp** | `Assets/World/Stamps/*.yml` | A heightfield image blended into the terrain |
| **Template** | `Assets/World/Templates/*.yaml` | A 32×32 authored symbol fragment |
| **Biome** | `Assets/World/Biomes/*.yml` | Rules, symbols, templates and surface materials for a region |
| **World** | `engine.toml` + `init.lua` | Seed, height, biome scale, spawn |

```text
stamp  +  template  →  biome region  →  streamed world
 (image)    (symbols)     (macro grid)      (chunks)
```

## The generation pipeline

1. **Biome selection** — a provider picks a biome at `(x, z)`. With
   `organic_biomes = true` the borders are domain-warped; otherwise they follow a
   square region grid.
2. **Region macro grid** — the biome lays out a grid (`macroGridSize`, default 128).
   It scatters templates (rotate/mirror, weighted), then fills remaining cells with
   symbols derived from the biome's terrain profile.
3. **Height mapping** — each symbol becomes a height through `symbolHeights`
   (falling back to `terrain` values for unknown symbols).
4. **Stamps** — heightfield images are added/subtracted/blended over the region.
5. **Weathering** — micro-detail noise and `rules` shape valleys, plateaus and canyons.
6. **Surface painting** — `surfaceLayers` choose block, cover, ore and strata by elevation,
   slope and noise.
7. **Octree sampling** — chunks sample the macro height at their columns and build the
   octree. Chunks stream in and out around the player.

Nothing is stored as a fixed heightmap. The same seed and the same asset files always
produce the same world, which is what makes the validation hashes meaningful.

## What is deterministic (and what is not)

- **Deterministic:** biome choice, template placement, macro fill, stamps, rules,
  surface layers. Seed + config = identical terrain.
- **Not deterministic:** chunk load order. Streaming loads and unloads around the player;
  the generated result does not depend on it.
- **Edits** are separate from generation. The editor writes octree commands on top of
  the generated world.

See [Validation](/engine/validation) for the hash-based checks that enforce this.

## Start here

- [Biomes](/world/biomes) — the main authoring surface.
- [Templates](/world/templates) — authored 32×32 fragments.
- [Stamps](/world/stamps) — image-driven mountains and craters.
- [Blocks](/guide/blocks) — the materials surfaces are painted with.

## Current scope

- Biome borders blend in height but materials keep their own identity; deliberate hard
  material boundaries remain where `biomeBlend: false`.
- Template transforms are rotate/mirror only; templates are not scaled.
- Biomes can scatter configured voxel props such as trees and boulders; see
  [Biomes](/world/biomes).
- Modified chunks and other world state can be saved; see [Saves & InitialData](/guide/persistence).
