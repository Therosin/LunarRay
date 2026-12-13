--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- lib/Inventory.lua
-- Generic, schema-light stackable inventory & equipment slot helper backed by persisted PlayerData.*.
-- Works for players, NPCs, chests, or factions (any actorId string).

local Inventory = {
    _fallback = {},
}

local SECTION_INV = "inventory"
local SECTION_EQUIP = "equipment"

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
    Inventory._fallback[actor] = Inventory._fallback[actor] or {}
    Inventory._fallback[actor][section] = Inventory._fallback[actor][section] or {}
    return Inventory._fallback[actor][section]
end

local function writeSection(actorId, section, tbl)
    local actor = resolveActor(actorId)
    if PlayerData and PlayerData.Set then
        PlayerData.Set(actor, section, tbl)
        return
    end
    Inventory._fallback[actor] = Inventory._fallback[actor] or {}
    Inventory._fallback[actor][section] = tbl
end

function Inventory.GetAll(actorId)
    return readSection(actorId, SECTION_INV)
end

function Inventory.Count(actorId, itemId)
    if type(itemId) ~= "string" or itemId == "" then return 0 end
    local inv = readSection(actorId, SECTION_INV)
    return tonumber(inv[itemId]) or 0
end

function Inventory.Has(actorId, itemId, amount)
    local need = tonumber(amount) or 1
    if need <= 0 then return true end
    return Inventory.Count(actorId, itemId) >= need
end

function Inventory.HasAll(actorId, costMap)
    if type(costMap) ~= "table" then return true end
    for itemId, qty in pairs(costMap) do
        if not Inventory.Has(actorId, itemId, qty) then
            return false
        end
    end
    return true
end

function Inventory.Add(actorId, itemId, amount)
    if type(itemId) ~= "string" or itemId == "" then return 0 end
    local delta = math.floor(tonumber(amount) or 1)
    if delta <= 0 then return Inventory.Count(actorId, itemId) end
    local inv = readSection(actorId, SECTION_INV)
    local nextQty = (tonumber(inv[itemId]) or 0) + delta
    inv[itemId] = nextQty
    writeSection(actorId, SECTION_INV, inv)
    return nextQty
end

function Inventory.Remove(actorId, itemId, amount)
    if type(itemId) ~= "string" or itemId == "" then return false end
    local delta = math.floor(tonumber(amount) or 1)
    if delta <= 0 then return true end
    local inv = readSection(actorId, SECTION_INV)
    local cur = tonumber(inv[itemId]) or 0
    if cur < delta then return false end
    local nextQty = cur - delta
    if nextQty <= 0 then
        inv[itemId] = nil
    else
        inv[itemId] = nextQty
    end
    writeSection(actorId, SECTION_INV, inv)
    return true
end

function Inventory.ConsumeAll(actorId, costMap)
    if type(costMap) ~= "table" then return true end
    if not Inventory.HasAll(actorId, costMap) then return false end
    local inv = readSection(actorId, SECTION_INV)
    for itemId, qty in pairs(costMap) do
        local cur = tonumber(inv[itemId]) or 0
        local nextQty = cur - (math.floor(tonumber(qty) or 1))
        inv[itemId] = nextQty > 0 and nextQty or nil
    end
    writeSection(actorId, SECTION_INV, inv)
    return true
end

function Inventory.Clear(actorId)
    writeSection(actorId, SECTION_INV, {})
end

-- Equipment slots (e.g. "armor", "mainhand", "tool")
function Inventory.GetEquipment(actorId)
    return readSection(actorId, SECTION_EQUIP)
end

function Inventory.GetEquipped(actorId, slotName)
    if type(slotName) ~= "string" or slotName == "" then return nil end
    local eq = readSection(actorId, SECTION_EQUIP)
    return eq[slotName]
end

function Inventory.ResolveId(actorId, itemId)
    if type(itemId) ~= "string" or itemId == "" then return itemId end
    local inv = readSection(actorId, SECTION_INV)
    if inv[itemId] ~= nil then return itemId end
    -- Legacy packs may register a mixed-case spec while the hotbar stores a normalized id,
    -- so match the owned stack key case-insensitively before giving up.
    local lower = itemId:lower()
    for key, qty in pairs(inv) do
        if type(key) == "string" and (tonumber(qty) or 0) > 0 and key:lower() == lower then
            return key
        end
    end
    return itemId
end

function Inventory.Equip(actorId, slotName, itemId, statsModule, itemStats)
    if type(slotName) ~= "string" or slotName == "" or type(itemId) ~= "string" or itemId == "" then
        return false
    end
    local eq = readSection(actorId, SECTION_EQUIP)
    local prev = eq[slotName]
    eq[slotName] = itemId
    writeSection(actorId, SECTION_EQUIP, eq)

    if statsModule and statsModule.RemoveSource then
        local sourceKey = "equip:" .. slotName
        statsModule.RemoveSource(actorId, sourceKey)
        if type(itemStats) == "table" and statsModule.SetModifier then
            for statName, bonus in pairs(itemStats) do
                statsModule.SetModifier(actorId, sourceKey, statName, bonus)
            end
        end
    end

    return true, prev
end

function Inventory.Unequip(actorId, slotName, statsModule)
    if type(slotName) ~= "string" or slotName == "" then return nil end
    local eq = readSection(actorId, SECTION_EQUIP)
    local prev = eq[slotName]
    if not prev then return nil end
    eq[slotName] = nil
    writeSection(actorId, SECTION_EQUIP, eq)

    if statsModule and statsModule.RemoveSource then
        statsModule.RemoveSource(actorId, "equip:" .. slotName)
    end
    return prev
end

return Inventory
