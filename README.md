# LunarRay

### Shape worlds. Build systems. Make games with Lua.

LunarRay is an open-source, Lua-driven 3D game engine and interactive game-making toolkit built around editable voxel octree worlds.

Combining procedural world generation, real-time terrain sculpting, data-driven content, and an extensible scripting environment, LunarRay provides the foundations for creating everything from exploration and survival games to automation sandboxes, RPGs, and entirely custom gameplay experiences.

Unlike conventional voxel engines, LunarRay uses **adaptive octree geometry**, allowing block-based construction and fine-grained sculpting to coexist within the same world. Terrain, objects, architectural prefabs, and buildable constructs share a flexible underlying geometry system.

**The engine provides the capabilities. You define the game.**

---

## Core Capabilities

- **Dynamic worlds:** Procedural biomes, heightmap stamps, terrain templates, layered materials, and streamed, editable terrain. First launch opens the Main Menu (`defer_world_load`); pick a world/seed, press Play, and terrain streams in — gameplay code then starts from `Scripts/main.lua`'s `OnInitAllLoaded()`.
- **Flexible content creation:** Define blocks, resources, covers, effects, biomes, and prefabs (voxel stamps, entities, grid builds, and animated/clothed characters) through human-readable YAML, with textures/composites handled by the block's own `textures` and overlays.
- **Lua-first development:** Create gameplay systems, scripted entities, custom interfaces, commands, and game-specific mechanics without modifying the underlying C# engine. Ships with composable Core systems (session, inventory, crafting, devices, harvesting, build, world editor, …) and GUI screens/HUDs (Main Menu, Loading, Console, Inventory, Crafting, …).
- **Interactive construction:** Build with editable voxel entities, multi-resolution prefabs, custom brushes, and structurally connected grids.
- **Programmable worlds:** Connect devices through typed IO networks, channel-based pub/sub messaging, and isolated, resource-budgeted Lua sandboxes.
- **Multiplayer & dedicated server:** Host authoritative worlds with the separate headless `LunarRay.Server` binary over LiteNetLib UDP, with binary player transform sync, CryEngine-style `Net.Expose` RPCs/properties, scoped `Net.Channel` messaging, and remote player avatars.
- **Integrated authoring tools:** Design multi-resolution voxel prefabs with **AssetStudio**, sculpt worlds in real time with the in-game editor, and build interfaces with **LunarUI**.

Built with **C# (.NET 10)**, **Raylib**, and **MoonSharp**, LunarRay is designed to stay lightweight, modular, and approachable while giving developers the freedom to build complex, interconnected systems.

More than a voxel sandbox, LunarRay is a foundation for building your own sandbox — with your own rules, content, and identity.

**An engine for making games, inside a world you can shape.**

---

## Quick Start

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

### Build & Run

```bash
dotnet build LunarRay.sln
dotnet run --project LunarRay.csproj
```

First launch shows the **Main Menu**: enter a world name/seed, choose
**Play / Continue World** or **New World (Reset Save)**, and the world loads
(terrain streams in after the loading screen). See the
[install guide](docs/guide/install.md) for the full checklist.

Run the dedicated server headless binary (`--port 27015` default):

```bash
dotnet run --project LunarRay.Server/LunarRay.Server.csproj -- --port 27015 --world default
```

### Run Tests & World Validation

```bash
dotnet test LunarRay.sln --configuration Release
```

CI builds once per platform, runs every test project in the solution, and publishes two
unified archives: `LunarRay-windows-x64.zip` and `LunarRay-linux-x64.zip`. See
[CI, packaging & rolling releases](docs/engine/ci.md).

---

## Documentation & Tools

- **Documentation site:** See [`docs/`](docs/README.md) (VitePress site deployed via GitHub Pages).
- **Engine configuration:** See [`docs/engine-settings.md`](docs/engine-settings.md) for the settings hierarchy, legacy-key migration, performance profiles, LOD bands and the render-quality pipeline.
- **AssetStudio:** Open [`tools/AssetStudio.html`](tools/AssetStudio.html) directly in any browser (or via the **Tools** section of the documentation site) to author multi-resolution YAML voxel prefabs offline with zero dependencies.

---

## Project Layout

```text
LunarRay/
├── core/                  # C# engine: octree terrain, entities, IO network, networking, sandbox, UI host
├── Lua/                   # MoonSharp runtime, script loader, namespaces
├── LunarRay.Server/       # Headless dedicated server binary sharing core/ and Lua/
├── engine.toml            # Engine, rendering, performance, world/generation, simulation, keybinding and brush configuration
├── package/
│   ├── Assets/            # Game data: Blocks/, Covers/, Resources/, Effects/, Prefabs/,
│   │                      # Characters/ (Models + Prefabs), Animations/, Clothing/, Objects/,
│   │                      # AI/ (Situations, Dialogue), Audio/, Textures/, World/ (Biomes,
│   │                      # Templates, Stamps)
│   └── Scripts/           # Lua game layer: init.lua (boot table + menu hooks),
│                          # main.lua (OnInitAllLoaded: Commands + Core systems + HUDs),
│                          # Server/main.lua, Core/, GUI/, Commands/, Content/, lib/
├── tools/                 # Standalone browser authoring tools (AssetStudio)
├── docs/                  # VitePress documentation site
├── LunarRay.Settings.Tests/  # engine.toml, profiles and LOD policy tests
└── LunarRay.Meshing.Tests/   # mesher, quantization, render-quality and LOD tests
```

---

## License

LunarRay is licensed under the **GNU General Public License v3.0 (GPL-3.0)**. See source headers for full terms.
