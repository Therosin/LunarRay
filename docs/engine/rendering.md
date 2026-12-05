---
title: Meshing & rendering
description: Multi-pass octree meshing, the layered texture atlas, blending and the lighting shader.
---

# Meshing & rendering

## Meshing

`OctreeMesher.GenerateMesh(...)` walks the octree's solid leaves and emits faces grouped
by **material key**. Output per key:

- vertices, normals, UVs, indices
- opacity (opaque/cutout/translucent)
- biome blend materials + weights
- foliage surfaces (isolated for the second pass)

`MeshResult` is the aggregate. The mesher receives samplers so it can remain
**crack-safe across chunk boundaries**:

```csharp
GenerateMesh(
    node, origin, size, depth,
    smoothFacePredicate,
    externalSolidSampler,
    contentRegistry,
    externalNeighborSampler,
    biomeBlendSampler)
```

Faces adjacent to an unloaded/neighbouring chunk are decided with the external samplers,
so shared edges agree from both sides. No gap, no duplicate wall.

### Why the octree makes this harder

A uniform grid has one neighbour per face. Here a face can be flush with many smaller
leaves. The mesher compares against the deepest relevant neighbour and only emits a quad
when the neighbour does not fully occlude it (`IsFaceFlushOpaque`). That is what keeps
crack-free seams while allowing 1/8-size detail.

## Material keys

Every face resolves to a composite key:

```text
layer:b=stone;r=copper;c=;e=crack;f=top
```

- `b` block id, `r` resource, `c` cover, `e` effect
- `f` face: `top`, `bottom`, `sides`

`LayeredTextureCompositor` composites the block face + overlays into a 32×32 tile on
demand and caches it. `TerrainTextureAtlas` packs tiles into a padded 1024×1024 sheet
(16×16 slots, 32 px tiles + 16 px padding) with mipmaps and anisotropic filtering.
Padding prevents seam bleeding at mip levels.

`TerrainTextureAtlas.MaxTiles` is 256. A world with more distinct layer combinations
than that will start reusing/failing to add tiles — a real constraint to watch when
adding content.

## Render passes

`OctreeChunkStreamer` draws visible buckets in three passes:

1. **Opaque** — atlas-batched terrain, then non-atlas opaque geometry.
2. **Cutout + foliage** — alpha-tested blocks and crossed-quad billboards.
3. **Translucent** — water/lava, sorted after everything else.

One atlas draw call per chunk per pass where possible; the HUD's draw-call count is the
sum.

## Blending

Two independent systems:

- **Surface feathering** (`feather` in block/cover YAML): a short ring-based ramp at
  material transitions (`none` 0 m, `short` ~1–2 m, `medium` ~3–4 m).
- **Biome blending** (`biomeBlend`): a wide (~20–35 m) organic crossfade driven by the
  biome weight provider.

Ore always stays crisp. Vertical walls and cliffs stay crisp. Only exposed top surfaces
participate in the soft ramp, which is why a grass field fades while a stone tower does
not.

The mesher computes blend weights per vertex; the lighting shader samples the two
materials and mixes them.

## Lighting

`TerrainLightingShader` uses:

- a directional sun,
- hemisphere ambient,
- distance fog,
- texture-array-style atlas sampling (`AtlasModeFlag`).

`OctreeChunkStreamer.UpdateLighting(cameraPos, sunDirection, fogColor)` updates uniforms
each frame; fog start/end derive from render distance ratios in settings.

## Foliage

`ChunkFoliageBuilder` produces deterministic crossed-quad billboards for covers. Each
tuft picks from the cover's weighted `foliage` list, with a deterministic seed per
position, scale range and (at biome borders) a weighted mix of both biomes' foliage.
`FoliageShader` adds wind sway. Foliage is culled by `foliage_distance`/`foliage_density`.

## Water

Water is both content (`collision: fluid`) and a render surface. With voxel water enabled,
the translucent pass draws fluid geometry; `show_water` toggles the optional sea plane
when voxel water is not the source of truth.

## Culling and visibility

- `ViewFrustum` tests chunk bounds against the camera.
- `UpdateFrustumVisibility(camera, aspect)` sets per-bucket visibility and counts.
- `ShowWater`, `FoliageEnabled` and distance checks gate passes.
- Unloading is decoupled from visibility; hidden chunks stay resident within hysteresis.

## Performance work

Cheap wins, in order:

1. Reduce `render_distance`.
2. Raise atlas hit rate — reuse material combinations.
3. Reduce foliage distance/density.
4. Keep edits at coarser depths over large areas.
5. Profile the per-frame budgets before raising them.
6. Disable `lighting_shader` to isolate shader cost.

`LoadedVertexCount`, `LoadedTriangleCount`, `VisibleDrawCallCount`, `AtlasTileCount` and
`PendingLoadCount`/`PendingUploadCount` are the useful counters.
