--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/VitalsHud/init.lua
-- Componentized HUD overlay displaying all registered vital pools for the local actor.

local UI = require("lib.LunarUI")
local Theme = require("GUI.Components.Theme")
local PoolBar = require("GUI.VitalsHud.components.PoolBar")
local Session = require("Core.Session")
local Vitals = require("Core.Vitals")

local VitalsHud = {
    _root = nil,
    _bars = {},
    _subId = nil,
    _actorId = nil,
}

function VitalsHud.Init(opts)
    opts = opts or {}
    VitalsHud._actorId = opts.actorId or Session.GetLocalActorId()
    if VitalsHud._root and not VitalsHud._root.destroyed then
        VitalsHud.Refresh()
        return VitalsHud
    end

    VitalsHud._bars = {}
    VitalsHud._root = UI.Panel({
        name = "lunar_vitals_hud",
        visible = opts.visible ~= false,
        pointerEvents = false,
        style = {
            position = "absolute",
            left = opts.left or 16,
            bottom = opts.bottom or 16,
            width = opts.width or 220,
            padding = { x = 10, y = 8 },
            gap = 6,
            direction = "column",
            background = Theme.Colors.panel,
            borderColor = Theme.Colors.borderSubtle,
            borderWidth = 1,
        },
    })

    if Screen and Screen.AddRoot then
        Screen.AddRoot(VitalsHud._root)
    end

    VitalsHud._subId = Session.On("game.vitals.changed", function(ctx)
        if not ctx or ctx.actorId == Session.NormalizeActorId(VitalsHud._actorId) then
            VitalsHud.Refresh(ctx)
        end
    end, "gui_vitals_hud")

    VitalsHud.Refresh()
    return VitalsHud
end

function VitalsHud.Refresh(snapshot)
    if not VitalsHud._root or VitalsHud._root.destroyed then return end
    local snap = snapshot or Vitals.GetSnapshot(VitalsHud._actorId)
    local order = snap.order or {}
    local pools = snap.pools or {}

    for i = 1, #order do
        local id = order[i]
        local pool = pools[id]
        if pool then
            local bar = VitalsHud._bars[id]
            if not bar or bar.destroyed then
                bar = PoolBar.Create(pool)
                VitalsHud._root:Add(bar)
                VitalsHud._bars[id] = bar
            end
            bar:SetValue(pool.value, pool.max)
        end
    end
end

function VitalsHud.SetVisible(visible)
    if VitalsHud._root and not VitalsHud._root.destroyed then
        VitalsHud._root:SetVisible(visible == true)
    end
end

function VitalsHud.GetRoot()
    return VitalsHud._root
end

function VitalsHud.Destroy()
    if VitalsHud._subId then
        Session.Off(VitalsHud._subId)
        VitalsHud._subId = nil
    end
    if VitalsHud._root and not VitalsHud._root.destroyed then
        if Screen and Screen.RemoveRoot then Screen.RemoveRoot(VitalsHud._root) end
        VitalsHud._root:Destroy()
    end
    VitalsHud._root = nil
    VitalsHud._bars = {}
end

return VitalsHud
