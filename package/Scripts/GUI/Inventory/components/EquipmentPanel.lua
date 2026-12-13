--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/Inventory/components/EquipmentPanel.lua
-- Equipment slots sub-component composed from GUI.Components.ItemSlot.

local UI = require("lib.LunarUI")
local Theme = require("GUI.Components.Theme")
local ItemSlot = require("GUI.Components.ItemSlot")
local Items = require("Core.Items")
local Inventory = require("Core.Inventory")

local EQUIP_SLOTS = {
    { key = "head",     label = "Head" },
    { key = "armor",    label = "Armor" },
    { key = "mainhand", label = "Main" },
    { key = "offhand",  label = "Off" },
}

local EquipmentPanel = {}

function EquipmentPanel.Create(opts)
    opts = opts or {}
    local panel = UI.Panel({
        name = "inventory_equipment_panel",
        style = {
            direction = "column",
            gap = 6,
            padding = 8,
            background = Theme.Colors.panelAlt,
            borderColor = Theme.Colors.borderSubtle,
            borderWidth = 1,
            width = 170,
        },
    })

    panel:Label({
        text = "Equipment",
        style = { fontSize = Theme.FontSize.sm, color = Theme.Colors.text },
    })

    local slotWidgets = {}
    for i = 1, #EQUIP_SLOTS do
        local def = EQUIP_SLOTS[i]
        local row = panel:Add(UI.Panel({
            style = { direction = "row", gap = 8, alignItems = "center" },
        }))
        local slot = row:Add(ItemSlot({
            name = "equip_slot_" .. def.key,
            index = def.key,
            size = 44,
            onClick = function()
                if type(opts.onUnequip) == "function" then
                    opts.onUnequip(def.key)
                end
            end,
        }))
        local nameLbl = row:Label({
            text = def.label,
            style = { fontSize = Theme.FontSize.xs, color = Theme.Colors.muted, flexGrow = 1 },
        })
        slotWidgets[def.key] = { slot = slot, label = nameLbl, title = def.label }
    end

    local ctrl = { root = panel }

    function ctrl:Refresh(actorId, resolver)
        local eq = Inventory.GetEquipment(actorId)
        for key, w in pairs(slotWidgets) do
            local itemId = eq[key]
            if itemId then
                local item = (resolver and resolver(itemId)) or Items.Get(itemId) or { id = itemId, name = itemId }
                w.slot:SetSlotData({ id = itemId, item = item, count = 1 })
                w.label:SetText(item.name or itemId)
            else
                w.slot:SetSlotData(nil)
                w.label:SetText(w.title .. " (Empty)")
            end
        end
    end

    return ctrl
end

return EquipmentPanel
