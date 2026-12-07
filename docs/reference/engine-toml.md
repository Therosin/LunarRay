---
title: engine.toml
description: Complete reference for every engine setting — window, graphics, performance, controls, world and diagnostics.
---

# engine.toml

`engine.toml` supplies startup defaults. `Scripts/init.lua` can override the world/game
subset (see [Your first game](/guide/first-game)).

The engine looks for the file in:

1. the executable directory,
2. the current directory,
3. `./package/engine.toml`.

Missing keys use the defaults below.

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

## `[graphics]`

| Key | Default | Range | Meaning |
|---|---|---|---|
| `render_distance` | `10` | 2–24 | Chunk radius (10 ≈ 160 units) |
| `fov` | `65.0` | 40–110 | Vertical FOV, degrees |
| `fog_enabled` | `true` | bool | Distance fog |
| `fog_start_ratio` | `0.68` | 0.1–0.95 | Fog start as a fraction of render distance |
| `fog_end_ratio` | `0.98` | 0.2–1.5 | Fog peak as a fraction of render distance |
| `smooth_terrain_normals` | `true` | bool | Smooth shading vs. faceted |
| `texture_filter` | `"anisotropic_4x"` | `point`, `bilinear`, `trilinear`, `anisotropic_4x`, `anisotropic_8x`, `anisotropic_16x` | Texture sampling |
| `mipmaps` | `true` | bool | Generate mipmaps |
| `lighting_shader` | `true` | bool | Sun + hemisphere ambient + fog shader |
| `show_water` | `true` | bool | Draw the water surface |
| `foliage_enabled` | `true` | bool | Grass/flowers billboards |
| `foliage_distance` | `5` | 1–12 | Foliage chunk radius |
| `foliage_density` | `1.0` | 0.1–2.5 | Billboard density multiplier |
| `props_enabled` | `true` | bool | Deterministic biome prop scatter (trees, boulders, cairns) |
| `prop_distance` | `96.0` | 24–320 | Prop render radius in world units |

`render_distance` is also accepted under `[world]` for convenience; `[graphics]` wins.

::: tip Fog ratios
`fog_end_ratio` is forced above `fog_start_ratio + 0.05`. If you set them too close, the
engine nudges the end value.
:::

## `[atmosphere]`

| Key | Default | Range | Meaning |
|---|---|---|---|
| `time_of_day` | `10.0` | 0–24 | Starting hour (`6`=sunrise, `12`=noon, `18`=sunset, `0`=midnight) |
| `time_scale` | `0.0` | 0–4 | Hours advanced per real second (`0` = static time) |
| `fog_density` | `0.0042` | 0–0.08 | Exponential height-fog density |
| `fog_height_falloff` | `0.028` | 0–0.25 | Vertical attenuation above `fog_base_height` |
| `fog_base_height` | `18.0` | -256–512 | World Y where valley mist sits densest |
| `shadows_enabled` | `true` | bool | Directional sun shadow map pass |
| `shadow_map_size` | `2048` | 512–4096 | Shadow depth texture resolution (power of two) |
| `shadow_distance` | `110.0` | 24–320 | Independent shadow radius in world units (decoupled from `render_distance`) |
| `shadow_strength` | `0.65` | 0–1 | Shadow darkening strength |
| `max_point_lights` | `12` | 0–16 | Max simultaneous dynamic point lights evaluated in shaders |
| `point_light_distance` | `96.0` | 8–320 | Max camera distance to include dynamic point lights |

## `[audio]`

| Key | Default | Range | Meaning |
|---|---|---|---|
| `enabled` | `true` | bool | Initialize audio device on startup |
| `master_volume` | `0.85` | 0–1 | Global master audio bus gain |
| `sfx_volume` | `0.90` | 0–1 | 2D & 3D sound effects bus gain |
| `music_volume` | `0.60` | 0–1 | Streaming music bus gain |
| `ambient_volume` | `0.70` | 0–1 | Environmental ambient loop bus gain |
| `ui_volume` | `0.80` | 0–1 | Interface feedback bus gain |

## `[performance]`

| Key | Default | Range | Meaning |
|---|---|---|---|
| `frustum_culling` | `true` | bool | Skip chunks outside the view |
| `fluid_simulation` | `true` | bool | Cellular water/lava simulation |
| `chunk_loads_per_tick` | `12` | 1–32 | New chunks queued per frame |
| `chunk_unloads_per_tick` | `8` | 1–32 | Distant chunks queued for unload |
| `chunk_gpu_uploads_per_tick` | `8` | 1–32 | Non-empty meshes uploaded per frame |
| `chunk_gpu_unloads_per_tick` | `12` | 1–64 | GPU buffers freed per frame |
| `chunk_background_schedules_per_tick` | `16` | 1–64 | Generation/meshing jobs per frame |
| `unload_hysteresis_chunks` | `2` | 0–6 | Extra margin before unloading |
| `max_dirty_remeshes_per_frame` | `4` | 1–16 | Edited chunks remeshed per frame |

These are **budgets**, not targets. Raising them smooths pop-in at the cost of frame
time; lowering them reduces spikes but makes streaming lazier.

## `[controls]`

| Key | Default | Range | Meaning |
|---|---|---|---|
| `mouse_sensitivity` | `0.0024` | 0.0004–0.02 | Radians per pixel |
| `invert_y` | `false` | bool | Invert vertical look |
| `walk_speed` | `6.5` | 1–30 | Ground speed, units/sec |
| `jump_height` | `1.45` | 0.3–8 | Jump apex height |
| `gravity` | `24.0` | 4–60 | Downward acceleration, units/sec² |
| `step_height` | `1.05` | 0.1–1.5 | Auto-step height |
| `fly_speed` | `14.0` | 2–100 | Flight speed |
| `sprint_multiplier` | `3.0` | 1–10 | Sprint factor |
| `edit_reach` | `64.0` | 8–256 | Editor raycast distance |
| `default_edit_grid_depth` | `4` | 2–7 | Starting editor detail |
| `player_script` | `"Core/Player.lua"` | scripts path | Default controller |

The default controller reads most of these through the player handle, so changing them
here also changes its feel.

## `[world]`

| Key | Default | Range | Meaning |
|---|---|---|---|
| `seed` | `1337` | int | Generation seed |
| `world_height` | `256` | 128–512 | Height in blocks, snapped up to a 16-block multiple |
| `biome_region_size` | `256` | 64–1024 | Macro biome scale, world units |
| `organic_biome_blending` | `true` | bool | Domain-warped borders vs. square grid |

`engine.toml` seeds and heights are defaults; `init.lua` can override them per game.
Sea level defaults to `floor(height / 3)`.

## `[storage]`

Controls portable/profile world saves, autosave, and `Assets/InitialData/` materialization.

| Key | Default | Meaning |
|---|---|---|
| `data_dir` | `"data"` | Writable data directory (portable relative to binary; supports `{AppData}`, `{LocalAppData}`, `{UserHome}`) |
| `world_id` | `"default"` | Active world folder under `<data_dir>/worlds/<world_id>` (can be overridden via `world.id` in `init.lua`) |
| `initial_data_prefix` | `"InitialData"` | `Assets` VFS prefix materialized on first boot or `Save.NewGame()` |
| `save_on_exit` | `true` | Automatically save the active world on clean shutdown |
| `autosave_interval_seconds` | `120` | Periodic autosave interval in seconds (`0` disables) |

## `[simulation]`

Controls the generic cellular voxel update scheduler (`VoxelUpdateSystem`), driving fluids (`Water.lua`, `Lava.lua`) and any Lua-scripted `on_update` block/cover/resource/effect:

| Key | Default | Range | Meaning |
|---|---|---|---|
| `enabled` | `true` | bool | Master toggle for cellular voxel simulation (inherits `fluid_simulation` if omitted) |
| `radius` | `64.0` | 16–256 | Active simulation radius around each player focus in world units (streaming anchors also keep their full anchored chunk columns active independently) |
| `max_updates_per_tick` | `64` | 1–512 | Maximum queued cell updates dispatched per simulation tick |
| `budget_ms` | `2.0` | 0.25–16 | Frame time budget allocated to cellular simulation steps |
| `offline_catchup_max_seconds` | `86400.0` | `-1`, `0`, `0–31536000` | Max real-world shutdown seconds auto-added to `WorldTimeSeconds` on load (`0` pauses while stopped; `-1` uncapped; `LunarRay.Server --offline-catchup-max-sec` overrides) |

## `[diagnostics]`

| Key | Default | Meaning |
|---|---|---|
| `capture_cursor_on_start` | `true` | Lock the cursor at launch |
| `show_dev_hud` | `false` | Show the developer HUD |

## `[keybindings]`

A free-form map of **action name → chord**. Unknown action names are allowed; they become
queryable with `Input.IsDown("name")`.

```toml
[keybindings]
toggle_console = "Grave"
move_forward = "W"
jump = "Space"
my_action = "Ctrl+Shift+M"
```

Defaults are listed on [Keybindings](/reference/keybindings). Invalid chords are logged
and ignored.

## `[brushes]`

Defines composite editor and construction brushes (`block[+resource][+cover][+effect]`).
The `palette` array sets the ordered editor palette; the first eight entries are
selectable with <kbd>1</kbd>–<kbd>8</kbd>. Named keys define aliases usable in Lua
(`Brushes.*`), buildable grids, and AssetStudio palettes. Positive numeric keys are
appended in numeric order. When `palette` is omitted, the first named alias is
added before the numeric entries. For example, with numeric keys `1` and `2`
and a named alias `slot_1`, quick slot 1 selects `slot_1` and quick slot 2
selects the entry from numeric key `1`.

```toml
[brushes]
palette = ["dirt+grass", "dirt", "stone", "stone+copper", "sand", "wood", "water", "lava"]
snowy_stone = "stone+snow"
```

## Environment variables

| Variable | Effect |
|---|---|
| `LUNARRAY_SCENE_PRESET` | `singleplayer` or `headless` |
| `LUNARRAY_PHASE2_GENERATE_SCAFFOLD` | `0` disables the biome generation scaffold |
| `LUNARRAY_PHASE1_VALIDATE` … `PHASE5_VALIDATE` | `1` runs that validation scenario |
| `DOCS_BASE` | Documentation build base path |

## Precedence

```text
defaults  <  engine.toml  <  <data_dir>/user.toml (Settings.*)  <  init.lua world/game overrides
```

Use `Settings.Set` / `Settings.Save()` (or the in-game **Settings** menu) to persist player graphics, audio, simulation, and keybinding preferences in `user.toml` without modifying `engine.toml`.
```

`init.lua` cannot override window, graphics, performance, diagnostics or keybindings —
those are `engine.toml` only.
