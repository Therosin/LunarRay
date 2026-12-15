---
title: State, tokens & conditions
description: Persistent GameKeys, reference-counted lease tokens, and sampled condition observers.
---

# State, tokens & conditions

Three small systems cover most shared-state problems:

| Need | Use |
|---|---|
| A persistent named value with lifecycle | **GameKeys** |
| "Is any system using this right now?" | **Tokens** |
| React to a boolean crossing true/false | **Conditions** |

## GameKeys

A `GameKey` is a named, persistent value. Keys survive hot reloads, are shared by name,
and can be permanently spent.

```lua
local key = GameKeys.Create("boss_defeated", false,
  { description = "Set once the moon boss falls" })

key:SetValue(true)
print(key:GetValue())     -- true
print(key:GetState())     -- "normal"
```

### Creating and finding

| Call | Returns |
|---|---|
| `GameKeys.Create(name, initialValue?, opts?)` | A key handle (existing key returned untouched) |
| `GameKeys.Get(name)` | Handle or `nil` |
| `GameKeys.GetById(id)` | Handle or `nil` |
| `GameKeys.Has(name)` | bool |
| `GameKeys.List()` | Array of snapshots |

`opts` is a description string or `{ description = "..." }`.

`Create` is **idempotent**: it never overwrites an existing value or revives a spent key.
That makes it safe to call at the top of a script that may reload.

Values may be primitives or tables. They are deep-cloned on read/write, so holding a
table does not let you mutate the key's stored copy.

### Key methods

| Method | Returns | Notes |
|---|---|---|
| `:GetId()` | string | Stable 16-char FNV-1a id |
| `:GetName()` | string | Normalised name |
| `:GetDescription()` | string | |
| `:GetState()` | `"normal"`, `"burned"`, `"consumed"` | |
| `:IsNormal()` | bool | Mutable and readable |
| `:IsBurned()` | bool | Permanently frozen, readable |
| `:IsConsumed()` | bool | Permanently spent, value scrubbed |
| `:IsReserved()` | bool | A transition callback is running |
| `:GetValue()` | value or `nil` | `nil` when consumed |
| `:SetValue(v)` | `true` or `(false, error)` | Fails on terminal keys |
| `:Burn(callback?)` | `(true, result?)` or `(false, error)` | Freeze value |
| `:Consume(callback?)` | `(true, payload)` or `(false, error)` | Spend value |
| `:OnChanged(fn(new, old, key))` | unsubscribe | Fires on successful writes |
| `:OnBurned(fn(value, key))` | unsubscribe | |
| `:OnConsumed(fn(key))` | unsubscribe | |

### Burn vs. consume

- **Burn** — the key becomes immutable but its value stays readable. Use for facts:
  "the seal was broken".
- **Consume** — the value is destroyed and unreadable. Use for resources or one-time
  rewards: "a golden key".

```lua
local golden = GameKeys.Create("golden_key", { id = "moon" })

local ok, payload = golden:Consume()
if ok then
  print("Spent a key from the " .. payload.id .. " set")
else
  print("Could not spend: " .. payload)  -- (false, error) form
end
```

Both transitions are atomic. While a callback runs the key is **reserved**, so recursive
or concurrent attempts fail rather than corrupting state. If the callback throws, the
key stays normal.

```lua
local ok, result = golden:Consume(function(value)
  return value.id        -- ran with the key reserved
end)
```

::: warning SetValue returns a tuple on failure
Lua treats `(false, "reason")` as two values. Use `local ok, err = key:SetValue(v)`
when you need the reason; `if key:SetValue(v) then` tests only the first.
:::

## Tokens

A `LeaseToken` is a named, reference-counted claim. Any number of systems can hold it;
it is active while at least one claim exists.

```lua
local modal = Tokens.Create("my_modal", { description = "Modal dialog" })
local release = modal:Acquire({ owner = "Inventory", reason = "open" })

print(modal:IsActive())  -- true
print(modal:GetCount())  -- 1

release()                -- idempotent
print(modal:IsActive())  -- false
```

### Registry

| Call | Returns |
|---|---|
| `Tokens.Create(name, opts?)` | Handle; **hot-reload safe** (same token returned) |
| `Tokens.Get(name)` | Handle or `nil` |
| `Tokens.Has(name)` | bool |
| `Tokens.List()` | Array of `{ name, description, active, count }` |

### Token methods

| Method | Returns | Notes |
|---|---|---|
| `name`, `description` | fields | |
| `:IsActive()` | bool | At least one claim |
| `:GetCount()` | int | Number of claims |
| `:Acquire(opts?)` | `release()` | opts: reason string or `{ owner, reason }` |
| `:Use(fn, ...)` | fn's result | Holds a claim for the duration; releases even on error |
| `:GetClaims()` | array | `{ id, owner, reason }` |
| `:ReleaseAll()` | — | Releases every claim |
| `:OnAcquire(fn)` | unsubscribe | 0→1 |
| `:OnRelease(fn)` | unsubscribe | 1→0 |
| `:OnChanged(fn(active, count))` | unsubscribe | Any change |

### Why tokens instead of booleans

The console, a text field, Alt-hold and your own window can all need the cursor at the
same time. With a boolean, whoever closes last unlocks it while someone else still needs
it. With tokens, the gate stays active until the last claim is released.

Gates:

```lua
Screen.Cursor.BindToken(token)
Input.Suppress.BindToken(token)
```

See [Input § suppression](/lua/input#suppression-and-cursor-gates).

## Conditions

A `ConditionObserver` samples named boolean predicates on an interval and turns changes
into events.

```lua
Conditions.Observe("in_water", function()
  return Player.is_in_fluid
end)

Conditions.On("in_water:Enter", function() print("splash") end)
Conditions.On("in_water:Exit",  function() print("surface") end)
```

### Events

| Event | Fires |
|---|---|
| `name:Enter` | false → true |
| `name:Exit` | true → false |
| `name` | Every evaluation where the value is true (after the first) |

Sampling is **not** per-frame by default: 250 ms. A shorter pulse can be missed. Lower
the interval for precise reactions:

```lua
Conditions.SetInterval(100)   -- ms
print(Conditions.GetInterval())
```

### API

| Call | Meaning |
|---|---|
| `Conditions.Observe(name, predicate)` | Define or replace; keeps handlers, resets history |
| `Conditions.On(event, fn)` | Subscribe; returns unsubscribe |
| `Conditions.Once(event, fn)` | Subscribe for one call |
| `Conditions.Remove(name)` | Remove definition; subscriptions remain |
| `Conditions.Is(name)` | Last sampled value (never evaluates) |
| `Conditions.Has(name)` | Is it defined? |
| `Conditions.Changed(name)` | Did the last evaluation change? |
| `Conditions.Reset(name)` | Forget history without firing `Exit` |
| `Conditions.EvaluateNow(name)` | Sample immediately |
| `Conditions.HandlerCount(event)` | Subscriptions on an event |
| `Conditions.Snapshot()` | Table of name → last value |
| `Conditions.Clear()` | Remove all definitions and handlers |
| `Conditions.Count()` | Number of definitions |

### Dedicated observers

Create an observer with its own cadence. The host advances it every frame
automatically; dispose it when done.

```lua
local fast = Conditions.Create(50)
fast:Observe("burning", function() return Player.fluid_damage > 0 end)
fast:On("burning:Enter", function() print("That hurts.") end)

-- later
fast:Dispose()
```

The handle exposes the same calls as `Conditions.*` but for its own observer:
`Observe`, `On`, `Once`, `Remove`, `Is`, `Has`, `Changed`, `Reset`, `Clear`,
`EvaluateNow`, `HandlerCount`, `Snapshot`, `Advance` — plus two **properties**,
not methods (`core/ConditionObserver.cs:395-401`): `IntervalMs` is a read/write
property (assign `fast.IntervalMs = 50`, don't call it) and `Count` is a
read-only property (`fast.Count`, the number of defined conditions). Note the
global `Conditions.Count()` / `Conditions.GetInterval()` remain ordinary
functions; only the dedicated-observer handle uses properties.

### Semantics worth knowing

- Predicates are called on the main thread.
- A predicate that throws is treated as "no change"; the last value is kept.
- Handlers that throw are isolated; other handlers still run.
- A handler may add/remove conditions during dispatch.
- Definitions keep insertion order.

### Composing predicates

`Scripts/lib/Predicates.lua` provides `all`, `any`, `never` and `state`:

```lua
local P = require("lib.Predicates")

Conditions.Observe("lava_bath", P.all(
  function() return Player.is_in_fluid end,
  function() return Player.fluid_damage > 0 end
))
```

## Choosing the right tool

| You want… | Use |
|---|---|
| A flag/score/reward that persists across reloads | `GameKeys` |
| A one-time reward or key | `GameKeys` + `Consume` |
| A permanent fact | `GameKeys` + `Burn` |
| "Is this UI open in any system?" | `Tokens` + a gate |
| "Has the player left the ground?" | `Conditions` |
| Per-frame precision | `Tasks.on_frame` or a draw hook |
