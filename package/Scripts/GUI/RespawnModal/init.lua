--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/RespawnModal/init.lua
-- Death / respawn overlay composed from GUI.Components.Modal + Theme.CreateModalGate.

local Modal = require("GUI.Components.Modal")
local Theme = require("GUI.Components.Theme")
local Session = require("Core.Session")
local Vitals = require("Core.Vitals")

local RespawnModal = {
    _root = nil,
    _gate = Theme.CreateModalGate(),
    _diedSub = nil,
    _respawnSub = nil,
    _actorId = nil,
}

function RespawnModal.Init(opts)
    opts = opts or {}
    RespawnModal._actorId = opts.actorId or Session.GetLocalActorId()
    if RespawnModal._root and not RespawnModal._root.destroyed then
        return RespawnModal
    end

    RespawnModal._root = Modal({
        name = "lunar_respawn_modal",
        title = opts.title or "You Died",
        titleColor = Theme.Colors.danger,
        borderColor = Theme.Colors.danger,
        message = opts.message or "Respawn at your spawn point to continue.",
        dismissible = false,
        visible = false,
        actions = {
            {
                name = "btn_respawn",
                text = "Respawn",
                tone = "accent",
                width = 140,
                onClick = function()
                    Vitals.Respawn(RespawnModal._actorId)
                end,
            },
        },
    })

    if Screen and Screen.AddRoot then
        Screen.AddRoot(RespawnModal._root)
    end

    RespawnModal._diedSub = Session.On("game.vitals.died", function(ctx)
        if not ctx or ctx.actorId == Session.NormalizeActorId(RespawnModal._actorId) then
            local src = ctx and ctx.source and ("Defeated by " .. tostring(ctx.source)) or "Respawn at your spawn point to continue."
            RespawnModal.Open(src)
        end
    end, "gui_respawn_modal")

    RespawnModal._respawnSub = Session.On("game.vitals.respawned", function(ctx)
        if not ctx or ctx.actorId == Session.NormalizeActorId(RespawnModal._actorId) then
            RespawnModal.Close()
        end
    end, "gui_respawn_modal")

    return RespawnModal
end

function RespawnModal.Open(message)
    if not RespawnModal._root or RespawnModal._root.destroyed then return end
    if message then RespawnModal._root:SetMessage(message) end
    RespawnModal._root:SetVisible(true)
    RespawnModal._gate:Acquire()
end

function RespawnModal.Close()
    if RespawnModal._root and not RespawnModal._root.destroyed then
        RespawnModal._root:SetVisible(false)
    end
    RespawnModal._gate:Release()
end

function RespawnModal.IsOpen()
    return RespawnModal._root ~= nil and not RespawnModal._root.destroyed and RespawnModal._root.visible == true
end

function RespawnModal.GetRoot()
    return RespawnModal._root
end

function RespawnModal.Destroy()
    RespawnModal.Close()
    if RespawnModal._diedSub then Session.Off(RespawnModal._diedSub); RespawnModal._diedSub = nil end
    if RespawnModal._respawnSub then Session.Off(RespawnModal._respawnSub); RespawnModal._respawnSub = nil end
    if RespawnModal._root and not RespawnModal._root.destroyed then
        if Screen and Screen.RemoveRoot then Screen.RemoveRoot(RespawnModal._root) end
        RespawnModal._root:Destroy()
    end
    RespawnModal._root = nil
end

return RespawnModal
