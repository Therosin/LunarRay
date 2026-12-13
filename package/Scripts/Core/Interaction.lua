--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Core/Interaction.lua
-- Unified interactable registry for entities, containers, devices, NPCs, and pickups.
-- Supports tap & hold durations, contextual prompts, Access checks, and MP Net.Interact routing.

local Session = require("Core.Session")

local Interaction = {
    _byTarget = {},  -- [targetId] = spec
    _byPrefab = {},  -- [prefabId] = spec
    _channel = nil,
    _initialized = false,
}

local CHANNEL_NAME = "lr:interact"

local function resolveSpec(targetId)
    if type(targetId) ~= "string" or targetId == "" then return nil end
    if Interaction._byTarget[targetId] then
        return Interaction._byTarget[targetId]
    end
    if Entities and Entities.Get then
        local ent = Entities.Get(targetId)
        if ent and ent.prefabId and Interaction._byPrefab[ent.prefabId] then
            return Interaction._byPrefab[ent.prefabId]
        end
    end
    return nil
end

--- Registers an interactable handler for a specific entity or target ID.
--- @param targetId string
--- @param spec table { label?, keyHint?, holdDuration?, range?, accessAction?, onInteract(actorId, targetId, ctx) }
function Interaction.Register(targetId, spec)
    assert(type(targetId) == "string" and targetId ~= "", "targetId required")
    assert(type(spec) == "table", "spec table required")
    Interaction._byTarget[targetId] = {
        label = spec.label or "Interact",
        keyHint = spec.keyHint or "E",
        holdDuration = math.max(0, tonumber(spec.holdDuration) or 0),
        range = tonumber(spec.range) or 5.0,
        accessAction = spec.accessAction,
        onInteract = spec.onInteract,
    }
    return Interaction._byTarget[targetId]
end

--- Registers a default interactable handler for all entities spawned from a prefab ID.
function Interaction.RegisterPrefab(prefabId, spec)
    assert(type(prefabId) == "string" and prefabId ~= "", "prefabId required")
    assert(type(spec) == "table", "spec table required")
    Interaction._byPrefab[prefabId] = {
        label = spec.label or "Interact",
        keyHint = spec.keyHint or "E",
        holdDuration = math.max(0, tonumber(spec.holdDuration) or 0),
        range = tonumber(spec.range) or 5.0,
        accessAction = spec.accessAction,
        onInteract = spec.onInteract,
    }
    return Interaction._byPrefab[prefabId]
end

function Interaction.Unregister(targetId)
    Interaction._byTarget[targetId] = nil
end

function Interaction.GetPrompt(targetId)
    local spec = resolveSpec(targetId)
    if not spec then return nil end
    return {
        targetId = targetId,
        label = spec.label,
        keyHint = spec.keyHint,
        holdDuration = spec.holdDuration,
    }
end

function Interaction.Init()
    if Interaction._initialized then return Interaction end
    Interaction._initialized = true
    Interaction._channel = Session.OpenChannel(CHANNEL_NAME, "core_interaction")
    if Interaction._channel and Session.IsServer() then
        Interaction._channel:Handle("use", function(req, peerId)
            local actor = Session.GetSenderActorId(peerId)
            if not actor or type(req) ~= "table" then return { ok = false, error = "invalid" } end
            local ok, err = Interaction.TryInteract(actor, req.targetId, req.ctx)
            return { ok = ok, error = err }
        end)
    end
    return Interaction
end

function Interaction.Shutdown()
    if Interaction._channel and Interaction._channel.Off then
        Interaction._channel:Off()
    end
    Interaction._channel = nil
    Interaction._initialized = false
end

--- Authoritative interaction execution with Access check and cancellable before hook.
function Interaction.TryInteract(actorId, targetId, ctx)
    if not Session.IsAuthoritative() then return false, "not authoritative" end
    local actor = Session.NormalizeActorId(actorId)
    local spec = resolveSpec(targetId)
    if not spec then return false, "not interactable" end

    if spec.accessAction and Access and Access.Can then
        if not Access.Can(actor, targetId, spec.accessAction) then
            return false, "access denied"
        end
    end

    local eventCtx = {
        actorId = actor,
        targetId = targetId,
        label = spec.label,
        extra = ctx,
    }
    if not Session.Dispatch("game.interaction.before", eventCtx, true) then
        return false, eventCtx.reason or "cancelled"
    end

    if type(spec.onInteract) == "function" then
        local ok, err = spec.onInteract(actor, targetId, eventCtx)
        if ok == false then
            return false, err or "interaction failed"
        end
    end

    Session.Dispatch("game.interaction.completed", eventCtx, false)
    return true
end

--- Client-side entry point: sends via Net.Interact / channel in MP, or executes locally in standalone.
function Interaction.Request(targetId, ctx, callback)
    if Session.IsClient() then
        if Interaction._channel then
            Interaction._channel:Request("use", { targetId = targetId, ctx = ctx }, function(res)
                if type(callback) == "function" then
                    callback(res and res.ok == true, res and res.error or nil)
                end
            end)
            return true
        end
        if Net and Net.Interact then
            Net.Interact(targetId, callback or function() end)
            return true
        end
        return false, "no network transport"
    end

    local ok, err = Interaction.TryInteract(Session.GetLocalActorId(), targetId, ctx)
    if type(callback) == "function" then
        callback(ok, err)
    end
    return ok, err
end

return Interaction
