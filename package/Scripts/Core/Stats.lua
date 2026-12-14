--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Core/Stats.lua
-- Authority-aware, persisted per-actor numeric stats with named additive and multiplicative modifiers.
-- Backed by PlayerData ("stats", "stat_modifiers", "stat_multipliers") and synced over Net.Channel in MP.

local Session = require("Core.Session")

local Stats = {
    _fallback = {},
    _clientCache = {},
    _defs = {},
    _defOrder = {},
    _channel = nil,
    _syncSub = nil,
    _initialized = false,
}

local SECTION_BASE = "stats"
local SECTION_MODS = "stat_modifiers"
local SECTION_MULTS = "stat_multipliers"
local CHANNEL_NAME = "lr:stats"

local function resolveActor(actorId)
    return Session.NormalizeActorId(actorId)
end

local function clientKey(actorId)
    return resolveActor(actorId):lower()
end

local function fallbackSections(actor)
    local key = actor:lower()
    Stats._fallback[key] = Stats._fallback[key] or {}
    return Stats._fallback[key]
end

local function readSection(actorId, section)
    local actor = resolveActor(actorId)
    if Session.IsClient() then
        local cached = Stats._clientCache[clientKey(actor)]
        return cached and cached[section] or {}
    end
    if PlayerData and PlayerData.Get then
        local data = PlayerData.Get(actor, section)
        if type(data) == "table" then return data end
        return {}
    end
    return fallbackSections(actor)[section] or {}
end

local function writeSection(actorId, section, tbl)
    local actor = resolveActor(actorId)
    if PlayerData and PlayerData.Set then
        PlayerData.Set(actor, section, tbl)
    else
        fallbackSections(actor)[section] = tbl
    end
end

local function pushToPeer(peerId, actorId)
    if not (Stats._channel and peerId) then return end
    local actor = resolveActor(actorId)
    Stats._channel.Emit(peerId, "sync", {
        actorId = actor,
        base = readSection(actor, SECTION_BASE),
        mods = readSection(actor, SECTION_MODS),
        mults = readSection(actor, SECTION_MULTS),
    })
end

local function notifyChanged(actorId, statName)
    local actor = resolveActor(actorId)
    local snapshot = Stats.GetAll(actor)
    Session.Dispatch("game.stats.changed", {
        actorId = actor,
        stat = statName,
        stats = snapshot,
    }, false)

    if Stats._channel and Session.IsServer() then
        local peerId = Session.GetPeerForActor(actor)
        if peerId then
            pushToPeer(peerId, actor)
        end
    end
end

--- Registers stat metadata. Content may re-register the same id to override it;
--- `Stats.RegisterDefaults` is the canonical set and is idempotent.
--- @param spec table { id, label?, group?, unit?, default?, min?, max?, precision?, scale?, hidden? }
function Stats.RegisterStat(spec)
    assert(type(spec) == "table" and type(spec.id) == "string" and spec.id ~= "", "stat id required")
    local id = spec.id:match("^%s*(.-)%s*$"):lower()
    assert(id ~= "", "stat id required")
    if not Stats._defs[id] then
        Stats._defOrder[#Stats._defOrder + 1] = id
    end
    local default = tonumber(spec.default) or 0
    if default ~= default or default == math.huge or default == -math.huge then default = 0 end
    Stats._defs[id] = {
        id = id,
        label = spec.label or id,
        group = spec.group or "Other",
        unit = spec.unit or "",
        default = default,
        min = tonumber(spec.min),
        max = tonumber(spec.max),
        precision = tonumber(spec.precision) or 0,
        scale = tonumber(spec.scale) or 1,
        hidden = spec.hidden == true,
    }
    return Stats._defs[id]
end

function Stats.GetDef(statName)
    if type(statName) ~= "string" then return nil end
    return Stats._defs[statName:lower()]
end

--- Definition order, i.e. the canonical display order.
function Stats.GetDefs()
    local out = {}
    for i = 1, #Stats._defOrder do
        out[i] = Stats._defs[Stats._defOrder[i]]
    end
    return out
end

local DEFAULT_GROUP_ORDER = { Vitals = 1, Combat = 2, Movement = 3, Work = 4, Meta = 5, Other = 6 }
Stats.DEFAULT_GROUP_ORDER = DEFAULT_GROUP_ORDER

--- The canonical player stat set. Every entry either has a live consumer or is
--- the documented foundation for one; stats whose systems do not exist yet live
--- in Vitals/Items content, not here.
function Stats.RegisterDefaults()
    local defs = {
        -- Vitals
        { id = "max_hp", label = "Max health", group = "Vitals", default = 100, precision = 0 },
        { id = "hp_regen", label = "Health regen", group = "Vitals", unit = "/s", default = 0, precision = 1 },
        { id = "max_stamina", label = "Max stamina", group = "Vitals", default = 100, precision = 0 },
        { id = "stamina_regen", label = "Stamina regen", group = "Vitals", unit = "/s", default = 14, precision = 1 },

        -- Combat
        { id = "armor", label = "Armor", group = "Combat", default = 0, precision = 0 },
        { id = "physical_resist", label = "Physical resist", group = "Combat", unit = "%", default = 0, precision = 0, scale = 100, min = -1, max = 0.9 },

        -- Movement (percent of engine.toml tuning; 100 is a no-op)
        { id = "move_speed", label = "Move speed", group = "Movement", unit = "%", default = 100, precision = 0 },
        { id = "jump_height", label = "Jump height", group = "Movement", unit = "%", default = 100, precision = 0 },

        -- Work
        { id = "build_speed", label = "Build speed", group = "Work", unit = "%", default = 100, precision = 0 },
        { id = "max_carry_weight", label = "Carry capacity", group = "Work", unit = " kg", default = 60, precision = 0 },

        -- Meta
        { id = "reach_bonus", label = "Reach bonus", group = "Meta", unit = " m", default = 0, precision = 1 },

        -- Legacy: current health lives in Core.Vitals, not in a stat. Kept
        -- registered (hidden) so old saves do not show a dead key.
        { id = "hp", label = "Health (legacy)", group = "Vitals", default = 0, hidden = true },
    }
    for i = 1, #defs do
        Stats.RegisterStat(defs[i])
    end
    return Stats
end

function Stats.Init(opts)
    if Stats._initialized then return Stats end
    Stats._initialized = true
    opts = opts or {}
    if opts.registerDefaults ~= false then
        Stats.RegisterDefaults()
    end
    Stats._channel = Session.OpenChannel(CHANNEL_NAME, "core_stats")
    if Stats._channel then
        if Session.IsClient() then
            Stats._channel.On("sync", function(_, payload)
                if type(payload) ~= "table" or type(payload.actorId) ~= "string" then return end
                local actor = resolveActor(payload.actorId)
                Stats._clientCache[clientKey(actor)] = {
                    [SECTION_BASE] = payload.base or {},
                    [SECTION_MODS] = payload.mods or {},
                    [SECTION_MULTS] = payload.mults or {},
                }
                Session.Dispatch("game.stats.changed", {
                    actorId = actor,
                    stats = Stats.GetAll(actor),
                }, false)
            end)
        elseif Session.IsServer() then
            Stats._channel.Handle("request_sync", function(peerId)
                local actor = Session.GetSenderActorId(peerId)
                if not actor then return { ok = false } end
                actor = resolveActor(actor)
                return {
                    ok = true,
                    actorId = actor,
                    base = readSection(actor, SECTION_BASE),
                    mods = readSection(actor, SECTION_MODS),
                    mults = readSection(actor, SECTION_MULTS),
                }
            end)
        end
    end

    if Session.IsServer() and not Stats._syncSub then
        Stats._syncSub = Session.On("game.session.client_sync", function(ctx)
            if ctx and ctx.peerId and ctx.actorId then
                pushToPeer(ctx.peerId, ctx.actorId)
            end
        end, "core_stats")
    end
    return Stats
end

function Stats.Shutdown()
    if Stats._syncSub then
        Session.Off(Stats._syncSub)
        Stats._syncSub = nil
    end
    if Stats._channel then
        Stats._channel.Close()
        Stats._channel = nil
    end
    Stats._clientCache = {}
    Stats._initialized = false
end

--- Seeds every registered stat a actor does not have yet, then applies any
--- explicit overrides. An override replaces a value this call just seeded
--- (content pinning a different starting value) but never a value the actor
--- already had, so saved progress is not reset.
function Stats.EnsureDefaults(actorId, defaults)
    if not Session.IsAuthoritative() then return end
    local base = readSection(actorId, SECTION_BASE)
    local changed = false
    local seeded = {}
    local function seed(key, value)
        if base[key] == nil then
            local n = tonumber(value)
            if n and n == n and n ~= math.huge and n ~= -math.huge then
                base[key] = n
                seeded[key] = true
                changed = true
            end
        end
    end
    for i = 1, #Stats._defOrder do
        local def = Stats._defs[Stats._defOrder[i]]
        if def and not def.hidden then seed(def.id, def.default) end
    end
    if type(defaults) == "table" then
        for k, v in pairs(defaults) do
            local n = tonumber(v)
            if n and n == n and n ~= math.huge and n ~= -math.huge
                and (base[k] == nil or seeded[k]) then
                base[k] = n
                changed = true
            end
        end
    end
    if changed then
        writeSection(actorId, SECTION_BASE, base)
        notifyChanged(actorId, nil)
    end
end

function Stats.GetBase(actorId, statName)
    local base = readSection(actorId, SECTION_BASE)
    return tonumber(base[statName]) or 0
end

function Stats.SetBase(actorId, statName, value)
    if not Session.IsAuthoritative() then return Stats.GetBase(actorId, statName) end
    if type(statName) ~= "string" or statName == "" then return 0 end
    local base = readSection(actorId, SECTION_BASE)
    local n = tonumber(value) or 0
    if base[statName] ~= n then
        base[statName] = n
        writeSection(actorId, SECTION_BASE, base)
        notifyChanged(actorId, statName)
    end
    return n
end

function Stats.AddBase(actorId, statName, delta)
    return Stats.SetBase(actorId, statName, Stats.GetBase(actorId, statName) + (tonumber(delta) or 0))
end

--- Replace an entire derived source, removing bonuses retired by content changes.
function Stats.ReplaceModifiers(actorId, sourceId, values)
    if not Session.IsAuthoritative() then return end
    local mods = readSection(actorId, SECTION_MODS)
    local old, replacement = mods[sourceId] or {}, {}
    local changed = false
    for key, value in pairs(values) do
        if value ~= 0 then
            replacement[key] = value
            if old[key] ~= value then changed = true end
        end
    end
    for key in pairs(old) do
        if replacement[key] == nil then changed = true end
    end
    if not changed then return end
    mods[sourceId] = next(replacement) and replacement or nil
    writeSection(actorId, SECTION_MODS, mods)
    notifyChanged(actorId, nil)
end

function Stats.SetModifier(actorId, sourceId, statName, delta)
    if not Session.IsAuthoritative() then return end
    if type(sourceId) ~= "string" or sourceId == "" or type(statName) ~= "string" or statName == "" then return end
    local mods = readSection(actorId, SECTION_MODS)
    mods[sourceId] = type(mods[sourceId]) == "table" and mods[sourceId] or {}
    local n = tonumber(delta) or 0
    if n == 0 then
        mods[sourceId][statName] = nil
    else
        mods[sourceId][statName] = n
    end
    writeSection(actorId, SECTION_MODS, mods)
    notifyChanged(actorId, statName)
end

--- Sets a multiplicative modifier (e.g. 1.25 = +25%, 0.5 = -50%; 1.0 removes it).
function Stats.SetMultiplier(actorId, sourceId, statName, multiplier)
    if not Session.IsAuthoritative() then return end
    if type(sourceId) ~= "string" or sourceId == "" or type(statName) ~= "string" or statName == "" then return end
    local mults = readSection(actorId, SECTION_MULTS)
    mults[sourceId] = type(mults[sourceId]) == "table" and mults[sourceId] or {}
    local n = tonumber(multiplier) or 1
    if math.abs(n - 1) < 1e-6 then
        mults[sourceId][statName] = nil
    else
        mults[sourceId][statName] = n
    end
    writeSection(actorId, SECTION_MULTS, mults)
    notifyChanged(actorId, statName)
end

function Stats.RemoveSource(actorId, sourceId)
    if not Session.IsAuthoritative() then return end
    if type(sourceId) ~= "string" or sourceId == "" then return end
    local changed = false
    local mods = readSection(actorId, SECTION_MODS)
    if mods[sourceId] ~= nil then
        mods[sourceId] = nil
        writeSection(actorId, SECTION_MODS, mods)
        changed = true
    end
    local mults = readSection(actorId, SECTION_MULTS)
    if mults[sourceId] ~= nil then
        mults[sourceId] = nil
        writeSection(actorId, SECTION_MULTS, mults)
        changed = true
    end
    if changed then
        notifyChanged(actorId, nil)
    end
end

local function calculate(statName, base, mods, mults)
    local total = tonumber(base[statName]) or 0
    for _, perSource in pairs(mods) do
        if type(perSource) == "table" and perSource[statName] ~= nil then
            total = total + (tonumber(perSource[statName]) or 0)
        end
    end
    local product = 1
    for _, perSource in pairs(mults) do
        if type(perSource) == "table" and perSource[statName] ~= nil then
            product = product * (tonumber(perSource[statName]) or 1)
        end
    end
    return total * product
end

function Stats.Get(actorId, statName)
    return calculate(statName, readSection(actorId, SECTION_BASE),
        readSection(actorId, SECTION_MODS), readSection(actorId, SECTION_MULTS))
end

function Stats.GetAll(actorId)
    local base = readSection(actorId, SECTION_BASE)
    local mods = readSection(actorId, SECTION_MODS)
    local mults = readSection(actorId, SECTION_MULTS)
    local keys = {}
    for k in pairs(base) do keys[k] = true end
    for _, perSource in pairs(mods) do
        if type(perSource) == "table" then
            for k in pairs(perSource) do keys[k] = true end
        end
    end
    for _, perSource in pairs(mults) do
        if type(perSource) == "table" then
            for k in pairs(perSource) do keys[k] = true end
        end
    end
    local out = {}
    for k in pairs(keys) do
        out[k] = calculate(k, base, mods, mults)
    end
    return out
end

return Stats
