# Engine Settings

`EngineSettings` is the single settings manager. It owns loading, typed values, defaults,
validation/clamping, profile resolution and the resolved values consumers read.

- `EngineSettings` — parse `engine.toml`, defaults, validation, typed sections.
- `UserSettingsService` — persists only user overrides to `<data_dir>/user.toml` and
  rebuilds the effective settings by overlaying them on `engine.toml`.
- `GameBootConfig` — Lua boot-script merge.

There is no second configuration system. `engine.toml` at the repository root is the
source document; the packaged runtime copy is `package/engine.toml`.

**This page covers behaviour and design only.** The canonical key spec — every section,
key, default, clamp range, the config-file search, environment variables, and
precedence/migration — lives in [engine.toml](/reference/engine-toml). Key tables are
not repeated here.

Typed accessors on `EngineSettings` include `Performance` (with the resolved `Profile`),
`World`, `Generation`, `Rendering`, `TerrainRendering`, `Foliage` / `Props` / `Shadows`
/ `Lighting`, `RenderFog`, `Atmosphere`, `Lod`, and `TerrainBudget`
(bounded product-cache/scheduling budgets), plus `ResolveQualityProfile()`. The flat
properties (`RenderDistance`, `FogEnabled`, `TerrainTessellationScale`, …) remain the
single source of truth; the typed sections are projections of them.

## Performance profiles

`preset = "low" | "medium" | "high" | "custom"`. Medium is the baseline (1.0). Custom
uses `quality_multiplier` (0.25..4.0). Unknown presets fall back to medium.

Configured and effective values are separate:

- `ConfiguredQualityMultiplier` is the raw `quality_multiplier` from the file (used only
  by the custom preset).
- `EffectiveQualityMultiplier` (alias `QualityMultiplier`) is the preset-resolved value.
- `PerformanceSettings.Profile.Multiplier` is the same effective value used by consumers.

`ResolveQualityProfile()` returns a typed bias, not a blind multiplication. The
quantization bias uses a **deterministic inverse mapping** from the multiplier:
`round(-log2(multiplier))`, clamped to `[-2, +2]`. Medium (1.0) is neutral; low (0.5)
adds +1 (coarser snapshot); high (2.0) subtracts 1. Custom uses the same formula and is
bounded.

| Field | Low (0.5) | Medium (1.0) | High (2.0) | Direction |
|---|---|---|---|---|
| `TessellationScaleMultiplier` | 0.5 | 1.0 | 2.0 | higher quality → finer |
| `QuantizationLevelOffset` | +1 | 0 | −1 | higher quality → finer snapshot |
| `FullDetailDistanceScale` | 0.5 | 1.0 | 2.0 | higher quality → farther |
| `FoliageDensityScale` | 0.5 | 1.0 | 2.0 | higher quality → denser |
| `ShadowResolutionScale` | 0.5 | 1.0 | 2.0 | higher quality → larger |

The profile is applied by `LodManager` once per chunk quality resolution. It biases
render quality only: authoritative world data, generation, collision, persistence and
simulation accuracy are never scaled by it. The base tessellation scale and the profile
multiplier are composed exactly once, in `LodManager`'s per-chunk `RenderQuality`;
the mesher never re-applies them. `performance.adaptive` is parsed but has no consumer
(no FPS-driven adaptive controller exists).

## Terrain cache budgets (behaviour)

The `[performance]` terrain budgets (`terrain_cache_cpu_mb`, `terrain_cache_gpu_mb`,
`terrain_quantized_cache_mb`, `terrain_max_representations_per_chunk`,
`foliage_builds_per_tick`, `terrain_demand_refresh_ticks`,
`terrain_persistent_cache_mb` — defaults/ranges in
[engine.toml](/reference/engine-toml)) only bound retained work:

- They cap what the camera actually requested; the caches never prebuild, so changing a
  budget never changes what is rendered and never drops active coverage. A settings
  reload applies new budgets live by trimming cached products on the next tick.
- CPU and GPU representation caches use independent byte accounting with LRU eviction.
- `terrain_max_representations_per_chunk` caps cached LOD/seam variants per chunk, so a
  repeated LOD round-trip or neighbour flip-and-return is a cache hit.
- `foliage_builds_per_tick` bounds foliage composition work (`0` disables it);
  `terrain_demand_refresh_ticks` is the backstop cadence for a full demand/rank refresh.

## LOD bands and LodManager

Band syntax, defaults, validation/normalization (sorted, first pinned to 0, strictly
increasing by ≥1 world unit, quantization clamped to the quantizer's supported range,
tessellation 0.1..2.0, at most 32 bands) are specified in
[engine.toml](/reference/engine-toml) § `[rendering.lod]`.

`LodManager` is the render-quality policy authority. It consumes resolved
`EngineSettings` and returns an immutable `RenderQuality` per chunk:

```csharp
LodManager lod = LodManager.FromSettings(settings);
lod.CameraPosition = camera.Position;              // main thread, once per frame
RenderQuality q = lod.Resolve(coord, chunk.Region);
```

Resolution rules:

- Distance is measured to the chunk's **spatial bounds** (AABB), not its centre, so
  rotation never changes selection.
- Configured band distances are multiplied once by `FullDetailDistanceScale` before use.
- Per-chunk hysteresis: a chunk coarsens only after passing the next band start by the
  configured margin, and refines only after falling below the current band start by the
  same margin. Small movement and threshold oscillation do not rebuild.
- Composition is applied exactly once:

```csharp
int level = Math.Clamp(
    band.QuantizationLevel + profile.QuantizationLevelOffset,
    terrain.MinimumQuantizationLevel,
    OctreeQuantizer.MaxSupportedLevel);
float tessellation = Math.Clamp(
    band.TessellationScale * profile.TessellationScaleMultiplier * terrain.BaseTessellationScale,
    0.1f, 2.0f);
var quality = new RenderQuality(level, tessellation);
```

- `rendering.lod.enabled = false` resolves a **uniform** quality from
  `minimum_quantization_level + profile.QuantizationLevelOffset` and
  `base_tessellation_scale × profile.TessellationScaleMultiplier`; the preset is not
  disabled by turning distance bands off. With the defaults (minimum 0, medium preset)
  that is still Q0/base. Explicit raw debug mode bypasses all quality adjustments and
  returns Q0/base.
- No FPS-driven adaptive controller, hierarchical culling, mesh transitions or extended
  horizon are part of this implementation.

## Quantization and render pipeline

Per chunk job:

```text
authoritative chunk (main-thread coherent snapshot)
    -> (level > 0) OctreeQuantizer.Quantize(snapshot, level)
    -> derived SurfaceOctree
    -> AdaptiveSurfaceMesher.Build(snapshot, content, quality)
    -> GPU upload
    -> atomic publication (old graphics kept until the replacement is uploaded)
```

- **Q0 bypasses quantization.** The job meshes the coherent snapshot directly.
- Each worker captures its requested quality and source revision when scheduled. The
  authoritative octree, collision, edits, simulation, persistence and replication are
  never modified or replaced by derived data.
- `QuantizedSurfaceCache` keys derived snapshots by `(coord, source revision, level)`,
  is safe for concurrent workers, is bounded, and prunes non-resident chunks. Hits are
  reused across the chunk and its neighbour lookups; misses are measured.
- `TerrainRenderWork` keeps its single scheduler. A job's stamp includes the target
  quality, the source revision, and the **published seam quality** of each participating
  face/edge neighbour. A result is discarded if the target revision, requested quality,
  or a participating neighbour's displayed quality changed. Neighbour presence churn is
  coalesced by the settle window plus a per-chunk rebuild cooldown; departure is
  scheduled ahead of settle-only refinements.
- A departing chunk's graphics are retained for a bounded window so a missing boundary is
  never exposed before adjacent replacements are published.
- Published geometry is replaced atomically. Old graphics are retired after the
  replacement uploads, so continuous movement does not expose holes.

Generation-time `terrain_quantization_level` (default `0.5`) is a separate knob: it
snaps/simplifies authoritative generated terrain before collapse and changes terrain
shape. `0.0` is the explicit full-resolution opt-in. See
[engine.toml](/reference/engine-toml) § `[generation]`.

## Spatial continuity

The boundary machinery is render-derived and uses the actual geometry of each
representation:

- A job receives each neighbour's snapshot at the neighbour's **currently published**
  quality (requested quality only before that neighbour has published once), plus its
  tessellation scale (`MeshNeighbor.TessellationScale`). Requested, published and seam
  compatibility are distinct: a neighbour's requested change alone does not rebuild its
  dependants; its published representation does.
- `CollectSeamPoints` contributes each side's boundary vertices, including interior
  tessellation points along the shared plane, and clips against both representations.
  Both sides therefore converge on the same T-junction set for: same
  level/different tessellation, different quantization levels, and raw↔quantized
  transitions.
- A neighbour LOD change is a dependency once it publishes; the dependent chunk rebuilds
  against the displayed geometry even though its own source revision is unchanged.
- Departure is not treated like arrival. A departing chunk's published graphics are
  retained for a bounded window (`BoundaryRetentionTicks`) while adjacent chunks emit
  their own boundary, so retirement cannot expose a missing wall without replacement
  geometry.
- Neighbour-presence/revision churn is coalesced by the settle window and a per-chunk
  rebuild cooldown. Departure is prioritized within that bound; target revision and
  quality changes schedule immediately. This bounds rebuild amplification without
  delaying important replacements.
- Publication remains per chunk and atomic. During a multi-chunk LOD transition two
  neighbours can briefly publish different levels before both replacements complete; each
  replacement is built against the neighbour's displayed level, so the shared boundary
  stays covered. No transition mesh/skirt is added. Fog is not used to hide boundary
  geometry.
- No overlapping filler surfaces, fog masking or authoritative-data stitching is used.

## Developer quality override

For visual comparison, the override runs through the real pipeline:

- **F7** cycles: normal bands → raw (Q0) → Q1 → Q2 → Q4 → tessellation 0.5× → combined
  (Q2 + tessellation 0.5×) → normal.
- **F8** toggles distance LOD on/off. Off applies the uniform configured quality
  (minimum quantization + preset; Q0/base with defaults).
- Environment variables (useful for probes):
  `LUNARRAY_LOD_ENABLED=0|1`, `LUNARRAY_LOD_DEBUG=raw|q1|q2|q4|tess|combined`,
  `LUNARRAY_LOD_QUANT_LEVEL=<n>`, `LUNARRAY_LOD_TESS=<scale>`.
- Public API: `OctreeChunkStreamer.ToggleTerrainLod()`,
  `CycleTerrainLodOverride()`, `SetTerrainLodFixedQuality(RenderQuality?)`.

The debug HUD shows: published chunks by level, pending LOD replacements,
derived-cache hits/misses/bypass, last quantization time and allocation, mesh build
time, and visible triangles by level.

## Measurements

Offline `tools/QuantBench` measurements (quantize/mesh cost by level, leaf/triangle
retention, topology-change rates) are owned by the deep spec at
[Octree quantization](/octree-quantization) § "Measured results", which also gives the
reproduction command (`--grid`, `--depth`, `--levels`, `--spacing`). They are not
duplicated here. Frame-time statistics and per-frame visible triangles are live-HUD /
client-profiler data, not offline-benchmark output.

## Per-operation tessellation

Tessellation is not a process-global static:

- `RenderQuality(QuantizationLevel, TessellationScale)` is an immutable value.
- `AdaptiveSurfaceMesher.Build(snapshot, content, quality, ...)` captures the scale for
  that build. The baseline overload uses `RenderQuality.Default` (scale 1.0).
- `OctreeCellGeometry.SurfaceTolerance(patchSize, tessellationScale)` and
  `SurfacePatch.Segments(tessellationScale)` take the explicit scale; `Segments()`
  remains the baseline for collision/raycasting.
- `TerrainRenderWork` captures the resolved quality per scheduled job before starting
  the worker. Concurrent chunks may use different LOD/tessellation values without
  shared state.
- `TerrainSurfaceRenderer.SetBaseRenderQuality` updates future jobs; in-flight jobs keep
  their captured value. `SetQualityProvider` installs the LOD policy.

Baseline scale 1.0 reproduces the previous tessellation exactly.

## Validation

Clamps and normalization are specified per key in
[engine.toml](/reference/engine-toml). Test coverage lives in
`LunarRay.Settings.Tests` (defaults, legacy/migration equivalence and precedence,
profiles, band parsing/normalization, clamping, repository `engine.toml` values) and
`LunarRay.Meshing.Tests` (LOD/seam/cache behaviour, quantization, mesher/render-work
suite); see those projects for the current test lists rather than counts here.
