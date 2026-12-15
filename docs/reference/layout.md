---
title: File layout
description: Where scripts, assets, settings and documentation live.
---

# File layout

```text
LunarRay/
├─ Program.cs                 entry point, main loop, remote client loop
├─ engine.toml                configuration
├─ LunarRay.csproj            .NET 10 graphical client project
├─ LunarRay.Server/           headless dedicated server target sharing core/
├─ LunarRay.sln
├─ core/                      engine gameplay/engine classes
│  ├─ World/                  octree, generation, brushes, voxel models, content registry
│  ├─ World/Editor/           edit capability (`IWorldEditHost`) + `World.Edit` bindings
│  ├─ Mesher/                 surface octree, adaptive mesher, RenderQuality, QuantizedSurfaceCache
│  ├─ Renderer/               chunk streamer, terrain renderer, LOD policy/cache, atlas, shaders, shadows
│  ├─ Rendering/              ModelAssetCache/ObjModelLoader, remote player avatars, scissor stack
│  ├─ Materials/              material channels (albedo/_EM/_NRM/_SPC), composite material bindings
│  ├─ Animation/              timeline DSL, skeletal blending, clothing/equipment components
│  ├─ Settings/               typed settings sections, performance profiles, LOD bands
│  ├─ Audio/                  audio subsystem
│  ├─ Entities/               entity manager, voxel grids, flyweight prefab scripts
│  ├─ AI/                     NPC mind, perception, utility AI, locomotion, dialogue
│  ├─ Access/                 permissions & Lua access policies
│  ├─ IO/                     typed ports, 2-phase logic ticks, pub/sub, 3D wire overlay
│  ├─ Networking/             LiteNetLib/loopback transports, NetChannelBus, BinarySyncStream, Net.Expose, ServerWorldHost
│  ├─ Persistence/            .lrch binary octree codec, world save/load, InitialData
│  ├─ Sandbox/                isolated budgeted MoonSharp sandboxes
│  ├─ Node.cs, SceneNodes.cs  scene tree
│  └─ ScreenOverlay.cs        UI host + Screen bindings
├─ Lua/                       LuaState, namespaces, main-thread queue
├─ FileSystem/                VFS + FS bindings
├─ Assets/                    AssetLoader + YAML/JSON/TOML bindings
├─ tools/                     AssetStudio.html (browser) + CLI probes (QuantBench, StreamingProbe, RenderLifecycleProbe) + gen-normals.py
├─ package/                   runnable build
│  ├─ LunarRay.exe
│  ├─ engine.toml
│  ├─ Scripts/                ← edit your game here
│  ├─ Assets/                 ← edit your content here
│  └─ data/                   ← FS root at runtime
├─ docs/                      this VitePress site
├─ .github/workflows/          ci.yml, docs.yml (Pages), discord-issues.yml
├─ .github/scripts/            assemble-distribution.ps1 / .sh (release assembly)
├─ tests/lua/                  plain Lua 5.1 contract suites (glob, don't count)
├─ LunarRay.Settings.Tests/     settings/profile/LOD tests
├─ LunarRay.Meshing.Tests/      mesher/quantization/render-quality tests
│  └─ Persistence/             Persistence.Tests.csproj (codec/save-load tests)
├─ LunarRay.Editor.Tests/       terrain edit bindings, server actions, animation, Lua module/UI tests
└─ QuantizedPersistence.Tests/  quantized persistence identity/codec tests
```

Five test projects are registered in `LunarRay.sln`; `dotnet test LunarRay.sln`
runs all of them. The tracked `LunarRay.Tests/` directory is empty residue — the
retired legacy suite is not in the solution (historic files live in gitignored
`.local/LunarRay.Tests/`).

## `package/Scripts`

| Path | Purpose |
|---|---|
| `init.lua` | Stage-1 boot script (`OnInitPreloaded`, `OnGameStateChanged`, `OnReturnToMenu`, config overrides) |
| `main.lua` | Stage-2 gameplay entrypoint in the same shared Lua env (`OnInitAllLoaded`, `OnPauseChanged`, `OnWorldUnloading`) |
| `Core/Player.lua` | Default movement controller |
| `Core/Inventory.lua` | Persisted actor inventory & equipped gear |
| `Core/Items.lua`, `Core/Containers.lua` | Item registry and shared slot transactions |
| `Core/Fieldwork.lua`, `Core/Engineering.lua` | Field workshop and progression rules |
| `Core/Hotbar.lua` | Persisted 9-slot hotbar model |
| `Core/HotbarSystem.lua` | Shared hotbar arbiter: one actor and one visible bar for all owning systems |
| `Core/Stats.lua` | Persisted actor stats & equipment modifiers |
| `Core/Command/` | `init.lua` descriptor & `Manager.lua` registry/dispatcher |
| `Core/BuildSystem.lua` | Opt-in build entry point (`Init`/`Shutdown`); aliases `Core.Build` |
| `Core/Build/` | Opt-in build pack (`init.lua`, `Catalog.lua`, `GridBuilder.lua`, `TextureMode.lua`) |
| `Core/WorldEditor/` | Opt-in terrain editor (`init.lua`, `Selection.lua`, `Tools.lua`) |
| `Core/Devices/` | Opt-in devices pack (`init.lua`, `WiringTool.lua`, `Prefabs/*.lua`) |
| `Server/main.lua` | Dedicated-server entrypoint (server Lua lifecycle/listeners) |
| `Content/` | Block/fluid simulation scripts (`Water.lua`, `Lava.lua`) |
| `Commands/*.lua` | Self-registering console commands (`spawn`, `wire`, `devices`, `catalog`, `give`, …) |
| `GUI/` | Menus, HUDs and windows in screen folders with shared controls in `Components/` |
| `lib/LunarUI.lua` | Retained UI library (`Panel`, `Label`, `Image`, `Button`, `Toggle`, `Slider`, `Input`, `TextBox`, `TextArea`, `ScrollView`, `Window`) |
| `lib/EventManager.lua` | Host-side pub/sub event bus |
| `lib/ParseArgs.lua` | Argument parsing |
| `lib/Predicates.lua` | Boolean combinators |
| `lib/Inspect.lua` | Table pretty-printer |

## `package/Assets`

| Path | Contents |
|---|---|
| `Blocks/*.yml` | Block types & fluid definitions |
| `Covers/*.yml` | Surface covers + foliage |
| `Resources/*.yml` | Ore/resource overlays |
| `Effects/*.yml` | Surface effects |
| `Prefabs/*.yml` | Authored voxel structures, entities, devices & 3D model prefabs |
| `AI/` | NPC situations & dialogue pools consumed by `core/AI/` |
| `Animations/Characters/` | Shared skeletal clip banks (`UAL1_Standard.glb`, `UAL2_Standard.glb`) |
| `Characters/Models/`, `Characters/Prefabs/` | Rigged base bodies (`SuperheroBase/*.gltf`) and character prefabs (`ranger.yml`) |
| `Clothing/Modular Parts/`, `Clothing/Outfits/` | Skinned clothing pieces & whole outfits |
| `Objects/Equipment/` (+ other `Objects/` kits) | Bone-socket props (`.obj`) and 3D prop kits — there is no top-level `Assets/Models/` folder |
| `Audio/` | Audio assets |
| `World/Biomes/*.yml` | Biome rules |
| `World/Templates/*.yaml` | 32×32 symbol fragments |
| `World/Stamps/*.yml` + PNGs | Heightfield features |
| `Textures/` (`Atlas/`, `Blocks/`, `Covers/`, `Effects/`, `Fluids/`, `Foliage/`, `Objects/`, `Resources/`, `UI/`) | Block/device textures, atlases (with `_EM`/`_NRM`/`_SPC` companions) & sprite sheets — there is no `Assets/Materials/` folder; a *material* is an id resolved against these textures |

## `package/data`

The default `[storage].data_dir = "data"` resolves relative to the executable's
directory, regardless of the working directory. An executable inside `package/`
uses `package/data`. An executable elsewhere launched with `package/` as its
working directory uses the `data` directory beside that executable. The directory
can contain world saves, player data, `player_identity.key` (your cryptographic multiplayer keypair — back it up before reinstalling or changing machines), shared GameKeys, and custom files.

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
