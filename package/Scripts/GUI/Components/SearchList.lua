--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/Components/SearchList.lua
-- Reusable filterable list: TextBox search input + ScrollView + custom item renderer.

local UI = require("lib.LunarUI")
local Theme = require("GUI.Components.Theme")

local SearchList = UI.Panel:Extend("LunarSearchList")

function SearchList:Init(opts)
    opts = opts or {}
    self._items = {}
    self._query = ""
    self._filterFn = opts.filterFn
    self._renderItem = opts.renderItem
    self._emptyText = opts.emptyText or "No items."

    local style = {
        direction = "column",
        gap = 6,
        alignItems = "stretch",
        flexGrow = 1,
        minHeight = 0,
    }
    if opts.style then
        for k, v in pairs(opts.style) do style[k] = v end
    end

    UI.Panel.Init(self, {
        name = opts.name,
        visible = opts.visible,
        style = style,
    })

    if opts.searchable ~= false then
        self._searchBox = self:TextBox({
            name = opts.searchName or "search_input",
            placeholder = opts.placeholder or "Search...",
            style = {
                height = 28,
                fontSize = Theme.FontSize.sm,
                background = Theme.Colors.input,
                borderColor = Theme.Colors.border,
                borderWidth = 1,
            },
            events = {
                Change = function(_, e)
                    self._query = tostring(e and e.value or ""):lower()
                    self:Refresh()
                end,
            },
        })
    end

    self._scroll = self:ScrollView({
        name = opts.listName or "scroll_list",
        style = {
            flexGrow = 1,
            minHeight = 0,
            gap = opts.itemGap or 4,
            padding = 4,
            background = Theme.Colors.panelAlt,
            borderColor = Theme.Colors.borderSubtle,
            borderWidth = 1,
        },
    })

    if type(opts.items) == "table" then
        self:SetItems(opts.items)
    end
end

function SearchList:SetItems(items)
    self._items = items or {}
    self:Refresh()
    return self
end

function SearchList:SetQuery(query)
    self._query = tostring(query or ""):lower()
    if self._searchBox and self._searchBox.SetText then
        self._searchBox:SetText(tostring(query or ""), true)
    end
    self:Refresh()
    return self
end

function SearchList:GetQuery()
    return self._query
end

function SearchList:_Matches(item)
    if self._query == "" then return true end
    if type(self._filterFn) == "function" then
        return self._filterFn(item, self._query) == true
    end
    local hay = tostring(item.name or item.title or item.id or ""):lower()
    return hay:find(self._query, 1, true) ~= nil
end

function SearchList:Refresh()
    self._scroll:Clear(true)
    local shown = 0
    for i = 1, #self._items do
        local item = self._items[i]
        if self:_Matches(item) then
            shown = shown + 1
            if type(self._renderItem) == "function" then
                local child = self._renderItem(item, i)
                if child then
                    self._scroll:Add(child)
                end
            else
                self._scroll:Label({
                    text = tostring(item.name or item.title or item.id or ""),
                    style = { fontSize = Theme.FontSize.sm, color = Theme.Colors.text },
                })
            end
        end
    end
    if shown == 0 then
        self._scroll:Label({
            text = self._emptyText,
            style = { fontSize = Theme.FontSize.sm, color = Theme.Colors.muted, padding = 8 },
        })
    end
    return self
end

return SearchList
