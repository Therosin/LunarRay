---
title: The console & commands
description: Use the built-in developer console, then register your own commands with help text and validation.
---

# The console & commands

The console is Lua, not engine C#. It is loaded by `Scripts/main.lua`, inside
`OnInitAllLoaded()` — the hook the engine calls after `main.lua` runs in a loaded world
(the same place the shipped game loads the `Commands` folder and Core systems):

```lua
-- Scripts/main.lua
function OnInitAllLoaded()
  Script.LoadScriptFolder("Commands")
  require("GUI.Console").Init({ visible = false })
end
```

In the shipped `package/`, you don't need to write this yourself: `main.lua` already
does it (alongside Session/Stats/Inventory/etc. and the HUDs). If your own `main.lua`
dropped those lines — or you replaced `main.lua` — the <kbd>&#96;</kbd> key will do
nothing until you add them back. (`init.lua` has no console/boot hook for this; its
returned table only sets settings such as `game.main_script` — see
[Your first game](/guide/first-game).)

Press <kbd>&#96;</kbd> (grave) to toggle it. Commands also work from chat-style input with a
leading `/` or `!`.

## Built-in commands

| Command | Aliases | What it does |
|---|---|---|
| `help [command] [topic]` | `?` | List commands or show one command's help |
| `pos` | `where` | Position, ground height, biome, movement state |
| `biome [x] [z]` | — | Biome + surface height at a point (defaults to the player) |
| `dist [radius]` | `viewdist`, `renderdist` | Get or set render distance (2–24) and show stats |
| `fly [on\|off]` | — | Toggle or set flight |
| `tp <x> [y] <z> [+snap]` | `teleport` | Teleport to a point or onto the surface |
| `lua <code>` | `eval` | Evaluate an expression or statement |
| `reload [path]` | — | Hot-reload a script file or folder |
| `clear` | `cls` | Clear the console output |
| `spawn <prefabId\|list> [dist]` | `place` | Spawn an entity prefab snapped in front of the crosshair (or list entity prefabs) |
| `wire <src> <sPort> <dst> <dPort>` | — | Connect two entity IO ports |
| `unwire <wireId> \| <src> <sPort> <dst> <dPort>` | — | Disconnect an IO wire by ID or endpoints |
| `devices [radius]` | `entities` | List nearby (or all) entities with IDs, prefabs, positions, and IO ports |
| `save` | — | Save the active world (edited chunks, entities, grids, IO, sandboxes, GameKeys) |
| `load [worldId\|list]` | — | Reload the active world, switch worlds, or list saved worlds |
| `newgame [worldId]` | — | Delete the target world and shared GameKeys, then materialize `Assets/InitialData/` if packaged |
| `catalog [category]` | — | List registered Lua placeables/buildables |
| `give <itemId> [qty] [actorId]` | — | Add items to persisted actor inventory |
| `buildmode [creative\|survival]` | — | Switch GridBuilder between free placement and inventory costs |
| `time [hours\|dawn\|noon\|dusk\|night\|scale\|pause]` | — | Inspect or change time of day and day/night speed |
| `shadows [on\|off\|dist\|strength\|size]` | — | Toggle or tune directional shadow map budget |
| `fog [on\|off\|density\|falloff\|base]` | — | Toggle or tune atmospheric height & distance fog |
| `audio [vol\|mute\|play\|stop]` | — | Inspect audio buses, adjust volume/mute, or test VFS sound playback |

Commands marked `cheat = true` (including `fly`, `tp`, `reload`, `lua`, and `give`) require cheats. Cheats are
on by default:

```lua
local CommandManager = require("Core.Command.Manager")
CommandManager.SetCheatsEnabled(false)  -- a "release build" switch for your game
```

## Writing a command

A command is a descriptor table plus a `run(ctx, args)` function. Drop it in
`Scripts/Commands/` and it self-registers when the folder is loaded.

```lua
-- Scripts/Commands/Home.lua
local Command = require("Core.Command")
local CommandManager = require("Core.Command.Manager")

local HomeCommand = Command {
  name = "home",
  aliases = { "spawn" },
  summary = "Teleport back to the world spawn",
  usage = "home",
  schema = {
    args = {
      [1] = { name = "settle", kind = "number" }, -- optional
    },
  },
  run = function(ctx, args)
    if not Player then
      ctx:Warn("No active player.")
      return
    end

    Player.x = 24
    Player.z = 24
    Player.y = (World.GetTerrainHeight(24, 24) or Player.y) + 1.5
    Player.vx, Player.vy, Player.vz = 0, 0, 0
    Player:snap_to_ground()

    ctx:Print("The moon pulls you home.")
  end,
}

CommandManager.Register(HomeCommand)
```

Reload it live:

```text
reload Commands/Home.lua
```

### The spec

| Field | Required | Meaning |
|---|---|---|
| `name` | yes | Canonical command name (case-insensitive) |
| `run` | yes | `function(ctx, args)`; also accepts `execute` or `handler` |
| `aliases` | no | Array of alternative names |
| `summary` | no | One-line description in `help` |
| `usage` | no | Usage line |
| `help` | no | String, or `function(topic)` for detailed help |
| `cheat` | no | Hide behind the cheats switch |
| `hidden` | no | Omit from `help` |
| `schema` | no | ParseArgs validation rules |
| `meta` | no | Your own data |

### The argument object

`args` has already been split with quote support:

| Method | Example |
|---|---|
| `args:getArg(i, default)` | positional: `tp 10 70` → `getArg(1)`, `getArg(2)` |
| `args:getFlag(name, default)` | `+fast` → `true`, `-fast` → `false` |
| `args:getParam(key, default)` | `--mode=night` |
| `args:hasFlag(name)`, `hasParam(key)` | presence checks |
| `args.raw` | the raw text after the command name |
| `args:validate(schema)` | run by the manager automatically |

Schema shape:

```lua
schema = {
  args = {
    [1] = { name = "radius", kind = "number", required = false },
  },
  kvargs = {
    mode = { kind = "string", required = false },
  },
  flags = {
    fast = { required = false },
  },
}
```

### The output context

| Field / method | Meaning |
|---|---|
| `ctx:Print(msg)` | Normal output |
| `ctx:Warn(msg)` | Warning |
| `ctx:Error(msg)` | Error |
| `ctx:Clear()` | Clear the console |
| `ctx.source` | `"console"` or `"script"` |
| `ctx.command`, `ctx.opts` | The resolved command and registration options |

`CommandManager.Execute(line, ctx)` returns `ok, resultOrError`. Omit `ctx` to print to
the engine log instead:

```lua
require("Core.Command.Manager").Execute("pos")
```

## Command manager API

```lua
local Manager = require("Core.Command.Manager")

Manager.Register(command, opts?) -- add or hot-replace (alias collisions warned)
Manager.Unregister(name)         -- remove by name or alias
Manager.Find(name)               -- -> command, opts
Manager.List(includeHidden)      -- sorted array
Manager.Clear()
Manager.Execute(line, ctx?)      -- -> ok, result
Manager.SetCheatsEnabled(bool)
Manager.GetCheatsEnabled()
```

## Console API

```lua
local Console = require("GUI.Console")

Console.Init({
  visible = false,   -- start open?
  bindKey = true,    -- bind toggle_console
  maxLines = 250,
  width = 680,
  height = 360,
})

Console.Open() / Console.Close() / Console.Toggle()
Console.IsOpen()
Console.Execute("help")
Console.Append("a line of text")
Console.Clear()
Console.Destroy()
```

`Console.Execute` routes through the command manager with a console output context.
That makes it a convenient target for buttons in your own UI:

```lua
button:On("Click", function() Console.Execute("dist 16") end)
```

## Design tips

- **Commands are UI-agnostic.** The same registry can back a chat box, a script, or a
  server console.
- **Validate early.** A schema gives players a usage message instead of a Lua error.
- **Keep cheats behind the switch.** Commands that teleport, fly or evaluate code are
  marked `cheat = true`; turn cheats off for release builds if the game is meant to be
  fair.
- **Make commands idempotent.** They are hot-reloadable, and `Register` replaces cleanly.

Next: [recipes](/guide/recipes).
