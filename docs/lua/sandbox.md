---
title: Sandbox API
description: Run untrusted or player-authored Lua inside isolated, resource-budgeted MoonSharp sandboxes.
---

# Sandbox API

`Sandbox` creates isolated, hard-sandboxed Lua virtual machines suitable for in-game
programmable blocks, custom computers, user mods, or AI scripts. Each sandbox runs inside
its own MoonSharp `Script` instance with instruction budgets, wall-clock watchdog guards,
bounded memory/logs, and explicit capability mounting.

## Managing sandboxes (`Sandbox.*`)

| Call | Returns | Notes |
|---|---|---|
| `Sandbox.Create(opts?)` | `SandboxHandle` | Creates a new isolated VM |
| `Sandbox.Get(id)` | `SandboxHandle?` | Looks up an active sandbox by ID |
| `Sandbox.Destroy(id)` | `bool` | Disposes VM and detaches entity IO hooks |
| `Sandbox.Count()` | `int` | Active sandboxes |
| `Sandbox.TickAll()` | `int` | Advances cooperative sandboxes (yielded, or with queued callbacks) by one instruction slice; returns how many stepped. Non-cooperative sandboxes run to completion/fault in a single call and are never stepped here |

### `Sandbox.Create(opts)` options

`maxLineLength` is **not** honoured by `Sandbox.Create`: the budgets it parses carry no
line-length field and unknown option keys are ignored, so per-line log clamping uses the
budget default (256 characters) — or a value restored from a saved sandbox. Do not pass it
expecting an effect.

```lua
local vm = Sandbox.Create({
  id = "pb_" .. ent:GetId(),     -- optional; auto-generated if omitted
  ownerEntityId = ent:GetId(),   -- auto-destroys sandbox when this entity is destroyed
  instructionsPerSlice = 5000,   -- AutoYieldCounter per slice
  maxInstructions = 25000,       -- max total instructions per call (0 = unlimited in coop mode)
  maxSliceMs = 15,               -- watchdog wall-clock guard per slice
  cooperative = false,           -- true: yield across ticks; false: finish in one call or fault
  maxMemoryEntries = 128,        -- key cap in sandbox `memory` store
  maxMemoryValueBytes = 4096,    -- per-value byte cap
  maxLogLines = 200,             -- ring-buffer line cap for `print()`
})
```

## `SandboxHandle` methods

| Method | Returns | Purpose |
|---|---|---|
| `vm:IsValid()` | `bool` | False after `Destroy()` or owner entity teardown |
| `vm:GetId()` | `string` | Sandbox identifier |
| `vm:GetStatus()` | `string` | `"idle"`, `"running"`, `"yielded"`, `"halted"`, or `"error"` |
| `vm:GetLastError()` | `string?` | Last compile, runtime, or budget error |
| `vm:GetSource()` | `string` | Currently loaded Lua source |
| `vm:Load(source, chunkName?)` | `ok, err?, status` | Rebuilds the VM cleanly — stale globals/locals from any previous script are dropped, while `memory` and mounted capabilities are preserved — then executes the top-level chunk |
| `vm:Call(fnName, ...)` | `ok, err?, status` | Calls a global function in the sandbox with `IOValue`-marshaled args |
| `vm:Step()` | `ok, err?, status` | Resumes a `yielded` cooperative sandbox by one slice |
| `vm:Stop()` | — | Halts any active coroutine and clears queued callbacks |
| `vm:Reset()` | — | Rebuilds VM, clears `memory`, resets clock and error state |
| `vm:GetLogs()` / `vm:ClearLogs()` | `string[]` / — | Read or clear the per-VM `print()` ring buffer |
| `vm:GetMemoryKeys()` | `string[]` | Sorted list of all keys stored via `memory.set` |
| `vm:GetMemoryValue(key)` | `any` | Marshaled value (`number`, `string`, `bool`, or nested `table`) for inspecting memory in editor tools (e.g. `GUI.DeviceEditor.CodeTerminal`) |
| `vm:ClearMemory()` | — | Clear all `memory.*` entries |
| `vm:AttachEntityIO(entityOrId)` | `bool` | Mounts the `io.*` capability and auto-dispatches `on_input` / `on_message` |
| `vm:SetCapability(name, value)` | — | Mounts a safe custom host value or bridged callback table |
| `vm:Destroy()` | `bool` | Disposes the sandbox |

## Execution safety & cooperative preemption

- **Hard isolation:** Sandboxes start from MoonSharp `Preset_HardSandbox | ErrorHandling | Math | Bit32`
  with `io`, `os`, `require`, `dofile`, `loadfile`, `load`, `loadstring`, and `debug`
  explicitly removed. Host globals (`World`, `Entities`, `FS`, `Screen`, etc.) are
  unreachable.
- **Anti-freeze watchdog:** Normal loops are bounded by `Coroutine.AutoYieldCounter`.
  Infinite loops trapped inside non-yieldable `pcall()` frames are caught by an
  `IDebugger` watchdog that throws a non-`pcall`-catchable exception, guaranteeing untrusted
  code can never freeze the engine.
- **Queued callbacks while yielded:** In cooperative mode (`cooperative = true`), if an IO
  input or channel message arrives while a script is `yielded`, the callback is placed in a
  bounded queue (max 64) and drained automatically once the active coroutine completes —
  preventing suspended work from being clobbered.

## APIs visible inside a sandbox

By default, every sandbox provides:

```lua
print(...)                    -- writes to the per-VM ring buffer
clock() -> number             -- seconds elapsed since VM creation / Reset()

memory.get(key) -> value
memory.set(key, value)        -- persists across Load() reloads; enforces entry & byte caps
memory.delete(key) -> bool
memory.clear()
memory.count() -> int         -- number of stored entries
memory.keys() -> string[]
```

After calling `vm:AttachEntityIO(entity)`, the sandbox also receives `io`:

```lua
io.read(port) -> value
io.readAll(port) -> array
io.write(port, value) -> bool
io.ports() -> { inputs = {...}, outputs = {...} }
io.subscribe(channel) -> bool
io.unsubscribe(channel) -> bool
io.publish(channel, payload?, opts?) -> bool
```

## Granting custom host capabilities

Games can expose custom domain APIs (such as radar scans, thruster controls, or display
buffers) safely with `vm:SetCapability`:

```lua
vm:SetCapability("ship", {
  getAltitude = function() return Player.y end,
  ping = function(label) return "ACK:" .. tostring(label) end,
})
```

All arguments and return values crossing between the host VM and the sandbox VM are
marshaled through immutable, cycle-free `IOValue`s so metatables and host tables can never
leak across the boundary.

Next: [Devices guide](/guide/devices) · [IO Network API](/lua/io).
