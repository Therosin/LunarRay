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
-- Wraps the engine's exact Net.Channel JSON string contract (dot-call delegates,
-- (senderPeerId, jsonString) handlers, subscription-ID Off teardown) and
-- establishes the authoritative client join identity handshake.

local Json = require("lib.Json")

local Session = {
    _localActorId = "player:Player01",
    _handlers = {},
    _nextId = 0,
    _channel = nil,
    _initialized = false,
}

local SESSION_CHANNEL = "lr:session"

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

function Session.SameActor(a, b)
    if type(a) ~= "string" or type(b) ~= "string" then return false end
    return Session.NormalizeActorId(a):lower() == Session.NormalizeActorId(b):lower()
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
        if Server.GetPlayers then
            local target = Session.NormalizeActorId(actorId):lower()
            local players = Server.GetPlayers()
            if type(players) == "table" then
                for i = 1, #players do
                    local p = players[i]
                    if p and p.GetActorId and Session.NormalizeActorId(p:GetActorId()):lower() == target then
                        return p:GetPeerId()
                    end
                end
            end
        end
    end
    return nil
end

--- Returns the server-side player handle for an actor if connected.
function Session.GetServerPlayer(actorId)
    if not (Server and Server.GetPlayer and type(actorId) == "string") then return nil end
    local handle = Server.GetPlayer(actorId)
    if handle then return handle end
    if Server.GetPlayers then
        local target = Session.NormalizeActorId(actorId):lower()
        local players = Server.GetPlayers()
        if type(players) == "table" then
            for i = 1, #players do
                local p = players[i]
                if p and p.GetActorId and Session.NormalizeActorId(p:GetActorId()):lower() == target then
                    return p
                end
            end
        end
    end
    return nil
end

--- Entity handles return a tuple. Server players return a table and the
--- standalone player exposes coordinates on PlayerScriptContext.
function Session.IsWithinReach(actorId, entityId, maxRange)
    if type(entityId) ~= "string" or not (Entities and Entities.Get) then
        return false, "target unavailable"
    end
    local ent = Entities.Get(entityId)
    if not ent or not ent:IsValid() then return false, "target entity not found" end
    local player = Session.GetServerPlayer(actorId)
    local pos = player and player:GetPosition() or (Session.IsStandalone() and Player)
    if not pos then return false, "player position unavailable" end
    local x, y, z = ent:GetPosition()
    local dx, dy, dz = pos.x - x, pos.y - y, pos.z - z
    local range = maxRange or 6
    if range >= 0 and dx * dx + dy * dy + dz * dz <= range * range then return true end
    return false, "out of reach"
end

--- Opens a thin JSON adapter over the engine's exact Net.Channel(name, owner) contract:
---   - Dot-calls raw.On / raw.Handle / raw.Emit / raw.Request / raw.Off(subId)
---   - Encodes outgoing tables to JSON strings and decodes incoming JSON strings
---   - Preserves trusted (senderPeerId, payload) argument order
---   - Tracks all subscription IDs and unsubscribes each cleanly in Close()
function Session.OpenChannel(name, owner)
    if Session.IsStandalone() or not (Net and Net.Channel) then
        return nil
    end
    local raw = Net.Channel(name, owner or name)
    if not raw then return nil end

    local subIds = {}
    local closed = false
    local ch = {}

    function ch.On(eventName, handler)
        assert(not closed, "channel closed")
        local subId = raw.On(eventName, function(senderPeerId, jsonStr)
            local payload = nil
            if type(jsonStr) == "string" and jsonStr ~= "" then
                local err
                payload, err = Json.Decode(jsonStr)
                if err then return end
            elseif type(jsonStr) == "table" then
                payload = jsonStr
            end
            handler(senderPeerId, payload)
        end)
        subIds[#subIds + 1] = subId
        return subId
    end

    function ch.Handle(eventName, handler)
        assert(not closed, "channel closed")
        local subId = raw.Handle(eventName, function(senderPeerId, jsonStr)
            local payload = nil
            if type(jsonStr) == "string" and jsonStr ~= "" then
                local err
                payload, err = Json.Decode(jsonStr)
                if err then
                    return Json.Encode({ ok = false, error = err })
                end
            elseif type(jsonStr) == "table" then
                payload = jsonStr
            end
            local ok, res = pcall(handler, senderPeerId, payload)
            if not ok then
                return Json.Encode({ ok = false, error = tostring(res) })
            end
            if type(res) == "string" then
                return res
            end
            return Json.Encode(res ~= nil and res or { ok = true })
        end)
        subIds[#subIds + 1] = subId
        return subId
    end

    function ch.Emit(peerId, eventName, payload)
        if closed then return end
        local encoded = type(payload) == "string" and payload or Json.Encode(payload or {})
        raw.Emit(peerId, eventName, encoded)
    end

    function ch.Request(peerId, eventName, payload, callback, timeoutMs)
        if closed then return end
        local encoded = type(payload) == "string" and payload or Json.Encode(payload or {})
        local cb = function(err, respJson)
            if type(callback) ~= "function" then return end
            if err and err ~= "" then
                callback(err, nil)
                return
            end
            local decoded = nil
            if type(respJson) == "string" and respJson ~= "" then
                local err
                decoded, err = Json.Decode(respJson)
                if err then
                    callback(err, nil)
                    return
                end
            elseif type(respJson) == "table" then
                decoded = respJson
            end
            callback(nil, decoded)
        end
        raw.Request(peerId, eventName, encoded, cb, timeoutMs or 10000)
    end

    function ch.RequestServer(eventName, payload, callback, timeoutMs)
        if not (Net and Net.GetServerPeerId) then
            if type(callback) == "function" then callback("no server peer", nil) end
            return
        end
        ch.Request(Net.GetServerPeerId(), eventName, payload, callback, timeoutMs)
    end

    function ch.Off(subId)
        if subId ~= nil then
            pcall(raw.Off, subId)
            for i = #subIds, 1, -1 do
                if subIds[i] == subId then table.remove(subIds, i); break end
            end
        end
    end

    function ch.Close()
        if closed then return end
        closed = true
        for i = #subIds, 1, -1 do
            pcall(raw.Off, subIds[i])
        end
        subIds = {}
    end

    return ch
end

--- Initializes the session identity & initial-sync handshake channel.
function Session.Init()
    if Session._initialized then return Session end
    Session._initialized = true
    if Session.IsClient() and Net.GetLocalActorId then
        Session.SetLocalActorId(Net.GetLocalActorId())
    end
    Session._channel = Session.OpenChannel(SESSION_CHANNEL, "core_session")
    if Session._channel and Session.IsServer() then
        Session._channel.Handle("hello", function(peerId)
            local rawActor = Session.GetSenderActorId(peerId)
            if not rawActor then return { ok = false, error = "unknown peer" } end
            local actorId = Session.NormalizeActorId(rawActor)
            Session.Dispatch("game.session.client_sync", {
                peerId = peerId,
                actorId = actorId,
            }, false)
            return { ok = true, actorId = actorId }
        end)
    end
    return Session
end

--- Called on a remote client after all subsystem channel listeners are initialized.
--- Acquires the authoritative actor ID from the server and triggers initial snapshot pushes.
function Session.RequestInitialSync(callback)
    if not Session.IsClient() then
        local actor = Session.GetLocalActorId()
        Session.Dispatch("game.session.ready", { actorId = actor }, false)
        if type(callback) == "function" then callback(true, actor) end
        return true
    end
    if not Session._channel then
        Session.Init()
    end
    if not Session._channel then
        if type(callback) == "function" then callback(false, "no session channel") end
        return false
    end
    Session._channel.RequestServer("hello", {}, function(err, res)
        if err or not (type(res) == "table" and res.ok and type(res.actorId) == "string") then
            if type(callback) == "function" then
                callback(false, err or (res and res.error) or "handshake failed")
            end
            return
        end
        Session.SetLocalActorId(res.actorId)
        Session.Dispatch("game.session.ready", { actorId = Session.GetLocalActorId() }, false)
        if type(callback) == "function" then
            callback(true, Session.GetLocalActorId())
        end
    end)
    return true
end

function Session.Shutdown()
    if Session._channel then
        Session._channel.Close()
        Session._channel = nil
    end
    Session._localActorId = "player:Player01"
    Session._initialized = false
end

--- Subscribes to a gameplay event (both Server.On when present and local listeners).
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
            -- Non-decision handlers (HUDs, windows) cannot cancel the event, but
            -- an error there freezes the UI's view of authoritative state. Never
            -- drop it silently.
            print(string.format("[Session] handler for '%s' failed: %s", eventName, tostring(err)))
        elseif decision and ctx.cancel == true then
            return false
        end
    end
    return true
end

return Session
