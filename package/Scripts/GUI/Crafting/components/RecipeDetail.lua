--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/Crafting/components/RecipeDetail.lua
-- Selected recipe detail pane: outputs, ingredient checklist, status, and Craft button.

local UI = require("lib.LunarUI")
local Theme = require("GUI.Components.Theme")
local ItemSlot = require("GUI.Components.ItemSlot")
local ActionBar = require("GUI.Components.ActionBar")
local Items = require("Core.Items")
local Containers = require("Core.Containers")
local Crafting = require("Core.Crafting")

local RecipeDetail = {}

function RecipeDetail.Create(opts)
    opts = opts or {}
    local panel = UI.Panel({
        name = "crafting_recipe_detail",
        style = {
            direction = "column",
            gap = 8,
            padding = 10,
            background = Theme.Colors.panelAlt,
            borderColor = Theme.Colors.borderSubtle,
            borderWidth = 1,
            flexGrow = 1,
        },
    })

    local titleEl = panel:Label({
        text = "Select a recipe",
        style = { fontSize = Theme.FontSize.md, color = Theme.Colors.text },
    })

    local metaEl = panel:Label({
        text = "",
        style = { fontSize = Theme.FontSize.xs, color = Theme.Colors.muted },
    })

    local outRow = panel:Add(UI.Panel({
        style = { direction = "row", gap = 6, alignItems = "center" },
    }))

    panel:Label({
        text = "Ingredients",
        style = { fontSize = Theme.FontSize.xs, color = Theme.Colors.muted },
    })

    local ingList = panel:Add(UI.Panel({
        style = { direction = "column", gap = 4, flexGrow = 1 },
    }))

    local statusEl = panel:Label({
        text = "",
        style = { fontSize = Theme.FontSize.xs, color = Theme.Colors.warning },
    })

    local currentRecipe = nil
    panel:Add(ActionBar.Create({
        name = "crafting_detail_actions",
        height = 30,
        items = {
            {
                name = "btn_craft_now",
                text = "Craft",
                tone = "accent",
                width = 110,
                onClick = function()
                    if currentRecipe and type(opts.onCraft) == "function" then
                        opts.onCraft(currentRecipe.id)
                    end
                end,
            },
        },
    }))

    local ctrl = { root = panel }

    function ctrl:ShowRecipe(recipe, containerId, stationTag, actorId)
        currentRecipe = recipe
        outRow:Clear(true)
        ingList:Clear(true)

        if not recipe then
            titleEl:SetText("Select a recipe")
            metaEl:SetText("")
            statusEl:SetText("")
            return
        end

        titleEl:SetText(recipe.name or recipe.id)
        local timeStr = recipe.craftTime > 0 and string.format("%.1fs", recipe.craftTime) or "Instant"
        local stStr = recipe.stationTag and ExpandString("Station: $station", { station = recipe.stationTag }) or "Hand-craftable"
        metaEl:SetText(ExpandString("$category  |  $time  |  $station", {
            category = recipe.category or "General",
            time = timeStr,
            station = stStr,
        }))

        for i = 1, #recipe.outputs do
            local o = recipe.outputs[i]
            local def = Items.Get(o.id)
            outRow:Add(ItemSlot({
                size = 46,
                pointerEvents = false,
                data = { id = o.id, item = def, count = o.count or 1 },
            }))
        end

        for i = 1, #recipe.inputs do
            local ing = recipe.inputs[i]
            local need = ing.count or 1
            local have = 0
            local label = ""
            if ing.id then
                have = containerId and Containers.Count(containerId, ing.id) or 0
                local def = Items.Get(ing.id)
                label = def and def.name or ing.id
            elseif ing.tag then
                have = containerId and Containers.CountByTag(containerId, ing.tag) or 0
                label = ExpandString("Any [$tag]", { tag = ing.tag })
            end
            local ok = have >= need
            ingList:Label({
                text = ExpandString("$label: $have / $need", { label = label, have = have, need = need }),
                style = {
                    fontSize = Theme.FontSize.xs,
                    color = ok and Theme.Colors.success or Theme.Colors.danger,
                },
            })
        end

        local can, reason = Crafting.CanCraft(recipe.id, containerId, { stationTag = stationTag, actorId = actorId })
        statusEl:SetText(can and "Ready to craft" or tostring(reason or "Cannot craft"))
        statusEl:SetStyle({ color = can and Theme.Colors.success or Theme.Colors.warning })
    end

    return ctrl
end

return RecipeDetail
