--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/Components/StatBar.lua
-- Reusable horizontal progress / vital bar (HP, stamina, oxygen, XP, crafting, harvesting).

local UI = require("lib.LunarUI")
local Theme = require("GUI.Components.Theme")

local StatBar = UI.Panel:Extend("LunarStatBar")

local function clamp(v, lo, hi)
    if v < lo then return lo end
    if v > hi then return hi end
    return v
end

function StatBar:Init(opts)
    opts = opts or {}
    local style = {
        direction = "column",
        gap = 3,
        alignItems = "stretch",
    }
    if opts.style then
        for k, v in pairs(opts.style) do style[k] = v end
    end

    UI.Panel.Init(self, {
        name = opts.name,
        visible = opts.visible,
        pointerEvents = opts.pointerEvents == true,
        style = style,
    })

    self._value = tonumber(opts.value) or 0
    self._max = math.max(0.0001, tonumber(opts.max) or 100)
    self._fillColor = opts.fillColor or Theme.Colors.accent
    self._warnColor = opts.warnColor
    self._lowColor = opts.lowColor
    self._warnThreshold = opts.warnThreshold or 0.5
    self._lowThreshold = opts.lowThreshold or 0.25
    self._trackColor = opts.trackColor or Theme.Colors.input
    self._showText = opts.showText ~= false
    self._formatter = opts.formatter

    if opts.label or self._showText then
        local header = self:Add(UI.Panel({
            style = {
                direction = "row",
                justifyContent = "space-between",
                alignItems = "center",
            },
        }))
        self._labelEl = header:Label({
            text = tostring(opts.label or ""),
            style = {
                fontSize = opts.fontSize or Theme.FontSize.xs,
                color = opts.labelColor or Theme.Colors.text,
            },
        })
        self._valueEl = header:Label({
            text = "",
            style = {
                fontSize = opts.fontSize or Theme.FontSize.xs,
                color = Theme.Colors.muted,
            },
        })
    end

    local bar = self
    self._track = self:Add(UI.Panel({
        pointerEvents = false,
        style = {
            height = opts.barHeight or 10,
            background = self._trackColor,
            borderColor = opts.borderColor or Theme.Colors.borderSubtle,
            borderWidth = 1,
        },
    }))
    self._track.Draw = function(trackSelf, ctx)
        ctx:Box(trackSelf.bounds, trackSelf.style)
        local r = trackSelf.contentBounds
        local ratio = bar:GetRatio()
        if ratio > 0 and r.width > 0 and r.height > 0 then
            local fillW = math.floor(r.width * ratio + 0.5)
            if fillW > 0 then
                ctx.draw.fill({
                    x = r.x,
                    y = r.y,
                    width = fillW,
                    height = r.height,
                }, bar:_ResolveFillColor(ratio))
            end
        end
    end

    self:SetValue(self._value, self._max)
end

function StatBar:_ResolveFillColor(ratio)
    if self._lowColor and ratio <= self._lowThreshold then
        return self._lowColor
    end
    if self._warnColor and ratio <= self._warnThreshold then
        return self._warnColor
    end
    return self._fillColor
end

function StatBar:GetRatio()
    if self._max <= 0 then return 0 end
    return clamp(self._value / self._max, 0, 1)
end

function StatBar:SetLabel(text)
    if self._labelEl then
        self._labelEl:SetText(tostring(text or ""))
    end
    return self
end

function StatBar:SetFillColor(color)
    self._fillColor = color or Theme.Colors.accent
    return self
end

function StatBar:SetValue(value, maxValue)
    self._value = tonumber(value) or 0
    if maxValue ~= nil then
        self._max = math.max(0.0001, tonumber(maxValue) or 1)
    end
    if self._valueEl and self._showText then
        if type(self._formatter) == "function" then
            self._valueEl:SetText(tostring(self._formatter(self._value, self._max, self:GetRatio())))
        else
            local rv = math.floor(self._value + 0.5)
            local rm = math.floor(self._max + 0.5)
            if rv ~= self._lastDisplayValue or rm ~= self._lastDisplayMax then
                self._lastDisplayValue = rv
                self._lastDisplayMax = rm
                self._valueEl:SetText(ExpandString("$value / $max", {
                    value = rv,
                    max = rm,
                }))
            end
        end
    end
    return self
end

return StatBar
