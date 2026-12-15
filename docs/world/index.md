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
6. **Surface painting & Macro Hydrology** — `surfaceLayers` choose block, cover, ore and
   strata by elevation, slope and noise. A dedicated **Macro Hydrology** solver computes
   ocean-connected cave flooding, natural `spillY` basin water/lava containment, and bounded
   1-voxel springs at region generation time before fluid cells enter `VoxelUpdateSystem`.
7. **Caves & aquifers** — biomes that opt in with a `caves:` block get seeded 3D-noise
   cave carving (cheese/spaghetti/noodle passages, surface openings, aquifer basins);
   templates can suppress caves locally. See [Biomes](/world/biomes#caves-and-aquifers).
8. **Octree sampling & Props** — chunks sample the macro height at their columns, build
   the octree cleanly with zero allocation spikes, and scatter deterministic biome props
   (both voxel models and collapsed `.obj`/`.glb` 3D meshes). Chunks stream in and out around
   the player; pressing <kbd>F1</kbd> toggles the zero-allocation Dev HUD with per-phase
   frame timings (`Update`, `Sim`, `Remesh`, `Entities`, `Draw`).

Nothing is stored as a fixed heightmap. The same seed and the same asset files always
produce the same world, which is what makes the validation hashes meaningful.

## What is deterministic (and what is not)

- **Deterministic:** biome choice, template placement, macro fill, stamps, rules,
  surface layers. Seed + config = identical terrain.
- **Not deterministic:** chunk load order. Streaming loads and unloads around the player;
  the generated result does not depend on it.
- **Edits** are separate from generation. The Lua editor calls `World.Edit.*`, which writes
  octree commands on top of the generated world.

See [Validation](/engine/validation) for the hash-based checks that enforce this.

## Previewing without launching the game

The engine has a headless preview CLI (`Program.cs`, `TryHandlePreviewCli`) that
renders the same catalogs/providers to PNG without opening a window — the fastest
way to iterate on a biome, template or stamp:

```sh
dotnet run --project LunarRay.csproj -- --preview-world --seed 1337 --size 512 --res 512
dotnet run --project LunarRay.csproj -- --preview-biome Plains --seed 1337
dotnet run --project LunarRay.csproj -- --preview-template "Highland Strip" --size 512
dotnet run --project LunarRay.csproj -- --preview-stamp "Alpine Peak" --size 512
```

Options: `--seed N`, `--size N` (world span), `--res N` (image resolution),
`--world-height N`, `--sea-level N`, `--slice-z N`, `--out DIR`. Each run writes
`<prefix>_heightmap.png` and `<prefix>_slice.png` to `previews/` by default
(`--out` overrides) and prints the full paths as `TerrainPreview.Heightmap=` /
`TerrainPreview.Slice=`. Exit code is `0` on success and **7** (with
`TerrainPreview.FailureReason=…`) when the preview cannot be produced, so the
command can gate a script. Cave interiors are not shown by these surface
previews — verify caves in game (or with `--phase2-validate` determinism checks).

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
