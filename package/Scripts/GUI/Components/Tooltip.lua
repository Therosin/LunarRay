--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/Components/Tooltip.lua
-- Reusable floating hover detail card for items, recipes, status effects, and stats.

local UI = require("lib.LunarUI")
local Theme = require("GUI.Components.Theme")

local Tooltip = UI.Panel:Extend("LunarTooltip")

function Tooltip:Init(opts)
    opts = opts or {}
    local style = {
        position = "absolute",
        left = 0,
        top = 0,
        minWidth = opts.minWidth or 180,
        maxWidth = opts.maxWidth or 300,
        padding = { x = 10, y = 8 },
        gap = 4,
        direction = "column",
        background = Theme.Colors.panel,
        borderColor = Theme.Colors.borderSelected,
        borderWidth = 1,
        zIndex = opts.zIndex or 900,
    }
    if opts.style then
        for k, v in pairs(opts.style) do style[k] = v end
    end

    UI.Panel.Init(self, {
        name = opts.name or "lunar_tooltip",
        visible = false,
        pointerEvents = false,
        style = style,
    })

    self._titleEl = self:Label({
        text = "",
        style = {
            fontSize = Theme.FontSize.sm,
            color = Theme.Colors.text,
        },
    })

    self._subtitleEl = self:Label({
        text = "",
        visible = false,
        style = {
            fontSize = Theme.FontSize.xs,
            color = Theme.Colors.accent,
        },
    })

    self._bodyEl = self:Label({
        text = "",
        visible = false,
        style = {
            fontSize = Theme.FontSize.xs,
            color = Theme.Colors.muted,
        },
    })
end

function Tooltip:Show(spec, x, y)
    if type(spec) == "string" then
        spec = { title = spec }
    end
    if type(spec) ~= "table" or not spec.title or spec.title == "" then
        return self:Hide()
    end

    self._titleEl:SetText(tostring(spec.title))
    if spec.subtitle and spec.subtitle ~= "" then
        self._subtitleEl:SetText(tostring(spec.subtitle))
        self._subtitleEl:SetVisible(true)
    else
        self._subtitleEl:SetVisible(false)
    end

    if spec.body and spec.body ~= "" then
        self._bodyEl:SetText(tostring(spec.body))
        self._bodyEl:SetVisible(true)
    else
        self._bodyEl:SetVisible(false)
    end

    if x ~= nil and y ~= nil then
        -- Roots position in viewport coordinates; children position relative to
        -- their parent. A tooltip parented inside a window would add the window
        -- origin on top of these coordinates and clip against the window, so a
        -- tooltip must always be a screen root (see Tooltip.Attach).
        local sw = (Screen and Screen.GetWidth and Screen.GetWidth()) or 1280
        local sh = (Screen and Screen.GetHeight and Screen.GetHeight()) or 720
        local w = (self.bounds and self.bounds.width > 0) and self.bounds.width or 220
        local h = (self.bounds and self.bounds.height > 0) and self.bounds.height or 80
        local px, py = math.floor(x + 14), math.floor(y + 16)
        if px + w > sw - 8 then px = math.max(8, math.floor(x - w - 10)) end
        if py + h > sh - 8 then py = math.max(8, math.floor(y - h - 10)) end
        self:SetStyle({ left = px, top = py })
    end
    self:SetVisible(true)
    return self
end

--- Adds the tooltip as a screen root so its viewport coordinates line up.
--- Tooltips must never be win:Add()ed: as a window child the slot's viewport
--- coordinates would be re-based onto the window origin and clipped by the
--- window's overflow, which is exactly the off-window/cut-off symptom.
function Tooltip.Attach(tip)
    if tip and Screen and Screen.AddRoot then
        Screen.AddRoot(tip)
    end
    return tip
end

function Tooltip.Detach(tip)
    if tip and Screen and Screen.RemoveRoot then
        Screen.RemoveRoot(tip)
    end
    return tip
end

function Tooltip:Hide()
    self:SetVisible(false)
    return self
end

return Tooltip
