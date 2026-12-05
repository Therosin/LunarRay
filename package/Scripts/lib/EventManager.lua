--[[
  Copyright (C) 2026 Theros <https://github.com/therosin>

  This file is part of LunarRay.

  LunarRay is free software: you can redistribute it and/or modify
  it under the terms of the GNU General Public License as published by
  the Free Software Foundation, either version 3 of the License, or
  (at your option) any later version.

  LunarRay is distributed in the hope that it will be useful,
  but WITHOUT ANY WARRANTY; without even the implied warranty of
  MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
  GNU General Public License for more details.

  You should have received a copy of the GNU General Public License
  along with LunarRay.  If not, see <https://www.gnu.org/licenses/>.
]]

--[[
EventManager — Lightweight named pub/sub event bus for Lua game scripts.

Usage:
  local EventManager = require("lib.EventManager")
  local bus = EventManager("my_bus")

  -- Create an event explicitly (or pass do_create = true to observe()).
  bus:createEvent("join")

  -- Observe an event. Callback receives (event, data, ...):
  --   event.type -- string event name
  --   event.data -- primary payload value/table
  --   event.args -- packed trailing varargs ({ n = count, ... })
  local function on_join(ev, data, channelId)
      print(string.format("Event %s on %s: %s", ev.type, tostring(channelId), tostring(data.nick)))
  end

  bus:observe("join", on_join)
  bus:emit("join", { nick = "player_01" }, "lobby")

  -- Stop observing by passing the exact callback reference (observe() returns it).
  bus:unobserve("join", on_join)

  -- Temporarily mute/unmute an event without removing listeners.
  bus:silence("join")
  bus:unsilence("join")

  -- Remove an event and clear all listeners & silence state.
  bus:removeEvent("join")
]]

local _unpack = table.unpack or unpack

---@class EventObject
---@field type string
---@field data any
---@field args table

---@class EventManager
---@field name string Name of this event bus (defaults to "events")
---@field events table<string, table>
---@field callbacks table<string, fun(ev: EventObject, data: any, ...: any)[]>
---@field silenced table<string, boolean>
local events = { name = "events" }

--- Create a named event channel if it does not already exist.
---@param event string
function events:createEvent(event)
    if not self.events[event] then
        self.events[event] = {}
        self.callbacks[event] = {}
    end
end

--- Remove an event channel, all of its observers, and any silence flag.
---@param event string
function events:removeEvent(event)
    self.events[event] = nil
    self.callbacks[event] = nil
    self.silenced[event] = nil
end

--- Return truthy if the named event channel exists on this bus.
---@param event string
---@return table?
function events:hasEvent(event)
    return self.events[event]
end

--- Register an observer callback on an event channel.
--- If do_create is true and the event does not exist yet, it is created automatically.
--- Returns the registered callback on success, or nil if invalid/missing.
---@param event string
---@param callback fun(ev: EventObject, data: any, ...: any)
---@param do_create boolean?
---@return (fun(ev: EventObject, data: any, ...: any))?
function events:observe(event, callback, do_create)
    if type(callback) ~= "function" then
        return nil
    end

    if not self:hasEvent(event) then
        if do_create then
            self:createEvent(event)
        else
            return nil
        end
    end

    table.insert(self.callbacks[event], callback)
    return callback
end

--- Unregister a previously observed callback by function reference.
---@param event string
---@param callback fun(ev: EventObject, data: any, ...: any)
---@return boolean
function events:unobserve(event, callback)
    if self:hasEvent(event) then
        local tmp = {}
        local removed = false

        for _, cb in ipairs(self.callbacks[event]) do
            if callback ~= cb then
                table.insert(tmp, cb)
            else
                removed = true
            end
        end

        self.callbacks[event] = tmp
        return removed
    end

    return false
end

--- Emit an event to all registered observers unless the channel is silenced.
--- Each callback receives (ev, data, ...) where ev = { type = event, data = data, args = packedVarargs }.
--- Callback errors are isolated via pcall so remaining observers still run.
---@param event string
---@param data any?
---@param ... any
---@return any
function events:emit(event, data, ...)
    local arg = { n = select('#', ...), ... }
    if self:hasEvent(event) and (not self:isSilenced(event)) then
        local ev = { type = event, data = data, args = arg }

        -- Snapshot callback list so unobserve() during emit() never skips remaining observers.
        local snapshot = {}
        for i, cb in ipairs(self.callbacks[event]) do
            snapshot[i] = cb
        end

        local result = nil
        for idx, callback in ipairs(snapshot) do
            if type(callback) == "function" then
                local ok, err = pcall(function()
                    if arg.n > 0 then
                        result = callback(ev, data, _unpack(arg, 1, arg.n))
                    else
                        result = callback(ev, data)
                    end
                end)
                if not ok then
                    print(string.format("[%s] Event %s callback %d failed: %s", self.name, tostring(event), idx, tostring(err)))
                end
            else
                print(string.format("[%s] Event %s callback %d is not a function.", self.name, tostring(event), idx))
            end
        end

        return result or true
    end

    return false
end

--- Silence an event channel so subsequent emit() calls do not invoke observers.
---@param event string
---@return boolean
function events:silence(event)
    if not self.silenced[event] then
        self.silenced[event] = true
    end
    return self.silenced[event]
end

--- Restore emissions on a previously silenced event channel.
---@param event string
function events:unsilence(event)
    self.silenced[event] = nil
end

--- Return true if the event channel is currently silenced.
---@param event string
---@return boolean
function events:isSilenced(event)
    return self.silenced[event] == true
end

--- Construct a new independent EventManager instance.
---@param name string?
---@return EventManager
function events.new(name)
    local obj = {
        name = name or "events",
        events = {},
        callbacks = {},
        silenced = {},
    }
    return setmetatable(obj, { __index = events })
end

---@overload fun(name: string?): EventManager
local exports = setmetatable({}, {
    __index = events,
    __call = function(self, ...)
        return self.new(...)
    end,
})

return exports
