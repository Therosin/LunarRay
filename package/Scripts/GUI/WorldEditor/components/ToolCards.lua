--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/WorldEditor/components/ToolCards.lua
-- Row of terrain editor tool cards built from GUI.Components.SelectableCard.

local UI = require("lib.LunarUI")
local SelectableCard = require("GUI.Components.SelectableCard")
local Icons = require("GUI.WorldEditor.components.Icons")

local TOOL_DEFS = {
    { id = "carve_place", title = "Carve / Place", staticHint = "Scroll" },
    { id = "face",        title = "Face",          hintKey = "face" },
    { id = "corner",      title = "Corner",        hintKey = "corner" },
    { id = "paint",       title = "Paint",         staticHint = "LMB/RMB" },
}

local ToolCards = {}

function ToolCards.Create(onSelectTool)
    local row = UI.Panel({
        name = "world_editor_tools_row",
        style = { direction = "row", gap = 6, alignItems = "stretch" },
    })

    local cards = {}
    for i = 1, #TOOL_DEFS do
        local def = TOOL_DEFS[i]
        local card = row:Add(SelectableCard({
            name = "world_editor_tool_" .. def.id,
            title = def.title,
            drawIcon = Icons.BY_TOOL[def.id],
            badgeText = def.staticHint or "",
            badgeName = "world_editor_hint_" .. def.id,
            height = 56,
            style = { flexGrow = 1 },
            onClick = function()
                if type(onSelectTool) == "function" then
                    onSelectTool(def.id)
                end
            end,
        }))
        cards[def.id] = { card = card, def = def }
    end

    local ctrl = { root = row, cards = cards }

    function ctrl:Update(view)
        local hints = type(view.hints) == "table" and view.hints or {}
        for id, entry in pairs(cards) do
            local isSel = (view.selectedTool == id)
            local isEff = (view.effectiveTool == id)
            entry.card:SetSelected(isSel)
            entry.card:SetActive(isEff)
            local hintText = entry.def.hintKey and hints[entry.def.hintKey] or entry.def.staticHint or ""
            entry.card:SetBadge(hintText, isEff and "accent" or "neutral")
        end
    end

    return ctrl
end

return ToolCards
