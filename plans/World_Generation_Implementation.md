Multi-Scale Terrain Generation System
Design Brief (Working Draft)
1. Overview

The system generates terrain hierarchically across three layers:

Template Layer – small authored macro fragments (32×32 symbolic grids)

Biome Layer – larger regions composed of template fragments plus generated fill

World Layer – spatial composition of biome regions

Each layer partially defines structure.
Undefined areas are filled generatively at that layer.

The system scales upward:
Template → Biome → World.

2. Core Concepts
2.1 Template

A template represents a small macro fragment of terrain within a biome.

It defines:

A 32×32 symbolic height grid

Optional generator overrides for later terrain stages

A category for biome filtering

A weight for selection probability

Templates do not represent entire biomes.
Templates are reusable structural fragments.

Example structure:

name: Highland Strip
description: A strip of highland hills surrounded by ocean.
category: Temperate

size: 32
weight: 1.0

generator:
  force_ocean_generation: true
  overrides:
    - type: tree_density
      minDensity: 0.1
      maxDensity: 0.3

template_grid: |
  ...


Responsibilities of a template:

Provide structural example data

Provide optional localized generation hints

Remain independent of world size and chunk streaming

2.2 Biome

A biome represents a larger logical terrain region.

A biome defines:

Allowed template categories and/or explicit templates

Biome-wide generation rules

A larger symbolic grid size (configurable, currently defaulting to 128×128; clamped to power-of-two 32..512)

How templates are placed within that grid

How unfilled areas are generated

Biome generation flow:

Allocate a biome-level symbolic grid.

Select and place multiple 32×32 templates.

Apply transforms (rotate/mirror).

Leave remaining cells undefined.

Use generative fill (e.g., WFC) to complete the grid.

Store resulting biome symbolic grid.

A biome is composed of many template fragments, but is not limited to authored fragments.

2.3 World

The world is composed of many biome regions.

The world defines:

Spatial distribution of biome types

Streaming and chunk boundaries

Sampling of biome symbolic grids for terrain generation

World generation does not directly operate on templates.
It operates on biome outputs.

3. Hierarchical Generation Model

The system operates as a generative pyramid:

Level 1: Templates

Fully defined structural fragments.

Level 2: Biome

Partially defined by templates.

Remaining structure filled generatively.

Level 3: World

Partially defined by biome distribution.

Remaining structure defined by biome generation outputs.

Each layer:

Defines constraints.

Fills missing structure.

Passes upward to the next layer.

4. Data Flow

Templates (32×32 symbolic grids)
↓
Biome symbolic grid (larger, e.g., 128×128 or more)
↓
World sampling of biome grid
↓
Terrain generation (height mapping, materials, vegetation, etc.)

5. Design Intent

The goal of this system is:

Avoid purely noise-driven terrain.

Enable authored macro structure through templates.

Allow generative expansion beyond authored fragments.

Maintain biome identity while enabling variation.

Support scalable world composition.

Templates define what parts of a biome can look like.
Biomes define how those parts combine.
World defines where biomes exist.

6. Non-Goals (Current Stage)

Final region sizing decisions

Final chunk-to-biome mapping

Streaming optimization

Biome transition blending

Advanced structural constraint systems

These are integration concerns, not core design concerns.

7. Implementation Status (2026-02-11)

Implemented architecture in runtime:

- Template loading from `Assets/World/Templates/*` with parsed 32x32 symbolic grids.
- Runtime asset mounting/path resolution supports both repo-root `package/Assets` and build-output execution contexts.
- Biome macro region generation:
  - deterministic region key = world seed + biome name + biome region coordinates
  - template scatter with rotate/mirror transforms
  - fixed seeded symbols plus symbolic WFC-like fill for remaining cells
  - cached macro regions independent of chunk load order
- Octree terrain generation now samples biome macro symbols and maps via biome `symbolHeights`.
- Direct per-(x,z) profile-noise terrain height evaluation removed from octree generation path.
- Template generator overrides are applied after symbolic generation at template-region scope.
- `force_ocean_generation` is honored: template `.` cells are fixed only when explicitly enabled.
- Material model remains biome base material with implicit top/side/bottom mesher variants.
- Biome generation scaffold is enabled by default in startup (can be disabled with `LUNARRAY_PHASE2_GENERATE_SCAFFOLD=0`).

Current deliberate constraints:

- Hard biome boundaries (no blending yet).
- Conservative near-surface subdivision maintained for visual correctness.
- No template scaling beyond rotate/mirror.
