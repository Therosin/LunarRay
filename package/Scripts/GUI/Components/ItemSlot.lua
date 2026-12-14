--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/Components/ItemSlot.lua
-- Reusable item cell shared by Hotbar, Inventory, Containers, Crafting, Equipment, and Loot.

local UI = require("lib.LunarUI")
local ItemIcon = require("GUI.Components.ItemIcon")
local Theme = require("GUI.Components.Theme")

local ItemSlot = UI.Panel:Extend("LunarItemSlot")

local function clamp(v, lo, hi)
    if v < lo then return lo end
    if v > hi then return hi end
    return v
end

function ItemSlot:Init(opts)
    opts = opts or {}
    local size = opts.size or 52
    self._index = opts.index
    self._selected = opts.selected == true
    self._item = nil
    self._count = 0
    self._durability = nil
    self._maxDurability = nil
    self._hotkey = opts.hotkey
    self._onClick = opts.onClick
    self._onHover = opts.onHover

    local style = {
        width = opts.width or size,
        height = opts.height or size,
        background = Theme.Colors.slot,
        borderColor = Theme.Colors.borderSubtle,
        borderWidth = 1,
        padding = 3,
        direction = "column",
        justifyContent = "space-between",
        alignItems = "stretch",
    }
    if opts.style then
        for k, v in pairs(opts.style) do style[k] = v end
    end

    UI.Panel.Init(self, {
        name = opts.name,
        visible = opts.visible,
        pointerEvents = opts.pointerEvents ~= false,
        style = style,
        events = opts.events,
    })

    -- Keep the corners free for the hotkey and quantity, and the bottom for wear.
    self._icon = self:Add(ItemIcon({
        visible = false,
        style = { position = "absolute", left = "16%", right = "16%", top = "16%", bottom = "16%" },
    }))

    -- Top row: optional hotkey badge
    self._hotkeyEl = self:Label({
        pointerEvents = false,
        text = self._hotkey and tostring(self._hotkey) or "",
        style = {
            fontSize = 10,
            color = Theme.Colors.dim,
        },
    })

    -- Center: short label / icon swatch
    self._labelEl = self:Label({
        pointerEvents = false,
        text = "",
        style = {
            fontSize = Theme.FontSize.xs,
            color = Theme.Colors.text,
        },
        align = "center",
    })

    -- Bottom row: stack count
    self._countEl = self:Label({
        pointerEvents = false,
        text = "",
        style = {
            fontSize = 11,
            color = Theme.Colors.muted,
        },
        align = "end",
    })

    self:On("Click", function(slotSelf, e)
        if type(slotSelf._onClick) == "function" then
            slotSelf._onClick(slotSelf, slotSelf._index, slotSelf._item, e)
        end
    end)

    self:On("PointerEnter", function(slotSelf, e)
        if type(slotSelf._onHover) == "function" then
            slotSelf._onHover(slotSelf, slotSelf._index, slotSelf._item, true, e)
        end
    end)

    self:On("PointerLeave", function(slotSelf, e)
        if type(slotSelf._onHover) == "function" then
            slotSelf._onHover(slotSelf, slotSelf._index, slotSelf._item, false, e)
        end
    end)

    if opts.data then
        self:SetSlotData(opts.data)
    end
end

function ItemSlot:Draw(ctx)
    local bg = self._selected and Theme.Colors.slotSelected or (self.hovered and Theme.Colors.slotHover or Theme.Colors.slot)
    local border = self._selected and Theme.Colors.borderSelected or Theme.Colors.borderSubtle
    local prevBg, prevBorder = self.style.background, self.style.borderColor
    self.style.background = bg
    self.style.borderColor = border
    UI.Panel.Draw(self, ctx)
    self.style.background = prevBg
    self.style.borderColor = prevBorder

    local r = self.contentBounds
    -- Optional color swatch strip on left edge when item has a color
    if not self._icon.visible and self._item and self._item.color and r.width > 6 and r.height > 6 then
        ctx.draw.fill({ x = r.x, y = r.y + 11, width = 3, height = math.max(1, r.height - 16) }, self._item.color)
    end

    -- Optional durability bar along bottom
    if self._durability ~= nil and self._maxDurability and self._maxDurability > 0 and r.width > 4 then
        local ratio = clamp(self._durability / self._maxDurability, 0, 1)
        local barY = r.y + r.height - 3
        ctx.draw.fill({ x = r.x, y = barY, width = r.width, height = 3 }, Theme.Colors.input)
        local col = ratio <= 0.25 and Theme.Colors.danger or (ratio <= 0.5 and Theme.Colors.warning or Theme.Colors.success)
        ctx.draw.fill({ x = r.x, y = barY, width = math.floor(r.width * ratio + 0.5), height = 3 }, col)
    end
end

function ItemSlot:SetSelected(selected)
    self._selected = selected == true
    return self
end

function ItemSlot:SetHotkey(hotkey)
    self._hotkey = hotkey
    self._hotkeyEl:SetText(hotkey and tostring(hotkey) or "")
    return self
end

--- Sets the visual state from a slot descriptor:
--- { item = itemSpecOrNil, id = string?, count = number?, label = string?, color = Color?, durability = number?, maxDurability = number? }
function ItemSlot:SetSlotData(data)
    self._icon:SetItem(data and data.item)
    if not data or (not data.id and not data.item and (tonumber(data.count) or 0) <= 0) then
        self._item = nil
        self._count = 0
        self._durability = nil
        self._maxDurability = nil
        self._labelEl:SetText("")
        self._countEl:SetText("")
        return self
    end

    local item = data.item or { id = data.id, name = data.name, shortLabel = data.label, color = data.color }
    self._item = item
    self._count = tonumber(data.count) or 0
    self._durability = data.durability
    self._maxDurability = data.maxDurability or (item and item.maxDurability)

    local short = data.label or (item and (item.shortLabel or item.name or item.id)) or ""
    if #short > 7 then
        short = short:sub(1, 7)
    end
    self._labelEl:SetText(self._icon.visible and "" or short)
    self._countEl:SetText(self._count > 1 and tostring(self._count) or "")
    return self
end

function ItemSlot:GetSlotData()
    return {
        index = self._index,
        item = self._item,
        count = self._count,
        durability = self._durability,
        maxDurability = self._maxDurability,
    }
end

return ItemSlot
