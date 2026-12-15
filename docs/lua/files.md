---
title: Files & assets
description: Script loading, hot reload, the writable data folder, read-only asset VFS access and logging.
---

# Files & assets

LunarRay mounts two virtual file systems at startup:

| VFS | Root | Read/write | Used for |
|---|---|---|---|
| `scripts` | `Scripts/` | read-only | Lua modules, content scripts, commands, UI |
| `assets` | `Assets/` | read-only | YAML content, textures, templates, stamps |

`FS` is separate: a writable disk folder initially rooted at `[storage].data_dir`
(`data/` next to the executable by default). `FS.SetRoot` can change its root.

## Loading Lua

| Call | Behaviour |
|---|---|
| `require(name)` | Runs a module once; caches its return value |
| `Script.LoadScript(path)` | Runs a file once; returns its result |
| `Script.ReloadScript(path)` | Re-runs and invalidates matching caches |
| `Script.LoadScriptFolder(path, recursive?)` | Re-runs every `.lua` under a folder |

```lua
local Rules = require("MyGame.rules")
local result = Script.LoadScriptFolder("Commands")
print(result.count, #result.errors)
```

A leading `scripts/` is optional. `require("GUI.Console")` resolves to
`GUI/Console/init.lua`; `require("lib.LunarUI")` resolves to `lib/LunarUI.lua`.

## Disk access (`FS`)

`FS` paths are relative to its current root and **cannot escape** that root. The
initial root is configured with `[storage].data_dir`; see [Saves & InitialData](/guide/persistence).

| Call | Returns |
|---|---|
| `FS.Exists(path)` | bool |
| `FS.ReadAllText(path)` | string |
| `FS.ReadAllBytes(path)` | binary data |
| `FS.WriteAllText(path, text)` | bool |
| `FS.WriteAllBytes(path, bytes)` | bool |
| `FS.AppendAllText(path, text)` | bool |
| `FS.Delete(path)` | bool |
| `FS.EnsureDir(path)` | bool |
| `FS.List(prefix?)` | array of relative file paths |
| `FS.GetFileInfo(path)` | file info or `nil` |
| `FS.SetRoot(path)` | change the root |
| `FS.MountVFS(name, opts)` | bool |
| `FS.UseVFS(name)` | VFS handle or `nil` |

```lua
FS.EnsureDir("saves")
FS.WriteAllText("saves/profile.txt", "altitude=120\n")
if FS.Exists("saves/profile.txt") then
  print(FS.ReadAllText("saves/profile.txt"))
end
```

Writes are atomic-ish: the engine writes a temporary file and replaces the target.

### File info

`FS.GetFileInfo(path)` returns an object with `Path`, `Length`, `LastWriteTimeUtc`,
`IsFromZip`, `CompressedLength` and `ContentType`.

### Mounting a VFS at runtime

```lua
FS.MountVFS("mods", {
  folderPath = "E:/MyMod",      -- optional folder
  zipPath = "E:/MyMod.zip",     -- optional single zip
  zips = { "a.zip", "b.zip" },  -- optional multiple zips
  mode = "preload",             -- or "stream"
})

local vfs = FS.UseVFS("mods")
if vfs then
  print(vfs:ReadAllText("init.lua"))
end
```

A VFS handle (`VirtualFileSystem`, registered as a MoonSharp userdata type)
exposes `Exists`, `ReadAllText`, `ReadAllBytes`, `GetFileInfo`,
`EnumerateFiles(prefix?)`, `List(prefix?)` (alias of `EnumerateFiles`), and
`OpenRead(path)`, which returns a readable stream over the loose file or zip
entry (in `preload` mode it is a read-only in-memory copy). It also carries
properties: `Name`, `IsReadOnly` (always `true` — VFSes are baked-in read-only),
and `LoadMode` (`"Preload"` or `"Stream"`, from the mount options). Mounted
file systems are **read-only**; a loose file wins over a zip entry with the
same path.

Paths given to `MountVFS` are resolved by the process, not by `FS`'s root.

## Packaged assets (`Assets`)

`Assets` reads the mounted `assets` VFS.

| Call | Returns |
|---|---|
| `Assets.List(prefix?)` | array of paths |
| `Assets.ReadAllText(path)` | string |
| `Assets.LoadYaml(path)` | Lua table |
| `Assets.LoadJson(path)` | Lua table |
| `Assets.LoadToml(path)` | Lua table |
| `Assets.LoadYamlInto(path, globalName)` | bool |
| `Assets.LoadJsonInto(path, globalName)` | bool |
| `Assets.LoadTomlInto(path, globalName)` | bool |
| `Assets.ToLua(value)` | converts a CLR value to a Lua table |
| `Assets.SetVFS(name)` | switch which mounted VFS is read |

```lua
local def = Assets.LoadYaml("World/Biomes/Plains.yml")
print(def.name, def.material)

Assets.LoadJsonInto("Config/loot.json", "LOOT")
print(LOOT.tables[1].name)
```

Paths are relative to `Assets/`. For the generic Lua table returned by
`LoadYaml`/`LoadJson`/`LoadToml`, the loader copies keys as authored into the
Lua table — author keys in the casing you intend to read (typed C# bindings
are a separate path and may normalise).

## Logging

| Call | Effect |
|---|---|
| `print(...)` | Log info (also appears in the console) |
| `LogWarning(msg)` | Warning |
| `LogError(msg)` | Error |
| `LogDebug(msg)` | Debug (respects the log level) |
| `Log.OnMessage(fn)` | Subscribe: `fn(level, source, message)` |

`Log.OnMessage` returns an unsubscribe function. Messages are delivered on the main
thread, so it is safe to append them to UI from the callback.

```lua
local unsubscribe = Log.OnMessage(function(level, source, message)
  if level == "error" then
    print(("ERROR from %s: %s"):format(source, message))
  end
end)
```

The bundled console uses exactly this to mirror engine logs into its text box.

## Rules of thumb

- Game data → `Assets/` (read-only, shipped).
- Player state, settings, saves → `FS` under `data/`.
- Never hardcode absolute paths in a shipped game; use `FS` relative paths.
- Paths use `/`; both slashes are accepted, but keep content portable.
- File reads are synchronous. Do not read large files every frame.
