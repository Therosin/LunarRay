---
title: Commands
description: The Command descriptor, the manager, argument parsing and the Console facade.
---

# Commands

This page is the API reference. For a walkthrough, see
[The console & commands](/guide/console).

## How commands load

The bundled commands in `Scripts/Commands/*.lua` are **loaded, not required**:
`Scripts/main.lua` runs `Script.LoadScriptFolder("Commands")` inside
`OnInitAllLoaded()` (main.lua:71) and logs the count. Each file registers
itself with `Manager.Register(...)` at load time. To add a command, drop a
`.lua` file in `Scripts/Commands/` that registers on load — no edit to
`main.lua` needed.

Reloading: `Script.ReloadScript(path)` / `Script.LoadScriptFolder(path)` re-run
files (see [Files](/lua/files#loading-lua)); the sample game also ships a
`reload` command (`Scripts/Commands/Reload.lua`). After editing a command
file, reload the folder or restart so the new descriptor replaces the old one
(`Manager.Register` replaces an existing name).

## Command

```lua
local Command = require("Core.Command")

local cmd = Command {
  name = "ping",
  aliases = { "p" },
  summary = "Check that commands work",
  usage = "ping [times]",
  help = "Usage: ping [times]\nPrints a message.",
  cheat = false,
  hidden = false,
  schema = { args = { [1] = { name = "times", kind = "number" } } },
  meta = {},
  run = function(ctx, args)
    ctx:Print("pong")
  end,
}
```

| Field | Type | Required | Notes |
|---|---|---|---|
| `name` | string | yes | Lower-cased and trimmed |
| `run` | function | yes | Also `execute` or `handler` |
| `aliases` | array | no | Lower-cased; collisions are warned and ignored |
| `summary` | string | no | Shown in `help` |
| `usage` | string | no | Defaults to the name |
| `help` | string \| function(topic) | no | Detailed help |
| `cheat` | bool | no | Requires cheats enabled |
| `hidden` | bool | no | Excluded from `help` |
| `schema` | table | no | ParseArgs validation |
| `meta` | table | no | Free-form data for your tooling |

`cmd:GetHelp(topic)`, `cmd:Validate(args)` and `tostring(cmd)` are available.

## Manager

```lua
local Manager = require("Core.Command.Manager")
```

| Call | Returns | Notes |
|---|---|---|
| `Manager.Register(cmd, opts?)` | cmd | Replaces an existing name and cleans aliases |
| `Manager.Unregister(nameOrAlias)` | bool | |
| `Manager.Find(nameOrAlias)` | cmd, opts | |
| `Manager.List(includeHidden?)` | array | Sorted by name |
| `Manager.Clear()` | — | |
| `Manager.Execute(line, ctx?)` | ok, resultOrError | Strips a leading `/` or `!` |
| `Manager.SetCheatsEnabled(bool)` | — | Default enabled |
| `Manager.GetCheatsEnabled()` | bool | |

`ctx` defaults to one that prints to the engine log. The console passes its own context
so output appears in the window.

Execution steps:

1. Trim and strip `/` or `!`.
2. Split the command name and the rest.
3. Resolve aliases; unknown commands call `ctx:Error`.
4. Enforce the cheats switch.
5. Parse the rest with ParseArgs.
6. Validate against `schema`.
7. `pcall(cmd.run, ctx, args)`; errors become `ctx:Error`.

## ParseArgs

```lua
local ParseArgs = require("lib.ParseArgs")
local args = ParseArgs.parseArgs('+fast -debug --mode="night fall" "two words" 42')
```

| Input | Result |
|---|---|
| bare tokens | `args:getArg(1..n)` |
| `+flag` | `args:getFlag("flag")` → true |
| `-flag` | `args:getFlag("flag")` → false |
| `--key=value` | `args:getParam("key")` |
| quoted text | one argument, spaces preserved |
| `args.raw` | the untrimmed remainder |

Methods: `getArg(i, default)`, `getFlag(name, default)`, `getParam(key, default)`,
`hasFlag(name)`, `hasParam(key)`, `validate(schema)`.

Schema:

```lua
{
  args = {
    [1] = { name = "radius", kind = "number", required = true },
  },
  kvargs = {
    mode = { kind = "string", required = false },
  },
  flags = {
    fast = { required = false },
  },
}
```

Validation messages are printed by the manager with the command's `usage`.

## Console

```lua
local Console = require("GUI.Console")
```

| Call | Notes |
|---|---|
| `Console.Init(opts?)` | Build and register the window |
| `Console.Open()` / `Close()` / `Toggle()` | Visibility + cursor lease |
| `Console.IsOpen()` | bool |
| `Console.Execute(line)` | Runs through the manager with console output |
| `Console.Append(text)` | Append a line to the log box |
| `Console.Clear()` | Clear the log box |
| `Console.Destroy()` | Unregister, destroy, release the token |
| `Console.GetToken()` | The console's lease token |

`Init` options:

| Option | Default | Meaning |
|---|---|---|
| `visible` | `false` | Start open |
| `bindKey` | `true` | Bind `toggle_console` |
| `maxLines` | `250` | Log history |
| `width` | `680` | Window width (clamped to screen) |
| `height` | `360` | Window height (clamped to screen) |

## Context

Handlers receive an output context:

| Member | Meaning |
|---|---|
| `ctx:Print(msg)` | Normal line |
| `ctx:Warn(msg)` | Warning |
| `ctx:Error(msg)` | Error |
| `ctx:Clear()` | Clear output |
| `ctx.source` | `"console"` or `"script"` |
| `ctx.command`, `ctx.opts` | Set by the manager before `run` |

## Example: validated command

```lua
local Command = require("Core.Command")
local Manager = require("Core.Command.Manager")

Manager.Register(Command {
  name = "fog",
  summary = "Tint the world and report the result",
  usage = "fog <r> <g> <b>",
  schema = {
    args = {
      [1] = { name = "r", kind = "number", required = true },
      [2] = { name = "g", kind = "number", required = true },
      [3] = { name = "b", kind = "number", required = true },
    },
  },
  run = function(ctx, args)
    local r = tonumber(args:getArg(1))
    local g = tonumber(args:getArg(2))
    local b = tonumber(args:getArg(3))
    World.SetMaterialTint("grass", r, g, b)
    ctx:Print(("Tinted grass %d,%d,%d"):format(r, g, b))
  end,
})
```
