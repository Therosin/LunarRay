--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Core/Session.lua
-- Thin runtime adapter bridging standalone vs dedicated-server execution.
-- Delegates directly to engine Net, Server, and PlayerData APIs without
-- introducing a competing transport or replication layer.

local Session = {
    _localActorId = "player:Player01",
    _handlers = {},
    _nextId = 0,
}

function Session.IsStandalone()
    return Net == nil
end

function Session.IsServer()
    return Net ~= nil and Net.IsServer and Net.IsServer() == true
end

function Session.IsClient()
    return Net ~= nil and Net.IsClient and Net.IsClient() == true
end

function Session.IsDedicated()
    return Net ~= nil and Net.IsDedicated and Net.IsDedicated() == true
end

--- True on both standalone hosts and authoritative dedicated servers.
function Session.IsAuthoritative()
    return Session.IsStandalone() or Session.IsServer()
end

function Session.SetLocalActorId(actorId)
    if type(actorId) == "string" and actorId ~= "" then
        Session._localActorId = Session.NormalizeActorId(actorId)
    end
end

function Session.GetLocalActorId()
    return Session._localActorId
end

function Session.NormalizeActorId(actorId)
    if type(actorId) ~= "string" or actorId == "" then
        return Session._localActorId
    end
    if PlayerData and PlayerData.NormalizeActorId then
        return PlayerData.NormalizeActorId(actorId)
    end
    local trimmed = actorId:match("^%s*(.-)%s*$")
    return trimmed ~= "" and trimmed or Session._localActorId
end

--- Resolves an authenticated network peer ID to its actor ID on the server,
--- or returns the local actor ID in standalone mode.
function Session.GetSenderActorId(peerId)
    if Server and Server.GetPlayerByPeer and peerId ~= nil then
        local handle = Server.GetPlayerByPeer(peerId)
        if handle and handle.GetActorId then
            return handle:GetActorId()
        end
        return nil
    end
    if Session.IsStandalone() then
        return Session._localActorId
    end
    return nil
end

--- Resolves an actor ID to a connected peer ID on a dedicated server (nil in standalone).
function Session.GetPeerForActor(actorId)
    if Server and Server.GetPlayer and type(actorId) == "string" then
        local handle = Server.GetPlayer(actorId)
        if handle and handle.GetPeerId then
            return handle:GetPeerId()
        end
    end
    return nil
end

--- Opens a scoped engine Net.Channel when running networked; returns nil in standalone.
function Session.OpenChannel(name, owner)
    if Net and Net.Channel then
        return Net.Channel(name, owner or name)
    end
    return nil
end

--- Subscribes to a gameplay event (both Server.On when present and local listeners).
--- Decision handlers can set ctx.cancel = true (and optional ctx.reason).
function Session.On(eventName, handler, owner)
    assert(type(eventName) == "string" and eventName ~= "", "eventName must be a non-empty string")
    assert(type(handler) == "function", "handler must be a function")
    Session._nextId = Session._nextId + 1
    local id = Session._nextId
    local serverSubId = nil
    if Server and Server.On then
        serverSubId = Server.On(eventName, handler, owner or "session")
    end
    Session._handlers[id] = {
        id = id,
        event = eventName,
        handler = handler,
        owner = owner or "",
        serverSubId = serverSubId,
    }
    return id
end

function Session.Off(id)
    local entry = Session._handlers[id]
    if not entry then return false end
    Session._handlers[id] = nil
    if entry.serverSubId and Server and Server.Off then
        Server.Off(entry.serverSubId)
    end
    return true
end

function Session.ClearOwner(owner)
    if type(owner) ~= "string" or owner == "" then return end
    for id, entry in pairs(Session._handlers) do
        if entry.owner == owner then
            Session._handlers[id] = nil
            if entry.serverSubId and Server and Server.Off then
                Server.Off(entry.serverSubId)
            end
        end
    end
end

--- Dispatches a gameplay event. Uses Server.Dispatch when running on a server host,
--- otherwise invokes registered local handlers in registration order.
--- When decision == true, returns false if any handler sets ctx.cancel = true.
function Session.Dispatch(eventName, ctx, decision)
    ctx = type(ctx) == "table" and ctx or {}
    if Server and Server.Dispatch and eventName:sub(1, 5) == "game." then
        return Server.Dispatch(eventName, ctx, decision == true)
    end

    local ordered = {}
    for _, entry in pairs(Session._handlers) do
        if entry.event == eventName then
            ordered[#ordered + 1] = entry
        end
    end
    table.sort(ordered, function(a, b) return a.id < b.id end)

    for i = 1, #ordered do
        local ok, err = pcall(ordered[i].handler, ctx)
        if not ok then
            if decision then
                ctx.cancel = true
                ctx.reason = ctx.reason or tostring(err)
                return false
            end
        elseif decision and ctx.cancel == true then
            return false
        end
    end
    return true
end

return Session
