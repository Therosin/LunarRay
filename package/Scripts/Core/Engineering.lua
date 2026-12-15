--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Optional gameplay rules shared by the standalone, client and server entry points.
local Session = require("Core.Session")
local Progression = require("Core.Progression")
local Crafting = require("Core.Crafting")

local Engineering = {
    speed = 5,
    milestones = {
        { xp = 20, label = "Plasma wrench" },
        { xp = 50, label = "Copper pressing at the workbench" },
        { xp = 100, label = "Lunar suit assembly" },
    },
}
local thresholds = {}
for i, entry in ipairs(Engineering.milestones) do thresholds[i] = entry.xp end
local craftSub, harvestSub, joinSub

Progression.RegisterTrack("engineering", {
    name = "Engineering",
    thresholds = thresholds,
    perLevel = { build_speed = Engineering.speed },
})

function Engineering.Init()
    if not Crafting.GetRecipe("craft_plasma_wrench") then
        Crafting.RegisterRecipe({
            id = "craft_plasma_wrench",
            name = "Plasma Wrench",
            category = "Tools",
            inputs = { { id = "copper_ingot", count = 2 }, { id = "stone", count = 1 } },
            outputs = { { id = "tool_plasma_wrench", count = 1 } },
            condition = Progression.Requires("engineering", 1),
        })
    end
    Crafting.RegisterRecipe({
        id = "press_copper", name = "Press copper", category = "Engineering",
        stationTag = "workbench", craftTime = 3, useBuildSpeed = true,
        inputs = { { id = "copper_ore", count = 3 } },
        outputs = { { id = "copper_ingot", count = 2 } },
        condition = Progression.Requires("engineering", 2),
    })
    Crafting.RegisterRecipe({
        id = "assemble_suit", name = "Lunar suit", category = "Engineering",
        stationTag = "workbench", craftTime = 6, useBuildSpeed = true,
        inputs = { { id = "copper_ingot", count = 4 }, { id = "stone", count = 2 } },
        outputs = { { id = "suit_lunar", count = 1 } },
        condition = Progression.Requires("engineering", 3),
    })
    if not Session.IsAuthoritative() or craftSub then return end
    if Session.IsServer() then
        joinSub = Session.On("player.joined", function(ctx)
            Progression.Reconcile(ctx.actorId, "engineering")
        end, "core_engineering")
    else
        Progression.Reconcile(Session.GetLocalActorId(), "engineering")
    end
    craftSub = Session.On("game.craft.completed", function(ctx)
        if ctx.actorId and ctx.recipeId == "smelt_copper" then
            Progression.Award(ctx.actorId, "engineering", 10)
        end
    end, "core_engineering")
    harvestSub = Session.On("game.harvest.completed", function(ctx)
        if ctx.actorId and (ctx.targetId == "copper" or ctx.targetId == "copper_seam") then
            for _, drop in ipairs(ctx.drops) do
                if drop.id == "copper_ore" and drop.count > 0 then
                    Progression.Award(ctx.actorId, "engineering", 5)
                    break
                end
            end
        end
    end, "core_engineering")
end

function Engineering.Shutdown()
    if craftSub then Session.Off(craftSub) end
    if harvestSub then Session.Off(harvestSub) end
    if joinSub then Session.Off(joinSub) end
    craftSub, harvestSub, joinSub = nil, nil, nil
end

return Engineering
