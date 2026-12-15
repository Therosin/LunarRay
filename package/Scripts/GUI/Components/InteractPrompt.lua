--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/Components/InteractPrompt.lua
-- Contextual world-interaction prompt: "[E] Open Crate" with optional hold progress bar.

local UI = require("lib.LunarUI")
local Theme = require("GUI.Components.Theme")
local Badge = require("GUI.Components.Badge")
local StatBar = require("GUI.Components.StatBar")

local InteractPrompt = UI.Panel:Extend("LunarInteractPrompt")

function InteractPrompt:Init(opts)
    opts = opts or {}
    local style = {
        position = "absolute",
        alignX = "center",
        bottom = opts.bottom or 120,
        padding = { x = 12, y = 8 },
        gap = 6,
        direction = "column",
        alignItems = "center",
        background = Theme.Colors.panel,
        borderColor = Theme.Colors.border,
        borderWidth = 1,
        minWidth = 180,
    }
    if opts.style then
        for k, v in pairs(opts.style) do style[k] = v end
    end

    UI.Panel.Init(self, {
        name = opts.name or "lunar_interact_prompt",
        visible = false,
        pointerEvents = false,
        style = style,
    })

    local row = self:Add(UI.Panel({
        pointerEvents = false,
        style = {
            direction = "row",
            gap = 8,
            alignItems = "center",
        },
    }))

    self._keyBadge = row:Add(Badge({
        name = "interact_key_badge",
        text = opts.keyHint or "E",
        tone = "accent",
        height = 22,
        padding = { x = 8, y = 2 },
    }))

    self._labelEl = row:Label({
        name = "interact_label",
        text = "",
        style = {
            fontSize = Theme.FontSize.sm,
            color = Theme.Colors.text,
        },
    })

    self._progressBar = self:Add(StatBar({
        name = "interact_progress",
        barHeight = 6,
        showText = false,
        fillColor = Theme.Colors.accent,
        visible = false,
        style = { width = 170 },
    }))
end

function InteractPrompt:Show(opts)
    opts = opts or {}
    self._keyBadge:SetText(tostring(opts.keyHint or "E"))
    self._labelEl:SetText(tostring(opts.label or "Interact"))
    local progress = tonumber(opts.progress)
    if progress and progress > 0 then
        self._progressBar:SetValue(progress, 1)
        self._progressBar:SetVisible(true)
    else
        self._progressBar:SetVisible(false)
    end
    self:SetVisible(true)
    return self
end

function InteractPrompt:Hide()
    self._progressBar:SetVisible(false)
    self:SetVisible(false)
    return self
end

return InteractPrompt
