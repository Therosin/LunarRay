--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Window-scoped hotbar keyboard shortcuts. Modal gates remain active; only
-- these handlers opt out of suppression while participating windows are open.
local Hotbar = require("Core.Hotbar")
local Shortcuts = {}
local openTokens = {}

local function keyboardBinding(action)
    if not (Input and Input.GetBinding) then return false end
    local chord = Input.GetBinding(action)
    if type(chord) ~= "string" then return false end
    local primary = chord:match("([^+]+)$")
    return primary ~= nil and primary:lower():sub(1, 5) ~= "mouse"
end

local function allowed(action, isOpen)
    if not isOpen() or not keyboardBinding(action) then return false end
    if not Screen then return false end
    if Screen.IsTextInputActive and Screen.IsTextInputActive() then return false end
    if Screen.IsKeyboardCaptured and Screen.IsKeyboardCaptured() then return false end
    local system = require("Core.HotbarSystem")
    if system.IsBlocked() then return false end
    if Input.Suppress and Input.Suppress.GetActiveTokens then
        for _, name in ipairs(Input.Suppress.GetActiveTokens()) do
            if not openTokens[name] then return false end
        end
    elseif Input.Suppress and Input.Suppress.IsActive and Input.Suppress.IsActive() then
        return false
    end
    return true
end

function Shortcuts.Open(tokenName, getActor, isOpen)
    if not (Input and Input.RegisterPressAction) then return function() end end
    openTokens[tokenName] = (openTokens[tokenName] or 0) + 1
    local unsubs = {}
    local function bind(action, callback)
        unsubs[#unsubs + 1] = Input.RegisterPressAction(action, function()
            if not allowed(action, isOpen) then return false end
            return callback(getActor())
        end, 40, { suppressible = false })
    end
    for i = 1, Hotbar.SLOT_COUNT do
        local index = i
        bind("palette_" .. index, function(actor) return Hotbar.Select(actor, index) end)
    end
    for i = 1, 9 do
        local page = i
        bind("hotbar_page" .. page, function(actor)
            if Hotbar.GetPageCount(actor) <= 1 then return false end
            return Hotbar.SetPage(actor, page)
        end)
    end
    local closed = false
    return function()
        if closed then return end
        closed = true
        for _, unsub in ipairs(unsubs) do if type(unsub) == "function" then pcall(unsub) end end
        local remaining = (openTokens[tokenName] or 1) - 1
        openTokens[tokenName] = remaining > 0 and remaining or nil
    end
end

return Shortcuts
