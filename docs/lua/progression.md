# Progression and unlocks

Smelt copper twice to unlock the plasma wrench recipe. Each successful smelt earns 10 Engineering XP. Harvesting copper earns 5 XP when at least one ore enters the destination container. The wrench costs two copper ingots and one stone.

The shipped rules live in `Core.Engineering`. Levels 1, 2 and 3 start at 20, 50 and 100 cumulative XP. Each level adds 5 to the `build_speed` stat. Games decide how to use that stat.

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
