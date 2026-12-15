---
title: Resources, effects & prefabs
description: Ore veins, surface effects, scattered foliage covers and authored voxel prefabs.
---

# Resources, effects & prefabs

Blocks are the solid material. Three more content types decorate them without changing
the cell's shape.

## Resources — things inside blocks

A resource is an ore vein or inclusion painted into a block. It has its own overlay
texture and can restrict which blocks may contain it.

```yaml
# Assets/Resources/copper.yml
id: copper
name: Copper Vein
dropItem: copper_ore
minYield: 1
maxYield: 2
allowedBlocks:
  - stone
overlay:
  all: Textures/Atlas/LunarRay/ore.png#1,0@2x3   # as shipped in Assets/Resources/copper.yml
script:
  source: |
    function on_destroy(ctx)
      ctx:Log("Harvested copper from " .. tostring(ctx.BlockId))
    end
  events:
    on_destroy: on_destroy
```

| Field | Meaning |
|---|---|
| `id`, `name` | Identity |
| `overlay` | Texture composited over the block face (same `all` / `top` / `sides` / `bottom` shape as blocks) |
| `allowedBlocks` | Blocks this resource may appear in |
| `dropItem`, `minYield`, `maxYield` | Descriptive gameplay data for your rules |
| `script` | Optional Lua, see [Block events](/lua/block-events) |

The bundled Lua building pack includes an inventory, but resource drops are not
automatically added to it. `dropItem` and the yield range are content metadata for your
own gameplay rules. Resources are visible, editable in the editor's palette (stone + copper), and
participate in biome surface generation via `allowOres`.

Resources always render with a crisp edge (`feather: none`) so ore reads clearly
against soft terrain.

## Covers — the living surface

A cover is a thin layer on top of a block: grass, snow, dry grass. Covers can also
scatter **foliage billboards** — the wind-swaying grass and flowers you see on plains.

```yaml
# Assets/Covers/grass.yml
id: grass
name: Grass Cover
feather: medium
biomeBlend: true
overlay:
  top: Textures/Atlas/LunarRay/meadow.png#0,0@2x2
  sides: Textures/Atlas/LunarRay/cover-sides.png#0,0@2x3
foliageDensity: 0.42
foliage:
  - texture: Textures/Foliage/default_grass_2.png
    weight: 3.0
    minScale: 0.65
    maxScale: 0.95
  - texture: Textures/Foliage/flowers_rose.png
    weight: 0.20
    minScale: 0.60
    maxScale: 0.85
```

| Field | Meaning |
|---|---|
| `overlay` | Top/side texture applied over the block |
| `feather`, `biomeBlend` | Edge softness and biome colour mixing |
| `foliageDensity` | Billboards per surface area; `0` disables |
| `foliage` | Weighted list of billboards with scale range and texture |

Foliage rendering is controlled by `[rendering.foliage] enabled`,
`distance` and `density` in `engine.toml`.

Covers can carry scripts too, and their `on_before_destroy` handler runs before the
block itself is removed.

## Effects — surface conditions

Effects are overlays that do not add geometry: cracks, wetness, scorch marks.

```yaml
# Assets/Effects/crack.yml
id: crack
name: Cracked Surface
overlay:
  all: Textures/Effects/crack_anylength.png
  spriteFrame: 8
  frameHeight: 32
```

```yaml
# Assets/Effects/wet.yml
id: wet
name: Wet Surface
darkenFactor: 0.72
```

| Field | Meaning |
|---|---|
| `overlay` | Texture, including optional sprite-sheet frame settings |
| `darkenFactor` | Multiplies the block colour (`1.0` = unchanged) |
| `script` | Optional Lua |

In the editor, <kbd>G</kbd> cycles effects on the targeted block (the key is named
`edit_subdivide` in `engine.toml`, but it cycles effects in the default game).

## Prefabs — voxel stamps, entities, grids & characters

Prefabs are loaded from **two** folders at startup: `Assets/Prefabs/` and
`Assets/Characters/Prefabs/` (the second is where character/NPC prefabs live). They come
in three kinds (`kind:`):

- **`kind: octree_stamp`** — voxel offsets relative to an origin (terrain props and
  authored structures). The shipped `Assets/Prefabs/boulder.yml`:

  ```yaml
  id: boulder
  name: Mossy Boulder
  kind: octree_stamp
  voxels:
    - { x: 0, y: 0, z: 0, block: stone, resource: copper }
    - { x: 1, y: 0, z: 0, block: cobble }
    - { x: 0, y: 0, z: 1, block: stone }
    - { x: 0, y: 1, z: 0, block: stone, cover: grass }
  ```

- **`kind: entity`** — an interactive world entity: optional solid collision, typed `io`
  ports, flyweight Lua `script` callbacks, an adaptive multi-resolution **AssetStudio**
  voxel model, sprite-sheet box textures, or a **3D mesh model**
  (`.obj`, `.glb`, `.gltf`, `.iqm`, `.m3d`). Model paths are relative to `Assets/` —
  characters use `Characters/Models/…`, props/equipment use `Objects/…` (there is no
  shipped `Assets/Models/` folder; don't invent one).
- **`kind: grid`** — a buildable grid prefab placed through the Grid Builder. Grid
  prefabs count as entity prefabs for placement, and connectivity enforcement defaults
  to on for them (see `enforceConnectivity` below). See
  [Grid Builder, Placeables & Hotbar](/guide/building).

### A character prefab (the real thing)

Copy `Assets/Characters/Prefabs/ranger.yml` to make your own NPC. Trimmed to the fields
you'll reach for — the shipped file's `script:` plays `idle`/`walking`/`running`/
`interact` states from its `on_ai_decision` handler:

```yaml
# Assets/Characters/Prefabs/ranger.yml (trimmed — see the shipped file for all slots)
id: ranger_npc
name: Frontier Ranger
kind: entity
solid: true
tags: [npc, character, ranger]
bounds:
  size: [0.8, 1.8, 0.8]
  offset: [0.0, 0.9, 0.0]
visual:
  model: Characters/Models/SuperheroBase/Superhero_Male_FullBody.gltf
clothing:                       # slot -> mesh, relative to Assets/
  body: Clothing/Modular Parts/Male_Ranger_Body.gltf
  legs: Clothing/Modular Parts/Male_Ranger_Legs.gltf
  boots: Clothing/Modular Parts/Male_Ranger_Feet_Boots.gltf
equipment:                      # slot -> { bone, model, offset, rotation, scale }
  offhand:
    bone: hand_l
    model: Objects/Equipment/bow_withString.obj
    offset: [0.0, 0.06, 0.03]
    rotation: [90.0, 0.0, 0.0]
    scale: [0.55, 0.55, 0.55]
animation:                      # states map to clips in the source .glb files
  model: Characters/Models/SuperheroBase/Superhero_Male_FullBody.gltf
  sources:
    - Animations/Characters/UAL1_Standard.glb
  default: idle
  fps: 60
  states:
    idle:    { clip: Idle_Loop,  loop: true,  blend: 0.2 }
    walking: { clip: Walk_Loop,  loop: true,  blend: 0.2 }
    running: { clip: Sprint_Loop, loop: true, blend: 0.15 }
ai:
  enabled: true
  role: scout
  sightRadius: 20
  hearingRadius: 30
  moveSpeed: 3.6
```

Paths in that example are real and shipped: the body mesh under
`Assets/Characters/Models/SuperheroBase/`, clothing under `Assets/Clothing/Modular Parts/`,
equipment under `Assets/Objects/Equipment/`, clips under `Assets/Animations/Characters/`.

### 3D models (`.obj`, `.glb`, `.gltf`, `.iqm`, `.m3d`)

`kind: entity` prefabs (and biome props) render 3D meshes whose paths are relative to
`Assets/` — e.g. the ranger's `Characters/Models/SuperheroBase/Superhero_Male_FullBody.gltf`
above, or an equipment mesh like `Objects/Equipment/bow_withString.obj`. Authoring a
character like the ranger is covered step by step in
[Animation](/lua/animation) (clips, states, `Animation:play`) and
[Equipment & clothing](/lua/equipment) (slots, bones, offsets).

- **Wavefront `.obj` optimization:** Untextured solid `Kd` materials in an `.obj`/`.mtl`
  (plus Blender `.001` duplicates) automatically collapse into a single vertex-colored mesh
  using the engine's lit terrain shader (directional sun, shadow casting, and fog). Textured
  materials (`map_Kd`) deduplicate by `(map_Kd, Kd, alpha)`.
- **`.glb` / `.gltf` / `.iqm` / `.m3d` & animations:** Loaded via Raylib with automatic
  bounding-box calculation and engine-side skeletal animation clip loading & validation
  (`LoadModelAnimations`, `IsModelAnimationValid`, `UpdateModelAnimation`,
  `UpdateModelAnimationBones`, `UnloadModelAnimations`).

| Field | Meaning |
|---|---|
| `id`, `name`, `kind` | Identity; `kind` is `octree_stamp`, `entity`, or `grid` |
| `animation` | Character animation spec: `model`, `sources`, `default`, `fps`, `states` (clip/loop/blend) — see [Animation](/lua/animation) |
| `clothing` | Map of slot → clothing mesh path (relative to `Assets/`) — see [Equipment & clothing](/lua/equipment) |
| `equipment` | Map of slot → `{ bone, model, offset, rotation, scale }` worn/held meshes — see [Equipment & clothing](/lua/equipment) |
| `ai` | NPC AI spec: `enabled`, `role`, `dialogueRole`, `sightRadius`, `hearingRadius`, `moveSpeed`, `decisionCooldown`, `traitBiases` |
| `affordances` | Entity affordances (what actors/players can do with it) |
| `anchorCell` | Grid placement anchor cell (`[x, y, z]`-style offsets for `kind: grid`) |
| `gridRootSize` | Root cell size for grid prefabs (default `16`) |
| `enforceConnectivity` | Require structurally connected cells; defaults to `kind == grid` |
| `visual.model` / `mtl` / `scale` / `offset` / `materialColors` | 3D `.obj`/`.glb`/`.gltf` model rendering & shared palette overrides (paths relative to `Assets/`, e.g. `Characters/Models/…`, `Objects/…`) |
| `visual.texture` / `activeTexture` / `atlasCols` / `atlasRows` / `tile` / `activeTile` | Box/sprite-sheet textures (supports idle ↔ active state swaps) |
| `voxels[].x/y/z` | Offset in cells (for `octree_stamp`) |
| `voxels[].block` / `resource` / `cover` | Block, optional resource, and optional cover IDs |
| `model` / `palette` / `layers` / `voxel_scale` | Multi-resolution AssetStudio voxel geometry for entities (or direct `.obj`/`.glb` path) |
| `io` / `solid` / `bounds` / `tags` | Entity IO ports, collision, bounds, and metadata |
| `script` | Optional Lua (flyweight per prefab for `entity` prefabs) |

See [Entities, voxel prefabs & access](/guide/entities) and [AssetStudio](/tools/asset-studio)
to design and spawn interactive voxel prefabs. Biome terrain generation uses **templates**
(32×32 symbolic maps) and **stamps** (heightfield images) — see [World](/world/).
## Layers in one cell

A single octree leaf can hold:

```text
block  +  resource  +  cover  +  effect  +  fluid level
```

The mesher composites them in that order into a per-face texture and material key.
That is why one cell can be "cracked, wet stone with a copper vein and grass on top"
without becoming five separate objects.

## Naming and discovery

- Files may be `.yml` or `.yaml`.
- The file name does not matter; the `id` field does.
- Ids are matched case-insensitively.
- Prefabs load from both `Assets/Prefabs/` and `Assets/Characters/Prefabs/`; AI
  catalogues load from `Assets/AI/Situations/` and `Assets/AI/Dialogue/`.
- Everything is loaded at startup. There is no hot-reload for assets — restart.
- A missing texture logs a warning; the cell still exists with its block id.

Next: [the Lua API](/lua/) · [biomes](/world/biomes) · [recipes](/guide/recipes).
