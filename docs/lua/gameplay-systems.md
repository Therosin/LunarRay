---
title: Gameplay systems (Core.*)
description: The bundled authority-first Lua gameplay modules — Session, Stats, Vitals, StatusEffects, Stamina, Interaction, Harvesting, Crafting, Containers, Loot, Items, Inventory, Engineering and Fieldwork — with signatures and the game.* event list.
---

# Gameplay systems (`Core.*`)

The sample game ships a set of composable Lua modules under `Scripts/Core/`.
They are **authority-first**: the same code runs in standalone singleplayer and
on the dedicated server, so gameplay state (inventory, XP, damage, crafting)
has one implementation and one source of truth. This page is the scannable
reference; [Progression](./progression) and [PlayerData](./playerdata) go
deeper on their topics.

## How they load

Standalone: `Scripts/main.lua` requires each module and calls its `Init()` from
`OnInitAllLoaded()` (after world, entities and IO are ready), and the matching
`Shutdown()`/`Destroy()` from `OnWorldUnloading()`.

Dedicated server: `Scripts/Server/main.lua` does the same on `world.ready`, and
grants starter gear on `player.joined`. The server entry point deliberately
loads the identical Core set (plus `Core.Build.GridBuilder`) so authority and
singleplayer share the implementation.

```lua
local Session = require("Core.Session")
local Stats = require("Core.Stats")
-- ...
Session.Init()
Stats.Init()
-- ...
Session.RequestInitialSync()  -- standalone main.lua: after inits, in MP acquires identity
```

## The actorId convention

Almost every mutating call is **actor-scoped**: the first argument is an
`actorId` string identifying the player (e.g. `"player:Player01"` on the local
client; server-assigned IDs in multiplayer).

- Get the local player's ID with `Session.GetLocalActorId()`.
- Normalise/compare IDs with `Session.NormalizeActorId(id)` (trims and
  upper-cases via `PlayerData.NormalizeActorId`) and `Session.SameActor(a, b)`.
- On the server, derive the actor from the authenticated sender — never trust a
  client-supplied actorId. `ctx.actorId` on `game.*`/session events is already
  resolved for you.
- Automated jobs with no actor cannot earn XP or pass level gates
  (`Progression.Award` returns `false, "requires an actor"`).

## Authority: standalone vs dedicated

`Session.IsAuthoritative()` is `true` in standalone **and** on the dedicated
server, and `false` on a connected client. Authority-only operations check it:
e.g. `Progression.Award` returns `false, "not authoritative"` on a client.

| Context | Standalone host | Dedicated server | Remote client |
|---|---|---|---|
| `IsAuthoritative()` | true | true | false |
| `IsStandalone()` | true | false | false |
| `IsServer()` | false | true | false |
| `IsClient()` | false | false | true |
| `IsDedicated()` | false | true | false |

Client-side, the same modules mostly hold a synced snapshot (fed by
`game.*` events and `Stats` sync) and drive UI; writes that matter are
requested over channels and applied by the authority.

## Module reference

All signatures below are verbatim from `Scripts/Core/*.lua`. `Init`/`Shutdown`
pairs exist on nearly every module; register custom definitions **after**
`Init` (defaults are registered inside `Init`).

### Core.Session — identity, channels, events

| Call | Notes |
|---|---|
| `IsStandalone() / IsServer() / IsClient() / IsDedicated() / IsAuthoritative()` | Context predicates (table above) |
| `GetLocalActorId() / SetLocalActorId(actorId)` | Local identity (default `"player:Player01"`) |
| `NormalizeActorId(actorId)` / `SameActor(a, b)` | Canonicalisation / comparison |
| `GetSenderActorId(peerId)` | Authenticated actor for a network peer (local ID standalone) |
| `GetPeerForActor(actorId)` | Peer for an actor (`nil` standalone) |
| `GetServerPlayer(actorId)` | Server player handle, or `nil` |
| `IsWithinReach(actorId, entityId, maxRange)` | `true` or `false, reason` (Session.lua:138) |
| `OpenChannel(name, owner)` | Thin JSON adapter over `Net.Channel`; `nil` standalone |
| `Init() / Shutdown()` | Lifecycle |
| `RequestInitialSync(callback?)` | Acquire authoritative identity + snapshots in MP |
| `On(eventName, handler, owner) -> id` / `Off(id)` / `ClearOwner(owner)` | Event subscriptions with teardown |
| `Dispatch(eventName, ctx, decision)` | Fire a `game.*` event; handlers may veto via `decision` |

### Core.Stats — persisted actor stats

Stats are **actor-first**: `Stats.Get(actorId, name)`, never a global table.

| Call | Notes |
|---|---|
| `RegisterStat(spec)` / `GetDef(name)` / `GetDefs()` / `RegisterDefaults()` | Stat definitions |
| `EnsureDefaults(actorId, defaults?)` | Seed an actor's base values |
| `GetBase(actorId, name)` / `SetBase(actorId, name, value)` / `AddBase(actorId, name, delta)` | Base values (XP lives here as `xp:<track>`) |
| `ReplaceModifiers(actorId, sourceId, values)` | Replace one source's flat modifiers (reconciled by Progression/equipment) |
| `SetModifier(actorId, sourceId, statName, delta)` | One flat modifier |
| `SetMultiplier(actorId, sourceId, statName, multiplier)` | One multiplier |
| `RemoveSource(actorId, sourceId)` | Drop all of a source's modifiers/multipliers |
| `Get(actorId, name)` / `GetAll(actorId)` | Effective value(s): base + modifiers, then multipliers |

Emits `game.stats.changed`. Equipment modifiers never count toward XP/level
gates (gates read the base value).

### Core.Vitals — health-style pools

| Call | Notes |
|---|---|
| `RegisterPool(spec)` / `RegisterDamageType(spec)` / `RegisterDefaults()` | Definitions |
| `GetMax(actorId, poolId)` / `Get(actorId, poolId)` / `IsDead(actorId)` / `GetSnapshot(actorId)` | Reads |
| `Set(actorId, poolId, value)` / `Modify(actorId, poolId, delta)` | Raw writes |
| `Damage(actorId, amount, opts?)` / `Heal(actorId, amount, opts?)` | Cancellable via `game.vitals.before_damage` / `before_heal`; `opts` may carry `source`, `damageType`, etc. |
| `SetSpawnPoint(actorId, pos)` / `GetSpawnPoint(actorId)` | Respawn anchor |
| `Respawn(actorId, opts?, callback?)` | Cancellable via `game.vitals.before_respawn` |

### Core.StatusEffects — buffs/debuffs with stacks

| Call | Notes |
|---|---|
| `Register(spec)` / `GetDefinition(effectId)` | Definitions (duration, stacking, stat modifiers, tags) |
| `Apply(actorId, effectId, opts?)` | Cancellable via `game.status.before_apply` |
| `Remove(actorId, effectId, reason?)` / `ClearByTag(actorId, tag, reason?)` / `ClearOnDeath(actorId)` | Removal |
| `Has(actorId, effectId)` / `GetStacks(actorId, effectId)` / `GetActive(actorId)` | Reads |

### Core.Stamina — bridge to the controller

| Call | Notes |
|---|---|
| `Init() / Shutdown()` | Lifecycle |
| `Sync()` | Push current stat values to the player node via `ConfigureResources(maxStamina, staminaRegen, moveScale, jumpScale)` |
| `Refill(actorId)` | Restore stamina to max through the player handle |

The engine player fields are the source of truth at runtime:
`Player.stamina`, `Player.stamina_max`, `Player.stamina_regen`,
`Player:GetStamina()`, `Player:RefillStamina()`,
`Player:ConfigureResources(...)` (and `GetStamina`/`GetMaxStamina`/
`RefillStamina`/`ConfigureResources` on `ServerPlayerHandle`).

### Core.Interaction — E-to-use targets

| Call | Notes |
|---|---|
| `Register(targetId, spec)` / `RegisterPrefab(prefabId, spec)` / `Unregister(targetId)` | Prompt label, `accessAction`, `onInteract` |
| `GetPrompt(targetId)` | Prompt spec for a target |
| `TryInteract(actorId, targetId, ctx?)` | Authority-checked interact; cancellable via `game.interaction.before` |

### Core.Harvesting — timed extraction

| Call | Notes |
|---|---|
| `RegisterTarget(targetId, spec)` / `GetTarget(targetId)` | Spec: `condition`, `requiredToolTag`, `minToolTier`, `lootTable`/`drops`, timings |
| `CanHarvest(actorId, targetId, toolItemId?)` | Gate check (condition + tool) |
| `Harvest(actorId, targetId, opts?)` | Instant harvest; cancellable via `game.harvest.before` |
| `StartProgress(actorId, targetId, opts?)` / `AdvanceProgress(actorId, dt)` / `CancelProgress(actorId)` | Timed (hold) harvesting |
| `RegisterDefaults()` | Called by both entry points |

### Core.Crafting — recipes, stations, queues

Recipe spec (`Crafting.RegisterRecipe`, Crafting.lua:174): `id` and non-empty
`inputs`/`outputs` (`{ { id=, count= }, … }`) are required; optional `name`,
`category`, `stationTag`, `useBuildSpeed`, `craftTime`, and
`condition` (a function like `Progression.Requires(...)` returns).

| Call | Notes |
|---|---|
| `RegisterStation(entityOrPrefabId, stationTag, opts?)` | `opts`: `{ range? (default 6), accessAction?, isPrefab? }` — pass `isPrefab = true` for a prefab ID |
| `ResolveStationTag(actorId, stationEntityId)` | Tag + reach/access check against the authority |
| `RegisterRecipe(spec)` / `GetRecipe(id)` / `GetAllRecipes(stationTag?)` | Definitions; `stationTag` recipes only craft at that station |
| `CanCraft(recipeId, inputContainerId, opts?)` | Checks inputs, station tag (`opts.stationTag`), and `condition` |
| `Craft(recipeId, inputContainerId, outputContainerId, opts?)` | Instant or queued craft |
| `RequestCraft(recipeId, stationOpts, callback?)` | Client request path; authority validates |
| `CancelJob(queueId, jobIndex)` / `GetQueue(queueId)` | Timed-job queue |
| `Tick(dt)` | Advances queues (engine-driven) |

Events: `game.craft.before` (cancellable), `game.craft.queued`,
`game.craft.completed`, `game.craft.cancelled`.

### Core.Containers — slot storage

| Call | Notes |
|---|---|
| `Open(containerId, opts?)` / `Get(containerId)` / `LoadedIds()` | Open/read a container |
| `GetCapacity(containerId)` / `GetSlots(containerId)` / `GetSlot(containerId, index)` / `SnapshotSlots(containerId)` | Slot reads |
| `Count(containerId, itemId)` / `CountByTag(containerId, tag)` / `Has(containerId, itemId, amount?)` | Queries |
| `Add(containerId, itemId, amount, opts?)` / `AddExact(containerId, itemsList, opts?)` / `Remove(containerId, itemId, amount)` / `RemoveByTag(containerId, tag, amount)` | Mutations |
| `MoveSlot(fromId, fromIndex, toId, toIndex, amount?, actorId?)` / `Transfer(fromId, toId, itemId, amount, actorId?, opts?)` | Moves; `game.container.before_transfer` is cancellable |
| `Watch(containerId, callback)` / `Unwatch(containerId)` | Change notifications |
| `PlanRemoval(containerId, requirements)` / `CommitPlan(containerId, plan, opts?)` | Two-phase consume used by Fieldwork deploy (roll back on failure) |
| `Publish(containerId)` / `RestoreSlots(containerId, snap, notify?)` | Sync/restore helpers |

Emits `game.container.changed` and `game.container.transferred`.

### Core.Loot — loot tables

| Call | Notes |
|---|---|
| `RegisterTable(id, spec)` / `GetTable(id)` | Table definitions |
| `Roll(tableId, ctx?, rng?)` | Compute-only roll: returns drops sorted by id as `{ id, count }`; deposits nothing and emits no event |
| `GrantToContainer(containerId, tableId, ctx?, rng?)` | Authority-only: rolls, then deposits each drop via `Containers.Add`. Returns one `{ id, count = added, overflow }` entry per drop — insertion may be partial, so `count` can be less than rolled and the uninserted remainder is reported as `overflow` (not deposited, not retried). Emits `game.loot.granted` (`containerId`, `tableId`, `actorId` from `ctx`, `drops` = the returned entries) when the roll produced at least one drop. Non-authoritative calls return `{}, "not authoritative"` without rolling, depositing or emitting |

### Core.Items — item definitions

| Call | Notes |
|---|---|
| `Register(spec)` / `Unregister(id)` / `Get(id)` / `GetAll()` / `Clear()` | Catalog |
| `HasTag(id, tag)` / `FindByTag(tag)` | Tag queries |
| `RegisterDefaults()` | Built-in items (wrench etc.) |

Item specs carry `id`, `name`, `shortLabel`, `maxStack`, `description`, `tags`,
`toolTags`/`toolTier`, `icon`, and an optional `onUse(actorId, ctx)` — see
`Items.RegisterDefaults` for the shipped set.

### Core.Inventory — per-actor storage & equipment

Actor-scoped wrapper over `Core.Containers` plus equipment reconciliation:

| Call | Notes |
|---|---|
| `EnsureActor(actorId, capacity?)` / `GetContainerId(actorId)` | Per-actor container |
| `GrantStarterGear(actorId)` | Granted on server join (`Server/main.lua`) and standalone init |
| `Add(actorId, itemId, amount, opts?)` / `Remove(actorId, itemId, amount)` / `Count(actorId, itemId)` / `Has(actorId, itemId, amount?)` | Stack ops |
| `HasAll(actorId, costMap)` / `ConsumeAll(actorId, costMap)` | Crafting-style multi-item checks |
| `GetSlots(actorId)` / `GetAll(actorId)` / `GetWeight(actorId)` | Reads |
| `Transfer(fromActor, toActor, itemId, amount)` | Actor-to-actor move |
| `Equip(actorId, slot, itemId)` / `Unequip(actorId, slot)` / `GetEquipped(actorId, slot)` / `GetEquipment(actorId)` | Equipment slots; applies `Items` stat modifiers, emits `game.inventory.equipment_changed` |
| `UseItem(actorId, itemId, ctx?)` | Runs the item's `onUse`; emits `game.inventory.item_used` / `use_failed` |
| `ReconcileEquipment(actorId, reapplyStats?)` | Re-apply equipment stats after changes |

### Core.Hotbar — 9-slot quick bar (actor-scoped)

`GetSlots/GetSlot/SetSlot/ClearSlot(actorId, …)`,
`GetActiveIndex/GetActiveItemId(actorId)`, `Select(actorId, index)`,
`Cycle(actorId, delta)`, `EnsureDefaults(actorId, defaultItems)`,
`Hotbar.OnChanged(fn)` — see also `Core.HotbarSystem`, the shared arbiter
screens use to serialise hotbar ownership.

### Core.Progression, Core.Engineering, Core.Fieldwork

Covered in depth on the [Progression page](./progression). In short:
`Progression.RegisterTrack/Get/Requires/Award/Reconcile` (authority-only
awards) — `Core.Engineering` registers the `engineering` track
(thresholds 20/50/100, `+5 build_speed` per level) and gates its recipes with
level conditions; `Core.Fieldwork` grants the field kit and wires the copper
seam / workbench / supply chest loop used in the progression tutorial.

## Built-in `game.*` events

Verified by grepping `package/Scripts` for `"game.` (32 distinct names).
Subscribe with `Session.On(name, handler, owner)`; `before_*` events are
cancellable — set `ctx.cancel = true` (and optionally `ctx.reason`) from a
handler to veto.

| Area | Events |
|---|---|
| Build | `game.build.before_remove` |
| Container | `game.container.before_transfer`, `game.container.changed`, `game.container.transferred` |
| Crafting | `game.craft.before`, `game.craft.queued`, `game.craft.completed`, `game.craft.cancelled` |
| Harvesting | `game.harvest.before`, `game.harvest.completed` |
| Interaction | `game.interaction.before`, `game.interaction.completed` |
| Inventory | `game.inventory.equipment_changed`, `game.inventory.item_used`, `game.inventory.use_failed` |
| Loot | `game.loot.granted` (emitted by `Loot.GrantToContainer`, not `Loot.Roll`) |
| Progression | `game.progression.level_up` |
| Session | `game.session.ready`, `game.session.client_sync` |
| Stats | `game.stats.changed` |
| Status | `game.status.before_apply`, `game.status.applied`, `game.status.removed`, `game.status.changed` |
| Vitals | `game.vitals.before_damage`, `game.vitals.damaged`, `game.vitals.healed`, `game.vitals.changed`, `game.vitals.died`, `game.vitals.before_heal`, `game.vitals.before_respawn`, `game.vitals.respawned` |

Event contexts carry at least `actorId` where an actor acted. Always
unsubscribe in your module's `Shutdown` (`Session.Off(id)` /
`Session.ClearOwner(owner)`).

Next: [Progression](./progression) for XP tracks and the followable fieldwork
loop, [PlayerData](./playerdata) for persisted per-actor sections.
