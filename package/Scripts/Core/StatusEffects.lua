--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Core/StatusEffects.lua
-- Composable timed, stacking, ticking status effects (buffs & debuffs).
-- Automatically binds/cleans up Core.Stats modifiers, persists via PlayerData,
-- and syncs active effects to owning clients over Net.Channel.

local Session = require("Core.Session")
local Stats = require("Core.Stats")

local StatusEffects = {
    _defs = {},
    _active = {},      -- [actorId] = { [effectId] = instance }
    _clientCache = {}, -- [actorId] = { [effectId] = summary }
    _channel = nil,
    _syncSub = nil,
    _tickTask = nil,
    _initialized = false,
}

local SECTION = "status_effects"
local CHANNEL_NAME = "lr:status"
local TICK_MS = 200

local function resolveActor(actorId)
    return Session.NormalizeActorId(actorId)
end

local function sourceKey(effectId)
    return "effect:" .. tostring(effectId)
end

local function loadActorEffects(actorId)
    local actor = resolveActor(actorId)
    if StatusEffects._active[actor] then
        return StatusEffects._active[actor]
    end
    local loaded = {}
    if PlayerData and PlayerData.Get then
        local saved = PlayerData.Get(actor, SECTION)
        if type(saved) == "table" then
            for id, inst in pairs(saved) do
                if type(inst) == "table" and (inst.remaining == nil or inst.remaining > 0) then
                    loaded[id] = {
                        id = id,
                        stacks = math.max(1, tonumber(inst.stacks) or 1),
                        remaining = inst.remaining,
                        duration = inst.duration,
                        tickAccum = 0,
                        source = inst.source,
                        meta = inst.meta,
                    }
                end
            end
        end
    end
    StatusEffects._active[actor] = loaded
    return loaded
end

local function persistActorEffects(actorId)
    local actor = resolveActor(actorId)
    local active = StatusEffects._active[actor] or {}
    if PlayerData and PlayerData.Set then
        local out = {}
        for id, inst in pairs(active) do
            out[id] = {
                id = inst.id,
                stacks = inst.stacks,
                remaining = inst.remaining,
                duration = inst.duration,
                source = inst.source,
                meta = inst.meta,
            }
        end
        PlayerData.Set(actor, SECTION, out)
    end
end

local function applyStatModifiers(actor, def, stacks)
    local src = sourceKey(def.id)
    Stats.RemoveSource(actor, src)
    if type(def.modifiers) == "table" then
        for statName, delta in pairs(def.modifiers) do
            Stats.SetModifier(actor, src, statName, (tonumber(delta) or 0) * stacks)
        end
    end
    if type(def.multipliers) == "table" then
        for statName, mult in pairs(def.multipliers) do
            local m = tonumber(mult) or 1
            local scaled = (stacks <= 1) and m or (m ^ stacks)
            Stats.SetMultiplier(actor, src, statName, scaled)
        end
    end
end

local function buildSummary(actor)
    local active = loadActorEffects(actor)
    local out = {}
    for id, inst in pairs(active) do
        local def = StatusEffects._defs[id]
        out[#out + 1] = {
            id = id,
            name = def and def.name or id,
            tone = def and def.tone or "neutral",
            description = def and def.description or "",
            stacks = inst.stacks,
            remaining = inst.remaining,
            duration = inst.duration,
            tags = def and def.tags or nil,
        }
    end
    table.sort(out, function(a, b) return a.id < b.id end)
    return out
end

local function pushToPeer(peerId, actorId)
    if not (StatusEffects._channel and peerId) then return end
    local actor = resolveActor(actorId)
    StatusEffects._channel.Emit(peerId, "sync", {
        actorId = actor,
        effects = buildSummary(actor),
    })
end

local function syncActor(actor)
    local summary = buildSummary(actor)
    Session.Dispatch("game.status.changed", {
        actorId = actor,
        effects = summary,
    }, false)
    if StatusEffects._channel and Session.IsServer() then
        local peerId = Session.GetPeerForActor(actor)
        if peerId then
            StatusEffects._channel.Emit(peerId, "sync", {
                actorId = actor,
                effects = summary,
            })
        end
    end
end

--- Registers a status effect definition.
--- @param spec table { id, name?, description?, tone?, duration?, maxStacks?, stackPolicy?, tickInterval?, persistOnDeath?, tags?, modifiers?, multipliers?, onApply?, onTick?, onRemove? }
function StatusEffects.Register(spec)
    assert(type(spec) == "table" and type(spec.id) == "string" and spec.id ~= "", "StatusEffect requires an id")
    local id = spec.id:lower()
    local def = {
        id = id,
        name = spec.name or spec.id,
        description = spec.description or "",
        tone = spec.tone or "neutral",
        duration = spec.duration,
        maxStacks = math.max(1, tonumber(spec.maxStacks) or 1),
        stackPolicy = spec.stackPolicy or "refresh",
        tickInterval = tonumber(spec.tickInterval) or 0,
        persistOnDeath = spec.persistOnDeath == true,
        tags = spec.tags or {},
        modifiers = spec.modifiers,
        multipliers = spec.multipliers,
        onApply = spec.onApply,
        onTick = spec.onTick,
        onRemove = spec.onRemove,
    }
    StatusEffects._defs[id] = def
    return def
end

function StatusEffects.GetDefinition(effectId)
    if type(effectId) ~= "string" then return nil end
    return StatusEffects._defs[effectId:lower()]
end

function StatusEffects.Init()
    if StatusEffects._initialized then return StatusEffects end
    StatusEffects._initialized = true
    StatusEffects._channel = Session.OpenChannel(CHANNEL_NAME, "core_status")
    if StatusEffects._channel and Session.IsClient() then
        StatusEffects._channel.On("sync", function(_, payload)
            if type(payload) ~= "table" or type(payload.actorId) ~= "string" then return end
            local actor = resolveActor(payload.actorId)
            StatusEffects._clientCache[actor:lower()] = payload.effects or {}
            Session.Dispatch("game.status.changed", {
                actorId = actor,
                effects = StatusEffects._clientCache[actor:lower()],
            }, false)
        end)
    end
    if Session.IsServer() and not StatusEffects._syncSub then
        StatusEffects._syncSub = Session.On("game.session.client_sync", function(ctx)
            if ctx and ctx.peerId and ctx.actorId then
                pushToPeer(ctx.peerId, ctx.actorId)
            end
        end, "core_status")
    end
    if Session.IsAuthoritative() and Tasks and Tasks.set_interval then
        StatusEffects._tickTask = Tasks.set_interval(function()
            StatusEffects.Tick(TICK_MS / 1000)
        end, TICK_MS)
    end
    return StatusEffects
end

function StatusEffects.Shutdown()
    if StatusEffects._syncSub then
        Session.Off(StatusEffects._syncSub)
        StatusEffects._syncSub = nil
    end
    if StatusEffects._tickTask and Tasks and Tasks.cancel then
        Tasks.cancel(StatusEffects._tickTask)
    end
    StatusEffects._tickTask = nil
    if StatusEffects._channel then
        StatusEffects._channel.Close()
        StatusEffects._channel = nil
    end
    StatusEffects._active = {}
    StatusEffects._clientCache = {}
    StatusEffects._initialized = false
end

function StatusEffects.Apply(actorId, effectId, opts)
    if not Session.IsAuthoritative() then return false, "not authoritative" end
    local def = StatusEffects.GetDefinition(effectId)
    if not def then return false, "unknown status effect: " .. tostring(effectId) end

    opts = opts or {}
    local actor = resolveActor(actorId)
    local duration = opts.duration ~= nil and opts.duration or def.duration
    local addStacks = math.max(1, tonumber(opts.stacks) or 1)

    local ctx = {
        actorId = actor,
        effectId = def.id,
        duration = duration,
        stacks = addStacks,
        source = opts.source,
    }
    if not Session.Dispatch("game.status.before_apply", ctx, true) then
        return false, ctx.reason or "cancelled"
    end

    local active = loadActorEffects(actor)
    local existing = active[def.id]
    if existing then
        if def.stackPolicy == "ignore" then
            return false, "already active"
        elseif def.stackPolicy == "stack" then
            existing.stacks = math.min(def.maxStacks, existing.stacks + ctx.stacks)
            if ctx.duration ~= nil then
                existing.remaining = ctx.duration
                existing.duration = ctx.duration
            end
        elseif def.stackPolicy == "replace" then
            existing.stacks = math.min(def.maxStacks, ctx.stacks)
            existing.remaining = ctx.duration
            existing.duration = ctx.duration
            existing.tickAccum = 0
        else
            existing.stacks = math.max(existing.stacks, math.min(def.maxStacks, ctx.stacks))
            if ctx.duration ~= nil then
                existing.remaining = math.max(existing.remaining or 0, ctx.duration)
                existing.duration = ctx.duration
            end
        end
        existing.source = opts.source or existing.source
        if opts.meta then existing.meta = opts.meta end
    else
        existing = {
            id = def.id,
            stacks = math.min(def.maxStacks, ctx.stacks),
            remaining = ctx.duration,
            duration = ctx.duration,
            tickAccum = 0,
            source = opts.source,
            meta = opts.meta,
        }
        active[def.id] = existing
    end

    applyStatModifiers(actor, def, existing.stacks)
    persistActorEffects(actor)

    if type(def.onApply) == "function" then
        def.onApply(actor, existing)
    end
    Session.Dispatch("game.status.applied", {
        actorId = actor,
        effectId = def.id,
        stacks = existing.stacks,
        remaining = existing.remaining,
    }, false)
    syncActor(actor)
    return true, existing
end

function StatusEffects.Remove(actorId, effectId, reason)
    if not Session.IsAuthoritative() then return false end
    local actor = resolveActor(actorId)
    local id = type(effectId) == "string" and effectId:lower() or ""
    local active = loadActorEffects(actor)
    local inst = active[id]
    if not inst then return false end

    active[id] = nil
    Stats.RemoveSource(actor, sourceKey(id))
    persistActorEffects(actor)

    local def = StatusEffects._defs[id]
    if def and type(def.onRemove) == "function" then
        def.onRemove(actor, inst, reason or "removed")
    end
    Session.Dispatch("game.status.removed", {
        actorId = actor,
        effectId = id,
        reason = reason or "removed",
    }, false)
    syncActor(actor)
    return true
end

function StatusEffects.ClearByTag(actorId, tag, reason)
    if not Session.IsAuthoritative() or type(tag) ~= "string" then return 0 end
    local actor = resolveActor(actorId)
    local active = loadActorEffects(actor)
    local toRemove = {}
    for id in pairs(active) do
        local def = StatusEffects._defs[id]
        if def and def.tags then
            for i = 1, #def.tags do
                if def.tags[i] == tag then
                    toRemove[#toRemove + 1] = id
                    break
                end
            end
        end
    end
    for i = 1, #toRemove do
        StatusEffects.Remove(actor, toRemove[i], reason or ("clear_tag:" .. tag))
    end
    return #toRemove
end

function StatusEffects.ClearOnDeath(actorId)
    if not Session.IsAuthoritative() then return 0 end
    local actor = resolveActor(actorId)
    local active = loadActorEffects(actor)
    local toRemove = {}
    for id in pairs(active) do
        local def = StatusEffects._defs[id]
        if not (def and def.persistOnDeath) then
            toRemove[#toRemove + 1] = id
        end
    end
    for i = 1, #toRemove do
        StatusEffects.Remove(actor, toRemove[i], "death")
    end
    return #toRemove
end

function StatusEffects.Has(actorId, effectId)
    if type(effectId) ~= "string" then return false end
    local id = effectId:lower()
    local list = StatusEffects.GetActive(actorId)
    for i = 1, #list do
        if list[i].id == id then return true end
    end
    return false
end

function StatusEffects.GetStacks(actorId, effectId)
    if type(effectId) ~= "string" then return 0 end
    local id = effectId:lower()
    local list = StatusEffects.GetActive(actorId)
    for i = 1, #list do
        if list[i].id == id then return list[i].stacks or 0 end
    end
    return 0
end

function StatusEffects.GetActive(actorId)
    local actor = resolveActor(actorId)
    if Session.IsClient() then
        return StatusEffects._clientCache[actor:lower()] or {}
    end
    return buildSummary(actor)
end

--- Advances all active status effect timers and periodic ticks by dt seconds.
function StatusEffects.Tick(dt)
    if not Session.IsAuthoritative() then return end
    dt = tonumber(dt) or 0
    if dt <= 0 then return end

    for actor, active in pairs(StatusEffects._active) do
        local expired = {}
        local dirty = false
        for id, inst in pairs(active) do
            local def = StatusEffects._defs[id]
            if def and def.tickInterval and def.tickInterval > 0 and type(def.onTick) == "function" then
                inst.tickAccum = (inst.tickAccum or 0) + dt
                while inst.tickAccum >= def.tickInterval do
                    inst.tickAccum = inst.tickAccum - def.tickInterval
                    def.onTick(actor, inst, def.tickInterval)
                end
            end
            if inst.remaining ~= nil then
                inst.remaining = inst.remaining - dt
                dirty = true
                if inst.remaining <= 0 then
                    expired[#expired + 1] = id
                end
            end
        end
        for i = 1, #expired do
            StatusEffects.Remove(actor, expired[i], "expired")
        end
        if dirty and #expired == 0 then
            persistActorEffects(actor)
            syncActor(actor)
        end
    end
end

return StatusEffects
