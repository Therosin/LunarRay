--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/WorldEditor/components/Footer.lua
-- Editor footer bar showing grid size/depth, brush label, and sculpt step.

local UI = require("lib.LunarUI")
local Theme = require("GUI.Components.Theme")

local function fmtNumber(n)
    n = tonumber(n) or 0
    if n == math.floor(n) then return ExpandString("$value", { value = n }) end
    local s = string.format("%.4f", n)
    return (s:gsub("0+$", ""):gsub("%.$", ""))
end

local function capitalize(s)
    s = tostring(s or "")
    if s == "" then return s end
    return ExpandString("${head}${tail}", { head = s:sub(1, 1):upper(), tail = s:sub(2) })
end

local Footer = {}

function Footer.Create()
    local row = UI.Panel({
        name = "world_editor_footer",
        style = {
            direction = "row",
            justifyContent = "space-between",
            alignItems = "center",
            padding = { x = 4, y = 2 },
        },
    })

    local gridLbl = row:Label({
        name = "world_editor_footer_grid",
        text = "",
        style = { fontSize = Theme.FontSize.xs, color = Theme.Colors.muted },
    })

    local brushLbl = row:Label({
        name = "world_editor_footer_brush",
        text = "",
        style = { fontSize = Theme.FontSize.xs, color = Theme.Colors.text },
    })

    local stepLbl = row:Label({
        name = "world_editor_footer_step",
        text = "",
        style = { fontSize = Theme.FontSize.xs, color = Theme.Colors.muted },
    })

    local ctrl = { root = row }

    function ctrl:Update(view)
        gridLbl:SetText(ExpandString("Grid ${size}m (d${depth})", {
            size = fmtNumber(view.gridSize),
            depth = tonumber(view.gridDepth) or 0,
        }))
        brushLbl:SetText(ExpandString("Brush $brush", { brush = capitalize(view.brushLabel or "none") }))
        stepLbl:SetText(ExpandString("Step ${step}m", { step = fmtNumber(view.sculptStep) }))
    end

    return ctrl
end

return Footer
