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
  all: .local/textures/modern/default_mineral_copper.png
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
  top: .local/textures/modern/default_grass.png
  sides: .local/textures/modern/default_grass_side.png
foliageDensity: 0.42
foliage:
  - texture: .local/textures/modern/default_grass_2.png
    weight: 3.0
    minScale: 0.65
    maxScale: 0.95
  - texture: .local/textures/modern/flowers_rose.png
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

Foliage rendering is controlled by `[graphics].foliage_enabled`,
`foliage_distance` and `foliage_density` in `engine.toml`.

Covers can carry scripts too, and their `on_before_destroy` handler runs before the
block itself is removed.

## Effects — surface conditions

Effects are overlays that do not add geometry: cracks, wetness, scorch marks.

```yaml
# Assets/Effects/crack.yml
id: crack
name: Cracked Surface
overlay:
  all: .local/textures/modern/crack_anylength.png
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

## Prefabs — 3D models, voxel structures & entities

Prefabs under `Assets/Prefabs/` come in two kinds:

- **`kind: octree_stamp`** — voxel offsets relative to an origin (useful for terrain props
  and authored structures).
- **`kind: entity`** — interactive world entities with optional solid collision, `access`
  rules, typed `io` ports, flyweight Lua `script` callbacks, an adaptive multi-resolution
  **AssetStudio** voxel model (`palette` + `layers` + `voxel_scale`), sprite-sheet box
  textures (`atlasCols`/`tile`/`activeTile`), or a **3D mesh model** (`.obj`, `.glb`, `.gltf`,
  `.iqm`, `.m3d`).

```yaml
# Assets/Prefabs/boulder.yml
id: boulder
name: Mossy Boulder
kind: octree_stamp
voxels:
  - { x: 0, y: 0, z: 0, block: stone, resource: copper }
  - { x: 1, y: 0, z: 0, block: cobble }
  - { x: 0, y: 0, z: 1, block: stone }
  - { x: 0, y: 1, z: 0, block: stone, cover: grass }
```

### 3D models (`.obj`, `.glb`, `.gltf`, `.iqm`, `.m3d`)

Both `kind: entity` prefabs and Biome Props support 3D meshes under `Assets/Models/`:

```yaml
# Assets/Prefabs/autumn_birch.yml
id: autumn_birch
name: Autumn Birch
kind: entity
solid: true
visual:
  model: Models/Nature/BirchTree_1.obj
  mtl: Models/Nature/BirchTree_Autumn.mtl   # optional shared .mtl override
  scale: [1.5, 1.5, 1.5]
  offset: [0.0, 0.0, 0.0]
  materialColors:                           # optional per-material RGBA tint overrides
    Green: [235, 120, 40, 255]
```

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
| `id`, `name`, `kind` | Identity; `kind` is `octree_stamp` or `entity` |
| `visual.model` / `mtl` / `scale` / `offset` / `materialColors` | 3D `.obj`/`.glb`/`.gltf` model rendering & shared palette overrides |
| `visual.texture` / `activeTexture` / `atlasCols` / `atlasRows` / `tile` / `activeTile` | Box/sprite-sheet textures (supports idle ↔ active state swaps) |
| `voxels[].x/y/z` | Offset in cells (for `octree_stamp`) |
| `voxels[].block` / `resource` / `cover` | Block, optional resource, and optional cover IDs |
| `model` / `palette` / `layers` / `voxel_scale` | Multi-resolution AssetStudio voxel geometry for entities (or direct `.obj`/`.glb` path) |
| `io` / `access` / `solid` / `bounds` / `tags` | Entity IO ports, permissions, collision, and metadata |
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
- Everything is loaded at startup. There is no hot-reload for assets — restart.
- A missing texture logs a warning; the cell still exists with its block id.

Next: [the Lua API](/lua/) · [biomes](/world/biomes) · [recipes](/guide/recipes).
