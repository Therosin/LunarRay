--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/Components/TabBar.lua
-- Reusable tab strip (horizontal or vertical) with active-tab highlight and change callback.
-- Pass direction="column" (or vertical=true) for a side-tabbed sidebar.

local UI = require("lib.LunarUI")
local Theme = require("GUI.Components.Theme")

local TabBar = UI.Panel:Extend("LunarTabBar")

function TabBar:Init(opts)
    opts = opts or {}
    self._tabs = {}
    self._buttons = {}
    self._activeId = nil
    self._onSelect = opts.onSelect

    local vertical = (opts.direction == "column" or opts.vertical == true)
    local panelWidth, panelHeight
    if vertical then
        panelWidth = opts.width or 130
        panelHeight = nil
    else
        panelWidth = nil
        panelHeight = opts.height or 28
    end
    local style = {
        direction = vertical and "column" or "row",
        gap = opts.gap or 4,
        alignItems = "stretch",
        width = panelWidth,
        height = panelHeight,
    }
    if opts.style then
        for k, v in pairs(opts.style) do style[k] = v end
    end

    UI.Panel.Init(self, {
        name = opts.name,
        visible = opts.visible,
        style = style,
    })

    if type(opts.tabs) == "table" then
        self:SetTabs(opts.tabs, opts.activeId)
    end
end

function TabBar:SetTabs(tabs, activeId)
    self:Clear(true)
    self._tabs = {}
    self._buttons = {}
    self._activeId = nil

    for i = 1, #(tabs or {}) do
        local tab = tabs[i]
        local id = tostring(tab.id or i)
        self._tabs[#self._tabs + 1] = { id = id, label = tostring(tab.label or id) }
        local vertical = (self.style.direction == "column")
        local btn = self:Button({
            name = "tab_" .. id,
            text = tostring(tab.label or id),
            style = {
                height = vertical and 26 or (self.style.height or 28),
                width = vertical and "100%" or nil,
                padding = { x = 10, y = 3 },
                fontSize = Theme.FontSize.sm,
                background = Theme.Colors.surface,
                borderColor = Theme.Colors.borderSubtle,
                borderWidth = 1,
            },
            events = {
                Click = function()
                    self:SetActive(id, true)
                end,
            },
        })
        self._buttons[id] = btn
    end

    local initial = activeId or (self._tabs[1] and self._tabs[1].id)
    if initial then
        self:SetActive(initial, false)
    end
    return self
end

function TabBar:SetActive(id, notify)
    if not self._buttons[id] then return self end
    local changed = self._activeId ~= id
    self._activeId = id
    for tabId, btn in pairs(self._buttons) do
        local isSel = (tabId == id)
        btn:SetStyle({
            background = isSel and Theme.Colors.cardSelected or Theme.Colors.surface,
            borderColor = isSel and Theme.Colors.borderSelected or Theme.Colors.borderSubtle,
            color = isSel and Theme.Colors.text or Theme.Colors.muted,
        })
    end
    if notify and changed and type(self._onSelect) == "function" then
        self._onSelect(id)
    end
    return self
end

function TabBar:GetActive()
    return self._activeId
end

return TabBar
