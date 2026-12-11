---
title: Troubleshooting
description: Common startup, scripting, content and performance problems — and what to check first.
---

# Troubleshooting

## The window opens but the world is empty

1. Watch the log for asset errors. A missing or malformed biome YAML can leave the
   world ungenerated.
2. Confirm `Assets/World/Biomes/` contains at least one valid biome with
   `surfaceLayers`.
3. Press <kbd>[</kbd> / <kbd>]</kbd> to change render distance and force streaming.
4. Give chunk generation a few seconds; `chunk_loads_per_tick` and
   `chunk_background_schedules_per_tick` throttle it deliberately.
5. If you built from source, check the working copy's `package/Assets` — the engine
   searches upward for `package/Assets`, then `Assets`.

## `module 'x' not found`

`require()` searches the **scripts VFS** and the module paths. Check:

- The file is inside `Scripts/`.
- The name uses dots: `require("MyGame.rules")` → `Scripts/MyGame/rules.lua`.
- Case: folder and file names must match what you wrote.
- You are not requiring a `.lua` suffix (`require("MyGame.rules.lua")` is wrong).

## My Lua changes do nothing

- `init.lua` supplies boot settings and runs once at startup. Restart after changing
  it. For other modules, `reload MyGame/rules.lua` re-runs the file, but code holding
  an older module value may need to require it again or restart.
- Block/cover/resource scripts are compiled at startup; restart after editing them.
- `require` caches modules. `Script.ReloadScript(path)` clears the matching cache entry.
- Check the console/log for `[ERR]` lines. MoonSharp errors are reported with the file.

## The console does not open

The console is optional and must be initialised:

```lua
on_world_ready = function()
  require("GUI.Console").Init({ visible = false })
end,
```

If you replaced `init.lua` and removed that line, the <kbd>&#96;</kbd> key does nothing.

## The console opens but typing moves the player

The console should hold a cursor lease while open. Use the bundled
`Scripts/GUI/Console/init.lua` rather than a modified copy that dropped the
`Tokens.Create("console")` + `Screen.Cursor.BindToken(...)` lines.

For your own windows, follow [Cursor and focus](/guide/interface#cursor-and-focus).

## A YAML file is ignored

- It must be in the correct folder: `Blocks`, `Covers`, `Resources`, `Effects`,
  `Prefabs`, `World/Biomes`, `World/Templates`, `World/Stamps`.
- The extension must be `.yml` or `.yaml`.
- The `id` field must be present and unique.
- Templates must have `options.size` × `options.size` symbols in `template_grid`.
- Stamps must point at a PNG that exists relative to `Assets/`.

YAML parse errors are logged at startup, usually naming the file.

## A block is invisible or white

- `textures` paths are relative to `Assets/`. Check the file exists.
- `baseMaterial` should name a folder under `Assets/Materials/` (reuse `stone` while
  testing).
- Textures are composited into an atlas; a missing image logs a warning and the block
  falls back to a flat colour.

## Edits disappear or do not show

Edits are applied immediately but remeshing is budgeted:
`max_dirty_remeshes_per_frame` (default 4). A large change can take several frames.

- Look away and back to force a chunk remesh.
- If the selection is empty, you may be aiming at air; check the editor panel's target
  or status line.
- Redo/undo history only covers the current session.

## Performance is poor

Try, in order:

1. Lower render distance with <kbd>[</kbd> or `dist 8`.
2. Disable foliage: `[rendering.foliage] enabled = false`.
3. Lower `[rendering.foliage] distance` / `density`.
4. Increase `chunk_loads_per_tick` only if you have CPU headroom; chunk generation is
   the usual cost.
5. Reduce very fine edits (`edit_grid_depth` 6–7) over large areas.
6. Turn off `fluid_simulation` if you are not using fluids.
7. Disable `lighting_shader` or `smooth_terrain_normals` to compare.

## Lua runs but nothing happens on the first frame

`on_world_ready` runs after content and the player exist, but chunk streaming is still
warming up. If you need loaded chunk counts or geometry right after boot, defer with
`Tasks.set_timeout(fn, 1500)`.

## A GameKey cannot be set

Once a key is **Burned** it is permanently immutable. Once **Consumed**, its value is
scrubbed and unreadable. Both states keep the key's identity. Check with
`key:IsNormal()` before writing:

```lua
local key = GameKeys.Get("faction")
if key and key:IsNormal() then
  key:SetValue({ name = "selene" })
end
```

## A token claim leaks

Keep the release closure returned by `Acquire()` and call it when the owning UI closes.
`Tokens.ClearAll()` exists, but it releases every claim globally — use it only on
shutdown.

## Validation fails in CI

Run the phase checks individually to see which layer broke:

```sh
dotnet run --project LunarRay.csproj -- --phase1-validate
dotnet run --project LunarRay.csproj -- --phase2-validate
dotnet run --project LunarRay.csproj -- --phase3-validate
dotnet run --project LunarRay.csproj -- --phase4-validate
dotnet run --project LunarRay.csproj -- --phase5-validate
```

See [Validation](/engine/validation) for what each phase covers.

## Getting more information

Set logging in `engine.toml`:

```toml
[engine]
debug = true
log_level = "debug"
```

Then watch the terminal (or the console, which subscribes to `Log.OnMessage`). For Lua
errors inside event handlers, the log includes the event, owner and function name.
