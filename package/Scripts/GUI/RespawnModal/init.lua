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
-- Derives visibility from both transition events and replicated Vitals snapshots.

local Modal = require("GUI.Components.Modal")
local Theme = require("GUI.Components.Theme")
local Session = require("Core.Session")
local Vitals = require("Core.Vitals")

local RespawnModal = {
    _root = nil,
    _gate = Theme.CreateModalGate("gui_respawn_modal", "Respawn dialog"),
    _subs = {},
    _actorId = nil,
}

local function matchesLocal(actorId)
    if not actorId then return true end
    return Session.SameActor(actorId, RespawnModal._actorId or Session.GetLocalActorId())
end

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
                    Vitals.Respawn(RespawnModal._actorId or Session.GetLocalActorId())
                end,
            },
        },
    })

    if Screen and Screen.AddRoot then
        Screen.AddRoot(RespawnModal._root)
    end

    if #RespawnModal._subs == 0 then
        RespawnModal._subs[#RespawnModal._subs + 1] = Session.On("game.session.ready", function(ctx)
            if ctx and ctx.actorId then
                RespawnModal._actorId = ctx.actorId
            end
        end, "gui_respawn_modal")

        RespawnModal._subs[#RespawnModal._subs + 1] = Session.On("game.vitals.died", function(ctx)
            if matchesLocal(ctx and ctx.actorId) then
                local src = ctx and ctx.source and ExpandString("Defeated by $source", { source = ctx.source }) or "Respawn at your spawn point to continue."
                RespawnModal.Open(src)
            end
        end, "gui_respawn_modal")

        RespawnModal._subs[#RespawnModal._subs + 1] = Session.On("game.vitals.respawned", function(ctx)
            if matchesLocal(ctx and ctx.actorId) then
                RespawnModal.Close()
            end
        end, "gui_respawn_modal")

        RespawnModal._subs[#RespawnModal._subs + 1] = Session.On("game.vitals.changed", function(snap)
            if snap and matchesLocal(snap.actorId) then
                if snap.dead == true and not RespawnModal.IsOpen() then
                    local src = snap.lastDamageSource and ExpandString("Defeated by $source", { source = snap.lastDamageSource }) or "Respawn at your spawn point to continue."
                    RespawnModal.Open(src)
                elseif snap.dead == false and RespawnModal.IsOpen() then
                    RespawnModal.Close()
                end
            end
        end, "gui_respawn_modal")
    end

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
    for i = 1, #RespawnModal._subs do
        Session.Off(RespawnModal._subs[i])
    end
    RespawnModal._subs = {}
    if RespawnModal._root and not RespawnModal._root.destroyed then
        if Screen and Screen.RemoveRoot then Screen.RemoveRoot(RespawnModal._root) end
        RespawnModal._root:Destroy()
    end
    RespawnModal._root = nil
end

return RespawnModal
