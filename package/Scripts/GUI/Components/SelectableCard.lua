--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/Components/SelectableCard.lua
-- Reusable interactive card (tool cards, recipe cards, catalog entries, quest cards)
-- with hover, pressed, selected, and active-indicator visual states.

local UI = require("lib.LunarUI")
local ItemIcon = require("GUI.Components.ItemIcon")
local Theme = require("GUI.Components.Theme")
local Badge = require("GUI.Components.Badge")

local SelectableCard = UI.Panel:Extend("LunarSelectableCard")

function SelectableCard:Init(opts)
    opts = opts or {}
    self._selected = opts.selected == true
    self._active = opts.active == true
    self._onClick = opts.onClick

    local style = {
        direction = opts.direction or "row",
        gap = opts.gap or 8,
        padding = opts.padding or { x = 10, y = 7 },
        alignItems = "center",
        background = Theme.Colors.card,
        borderColor = Theme.Colors.border,
        borderWidth = 1,
        minHeight = opts.height or 52,
    }
    if opts.style then
        for k, v in pairs(opts.style) do style[k] = v end
    end

    UI.Panel.Init(self, {
        name = opts.name,
        visible = opts.visible,
        pointerEvents = true,
        style = style,
        events = opts.events,
    })

    if type(opts.drawIcon) == "function" then
        local iconSize = opts.iconSize or 18
        self._icon = self:Add(UI.Panel({
            pointerEvents = false,
            style = {
                width = iconSize,
                height = iconSize,
                color = opts.iconColor or Theme.Colors.text,
            },
        }))
        self._icon.Draw = opts.drawIcon
    elseif type(opts.icon) == "string" and opts.icon ~= "" then
        local size = opts.iconSize or 30
        self:Add(ItemIcon({ style = { width = size, height = size } })):SetItem(opts)
    elseif opts.swatchColor then
        self._swatch = self:Add(UI.Panel({
            pointerEvents = false,
            style = {
                width = opts.swatchSize or 22,
                height = opts.swatchSize or 22,
                background = opts.swatchColor,
                borderColor = Theme.Colors.borderSubtle,
                borderWidth = 1,
            },
        }))
    end

    local textCol = self:Add(UI.Panel({
        pointerEvents = false,
        style = {
            direction = "column",
            gap = 2,
            flexGrow = 1,
            minWidth = 0,
        },
    }))

    self._titleEl = textCol:Label({
        name = opts.titleName,
        text = tostring(opts.title or ""),
        style = {
            fontSize = opts.titleSize or Theme.FontSize.sm,
            color = Theme.Colors.text,
        },
    })

    if opts.subtitle ~= nil then
        self._subtitleEl = textCol:Label({
            name = opts.subtitleName,
            text = tostring(opts.subtitle or ""),
            style = {
                fontSize = Theme.FontSize.xs,
                color = Theme.Colors.muted,
            },
        })
    end

    if opts.badgeText ~= nil or opts.badgeName ~= nil then
        self._badge = self:Add(Badge({
            name = opts.badgeContainerName,
            labelName = opts.badgeName,
            text = opts.badgeText or "",
            tone = opts.badgeTone or "neutral",
            height = 18,
            padding = { x = 6, y = 1 },
        }))
    end

    self:On("Click", function(cardSelf, e)
        if type(cardSelf._onClick) == "function" then
            cardSelf._onClick(cardSelf, e)
        end
    end)

    self:_SyncVisual()
end

function SelectableCard:_SyncVisual()
    if self._selected or self._active then
        self:SetStyle({
            background = Theme.Colors.cardSelected,
            borderColor = Theme.Colors.borderSelected,
        })
        if self._icon then
            self._icon:SetStyle({ color = Theme.Colors.accent })
        end
    else
        self:SetStyle({
            background = Theme.Colors.card,
            borderColor = Theme.Colors.border,
        })
        if self._icon then
            self._icon:SetStyle({ color = Theme.Colors.text })
        end
    end
end

function SelectableCard:Draw(ctx)
    local bg = self.style.background
    if not (self._selected or self._active) then
        if self.pressed then
            bg = Theme.Colors.cardPressed
        elseif self.hovered then
            bg = Theme.Colors.cardHover
        end
    end
    local prev = self.style.background
    self.style.background = bg
    UI.Panel.Draw(self, ctx)
    self.style.background = prev
end

function SelectableCard:SetSelected(selected)
    self._selected = selected == true
    self:_SyncVisual()
    return self
end

function SelectableCard:SetActive(active)
    self._active = active == true
    self:_SyncVisual()
    return self
end

function SelectableCard:SetTitle(text)
    self._titleEl:SetText(tostring(text or ""))
    return self
end

function SelectableCard:SetSubtitle(text)
    if self._subtitleEl then
        self._subtitleEl:SetText(tostring(text or ""))
    end
    return self
end

function SelectableCard:SetBadge(text, tone)
    if self._badge then
        self._badge:SetText(text or "")
        if tone then self._badge:SetTone(tone) end
    end
    return self
end

return SelectableCard
