--[[
  Copyright (C) 2026 Theros <https://github.com/therosin>

  This file is part of LunarRay.

  LunarRay is free software: you can redistribute it and/or modify
  it under the terms of the GNU General Public License as published by
  the Free Software Foundation, either version 3 of the License, or
  (at your option) any later version.

  LunarRay is distributed in the hope that it will be useful,
  but WITHOUT ANY WARRANTY; without even the implied warranty of
  MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
  GNU General Public License for more details.

  You should have received a copy of the GNU General Public License
  along with LunarRay.  If not, see <https://www.gnu.org/licenses/>.
]]

-- Core/WorldEvents.lua
-- Authority-first, PlayerData-persisted event & storylet engine for LunarRay.
-- Bridges lib.WorldEventManager to Core.Session, Core.Stats, Core.Progression,
-- Core.ActorMeta, Core.Inventory, and engine GameKeys.

local Session = require("Core.Session")
local Stats = require("Core.Stats")
local Progression = require("Core.Progression")
local ActorMeta = require("Core.ActorMeta")
local Inventory = require("Core.Inventory")
local WorldEventManager = require("lib.WorldEventManager")

local SECTION_WORLD_EVENTS = "world_events"
local CHANNEL_NAME = "lr:world_events"

local function copy_table(tbl)
    local out = {}
    if type(tbl) == "table" then
        for k, v in pairs(tbl) do
            out[k] = v
        end
    end
    return out
end

local function is_finite_number(v)
    return type(v) == "number" and v == v and v ~= math.huge and v ~= -math.huge
end

local function resolve_actor(actorId)
    return Session.NormalizeActorId(actorId)
end

local function actor_key(actorId)
    return resolve_actor(actorId):lower()
end

local WorldEvents = {
    _fallback = {},
    _clientCache = {},
    _channel = nil,
    _sessionSubs = {},
    _syncSub = nil,
    _playerDataUnsub = nil,
    _initialized = false,
    _reactive = true,
    _triggerLinked = true,
}

local function read_history(actorId)
    local actor = resolve_actor(actorId)
    if Session.IsClient() then
        return copy_table(WorldEvents._clientCache[actor_key(actor)])
    end
    if PlayerData and PlayerData.Get then
        local data = PlayerData.Get(actor, SECTION_WORLD_EVENTS)
        if type(data) == "table" then
            return copy_table(data)
        end
        return {}
    end
    return copy_table(WorldEvents._fallback[actor_key(actor)])
end

local function write_history(actorId, tbl)
    local actor = resolve_actor(actorId)
    local copy = copy_table(tbl)
    if PlayerData and PlayerData.Set then
        PlayerData.Set(actor, SECTION_WORLD_EVENTS, copy)
    else
        WorldEvents._fallback[actor_key(actor)] = copy
    end
end

local function push_to_peer(peerId, actorId)
    if not (WorldEvents._channel and peerId) then return end
    local actor = resolve_actor(actorId)
    WorldEvents._channel.Emit(peerId, "sync", {
        actorId = actor,
        history = read_history(actor),
    })
end

local function sync_actor_if_server(actorId)
    if WorldEvents._channel and Session.IsServer() then
        local actor = resolve_actor(actorId)
        local peerId = Session.GetPeerForActor(actor)
        if peerId then
            push_to_peer(peerId, actor)
        end
    end
end

-- ==================== Built-in LunarRay Condition Evaluators ====================

local function eval_stat(actorId, cond)
    local actual = cond.base and Stats.GetBase(actorId, cond.name) or Stats.Get(actorId, cond.name)
    return WorldEventManager.CompareNumber(actual, cond.value, cond.op)
end

local function eval_progression(actorId, cond)
    local level, xp = Progression.Get(actorId, cond.name)
    local actual = cond.xp == true and xp or level
    return WorldEventManager.CompareNumber(actual, cond.value, cond.op)
end

local function eval_relationship(actorId, cond)
    local actual = ActorMeta.GetRelationship(actorId, cond.name)
    return WorldEventManager.CompareNumber(actual, cond.value, cond.op)
end

local function eval_lore(actorId, cond)
    assert(type(cond.value) == "boolean", "Invalid loreKey condition: boolean value required")
    return ActorMeta.HasLoreKey(actorId, cond.name) == cond.value
end

local function eval_game_key(_, cond)
    assert(type(cond.name) == "string" and cond.name ~= "", "gameKey condition requires a name")
    local key = GameKeys and GameKeys.Get and GameKeys.Get(cond.name) or nil
    if cond.state ~= nil then
        return key ~= nil and key:GetState() == cond.state
    end
    local actual = key and key:GetValue() or nil
    if type(cond.value) == "boolean" then
        if actual == nil then actual = false end
        return actual == cond.value
    elseif is_finite_number(cond.value) then
        if actual == nil then actual = 0 end
        return WorldEventManager.CompareNumber(actual, cond.value, cond.op)
    end
    return actual == cond.value
end

local function eval_item(actorId, cond)
    local actual = Inventory.Count(actorId, cond.name)
    return WorldEventManager.CompareNumber(actual, cond.value, cond.op)
end

local function eval_event(actorId, cond)
    local count = WorldEvents.GetExecutionCount(actorId, cond.name)
    if type(cond.value) == "boolean" then
        return (count > 0) == cond.value
    end
    local expected = cond.value ~= nil and cond.value or 1
    return WorldEventManager.CompareNumber(count, expected, cond.op)
end

local function eval_predicate(actorId, cond)
    local fn = cond.fn or cond.value
    assert(type(fn) == "function", "predicate condition requires a function")
    return not not fn(actorId)
end

local BUILTIN_CONDITIONS = {
    stat = eval_stat,
    attribute = eval_stat,
    progression = eval_progression,
    level = eval_progression,
    relationship = eval_relationship,
    loreKey = eval_lore,
    lore = eval_lore,
    gameKey = eval_game_key,
    item = eval_item,
    event = eval_event,
    executed = eval_event,
    predicate = eval_predicate,
}

WorldEvents._manager = WorldEventManager.new({
    keyOf = actor_key,
    conditions = BUILTIN_CONDITIONS,
    historyStore = {
        getCount = function(subjectKey, eventId)
            local tbl = read_history(subjectKey)
            return tonumber(tbl[eventId]) or 0
        end,
        setCount = function(subjectKey, eventId, count)
            local tbl = read_history(subjectKey)
            tbl[eventId] = count
            write_history(subjectKey, tbl)
        end,
        clear = function(subjectKey, eventId)
            if eventId ~= nil then
                local tbl = read_history(subjectKey)
                if tbl[eventId] ~= nil then
                    tbl[eventId] = nil
                    write_history(subjectKey, tbl)
                end
            else
                write_history(subjectKey, {})
            end
        end,
    },
    beforeTrigger = function(actorId, event)
        local actor = resolve_actor(actorId)
        local ctx = {
            actorId = actor,
            eventId = event:Id(),
            name = event.name,
        }
        local allowed = Session.Dispatch("game.world_events.before_trigger", ctx, true)
        if allowed == false or ctx.cancel == true then
            return false
        end
        return true
    end,
    onTriggered = function(actorId, event, count)
        local actor = resolve_actor(actorId)
        sync_actor_if_server(actor)
        Session.Dispatch("game.world_events.triggered", {
            actorId = actor,
            eventId = event:Id(),
            name = event.name,
            executionCount = count,
        }, false)
    end,
})

-- ==================== Lifecycle ====================

local function on_actor_event(ctx)
    if not WorldEvents._reactive then return end
    if type(ctx) ~= "table" or type(ctx.actorId) ~= "string" or not ctx.actorId:find("%S") then
        return
    end
    WorldEvents._manager.EvaluateReactive(resolve_actor(ctx.actorId), WorldEvents._triggerLinked)
end

local REACTIVE_SECTIONS = {
    relationships = true,
    lore_keys = true,
    stats = true,
}

function WorldEvents.Init(opts)
    if WorldEvents._initialized then return WorldEvents end
    WorldEvents._initialized = true
    opts = opts or {}
    if opts.reactive ~= nil then
        WorldEvents._reactive = opts.reactive == true
    end
    if opts.triggerLinked ~= nil then
        WorldEvents._triggerLinked = opts.triggerLinked == true
    end

    WorldEvents._channel = Session.OpenChannel(CHANNEL_NAME, "core_world_events")
    if WorldEvents._channel then
        if Session.IsClient() then
            WorldEvents._channel.On("sync", function(_, payload)
                if type(payload) ~= "table" or type(payload.actorId) ~= "string" then return end
                local actor = resolve_actor(payload.actorId)
                WorldEvents._clientCache[actor_key(actor)] = copy_table(payload.history)
                Session.Dispatch("game.world_events.synced", {
                    actorId = actor,
                }, false)
            end)
        elseif Session.IsServer() then
            WorldEvents._channel.Handle("request_sync", function(peerId)
                local actor = Session.GetSenderActorId(peerId)
                if not actor then return { ok = false } end
                actor = resolve_actor(actor)
                return {
                    ok = true,
                    actorId = actor,
                    history = read_history(actor),
                }
            end)
        end
    end

    if Session.IsServer() and not WorldEvents._syncSub then
        WorldEvents._syncSub = Session.On("game.session.client_sync", function(ctx)
            if ctx and ctx.peerId and ctx.actorId then
                push_to_peer(ctx.peerId, ctx.actorId)
            end
        end, "core_world_events")
    end

    if Session.IsAuthoritative() then
        local watched = {
            "game.actor_meta.changed",
            "game.stats.changed",
            "game.progression.level_up",
            "game.craft.completed",
            "game.harvest.completed",
            "game.loot.granted",
            "game.inventory.equipment_changed",
        }
        for i = 1, #watched do
            WorldEvents._sessionSubs[#WorldEvents._sessionSubs + 1] =
                Session.On(watched[i], on_actor_event, "core_world_events")
        end

        if PlayerData and PlayerData.OnChanged then
            WorldEvents._playerDataUnsub = PlayerData.OnChanged(function(actorId, section)
                if not WorldEvents._reactive then return end
                if type(actorId) ~= "string" or not actorId:find("%S") then return end
                if not REACTIVE_SECTIONS[section] then return end
                WorldEvents._manager.EvaluateReactive(resolve_actor(actorId), WorldEvents._triggerLinked)
            end)
        end
    end

    return WorldEvents
end

function WorldEvents.Shutdown()
    if WorldEvents._syncSub then
        Session.Off(WorldEvents._syncSub)
        WorldEvents._syncSub = nil
    end
    for i = 1, #WorldEvents._sessionSubs do
        Session.Off(WorldEvents._sessionSubs[i])
    end
    WorldEvents._sessionSubs = {}
    if type(WorldEvents._playerDataUnsub) == "function" then
        pcall(WorldEvents._playerDataUnsub)
    end
    WorldEvents._playerDataUnsub = nil
    if WorldEvents._channel then
        WorldEvents._channel.Close()
        WorldEvents._channel = nil
    end
    WorldEvents._clientCache = {}
    WorldEvents._manager._running = {}
    WorldEvents._manager._reactive = {}
    WorldEvents._initialized = false
end

-- ==================== Registration & Queries ====================

function WorldEvents.Register(spec)
    assert(type(spec) == "table", "WorldEvents.Register expects an event spec table")
    assert(type(spec.id) == "string" and spec.id ~= "", "WorldEvents.Register requires a non-empty string id")
    local id = spec.id
    local wasActive = WorldEvents._manager.IsActive(id)
    if WorldEvents._manager.GetEvent(id) then
        WorldEvents._manager.RemoveEvent(id)
    end
    local shouldActivate
    if spec.active ~= nil then
        shouldActivate = spec.active == true
    else
        shouldActivate = wasActive
    end
    local copy = copy_table(spec)
    copy.replace = true
    copy.active = shouldActivate
    return WorldEvents._manager.AddEvent(copy)
end

WorldEvents.AddEvent = WorldEvents.Register

function WorldEvents.Unregister(id)
    return WorldEvents._manager.RemoveEvent(id)
end

WorldEvents.RemoveEvent = WorldEvents.Unregister

function WorldEvents.Get(id)
    return WorldEvents._manager.GetEvent(id)
end

function WorldEvents.List()
    return WorldEvents._manager.ListEvents()
end

function WorldEvents.Activate(id)
    return WorldEvents._manager.ActivateEvent(id)
end

function WorldEvents.Deactivate(id)
    return WorldEvents._manager.DeactivateEvent(id)
end

function WorldEvents.IsActive(id)
    return WorldEvents._manager.IsActive(id)
end

function WorldEvents.RegisterCondition(typeName, fn)
    WorldEvents._manager.RegisterCondition(typeName, fn)
end

function WorldEvents.MeetsConditions(actorId, conditions)
    if type(actorId) ~= "string" or not actorId:find("%S") then
        return false
    end
    return WorldEvents._manager.MeetsConditions(resolve_actor(actorId), conditions)
end

function WorldEvents.MeetsCriteria(actorId, criteriaMap)
    if type(actorId) ~= "string" or not actorId:find("%S") then
        local out = {}
        for name in pairs(criteriaMap) do
            out[name] = false
        end
        return out
    end
    return WorldEvents._manager.MeetsCriteria(resolve_actor(actorId), criteriaMap)
end

function WorldEvents.Requires(conditions, failureReason)
    assert(type(conditions) == "table" or type(conditions) == "function",
        "WorldEvents.Requires expects a condition list or predicate function")
    local normalized = type(conditions) == "function" and { conditions } or conditions
    return function(actorId)
        if type(actorId) ~= "string" or not actorId:find("%S") then
            return false, "requires an actor"
        end
        if WorldEvents.MeetsConditions(actorId, normalized) then
            return true
        end
        return false, failureReason or "Requirements not met"
    end
end

-- ==================== Evaluation & Execution ====================

function WorldEvents.Check(actorId, withLinkedEvents)
    if not Session.IsAuthoritative() then return {} end
    if type(actorId) ~= "string" or not actorId:find("%S") then return {} end
    return WorldEvents._manager.CheckEvents(resolve_actor(actorId), withLinkedEvents)
end

function WorldEvents.Trigger(actorId, withLinkedEvents)
    if not Session.IsAuthoritative() then return {} end
    if type(actorId) ~= "string" or not actorId:find("%S") then return {} end
    return WorldEvents._manager.TriggerEvents(resolve_actor(actorId), withLinkedEvents)
end

function WorldEvents.TriggerEvent(actorId, eventId, withLinkedEvents, force)
    if not Session.IsAuthoritative() then return false, "not authoritative" end
    if type(actorId) ~= "string" or not actorId:find("%S") then return false, "requires an actor" end
    return WorldEvents._manager.TriggerEvent(resolve_actor(actorId), eventId, withLinkedEvents, force)
end

function WorldEvents.GetPotential(actorId)
    if type(actorId) ~= "string" or not actorId:find("%S") then return {} end
    return WorldEvents._manager.GetPotentialEvents(resolve_actor(actorId))
end

function WorldEvents.GetExecutionCount(actorId, eventId)
    if type(actorId) ~= "string" or not actorId:find("%S") then return 0 end
    return WorldEvents._manager.GetExecutionCount(resolve_actor(actorId), eventId)
end

function WorldEvents.HasExecuted(actorId, eventId)
    return WorldEvents.GetExecutionCount(actorId, eventId) > 0
end

function WorldEvents.ResetHistory(actorId, eventId)
    if not Session.IsAuthoritative() then return false, "not authoritative" end
    if type(actorId) ~= "string" or not actorId:find("%S") then return false, "requires an actor" end
    local actor = resolve_actor(actorId)
    WorldEvents._manager.ResetHistory(actor, eventId)
    sync_actor_if_server(actor)
    return true
end

function WorldEvents.SetReactive(enabled)
    WorldEvents._reactive = enabled == true
end

function WorldEvents.IsReactive()
    return WorldEvents._reactive
end

function WorldEvents.Clear()
    WorldEvents._manager.Clear()
    WorldEvents._fallback = {}
    WorldEvents._clientCache = {}
end

function WorldEvents.GetManager()
    return WorldEvents._manager
end

return WorldEvents
