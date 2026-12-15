---
title: Progression and unlocks
description: XP tracks, level gates and the fieldwork workshop loop — where progression code goes, complete Core.Progression signatures, and how to verify each step.
---

# Progression and unlocks

## Where this code goes, and how to verify it

`Core.Progression` is a plain Lua module (`Scripts/Core/Progression.lua`):
there is no editor UI for tracks. **Register tracks in a shared module that
loads on both client and server**, before anything calls `Requires`/`Award`
against them — `OnInitAllLoaded` in `Scripts/main.lua` (or your own module
required from there) is the usual place, mirroring how `Core.Engineering`
registers its track at file scope. Track registration is one-shot: IDs are
validated and cannot be re-registered (see signatures below).

Verify each step as you go:

1. **Track registered** — run the module once; a bad id or duplicate raises
   immediately (`invalid track id` / `duplicate progression track: …`).
2. **XP awarded** — `Progression.Get(actorId, "engineering")` should show the
   new total; press **P** in-game for the Engineering level (see the loop
   below).
3. **Gate enforced** — try the gated recipe/target below level: `Requires`
   produces a `"Requires … (x/y XP)"` reason, and `CanCraft`/`CanHarvest`
   surface it.

If nothing responds, check `Session.IsAuthoritative()` in your award path —
on a remote client `Award` returns `false, "not authoritative"` by design
(see [Gameplay systems](/lua/gameplay-systems#authority-standalone-vs-dedicated)).

## Set up your first workshop

1. On open ground, press **I**, select **KIT** and choose **Use / Equip**. The field kit places a copper seam, a workbench and a supply chest about 2.5 units away along the world’s positive Z axis. If placement fails, move to level ground and try again.
2. Select **WRN** and choose **Use / Equip** to equip the wrench. Close inventory, look at the copper seam and press **E** to collect ore and stone. Each successful extraction spends one point of tool durability. Allow one second between uses.
3. Press **K** and smelt two ore into an ingot. Press **P** to check your Engineering level. Extraction earns 5 XP and hand smelting earns 10 XP.
4. Use **E** on the bench for timed recipes, or on the supply chest to move stacks between panes. Access and distance are checked by the authority.

| Engineering level | Cumulative XP | Unlock |
|---|---:|---|
| 1 | 20 | Craft a replacement plasma wrench |
| 2 | 50 | Press three ore into two ingots at the bench |
| 3 | 100 | Assemble a lunar suit at the bench |

The optional `Core.Fieldwork` pack grants one kit per player. `Core.Engineering` adds 5 to the `build_speed` stat per level. Recipes with `useBuildSpeed = true` scale their duration by `100 / build_speed` when queued. Bonuses are recalculated on join and standalone initialization.

## Gate a harvest target

Register your track once in a shared module loaded on both client and server. Use the same condition for a recipe by passing it as `condition` to `Crafting.RegisterRecipe`.

```lua
local Progression = require("Core.Progression")
local Harvesting = require("Core.Harvesting")

Progression.RegisterTrack("mining", {
    name = "Mining",
    thresholds = { 25, 75, 150 },
    perLevel = { carry_capacity = 2 },
})

Harvesting.RegisterTarget("rich_copper", {
    condition = Progression.Requires("mining", 2),
    requiredToolTag = "pickaxe",
    minToolTier = 1,
    drops = { { id = "copper_ore", count = 4 } },
})
```

## Award XP after a successful action

Call `Award` from a trusted server or standalone handler. Use the actor from the completed action. Automated jobs without an actor cannot earn XP or satisfy a level gate.

```lua
local Session = require("Core.Session")
local Progression = require("Core.Progression")

local sub = Session.On("game.craft.completed", function(ctx)
    if ctx.actorId and ctx.recipeId == "smelt_copper" then
        Progression.Award(ctx.actorId, "mining", 5)
    end
end, "mining_rewards")

-- Keep this function and call it when unloading the module.
local function shutdown()
    Session.Off(sub)
end
```

`Progression.Get(actorId, "mining")` returns the level, cumulative XP and the next threshold. The last threshold caps XP. At the cap the third result is `nil`. One award crossing multiple thresholds emits one authoritative `game.progression.level_up` event with `actorId`, `track`, `previousLevel`, `level` and `xp`.

XP uses the `xp:mining` base stat in [PlayerData](./playerdata). The owner's existing Stats sync supplies client previews. Refresh them on `game.stats.changed`. Equipment modifiers do not count toward unlocks. Keep track IDs stable across saves and use `Award` for changes so level bonuses stay in sync.

## Complete `Core.Progression` signatures

Verbatim from `Scripts/Core/Progression.lua:25-98`. XP is a base stat
(`xp:<track>`); equipment cannot grant levels — gates read the base value.

| Call | Returns | Notes |
|---|---|---|
| `Progression.RegisterTrack(id, spec)` | — (raises) | `id` must match `^[a-z][a-z0-9_]*$`; duplicate IDs assert. `spec.thresholds` is a non-empty list of strictly increasing positive integers (`thresholds[i]` = cumulative XP for level `i`, starting at level 0) — non-increasing/non-integer values assert (`expected increasing XP thresholds`). `spec.perLevel` maps stat name → per-level bonus (finite numbers); `spec.name` defaults to `id` |
| `Progression.Get(actorId, id)` | `level, xp, nextThreshold?` | Asserts on unknown track. Third value is `nil` at max level |
| `Progression.Requires(id, level)` | `condition(actorId) -> bool, reason?` | Asserts on unknown track and on a level with no threshold. The returned condition is directly usable as a recipe `condition` or harvest `condition`; with no actor it returns `false, "requires an actor"` |
| `Progression.Reconcile(actorId, id)` | — | Authority-only (no-op otherwise): reapplies `perLevel × level` as the `progression:<id>` modifier source via `Stats.ReplaceModifiers` |
| `Progression.Award(actorId, id, amount)` | `true, level` or `false, reason` | **Authority-only**: returns `false, "not authoritative"` when `Session.IsAuthoritative()` is false. Also `false, "requires an actor"` for a blank actor and `false, "invalid XP award"` for an unknown track or non-positive-integer amount. XP is capped at the last threshold; awarding at the cap returns `true, level` unchanged. Crossing one or more thresholds emits one `game.progression.level_up` |

### Station gating (`stationTag`)

`Core.Crafting.RegisterStation(entityOrPrefabId, stationTag, opts)` binds a
station tag to an entity or prefab (`opts.isPrefab = true` for prefabs;
`opts.accessAction`/`opts.range` optional). A recipe's `stationTag` must match
the active station: `Crafting.CanCraft` returns
`false, "requires station: <tag>"` otherwise, and
`Crafting.ResolveStationTag(actorId, stationEntityId)` authoritatively checks
reach + access. Fieldwork registers the `field_bench` prefab as the
`workbench` station (Fieldwork.lua:100), and Engineering's bench recipes
(`press_copper`, `assemble_suit`) carry `stationTag = "workbench"` *plus* a
level `condition` — both gates apply.

## Troubleshooting

| Symptom | Cause / fix |
|---|---|
| `Award` returns `false, "not authoritative"` | You called it on a remote client. Call from a `game.*` handler on the authority (standalone host or dedicated server), or request via channel and award server-side |
| `duplicate progression track` / `invalid track id` | Register once, in a shared module; id must be lowercase `[a-z][a-z0-9_]*`. Keep IDs stable across saves |
| `expected increasing XP thresholds` | Thresholds must be strictly increasing positive integers, at least one entry |
| Gate always fails with `… (0/N XP)` | The condition ran before `RegisterTrack`, or XP was awarded on the wrong actor — conditions take the acting `actorId`; automated jobs with no actor cannot pass |
| Level-ups don't apply stat bonuses | `Award` calls `Reconcile` only when the level actually increases; for pre-existing XP (e.g. migrated saves), call `Progression.Reconcile(actorId, id)` on the authority after join/init |
| Recipe craftable away from bench shouldn't be | Missing `stationTag` on the recipe, or the station was never registered — register the prefab/entity and pass the tag |
