--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Core/Stamina.lua
-- Bridges the movement controller's stamina simulation to Core.Stats/Vitals.
--
-- The controller (scripts/Core/Player.lua) owns drain, regen and gating so that
-- client prediction replays it deterministically. It cannot see Core modules, so
-- this module is the other half of the bridge:
--   stats (max_stamina, stamina_regen, move_speed, jump_height)
--     -> controller node configuration
--   controller node stamina -> Vitals pool (HUD, sync, persistence)
-- The Vitals write is authority-only; clients run the same controller locally
-- and receive the authoritatively synced pool for display.

local Session = require("Core.Session")
local Stats = require("Core.Stats")
local Vitals = require("Core.Vitals")

local Stamina = {
    _task = nil,
    _last = {},
    _respawnSub = nil,
    _initialized = false,
}

local TICK_MS = 200
local SYNC_EPSILON = 0.5
local DEFAULT_MAX = 100

local function readStamina(node)
    if type(node.GetStamina) == "function" then
        return tonumber(node:GetStamina()) or 0
    end
    return tonumber(node.stamina) or 0
end

local function configure(node, maxStamina, regen, moveScale, jumpScale)
    if type(node.ConfigureResources) == "function" then
        node:ConfigureResources(maxStamina, regen, moveScale, jumpScale)
        return
    end
    node.stamina_max = maxStamina
    node.stamina_regen = regen
    node.move_speed_scale = moveScale
    node.jump_height_scale = jumpScale
end

local function syncActor(actor, node)
    if not node then return end
    local all = Stats.GetAll(actor)

    -- Same fallback as Vitals.GetMax: an unseeded or non-positive cap means the
    -- content never registered max_stamina, so use the pool default.
    local maxStamina = tonumber(all.max_stamina) or 0
    if maxStamina <= 0 then maxStamina = DEFAULT_MAX end
    local regen = tonumber(all.stamina_regen) or 0
    local moveScale = (tonumber(all.move_speed) or 100) / 100
    local jumpScale = (tonumber(all.jump_height) or 100) / 100

    configure(node, maxStamina, regen, moveScale, jumpScale)

    if not Session.IsAuthoritative() then return end

    local current = readStamina(node)
    local previous = Stamina._last[actor]
    if previous == nil or math.abs(current - previous) >= SYNC_EPSILON then
        Stamina._last[actor] = current
        Vitals.Set(actor, "stamina", current)
    end
end

local function eachPlayer(fn)
    if Session.IsServer() then
        local players = Server and Server.GetPlayers and Server.GetPlayers()
        if type(players) == "table" then
            for i = 1, #players do
                local handle = players[i]
                if handle and type(handle.GetActorId) == "function" then
                    fn(Session.NormalizeActorId(handle:GetActorId()), handle)
                end
            end
        end
        return
    end
    -- Standalone and graphical client: this process owns exactly one player.
    if Player then
        fn(Session.GetLocalActorId(), Player)
    end
end

local function refillNode(node)
    if not node then return end
    if type(node.RefillStamina) == "function" then
        node:RefillStamina()
    else
        node.stamina = node.stamina_max
    end
end

--- Pushes stat-driven configuration to every local controller and mirrors the
--- authoritative stamina value back into Core.Vitals.
function Stamina.Sync()
    eachPlayer(syncActor)
end

--- Refills one actor's controller stamina (respawn). The mirror would otherwise
--- write the pre-death value straight back over Vitals.Respawn's refill.
function Stamina.Refill(actorId)
    local target = Session.NormalizeActorId(actorId)
    eachPlayer(function(actor, node)
        if not Session.SameActor(actor, target) then return end
        refillNode(node)
        Stamina._last[actor] = readStamina(node)
        if Session.IsAuthoritative() then
            Vitals.Set(actor, "stamina", readStamina(node))
        end
    end)
end

function Stamina.Init()
    if Stamina._initialized then return Stamina end
    Stamina._initialized = true
    if not Stamina._respawnSub then
        Stamina._respawnSub = Session.On("game.vitals.respawned", function(ctx)
            if ctx and type(ctx.actorId) == "string" then
                Stamina.Refill(ctx.actorId)
            end
        end, "core_stamina")
    end
    if Tasks and Tasks.set_interval then
        Stamina._task = Tasks.set_interval(function()
            Stamina.Sync()
        end, TICK_MS)
    end
    Stamina.Sync()
    return Stamina
end

function Stamina.Shutdown()
    if Stamina._task and Tasks and Tasks.cancel then
        Tasks.cancel(Stamina._task)
    end
    Stamina._task = nil
    if Stamina._respawnSub then
        Session.Off(Stamina._respawnSub)
        Stamina._respawnSub = nil
    end
    Stamina._last = {}
    Stamina._initialized = false
end

return Stamina
