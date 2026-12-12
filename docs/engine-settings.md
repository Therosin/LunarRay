# Engine Settings

`EngineSettings` is the single settings manager. It owns loading, typed values, defaults,
validation/clamping, profile resolution and the resolved values consumers read. It is not
replaced by this phase; the existing system was extended.

- `EngineSettings` — parse `engine.toml`, defaults, validation, typed sections.
- `UserSettingsService` — persists only user overrides to `<data_dir>/user.toml` and
  rebuilds the effective settings by overlaying them on `engine.toml`.
- `GameBootConfig` — Lua boot-script merge, unchanged.

There is no second configuration system. `engine.toml` at the repository root is the source
document; the packaged runtime copy is `package/engine.toml`.

## Hierarchy

```
[performance]              preset, quality_multiplier, adaptive, execution budgets,
                           terrain cache/quantized budgets, representation cap,
                           foliage_builds_per_tick, terrain_demand_refresh_ticks
[world]                    seed, world_height, player_residency_radius, unload_hysteresis_chunks
[generation]               biome_region_size, organic_biome_blending, terrain_quantization_level
[rendering]                render_distance, fov, frustum_culling, texture_filter, mipmaps, show_water
[rendering.terrain]        minimum_quantization_level, base_tessellation_scale,
                           smooth_terrain_normals, terrain_macro_variation
[rendering.foliage]        enabled, distance, density
[rendering.props]          enabled, distance
[rendering.shadows]        enabled, map_size, distance, strength, terrain_taps
[rendering.lighting]       lighting_shader, max_point_lights, point_light_distance
[rendering.lod]            enabled, hysteresis, [[levels]] distance/quantization/tessellation_scale
[rendering.fog]            enabled, start_ratio, end_ratio
[atmosphere]               time_of_day, time_scale, fog_density, fog_height_falloff, fog_base_height
[engine] [runtime] [window] [audio] [simulation] [controls] [storage] [diagnostics]
[keybindings] [brushes]    unchanged
```

Typed accessors on `EngineSettings`:

```csharp
settings.Performance       // PerformanceSettings + resolved Profile
settings.World             // WorldSettings
settings.Generation        // GenerationSettings
settings.Rendering         // RenderingSettings
settings.TerrainRendering  // TerrainRenderSettings
settings.Foliage / Props / Shadows / Lighting
settings.RenderFog         // FogSettings (render-distance fog)
settings.Atmosphere        // AtmosphereSettings (environmental fog/time)
settings.Lod               // LodSettings (bands + legacy chunk fields)
settings.TerrainBudget     // TerrainBudgetSettings (bounded product cache/scheduling)
settings.ResolveQualityProfile()
```

The flat properties (`RenderDistance`, `FogEnabled`, `TerrainTessellationScale`, …) remain
the single source of truth; the typed sections are projections of them.

## New controls and consumption status

| Control | Path | Status |
|---|---|---|
| Performance preset | `performance.preset` | Parsed; resolved into `PerformanceProfile`. **Consumed by `LodManager`.** |
| Quality multiplier | `performance.quality_multiplier` | Parsed (custom preset only); profile resolved. **Consumed by `LodManager`.** |
| Adaptive quality | `performance.adaptive` | Parsed; **disabled by default and not consumed** (no FPS controller yet). |
| Minimum render quantization | `rendering.terrain.minimum_quantization_level` | Parsed/validated to `OctreeQuantizer`'s supported range (0..16). **Consumed by `LodManager`** as the floor. |
| Base tessellation scale | `rendering.terrain.base_tessellation_scale` | **Consumed now** as the base multiplier in the per-chunk `RenderQuality`. |
| LOD enabled | `rendering.lod.enabled` | **Consumed now** by `LodManager`. Disabled uses a uniform configured quality (minimum + preset; Q0/base at defaults). |
| LOD hysteresis | `rendering.lod.hysteresis` | World units; **consumed now** by `LodManager` (per-chunk hysteresis). |
| LOD bands | `[[rendering.lod.levels]]` | Parsed/validated/normalized; **consumed now** by `LodManager`. |
| Terrain CPU cache budget | `performance.terrain_cache_cpu_mb` | **Consumed now** by `TerrainRenderWork` as a retained-byte budget for inactive representations (LRU eviction). |
| Terrain GPU cache budget | `performance.terrain_cache_gpu_mb` | **Consumed now** by `TerrainRenderWork`; same policy, independent GPU-byte accounting. |
| Quantized cache budget | `performance.terrain_quantized_cache_mb` | **Consumed now** by `QuantizedSurfaceCache` as a soft retained-byte budget. |
| Representations per chunk | `performance.terrain_max_representations_per_chunk` | **Consumed now**; caps cached LOD/seam variants per chunk (default 4). |
| Foliage builds per tick | `performance.foliage_builds_per_tick` | **Consumed now**; bounds foliage composition work (0 disables). |
| Demand refresh cadence | `performance.terrain_demand_refresh_ticks` | **Consumed now**; backstop for a full demand/rank refresh when nothing else changes. |
| Player movement tick | `runtime.movement_tick_hz` | **Consumed now**; fixed movement simulation rate shared by client prediction and server authority. Sent to clients in the join response. |
| Client flight | `controls.allow_client_flight` | **Consumed now**; server-authoritative permission for remote clients to request scripted flight (default off). Enforced on the server and advertised in the join response. |

Budget defaults (192 MB CPU, 192 MB GPU, 96 MB quantized, 4 representations/chunk) come from
the measured settled working set. They only bound what the camera actually requested; the cache
never prebuilds, so changing a budget never changes what is rendered and never drops active
coverage. A settings reload applies new budgets live by trimming cached products on the next
tick.

Everything else retains its existing consumer. Generation quantization
(`generation.terrain_quantization_level`, default `0.5` world unit) is **not** render
quantization: it snaps/simplifies authoritative generated terrain before collapse and
changes terrain shape. `0.0` is the explicit full-resolution opt-in. Changing it affects
newly generated chunks; regenerate a world for a visually consistent comparison. Render LOD
never mutates this baseline.

## Precedence and migration

For a single file:

```
new section key  >  legacy section key  >  root key  >  built-in default
```

Examples:

- `[rendering] render_distance` beats `[graphics] render_distance` and
  `[world] render_distance`.
- `[rendering.terrain] base_tessellation_scale` beats legacy
  `[graphics] terrain_tessellation_scale`; `tessellation_scale` in `[rendering.terrain]`
  is accepted as an alias with `base_tessellation_scale` taking precedence.
- `[world] unload_hysteresis_chunks` beats `[performance] unload_hysteresis_chunks`.
- `[generation] biome_region_size` beats `[world] biome_region_size`.

For overlays (`user.toml`):

- **The overlay always wins over `engine.toml`.** Legacy keys in a user overlay are
  normalized onto their canonical new paths before merging, so an older `user.toml` keeps
  overriding a newer `engine.toml`. Within the overlay itself, a new key beats a legacy key
  for the same setting.
- Overrides written through `UserSettingsService` (including the Lua `Settings.*` menu) are
  stored under canonical new paths, so a legacy set followed by a new set (or vice versa)
  updates the same value and the last write wins.
- The user file is not rewritten or discarded on load. Only keys the user explicitly set
  are stored; unknown keys remain in the file.

Legacy keys are still accepted indefinitely during migration:

| Legacy | Canonical |
|---|---|
| `[graphics] render_distance` | `[rendering] render_distance` |
| `[graphics] fov` | `[rendering] fov` |
| `[graphics] fog_enabled/start_ratio/end_ratio` | `[rendering.fog] enabled/start_ratio/end_ratio` |
| `[graphics] smooth_terrain_normals` | `[rendering.terrain] smooth_terrain_normals` |
| `[graphics] terrain_macro_variation` | `[rendering.terrain] terrain_macro_variation` |
| `[graphics] terrain_tessellation_scale` | `[rendering.terrain] base_tessellation_scale` |
| `[graphics] texture_filter/mipmaps/show_water` | `[rendering] texture_filter/mipmaps/show_water` |
| `[graphics] lighting_shader` | `[rendering.lighting] lighting_shader` |
| `[graphics] foliage_*` | `[rendering.foliage] enabled/distance/density` |
| `[graphics] props_enabled/prop_distance` | `[rendering.props] enabled/distance` |
| `[graphics] terrain_lod_enabled` | `[rendering.lod] enabled` |
| `[graphics] player_residency_radius` | `[world] player_residency_radius` |
| `[performance] frustum_culling` | `[rendering] frustum_culling` |
| `[performance] unload_hysteresis_chunks` | `[world] unload_hysteresis_chunks` |
| `[performance] fluid_simulation` | `[simulation] enabled` |
| `[atmosphere] shadows_enabled` | `[rendering.shadows] enabled` |
| `[atmosphere] shadow_map_size/distance/strength` | `[rendering.shadows] map_size/distance/strength` |
| `[atmosphere] terrain_shadow_taps` | `[rendering.shadows] terrain_taps` |
| `[atmosphere] max_point_lights/point_light_distance` | `[rendering.lighting] max_point_lights/point_light_distance` |
| `[world] biome_region_size/organic_biome_blending/terrain_quantization_level` | `[generation] …` |

Legacy-only `terrain_lod_start`, `terrain_lod_step`, `terrain_lod_max_level` and
`terrain_lod_hysteresis` remain parsed into their existing fields for compatibility, but the
bands are the authoritative LOD policy. `terrain_lod_hysteresis` is in chunks while
`rendering.lod.hysteresis` is world units.

## Performance profiles

`preset = "low" | "medium" | "high" | "custom"`. Medium is the baseline (1.0). Custom uses
`quality_multiplier` (0.25..4.0). Unknown presets fall back to medium.

Configured and effective values are separate:

- `ConfiguredQualityMultiplier` is the raw `quality_multiplier` from the file (used only by
  the custom preset).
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

The profile is applied by `LodManager` once per chunk quality resolution. Authoritative world
data, generation, collision, persistence and simulation accuracy are never scaled by it. The
base tessellation scale and the profile multiplier are composed exactly once, in the
LODManager's per-chunk `RenderQuality` (see below); the mesher never re-applies them.

## LOD bands

```toml
[rendering.lod]
enabled = false
hysteresis = 16.0            # world units

[[rendering.lod.levels]]
distance = 0.0               # world units
quantization = 0             # octree snapshot level (OctreeQuantizer.Min..MaxSupportedLevel)
tessellation_scale = 1.0     # multiplier on the base tessellation
```

Validation/normalization: unknown/missing levels fall back to the built-in four bands; bands
are sorted by distance; the first is pinned to 0; distances are made strictly increasing by
at least one world unit; quantization is clamped to
`OctreeQuantizer.MinSupportedLevel..MaxSupportedLevel` (0..16), owned by the quantization
primitive; tessellation is clamped to 0.1..2.0; at most 32 bands are kept.

## LODManager (implemented)

`LodManager` is the render-quality policy authority. It consumes resolved `EngineSettings`
and returns an immutable `RenderQuality` per chunk:

```csharp
LodManager lod = LodManager.FromSettings(settings);
lod.CameraPosition = camera.Position;              // main thread, once per frame
RenderQuality q = lod.Resolve(coord, chunk.Region);
```

Resolution rules:

- Distance is measured to the chunk's **spatial bounds** (AABB), not its centre, so rotation
  never changes selection.
- Configured band distances are multiplied once by `FullDetailDistanceScale` before use.
- Per-chunk hysteresis: a chunk coarsens only after passing the next band start by the
  configured margin, and refines only after falling below the current band start by the same
  margin. Small movement and threshold oscillation do not rebuild.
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
  disabled by turning distance bands off. With the defaults (minimum 0, medium preset) that
  is still Q0/base. Explicit raw debug mode bypasses all quality adjustments and returns
  Q0/base.
- No FPS-driven adaptive controller, hierarchical culling, mesh transitions or extended
  horizon are part of this implementation.

## Quantization and render pipeline

Per chunk job:

```
authoritative chunk (main-thread coherent snapshot)
    -> (level > 0) OctreeQuantizer.Quantize(snapshot, level)
    -> derived SurfaceOctree
    -> AdaptiveSurfaceMesher.Build(snapshot, content, quality)
    -> GPU upload
    -> atomic publication (old graphics kept until the replacement is uploaded)
```

- **Q0 bypasses quantization.** The job meshes the coherent snapshot directly.
- Each worker captures its requested quality and source revision when scheduled. The
  authoritative octree, collision, edits, simulation, persistence and replication are never
  modified or replaced by derived data.
- `QuantizedSurfaceCache` keys derived snapshots by `(coord, source revision, level)`, is
  safe for concurrent workers, is bounded, and prunes non-resident chunks. Hits are reused
  across the chunk and its neighbour lookups; misses are measured.
- `TerrainRenderWork` keeps its single scheduler. A job's stamp includes the target quality,
  the source revision, and the **published seam quality** of each participating face/edge
  neighbour. A result is discarded if the target revision, requested quality, or a
  participating neighbour's displayed quality changed. Neighbour presence churn is coalesced
  by the settle window plus a per-chunk rebuild cooldown; departure is scheduled ahead of
  settle-only refinements.
- A departing chunk's graphics are retained for a bounded window so a missing boundary is
  never exposed before adjacent replacements are published.
- Published geometry is replaced atomically. Old graphics are retired after the replacement
  uploads, so continuous movement does not expose holes.

## Spatial continuity

The boundary machinery is render-derived and uses the actual geometry of each representation:

- A job receives each neighbour's snapshot at the neighbour's **currently published**
  quality (requested quality only before that neighbour has published once), plus its
  tessellation scale (`MeshNeighbor.TessellationScale`). Requested, published and seam
  compatibility are distinct: a neighbour's requested change alone does not rebuild its
  dependants; its published representation does.
- `CollectSeamPoints` contributes each side's boundary vertices, including interior
  tessellation points along the shared plane, and clips against both representations.
  Both sides therefore converge on the same T-junction set for:
  same level/different tessellation, different quantization levels, and raw↔quantized
  transitions.
- A neighbour LOD change is a dependency once it publishes; the dependent chunk rebuilds
  against the displayed geometry even though its own source revision is unchanged.
- Departure is not treated like arrival. A departing chunk's published graphics are retained
  for a bounded window (`BoundaryRetentionTicks`) while adjacent chunks emit their own
  boundary, so retirement cannot expose a missing wall without replacement geometry.
- Neighbour-presence/revision churn is coalesced by the settle window and a per-chunk
  rebuild cooldown. Departure is prioritized within that bound; target revision and quality
  changes schedule immediately. This bounds rebuild amplification without delaying important
  replacements.
- Publication remains per chunk and atomic. During a multi-chunk LOD transition two
  neighbours can briefly publish different levels before both replacements complete; each
  replacement is built against the neighbour's displayed level, so the shared boundary stays
  covered. No transition mesh/skirt is added in this pass. Fog is not used to hide boundary
  geometry.
- No overlapping filler surfaces, fog masking or authoritative-data stitching is used.

## Developer quality override

For visual comparison, the override runs through the real pipeline:

- **F7** cycles: normal bands → raw (Q0) → Q1 → Q2 → Q4 → tessellation 0.5× → combined
  (Q2 + tessellation 0.5×) → normal.
- **F8** toggles distance LOD on/off. Off applies the uniform configured quality (minimum
  quantization + preset; Q0/base with defaults).
- Environment variables (useful for probes):
  `LUNARRAY_LOD_ENABLED=0|1`, `LUNARRAY_LOD_DEBUG=raw|q1|q2|q4|tess|combined`,
  `LUNARRAY_LOD_QUANT_LEVEL=<n>`, `LUNARRAY_LOD_TESS=<scale>`.
- Public API: `OctreeChunkStreamer.ToggleTerrainLod()`,
  `CycleTerrainLodOverride()`, `SetTerrainLodFixedQuality(RenderQuality?)`.

The debug HUD shows: published chunks by level, pending LOD replacements,
derived-cache hits/misses/bypass, last quantization time and allocation, mesh build time,
and visible triangles by level.

## Measurements

Reference numbers from `tools/QuantBench` (20 generated terrain chunks, depth 4,
`--grid 4 --spacing 4`, Release, single-threaded microbenchmark):

| Level | Quantize ms/chunk | Allocated MB/chunk | Result leaves | Result triangles | Combined ms/chunk |
|---|---|---|---|---|---|
| 0 (raw) | 0 (bypass) | 0 | 100% | 100% | 37.1 median / 56.2 mean* |
| 1 | 7.7 | 3.7 | 75.0% | 99.9% | 49.9 |
| 2 | 5.9 | 3.7 | 50.5% | 95.4% | 41.8 |
| 3 | 5.8 | 3.7 | 49.1% | 95.1% | 37.5 |
| 4 | 5.8 | 3.7 | 48.3% | 94.0% | 35.9 |
| 5 | 5.3 | 3.7 | 47.0% | 92.4% | 35.1 |
| 6 | 5.3 | 3.7 | 46.4% | 92.1% | 33.2 |

\* The Q0 mean is pulled up by two cold-start/JIT outliers (333.8 ms and 166.0 ms); the
median is the representative first-build cost. Q1 is therefore **not** cheaper than Q0 on
initial construction (median +5 ms); its payoff is fewer leaves, reused derived snapshots,
and combined tessellation reduction. The HUD reports live cache/rebuild/quantization costs,
including per-chunk rebuild counts (`quality/settle/departure`) for amplification tracking.

Reproduce with `dotnet run --project tools/QuantBench -c Release -- --grid 4 --depth 4 --levels 6 --spacing 4`.
Quantization runs on workers and is cached per `(chunk, revision, level)`; the live HUD
reports the observed quantization/mesh cost. Frame-time average/P95/P99 and per-frame
visible triangles are captured by the existing client profiler and the LOD HUD line during
in-game stationary and movement runs; they are not reproduced by the offline benchmark.

## Per-operation tessellation

Tessellation is not a process-global static:

- `RenderQuality(QuantizationLevel, TessellationScale)` is an immutable value.
- `AdaptiveSurfaceMesher.Build(snapshot, content, quality, ...)` captures the scale for that
  build. The baseline overload uses `RenderQuality.Default` (scale 1.0).
- `OctreeCellGeometry.SurfaceTolerance(patchSize, tessellationScale)` and
  `SurfacePatch.Segments(tessellationScale)` take the explicit scale; `Segments()` remains
  the baseline for collision/raycasting.
- `TerrainRenderWork` captures the resolved quality per scheduled job before starting the
  worker. Concurrent chunks may use different LOD/tessellation values without shared state.
- `TerrainSurfaceRenderer.SetBaseRenderQuality` updates future jobs; in-flight jobs keep
  their captured value. `SetQualityProvider` installs the LOD policy.
- `OctreeCellGeometry.TessellationScale` (the old global) is removed.

Baseline scale 1.0 reproduces the previous tessellation exactly.

## Validation and tests

Existing clamps remain (render distance 2..24, fog end > start, world height multiples of
16, shadow map 512..4096, etc.). New clamps: preset fallback, quality multiplier
0.25..4.0, minimum quantization and band quantization to the primitive's supported range
(0..16), tessellation 0.1..2.0, LOD hysteresis 0..256, band distances as above.

`LunarRay.Settings.Tests` (17 tests) covers defaults (including the simplified generation
quantum `0.5` and explicit `0.0` full resolution), legacy-only configs, new/legacy
equivalence, new-over-legacy precedence, legacy user overlays, presets/profiles
(configured vs effective, inverse quantization bias), band parsing/normalization,
fallback bands, invalid-value clamping, texture filters, the render-quality policy
accessors, the primitive-owned quantization bounds, and the repository `engine.toml` values.
`LunarRay.Meshing.Tests` (95 passed, 1 skipped) covers: concurrent meshes at different
tessellation scales; baseline equality; LOD band selection from bounds distance;
hysteresis stability (including a continuous-movement sweep); profile composition and
minimum quantization; full-detail distance scaling; all fixed-quality override modes; Q0
bypass; derived-cache hits/reuse, bounding, pruning, revision replacement, concurrent
sharing, cancellation isolation and build-failure recovery; payload/deformation
immutability; a mixed raw/quantized seam test; a same-level/different-tessellation seam
test; published-quality rebuilds; departure retention; bounded churn amplification; foliage
billboard determinism/local-space/density; and the existing mesher/octree/render-work suite.
