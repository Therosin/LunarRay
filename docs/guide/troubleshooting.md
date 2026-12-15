---
title: Troubleshooting
description: Common startup, scripting, content and performance problems — and what to check first.
---

# Troubleshooting

## The window opens but the world is empty

1. **Are you still on the Main Menu?** The shipped `Scripts/init.lua` sets
   `defer_world_load = true`, so first launch shows the Main Menu (Play / Continue,
   New World, Settings, Quit, multiplayer) and **no terrain streams until you pick a
   world**. Enter a world name/seed and press Play / Continue World (or New World) —
   an un-entered menu is the normal boot state, not an empty world.
2. Watch the log for asset errors. A missing or malformed biome YAML can leave the
   world ungenerated.
3. Confirm `Assets/World/Biomes/` contains at least one valid biome with
   `surfaceLayers`.
4. Press <kbd>[</kbd> / <kbd>]</kbd> to change render distance and force streaming.
5. Give chunk generation a few seconds; `chunk_loads_per_tick` and
   `chunk_background_schedules_per_tick` throttle it deliberately.
6. If you built from source, check the working copy's `package/Assets` — the engine
   searches upward for `package/Assets`, then `Assets`.

## `module 'x' not found`

`require()` searches the **scripts VFS** and the module paths. Check:

- The file is inside `Scripts/`.
- The name uses dots: `require("MyGame.rules")` → `Scripts/MyGame/rules.lua`.
- Case: folder and file names must match what you wrote.
- You are not requiring a `.lua` suffix (`require("MyGame.rules.lua")` is wrong).

## My Lua changes do nothing

- `init.lua` supplies boot settings and runs once at startup. Restart after changing
  it. `Scripts/main.lua` likewise runs when a world loads (its `OnInitAllLoaded()`),
  so restart — or return to the Main Menu and re-enter the world — after editing it.
  For other modules, `reload MyGame/rules.lua` re-runs the file, but code holding
  an older module value may need to require it again or restart.
- Block/cover/resource scripts are compiled at startup; restart after editing them.
- `require` caches modules. `Script.ReloadScript(path)` clears the matching cache entry.
- Check the console/log for error lines — `[ERROR]` in the log file/terminal output,
  rendered as `[ERR]` in the in-game console. MoonSharp errors are reported with the file.

## The console does not open

The console is optional and must be initialised. In the shipped game that happens in
`Scripts/main.lua`, inside `OnInitAllLoaded()` — the same hook that loads Commands and
the Core systems:

```lua
-- Scripts/main.lua
function OnInitAllLoaded()
  Script.LoadScriptFolder("Commands")
  require("GUI.Console").Init({ visible = false })
end
```

If you replaced `main.lua` (or removed that `Console.Init` line from
`OnInitAllLoaded`), the <kbd>&#96;</kbd> key does nothing. Restoring the shipped
`Scripts/main.lua` brings the console back. (There is no `on_world_ready` boot-table
field — `init.lua` only returns settings and defines the menu/loading globals; see
[Your first game](/guide/first-game).)

## The console opens but typing moves the player

The console should hold a cursor lease while open. Use the bundled
`Scripts/GUI/Console/init.lua` rather than a modified copy that dropped the
`Tokens.Create("console")` + `Screen.Cursor.BindToken(...)` lines.

For your own windows, follow [Cursor and focus](/guide/interface#cursor-and-focus).

## A YAML file is ignored

- It must be in the correct folder: `Blocks`, `Covers`, `Resources`, `Effects`,
  `Prefabs`, `Characters/Prefabs` (character/NPC prefabs), `World/Biomes`,
  `World/Templates`, `World/Stamps`, `AI/Situations`, `AI/Dialogue`.
- The extension must be `.yml` or `.yaml`.
- The `id` field must be present and unique.
- Templates must have `options.size` × `options.size` symbols in `template_grid`.
- Stamps must point at a PNG that exists relative to `Assets/`.

YAML parse errors are logged at startup, usually naming the file.

## A block is invisible or white

- `textures` paths are relative to `Assets/`. Check the file exists (e.g.
  `Textures/Blocks/default_stone.png`, or an atlas tile like
  `Textures/Atlas/LunarRay/earth.png#0,1@2x2` as in `Assets/Blocks/stone.yml`).
- Current block rendering is driven by the block's `textures` plus resource/cover/
  effect overlays, composed by the terrain material cache / layered texture compositor.
  `baseMaterial` names the material key used for tint fallback and legacy material
  manifests — it does not drive the current texture pipeline, and there is no shipped
  `Assets/Materials/` folder to point it at (only an optional legacy fallback manifest
  at `Materials/<id>/material.yml` is consulted if present).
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
5. Reduce very fine edits (`default_edit_grid_depth` 6–7) over large areas.
6. Turn off simulation with `[simulation] enabled = false` if you are not using
   fluids/cellular updates (legacy `[performance] fluid_simulation` still maps here).
7. Disable `lighting_shader` or `smooth_terrain_normals` to compare.

## Lua runs but nothing happens on the first frame

`OnWorldReady(worldId)` (and `main.lua`'s `OnInitAllLoaded()`) run after content and
the player exist, but chunk streaming is still warming up. If you need loaded chunk
counts or geometry right after boot, defer work with `Tasks.set_timeout(fn, 1500)`.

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
