---
title: Install & run
description: Build LunarRay from source or run the packaged build, and know which folder you are editing.
---

# Install & run

## Option A — run a packaged build

If `package/LunarRay.exe` exists on Windows, run it. A normal build copies the
application and its dependencies there; it is not necessarily self-contained, so the
.NET 10 runtime may also be required. The package contains:

```text
package/
├─ LunarRay.exe          (and LunarRay.Server.exe for the dedicated server)
├─ engine.toml
├─ Scripts/              init.lua + main.lua, Core/, GUI/, Commands/, Server/
└─ Assets/               Blocks/, Characters/, Animations/, Textures/, World/, …
```

Edit `package/engine.toml`, add files under `package/Scripts/` and `package/Assets/`,
then start the executable again. There is no compile step for content.

Release archives (`LunarRay-windows-x64.zip`, `LunarRay-linux-x64.zip`) contain the client,
`LunarRay.Server`, both under the same root with `engine.toml` and `package/`; run either
executable directly from the extracted directory.

::: warning Edit the copy you run
There may be several copies of `engine.toml`. The engine checks the executable
directory first, then the current directory, then `package/` under the current
directory. A source build copies the project-root configuration into the build output
and `package/`, so edit the root file before rebuilding. See the
[configuration lookup order](/reference/engine-toml) for details.
:::

## Option B — build from source

Requirements:

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- A platform supported by the .NET 10 and Raylib runtimes, with a working graphics environment

```sh
dotnet build LunarRay.sln
dotnet run --project LunarRay.csproj
```

The project's post-build step copies the executable and dependencies into `package/`.
Scripts and assets are resolved by walking upward from the executable, so the same
`package/Scripts` and `package/Assets` folders are used either way.

Run the tests when you change engine code:

```sh
dotnet test LunarRay.sln --configuration Release
```

## First launch checklist

The shipped `Scripts/init.lua` sets `defer_world_load = true`, so you do **not** land
straight in terrain — you land on the **Main Menu**.

1. A window titled **LunarRay - Octree World Engine** opens on the Main Menu
   (Play / Continue, New World, Settings, Quit, and multiplayer).
2. Enter a world name (default `default`) and a seed (default `183694`, or tick
   **Random**), then choose **Play / Continue World** — or **New World (Reset Save)** to
   wipe and regenerate that world.
3. The loading screen runs while the world generates; terrain then streams in around you
   (a few seconds on first run). You are in the world when the loading screen closes.
4. Move with `WASD`, look with the mouse.
5. Press <kbd>&#96;</kbd> to open the console. Type `pos` and press Enter.
6. Press <kbd>F2</kbd> to enter edit mode; the terrain editor panel appears.

Seeing the Main Menu is success, not a hang — it means boot worked and is waiting for you
to pick a world. If the window stays black, or the world is empty *after* you pressed
Play, see [Troubleshooting](/guide/troubleshooting).

## Where settings live

`engine.toml` groups settings into sections:

```toml
[engine]
debug = false
log_level = "info"
scene_preset = "singleplayer"
boot_script = "init.lua"

[window]
width = 1280
height = 720
title = "LunarRay - Octree World Engine"
fullscreen = false

[rendering]
render_distance = 20
fov = 65.0

[rendering.fog]
enabled = true
start_ratio = 0.68
end_ratio = 0.98

[simulation]
enabled = true

[controls]
walk_speed = 4.7
jump_height = 1.45
player_script = "Core/Player.lua"

[world]
seed = 183694
world_height = 256
```

Every key is documented in the [engine.toml reference](/reference/engine-toml).

::: tip Legacy keys still work
Older files may use `[graphics]` (with `fog_enabled`, `render_distance`, `fov`),
`[performance] fluid_simulation`, or a larger `[controls] walk_speed`. The engine still
accepts those legacy keys and maps them onto the current sections
(`[performance] fluid_simulation` → `[simulation] enabled`, `[graphics] fog_enabled` →
`[rendering.fog] enabled`) — but where both old and new forms are present, the **new
section wins**. Prefer the current names above; see
[engine.toml reference](/reference/engine-toml) for the full legacy map.
:::

::: tip Reloading settings
`engine.toml` is read at startup. Restart the game after changing it. Lua scripts can
be hot-reloaded from the console with `reload`.
:::

## Building this documentation site

The site is VitePress, built with **bun**:

```sh
cd docs
bun install
bun run dev       # local preview with hot reload
bun run build     # production build in .vitepress/dist
bun run preview   # serve the production build
```

Next: [your first game](/guide/first-game).
