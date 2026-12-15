---
title: engine.toml
description: Reference for the current engine.toml hierarchy, defaults, clamps, migration and environment overrides.
---

# engine.toml

`engine.toml` supplies startup defaults. `Scripts/init.lua` can override the world/game
subset (see [Your first game](/guide/first-game)).

This page is the **canonical key specification** for `engine.toml`: every key, its
built-in default (the `EngineSettings.Parse` fallback in `core/EngineSettings.cs`), its
clamp range, and its meaning. [Engine settings](/engine-settings) covers behaviour and
design only and intentionally does not repeat key tables.

## Config file search

The first existing candidate wins (`EngineSettings.EnumerateConfigCandidates`,
`EngineSettings.cs:635-675`). Candidates are generated in this order, deduplicated:

1. `<exe dir>/engine.toml`, then `<exe dir>/package/engine.toml`;
2. `<cwd>/engine.toml`, then `<cwd>/package/engine.toml`;
3. for **each ancestor** of the exe dir (parent, grandparent, … to the root):
   `<ancestor>/engine.toml`, then `<ancestor>/package/engine.toml`;
4. for **each ancestor** of the cwd: the same pair.

So an explicit exe-dir or cwd file is never shadowed by an ancestor of the other root,
and a repo-root `package/engine.toml` is found from a binary nested under `package/`.
If no candidate exists, built-in defaults are used (with a warning).

Missing keys use the built-in defaults below. Sections are grouped by responsibility;
legacy `[graphics]`, `[world]`, `[performance]` and `[atmosphere]` keys are still
accepted (see [Precedence and migration](#precedence-and-migration)). Where the shipped
`engine.toml` / `package/engine.toml` value differs from the built-in fallback, the table
notes it (the shipped file sets `rendering.render_distance = 20`; the built-in fallback
when no file is found is `10`).

## Settings hierarchy

```text
[performance]        quality preset + execution budgets
[world]              authoritative world identity and residency
[generation]         procedural generation (NOT render quantization)
[rendering]          general render properties
[rendering.terrain]  render quantization floor + base tessellation
[rendering.foliage]  grass/flower billboards
[rendering.props]    biome prop scatter
[rendering.shadows]  directional shadow pass
[rendering.lighting] sun/ambient/point-light shader
[rendering.lod]      distance quality bands (LodManager)
[rendering.fog]      render-distance fog
[atmosphere]         time of day + environmental height fog
```

The flat `EngineSettings` properties remain the single source of truth; the typed sections
are projections. See [Engine settings](/engine-settings) for how profiles, LOD policy and
the terrain caches behave; precedence/migration are specified at the end of this page.

## `[engine]`

| Key | Default | Values | Meaning |
|---|---|---|---|
| `debug` | `false` | bool | Debug logging and diagnostics |
| `log_level` | `"info"` | `info`, `warning`, `error`, `debug` | Minimum log level |
| `scene_preset` | `"singleplayer"` | `singleplayer`, `headless` | Scene tree preset |
| `boot_script` | `"init.lua"` | path in scripts VFS | Game boot script |

`scene_preset` can also be set with `LUNARRAY_SCENE_PRESET`, `--headless`,
`--singleplayer`, or `--scene-preset=<name>`.

## `[runtime]`

| Key | Default | Range | Meaning |
|---|---|---|---|
| `target_fps` | `60` | 0–1000 | Render loop cap; `0` = uncapped |
| `task_target_fps` | `60` | 1–1000 | Scheduler tick rate |
| `task_background_workers` | `0` | 0–64 | Background workers; `0` = auto (`cores - 1`, max 4) |
| `logic_tick_hz` | `20` | 1–240 | Fixed tick rate for IO network signal & pub/sub propagation |
| `movement_tick_hz` | `60` | 20–240 | Fixed player movement step shared by client prediction and server authority |

## `[window]`

| Key | Default | Range | Meaning |
|---|---|---|---|
| `width` | `1280` | 320–16384 | Window width |
| `height` | `720` | 200–16384 | Window height |
| `title` | `"LunarRay - Octree World Engine"` | string | Startup title |
| `fullscreen` | `false` | bool | Exclusive fullscreen |
| `borderless` | `false` | bool | Borderless window |
| `vsync` | `true` | bool | Vertical sync |
| `resizable` | `true` | bool | Resizable window |
| `high_dpi` | `true` | bool | High-DPI rendering |
| `msaa4x` | `true` | bool | 4× MSAA |

## `[performance]`

| Key | Default | Range | Meaning |
|---|---|---|---|
| `preset` | `"medium"` | `low`, `medium`, `high`, `custom` | Quality profile; medium is the neutral baseline |
| `quality_multiplier` | `1.0` | 0.25–4.0 | Raw multiplier used only by `custom` |
| `adaptive` | `false` | bool | Parsed but unused; no FPS controller yet |
| `chunk_loads_per_tick` | `12` | 1–32 | New chunks queued per frame |
| `chunk_unloads_per_tick` | `8` | 1–32 | Distant chunks queued for unload |
| `chunk_gpu_uploads_per_tick` | `8` | 1–32 | Render meshes uploaded per frame |
| `chunk_gpu_unloads_per_tick` | `12` | 1–64 | GPU buffers freed per frame |
| `chunk_background_schedules_per_tick` | `16` | 1–64 | Generation jobs scheduled per frame |
| `max_dirty_remeshes_per_frame` | `4` | 1–16 | Edited chunks remeshed per frame |
| `terrain_cache_cpu_mb` | `192` | 16–4096 | Retained CPU budget (MB) for inactive terrain representations; LRU-evicted by `TerrainRenderWork` |
| `terrain_cache_gpu_mb` | `192` | 16–4096 | Retained GPU budget (MB) for inactive terrain representations; independent GPU-byte accounting |
| `terrain_persistent_cache_mb` | `1024` | 0–4096 | Persistent (on-disk) terrain product-cache budget for local worlds, MB; `0` disables |
| `terrain_quantized_cache_mb` | `96` | 8–2048 | Retained-byte budget (MB) for the shared `QuantizedSurfaceCache` of derived snapshots |
| `terrain_max_representations_per_chunk` | `4` | 1–16 | Cached LOD/seam representation variants kept per chunk |
| `foliage_builds_per_tick` | `2` | 0–16 | Foliage products composed per tick; `0` disables foliage building |
| `terrain_demand_refresh_ticks` | `60` | 1–600 | Backstop cadence (ticks) for a full demand/rank refresh when nothing else triggers one |

The preset resolves once into `PerformanceProfile`:

| Profile field | Low (0.5) | Medium (1.0) | High (2.0) | Effect |
|---|---|---|---|---|
| `TessellationScaleMultiplier` | 0.5 | 1.0 | 2.0 | Higher quality → finer |
| `QuantizationLevelOffset` | +1 | 0 | −1 | Higher quality → finer snapshots |
| `FullDetailDistanceScale` | 0.5 | 1.0 | 2.0 | Higher quality → farther full detail |
| `FoliageDensityScale` | 0.5 | 1.0 | 2.0 | Higher quality → denser |
| `ShadowResolutionScale` | 0.5 | 1.0 | 2.0 | Higher quality → larger |

The profile biases render quality only. It never changes authoritative world data,
generation, collision, persistence or simulation accuracy. `adaptive` has no consumer.

## `[world]`

| Key | Default | Range | Meaning |
|---|---|---|---|
| `seed` | `183694` | int | Generation seed |
| `world_height` | `256` | 128–512 | Height in blocks, normalized to the chunk grid |
| `player_residency_radius` | `6` | 2–24 | XZ chunk radius demanding the camera-Y band for caves/overhangs/collision |
| `unload_hysteresis_chunks` | `2` | 0–6 | Extra margin beyond render distance before unloading |

## `[generation]`

| Key | Default | Range | Meaning |
|---|---|---|---|
| `biome_region_size` | `256` | 64–1024 | Macro biome scale, world units |
| `organic_biome_blending` | `true` | bool | Domain-warped borders vs. square grid |
| `terrain_quantization_level` | `0.5` | 0–16 | Vertical terrain quantum applied before octree construction/collapse |
| `geometry_cleanup` | `true` | bool | Bounded heightfield cleanup before octree construction |
| `geometry_cleanup_strength` | `1.0` | 0–4 | Cleanup tolerance multiplier; `0` disables cleanup |

`terrain_quantization_level` is **generation-time terrain simplification**, not render
quantization:

- `0.5` snaps generated heights to half-block steps.
- `0.0` is the explicit full-resolution opt-in.
- It changes the authoritative generated shape (and therefore collision/editing), not the
  runtime LOD representation.
- Changing it affects newly generated chunks; regenerate a world for a consistent
  comparison.

Do not confuse it with `[rendering.terrain] minimum_quantization_level` or the LOD bands.

Legacy `[world] biome_region_size`, `[world] organic_biome_blending`,
`[world] terrain_quantization_level`, `[world] geometry_cleanup` and
`[world] geometry_cleanup_strength` are still accepted; `[generation]` wins
(`Read*Precedence(..., generation, world)`, `EngineSettings.cs:824-833`).

## `[rendering]`

| Key | Default | Range | Meaning |
|---|---|---|---|
| `render_distance` | `10` (shipped file: `20`) | 2–24 | Horizontal chunk radius (20 ≈ 320 units). Legacy `[world] render_distance` and `[graphics] render_distance` are accepted; `[rendering]` wins (`EngineSettings.cs:517,727-728`) |
| `fov` | `65.0` | 40–110 | Vertical FOV, degrees |
| `frustum_culling` | `true` | bool | Skip chunks outside the view frustum |
| `texture_filter` | `"anisotropic_4x"` | `point`, `bilinear`, `trilinear`, `anisotropic_4x`, `anisotropic_8x`, `anisotropic_16x` | Texture sampling |
| `mipmaps` | `true` | bool | Generate mipmaps |
| `show_water` | `true` | bool | Draw the water surface |

Legacy `[graphics]` keys (`render_distance`, `fov`, `fog_*`, `texture_filter`, `mipmaps`,
`show_water`, etc.) are normalized onto the canonical paths.

## `[rendering.terrain]`

| Key | Default | Range | Meaning |
|---|---|---|---|
| `minimum_quantization_level` | `0` | 0–16 | Floor for LOD-selected render quantization |
| `base_tessellation_scale` | `1.0` | 0.1–2.0 | Base warped-patch tessellation multiplier |
| `smooth_terrain_normals` | `true` | bool | Smooth shading vs. crisp facets |
| `terrain_macro_variation` | `true` | bool | Procedural terrain color and biome blend detail |

The base tessellation scale and the performance-profile multiplier are composed exactly once
by `LodManager`; the mesher never re-applies them. `tessellation_scale` in this section is
accepted as an **alias** for `base_tessellation_scale` (with `base_tessellation_scale`
taking precedence when both are present; the legacy
`[graphics] terrain_tessellation_scale` is the further fallback). The alias is
defaults-only documentation: it is not present in the shipped `engine.toml`.

## `[rendering.foliage]` / `[rendering.props]`

| Key | Default | Range | Meaning |
|---|---|---|---|
| `foliage.enabled` | `true` | bool | Wind-swaying grass/flower billboards |
| `foliage.distance` | `5` | 1–12 | Foliage chunk radius |
| `foliage.density` | `1.0` | 0.1–2.5 | Billboard density multiplier |
| `props.enabled` | `true` | bool | Deterministic biome prop scatter (trees, boulders, cairns) |
| `props.distance` | `96.0` | 24–320 | Prop render radius, world units |

Foliage is built from the mesher's exposed top surfaces and drawn in the cutout pass when
enabled and within distance.

## `[rendering.shadows]`

| Key | Default | Range | Meaning |
|---|---|---|---|
| `enabled` | `true` | bool | Directional sun shadow map pass |
| `map_size` | `2048` | 512–4096 | Shadow depth texture resolution; clamped to 512..4096 only — no power-of-two snap (`EngineSettings.cs:852-853`) |
| `distance` | `110.0` | 24–320 | Shadow radius in world units, independent of render distance |
| `strength` | `0.65` | 0–1 | Shadow darkening |
| `terrain_taps` | `4` | 4 or 9 | Lower pixel cost vs. softer terrain shadows |

Legacy `[atmosphere] shadows_enabled`, `shadow_map_size`, `shadow_distance`,
`shadow_strength` and `terrain_shadow_taps` are accepted.

## `[rendering.lighting]`

| Key | Default | Range | Meaning |
|---|---|---|---|
| `lighting_shader` | `true` | bool | Directional sun + hemisphere ambient + fog shader |
| `max_point_lights` | `12` | 0–16 | Max simultaneous dynamic point lights |
| `point_light_distance` | `96.0` | 8–320 | Max camera distance to evaluate local point lights |

Legacy `[atmosphere] max_point_lights` / `point_light_distance` are accepted.

## `[rendering.lod]`

```toml
[rendering.lod]
enabled = false
hysteresis = 16.0

[[rendering.lod.levels]]
distance = 0.0
quantization = 0
tessellation_scale = 1.0

[[rendering.lod.levels]]
distance = 64.0
quantization = 2
tessellation_scale = 0.75
```

| Key | Default | Range | Meaning |
|---|---|---|---|
| `enabled` | `false` | bool | Distance-based render LOD; F8 toggles at runtime |
| `hysteresis` | `16.0` | 0–256 | World-unit margin around each band boundary |
| `levels[].distance` | — | ≥ 0 | World-unit threshold; band applies up to the next threshold |
| `levels[].quantization` | — | 0–16 | Octree snapshot level for the band |
| `levels[].tessellation_scale` | — | 0.1–2.0 | Multiplier on the base tessellation |

Band distances are measured to the chunk's spatial bounds and scaled by the profile's
`FullDetailDistanceScale`. Bands are sorted, the first is pinned to `0`, and distances are
made strictly increasing. With LOD disabled, a uniform quality is resolved from
`minimum_quantization_level` plus the preset and `base_tessellation_scale`; at the defaults
that is Q0/base.

Developer controls:

- **F8** toggles LOD.
- **F7** cycles normal → raw (Q0) → Q1 → Q2 → Q4 → tessellation 0.5× → combined.

See [Meshing & rendering](/engine/rendering) for the runtime pipeline.

## `[rendering.fog]` / `[atmosphere]`

| Key | Default | Range | Meaning |
|---|---|---|---|
| `fog.enabled` | `true` | bool | Render-distance fog |
| `fog.start_ratio` | `0.68` | 0.1–0.95 | Fog start as a fraction of render distance |
| `fog.end_ratio` | `0.98` | 0.2–1.5 | Fog peak as a fraction of render distance |
| `atmosphere.time_of_day` | `10.0` | 0–24 | Starting hour |
| `atmosphere.time_scale` | `0.0` | 0–4 | Hours advanced per real second; `0` = static |
| `atmosphere.fog_density` | `0.0042` | 0–0.08 | Exponential height-fog density |
| `atmosphere.fog_height_falloff` | `0.028` | 0–0.25 | Vertical attenuation above base height |
| `atmosphere.fog_base_height` | `18.0` | -256–512 | World Y where valley mist is densest |

## `[audio]`

| Key | Default | Range | Meaning |
|---|---|---|---|
| `enabled` | `true` | bool | Initialize audio device on startup |
| `master_volume` | `0.85` | 0–1 | Global master bus gain |
| `sfx_volume` | `0.90` | 0–1 | 2D & 3D sound effects bus |
| `music_volume` | `0.60` | 0–1 | Streaming music bus |
| `ambient_volume` | `0.70` | 0–1 | Environmental ambient loop bus |
| `ui_volume` | `0.80` | 0–1 | Interface feedback bus |

## `[simulation]`

Controls the generic cellular voxel update scheduler (`VoxelUpdateSystem`), driving fluids
and Lua-scripted block/cover/resource/effect updates.

| Key | Default | Range | Meaning |
|---|---|---|---|
| `enabled` | `true` | bool | Master toggle (inherits legacy `fluid_simulation` if omitted) |
| `radius` | `64.0` | 16–256 | Active simulation radius around each focus, world units |
| `max_updates_per_tick` | `64` | 1–512 | Max queued cell updates dispatched per tick |
| `budget_ms` | `2.0` | 0.25–16 | Frame-time budget for cellular steps |
| `offline_catchup_max_seconds` | `86400.0` | any negative → `-1`; else clamped to `0–31536000` (365 days) | Max shutdown seconds added on load (`ReadOfflineCatchupSeconds`, `EngineSettings.cs:1088-1098`). **Defaults-only:** parsed and used, but not present in the shipped `engine.toml` |

## `[controls]`

| Key | Default | Range | Meaning |
|---|---|---|---|
| `mouse_sensitivity` | `0.0024` | 0.0004–0.02 | Radians per pixel |
| `invert_y` | `false` | bool | Invert vertical look |
| `walk_speed` | `4.7` | 1–30 | Ground speed, units/sec |
| `jump_height` | `1.45` | 0.3–8 | Jump apex height |
| `gravity` | `24.0` | 4–60 | Downward acceleration, units/sec² |
| `step_height` | `1.05` | 0.1–1.5 | Auto-step height |
| `fly_speed` | `14.0` | 2–100 | Flight speed |
| `sprint_multiplier` | `1.2` | 1–10 | Sprint factor |
| `ground_accel` | `10.0` | 1–40 | Ground acceleration rate |
| `ground_friction` | `5.2` | 0–30 | Ground friction rate |
| `air_accel` | `12.0` | 0–40 | Air acceleration rate |
| `air_wish_ratio` | `0.35` | 0.05–1 | Air-strafe wish-speed ratio |
| `bhop_max_speed` | `1.60` | 1–4 | Hop-momentum ceiling as a multiple of run speed |
| `bhop_forward_gain` | `0.10` | 0–0.2 | Forward momentum added per ground hop, as a fraction of run speed |
| `edit_reach` | `64.0` | 8–256 | Editor raycast distance |
| `default_edit_grid_depth` | `4` | 2–7 | Starting editor detail |
| `player_script` | `"Core/Player.lua"` | scripts path | Default controller (also executed by the server) |
| `allow_client_flight` | `false` | bool | Server-authoritative permission for remote scripted flight |

## `[storage]`

| Key | Default | Meaning |
|---|---|---|
| `data_dir` | `"data"` | Writable data directory (portable; supports `{AppData}`, `{LocalAppData}`, `{UserHome}`) |
| `world_id` | `"default"` | Active world folder under `<data_dir>/worlds/<world_id>` |
| `initial_data_prefix` | `"InitialData"` | Assets VFS prefix materialized on first boot / New Game |
| `save_on_exit` | `true` | Save the active world on clean shutdown |
| `autosave_interval_seconds` | `120` | 0–86400 | Periodic autosave interval (`0` disables) |

## `[diagnostics]`

| Key | Default | Meaning |
|---|---|---|
| `capture_cursor_on_start` | `true` | Lock the cursor at launch |
| `show_dev_hud` | `false` | Show the developer HUD |

The chunk lifecycle overlay is off by default; **F4** toggles it.

## `[keybindings]`

A free-form map of **action name → chord**. Unknown actions are allowed and queryable from
Lua. Defaults include `ui_dismiss = "Escape"`, `lod_override = "F7"` and
`lod_toggle = "F8"` in addition to the standard movement/editor bindings. `ui_dismiss` is a
contextual intent: it closes the topmost UI layer and only falls back to pause/resume when
no UI consumes it. See [Keybindings](/reference/keybindings).

```toml
[keybindings]
ui_dismiss = "Escape"
toggle_console = "Grave"
move_forward = "W"
lod_toggle = "F8"
my_action = "Ctrl+Shift+M"
```

Invalid chords are logged and ignored. The shipped `engine.toml` binds these actions
(built-in defaults in `EngineSettings.DefaultKeyBindings` are the same set):
`cursor_unlock`, `cursor_toggle`, `ui_dismiss`, `toggle_console`, `interact`,
`wire_toggle`, `wire_select`, `wire_connect`, `toggle_inventory`, `toggle_crafting`,
`toggle_progression`, `toggle_build`, `build_rotate`, `build_place`, `build_remove`,
`move_forward`, `move_backward`, `move_left`, `move_right`, `jump`, `crouch`, `sprint`,
`toggle_fly`, `toggle_edit`, `toggle_hud`, `toggle_debug_renderer`, `lod_override`,
`lod_toggle`, `view_dist_down`, `view_dist_up`, `edit_undo`, `edit_redo`,
`edit_subdivide`, `edit_paint`, `edit_face_mode`, `edit_corner_mode`, and
`palette_1`, `palette_2`, `palette_3`, `palette_4`, `palette_5`, `palette_6`,
`palette_7`, `palette_8`, `palette_9`.

## `[brushes]`

Defines composite editor/construction brushes (`block[+resource][+cover][+effect]`). Three
entry forms are parsed (`EngineSettings.cs:894-933`):

| Form | Example | Effect |
|---|---|---|
| `palette` array | `palette = ["dirt+grass", "dirt", …]` | Sets the ordered palette. The first eight entries are selectable with <kbd>1</kbd>–<kbd>8</kbd> |
| Numbered entries | `1 = "dirt+grass"`, `2 = "dirt"` | Appended to the palette in numeric (sorted) order after any `palette` array (`slotNum > 0`) |
| Named aliases | `snowy_stone = "stone+snow"` | Alias usable in Lua, buildable grids and AssetStudio palettes. If there is no `palette` array, alias keys also seed the palette list in file order |

```toml
[brushes]
palette = ["dirt+grass", "dirt", "stone", "stone+copper", "sand", "wood", "water", "lava"]
snowy_stone = "stone+snow"
```

Numbered form:

```toml
[brushes]
1 = "dirt+grass"
2 = "dirt"
```

With no `[brushes]` section (or an empty one), the built-in defaults apply
(18-entry palette, `EngineSettings.DefaultBrushes`; no aliases).

## Environment variables

| Variable | Effect |
|---|---|
| `LUNARRAY_SCENE_PRESET` | `singleplayer` or `headless` |
| `LUNARRAY_PHASE2_GENERATE_SCAFFOLD` | `0` disables the biome generation scaffold |
| `LUNARRAY_PHASE1_VALIDATE` … `PHASE5_VALIDATE` | `1` runs that validation scenario |
| `LUNARRAY_LOD_ENABLED` | `0`/`1` overrides distance LOD |
| `LUNARRAY_LOD_DEBUG` | `raw`, `q1`, `q2`, `q4`, `tess`, `combined` |
| `LUNARRAY_LOD_QUANT_LEVEL` | Fixed render quantization level |
| `LUNARRAY_LOD_TESS` | Fixed tessellation scale |
| `LUNARRAY_DISABLE_TERRAIN_ATLAS` | `1` disables the runtime terrain atlas |
| `LUNARRAY_TERRAIN_TILE_SIZE` | Terrain face resolution in pixels. Accepts `32`, `64` (default) or `128` at startup |
| `LUNARRAY_STREAM_DIAG` | `1` enables periodic streaming diagnostics logging (`Program.cs:590`) |
| `LUNARRAY_MESH_DIAG` | `1` enables mesh-build diagnostics metrics (`MeshDiagnostics.cs:26`; also requires a `LUNARRAY_DIAGNOSTICS` build for the compile-time instrumentation) |
| `LUNARRAY_AUTOPLAY` | `1` loads the boot-configured world immediately, ignoring `DeferWorldLoad` (`Program.cs:578-582`) |
| `LUNARRAY_CAPTURE_FRAMES` | Directory path; captures diagnostic frames (loading + world) into it (`Program.cs:592,597-606`) |
| `DOCS_BASE` | Documentation build base path |

Test-only variables (not player-facing; recognised by test projects):

| Variable | Effect |
|---|---|
| `LUNARRAY_TEST_NATIVE_GPU` | `1` runs native-GPU upload tests; otherwise they are inconclusive/skipped |
| `LUNARRAY_TEST_SCREENSHOTS` | Directory for editor test screenshots |

## Legacy-only LOD keys

Four legacy `[graphics]` keys are still parsed into the `LodSettings` compat fields
(`EngineSettings.cs:759-763`) but are **not** the authoritative LOD policy — the
`[rendering.lod]` bands are:

| Legacy key | Default | Range | Note |
|---|---|---|---|
| `[graphics] terrain_lod_start` | `6` | 1–24 | Legacy start chunk |
| `[graphics] terrain_lod_step` | `5` | 1–12 | Legacy step chunks |
| `[graphics] terrain_lod_max_level` | `3` | 0–5 | Legacy max level |
| `[graphics] terrain_lod_hysteresis` | `1.0` | 0–3 | In **chunks**; `rendering.lod.hysteresis` is in world units |

## Precedence and migration

### Across files

```text
built-in defaults  <  engine.toml  <  <data_dir>/user.toml (Settings.*)  <  init.lua world/game overrides
```

`user.toml` always wins over `engine.toml`. Legacy user keys are normalized to canonical
paths before merging (`NormalizeLegacyOverlay`, `EngineSettings.cs:445-458`), so older
configs keep overriding newer base files. Within the overlay itself, a new key beats a
legacy key for the same setting. `Settings.Set` / `Settings.Save()` (or the in-game
**Settings** menu) write only explicit overrides, under canonical paths; the user file is
not rewritten or discarded on load, and unknown keys remain in it.

`init.lua` cannot override window, rendering/performance, diagnostics or keybindings; those
are `engine.toml`/`user.toml` only.

### Within a single file

```text
new section key  >  legacy section key  >  root key  >  built-in default
```

Examples:

- `[rendering] render_distance` beats `[graphics] render_distance` and
  `[world] render_distance` (`EngineSettings.cs:517,727-728`).
- `[rendering.terrain] base_tessellation_scale` beats `[rendering.terrain]
  tessellation_scale` (alias) and legacy `[graphics] terrain_tessellation_scale`.
- `[world] unload_hysteresis_chunks` beats `[performance] unload_hysteresis_chunks`.
- `[generation] biome_region_size` / `organic_biome_blending` /
  `terrain_quantization_level` / `geometry_cleanup` / `geometry_cleanup_strength` beat
  the corresponding `[world]` keys.
- `[simulation] enabled` inherits legacy `[performance] fluid_simulation` when omitted.

Legacy keys are still accepted indefinitely during migration:

| Legacy | Canonical |
|---|---|
| `[graphics] render_distance` | `[rendering] render_distance` |
| `[world] render_distance` | `[rendering] render_distance` |
| `[graphics] fov` | `[rendering] fov` |
| `[graphics] fog_enabled/start_ratio/end_ratio` | `[rendering.fog] enabled/start_ratio/end_ratio` |
| `[graphics] smooth_terrain_normals` | `[rendering.terrain] smooth_terrain_normals` |
| `[graphics] terrain_macro_variation` | `[rendering.terrain] terrain_macro_variation` |
| `[graphics] terrain_tessellation_scale` | `[rendering.terrain] base_tessellation_scale` |
| `[graphics] texture_filter/mipmaps/show_water` | `[rendering] texture_filter/mipmaps/show_water` |
| `[graphics] lighting_shader` | `[rendering.lighting] lighting_shader` |
| `[graphics] foliage_enabled/foliage_distance/foliage_density` | `[rendering.foliage] enabled/distance/density` |
| `[graphics] props_enabled/prop_distance` | `[rendering.props] enabled/distance` |
| `[graphics] terrain_lod_enabled` | `[rendering.lod] enabled` |
| `[graphics] player_residency_radius` | `[world] player_residency_radius` |
| `[performance] frustum_culling` | `[rendering] frustum_culling` |
| `[performance] unload_hysteresis_chunks` | `[world] unload_hysteresis_chunks` |
| `[performance] fluid_simulation` | `[simulation] enabled` |
| `[atmosphere] shadows_enabled` | `[rendering.shadows] enabled` |
| `[atmosphere] shadow_map_size/shadow_distance/shadow_strength` | `[rendering.shadows] map_size/distance/strength` |
| `[atmosphere] terrain_shadow_taps` | `[rendering.shadows] terrain_taps` |
| `[atmosphere] max_point_lights/point_light_distance` | `[rendering.lighting] max_point_lights/point_light_distance` |
| `[world] biome_region_size/organic_biome_blending/terrain_quantization_level/geometry_cleanup/geometry_cleanup_strength` | `[generation] …` |

All of the above except the `[world] geometry_cleanup*` pair are also in
`LegacyOverlayMap` (`EngineSettings.cs:514-549`), so they normalize in `user.toml`
overlays too; the `geometry_cleanup*` pair is honoured by the single-file parser
precedence above.
