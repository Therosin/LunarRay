---
title: Devices, wiring & programmable blocks
description: Connect entities with typed IO networks, channel pub/sub messaging and isolated Lua programmable blocks.
---

# Devices, wiring & programmable blocks

LunarRay ships generic engine primitives for **typed IO networks**, **channel pub/sub
messaging**, and **isolated Lua sandboxes** — plus an optional bundled Lua device pack that
combines them into a working logic and automation playground out of the box.

::: tip 100% opt-in
The bundled devices live entirely in `package/Scripts/Core/Devices/` and
`package/Assets/Prefabs/`. Comment out `require("Core.Devices").Init()` in `Scripts/main.lua`
and your game starts with a completely clean slate while keeping the `IO.*` and `Sandbox.*`
engine APIs available.
:::

## Enabling the bundled devices pack

In `package/Scripts/main.lua`:

```lua
function OnInitAllLoaded()
  Script.LoadScriptFolder("Commands")
  require("GUI.Console").Init({ visible = false })
  require("Core.Devices").Init()
end
```

## Bundled devices

Spawn any device from the console with `spawn <prefabId>` (or `spawn list` to list all
entity prefabs):

| Prefab | Inputs | Outputs | Behaviour |
|---|---|---|---|
| `switch` | — | `out` (`boolean`) | <kbd>E</kbd> toggles on/off |
| `button` | — | `out` (`boolean`) | <kbd>E</kbd> emits a `0.5s` pulse |
| `logic_and` | `in` (`boolean`, `multi`) | `out` (`boolean`) | `true` when ≥1 wire connected and all are `true` |
| `logic_or` | `in` (`boolean`, `multi`) | `out` (`boolean`) | `true` when any connected wire is `true` |
| `logic_not` | `in` (`boolean`, `single`) | `out` (`boolean`) | Inverts `in` (wire `out → in` for a 10 Hz oscillator) |
| `logic_xor` | `in` (`boolean`, `multi`) | `out` (`boolean`) | `true` when an odd number of inputs are `true` |
| `logic_delay` | `in` (`boolean`), `delay` (`number`, default `0.5`) | `out` (`boolean`) | Delays signal transitions by `delay` seconds |
| `lamp` | `on` (`boolean`, `single`) | — | Emissive glow when `true` |
| `auto_door` | `open` (`boolean`, `single`) | `is_open` (`boolean`) | Opens and becomes non-solid (`SetSolid(false)`) when `true`; <kbd>E</kbd> toggles manually if unwired |
| `programmable_block` | `in1` (`any`), `in2` (`any`), `trigger` (`boolean`) | `out1` (`any`), `out2` (`any`) | Runs isolated player Lua; <kbd>E</kbd> opens the Code Terminal |

## Contextual wiring controls

Wiring follows a StarMade-inspired quick workflow:

| Key | Action | What happens |
|---|---|---|
| <kbd>E</kbd> | `interact` | Operate the looked-at device (flip switch, press button, open door or Code Terminal) |
| <kbd>H</kbd> | `wire_toggle` | Show or hide the 3D wire overlay for the looked-at entity's connected network (requires `inspect` permission) |
| <kbd>X</kbd> | `wire_select` | Select the looked-at entity as the wiring source (look at air to clear) |
| <kbd>Z</kbd> | `wire_connect` | Connect or disconnect the selected source to the looked-at target |

- **1-to-1 fast toggle:** If the source has one output and the target has one input, pressing
  <kbd>Z</kbd> immediately toggles the wire on/off without opening a window.
- **Multi-port picker:** If either device has multiple ports (such as `programmable_block`
  or `logic_delay`), pressing <kbd>Z</kbd> opens the **IO Port Picker** window so you can
  choose exact source and target ports.
- **Range auto-hide:** Visible wire overlays automatically clear when you walk more than
  40 metres away from the network.

You can also wire from the console:

```text
devices
wire ent_000001 out ent_000002 in
unwire ent_000001 out ent_000002 in
```

## Two-phase deterministic ticks

The IO network advances at a fixed rate (`[runtime].logic_tick_hz`, default **20 Hz**)
using a two-phase latch:

1. **Snapshot phase:** Every wire reads its source output from the previous tick and stages
   it onto the target input (coercing `boolean ↔ number` automatically when needed).
2. **Commit & notify phase:** Staged inputs become live and `on_input_changed` fires once
   per changed port.

Because outputs written during tick *N* are read on tick *N + 1*, feedback loops (like a
`logic_not` wired to itself) oscillate cleanly at half the logic tick rate instead of
recursing infinitely.

## Channel-based pub/sub messaging

Wires carry typed port values (`boolean`, `number`, `string`, or cycle-free tables). When
devices need richer broadcast events — telemetry, alarms, or station-wide commands — they
can publish and subscribe to named **channels**:

There are **two different Lua surfaces** for this, and they do not mix. Use the one
that matches where your code runs:

### A. Prefab scripts (host Lua, `IO.*` + `on_message(ctx)`)

Entity prefab scripts run in the host VM. They subscribe/publish with the capitalised
`IO.Subscribe` / `IO.Publish` functions (first argument is the sending/receiving
entity), and delivery arrives as a single `ctx` argument carrying `ctx.Channel`,
`ctx.Payload`, and `ctx.SenderId`:

```lua
-- Scripts/Devices/Prefabs/Airlock.lua (illustrative location)
function on_spawn(ctx)
  IO.Subscribe(ctx.entity, "airlock.status")
end

function on_message(ctx)
  print(ctx.Channel, ctx.Payload.state, "from", ctx.SenderId)
end

-- Somewhere an entity seals the airlock (e.g. in on_input_changed / on_interact):
-- IO.Publish(ctx.entity, "airlock.status", { state = "sealed", pressure = 101.3 }, { scope = "network" })
```

Mapping an `on_message` handler under `script.events` in the prefab YAML is what
opts the prefab into delivery.

### B. Programmable-block programs (isolated sandbox, lowercase `io.*`)

Code typed into a **programmable block** runs in the hard-sandboxed VM described
below, where only lowercase `io.*` exists and `on_message` takes three separate
arguments `(channel, payload, sender)`:

```lua
-- Inside a programmable_block program (Code Terminal)
io.subscribe("airlock.status")

function on_message(channel, payload, sender)
  print(channel, payload.state, "from", sender)
end

io.publish("airlock.status", { state = "sealed", pressure = 101.3 }, { scope = "network" })
```

::: warning Do not mix the two
`io.subscribe` does not exist in prefab scripts, and `IO.Subscribe` does not exist
inside a programmable block. Likewise, writing `function on_message(channel, payload,
sender)` in a prefab script leaves the extra parameters `nil` — prefab delivery
passes one `ctx` table. Pick the surface that matches your runtime.
:::

How to verify: wire a `switch` to a programmable block, subscribe the block to a
channel, publish from the other side, and watch the block's log line appear on the
next logic tick.

Supported scopes:

| Scope | Reaches |
|---|---|
| `"network"` (default) | Entities reachable over the connected IO wire graph |
| `"radius"` | Subscribed entities within `range` metres |
| `"global"` | All subscribed entities in the world |

## Fiber-optic 3D wire overlay

When wires are visible (<kbd>H</kbd>), `WireOverlayRenderer` renders tangent-aligned port plugs
and a multi-layered 3D fiber-optic cable (dark outer cladding + illuminated inner core + subtle
halo) whose visual behaviour encodes live signal activity at a capped half-logic-tick cadence:

| Signal / State | Core Appearance | Animation |
|---|---|---|
| Connected, idle / `false` | Dim neutral fiber | None |
| Constant `true` boolean | Illuminated cyan core | Gentle travelling wave |
| Constant numerical value | Illuminated amber core | Gentle travelling wave |
| Changing number / logic pulse | Bright amber/cyan pulse | Directional packets scaled by burst activity |
| String / table data | Violet core | Distinct travelling packets |
| Disconnected / invalid | Dim / red-amber indicator | Pulsing warning highlight |

All glow is local to the cable geometry (zero dynamic scene lights per wire). Device prefabs
also support idle ↔ active atlas tile swaps (`tile` vs. `activeTile` in `SM0201/t001.png` or
custom sheets) whenever `SetEmissive(true/false)` changes state.

## Programmable blocks & the Code Terminal

Aim at a `programmable_block` and press <kbd>E</kbd> (requires `program` permission) to
open the **Code Terminal** window:

- **Resizable layout:** Drag the window corner to grow or shrink the multi-line Lua editor
  (`LunarUI.TextArea` with `flexGrow = 1`, cursor navigation, `Tab` indent, mouse-wheel scroll,
  and `Ctrl+C` / `Ctrl+V` clipboard support).
- **Live Memory Inspector:** The right-hand column lists every key stored via `memory.set(...)`;
  click any key to inspect its scalar or nested table/array value pretty-printed with `lib.Inspect`.
- Click **Save & Compile** to reload the isolated VM without losing `memory` entries.
- Click **Run `main()`** (or pulse the `trigger` input port) to invoke `main()`.
- Inspect live port values, output logs, and clear memory (**Reset Mem**) directly in the window.

Inside a programmable block, scripts run in a **hard-sandboxed MoonSharp VM** with no
access to host globals (`World`, `Entities`, `FS`, `os`, `io`, `require`, `debug`). Only
safe capabilities are mounted:

- `io.read(port)`, `io.readAll(port)`, `io.write(port, value)`, `io.ports()`
- `io.subscribe(ch)`, `io.unsubscribe(ch)`, `io.publish(ch, payload, opts?)`
- `memory.get(key)`, `memory.set(key, value)`, `memory.delete(key)`, `memory.clear()`, `memory.keys()`
- `print(...)`, `clock()`, plus standard safe Lua (`math`, `string`, `table`, `bit32`, `pcall`)

Runaway loops (including infinite loops wrapped in `pcall()`) are halted automatically by
instruction-slice and watchdog budgets and reported cleanly in the block's log without
stalling the host game.

Next: [IO Network API](/lua/io) · [Sandbox API](/lua/sandbox) · [Entities API](/lua/entities).
