--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/Components/Badge.lua
-- Compact status pill / keybind hint / tag badge built on LunarUI.

local UI = require("lib.LunarUI")
local Theme = require("GUI.Components.Theme")

local Badge = UI.Panel:Extend("LunarBadge")

function Badge:Init(opts)
    opts = opts or {}
    local tone = Theme.ResolveTone(opts.tone)
    local style = {
        direction = "row",
        alignItems = "center",
        justifyContent = "center",
        padding = opts.padding or { x = 7, y = 2 },
        background = opts.background or tone.bg,
        borderColor = opts.borderColor or tone.border,
        borderWidth = opts.borderWidth ~= nil and opts.borderWidth or 1,
        height = opts.height or 20,
    }
    if opts.style then
        for k, v in pairs(opts.style) do style[k] = v end
    end

    UI.Panel.Init(self, {
        name = opts.name,
        visible = opts.visible,
        pointerEvents = opts.pointerEvents == true,
        style = style,
        events = opts.events,
    })

    self._label = self:Label({
        name = opts.labelName,
        text = tostring(opts.text or ""),
        style = {
            fontSize = opts.fontSize or Theme.FontSize.xs,
            color = opts.textColor or tone.text,
            align = "center",
        },
    })
end

function Badge:SetText(text)
    self._label:SetText(tostring(text or ""))
    return self
end

function Badge:GetText()
    return self._label.text
end

function Badge:SetTone(tone)
    local resolved = Theme.ResolveTone(tone)
    self:SetStyle({
        background = resolved.bg,
        borderColor = resolved.border,
    })
    self._label:SetStyle({ color = resolved.text })
    return self
end

return Badge
