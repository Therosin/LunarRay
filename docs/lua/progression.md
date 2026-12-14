# Progression and unlocks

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
