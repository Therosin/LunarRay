--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

local UI = require("lib.LunarUI")
local Theme = require("GUI.Components.Theme")
local StatBar = require("GUI.Components.StatBar")
local Session = require("Core.Session")
local Progression = require("Core.Progression")
local Engineering = require("Core.Engineering")
local Notifications = require("GUI.Notifications")

local ScreenUI = {}
local gate = Theme.CreateModalGate("gui_progression", "Engineering progress")
local root, bar, summary, sub, previous
local rows = {}

function ScreenUI.IsOpen()
    return root ~= nil and root.visible == true
end

local function refresh()
    local level, xp, threshold = Progression.Get(Session.GetLocalActorId(), "engineering")
    if previous and level > previous then
        Notifications.Push(Engineering.milestones[level].label, {
            title = ExpandString("Engineering $level", { level = level }),
            tone = "success",
        })
    end
    previous = level
    if not root then return end
    bar:SetValue(xp, threshold or xp)
    summary:SetText(ExpandString("Level $level   /   +$bonus workshop speed", {
        level = level,
        bonus = level * Engineering.speed,
    }))
    for i, row in ipairs(rows) do
        local reached = level >= i
        row:SetText(reached and "Unlocked" or ExpandString("$xp XP", { xp = Engineering.milestones[i].xp }))
        row:SetStyle({ color = reached and Theme.Colors.success or Theme.Colors.muted })
    end
end

function ScreenUI.Init()
    if sub then return end
    sub = Session.On("game.stats.changed", function(ctx)
        if Session.SameActor(ctx.actorId, Session.GetLocalActorId()) then refresh() end
    end, "gui_progression")
    if Session.IsAuthoritative() then refresh() end
end

function ScreenUI.Open()
    if not root then
        root = UI.Window({
            name = "lunar_progression", title = "Engineering", visible = false, resizable = false,
            style = { position = "absolute", alignX = "center", alignY = "center",
                width = 480, height = 366, direction = "column", padding = 16, gap = 12,
                background = Theme.Colors.panel, borderColor = Theme.Colors.border, borderWidth = 1 },
            events = { Closed = function() gate:Release() end },
        })
        summary = root:Label({ text = "", style = { fontSize = Theme.FontSize.lg, color = Theme.Colors.text } })
        bar = root:Add(StatBar({ label = "Experience", barHeight = 10, fillColor = Theme.Colors.accent }))
        for i, milestone in ipairs(Engineering.milestones) do
            local row = root:Add(UI.Panel({ style = { direction = "row", padding = 10, height = 38,
                justifyContent = "space-between", alignItems = "center", background = Theme.Colors.surface } }))
            row:Label({ text = i .. "    " .. milestone.label, style = { color = Theme.Colors.text, fontSize = 14 } })
            rows[i] = row:Label({ text = "", style = { fontSize = 13 } })
        end
        root:Label({ text = "Extract copper (+5 XP) or smelt an ingot (+10 XP).",
            style = { fontSize = 13, color = Theme.Colors.muted } })
        root:Label({ text = "Use the field kit in Inventory to set up your workshop.",
            style = { fontSize = 13, color = Theme.Colors.muted } })
        Screen.AddRoot(root)
    end
    refresh()
    root:SetVisible(true)
    gate:Acquire()
end

function ScreenUI.Close()
    if root then root:SetVisible(false) end
    gate:Release()
end

function ScreenUI.Destroy()
    ScreenUI.Close()
    if sub then Session.Off(sub) end
    if root then Screen.RemoveRoot(root) root:Destroy() end
    root, bar, summary, sub, previous = nil, nil, nil, nil, nil
    rows = {}
end

return ScreenUI
