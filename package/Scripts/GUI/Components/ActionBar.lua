--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/Components/ActionBar.lua
-- Reusable horizontal LunarUI toolbar component shared across game/tool windows.

local UI = require("lib.LunarUI")
local Theme = require("GUI.Components.Theme")

local ActionBar = {}

--- Creates a horizontal row of compact action buttons.
--- @param opts table { name?, gap?, height?, items = { { text, onClick, width?, tone? }, ... } }
function ActionBar.Create(opts)
    opts = opts or {}
    local row = UI.Panel({
        name = opts.name or "action_bar",
        style = {
            direction = "row",
            gap = opts.gap or 6,
            height = opts.height or 26,
            alignItems = "stretch",
        },
    })

    local items = opts.items or {}
    for i = 1, #items do
        local item = items[i]
        local tone = item.tone and Theme.ResolveTone(item.tone) or nil
        row:Button({
            name = item.name or ("btn_" .. tostring(i)),
            text = item.text or "Action",
            style = {
                height = opts.height or 26,
                width = item.width,
                minWidth = item.minWidth or 54,
                fontSize = Theme.FontSize.sm,
                padding = { x = 8, y = 2 },
                background = tone and tone.bg or Theme.Colors.card,
                borderColor = tone and tone.border or Theme.Colors.border,
                borderWidth = 1,
                color = tone and tone.text or Theme.Colors.text,
            },
            events = {
                Click = function(self, e)
                    if type(item.onClick) == "function" then
                        item.onClick(self, e)
                    end
                end,
            },
        })
    end

    return row
end

return ActionBar
