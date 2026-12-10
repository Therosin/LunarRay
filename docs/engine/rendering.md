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
      CancellationToken cancellation = default);          // RenderQuality.Default

Build(SurfaceOctree target, ISurfaceContent content, RenderQuality quality,
      IReadOnlyList<MeshNeighbor>? neighbors = null,
      SurfaceTextureSpace textureSpace = SurfaceTextureSpace.World,
      CancellationToken cancellation = default);
```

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

- Key: `(chunk coord, source revision, level)`.
- Q0 returns the coherent source snapshot directly — no quantization work.
- Higher levels run `OctreeQuantizer.Quantize` on a worker and build the snapshot without a
  second leaf copy (`SurfaceOctree.Adopt`).
- Bounded capacity, revision pruning and resident pruning.
- Concurrent jobs share one derived tree. A consumer's cancellation does not cancel or poison
  the shared build; it is observed after resolution. Build failures are evicted and retried.

Quantization is conservative: level 0 is exact, higher levels use an absolute error budget,
and topology/materials/fluids are retained where they cannot be represented safely.

## Job lifetimes and publication

`TerrainRenderWork` keeps one scheduler and one published representation per chunk:

- A job captures requested quality, source revision, and the **published seam quality** of
  each participating face/edge neighbour.
- A result is discarded if the target revision/quality or a participating neighbour's
  displayed quality changed.
- Q0 jobs bypass quantization. All jobs mesh only their target representation; the full
  detail mesh is never built first for a lower-detail job.
- Old graphics stay published until the replacement is uploaded; replacement is atomic.
- Neighbour-presence/revision churn is coalesced by a settle window and a per-chunk rebuild
  cooldown. Departure is prioritized, and a departed chunk's graphics are retained for a
  bounded window so a shared wall is not exposed before adjacent replacements publish.

Requested quality, published quality and seam compatibility are distinct. A neighbour's
requested change alone does not rebuild dependants; its published representation does. That
prevents cyclic invalidation between adjacent chunks.

## Seam continuity

Neighbours are passed as:

```csharp
readonly record struct MeshNeighbor(
    MeshRegion Region, SurfaceOctree? Snapshot,
    bool IsOutsideWorld = false, float TessellationScale = 1f);
```

The render job supplies each neighbour's snapshot at that neighbour's currently published
quality and its tessellation scale. The mesher:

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
- `LayeredTextureCompositor` composites block + overlays into a 32×32 tile on demand.
- `TerrainTextureAtlas` packs 32×32 tiles into wrap-padded 64×64 slots on a 1024×1024
  RGBA8 texture (16×16 = 256 tiles), with mipmaps and anisotropic filtering.
- `TerrainMaterialCache` owns non-atlas materials and texture lookups.
- Padding is periodic so mip levels do not bleed between adjacent tiles.

The atlas is enabled by default; `LUNARRAY_DISABLE_TERRAIN_ATLAS=1` disables it for debugging.
A world with more distinct layer combinations than the atlas capacity falls back to
per-material draws.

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

The mesher emits `FoliageRegion` contours for exposed covered top surfaces. For chunks within
the foliage distance, `TerrainRenderWork` builds deterministic crossed-quad billboards on a
worker (`ChunkFoliageBuilder`), uploads a GPU batch per foliage texture (split at the 16-bit
index limit), and `TerrainSurfaceRenderer` draws them in the cutout pass with `FoliageShader`
(wind sway, distance fade, shadows/lights). `[rendering.foliage]` gates
enabled/distance/density.

Deterministic trees, boulders and other world props are a separate system
(`BiomePropManager`) and are not derived from the terrain mesh.

## Culling and visibility

- `ViewFrustum` tests chunk bounds against the camera.
- `UpdateFrustumVisibility(camera, aspect)` prepares render work, counts visible chunks,
  triangles and draw calls, and keeps hidden resident chunks published within hysteresis.
- `ShowWater`, `FoliageEnabled` and distance checks gate their respective systems.
- Chunk residency is independent of visibility; camera rotation affects scheduling priority,
  not LOD selection. LOD uses distance to bounds only.

## Diagnostics and tuning

The developer HUD reports:

- requested/published chunks by level and pending LOD replacements,
- derived-cache hits/misses/count,
- rebuild amplification (`quality`/`settle`/`departure`),
- last quantization ms/allocation and mesh build ms,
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
