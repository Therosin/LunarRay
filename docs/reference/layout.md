---
title: File layout
description: Where scripts, assets, settings and documentation live.
---

# File layout

```text
LunarRay/
├─ Program.cs                 entry point, main loop, editor input
├─ engine.toml                configuration
├─ LunarRay.csproj            .NET 9 project
├─ LunarRay.sln
├─ core/                      engine gameplay/engine classes
│  ├─ World/                  octree, streaming, generation, meshing, brushes, voxel models
│  ├─ Entities/               entity manager, voxel grids, flyweight prefab scripts
│  ├─ Access/                 permissions & Lua access policies
│  ├─ IO/                     typed ports, 2-phase logic ticks, pub/sub, 3D wire overlay
│  ├─ Persistence/            .lrch binary octree codec, world save/load, InitialData
│  ├─ Sandbox/                isolated budgeted MoonSharp sandboxes
│  ├─ Node.cs, SceneNodes.cs  scene tree
│  └─ ScreenOverlay.cs        UI host + Screen bindings
├─ Lua/                       LuaState, namespaces, main-thread queue
├─ FileSystem/                VFS + FS bindings
├─ Assets/                    AssetLoader + YAML/JSON/TOML bindings
├─ tools/                     standalone browser authoring tools (AssetStudio.html)
├─ package/                   runnable build
│  ├─ LunarRay.exe
│  ├─ engine.toml
│  ├─ Scripts/                ← edit your game here
│  ├─ Assets/                 ← edit your content here
│  └─ data/                   ← FS root at runtime
├─ docs/                      this VitePress site
├─ plans/                     design notes
└─ LunarRay.Tests/            MSTest test project
```

## `package/Scripts`

| Path | Purpose |
|---|---|
| `init.lua` | Boot script: overrides + `on_world_ready` |
| `Core/Player.lua` | Default movement controller |
| `Core/Command/init.lua` | Command descriptor |
| `Core/Command/Manager.lua` | Registry and dispatcher |
| `Commands/*.lua` | Self-registering console commands (`spawn`, `wire`, `devices`, …) |
| `Devices/` | Optional bundled devices pack (`init.lua`, `WiringTool.lua`, `Prefabs/*.lua`) |
| `GUI/Console/init.lua` | Console window |
| `GUI/DeviceEditor/` | `PortPicker.lua` & `CodeTerminal.lua` windows |
| `GUI/Components/ActionBar.lua` | Reusable toolbar |
| `lib/LunarUI.lua` | Retained UI library (including `TextArea`) |
| `lib/EventManager.lua` | Host-side pub/sub event bus |
| `lib/ParseArgs.lua` | Argument parsing |
| `lib/Predicates.lua` | Boolean combinators |
| `lib/Inspect.lua` | Table pretty-printer |

## `package/Assets`

| Path | Contents |
|---|---|
| `Blocks/*.yml` | Block types |
| `Covers/*.yml` | Surface covers + foliage |
| `Resources/*.yml` | Ore/resource overlays |
| `Effects/*.yml` | Surface effects |
| `Prefabs/*.yml` | Authored voxel structures |
| `Materials/<id>/material.yml` | Render material manifests |
| `World/Biomes/*.yml` | Biome rules |
| `World/Templates/*.yaml` | 32×32 symbol fragments |
| `World/Stamps/*.yml` + PNGs | Heightfield features |
| `.local/textures/...` | Bundled texture pack |

## `package/data`

The default `[storage].data_dir = "data"` resolves relative to the executable's
directory, regardless of the working directory. An executable inside `package/`
uses `package/data`. An executable elsewhere launched with `package/` as its
working directory uses the `data` directory beside that executable. The directory
can contain world saves, player data, shared GameKeys and custom files.

## `docs/`

The site you are reading. `docs/package.json` builds it with VitePress:

```sh
cd docs && bun install && bun run dev
```

## Where to make a change

| I want to… | Edit |
|---|---|
| Rebind keys | The `engine.toml` used by the executable; edit the root copy before rebuilding |
| Change the world seed/height | `package/Scripts/init.lua` (or `engine.toml`) |
| Change movement | `package/Scripts/Core/Player.lua` |
| Add a block | `package/Assets/Blocks/*.yml` |
| Add a biome | `package/Assets/World/Biomes/*.yml` |
| Add a console command | `package/Scripts/Commands/*.lua` |
| Change the HUD | `package/Scripts/` + `Screen.OnDraw` |
| Change engine internals | `core/`, `Lua/`, `FileSystem/`, `Program.cs` |
