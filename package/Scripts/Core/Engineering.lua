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

local Engineering = {}
local craftSub, harvestSub

Progression.RegisterTrack("engineering", {
    name = "Engineering",
    thresholds = { 20, 50, 100 },
    perLevel = { build_speed = 5 },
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
    if not Session.IsAuthoritative() or craftSub then return end
    craftSub = Session.On("game.craft.completed", function(ctx)
        if ctx.actorId and ctx.recipeId == "smelt_copper" then
            Progression.Award(ctx.actorId, "engineering", 10)
        end
    end, "core_engineering")
    harvestSub = Session.On("game.harvest.completed", function(ctx)
        if ctx.actorId and ctx.targetId == "copper" then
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
    craftSub, harvestSub = nil, nil
end

return Engineering
