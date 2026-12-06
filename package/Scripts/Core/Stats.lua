--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- lib/Stats.lua
-- Generic, persisted per-actor numeric stats + named additive modifiers (equipment, buffs, skills).
-- Backed by PlayerData ("stats" and "stat_modifiers").

local Stats = {
    _fallback = {},
}

local SECTION_BASE = "stats"
local SECTION_MODS = "stat_modifiers"

local function resolveActor(actorId)
    return (type(actorId) == "string" and actorId ~= "") and actorId or "player:Player01"
end

local function readSection(actorId, section)
    local actor = resolveActor(actorId)
    if PlayerData and PlayerData.Get then
        local data = PlayerData.Get(actor, section)
        if type(data) == "table" then return data end
        return {}
    end
    Stats._fallback[actor] = Stats._fallback[actor] or {}
    Stats._fallback[actor][section] = Stats._fallback[actor][section] or {}
    return Stats._fallback[actor][section]
end

local function writeSection(actorId, section, tbl)
    local actor = resolveActor(actorId)
    if PlayerData and PlayerData.Set then
        PlayerData.Set(actor, section, tbl)
        return
    end
    Stats._fallback[actor] = Stats._fallback[actor] or {}
    Stats._fallback[actor][section] = tbl
end

function Stats.EnsureDefaults(actorId, defaults)
    if type(defaults) ~= "table" then return end
    local base = readSection(actorId, SECTION_BASE)
    local changed = false
    for k, v in pairs(defaults) do
        if base[k] == nil then
            base[k] = tonumber(v) or 0
            changed = true
        end
    end
    if changed then
        writeSection(actorId, SECTION_BASE, base)
    end
end

function Stats.GetBase(actorId, statName)
    local base = readSection(actorId, SECTION_BASE)
    return tonumber(base[statName]) or 0
end

function Stats.SetBase(actorId, statName, value)
    if type(statName) ~= "string" or statName == "" then return 0 end
    local base = readSection(actorId, SECTION_BASE)
    local n = tonumber(value) or 0
    base[statName] = n
    writeSection(actorId, SECTION_BASE, base)
    return n
end

function Stats.AddBase(actorId, statName, delta)
    return Stats.SetBase(actorId, statName, Stats.GetBase(actorId, statName) + (tonumber(delta) or 0))
end

function Stats.SetModifier(actorId, sourceId, statName, delta)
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
end

function Stats.RemoveSource(actorId, sourceId)
    if type(sourceId) ~= "string" or sourceId == "" then return end
    local mods = readSection(actorId, SECTION_MODS)
    if mods[sourceId] ~= nil then
        mods[sourceId] = nil
        writeSection(actorId, SECTION_MODS, mods)
    end
end

function Stats.Get(actorId, statName)
    local total = Stats.GetBase(actorId, statName)
    local mods = readSection(actorId, SECTION_MODS)
    for _, perSource in pairs(mods) do
        if type(perSource) == "table" and perSource[statName] ~= nil then
            total = total + (tonumber(perSource[statName]) or 0)
        end
    end
    return total
end

function Stats.GetAll(actorId)
    local base = readSection(actorId, SECTION_BASE)
    local mods = readSection(actorId, SECTION_MODS)
    local out = {}
    for k, v in pairs(base) do
        out[k] = tonumber(v) or 0
    end
    for _, perSource in pairs(mods) do
        if type(perSource) == "table" then
            for k, v in pairs(perSource) do
                out[k] = (out[k] or 0) + (tonumber(v) or 0)
            end
        end
    end
    return out
end

return Stats
