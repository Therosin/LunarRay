---
title: IO Network & Messaging
description: Typed ports, deterministic two-phase signal ticks, 3D wire overlays, channel pub/sub messaging and lib.EventManager.
---

# IO Network & Messaging

`IO` manages typed input/output ports, wires, fixed-tick signal propagation, 3D wire
overlays, and channel-based pub/sub messaging across entities.

## Ports & values

Ports can be declared in entity prefab YAML (`io.inputs` / `io.outputs`) or added at
runtime with `IO.AddPort`:

- **Types:** `boolean`, `number`, `string`, `any` (`boolean ↔ number` coerces automatically
  when connecting compatible ports).
- **Input modes:** `single` (one driver at a time; connecting a new wire replaces the old
  one) or `multi` (many wires fan in; read all values with `GetInputValues` / `io.readAll`).
- **Values (`IOValue`):** Immutable, cycle-free values supporting `nil`, `boolean`,
  `number`, `string`, and nested tables (preserving string, number, and boolean keys
  losslessly across VM boundaries).
- **Logic tick rate:** signal propagation runs on a fixed tick — `[runtime] logic_tick_hz`
  in `engine.toml` (default **20 Hz**, range 1–240). Wire/port changes commit on these
  ticks, not instantly.

Minimal runtime port setup (prefab YAML `io.inputs`/`io.outputs` is the usual alternative):

```lua
IO.AddPort(ent, "output", { name = "out", type = "boolean" })
IO.AddPort(ent, "input", { name = "in", type = "boolean", mode = "single" })
local wireId, err = IO.Connect(ent, "in", otherEnt, "out") -- src, srcPort, dst, dstPort
```

## Wiring & inspection (`IO.*`)

| Call | Returns | Notes |
|---|---|---|
| `IO.Connect(src, srcPort, dst, dstPort, actorId?)` | `wireId?, err?` | Checks `configure` access on both entities when `actorId` is provided |
| `IO.Disconnect(src, srcPort, dst, dstPort, actorId?)` | `ok, err?` | Disconnect by endpoints |
| `IO.DisconnectWire(wireId, actorId?)` | `ok, err?` | Disconnect by wire ID |
| `IO.GetPorts(entityOrId)` | `{ inputs, outputs }` | Lists port specs and current values |
| `IO.AddPort(entityOrId, dir, spec)` | — | `dir`: `"input"` or `"output"`; `spec`: `{ name, type?, mode?, default? }` |
| `IO.RemovePort(entityOrId, dir, name)` | `bool` | Removes port and detaches connected wires |
| `IO.GetWires(entityOrId)` | `{ incoming, outgoing }` | Each entry: `{ id, sourceId, sourcePort, targetId, targetPort }` |
| `IO.GetConnectedNetwork(entityOrId, actorId?)` | `{ entities, wires }` | BFS over connected graph, filtered by `inspect` access when `actorId` is set |
| `IO.GetMinDistanceToNetwork(entityIds, x, y, z)` | `number` | Shortest distance from `(x,y,z)` to any entity in the list |
| `IO.GetWireCount()` | `int` | Active wires in the world |
| `IO.GetTickCount()` | `int` | Total logic ticks executed |
| `IO.StepTick()` | `int` | Advances one deterministic 2-phase logic tick (useful in tests/scripts) |

## 3D wire overlay (`IO.WireOverlay.*`)

Renders color-coded 3D wires and port beacons in world space for the selected subset of
entities (typically driven by Lua such as `Scripts/Core/Devices/WiringTool.lua`):

| Call | Effect |
|---|---|
| `IO.WireOverlay.Show(entityIds)` | Display wires touching any listed entity |
| `IO.WireOverlay.Clear()` | Hide all overlay wires |
| `IO.WireOverlay.IsVisible()` | `-> bool` |
| `IO.WireOverlay.Contains(entityOrId)` | `-> bool` (whether entity is in the shown set) |
| `IO.WireOverlay.GetVisibleEntities()` | `-> string[]` |
| `IO.WireOverlay.SetSelectedSource(entityOrId?)` | Highlight a selected wiring source entity |
| `IO.WireOverlay.GetSelectedSource()` | `-> string?` |

## Channel pub/sub messaging

Entities (and sandboxed programmable blocks) can exchange arbitrary serializable payloads
without wiring individual data pins:

| Call | Signature |
|---|---|
| `IO.Subscribe(entityOrId, channel)` | `-> bool` |
| `IO.Unsubscribe(entityOrId, channel)` | `-> bool` |
| `IO.UnsubscribeAll(entityOrId)` | — |
| `IO.GetSubscriptions(entityOrId)` | `-> string[]` |
| `IO.Publish(sender, channel, payload?, opts?)` | `-> bool` |
| `IO.SilenceChannel(channel)` / `UnsilenceChannel(channel)` | Mute/unmute a channel globally |
| `IO.IsChannelSilenced(channel)` | `-> bool` |

`opts` for `Publish`:

```lua
IO.Publish(sender, "alerts.power", { level = 0.15 }, {
  scope = "network",    -- "network" (default) | "radius" | "global"
  range = 64,           -- used when scope == "radius"
  includeSelf = false,  -- deliver back to sender if also subscribed
})
```

Messages are queued and delivered on the next logic tick so dispatch stays deterministic and
free of re-entrant loops.

## Host-side `lib.EventManager`

For general game-side Lua pub/sub outside entity channels, LunarRay also bundles
`package/Scripts/lib/EventManager.lua`:

```lua
local EventManager = require("lib.EventManager")
local bus = EventManager.New()

local sub = bus:Subscribe("quest.completed", function(payload)
  print("Finished:", payload.id)
end, { priority = 10 })

bus:Publish("quest.completed", { id = "moon_gate" })
bus:Unsubscribe("quest.completed", sub)
```

Supports priorities, `Once`, `Silence` / `Unsilence`, error isolation, and clean
unsubscription.

Next: [Sandbox API](/lua/sandbox) · [Devices guide](/guide/devices).
