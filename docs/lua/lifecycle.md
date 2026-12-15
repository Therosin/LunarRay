---
title: Boot & lifecycle
description: The exact order of startup, what init.lua can override, and how to hot-reload scripts.
---

# Boot & lifecycle

## Startup order (two-stage shared Lua boot)

LunarRay supports both single-stage direct world boot and two-stage **deferred world loading** (`defer_world_load = true`) so a main menu and settings screen can run before generating or loading any world:

```text
engine.toml + <data_dir>/user.toml (layered Settings.*)
  ↓
Lua state + pre-world bindings (FS, Assets, Audio, Screen, Settings, Game, Input, Tasks, Tokens, GameKeys, Conditions)
  ↓
VFS mount: scripts/, assets/
  ↓
Scripts/init.lua                                ← returns config table + defines Stage 1 hooks
  ↓
window created (title & graphics settings applied)
  ↓
[If defer_world_load = true]
  State = "menu" → OnInitPreloaded()            ← show GUI.MainMenu (world not loaded yet)
  ↓ (Game.LoadWorld(...) triggered from menu)
[World Load / New Game]
  OnGameStateChanged("loading") → OnLoadProgress("loading_world", 0.10, ...)
  world runtime (biomes, content, streamer, macro hydrology, entities, player, IO, sandboxes)
  ↓
  OnLoadProgress("scripts", 0.25, ...) → Scripts/main.lua (same shared global Lua env!)
  ↓
OnInitAllLoaded()                               ← World, Content, Entities, IO, and Player are live
  ↓
[Chunk-Burst Warmup]
  OnLoadProgress("streaming", 0.25..1.0, ...)    ← streams terrain around the player up to the warmup target (load radius) before stepping physics
  ↓
OnWorldReady(worldId)                           ← player chunk loaded and warmup reported ready
  ↓
OnGameStateChanged("playing") → main loop       (ui_dismiss closes topmost UI or falls back to pause/resume / OnPauseChanged; Game.ReturnToMenu fires OnReturnToMenu)
```

If `defer_world_load = false` (or omitted), the engine creates/loads the world immediately after window creation and runs `Scripts/main.lua`, then fires `OnInitAllLoaded()`. There is no boot-table `on_world_ready` hook — `init.lua`'s returned config table only carries `game` / `world` settings (plus the optional `on_init_preloaded` function described below).

## What `init.lua` & `main.lua` look like

```lua
-- Scripts/init.lua (Stage 1: runs BEFORE world creation, shared global Lua environment)
AppState = { booted = true }

function OnInitPreloaded()
  require("GUI.MainMenu").Show()
end

function OnGameStateChanged(state) -- "menu" | "loading" | "playing" | "paused"
  if state == "playing" or state == "menu" then
    require("GUI.LoadingScreen").Hide()
  end
end

function OnLoadProgress(stage, progress, detail) -- "initializing" | "connecting" | "joining" | "loading_world" | "scripts" | "streaming" | "ready"
  require("GUI.LoadingScreen").SetProgress(stage, progress, detail)
end

function OnWorldReady(worldId) -- fired once the player chunk is loaded and warmup is ready
end

function OnPauseChanged(paused)
end

function OnReturnToMenu()
  require("GUI.MainMenu").Show()
end

return {
  game = {
    title = "LunarRay - Octree World Engine",
    player_script = "Core/Player.lua",
    main_script = "main.lua",
    defer_world_load = true,
  },

  world = {
    chunk_depth = 4,
    organic_biomes = true,
    biomes = {},                   -- empty = auto-discover Assets/World/Biomes/*.yml
    spawn = { x = 24, z = 24 },
  },
}
```

```lua
-- Scripts/main.lua (Stage 2: runs AFTER world creation in the SAME Lua environment)
local Session = require("Core.Session")
local Devices = require("Core.Devices")
local BuildSystem = require("Core.BuildSystem")
local PauseMenu = require("GUI.PauseMenu")
local Console = require("GUI.Console")
local _inputUnsubs = {}

function OnInitAllLoaded()
  Script.LoadScriptFolder("Commands")

  Session.Init()
  require("Core.Stats").Init()
  require("Core.Inventory").Init()

  local actor = Session.GetLocalActorId()
  Devices.Init({ actorId = actor })
  BuildSystem.Init({ actorId = actor })

  Console.Init({ visible = false })
  PauseMenu.Init()

  -- Input.RegisterPressAction returns an unsubscribe function; keep it for teardown.
  -- (Use an action bound in engine.toml [controls], e.g. "toggle_crafting" as in the bundled main.lua.)
  if Input and Input.RegisterPressAction then
    _inputUnsubs[#_inputUnsubs + 1] = Input.RegisterPressAction("toggle_crafting", function()
      print("crafting toggle pressed")
      return true
    end, 50)
  end
end

function OnPauseChanged(paused)
  PauseMenu.SetVisible(paused == true)
end

function OnWorldUnloading()
  for i = 1, #_inputUnsubs do
    if type(_inputUnsubs[i]) == "function" then pcall(_inputUnsubs[i]) end
  end
  _inputUnsubs = {}

  local cleanups = {
    PauseMenu.Destroy,
    BuildSystem.Shutdown,
    Devices.Shutdown,
    Console.Destroy,
  }
  for i = 1, #cleanups do
    if type(cleanups[i]) == "function" then pcall(cleanups[i]) end
  end
end
```

On a **dedicated server** there is no `main.lua` stage: `Scripts/Server/main.lua` runs in the
server VM instead and subscribes with `Server.On` (`world.ready`, `player.joined`,
`shutdown`), initialising the same `Core.*` modules — see
[the dedicated-server bootstrap](/lua/networking#dedicated-server-bootstrap-scriptsmainlua).

Anything omitted from `init.lua` inherits `engine.toml` and `<data_dir>/user.toml`.

## `Game` lifecycle & `Settings` APIs

```lua
-- Game state & world switching
Game.GetState() -> "menu" | "loading" | "playing" | "paused"
Game.GetLoadProgress() -> { stage, progress, detail, loadedChunks, targetChunks, playerChunkLoaded, isReady }
Game.IsWorldLoaded() -> bool
Game.IsRemoteClient() -> bool    -- active world belongs to a remote server; hide local save controls
Game.ListWorlds() -> string[]
Game.LoadWorld(opts?)             -- { world_id?, new_world?, seed? }
Game.ConnectServer(opts?)         -- { host?, port?, player_name?, key? }
Game.SaveWorld() -> bool          -- returns false on remote clients
Game.SetPaused(bool) / IsPaused() / TogglePause()
Game.IsEditMode() -> bool         -- alias World.IsEditMode()
Game.ReturnToMenu()
Game.Quit()

-- Layered engine.toml + user.toml configuration & live rebinding
Settings.Get(section, key) -> any
Settings.Set(section, key, value) -> bool   -- applies immediately to live subsystems
Settings.Save() -> bool                     -- persists partial overrides to user.toml
Settings.Reset() -> bool                    -- reverts to engine.toml defaults
Settings.GetUserConfigPath() -> string
Settings.GetKeyBindings() -> { [action] = chord, ... }
Settings.PollPressedChord() -> string?      -- captures next key/mouse chord for UI rebind
```

## The main loop

Every frame, in order:

1. Cursor leases (Alt hold, Tab latch) resolve first so the UI input pass sees this
   frame's cursor gate. A chord shared with `ui_dismiss` does not also toggle a cursor gate.
2. LunarUI input pass: pointer/key/text routing and `ui_dismiss` resolution happen in the
   same `Context:Update`. Dismiss captures (such as Settings key-rebind listening) get
   first refusal; a text field keeps edit keys while typing, Escape still dismisses. A
   consumed/reserved chord is claimed and not dispatched as a gameplay action.
3. If UI did not consume dismissal, pause/resume falls back; cursor lock/camera capture is
   recomputed after UI callbacks. Gameplay keys may be suppressed by UI.
4. Player input snapshot built; fixed-step movement prediction runs
   `on_update(player, input, dt)` (zero or more steps per render frame).
5. `LuaMainThread.RunQueued()` — timer/background callbacks, including the optional
   `Core.WorldEditor` frame task (raycast, selection, edits, preview).
6. Scene tree update; condition observers sample.
7. Frustum visibility and render preparation.
8. 3D render, including the shared preview channel (editor selection or build ghost).
9. HUD and `Screen.OnDraw` callbacks.
10. LunarUI roots render; input was already processed in step 2.

Consequences:

- A timer callback never interrupts your `on_update`; it runs at step 5.
- Draw callbacks see the same frame's interpolated player presentation.
- Conditions sample once per configured interval, not every frame by default.

## Lifecycle globals

Define these as **globals** in `init.lua` / `main.lua` (plain `function Name(...)`) — the
engine looks them up by name on the shared Lua globals table:

| Global | Defined in | When |
|---|---|---|
| `OnInitPreloaded()` | `init.lua` global, **or** returned `on_init_preloaded` key in `init.lua`'s config table | Once VFS, window, audio, `Screen`, `Settings` and `Game` are ready — no world loaded yet |
| `OnInitAllLoaded()` | `main.lua` | After `main.lua` executes in the shared environment: world runtime, content, biomes, entities, IO and `Player` are live |
| `OnWorldReady(worldId)` | either file | After chunk warmup reports the player chunk ready; just before `OnGameStateChanged("playing")` |
| `OnGameStateChanged(state)` | either file | `"menu"` \| `"loading"` \| `"playing"` \| `"paused"` |
| `OnLoadProgress(stage, progress, detail)` | either file | During load (e.g. `"loading_world"`, `"scripts"`, `"streaming"`, `"ready"`); `progress` is 0..1 |
| `OnReturnToMenu()` | either file | `Game.ReturnToMenu()` fires it (after `OnGameStateChanged("menu")`) |
| `OnPauseChanged(paused)` | either file | Pause toggled |
| `OnWorldUnloading()` | `main.lua` | World unloading (return to menu) — tear down here, see below |

By `OnWorldReady(worldId)` the world runtime exists (`World.*` is bound), content is
loaded (blocks, covers, resources, effects, prefabs), biomes are registered
(`World.Biomes.GetAt` works), and the player exists (`Player` is bound):

```lua
function OnWorldReady(worldId)
  local biome = World.Biomes.GetAt(Player.x, Player.z)
  print("Ready in world " .. tostring(worldId) .. ", biome " .. biome)
end
```

::: warning Streaming is asynchronous
Warmup only covers the spawn target. Chunks further out may still be generating;
terrain height queries are valid, but meshes may pop in for a second. Use
`Tasks.set_timeout` if a system needs a warm world.
:::

### Cleanup at `OnWorldUnloading` is required

`OnWorldUnloading()` is your one teardown hook when the world unloads. Anything you
subscribed in `OnInitAllLoaded()` — input press actions, UI windows/models, timers,
`Conditions` observers, module state — must be released there, or it leaks into the next
world load (the bundled `main.lua` unsubscribes its stored input actions and calls each
module's `Shutdown()`/`Destroy()` inside `pcall`, so one failure cannot abort teardown).
Keep unsubscribe functions returned by `Input.RegisterPressAction(...)` in a list and call
them, mirroring the `main.lua` sample above.

### Verify it worked

Hooks fail silently from the player's seat — errors are caught and logged. To confirm a
hook ran:

1. `print(...)` inside the hook and watch the console / log, or check for the engine's
   `Executed main script 'Scripts/main.lua'` line.
2. From the console, check `Game.GetState()` and `Game.IsWorldLoaded()`.
3. If a hook never fires, check the name and casing (`OnWorldReady`, not `on_world_ready`)
   and that it is a true global, not a local or a table field.

## Loading scripts

| Call | Behaviour |
|---|---|
| `require("MyGame.rules")` | Runs a module once and caches its return value |
| `Script.LoadScript("Commands/Home.lua")` | Runs a file once (cached), returns its result |
| `Script.ReloadScript("Commands/Home.lua")` | Re-runs a file and invalidates matching module caches |
| `Script.LoadScriptFolder("Commands", true)` | Re-runs every `.lua` under a folder |

`Script.LoadScriptFolder` returns:

```lua
{
  count = 3,
  loaded = { "Commands/Home.lua", ... },
  errors = { { path = "Commands/Bad.lua", error = "..." }, ... },
}
```

Loading a folder **re-executes** files rather than only loading new ones, which is what
makes `reload` work for self-registering commands.

## Path resolution

For `require` and `Script.*`, paths are relative to the **scripts** VFS root (`Scripts/`):

| You write | Resolves to |
|---|---|
| `require("lib.LunarUI")` | `lib/LunarUI.lua` |
| `require("GUI.Console")` | `GUI/Console/init.lua` |
| `Script.LoadScript("Core/Player.lua")` | `Core/Player.lua` |
| `Script.LoadScriptFolder("Commands")` | every `.lua` under `Commands/` |

A leading `scripts/` is stripped, so both `"Core/Player.lua"` and
`"scripts/Core/Player.lua"` work.

## Hot reloading

From the console:

```text
reload                         -- Scripts/Commands (default)
reload Commands/Tp.lua         -- one file
reload MyGame                  -- folder
```

From Lua:

```lua
Script.ReloadScript("MyGame/rules.lua")
local r = Script.LoadScriptFolder("MyGame", true)
print(r.count, #r.errors)
```

What hot-reloads:

- Files you explicitly reload and their `require` caches.
- Command registrations (they replace cleanly).

What does **not** hot-reload:

- `init.lua` (restart the game).
- Block/cover/resource/effect scripts (compiled at startup).
- Asset YAML (blocks, biomes, templates).
- The player controller after binding (restart or re-bind in C#).

## Error handling

A failure in `init.lua` is logged and the engine falls back to `engine.toml` defaults,
then continues starting. Errors in `OnWorldReady`, timers, draw hooks and content event
handlers are caught and logged; they do not take down the process.

That makes the console the first place to look when something silently does nothing.

## Shutdown

At exit the engine stops timers, releases cursor/input claims, clears tokens, game keys,
the scene tree and the Lua VM. If your script opens a window, it should listen for the
window closing and release its own token — see
[Cursor and focus](/guide/interface#cursor-and-focus).
