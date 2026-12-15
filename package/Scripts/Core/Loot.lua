--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Core/Loot.lua
-- Composable weighted, conditional, nested loot tables.
-- Reusable across harvesting/mining, world containers, NPC drops, and quest rewards.

local Session = require("Core.Session")
local Containers = require("Core.Containers")

local Loot = {
    _tables = {},
}

local function normalizeId(id)
    if type(id) ~= "string" then return nil end
    local trimmed = id:match("^%s*(.-)%s*$")
    if not trimmed or trimmed == "" then return nil end
    return trimmed:lower()
end

local function randFloat(rng)
    if type(rng) == "function" then return rng() end
    return math.random()
end

local function randInt(lo, hi, rng)
    lo = math.floor(tonumber(lo) or 1)
    hi = math.floor(tonumber(hi) or lo)
    if hi <= lo then return lo end
    return lo + math.floor(randFloat(rng) * (hi - lo + 1))
end

--- Registers a loot table.
--- @param id string
--- @param spec table { rolls = number|{min,max}, entries = { { item?, table?, weight?, min?, max?, chance?, condition? } } }
function Loot.RegisterTable(id, spec)
    local key = normalizeId(id)
    assert(key, "Loot table requires an id")
    assert(type(spec) == "table" and type(spec.entries) == "table", "Loot table requires entries")
    Loot._tables[key] = {
        id = key,
        rolls = spec.rolls or 1,
        entries = spec.entries,
    }
    return Loot._tables[key]
end

function Loot.GetTable(id)
    local key = normalizeId(id)
    return key and Loot._tables[key] or nil
end

local function rollInternal(tableId, ctx, rng, depth, accum)
    if depth > 8 then return end
    local tbl = Loot.GetTable(tableId)
    if not tbl then return end

    local rolls = 1
    if type(tbl.rolls) == "number" then
        rolls = math.max(0, math.floor(tbl.rolls))
    elseif type(tbl.rolls) == "table" then
        rolls = math.max(0, randInt(tbl.rolls.min or 1, tbl.rolls.max or tbl.rolls.min or 1, rng))
    end

    -- Filter eligible entries
    local pool = {}
    local totalWeight = 0
    for i = 1, #tbl.entries do
        local e = tbl.entries[i]
        local ok = true
        if type(e.condition) == "function" then
            ok = e.condition(ctx or {}) == true
        end
        if ok then
            local w = math.max(0, tonumber(e.weight) or 1)
            if w > 0 then
                pool[#pool + 1] = { entry = e, weight = w }
                totalWeight = totalWeight + w
            end
        end
    end

    if #pool == 0 or totalWeight <= 0 then return end

    for _ = 1, rolls do
        local pick = randFloat(rng) * totalWeight
        local cursor = 0
        local chosen = pool[#pool].entry
        for i = 1, #pool do
            cursor = cursor + pool[i].weight
            if pick <= cursor then
                chosen = pool[i].entry
                break
            end
        end

        local chance = chosen.chance ~= nil and tonumber(chosen.chance) or 1.0
        if chance >= 1.0 or randFloat(rng) <= chance then
            if chosen.table then
                rollInternal(chosen.table, ctx, rng, depth + 1, accum)
            elseif chosen.item then
                local itemKey = normalizeId(chosen.item)
                if itemKey then
                    local count = randInt(chosen.min or chosen.count or 1, chosen.max or chosen.count or chosen.min or 1, rng)
                    if count > 0 then
                        accum[itemKey] = (accum[itemKey] or 0) + count
                    end
                end
            end
        end
    end
end

--- Rolls a loot table and returns an array of { id = itemId, count = n }.
function Loot.Roll(tableId, ctx, rng)
    local accum = {}
    rollInternal(tableId, ctx, rng, 0, accum)
    local drops = {}
    for id, count in pairs(accum) do
        drops[#drops + 1] = { id = id, count = count }
    end
    table.sort(drops, function(a, b) return a.id < b.id end)
    return drops
end

--- Authoritatively rolls a loot table and deposits drops into any container.
function Loot.GrantToContainer(containerId, tableId, ctx, rng)
    if not Session.IsAuthoritative() then return {}, "not authoritative" end
    local drops = Loot.Roll(tableId, ctx, rng)
    local granted = {}
    for i = 1, #drops do
        local d = drops[i]
        local added, overflow = Containers.Add(containerId, d.id, d.count)
        granted[#granted + 1] = { id = d.id, count = added, overflow = overflow }
    end
    if #granted > 0 then
        Session.Dispatch("game.loot.granted", {
            containerId = containerId,
            tableId = normalizeId(tableId),
            actorId = ctx and ctx.actorId or nil,
            drops = granted,
        }, false)
    end
    return granted
end

return Loot
