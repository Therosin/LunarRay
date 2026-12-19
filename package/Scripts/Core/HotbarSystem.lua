--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Shared hotbar lifecycle, input and item presentation for optional gameplay systems.
local Hotbar = require("Core.Hotbar")
local UI = require("GUI.Hotbar")
local Shared = { _owners = {}, _order = {}, _unsubs = {}, _actor = nil, _warned = {} }

local function blocked()
    if World and World.IsEditMode and World.IsEditMode() then return true end
    for _, name in ipairs(Shared._order) do
        local owner = Shared._owners[name]
        if owner and owner.blocked and owner.blocked() then return true end
    end
    return false
end

-- Two owners resolving the same legacy id to the same definition (the Catalog -> Inventory
-- bridge) are the supported path, not a conflict. Compare normalized ids so the forwarded
-- spec and the adopted catalog copy do not raise a false warning.
local function sameEntry(a, b)
    if a == b then return true end
    if type(a) ~= "table" or type(b) ~= "table" then return false end
    local aid, bid = a.id, b.id
    if type(aid) ~= "string" or type(bid) ~= "string" or aid:lower() ~= bid:lower() then
        return false
    end
    -- Same id but a different display name means two owners define the item differently.
    return type(a.name) ~= "string" or type(b.name) ~= "string" or a.name == b.name
end

function Shared.Resolve(id)
    if id == nil then return nil end
    local warnedKey = tostring(id):lower()
    local match, conflict = nil, false
    for _, name in ipairs(Shared._order) do
        local owner = Shared._owners[name]
        local entry = owner and owner.resolve and owner.resolve(id)
        if entry then
            if not match then
                match = entry
            elseif not sameEntry(match, entry) then
                conflict = true
            end
        end
    end
    if conflict and not Shared._warned[warnedKey] then
        Shared._warned[warnedKey] = true
        print("[HotbarSystem] item id '" .. tostring(id) ..
            "' resolves to different definitions; using the first acquisition")
    end
    return match
end

function Shared.Refresh()
    if UI and UI.Refresh then UI.Refresh() end
end
function Shared.IsBlocked() return blocked() end
function Shared.ValidateActor(actor)
    assert(not Shared._actor or Shared._actor == actor, "Shared hotbar requires the same actor for all owners")
end
local function bindCycle(actor, action, chord, delta)
    local release = Input.RegisterDefaultBinding(action, chord)
    if release then table.insert(Shared._unsubs, release) end
    table.insert(Shared._unsubs, Input.RegisterPressAction(action, function()
        if blocked() or not Screen or Screen.IsCursorUnlocked() or Screen.IsPointerOverUI() then
            return false
        end
        Hotbar.Cycle(actor, delta)
        return true
    end))
end

function Shared.Acquire(name, actor, resolver, show, isBlocked)
    Shared.ValidateActor(actor)
    if not Shared._owners[name] then table.insert(Shared._order, name) end
    Shared._owners[name] = { resolve = resolver, show = show, blocked = isBlocked }
    if not Shared._actor then
        Shared._actor = actor
        if Input and Input.RegisterPressAction then
            for i = 1, Hotbar.SLOT_COUNT do
                local index = i
                table.insert(Shared._unsubs, Input.RegisterPressAction("palette_" .. index, function()
                    if blocked() or (Screen and Screen.IsCursorUnlocked and Screen.IsCursorUnlocked()) then return false end
                    Hotbar.Select(actor, index); return true
                end))
            end
            if Input.RegisterDefaultBinding then
                bindCycle(actor, "hotbar_slot_prev", "MouseWheelUp", -1)
                bindCycle(actor, "hotbar_slot_next", "MouseWheelDown", 1)
            end
        end
        if Tasks and Tasks.on_frame then
            Shared._task = Tasks.on_frame(function()
                UI.SetVisible(not blocked())
            end)
        end
    end
    if show then
        -- Always resolve through the shared chain: a single owner's resolver would hide later owners' items.
        UI.Init(actor, function(id) return Shared.Resolve(id) end)
    end
    Shared.Refresh()
end
function Shared.Release(name)
    if Shared._owners[name] then
        Shared._owners[name] = nil
        for i, ownerName in ipairs(Shared._order) do
            if ownerName == name then table.remove(Shared._order, i); break end
        end
    end
    if next(Shared._owners) then
        local visible = false
        for _, owner in pairs(Shared._owners) do if owner.show then visible = true end end
        if not visible then UI.Destroy() else Shared.Refresh() end
        return
    end
    for _, unsub in ipairs(Shared._unsubs) do if type(unsub) == "function" then pcall(unsub) end end
    Shared._unsubs = {}
    if Shared._task and Tasks and Tasks.cancel then Tasks.cancel(Shared._task) end
    Shared._task = nil; Shared._actor = nil; Shared._order = {}; Shared._warned = {}; UI.Destroy()
end
return Shared
