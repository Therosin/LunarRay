---
title: Saves, persistence & InitialData
description: Portable world saves, modified-chunk binary storage, autosave, and shipping authored worlds via Assets/InitialData.
---

# Saves, persistence & InitialData

LunarRay uses **one unified representation** for editing, saving, and distributing a game.
You can sculpt terrain, build structures, wire devices, write Programmable Block code, and
set up `GameKeys` inside the running engine — save it — and ship that exact save inside
`Assets/InitialData/` as your game's immutable starting world.

## Portable by default

All writable runtime data lives under `[storage].data_dir` (default `"data"` next to the
executable):

```toml
# engine.toml
[storage]
data_dir = "data"                   # portable; also supports {AppData}, {LocalAppData}, {UserHome}
world_id = "default"                # active world folder under <data_dir>/worlds/<world_id>
initial_data_prefix = "InitialData" # Assets VFS folder materialized on first boot / NewGame
save_on_exit = true                 # save automatically on clean shutdown
autosave_interval_seconds = 120     # periodic autosave interval (0 = disabled)
```

For non-portable / installed builds, set `data_dir = "{AppData}/MyLunarGame"` (or
`{LocalAppData}` / `{UserHome}`) without changing any Lua scripts.

## On-disk layout

```text
data/
├── user.toml                       # Layered user overrides on top of engine.toml (via Settings.Save())
├── game_keys.json                  # Persistent GameKeys (Normal / Burned / Consumed)
└── worlds/
    └── default/
        ├── world.json              # Seed, world height, sea level, chunk depth, player transform
        ├── chunks/                 # ONLY edited chunks (.lrch gzipped octree + string palette)
        │   └── c_0_4_0.lrch
        ├── grids/                  # Voxel-backed entities & buildable grids (.lrch)
        │   └── ent_000004.lrch
        ├── entities.json           # Entities, tags, access, VisualModel, SurfaceOverrides (null when unmodified), ctx.state, attachments
        ├── prop_deltas.json        # Only harvested/removed procedural prop IDs (absent when untouched)
        ├── io.json                 # Dynamic ports, wires, latched outputs, channel subscriptions
        └── sandboxes.json          # Programmable block VMs, budgets, Lua source & memory
```

- **Zero overhead for untouched terrain:** Only chunks modified by edits or fluid flow are
  written to `chunks/`. When a modified chunk streams out of range, it is flushed to disk
  automatically before leaving memory.
- **Asset-safe palettes:** Every `.lrch` file stores its own string material palette
  (`"stone"`, `"copper"`, `"grass"`), so adding new YAML blocks later never shifts saved IDs.
- **Atomic writes:** Every file writes to `.tmp` first and replaces atomically.

## Distributing an authored world (`Assets/InitialData/`)

Because `Assets/` is mounted through the read-only VFS (supporting both loose folders and
`Assets.zip`), shipping a pre-built world takes two steps:

1. Build, sculpt, populate, and wire your world in-game, then run `save` (or exit cleanly).
2. Copy the files you want to ship from `data/` into `package/Assets/InitialData/` (mirroring
   the `data/` layout — e.g. `Assets/InitialData/worlds/default/...`,
   `Assets/InitialData/game_keys.json`, plus any custom Lua `FS.*` data folders).

### Materialization rules

- **First boot (empty world):** If `data/worlds/<worldId>/world.json` does not exist yet,
  LunarRay materializes `Assets/InitialData/` into `data/` automatically.
- **Subsequent launches:** Once `world.json` exists in `data/`, ordinary launches **never**
  overwrite player progress from `InitialData`.
- **New Game (`Save.NewGame` / `newgame`):** Deletes the target world directory and the
  shared `data/game_keys.json`, then re-materializes initial data for the target world.
  Other world directories are not deleted and their existing files are not overwritten,
  but GameKeys are shared across worlds and are reset. InitialData can also overwrite
  matching files outside `worlds/`, including custom `FS` data. Back up the data
  directory before resetting if you need to keep it.

## Custom entity persistence (`on_save` / `on_load`)

Simple `ctx.state` entries (booleans, numbers, strings, and plain tables) are saved and
restored automatically. For custom Lua runtime state, prefab scripts can optionally define
`on_save` and `on_load`:

```lua
function on_save(ctx)
  return { mode = ctx.state.mode, counter = ctx.state.counter }
end

function on_load(ctx, data)
  if data then
    ctx.state.mode = data.mode
    ctx.state.counter = data.counter
  end
end
```

## Lua API (`Save.*`) & console commands

| Lua call | Console command | Purpose |
|---|---|---|
| `Save.SaveWorld()` | `save` | Flush edited chunks and save the active world |
| `Save.LoadWorld(worldId?)` | `load [worldId\|list]` | Reload active world or switch worlds |
| `Save.NewGame(worldId?)` | `newgame [worldId]` | Reset world and materialize `Assets/InitialData/` |
| `Save.ListWorlds()` | `load list` | List saved world IDs under `data/worlds/` |
| `Save.GetDataDir()` | — | Resolved writable `data/` path |
| `Save.GetWorldId()` | — | Active world ID |
| `Save.HasInitialData()` | — | Whether `Assets/InitialData/` contains packaged files |
| `Save.OnWorldLoaded(fn(worldId, isNewGame))` | — | Subscribe to world load / `NewGame` events (returns `unsubscribe`) |

Next: [engine.toml reference](/reference/engine-toml#storage) · [Console & commands](/guide/console).
