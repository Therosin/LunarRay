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

-- Core/ActorMeta.lua
-- Authority-aware, PlayerData-persisted per-actor narrative metadata:
--   - Relationships (actor -> target affinity scores + configurable tier labels)
--   - Lore keys (per-actor boolean discovery / story flags)
--   - Attribute delegation to Core.Stats (single source of truth)
--   - Condition & gating helpers compatible with Crafting / Harvesting / WorldEvents

local Session = require("Core.Session")
local Stats = require("Core.Stats")
local WorldEventManager = require("lib.WorldEventManager")

local SECTION_RELATIONSHIPS = "relationships"
local SECTION_LORE_KEYS = "lore_keys"
local CHANNEL_NAME = "lr:actor_meta"

local DEFAULT_RELATIONSHIP_TIERS = {
    { id = "hatred",          label = "Hatred",          min = -10, max = -7 },
    { id = "strong_dislike",  label = "Strong Dislike",  min = -6,  max = -4 },
    { id = "distrust",        label = "Distrust",        min = -3,  max = -1 },
    { id = "neutral",         label = "Neutral",         min = 0,   max = 0  },
    { id = "acquaintance",    label = "Acquaintance",    min = 1,   max = 3  },
    { id = "friendly",        label = "Friendly",        min = 4,   max = 6  },
    { id = "trusted_ally",    label = "Trusted Ally",    min = 7,   max = 8  },
    { id = "close_companion", label = "Close Companion", min = 9,   max = 9  },
    { id = "deep_bond",       label = "Deep Bond",       min = 10,  max = 10 },
}

local function copy_table(tbl)
    local out = {}
    if type(tbl) == "table" then
        for k, v in pairs(tbl) do
            out[k] = v
        end
    end
    return out
end

local function copy_tiers(tiers)
    local out = {}
    for i = 1, #tiers do
        local t = tiers[i]
        out[i] = {
            id = t.id,
            label = t.label,
            min = t.min,
            max = t.max,
        }
    end
    table.sort(out, function(a, b)
        local amin = a.min or -math.huge
        local bmin = b.min or -math.huge
        if amin ~= bmin then return amin < bmin end
        return (a.max or math.huge) < (b.max or math.huge)
    end)
    return out
end

local ActorMeta = {
    _fallback = {},
    _clientCache = {},
    _channel = nil,
    _syncSub = nil,
    _initialized = false,
    _tiers = copy_tiers(DEFAULT_RELATIONSHIP_TIERS),
    _bounds = { min = nil, max = nil },
}

local function is_finite_number(v)
    return type(v) == "number" and v == v and v ~= math.huge and v ~= -math.huge
end

local function resolve_actor(actorId)
    return Session.NormalizeActorId(actorId)
end

local function client_key(actorId)
    return resolve_actor(actorId):lower()
end

local function normalize_key(key, label)
    assert(type(key) == "string", (label or "key") .. " must be a string")
    local trimmed = key:match("^%s*(.-)%s*$")
    assert(trimmed ~= "", (label or "key") .. " must be non-empty")
    return trimmed
end

local function fallback_sections(actor)
    local key = actor:lower()
    ActorMeta._fallback[key] = ActorMeta._fallback[key] or {}
    return ActorMeta._fallback[key]
end

local function read_section(actorId, section)
    local actor = resolve_actor(actorId)
    if Session.IsClient() then
        local cached = ActorMeta._clientCache[client_key(actor)]
        return copy_table(cached and cached[section])
    end
    if PlayerData and PlayerData.Get then
        local data = PlayerData.Get(actor, section)
        if type(data) == "table" then
            return copy_table(data)
        end
        return {}
    end
    return copy_table(fallback_sections(actor)[section])
end

local function write_section(actorId, section, tbl)
    local actor = resolve_actor(actorId)
    local copy = copy_table(tbl)
    if PlayerData and PlayerData.Set then
        PlayerData.Set(actor, section, copy)
    else
        fallback_sections(actor)[section] = copy
    end
end

local function push_to_peer(peerId, actorId)
    if not (ActorMeta._channel and peerId) then return end
    local actor = resolve_actor(actorId)
    ActorMeta._channel.Emit(peerId, "sync", {
        actorId = actor,
        relationships = read_section(actor, SECTION_RELATIONSHIPS),
        loreKeys = read_section(actor, SECTION_LORE_KEYS),
    })
end

local function sync_actor_if_server(actorId)
    if ActorMeta._channel and Session.IsServer() then
        local actor = resolve_actor(actorId)
        local peerId = Session.GetPeerForActor(actor)
        if peerId then
            push_to_peer(peerId, actor)
        end
    end
end

-- ==================== Lifecycle ====================

function ActorMeta.Init()
    if ActorMeta._initialized then return ActorMeta end
    ActorMeta._initialized = true

    ActorMeta._channel = Session.OpenChannel(CHANNEL_NAME, "core_actor_meta")
    if ActorMeta._channel then
        if Session.IsClient() then
            ActorMeta._channel.On("sync", function(_, payload)
                if type(payload) ~= "table" or type(payload.actorId) ~= "string" then return end
                local actor = resolve_actor(payload.actorId)
                ActorMeta._clientCache[client_key(actor)] = {
                    [SECTION_RELATIONSHIPS] = copy_table(payload.relationships),
                    [SECTION_LORE_KEYS] = copy_table(payload.loreKeys),
                }
                Session.Dispatch("game.actor_meta.synced", {
                    actorId = actor,
                }, false)
            end)
        elseif Session.IsServer() then
            ActorMeta._channel.Handle("request_sync", function(peerId)
                local actor = Session.GetSenderActorId(peerId)
                if not actor then return { ok = false } end
                actor = resolve_actor(actor)
                return {
                    ok = true,
                    actorId = actor,
                    relationships = read_section(actor, SECTION_RELATIONSHIPS),
                    loreKeys = read_section(actor, SECTION_LORE_KEYS),
                }
            end)
        end
    end

    if Session.IsServer() and not ActorMeta._syncSub then
        ActorMeta._syncSub = Session.On("game.session.client_sync", function(ctx)
            if ctx and ctx.peerId and ctx.actorId then
                push_to_peer(ctx.peerId, ctx.actorId)
            end
        end, "core_actor_meta")
    end

    return ActorMeta
end

function ActorMeta.Shutdown()
    if ActorMeta._syncSub then
        Session.Off(ActorMeta._syncSub)
        ActorMeta._syncSub = nil
    end
    if ActorMeta._channel then
        ActorMeta._channel.Close()
        ActorMeta._channel = nil
    end
    ActorMeta._clientCache = {}
    ActorMeta._initialized = false
end

-- ==================== Attribute Delegation (Core.Stats) ====================

function ActorMeta.GetAttribute(actorId, name)
    return Stats.Get(actorId, name)
end

function ActorMeta.GetBaseAttribute(actorId, name)
    return Stats.GetBase(actorId, name)
end

function ActorMeta.SetAttribute(actorId, name, value)
    return Stats.SetBase(actorId, name, value)
end

function ActorMeta.AddAttribute(actorId, name, delta)
    return Stats.AddBase(actorId, name, delta)
end

-- ==================== Relationships ====================

function ActorMeta.SetRelationshipTiers(tiers)
    assert(type(tiers) == "table" and #tiers > 0, "SetRelationshipTiers expects a non-empty array of tier definitions")
    for i = 1, #tiers do
        local t = tiers[i]
        assert(type(t) == "table" and type(t.id) == "string" and t.id ~= "", "Each relationship tier requires an id")
        if t.min ~= nil then assert(is_finite_number(t.min), "Tier min must be finite") end
        if t.max ~= nil then assert(is_finite_number(t.max), "Tier max must be finite") end
        if t.min ~= nil and t.max ~= nil then assert(t.min <= t.max, "Tier min must be <= max") end
    end
    ActorMeta._tiers = copy_tiers(tiers)
end

function ActorMeta.GetRelationshipTiers()
    return copy_tiers(ActorMeta._tiers)
end

function ActorMeta.SetRelationshipBounds(minVal, maxVal)
    if minVal ~= nil then assert(is_finite_number(minVal), "Minimum relationship bound must be finite") end
    if maxVal ~= nil then assert(is_finite_number(maxVal), "Maximum relationship bound must be finite") end
    if minVal ~= nil and maxVal ~= nil then
        assert(minVal <= maxVal, "Minimum relationship bound must be <= maximum bound")
    end
    ActorMeta._bounds = { min = minVal, max = maxVal }
end

function ActorMeta.GetRelationshipBounds()
    return ActorMeta._bounds.min, ActorMeta._bounds.max
end

local function clamp_relationship(value)
    local minVal, maxVal = ActorMeta._bounds.min, ActorMeta._bounds.max
    if minVal ~= nil and value < minVal then value = minVal end
    if maxVal ~= nil and value > maxVal then value = maxVal end
    return value
end

function ActorMeta.DescribeRelationship(value)
    assert(is_finite_number(value), "DescribeRelationship expects a finite number")
    local tiers = ActorMeta._tiers
    local chosen = tiers[#tiers]
    for i = 1, #tiers do
        local t = tiers[i]
        local lo = t.min or -math.huge
        local hi = t.max or math.huge
        if value >= lo and value <= hi then
            chosen = t
            break
        end
        if value < lo then
            chosen = tiers[i > 1 and (i - 1) or 1]
            break
        end
    end
    return {
        id = chosen.id,
        label = chosen.label or chosen.id,
        min = chosen.min,
        max = chosen.max,
    }
end

function ActorMeta.GetRelationship(actorId, targetId)
    local target = normalize_key(targetId, "relationship target")
    local tbl = read_section(actorId, SECTION_RELATIONSHIPS)
    return tonumber(tbl[target]) or 0
end

function ActorMeta.GetAllRelationships(actorId)
    return read_section(actorId, SECTION_RELATIONSHIPS)
end

function ActorMeta.GetRelationshipTier(actorId, targetId)
    return ActorMeta.DescribeRelationship(ActorMeta.GetRelationship(actorId, targetId))
end

function ActorMeta.SetRelationship(actorId, targetId, value)
    local target = normalize_key(targetId, "relationship target")
    if not Session.IsAuthoritative() then
        return ActorMeta.GetRelationship(actorId, target)
    end
    assert(is_finite_number(value), "Relationship value must be a finite number")
    local actor = resolve_actor(actorId)
    local newValue = clamp_relationship(value)
    local tbl = read_section(actor, SECTION_RELATIONSHIPS)
    local oldValue = tonumber(tbl[target]) or 0
    if oldValue == newValue and tbl[target] ~= nil then
        return newValue
    end
    tbl[target] = newValue
    write_section(actor, SECTION_RELATIONSHIPS, tbl)
    sync_actor_if_server(actor)
    if oldValue ~= newValue then
        local tier = ActorMeta.DescribeRelationship(newValue)
        Session.Dispatch("game.actor_meta.relationship_changed", {
            actorId = actor,
            target = target,
            oldValue = oldValue,
            newValue = newValue,
            tier = tier,
        }, false)
        Session.Dispatch("game.actor_meta.changed", {
            actorId = actor,
            dataType = "relationship",
            key = target,
            oldValue = oldValue,
            newValue = newValue,
        }, false)
    end
    return newValue
end

function ActorMeta.AddRelationship(actorId, targetId, delta)
    assert(is_finite_number(delta), "Relationship delta must be a finite number")
    local current = ActorMeta.GetRelationship(actorId, targetId)
    return ActorMeta.SetRelationship(actorId, targetId, current + delta)
end

function ActorMeta.ClearRelationship(actorId, targetId)
    local target = normalize_key(targetId, "relationship target")
    if not Session.IsAuthoritative() then return false end
    local actor = resolve_actor(actorId)
    local tbl = read_section(actor, SECTION_RELATIONSHIPS)
    if tbl[target] == nil then return false end
    local oldValue = tonumber(tbl[target]) or 0
    tbl[target] = nil
    write_section(actor, SECTION_RELATIONSHIPS, tbl)
    sync_actor_if_server(actor)
    if oldValue ~= 0 then
        local tier = ActorMeta.DescribeRelationship(0)
        Session.Dispatch("game.actor_meta.relationship_changed", {
            actorId = actor,
            target = target,
            oldValue = oldValue,
            newValue = 0,
            tier = tier,
        }, false)
        Session.Dispatch("game.actor_meta.changed", {
            actorId = actor,
            dataType = "relationship",
            key = target,
            oldValue = oldValue,
            newValue = 0,
        }, false)
    end
    return true
end

-- ==================== Lore Keys ====================

function ActorMeta.HasLoreKey(actorId, key)
    local k = normalize_key(key, "lore key")
    local tbl = read_section(actorId, SECTION_LORE_KEYS)
    return tbl[k] == true
end

ActorMeta.GetLoreKey = ActorMeta.HasLoreKey

function ActorMeta.GetAllLoreKeys(actorId)
    return read_section(actorId, SECTION_LORE_KEYS)
end

function ActorMeta.SetLoreKey(actorId, key, value)
    local k = normalize_key(key, "lore key")
    assert(type(value) == "boolean", "Lore key value must be a boolean")
    if not Session.IsAuthoritative() then
        return ActorMeta.HasLoreKey(actorId, k)
    end
    local actor = resolve_actor(actorId)
    local tbl = read_section(actor, SECTION_LORE_KEYS)
    local oldValue = tbl[k] == true
    if oldValue == value and tbl[k] ~= nil then
        return value
    end
    tbl[k] = value
    write_section(actor, SECTION_LORE_KEYS, tbl)
    sync_actor_if_server(actor)
    if oldValue ~= value then
        Session.Dispatch("game.actor_meta.lore_changed", {
            actorId = actor,
            key = k,
            oldValue = oldValue,
            newValue = value,
        }, false)
        Session.Dispatch("game.actor_meta.changed", {
            actorId = actor,
            dataType = "loreKey",
            key = k,
            oldValue = oldValue,
            newValue = value,
        }, false)
    end
    return value
end

function ActorMeta.ClearLoreKey(actorId, key)
    local k = normalize_key(key, "lore key")
    if not Session.IsAuthoritative() then return false end
    local actor = resolve_actor(actorId)
    local tbl = read_section(actor, SECTION_LORE_KEYS)
    if tbl[k] == nil then return false end
    local oldValue = tbl[k] == true
    tbl[k] = nil
    write_section(actor, SECTION_LORE_KEYS, tbl)
    sync_actor_if_server(actor)
    if oldValue ~= false then
        Session.Dispatch("game.actor_meta.lore_changed", {
            actorId = actor,
            key = k,
            oldValue = oldValue,
            newValue = false,
        }, false)
        Session.Dispatch("game.actor_meta.changed", {
            actorId = actor,
            dataType = "loreKey",
            key = k,
            oldValue = oldValue,
            newValue = false,
        }, false)
    end
    return true
end

-- ==================== Condition & Gating Helpers ====================

local function eval_stat(actorId, cond)
    local actual = cond.base and Stats.GetBase(actorId, cond.name) or Stats.Get(actorId, cond.name)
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

local function eval_game_key(actorId, cond)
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

local EVALUATORS = {
    attribute = eval_stat,
    stat = eval_stat,
    relationship = eval_relationship,
    loreKey = eval_lore,
    lore = eval_lore,
    gameKey = eval_game_key,
}

ActorMeta._evaluators = EVALUATORS

function ActorMeta.MeetsConditions(actorId, conditions)
    if type(actorId) ~= "string" or not actorId:find("%S") then
        return false
    end
    return WorldEventManager.MeetsConditions(resolve_actor(actorId), conditions, EVALUATORS)
end

function ActorMeta.MeetsCriteria(actorId, criteriaMap)
    if type(actorId) ~= "string" or not actorId:find("%S") then
        local out = {}
        for name in pairs(criteriaMap) do
            out[name] = false
        end
        return out
    end
    return WorldEventManager.MeetsCriteria(resolve_actor(actorId), criteriaMap, EVALUATORS)
end

function ActorMeta.Requires(conditions, failureReason)
    assert(type(conditions) == "table" or type(conditions) == "function",
        "ActorMeta.Requires expects a condition list or predicate function")
    local normalized = type(conditions) == "function" and { conditions } or conditions
    return function(actorId)
        if type(actorId) ~= "string" or not actorId:find("%S") then
            return false, "requires an actor"
        end
        if ActorMeta.MeetsConditions(actorId, normalized) then
            return true
        end
        return false, failureReason or "Requirements not met"
    end
end

return ActorMeta
