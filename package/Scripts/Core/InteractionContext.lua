--[[
  Copyright (C) 2026 Theros <https://github.com/therosin>

  This file is part of LunarRay.

  LunarRay is free software: you can redistribute it and/or modify
  it under the terms of the GNU General Public License as published by
  the Free Software Foundation, either version 3 of the License, or
  (at your option) any later version.
--]]

-- Core/InteractionContext.lua
-- Minimal reusable registry for named gameplay interaction contexts.
-- Context names are game-defined; this module owns only context state and change
-- notifications. It does not initialize, shut down, or coordinate other systems.

local InteractionContext = {
    _initialized = false,
    _contexts = {},
    _order = {},
    _active = nil,
    _listeners = {},
}

local function assertInitialized()
    assert(InteractionContext._initialized, "InteractionContext is not initialized. Call InteractionContext.Init() first.")
end

local function notify(previous, current)
    -- Snapshot so unsubscribe() during notification cannot skip later listeners.
    local snapshot = {}
    for i = 1, #InteractionContext._listeners do
        snapshot[i] = InteractionContext._listeners[i]
    end

    for i = 1, #snapshot do
        local fn = snapshot[i]
        if type(fn) == "function" then
            local ok, err = pcall(fn, previous, current)
            if not ok then
                print("[InteractionContext] OnChanged listener failed: " .. tostring(err))
            end
        end
    end
end

function InteractionContext.Init()
    if InteractionContext._initialized then
        return InteractionContext
    end
    InteractionContext._initialized = true
    InteractionContext._contexts = {}
    InteractionContext._order = {}
    InteractionContext._active = nil
    InteractionContext._listeners = {}
    return InteractionContext
end

function InteractionContext.Shutdown()
    if not InteractionContext._initialized then
        return InteractionContext
    end
    InteractionContext._initialized = false
    InteractionContext._contexts = {}
    InteractionContext._order = {}
    InteractionContext._active = nil
    InteractionContext._listeners = {}
    return InteractionContext
end

function InteractionContext.Register(name)
    assertInitialized()
    if type(name) ~= "string" or name == "" then
        return false
    end

    if InteractionContext._contexts[name] then
        return true
    end

    InteractionContext._contexts[name] = true
    table.insert(InteractionContext._order, name)
    return true
end

function InteractionContext.Unregister(name)
    assertInitialized()
    if type(name) ~= "string" or name == "" then
        return false
    end
    if not InteractionContext._contexts[name] then
        return false
    end
    if InteractionContext._active == name then
        print("[InteractionContext] Cannot unregister the active context '" .. name .. "'; switch to another context first.")
        return false
    end

    InteractionContext._contexts[name] = nil
    for i = #InteractionContext._order, 1, -1 do
        if InteractionContext._order[i] == name then
            table.remove(InteractionContext._order, i)
            break
        end
    end
    return true
end

function InteractionContext.IsRegistered(name)
    assertInitialized()
    if type(name) ~= "string" or name == "" then
        return false
    end
    return InteractionContext._contexts[name] == true
end

function InteractionContext.List()
    assertInitialized()
    local out = {}
    for i = 1, #InteractionContext._order do
        out[i] = InteractionContext._order[i]
    end
    return out
end

function InteractionContext.GetActive()
    assertInitialized()
    return InteractionContext._active
end

function InteractionContext.IsActive(name)
    assertInitialized()
    if type(name) ~= "string" or name == "" then
        return false
    end
    return InteractionContext._active == name
end

function InteractionContext.Switch(name)
    assertInitialized()
    if type(name) ~= "string" or name == "" then
        return false
    end
    if not InteractionContext._contexts[name] then
        return false
    end

    if InteractionContext._active == name then
        return true
    end

    local previous = InteractionContext._active
    InteractionContext._active = name
    notify(previous, name)
    return true
end

function InteractionContext.OnChanged(fn)
    assertInitialized()
    if type(fn) ~= "function" then
        return function() end
    end

    table.insert(InteractionContext._listeners, fn)

    local removed = false
    return function()
        if removed then return end
        removed = true
        for i = #InteractionContext._listeners, 1, -1 do
            if InteractionContext._listeners[i] == fn then
                table.remove(InteractionContext._listeners, i)
                break
            end
        end
    end
end

return InteractionContext
