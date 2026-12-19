--[[
  Copyright (C) 2026 Theros <https://github.com/therosin>

  This file is part of LunarRay.

  LunarRay is free software: you can redistribute it and/or modify
  it under the terms of the GNU General Public License as published by
  the Free Software Foundation, either version 3 of the License, or
  (at your option) any later version.
--]]

-- Core/Hotbar.lua
-- Generic persisted 9-slot quickbar backed by PlayerData ("hotbar").
--
-- Named profiles:
--   * The legacy/default profile uses the existing "hotbar" PlayerData section.
--   * A named profile uses "hotbar:<profile>".
--   * Runtime profile selection is per actor and is not coupled to any context system.

local Hotbar = {
    SLOT_COUNT = 9,
    _pageCount = 1,
    _actors = {},
    _fallback = {},
    _profiles = {},
    _listeners = {},
}

local DEFAULT_PROFILE = "default"

local function resolveActor(actorId)
    local actor = type(actorId) == "string" and actorId:match("^%s*(.-)%s*$") or ""
    if actor == "" then actor = "player:Player01" end
    if PlayerData and PlayerData.NormalizeActorId then
        return PlayerData.NormalizeActorId(actor)
    end
    return actor:upper()
end

local function normalizeProfile(profileName)
    if profileName == nil then
        return DEFAULT_PROFILE
    end
    if type(profileName) ~= "string" then
        return nil
    end
    local trimmed = profileName:match("^%s*(.-)%s*$")
    if not trimmed or trimmed == "" then
        return nil
    end
    return trimmed:lower()
end

local function selectedProfile(actor)
    return Hotbar._profiles[actor] or DEFAULT_PROFILE
end

local function sectionForProfile(profile)
    if profile == DEFAULT_PROFILE then
        return "hotbar"
    end
    return "hotbar:" .. profile
end

local function stateForPage(data, page)
    local state = data.pages[page]
    if type(state) ~= "table" then
        state = { active = 1, slots = {} }
        data.pages[page] = state
    end
    if type(state.slots) ~= "table" then state.slots = {} end
    local active = tonumber(state.active) or 1
    if active ~= active or active == math.huge or active == -math.huge then active = 1 end
    active = math.floor(active)
    state.active = (active >= 1 and active <= Hotbar.SLOT_COUNT) and active or 1
    return state
end

-- Page 1 retains the legacy top-level fields for existing stored records.
-- Reading does not persist an empty section, so EnsureDefaults can still
-- distinguish a new profile from an intentionally empty one.
local function readState(actorId, profileName)
    local actor = resolveActor(actorId)
    local profile = profileName == nil and selectedProfile(actor) or normalizeProfile(profileName)
    if not profile then return nil end
    Hotbar._actors[actor] = true

    local data
    if PlayerData and PlayerData.Get then
        data = PlayerData.Get(actor, sectionForProfile(profile))
    else
        local profiles = Hotbar._fallback[actor]
        data = profiles and profiles[profile]
    end
    if type(data) ~= "table" then data = {} end
    if type(data.pages) ~= "table" then data.pages = {} end
    if type(data.pages[1]) ~= "table" then
        data.pages[1] = { active = data.active, slots = data.slots }
    end

    local page = tonumber(data.activePage) or 1
    if page ~= page or page == math.huge or page == -math.huge then page = 1 end
    page = math.max(1, math.min(Hotbar._pageCount, math.floor(page)))
    return stateForPage(data, page), data, page
end

local function notify(actor, state, profile)
    local snapshot = {}
    for i = 1, #Hotbar._listeners do
        snapshot[i] = Hotbar._listeners[i]
    end

    for i = 1, #snapshot do
        local fn = snapshot[i]
        if type(fn) == "function" then
            local ok, err = pcall(fn, actor, state, profile)
            if not ok then
                print("[Hotbar] OnChanged listener failed: " .. tostring(err))
            end
        end
    end
end

local function writeState(actorId, state, data, profileName)
    local actor = resolveActor(actorId)
    local profile = profileName == nil and selectedProfile(actor) or normalizeProfile(profileName)
    if not profile then return end

    -- Keep the original fields as a page-1 compatibility view. The tables are
    -- acyclic; PlayerData serializes each occurrence independently.
    local first = stateForPage(data, 1)
    data.active = first.active
    data.slots = first.slots
    if PlayerData and PlayerData.Set then
        PlayerData.Set(actor, sectionForProfile(profile), data)
    else
        Hotbar._fallback[actor] = Hotbar._fallback[actor] or {}
        Hotbar._fallback[actor][profile] = data
    end
    notify(actor, state, profile)
end

local function positiveInteger(value)
    return type(value) == "number" and value == value and value ~= math.huge
        and value ~= -math.huge and value >= 1 and value == math.floor(value)
end

function Hotbar.Init(opts)
    if opts ~= nil and type(opts) ~= "table" then return false end
    if opts and opts.pageCount ~= nil then
        if not positiveInteger(opts.pageCount) then return false end
        if opts.pageCount ~= Hotbar._pageCount then
            local actors = {}
            for actor in pairs(Hotbar._actors) do
                actors[#actors + 1] = actor
            end
            Hotbar._pageCount = opts.pageCount
            for _, actor in ipairs(actors) do
                local state = readState(actor)
                notify(actor, state, selectedProfile(actor))
            end
        end
    end
    return Hotbar
end

function Hotbar.GetPageCount(actorId)
    return Hotbar._pageCount
end

function Hotbar.GetPage(actorId)
    local _, _, page = readState(actorId)
    return page
end

function Hotbar.SetPage(actorId, page)
    if not positiveInteger(page) or page > Hotbar._pageCount then return false end
    local _, data, current = readState(actorId)
    if current == page then return true end
    data.activePage = page
    local state = stateForPage(data, page)
    writeState(actorId, state, data)
    return true
end

function Hotbar.CyclePage(actorId, delta)
    local step = tonumber(delta) or 0
    if step ~= step or step == math.huge or step == -math.huge then step = 0 end
    step = math.floor(step)
    local page = Hotbar.GetPage(actorId)
    local nextPage = ((page - 1 + step) % Hotbar._pageCount) + 1
    Hotbar.SetPage(actorId, nextPage)
    return nextPage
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

function Hotbar.GetProfile(actorId)
    local actor = resolveActor(actorId)
    return selectedProfile(actor)
end

function Hotbar.SetProfile(actorId, profileName)
    local actor = resolveActor(actorId)
    local profile = normalizeProfile(profileName)
    if not profile then
        return false
    end

    if selectedProfile(actor) == profile then
        return true
    end

    if profile == DEFAULT_PROFILE then
        Hotbar._profiles[actor] = nil
    else
        Hotbar._profiles[actor] = profile
    end

    notify(actor, readState(actor), profile)
    return true
end

function Hotbar.Shutdown()
    Hotbar._profiles = {}
    Hotbar._pageCount = 1
    Hotbar._actors = {}
    Hotbar._fallback = {}
    Hotbar._listeners = {}
    return Hotbar
end

function Hotbar.EnsureDefaults(actorId, defaultItems, profileName)
    if type(defaultItems) ~= "table" then return false end
    local actor = resolveActor(actorId)

    local profile
    if profileName == nil then
        profile = selectedProfile(actor)
    else
        profile = normalizeProfile(profileName)
        if not profile then
            return false
        end
    end

    local alreadyInitialized
    local section = sectionForProfile(profile)
    if PlayerData and PlayerData.Has then
        alreadyInitialized = PlayerData.Has(actor, section)
    else
        local profiles = Hotbar._fallback[actor]
        alreadyInitialized = profiles ~= nil and profiles[profile] ~= nil
    end
    if alreadyInitialized then return true end

    local state, data = readState(actor, profile)
    for i = 1, math.min(Hotbar.SLOT_COUNT, #defaultItems) do
        state.slots[i] = defaultItems[i]
    end
    writeState(actor, state, data, profile)
    return true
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
    local state, data = readState(actorId)
    state.slots[idx] = (type(itemId) == "string" and itemId ~= "") and itemId or nil
    writeState(actorId, state, data)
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
    local state, data = readState(actorId)
    if state.active == idx then return true end
    state.active = idx
    writeState(actorId, state, data)
    return true
end

function Hotbar.Cycle(actorId, delta)
    local step = math.floor(tonumber(delta) or 0)
    if step == 0 then return Hotbar.GetActiveIndex(actorId) end
    local state, data = readState(actorId)
    local nextIdx = ((state.active - 1 + step) % Hotbar.SLOT_COUNT) + 1
    state.active = nextIdx
    writeState(actorId, state, data)
    return nextIdx
end

return Hotbar
