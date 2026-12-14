--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/Inventory/components/StatsPanel.lua
-- Character stats summary sub-component backed by Core.Stats.

local UI = require("lib.LunarUI")
local Theme = require("GUI.Components.Theme")
local Stats = require("Core.Stats")

local StatsPanel = {}

function StatsPanel.Create()
    local panel = UI.Panel({
        name = "inventory_stats_panel",
        style = {
            direction = "column",
            gap = 4,
            padding = 8,
            background = Theme.Colors.panelAlt,
            borderColor = Theme.Colors.borderSubtle,
            borderWidth = 1,
            width = 170,
        },
    })

    panel:Label({
        text = "Stats",
        style = { fontSize = Theme.FontSize.sm, color = Theme.Colors.text },
    })

    local list = panel:Add(UI.Panel({
        style = { direction = "column", gap = 3 },
    }))

    local ctrl = { root = panel }

    function ctrl:Refresh(actorId)
        list:Clear(true)
        local all = Stats.GetAll(actorId)
        local keys = {}
        for k in pairs(all) do
            if k:sub(1, 3) ~= "xp:" then keys[#keys + 1] = k end
        end
        table.sort(keys)
        if #keys == 0 then
            list:Label({ text = "No stats", style = { fontSize = Theme.FontSize.xs, color = Theme.Colors.dim } })
            return
        end
        for i = 1, #keys do
            local k = keys[i]
            local row = list:Add(UI.Panel({
                style = { direction = "row", justifyContent = "space-between" },
            }))
            row:Label({ text = k:gsub("_", " "), style = { fontSize = Theme.FontSize.xs, color = Theme.Colors.muted } })
            row:Label({ text = tostring(math.floor(all[k] * 100 + 0.5) / 100), style = { fontSize = Theme.FontSize.xs, color = Theme.Colors.text } })
        end
    end

    return ctrl
end

return StatsPanel
