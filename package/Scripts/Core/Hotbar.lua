--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- lib/Hotbar.lua
-- Generic persisted 9-slot quickbar backed by PlayerData ("hotbar").

local Hotbar = {
    SLOT_COUNT = 9,
    _fallback = {},
    _listeners = {},
}

local SECTION = "hotbar"

local function resolveActor(actorId)
    return (type(actorId) == "string" and actorId ~= "") and actorId or "player:Player01"
end

local function readState(actorId)
    local actor = resolveActor(actorId)
    local data
    if PlayerData and PlayerData.Get then
        data = PlayerData.Get(actor, SECTION)
    else
        data = Hotbar._fallback[actor]
    end
    if type(data) ~= "table" then
        data = { active = 1, slots = {} }
    end
    if type(data.slots) ~= "table" then
        data.slots = {}
    end
    local active = math.floor(tonumber(data.active) or 1)
    if active < 1 or active > Hotbar.SLOT_COUNT then active = 1 end
    data.active = active
    return data
end

local function writeState(actorId, state)
    local actor = resolveActor(actorId)
    if PlayerData and PlayerData.Set then
        PlayerData.Set(actor, SECTION, state)
    else
        Hotbar._fallback[actor] = state
    end
    for i = 1, #Hotbar._listeners do
        pcall(Hotbar._listeners[i], actor, state)
    end
end

function Hotbar.OnChanged(fn)
    if type(fn) ~= "function" then return function() end end
    table.insert(Hotbar._listeners, fn)
    return function()
        for i = #Hotbar._listeners, 1, -1 do
            if Hotbar._listeners[i] == fn then
                table.remove(Hotbar._listeners, i)
                break
            end
        end
    end
end

function Hotbar.EnsureDefaults(actorId, defaultItems)
    if type(defaultItems) ~= "table" then return end
    local actor = resolveActor(actorId)
    local alreadyInitialized
    if PlayerData and PlayerData.Has then
        alreadyInitialized = PlayerData.Has(actor, SECTION)
    else
        alreadyInitialized = Hotbar._fallback[actor] ~= nil
    end
    if alreadyInitialized then return end

    local state = readState(actor)
    for i = 1, math.min(Hotbar.SLOT_COUNT, #defaultItems) do
        state.slots[i] = defaultItems[i]
    end
    writeState(actor, state)
end

function Hotbar.GetSlots(actorId)
    return readState(actorId).slots
end

function Hotbar.GetSlot(actorId, index)
    local idx = math.floor(tonumber(index) or 0)
    if idx < 1 or idx > Hotbar.SLOT_COUNT then return nil end
    return readState(actorId).slots[idx]
end

function Hotbar.SetSlot(actorId, index, itemId)
    local idx = math.floor(tonumber(index) or 0)
    if idx < 1 or idx > Hotbar.SLOT_COUNT then return false end
    local state = readState(actorId)
    state.slots[idx] = (type(itemId) == "string" and itemId ~= "") and itemId or nil
    writeState(actorId, state)
    return true
end

function Hotbar.ClearSlot(actorId, index)
    return Hotbar.SetSlot(actorId, index, nil)
end

function Hotbar.GetActiveIndex(actorId)
    return readState(actorId).active
end

function Hotbar.GetActiveItemId(actorId)
    local state = readState(actorId)
    return state.slots[state.active]
end

function Hotbar.Select(actorId, index)
    local idx = math.floor(tonumber(index) or 1)
    if idx < 1 or idx > Hotbar.SLOT_COUNT then return false end
    local state = readState(actorId)
    if state.active == idx then return true end
    state.active = idx
    writeState(actorId, state)
    return true
end

function Hotbar.Cycle(actorId, delta)
    local step = math.floor(tonumber(delta) or 0)
    if step == 0 then return Hotbar.GetActiveIndex(actorId) end
    local state = readState(actorId)
    local nextIdx = ((state.active - 1 + step) % Hotbar.SLOT_COUNT) + 1
    state.active = nextIdx
    writeState(actorId, state)
    return nextIdx
end

return Hotbar
