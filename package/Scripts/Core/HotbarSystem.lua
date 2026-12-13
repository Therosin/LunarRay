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
local Shared = { _owners = {}, _unsubs = {}, _actor = nil }
local function blocked()
    if World and World.IsEditMode and World.IsEditMode() then return true end
    for _, owner in pairs(Shared._owners) do if owner.blocked and owner.blocked() then return true end end
    return false
end
local function resolve(id)
    for _, owner in pairs(Shared._owners) do
        local entry = owner.resolve and owner.resolve(id)
        if entry then return entry end
    end
end
function Shared.Refresh() UI.Refresh() end
function Shared.IsBlocked() return blocked() end
function Shared.Acquire(name, actor, resolver, show, isBlocked)
    assert(not Shared._actor or Shared._actor == actor, "Shared hotbar requires the same actor for all owners")
    Shared._owners[name] = { resolve = resolver, show = show, blocked = isBlocked }
    if Shared._actor then
        if show then UI.Init(actor, resolve) end
        UI.Refresh(); return
    end
    Shared._actor = actor
    if show then UI.Init(actor, resolve) end
    if Input and Input.RegisterPressAction then
        for i = 1, Hotbar.SLOT_COUNT do
            local index = i
            table.insert(Shared._unsubs, Input.RegisterPressAction("palette_" .. index, function()
                if blocked() or (Screen and Screen.IsCursorUnlocked and Screen.IsCursorUnlocked()) then return false end
                Hotbar.Select(actor, index); return true
            end))
        end
    end
    if Tasks and Tasks.on_frame then
        Shared._task = Tasks.on_frame(function()
            local hidden = blocked()
            UI.SetVisible(not hidden)
            if not hidden and Input and Input.GetMouseWheel and Screen and not Screen.IsCursorUnlocked() and not Screen.IsPointerOverUI() then
                local wheel = Input.GetMouseWheel()
                if wheel and wheel ~= 0 then Hotbar.Cycle(actor, wheel > 0 and -1 or 1) end
            end
        end)
    end
end
function Shared.Release(name)
    Shared._owners[name] = nil
    if next(Shared._owners) then
        local visible = false
        for _, owner in pairs(Shared._owners) do if owner.show then visible = true end end
        if not visible then UI.Destroy() else UI.Refresh() end
        return
    end
    for _, unsub in ipairs(Shared._unsubs) do if type(unsub) == "function" then pcall(unsub) end end
    Shared._unsubs = {}
    if Shared._task and Tasks and Tasks.cancel then Tasks.cancel(Shared._task) end
    Shared._task = nil; Shared._actor = nil; UI.Destroy()
end
return Shared
