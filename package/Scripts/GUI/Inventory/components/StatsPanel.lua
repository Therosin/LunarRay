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
-- Renders from stat definitions (group, label, unit, precision) so the panel
-- shows a readable character sheet instead of raw PlayerData keys.

local UI = require("lib.LunarUI")
local Theme = require("GUI.Components.Theme")
local Stats = require("Core.Stats")
local Inventory = require("Core.Inventory")

local StatsPanel = {}

local function formatValue(def, value)
    local scale = tonumber(def.scale) or 1
    local scaled = (tonumber(value) or 0) * scale
    local precision = math.max(0, math.floor(tonumber(def.precision) or 0))
    local text
    if precision <= 0 then
        text = tostring(math.floor(scaled + 0.5))
    else
        text = string.format("%." .. precision .. "f", scaled)
    end
    return text .. (def.unit or "")
end

local function groupRank(name)
    return Stats.DEFAULT_GROUP_ORDER[name] or 99
end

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

    local function addRow(label, text)
        local row = list:Add(UI.Panel({
            style = { direction = "row", justifyContent = "space-between" },
        }))
        row:Label({ text = label, style = { fontSize = Theme.FontSize.xs, color = Theme.Colors.muted } })
        row:Label({ text = text, style = { fontSize = Theme.FontSize.xs, color = Theme.Colors.text } })
    end

    function ctrl:Refresh(actorId)
        list:Clear(true)
        local all = Stats.GetAll(actorId)

        -- Known stats, grouped in definition order.
        local groups = {}
        local groupNames = {}
        local known = {}
        for _, def in ipairs(Stats.GetDefs()) do
            if not def.hidden and all[def.id] ~= nil then
                known[def.id] = true
                local g = groups[def.group]
                if not g then
                    g = {}
                    groups[def.group] = g
                    groupNames[#groupNames + 1] = def.group
                end
                g[#g + 1] = { label = def.label, text = formatValue(def, all[def.id]) }
            end
        end

        -- Keys added by content without a definition still show up, grouped last,
        -- so a game script cannot silently hide its own stats.
        local other = {}
        for key, value in pairs(all) do
            if not known[key] and key:sub(1, 3) ~= "xp:" and not Stats.GetDef(key) then
                other[#other + 1] = { key = key, value = value }
            end
        end
        if #other > 0 then
            table.sort(other, function(a, b) return a.key < b.key end)
            local g = {}
            for i = 1, #other do
                g[i] = {
                    label = other[i].key:gsub("_", " "),
                    text = formatValue({ scale = 1, precision = 2, unit = "" }, other[i].value),
                }
            end
            groups.Other = g
            groupNames[#groupNames + 1] = "Other"
        end

        if #groupNames == 0 then
            list:Label({ text = "No stats", style = { fontSize = Theme.FontSize.xs, color = Theme.Colors.dim } })
            return
        end

        table.sort(groupNames, function(a, b)
            local ra, rb = groupRank(a), groupRank(b)
            if ra ~= rb then return ra < rb end
            return a < b
        end)

        for _, name in ipairs(groupNames) do
            list:Label({ text = name, style = { fontSize = Theme.FontSize.xs, color = Theme.Colors.text } })
            local rows = groups[name]
            for i = 1, #rows do
                addRow(rows[i].label, rows[i].text)
            end
            -- Derived: max_carry_weight is a stat, carried weight is state.
            if name == "Work" and all.max_carry_weight then
                addRow("Carried", string.format("%.1f / %d kg",
                    Inventory.GetWeight(actorId), math.floor(all.max_carry_weight)))
            end
        end
    end

    return ctrl
end

return StatsPanel
