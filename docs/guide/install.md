---
title: Install & run
description: Build LunarRay from source or run the packaged build, and know which folder you are editing.
---

# Install & run

## Option A — the packaged build (no SDK)

If `package/LunarRay.exe` exists, run it. Everything it needs is next to it:

```text
package/
├─ LunarRay.exe
├─ engine.toml
├─ Scripts/
└─ Assets/
```

Edit `package/engine.toml`, add files under `package/Scripts/` and `package/Assets/`,
then start the executable again. There is no compile step for content.

::: warning Edit the copy you run
There may be a second `engine.toml` next to the source project. The engine reads the
one beside the executable (or the nearest `package/` folder walking upward). When in
doubt, change a value to something obvious like the window title and see which file
takes effect.
:::

## Option B — build from source

Requirements:

- [.NET 9 SDK](https://dotnet.microsoft.com/download)
- Windows, Linux or macOS (the build is portable; Raylib ships native binaries)

```sh
dotnet build LunarRay.sln
dotnet run --project LunarRay.csproj
```

The project's post-build step copies the executable and dependencies into `package/`.
Scripts and assets are resolved by walking upward from the executable, so the same
`package/Scripts` and `package/Assets` folders are used either way.

Run the tests when you change engine code:

```sh
dotnet test LunarRay.Tests/LunarRay.Tests.csproj
```

## First launch checklist

1. A window titled **LunarRay - Octree World Engine** opens.
2. Terrain streams in around you (a few seconds on first run).
3. Move with `WASD`, look with the mouse.
4. Press <kbd>&#96;</kbd> to open the console. Type `pos` and press Enter.
5. Press <kbd>B</kbd> to enter edit mode; the HUD switches to editing readouts.

If the world is empty or the window is black, see
[Troubleshooting](/guide/troubleshooting).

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

[graphics]
render_distance = 10
fov = 65.0
fog_enabled = true

[controls]
walk_speed = 6.5
jump_height = 1.45
player_script = "Core/Player.lua"

[world]
seed = 1337
world_height = 256
```

Every key is documented in the [engine.toml reference](/reference/engine-toml).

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
