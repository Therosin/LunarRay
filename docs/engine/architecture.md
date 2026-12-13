---
title: Architecture
description: Startup sequence, main loop, scene tree, threading model and the Lua boundary.
---

# Architecture

## Startup

`Program.Main` does, in order:

1. Load `engine.toml` → `EngineSettings`.
2. Handle validation/preview CLI flags and exit if one matched.
3. Mark the main thread (`LuaMainThread.MarkMainThread`).
4. Create `LuaState`; clear `Tokens`, `GameKeys`, `Container`.
5. Create and bind subsystems: `LuaFSBinder`, `AssetLoader`, `TaskManager`, `Tokens`,
   `GameKeys`, `ConditionObserverHost`, `KeyBindingManager`, `ScreenOverlay`.
6. Mount `scripts` and `assets` VFS.
7. Run `GameBootConfig.LoadAndRun` → `init.lua` returns overrides.
8. Create the Raylib window using settings + boot title.
9. Create the world runtime (`DefaultWorldRuntimeFactory`) → biomes, content, brushes, streamer.
10. Build the scene tree (`GameSceneTree.Create`), apply `EngineSettings` to the streamer,
    bind `Player`, and initialize `AccessManager`, `EntityManager`, `IONetworkManager`,
    `WireOverlayRenderer`, and `SandboxManager`.
11. Invoke `on_world_ready` in `init.lua`.
12. Start `TaskManager`, enter the loop.

Nothing in `init.lua` can query the world or player because none exists yet. That is a
deliberate boundary; the boot script returns configuration only.

## The frame

```text
while not close:
  dt = clamp(frameTime, 0.0001, 0.1)
  KeyBindingManager.BeginFrame()
  resolve cursor leases (Alt hold, Tab latch; skip a chord shared with ui_dismiss)
  screenOverlay.ProcessInput()       # LunarUI pointer/key/text pass + contextual dismissal
  if UI did not consume: pause/resume fallback; reserve the consume/fallback chord
  recompute cursor lock/camera capture after UI callbacks
  if gameplay input allowed: KeyBindingManager.Update()
  player input snapshot → fixed-step Lua prediction (on_update), queued for remote authority
  if remote client: ClientSession.Pump(), SendCommand per step, reconcile (state + replay), RemotePlayers.SyncFromSession
  LuaMainThread.RunQueued()          # timer/background callbacks + optional Lua editor task
  scene root.Update(dt)
  entityManager.Update(dt)           # entity scripts & next-tick grid pruning
  ioNetwork.Update(dt)               # fixed-rate 2-phase logic & pub/sub ticks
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
[Engine settings](/engine-settings).

Notable render defaults:

- Generation-time terrain quantum: `0.5` (half block); `0.0` = full-resolution opt-in.
- Distance LOD: disabled by default; **F8** enables it, **F7** cycles fixed-quality presets.
- Minimum render quantization: `Q0`; base tessellation: `1.0`.

`GameBootConfig` merges those defaults with the table returned by `init.lua`, normalises
world height to the chunk grid and computes sea level. It also owns the `on_world_ready`
callback.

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
