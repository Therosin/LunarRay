---
title: Engine overview
description: Contributor documentation for LunarRay's C# internals — scope, dependencies and where things live.
---

# Engine overview

This section is for people working on **the engine**, not on a game made with it. If you
want to build a world or write gameplay Lua, start at the [Guide](/guide/).

::: tip Audience
C# / .NET contributor. You are comfortable with Raylib, octrees, threading and MoonSharp.
:::

## What the engine is

LunarRay is a .NET 10 application that:

- runs one MoonSharp Lua VM for gameplay and tooling,
- streams an editable octree world around a camera,
- meshes and renders it in multiple passes through Raylib,
- hosts a retained/immediate 2D UI,
- and exposes all of it through Lua bindings.

It is not a general-purpose renderer. It is a focused, editable world engine with an
optional in-process Lua editor and authoritative multiplayer/dedicated-server support.

## Dependencies

| Package | Version | Use |
|---|---|---|
| Raylib-cs | 7.0.2 | Window, input, rendering, textures |
| MoonSharp | 2.0.0 | Lua 5.2 VM |
| YamlDotNet | 15.1.2 | Content and biome YAML |
| Tomlyn | 0.15.0 | `engine.toml` |
| MSTest | 4.5.3 | `LunarRay.Settings.Tests`, `LunarRay.Meshing.Tests`, `LunarRay.Editor.Tests` |

Target: `net10.0`, nullable enabled, unsafe allowed (Raylib interop).

## Top-level layout

```text
Program.cs            entry point, main loop, CLI validation
engine.toml           defaults
core/
  Node.cs             scene-tree base
  Node3D.cs           3D node with a mesh
  SceneNodes.cs       player, camera, managers, world nodes
  GameSceneTree.cs    scene construction
  EngineSettings.cs   TOML model
  GameBootConfig.cs   init.lua boot contract
  KeyBindingManager   input actions/chords/gates
  ScreenOverlay.cs    UI host + Screen bindings
  TaskManager.cs      timers, frame tasks, background workers
  Token.cs            lease tokens and gates
  GameKeys.cs         persistent key/value lifecycle
  ConditionObserver   sampled boolean edges
  World/              octree, generation, streaming, collision, edit capability + bindings
  Mesher/              SurfaceOctree, adaptive mesher, clipping, seam assembly, RenderQuality
  Renderer/            terrain renderer, LOD policy/cache, atlas, shaders, shadows
  Settings/            typed settings sections/profile/LOD bands
  AI/                 NPC mind, emotion, perception, utility AI, locomotion, dialogue
Lua/                  LuaState, namespaces, main-thread queue
FileSystem/           VFS + FS bindings
Assets/               asset loading + bindings
LunarRay.Settings.Tests/  engine.toml, migration, profiles, LOD bands
LunarRay.Meshing.Tests/   mesher, quantization, render-quality, LOD/seam/cache tests
```

## Design contracts

1. **Main thread owns Lua, scene mutation and GPU.** Background workers may generate
   data, never touch those.
2. **Gameplay is Lua.** C# supplies primitives (collision sweep, fluid sensors, world
   queries); the default controller is a script.
3. **Content is data.** Blocks, biomes, templates, stamps are loaded at startup; adding
   content does not require a rebuild.
4. **Edits are commands.** Every world mutation has an inverse and a deterministic hash.
5. **Streaming is budgeted.** Loads, uploads, unloads and remeshes are spread across
   frames.
6. **Bindings are additive and versioned by behaviour**, not by a formal ABI. Keep old
   names when possible.

## Read next

- [Architecture](/engine/architecture) — startup, loop, scenes, threading.
- [Octree world](/engine/octree) — the data model and edit commands.
- [Chunk streaming](/engine/streaming) — budgets, async pipeline, journal.
- [Meshing & rendering](/engine/rendering) — snapshots, LOD, passes, atlas, seams.
- [Engine settings](/engine-settings) — hierarchy, migration, profiles, LOD bands.
- [Octree quantization](/octree-quantization) — the derived-snapshot primitive.
- [CI & rolling releases](/engine/ci) — one build/test/package pipeline.
- [Lua runtime](/engine/lua-runtime) — namespaces, isolation, node scripts.
- [Validation](/engine/validation) — the five deterministic scenarios.
