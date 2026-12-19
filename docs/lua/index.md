---
title: Lua overview
description: How scripts are hosted, what they can see, and the conventions the API follows.
---

# Lua overview

LunarRay hosts one Lua 5.2 VM on the main thread (MoonSharp). Your game gets a set of
namespaces (`World`, `Player`, `Screen`, …) plus normal Lua with a soft sandbox.

::: tip Two things to internalise
1. **Lua runs on the main thread.** Heavy work belongs in C# or background tasks; callbacks
   are marshalled back to the main thread.
2. **Each script has its own environment.** Block scripts and modules do not leak locals
   into each other, but engine globals are visible everywhere.
:::

## Execution model

| Rule | Detail |
|---|---|
| One VM | All namespaces share a MoonSharp `Script` instance |
| Isolated environments | Each node/content script and namespace gets an `_ENV` table |
| Globals visible | `World`, `Player`, `Input`, `Screen`, `Tasks`, … resolve through the globals table |
| Main thread | Movement, world edits, UI and input must happen on the main thread |
| Timers | `Tasks.*` fire on worker timing, then post to the main thread |
| Sandbox | `Preset_SoftSandbox` + `load`; no `io`, no raw `os` file access |

Use `FS.*` for files and `Assets.*` for packaged data rather than Lua's own file APIs.

## Side-specific functions

Wrap a function with `ServerOnly(fn)` or `ClientOnly(fn)` to control where it executes:

```lua
local calculateReward = ServerOnly(function(points)
    return points * 10
end)

local showMessage = ClientOnly(function(message)
    print(message)
end)

local reward = calculateReward(5)
showMessage("Welcome!")
```

| Runtime | `ServerOnly(fn)` | `ClientOnly(fn)` |
|---|---|---|
| Standalone singleplayer | Runs | Runs |
| Dedicated server | Runs | Skips |
| Remote client | Skips | Runs |

The side is checked each time the wrapper is called, including for functions created before
connecting. Disconnecting restores the local execution context. Allowed calls preserve
arguments, multiple return values, nils, method `self`, errors and coroutine yields.
Skipped calls return no values (assignment receives nil) and are silent unless debug logging
is enabled, when the wrapper logs the skipped side. Both constructors require a function.

For authority checks that are not wrapper-gated, `Core.Session` (loaded by both entry
points) provides `Session.IsAuthoritative()` (`true` in standalone/host and on a dedicated
server, `false` on a remote client), `Session.IsStandalone()`, `Session.IsServer()`,
`Session.IsClient()` and `Session.IsDedicated()` — see
[Core gameplay modules](/lua/gameplay-systems). The `Server.*` namespace itself exists only
in the dedicated-server VM; singleplayer code should use `ServerOnly(...)` plus `Net.*`.

These wrappers gate a local function call. To send work to another process, use
[network RPCs or channels](/lua/networking).

## What is available

| Namespace | Purpose | Reference |
|---|---|---|
| globals | `print`, `require`, `LogWarning/Error/Debug` | [Files & assets](/lua/files) |
| `Script` | load and hot-reload scripts | [Lifecycle](/lua/lifecycle) |
| `Log` | subscribe to engine log messages | [Files & assets](/lua/files) |
| `FS`, `Assets` | disk and packaged-asset access | [Files & assets](/lua/files) |
| `World` | terrain, biomes, streaming stats, tints, unified raycast | [World](/lua/world) |
| `Entities`, `Brushes`, `Access` | scripted entities, voxel grids, unlimited brushes, permissions | [Entities, Brushes & Access](/lua/entities) |
| `IO`, `IO.WireOverlay` | typed ports, 2-phase logic ticks, 3D wires, channel pub/sub | [IO Network & Messaging](/lua/io) |
| `Net` | dedicated/client queries, `Net.Expose` RPCs, properties, `Net.Channel` | [Networking & RPCs](/lua/networking) |
| `Server` | dedicated-host events, player controls, admission, custom commands and game policies | [Server Lua](/lua/networking#server-event-subscriptions) |
| `Sandbox` | isolated budgeted Lua VMs for programmable blocks | [Sandbox](/lua/sandbox) |
| `Player` | the local player handle | [Player](/lua/player) |
| `Input`, `KeyBindingManager` | actions, chords, gates | [Input](/lua/input) |
| `Screen` | draw, project, clipboard, cursor, LunarUI roots | [Screen & LunarUI](/lua/screen) |
| `Tasks` | timers and per-frame callbacks | [Timers](/lua/tasks) |
| `GameKeys`, `Tokens`, `Conditions` | persistent state, leases, edge detection | [State](/lua/state) |
| `lib.LunarUI`, `lib.EventManager`, `lib.ParseArgs`, `lib.Predicates` | bundled Lua libraries | [Screen](/lua/screen), [IO](/lua/io), [Commands](/lua/commands) |
| `Core.WorldEditor` | optional terrain editor module | [World editor module](/lua/world-editor) |
| `Settings` | layered `engine.toml`/`user.toml` config and live rebinding | [Boot & lifecycle](/lua/lifecycle#game-lifecycle-settings-apis) |
| `Save` | world save/load and data-directory queries | [PlayerData & 3D preview](/lua/playerdata) |
| `Atmosphere`, `Lighting` | time of day, sky/fog/shadows, dynamic point lights | [Atmosphere & lighting](/lua/atmosphere) |
| `Audio` | music/ambient/SFX playback, buses, muting | [Audio](/lua/audio) |
| `PlayerData` | schema-free persisted per-actor storage | [PlayerData](/lua/playerdata) |
| `Materials` | runtime-installed composite-material userdata | [Materials](/lua/materials) |
| `Animation` | timeline builders, playback and skeletal animation | [Animation](/lua/animation) |

Bundled gameplay modules live under `Core/*` and are initialised by both entry points
(`Scripts/main.lua` for singleplayer/host, `Scripts/Server/main.lua` for a dedicated server).
The current set is `Core.Session`, `Core.Stats`, `Core.StatusEffects`, `Core.Vitals`,
`Core.Containers`, `Core.Inventory`, `Core.Stamina`, `Core.Interaction`, `Core.Harvesting`,
`Core.Crafting`, `Core.Engineering`, `Core.Fieldwork`, `Core.BuildSystem`, `Core.WorldEditor`
and `Core.Devices` (plus their GUI companions) — full actor-scoped reference:
[Core gameplay modules](/lua/gameplay-systems).

## Conventions

- Namespaces use **dots**: `World.GetTerrainHeight`.
- Handle methods use **colons**: `player:move_and_slide(dt)`, `key:Consume()`,
  `token:Acquire()`.
- Booleans are true booleans. Numbers are Lua numbers (doubles).
- Colors are `{ r, g, b, a }` with 0–255 components.
- Errors in timers and event handlers are caught and logged; they do not crash the game.
- `nil` means missing. `World.Biomes.GetAt` always returns a biome name for a generated
  world.

## The four places your code runs

| Where | File | Typical use |
|---|---|---|
| Boot | `Scripts/init.lua` | Overrides, load modules, build UI |
| Player | `Scripts/Core/Player.lua` (or your own) | Movement, physics feel |
| Content event | block/cover/resource/effect scripts | React to placement/destruction |
| On demand | console `lua`, commands, timers | Tools, debugging, gameplay |

## A first minute in the console

```lua
print(World.Biomes.GetAt(Player.x, Player.z))
print(World.GetTerrainHeight(Player.x, Player.z))
Player.is_flying = true
Player.mode_label = "Console says hello"
Screen.GetWidth(), Screen.GetHeight()
```

Next: [boot & lifecycle](/lua/lifecycle).
