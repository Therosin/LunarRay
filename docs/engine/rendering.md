---
title: Meshing & rendering
description: Snapshot → mesh → upload → publish, per-chunk render quality, LOD, seam continuity, materials and lighting.
---

# Meshing & rendering

The render path is deliberately split into four steps:

```text
authoritative chunk (coherent snapshot)
    → optional quantization (level > 0)
    → SurfaceOctree
    → AdaptiveSurfaceMesher.Build
    → GPU upload
    → atomic publication
```

Collision, editing, simulation and persistence consume the authoritative octree. The
mesher and renderer only consume derived snapshots.

## Snapshots and meshing

`SurfaceOctree` is an immutable, worker-safe copy of a chunk's octree with hierarchical
occupancy bounds. `TerrainRenderWork` builds/refreshes it on the owner thread and captures
the source revision for the job.

`AdaptiveSurfaceMesher.Build` has two forms:

```csharp
Build(SurfaceOctree target, ISurfaceContent content,
      IReadOnlyList<MeshNeighbor>? neighbors = null,
      SurfaceTextureSpace textureSpace = SurfaceTextureSpace.World,
      CancellationToken cancellation = default,
      bool smoothNormals = true, SurfaceMeshMetrics? metrics = null);   // RenderQuality.Default

Build(SurfaceOctree target, ISurfaceContent content, RenderQuality quality,
      IReadOnlyList<MeshNeighbor>? neighbors = null,
      SurfaceTextureSpace textureSpace = SurfaceTextureSpace.World,
      CancellationToken cancellation = default,
      bool smoothNormals = true, SurfaceMeshMetrics? metrics = null);
```

(`AdaptiveSurfaceMesher.cs:13-27`.) `smoothNormals` selects smooth vs. crisp-facet
shading for this build; `metrics`, when supplied, collects the build statistics
reported in `SurfaceMesh.Stats` instead of only timings.

The explicit-quality overload captures tessellation for that build only. There is no global
tessellation static.

Output is a `SurfaceMesh`:

- `Sections` — vertices/normals/UVs/indices grouped by `SurfaceMaterial`, with an optional
  back material for coincident interfaces.
- `Foliage` — exposed-top cover regions plus density, consumed by the foliage billboard
  builder; see [Foliage and props](#foliage-and-props).
- `FeatherBoundaries` / `BiomeBlends` — input for the lighting shader's material blending.
- `UnresolvedNeighbors` — regions whose neighbour snapshot was missing.
- `Stats` — visited branches, clip operations, triangles and allocations.

`SurfaceDrawBatches.Convert` converts sections into Raylib-compatible batches;
`RaylibSurfaceBatch.Upload` owns GPU handles on the graphics thread.

## Per-chunk quality

`RenderQuality(QuantizationLevel, TessellationScale)` is an immutable value:

- `QuantizationLevel` is the requested octree snapshot level, clamped by
  `OctreeQuantizer.MinSupportedLevel..MaxSupportedLevel` (0..16).
- `TessellationScale` multiplies warped-patch tessellation, clamped `0.1..2.0`.
- `RenderQuality.Default` is `(0, 1.0)`.

`LodManager` is the policy authority. It consumes `[rendering.lod]` bands and the performance
profile, measures distance to the chunk's **spatial bounds**, applies per-chunk hysteresis,
and resolves one immutable `RenderQuality` per chunk:

```csharp
int level = Math.Clamp(
    band.QuantizationLevel + profile.QuantizationLevelOffset,
    terrain.MinimumQuantizationLevel,
    OctreeQuantizer.MaxSupportedLevel);
float tessellation = Math.Clamp(
    band.TessellationScale * profile.TessellationScaleMultiplier * terrain.BaseTessellationScale,
    0.1f, 2.0f);
```

The base tessellation and profile multiplier are composed exactly once here. With LOD
disabled, the same policy resolves a uniform quality from `minimum_quantization_level` plus
the preset and `base_tessellation_scale` (Q0/base at the defaults).

## Quantized snapshots

`QuantizedSurfaceCache` derives and caches lower-detail `SurfaceOctree` snapshots:

- Key: `(chunk coord, source revision, level)`, additionally validated by region equality.
- Q0 returns the coherent source snapshot directly — no quantization work.
- Higher levels run `OctreeQuantizer.Quantize` on a worker and build the snapshot without a
  second leaf copy (`SurfaceOctree.Adopt`).
- Bounded by a configurable retained-byte budget (`terrain_quantized_cache_mb`) and a hard entry
  safety cap. Eviction walks an intrusive per-entry LRU; revision and resident pruning use a
  per-coordinate index, so they never scan every entry.
- A chunk that is edited evicts only its own older-revision entries.
- Concurrent jobs share one derived tree. A consumer's cancellation does not cancel or poison
  the shared build; it is observed after resolution. Build failures are evicted and retried.

Quantization is conservative: level 0 is exact, higher levels use an absolute error budget,
and topology/materials/fluids are retained where they cannot be represented safely.

## Job lifetimes and publication

`TerrainRenderWork` separates lifecycles that used to be coupled:

| Lifecycle | Changes on | Never changes on |
| --- | --- | --- |
| Residency | chunk enter/leave, edit revision | camera motion |
| Demand / rank | camera motion, LOD policy, residency | visibility |
| Requested quality | LOD policy | rotation |
| Mesh validity | source revision, world/epoch, streamed mode, smooth normals | visibility, rank, requested LOD |
| Product cache | pressure/recency/usefulness | visibility |
| Publication | selection of a valid product | mesh rebuild |
| GPU lifetime | budgeted upload/disposal | scheduling |

- A job captures the target's source revision, requested quality, and the **published**
  (displayed) seam quality (presence included) of each participating neighbour — see
  [Seam continuity](#seam-continuity).
- A completed representation is published atomically if it is still wanted, and otherwise enters
  the bounded product cache if its source is still valid. It is discarded only when a real
  dependency changed.
- In-flight work is not cancelled for priority, rank or visibility changes; a completed valid
  representation is still useful to the cache.
- Only a real dependency change makes a product permanently invalid. A neighbour change makes an
  incompatible seam representation *temporarily unsuitable*, not unusable — if the previous
  neighbour configuration returns, the cached product is selected again.
- Multiple representations per chunk are cached while memory allows (`terrain_max_representations_per_chunk`),
  so a repeated LOD round-trip and a neighbour flip-and-return are cache hits, not rebuilds.
- Old graphics stay published until the replacement is uploaded; coverage never drops.
- Neighbour-presence/revision churn is coalesced by a settle window and a per-chunk rebuild
  cooldown. Departure is prioritized, and a departed chunk's graphics are retained for a
  bounded window before moving into the cache.

Requested quality, published quality and seam compatibility are distinct. A neighbour's
requested change alone does not rebuild dependants: seam geometry is built against the
neighbour's **displayed/published** quality (`TerrainRenderWork.cs:1574-1576`), so a job
never publishes a new mesh beside a neighbour that is merely mid-transition. The requested
quality is used as the seam quality **only** for a neighbour that has not published yet
(`SeamQuality`, `TerrainRenderWork.cs:1996-2003`). When the neighbour's new representation
publishes, its displayed quality changes and dependants rebuild against it (or reselect a
cached representation built for that seam).

## Seam continuity

Neighbours are passed as:

```csharp
readonly record struct MeshNeighbor(
    MeshRegion Region, SurfaceOctree? Snapshot,
    bool IsOutsideWorld = false, float TessellationScale = 1f);
```

The render job supplies each neighbour's snapshot at that neighbour's **published**
(displayed) quality — falling back to its requested quality only before its first publish
(`TerrainRenderWork.SeamQuality`, `TerrainRenderWork.cs:1996-2003`) — and its tessellation
scale. A resident-but-undemanded neighbour does not participate at all: it draws nothing, so
culling a facing wall against it would leave a hole (`TerrainRenderWork.cs:1568-1571,2042-2047`).
The mesher:

- clips exposed faces against neighbouring solid geometry,
- clips fluids against neighbouring fluids,
- collects seam points from **both** target and neighbour representations,
- contributes each side's tessellated boundary points along the shared plane,
- uses `SurfaceAssembly`/`SeamIndex` to split edges at those points.

Both sides therefore converge on the same T-junction set for same-level/different-tessellation,
different-level, and raw↔quantized boundaries. The mesher never edits neighbour data and no
filler/skirt surfaces are added.

## Render passes

`TerrainSurfaceRenderer` owns the published terrain draw:

1. **Opaque** — atlas-batched terrain, then non-atlas opaque geometry.
2. **Cutout** — alpha-tested materials (`SetAlphaCutoff(0.45f)`) and foliage billboards
   (backface culling disabled).
3. **Translucent** — water/lava and other translucent surfaces, depth-mask disabled and
   sorted back-to-front by camera distance.

`DrawShadows` reuses opaque/cutout geometry for the sun shadow map; translucent surfaces are
excluded. Shadow invalidation is scoped by the terrain publication sequence and the light
volume, not a global rebuild.

## Materials and atlas

Each face resolves to a layered material key:

```text
layer:b=stone;r=copper;c=;e=crack;f=top
```

- `b` block, `r` resource, `c` cover, `e` effect, `f` face.
- `LayeredTextureCompositor` combines a block and its overlays into a 64×64 tile by default.
  The decoded source cache has a 24 MiB budget, allowing one larger image while in use.
- `TerrainTextureAtlas` packs 256 tiles into 128×128 padded slots on a 2048×2048
  RGBA8 page by default. Each channel uses 16 MiB per page before mipmaps.
- Set `LUNARRAY_TERRAIN_TILE_SIZE` to `32`, `64` or `128` before launch to change the
  face resolution. Doubling it quadruples page memory. The source PNGs stay at full resolution.
- `TerrainMaterialCache` owns non-atlas materials and texture lookups.
- Padding is periodic so mip levels do not bleed between adjacent tiles.

The atlas is enabled by default. Set `LUNARRAY_DISABLE_TERRAIN_ATLAS=1` to test per-material draws.
A world with more distinct layer combinations than the atlas capacity falls back to
per-material draws.

### Material channels

Implemented (`MaterialChannels.cs:12-93`). Every material may provide four channels:

| Channel | `MaterialTextureChannel` | Companion suffix | Meaning |
|---|---|---|---|
| Albedo | `Albedo` | — (base path) | Primary colour/appearance |
| Emissive | `Emissive` | `_EM` | Self-illumination colour/distribution; does not itself emit dynamic world light |
| Normal | `Normal` | `_NRM` | Per-pixel surface orientation for lighting |
| Specular | `Specular` | `_SPC` | Specular reflection distribution/strength |

- **Companion naming:** `MaterialChannelPaths.CompanionPath` inserts the suffix before the
  file extension (`t000.png` → `t000_NRM.png`), including for atlas-tile references when
  cropped (`MaterialChannels.cs:23-53`). `MaterialChannelCache.Resolve` loads the three
  optional companions per material (`MaterialChannels.cs:74-93`); a missing companion is
  `default` and the shader falls back (no emissive added; geometric/interpolated normal;
  default specular).
- **Runtime atlas:** the terrain atlas keeps a **per-channel atlas page** with the same slot
  layout — separate emissive/normal/specular textures beside the albedo page
  (`TerrainTextureAtlas.cs:57-72`, `HasEmissiveChannel` / `HasNormalChannel` /
  `HasSpecularChannel`). `LayeredTextureCompositor` composes each present channel for a
  layered key with the same block/resource/cover/effect coverage semantics as albedo;
  absent channels stay neutral (see [Content pipeline](/engine/content-pipeline)).
- **Authored atlases** are used as-is: the same UV region addresses the corresponding
  region in each companion sheet, and authored layouts are never repacked into the
  runtime-generated atlas.
- **Shader:** `TerrainLightingShader` declares `normalAtlas`/`specularAtlas`/`emissiveAtlas`
  plus standalone `normalMap`/`specularMap`/`emissiveMap`, mode uniforms
  (`uNormalMode`/`uSpecularMode`/`uEmissiveMode`: 0 none, 1 atlas tile, 2 standalone) and
  strength uniforms (`uNormalStrength`, `uSpecularStrength`, `uEmissiveStrength`)
  (`TerrainLightingShader.cs:142-153`).

Examples shipped in `package/Assets/Textures/Atlas/`: `DirtySpaceRedux/t000.png` +
`t000_NRM.png`; `LunarRay/*_EM.png`, `LunarRay/*_NRM.png`; `SM0201/t000_SPC.png` (and
`t001/t002_SPC.png`).

## Lighting and atmosphere

`TerrainLightingShader` provides:

- directional sun,
- hemisphere ambient,
- height/distance fog,
- atlas channel sampling,
- surface feathering and biome blending,
- PCF terrain shadows and dynamic point lights.

`OctreeChunkStreamer.UpdateAtmosphere` updates uniforms each frame. `ShadowMapRenderer`
renders the sun depth pass, `PointLightManager` supplies the nearest local lights, and
`AtmosphereManager` owns time of day and environmental fog. Render-distance fog
(`[rendering.fog]`) is independent of environmental height fog (`[atmosphere]`).

## Foliage and props

The mesher emits `FoliageRegion` contours for exposed covered top surfaces. Foliage is a product
of a specific terrain representation, but its own lifecycle is decoupled from terrain geometry:

- Eligibility (distance/range/density) is a scheduling and visibility concern only. Leaving the
  foliage range never invalidates terrain and never destroys existing valid foliage geometry.
- `TerrainRenderWork` builds deterministic crossed-quad billboards on a worker
  (`ChunkFoliageBuilder`) for eligible, already-published representations, budgeted by
  `foliage_builds_per_tick`, and composes them onto that representation in place
  (`TerrainChunkGraphics.AdoptFoliage`), disposing only the previous foliage meshes.
- A representation swap never carries foliage across: the new surface starts without foliage and
  is refreshed for its own regions.
- `FoliageShader` adds wind sway, distance fade, shadows and lights; `[rendering.foliage]` gates
  enabled/distance/density. Density is bucketed so dragging the slider does not rebuild every
  frame, and hysteresis prevents range-boundary jitter from churning foliage.

Deterministic trees, boulders and other world props are a separate system
(`BiomePropManager`) and are not derived from the terrain mesh.

## Culling and visibility

- `ViewFrustum` tests chunk bounds against the camera.
- `UpdateFrustumVisibility(camera, aspect)` prepares render work, counts visible chunks,
  triangles and draw calls, and keeps hidden resident chunks published within hysteresis.
- `ShowWater`, `FoliageEnabled` and distance checks gate their respective systems.
- Chunk residency is independent of visibility; camera rotation affects scheduling priority,
  not LOD selection or mesh validity. Rotating the camera never reconstructs geometry; demand is
  refreshed only when a quantized camera/view signature changes or a policy flag is set.
- The scheduler asks for a full demand/rank refresh only on residency changes, camera motion past
  a threshold, a quality/foliage policy change, or the `terrain_demand_refresh_ticks` backstop.
  Every other frame does completions, budgeted GPU upload/disposal and rendering only.

## Diagnostics and tuning

The developer HUD reports:

- requested/published chunks by level and pending LOD replacements,
- derived-cache hits/misses/bypasses/count and quantized retained bytes,
- product-cache representations, hits/misses/evictions and invalidations,
- rebuild amplification (`quality`/`settle`/`departure`),
- last/average quantization ms/allocation and mesh build ms,
- retained CPU/GPU bytes split into active / cached / pending-disposal,
- foliage builds and skips,
- owner-thread preparation attribution (`prep`, `lod`, `vis`, `stats`, `atlas`, budgeted
  `up`/`rel`) so upload cost is no longer folded into the whole prepare,
- visible triangles by level, visible chunks, draw calls and extraction stats,
- frame/sim/stream/GPU/shadow timings and GC counts.

Useful controls:

- **F8** toggles distance LOD.
- **F7** cycles raw/Q1/Q2/Q4/tessellation/combined fixed quality.
- **F4** toggles the chunk lifecycle overlay.
- **F10** cycles debug render stages.
- **F1** toggles the HUD.

For a baseline comparison, open the same scene with LOD off (Q0) and with F7 fixed presets.
The offline `tools/QuantBench` measures quantization and meshing cost independently of the
live renderer.
