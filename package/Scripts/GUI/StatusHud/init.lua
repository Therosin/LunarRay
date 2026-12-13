--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/StatusHud/init.lua
-- Componentized HUD strip showing active status effects for the local actor.

local UI = require("lib.LunarUI")
local EffectPill = require("GUI.StatusHud.components.EffectPill")
local Session = require("Core.Session")
local StatusEffects = require("Core.StatusEffects")

local StatusHud = {
    _root = nil,
    _subId = nil,
    _actorId = nil,
}

function StatusHud.Init(opts)
    opts = opts or {}
    StatusHud._actorId = opts.actorId or Session.GetLocalActorId()
    if StatusHud._root and not StatusHud._root.destroyed then
        StatusHud.Refresh()
        return StatusHud
    end

    StatusHud._root = UI.Panel({
        name = "lunar_status_hud",
        visible = true,
        pointerEvents = false,
        style = {
            position = "absolute",
            left = opts.left or 16,
            top = opts.top or 16,
            direction = "row",
            wrap = true,
            gap = 6,
            maxWidth = opts.maxWidth or 420,
        },
    })

    if Screen and Screen.AddRoot then
        Screen.AddRoot(StatusHud._root)
    end

    StatusHud._subId = Session.On("game.status.changed", function(ctx)
        if not ctx or ctx.actorId == Session.NormalizeActorId(StatusHud._actorId) then
            StatusHud.Refresh(ctx and ctx.effects or nil)
        end
    end, "gui_status_hud")

    StatusHud.Refresh()
    return StatusHud
end

function StatusHud.Refresh(effects)
    if not StatusHud._root or StatusHud._root.destroyed then return end
    StatusHud._root:Clear(true)
    local list = effects or StatusEffects.GetActive(StatusHud._actorId)
    for i = 1, #list do
        StatusHud._root:Add(EffectPill.Create(list[i]))
    end
end

function StatusHud.GetRoot()
    return StatusHud._root
end

function StatusHud.Destroy()
    if StatusHud._subId then
        Session.Off(StatusHud._subId)
        StatusHud._subId = nil
    end
    if StatusHud._root and not StatusHud._root.destroyed then
        if Screen and Screen.RemoveRoot then Screen.RemoveRoot(StatusHud._root) end
        StatusHud._root:Destroy()
    end
    StatusHud._root = nil
end

return StatusHud
