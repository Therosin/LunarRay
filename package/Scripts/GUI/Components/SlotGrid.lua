--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/Components/SlotGrid.lua
-- Reusable cols x rows grid of ItemSlots.
-- Used as a 1xN strip by Hotbar, a multi-row grid by Inventory and Containers, and ingredient rows by Crafting.

local UI = require("lib.LunarUI")
local ItemSlot = require("GUI.Components.ItemSlot")

local SlotGrid = UI.Panel:Extend("LunarSlotGrid")

function SlotGrid:Init(opts)
    opts = opts or {}
    self._cols = math.max(1, tonumber(opts.cols) or 9)
    self._rows = math.max(1, tonumber(opts.rows) or 1)
    self._count = math.max(1, tonumber(opts.count) or (self._cols * self._rows))
    self._slotSize = opts.slotSize or 52
    self._gap = opts.gap or 5
    self._slots = {}
    self._selectedIndex = nil

    local style = {
        direction = "column",
        gap = self._gap,
        alignItems = "start",
    }
    if opts.style then
        for k, v in pairs(opts.style) do style[k] = v end
    end

    UI.Panel.Init(self, {
        name = opts.name,
        visible = opts.visible,
        style = style,
    })

    local idx = 0
    for r = 1, self._rows do
        local rowEl = self:Add(UI.Panel({
            style = {
                direction = "row",
                gap = self._gap,
                alignItems = "center",
            },
        }))
        for c = 1, self._cols do
            idx = idx + 1
            if idx > self._count then break end
            local slotIndex = idx
            local hotkey = nil
            if opts.showHotkeys == true then
                hotkey = slotIndex <= 9 and tostring(slotIndex) or (slotIndex == 10 and "0" or nil)
            elseif type(opts.hotkeys) == "table" then
                hotkey = opts.hotkeys[slotIndex]
            end
            local slot = rowEl:Add(ItemSlot({
                name = opts.slotNamePrefix and (opts.slotNamePrefix .. tostring(slotIndex)) or nil,
                index = slotIndex,
                size = self._slotSize,
                hotkey = hotkey,
                onClick = function(slotSelf, i, item, e)
                    if type(opts.onSlotClick) == "function" then
                        opts.onSlotClick(i, item, slotSelf, e)
                    end
                end,
                onRightClick = function(slotSelf, i, item, e)
                    if type(opts.onSlotRightClick) == "function" then
                        opts.onSlotRightClick(i, item, slotSelf, e)
                    end
                end,
                onHover = function(slotSelf, i, item, entered)
                    if type(opts.onSlotHover) == "function" then
                        opts.onSlotHover(i, item, entered, slotSelf)
                    end
                end,
            }))
            self._slots[slotIndex] = slot
        end
    end
end

function SlotGrid:GetSlotCount()
    return #self._slots
end

function SlotGrid:GetSlot(index)
    return self._slots[index]
end

function SlotGrid:SetSlot(index, data)
    local slot = self._slots[index]
    if slot then
        slot:SetSlotData(data)
    end
    return self
end

function SlotGrid:SetSlots(entries)
    entries = entries or {}
    for i = 1, #self._slots do
        self._slots[i]:SetSlotData(entries[i])
    end
    return self
end

function SlotGrid:SetSelected(index)
    self._selectedIndex = index
    for i = 1, #self._slots do
        self._slots[i]:SetSelected(i == index)
    end
    return self
end

return SlotGrid
