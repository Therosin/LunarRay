--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/Components/ToastFeed.lua
-- Reusable timed corner notification stack (loot pickups, status alerts, errors, quests).

local UI = require("lib.LunarUI")
local Theme = require("GUI.Components.Theme")

local ToastFeed = UI.Panel:Extend("LunarToastFeed")

function ToastFeed:Init(opts)
    opts = opts or {}
    self._maxVisible = opts.maxVisible or 5
    self._defaultDuration = opts.defaultDuration or 3.5
    self._entries = {}
    self._nextId = 0

    local style = {
        position = "absolute",
        right = opts.right or 16,
        top = opts.top or 16,
        width = opts.width or 280,
        direction = "column",
        gap = 6,
        alignItems = "stretch",
        zIndex = opts.zIndex or 400,
    }
    if opts.style then
        for k, v in pairs(opts.style) do style[k] = v end
    end

    UI.Panel.Init(self, {
        name = opts.name or "lunar_toast_feed",
        visible = opts.visible ~= false,
        pointerEvents = false,
        style = style,
    })
end

function ToastFeed:Push(text, opts)
    opts = opts or {}
    local tone = Theme.ResolveTone(opts.tone or "info")
    local duration = tonumber(opts.duration) or self._defaultDuration
    self._nextId = self._nextId + 1
    local id = self._nextId

    local card = self:Add(UI.Panel({
        name = "toast_" .. tostring(id),
        pointerEvents = false,
        style = {
            padding = { x = 10, y = 7 },
            background = tone.bg,
            borderColor = tone.border,
            borderWidth = 1,
            direction = "column",
            gap = 2,
        },
    }))

    if opts.title and opts.title ~= "" then
        card:Label({
            text = tostring(opts.title),
            style = { fontSize = Theme.FontSize.xs, color = tone.border },
        })
    end

    card:Label({
        text = tostring(text or ""),
        style = { fontSize = Theme.FontSize.sm, color = tone.text },
    })

    self._entries[#self._entries + 1] = {
        id = id,
        el = card,
        remaining = duration,
    }

    while #self._entries > self._maxVisible do
        local oldest = table.remove(self._entries, 1)
        if oldest and oldest.el and not oldest.el.destroyed then
            oldest.el:Destroy()
        end
    end
    return id
end

function ToastFeed:Tick(dt)
    dt = tonumber(dt) or 0
    if dt <= 0 or #self._entries == 0 then return end
    for i = #self._entries, 1, -1 do
        local entry = self._entries[i]
        entry.remaining = entry.remaining - dt
        if entry.remaining <= 0 then
            table.remove(self._entries, i)
            if entry.el and not entry.el.destroyed then
                entry.el:Destroy()
            end
        end
    end
end

function ToastFeed:ClearAll()
    for i = #self._entries, 1, -1 do
        local entry = self._entries[i]
        if entry.el and not entry.el.destroyed then
            entry.el:Destroy()
        end
    end
    self._entries = {}
    return self
end

function ToastFeed:GetCount()
    return #self._entries
end

return ToastFeed
