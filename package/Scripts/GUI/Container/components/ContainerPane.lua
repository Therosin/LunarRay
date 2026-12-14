--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/Container/components/ContainerPane.lua
-- Reusable titled container pane backed by GUI.Components.SlotGrid.

local UI = require("lib.LunarUI")
local Theme = require("GUI.Components.Theme")
local SlotGrid = require("GUI.Components.SlotGrid")
local Items = require("Core.Items")
local Containers = require("Core.Containers")

local ContainerPane = {}

function ContainerPane.Create(opts)
    opts = opts or {}
    local cols = opts.cols or 6
    local capacity = opts.capacity or 18
    local rows = math.max(1, math.ceil(capacity / cols))

    local pane = UI.Panel({
        name = opts.name or "container_pane",
        style = {
            direction = "column",
            gap = 6,
            padding = 8,
            background = Theme.Colors.panelAlt,
            borderColor = Theme.Colors.borderSubtle,
            borderWidth = 1,
        },
    })

    local titleEl = pane:Label({
        text = tostring(opts.title or "Container"),
        style = { fontSize = Theme.FontSize.sm, color = Theme.Colors.text },
    })

    local grid = pane:Add(SlotGrid({
        name = (opts.name or "container") .. "_grid",
        cols = cols,
        rows = rows,
        count = capacity,
        slotSize = opts.slotSize or 48,
        onSlotClick = opts.onSlotClick,
        onSlotHover = opts.onSlotHover,
    }))

    local controller = {
        root = pane,
        grid = grid,
        titleEl = titleEl,
        containerId = opts.containerId,
    }

    function controller:SetTitle(text)
        titleEl:SetText(tostring(text or "Container"))
    end

    function controller:Refresh(containerId)
        local cid = containerId or self.containerId
        if not cid then return end
        self.containerId = cid
        -- Capacity is data (a saved profile can win over the requested size).
        -- Resize the grid to the authoritative value instead of trusting the
        -- capacity this pane was created with.
        local cap = Containers.GetCapacity(cid)
        if cap and cap > 0 then
            grid:SetLayout(cols, math.max(1, math.ceil(cap / cols)), cap)
        end
        local raw = Containers.GetSlots(cid)
        local entries = {}
        for i = 1, grid:GetSlotCount() do
            local s = raw[i]
            if s and s.id and (s.count or 0) > 0 then
                local def = Items.Get(s.id)
                entries[i] = {
                    id = s.id,
                    item = def,
                    count = s.count,
                    durability = s.durability,
                    maxDurability = def and def.maxDurability or nil,
                }
            end
        end
        grid:SetSlots(entries)
    end

    return controller
end

return ContainerPane
