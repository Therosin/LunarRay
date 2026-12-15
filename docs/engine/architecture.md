---
title: Architecture
description: Startup sequence, main loop, scene tree, threading model and the Lua boundary.
---

# Architecture

## Startup

Startup is four distinct phases. No world exists until phase 3, and no gameplay
frame runs until phase 4 completes.

### 1. Bootstrap: CLI, settings, VFS, `init.lua`

1. Handle binding-group CLI (`Bindings.TryHandleCli`); parse `--log-level` /
   `--log-file` (`Program.cs:52-63`).
2. Load settings: `EngineSettings.Load()` (file search and overlay are specified in
   [engine.toml](/reference/engine-toml)), then apply `UserSettingsService` overrides
   (`Program.cs:65-72`).
3. Handle validation/preview CLI flags and exit if one matched
   (`TryHandleValidationCli`, `Program.cs:106-107`).
4. Mark the main thread and create `LuaState`; clear `Tokens` / `GameKeys` and
   `Container` (`Program.cs:110-114,145`).
5. Bind subsystems to Lua, including the easy-to-miss ones:
   `LuaFSBinder.BindLua`, `AssetLoader.BindLua`, `userSettings.BindLua`
   (`Program.cs:117-119`), `PlayerIdentity.LoadOrCreate(resolvedDataDir)` for the
   local player identity file (`Program.cs:122`), then `TaskManager.BindLua`,
   `Tokens.BindLua`, `GameKeys.BindLua`, `conditionHost.BindLua`,
   `KeyBindingManager` (apply settings, then bind) and `screenOverlay.BindLua`
   (`Program.cs:124-130`). Register settings/user-settings/Lua/services in
   `Container` (`Program.cs:146-154`).
6. Mount content VFS (`ContentPathResolver.MountDefaultContent`, `Program.cs:156`).
7. Run `GameBootConfig.LoadAndRun` → `init.lua` (`engine.boot_script`, default
   `init.lua`) returns boot/world configuration (`Program.cs:159`). Nothing in
   `init.lua` can query the world or player because none exists yet; the boot
   script returns configuration only.

### 2. Window and Menu/Loading loop

1. Create the Raylib window from `EngineSettings` window keys and
   `bootConfig.WindowTitle` (`Program.cs:162-175`); initialise audio and bind it.
2. **Start `TaskManager` now, before the frame loop**
   (`TaskManager.Start(...)`, `Program.cs:182`), so timer/background work is live
   while the menu runs.
3. Enter the single `while (!quitRequested && !Raylib.WindowShouldClose())` loop
   (`Program.cs:608`) in `GameLifecycleState.Menu`. Fire
   `bootConfig.InvokeOnInitPreloaded()` (stage 1, `Program.cs:576`); unless the
   boot config defers the world load (or `LUNARRAY_AUTOPLAY=1`), request a load
   (`Program.cs:578-582`). The Menu/Loading branch of the loop
   (`Program.cs:689`) runs `LuaMainThread.RunQueued()`, audio, LunarUI input and
   the loading screen, and drives remote handshake / warmup (below). It does
   **not** run gameplay input, the scene update, entity tick or IO advance.

### 3. World load: `WorldSession.Create` + scene tree

Deferred until at least one Loading frame has rendered (`Program.cs:635`):

1. `session = WorldSession.Create(req, …)` (`Program.cs:642`; remote join takes
   the same call at `Program.cs:728`). Inside it: persistence/InitialData,
   `DefaultWorldRuntimeFactory.Create` (biomes, content, brushes, streamer;
   `Program.cs:2086-2087`), then `GameSceneTree.Create(worldRuntime, scenePreset)`
   (`Program.cs:2088`), `streamerNode.ApplyEngineSettings(engineSettings)`
   (`Program.cs:2091`), player binding (`BindWorld`, `Program.cs:2104/2117`),
   and `EntityManager` / `IONetworkManager` / sandbox / access initialisation
   inside the session.
2. `StartWarmupOrFinish()` runs the world main script
   (`RunMainScriptAndInvokeAllLoaded`) and starts terrain warmup
   (`Program.cs:285-307`).

### 4. Warmup → `OnWorldReady` → Playing

While `Loading`, each frame pumps the client session, advances the streamer,
updates frustum visibility and polls `GetWarmupProgress`
(`Program.cs:764-847`). When ready (or on bounded timeout),
`FinishWorldLoadingIntoPlaying()` (`Program.cs:314-330`):

1. `session.ClientSession?.SendClientReady()`, restore warmup budgets, emit
   `ready` load progress.
2. Invoke the Lua global **`OnWorldReady`** with the world id
   (`InvokeLuaGlobal("OnWorldReady", session.Persistence.WorldId)`,
   `Program.cs:322`) — this is a `Program`-side global invocation, **not** a
   `GameBootConfig` callback.
3. Release the menu cursor claim, set `gameState = Playing`, invoke
   `OnGameStateChanged("playing")`.

## The frame

There is one loop (`Program.cs:608`) with two branches. The **Menu/Loading
branch** (`session is null || Menu || Loading`, `Program.cs:689-856`) runs the
deferred world load / remote handshake / warmup poll, then
`LuaMainThread.RunQueued()`, audio and LunarUI menu/loading rendering — no
gameplay input, no scene/entity/IO tick. The **gameplay branch** (Playing /
Paused, from `Program.cs:915`) is:

```text
while not close:
  dt = clamp(frameTime, 0.0001, 0.1)
  KeyBindingManager.BeginFrame(); screenOverlay.BeginFrame()
  # --- gameplay branch only ---
  resolve cursor leases (Alt hold, Tab latch; skip a chord shared with ui_dismiss)
  screenOverlay.ProcessInput()       # LunarUI pointer/key/text pass + contextual dismissal
  if UI did not consume: pause/resume fallback; reserve the consume/fallback chord
  recompute cursor lock/camera capture after UI callbacks
  if gameplay input allowed && !paused: KeyBindingManager.Update()
  player input snapshot → fixed-step Lua prediction (on_update), queued for remote authority
  if remote client: ClientSession.Pump(), SendCommand per step, reconcile (state + replay), RemotePlayers.SyncFromSession
  LuaMainThread.RunQueued()          # timer/background callbacks + optional Lua editor task
  scene root.Update(dt)
  entityManager.Tick(dt)             # EntityManager.cs:936 — entity scripts & next-tick grid pruning
  ioNetwork.Advance(dt)              # IONetwork.cs:691; Program.cs:1181-1182 — fixed-rate 2-phase logic & pub/sub ticks
  sandboxManager.TickAll()           # cooperative sandbox slices
  conditionHost.Advance(dt * 1000)
  streamer.UpdateFrustumVisibility(camera, aspect)
      # owner-thread snapshots + LodManager + TerrainRenderWork scheduling/upload
  world lighting + atmosphere uniforms
  shadow pass / atmosphere update
  BeginDrawing
    BeginMode3D
      root.Draw(dt)                  # streamer draws published chunks
      entityManager.Draw()           # entity boxes & voxel grid meshes
      RemotePlayers.Draw3D()         # blocky humanoid avatars when connected remotely
      water, wire overlay, selection gizmos
    EndMode3D
    underwater tint, RemotePlayers.DrawNametags2D(camera), crosshair, dev HUD
    screenOverlay.RenderFrame()      # draw hooks + LunarUI roots (input already processed)
  EndDrawing
```

Note the exact entry-point names: `EntityManager.Tick(dt)` and
`IONetworkManager.Advance(dt)` (`Program.cs:1181-1182`), not `Update`.

For dedicated-server startup and multiplayer replication details, see [Networking & dedicated server](/engine/networking).

## Scene tree

`GameSceneTree` is a Godot-like hierarchy of `Node`s. Paths are stable constants in
`GameScenePaths`:

```text
Root
├─ WorldManager
├─ QuestManager
├─ InventoryManager
│  └─ PlayerInventories
│     └─ Player01Inventory
├─ World
│  ├─ Renderer
│  ├─ Terrain
│  │  └─ WorldRuntime          (OctreeChunkStreamer)
│  ├─ Places
│  └─ Objects
├─ PlayerManager
│  └─ Players
│     └─ Player01
│        └─ Camera
└─ NPCManager
   └─ NPCs
      └─ NPC01
```

`Node` provides `AddChild`, `RemoveChild`, `GetNode(path)`, `FindChild`, `QueueFree`,
and lifecycle events: `OnEnterTree`, `OnReady`, `OnEnable`, `OnDisable`, `OnUpdate`,
`OnFixedUpdate`, `OnLateUpdate`, `OnDraw`, `OnExitTree`, `OnDestroy`.

Most gameplay managers are currently scaffolds (`QuestManagerNode`,
`InventoryManagerNode`, `NPCManagerNode`). They exist to give game code a stable place
to grow.

## The Lua boundary

| Layer | Responsibility |
|---|---|
| `LuaState` | One MoonSharp `Script`, namespace registry, bindings |
| `LuaNamespace` | A view over a `LuaScriptContainer` environment |
| `LuaScriptContainer` | `_ENV` table with `__index` → VM globals |
| `LuaMainThread` | Main-thread marker, `Post(Action)`, `RunQueued()` |
| `Container` | Service locator for C# systems (settings, Lua, tokens, overlay, …) |

C# systems bind hooks with `lua.RegisterFunction("Namespace.Method", delegate)`. Dotted
names create tables on demand. `[MoonSharpUserData]` types expose properties and methods
to Lua without copying.

See [Lua runtime](/engine/lua-runtime) for the details.

## Threading

| Thread | May do |
|---|---|
| Main | Lua, scene tree, input, rendering, GPU uploads, world edits, render quality selection, snapshot capture |
| `TaskManager` tick | Fire timer callbacks; every Lua callback is posted to main |
| Background workers | Generation jobs, meshing jobs (`EnqueueBackground`), no GPU/Lua |
| Render workers | `TerrainRenderWork` jobs: derive/quantize snapshots (`QuantizedSurfaceCache`), build meshes and foliage billboards, return immutable results |

`TaskManager.EnqueueBackground(Action)` is for deterministic CPU work. It must not touch
GPU resources, scene nodes or `LuaState`.

Render jobs may run concurrently with different qualities. They only read coherent snapshots
and the shared derived-snapshot cache; publication and GPU upload happen on the main thread.

The rule of thumb: **produce immutable data off-thread, apply it on-thread**.

## Settings and boot config

`EngineSettings` is a record parsed from TOML with clamping at parse time. Sections are
grouped by responsibility (`[performance]`, `[world]`, `[generation]`, `[rendering]`,
`[atmosphere]`, …), with the flat properties remaining the single source of truth. Legacy
keys and `user.toml` overlays are migrated to canonical paths; see
[engine.toml reference](/reference/engine-toml) for the canonical key spec and
[Engine settings](/engine-settings) for behaviour/design notes.

Notable render defaults:

- Generation-time terrain quantum: `0.5` (half block); `0.0` = full-resolution opt-in.
- Distance LOD: disabled by default; **F8** enables it, **F7** cycles fixed-quality presets.
- Minimum render quantization: `Q0`; base tessellation: `1.0`.

`GameBootConfig` merges those defaults with the table returned by `init.lua`, normalises
world height to the chunk grid and computes sea level. It owns
`InvokeOnInitPreloaded()` (`GameBootConfig.cs:187`, called at `Program.cs:576`) and the
static `InvokeOnWorldUnloading(LuaState)` (`GameBootConfig.cs:239`, called at
`Program.cs:378`). It does **not** own `OnWorldReady`: that global is invoked by
`Program` in `FinishWorldLoadingIntoPlaying` (`Program.cs:322`, phase 4 above).

## Where to add a feature

| Feature | Touch |
|---|---|
| A new Lua call | Bind in the owning class; document it in `docs/lua/` |
| A new world edit | Add an `IOctreeEditCommand` with an inverse |
| A new content type | Extend `WorldContentRegistry` + loader + docs |
| A new UI primitive | Add to `ScreenOverlay.Draw` and the LunarUI adapter |
| A new debug view | Add a flag in `OctreeChunkStreamer` + keybinding |
| A new render quality rule | Extend `LodManager`/`PerformanceProfile`; keep composition in one place |
| A new derived snapshot form | Add to `QuantizedSurfaceCache`; never replace authoritative data |
| A new validation scenario | Add a `--phaseN-validate` path in `Program` |
