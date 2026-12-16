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
WorldEventManager — Declarative, condition-gated event graph with per-subject
execution history, linked-event cascades, and reactive convergence.

Both Lua 5.1 and MoonSharp 2.0 compatible (no weak-key reliance).
]]

local WorldEventManager = {}

local function is_finite_number(v)
    return type(v) == "number" and v == v and v ~= math.huge and v ~= -math.huge
end

--- Generate an RFC 4122 version 4 UUID (Lua 5.1 + MoonSharp compatible).
---@param opt? { template?: string, random?: fun(m: integer, n: integer): integer }
---@return string
local function uuidv4(opt)
    opt = opt or {}
    local template = opt.template or "xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx"
    local random = opt.random or math.random
    return (string.gsub(template, "[xy]", function(c)
        local v = (c == "x") and random(0, 0xf) or random(8, 0xb)
        return string.format("%x", v)
    end))
end

local NUMERIC_OPS = {
    [">="] = function(a, b) return a >= b end,
    ["<="] = function(a, b) return a <= b end,
    [">"]  = function(a, b) return a > b end,
    ["<"]  = function(a, b) return a < b end,
    ["=="] = function(a, b) return a == b end,
    ["~="] = function(a, b) return a ~= b end,
}

--- Compare two finite numbers using an operator (defaults to ">=").
---@param actual number
---@param expected number
---@param op? string
---@return boolean
function WorldEventManager.CompareNumber(actual, expected, op)
    assert(is_finite_number(actual) and is_finite_number(expected), "Invalid numeric condition")
    local operator = op or ">="
    local cmp = NUMERIC_OPS[operator]
    assert(cmp ~= nil, "Invalid numeric operator: " .. tostring(operator))
    return cmp(actual, expected)
end

--- Evaluate a single condition against a subject.
--- Condition may be a predicate function(subject) -> boolean, or a table
--- { type = string, name? = string, value? = any, op? = string, ... }.
---@param subject any
---@param condition table|function
---@param evaluators? table<string, fun(subject: any, condition: table): boolean>
---@return boolean
function WorldEventManager.EvaluateCondition(subject, condition, evaluators)
    if type(condition) == "function" then
        return not not condition(subject)
    end
    assert(type(condition) == "table", "Condition must be a table or function")
    local kind = condition.type
    assert(type(kind) == "string" and kind ~= "", "Condition type must be a non-empty string")

    if evaluators and evaluators[kind] then
        return not not evaluators[kind](subject, condition)
    end

    -- Built-in standalone table-subject fallback for engine-agnostic usage.
    local name, expected = condition.name, condition.value
    if kind == "attribute" or kind == "relationship" then
        local bag = type(subject) == "table" and (kind == "attribute" and subject.attributes or subject.relationships) or nil
        local actual = bag and bag[name]
        if actual == nil then actual = 0 end
        return WorldEventManager.CompareNumber(actual, expected, condition.op)
    elseif kind == "loreKey" then
        local bag = type(subject) == "table" and subject.loreKeys or nil
        local actual = bag and bag[name]
        if actual == nil then actual = false end
        assert(type(expected) == "boolean" and type(actual) == "boolean", "Invalid loreKey condition")
        return actual == expected
    end

    error("Invalid condition type: " .. tostring(kind))
end

--- Check whether a subject satisfies every condition in a list.
---@param subject any
---@param conditions? (table|function)[]
---@param evaluators? table<string, fun(subject: any, condition: table): boolean>
---@return boolean
function WorldEventManager.MeetsConditions(subject, conditions, evaluators)
    if conditions == nil then return true end
    assert(type(conditions) == "table", "Conditions must be a list")
    for _, condition in ipairs(conditions) do
        if not WorldEventManager.EvaluateCondition(subject, condition, evaluators) then
            return false
        end
    end
    return true
end

--- Evaluate a named map of condition lists against a subject.
---@param subject any
---@param criteriaMap table<string, (table|function)[]>
---@param evaluators? table<string, fun(subject: any, condition: table): boolean>
---@return table<string, boolean>
function WorldEventManager.MeetsCriteria(subject, criteriaMap, evaluators)
    local results = {}
    for name, conditions in pairs(criteriaMap) do
        results[name] = WorldEventManager.MeetsConditions(subject, conditions, evaluators)
    end
    return results
end

local function copy_array(list)
    local out = {}
    if type(list) == "table" then
        for i = 1, #list do
            out[i] = list[i]
        end
    end
    return out
end

local WorldEvent = {}
WorldEvent.__index = WorldEvent

function WorldEvent.new(name, conditions, actions, linkedEvents, id, parent)
    if id ~= nil then
        assert(type(id) == "string" and id ~= "", "Event ID must be a non-empty string")
    end
    local actionList
    if type(actions) == "function" then
        actionList = { actions }
    else
        actionList = copy_array(actions)
    end
    return setmetatable({
        _id = id or uuidv4(),
        _parent = parent,
        name = name,
        conditions = copy_array(conditions),
        actions = actionList,
        linkedEvents = copy_array(linkedEvents),
        autoTrigger = false,
        repeatable = false,
    }, WorldEvent)
end

function WorldEvent:Id() return self._id end
function WorldEvent:id() return self._id end
function WorldEvent:Parent() return self._parent end
function WorldEvent:parent() return self._parent end

function WorldEvent:AddAction(func)
    assert(type(func) == "function", "AddAction expects a function")
    table.insert(self.actions, func)
    return self
end
WorldEvent.define_action = WorldEvent.AddAction

function WorldEvent:MeetsConditions(subject)
    local evaluators = self._parent and self._parent._evaluators or nil
    return WorldEventManager.MeetsConditions(subject, self.conditions, evaluators)
end
WorldEvent.meets_conditions = WorldEvent.MeetsConditions

function WorldEvent:Trigger(subject, withLinkedEvents, visited)
    local manager = self._parent
    local subjectKey = manager and manager._keyOf(subject) or tostring(subject)
    visited = visited or {}
    if visited[self._id] then return false end

    local count = manager and manager:_getCount(subjectKey, self._id) or 0
    if count > 0 and not self.repeatable then return false end

    local runningMap = manager and manager._running[subjectKey]
    if runningMap and runningMap[self._id] then return false end

    if manager and manager._beforeTrigger then
        if manager._beforeTrigger(subject, self) == false then
            return false
        end
    end

    visited[self._id] = true
    if manager then
        if not runningMap then
            runningMap = {}
            manager._running[subjectKey] = runningMap
        end
        runningMap[self._id] = true
    end

    local ok, err = pcall(function()
        for _, action in ipairs(self.actions) do
            action(subject, self)
        end
        local newCount = (manager and manager:_getCount(subjectKey, self._id) or 0) + 1
        if manager then
            manager:_setCount(subjectKey, self._id, newCount)
            if manager._onTriggered then
                manager._onTriggered(subject, self, newCount)
            end
        end
        if withLinkedEvents and manager then
            for _, linkedId in ipairs(self.linkedEvents) do
                local event = manager.events[linkedId]
                if event and not visited[linkedId] and manager:_eligible(event, subject, subjectKey) then
                    event:Trigger(subject, true, visited)
                end
            end
        end
    end)

    if manager and manager._running[subjectKey] then
        manager._running[subjectKey][self._id] = nil
        if next(manager._running[subjectKey]) == nil then
            manager._running[subjectKey] = nil
        end
    end
    if not ok then error(err, 0) end
    return true
end
WorldEvent.trigger = WorldEvent.Trigger

local function default_key_of(subject)
    local t = type(subject)
    if t == "string" then return subject end
    if t == "table" and subject.id ~= nil then return tostring(subject.id) end
    return tostring(subject)
end

--- Create a new WorldEventManager instance.
---@param opts? table
---@return table
function WorldEventManager.new(opts)
    opts = opts or {}
    local evaluators = {}
    if type(opts.conditions) == "table" then
        for kind, fn in pairs(opts.conditions) do
            assert(type(kind) == "string" and kind ~= "" and type(fn) == "function",
                "Condition evaluator must map non-empty string to function")
            evaluators[kind] = fn
        end
    end

    local historyStore = opts.historyStore
    local memoryHistory = {}
    local maxReactivePasses = tonumber(opts.maxReactivePasses) or 100

    local manager = {
        events = {},
        activeEvents = {},
        _activeSet = {},
        _running = {},
        _reactive = {},
        _evaluators = evaluators,
        _keyOf = opts.keyOf or default_key_of,
        _beforeTrigger = opts.beforeTrigger,
        _onTriggered = opts.onTriggered,
    }

    function manager:_getCount(subjectKey, eventId)
        if historyStore and historyStore.getCount then
            return tonumber(historyStore.getCount(subjectKey, eventId)) or 0
        end
        local bag = memoryHistory[subjectKey]
        return bag and bag[eventId] or 0
    end

    function manager:_setCount(subjectKey, eventId, count)
        if historyStore and historyStore.setCount then
            historyStore.setCount(subjectKey, eventId, count)
            return
        end
        local bag = memoryHistory[subjectKey]
        if not bag then
            bag = {}
            memoryHistory[subjectKey] = bag
        end
        bag[eventId] = count
    end

    function manager:_eligible(event, subject, subjectKey)
        if not event then return false end
        if not event.repeatable and manager:_getCount(subjectKey, event._id) > 0 then
            return false
        end
        return event:MeetsConditions(subject)
    end

    -- Bound methods accept both dot syntax and colon syntax.
    local function bind(name, fn)
        manager[name] = function(first, ...)
            if first == manager then return fn(...) end
            return fn(first, ...)
        end
    end

    bind("RegisterCondition", function(typeName, fn)
        assert(type(typeName) == "string" and typeName ~= "", "Condition type name required")
        assert(type(fn) == "function", "Condition evaluator must be a function")
        manager._evaluators[typeName] = fn
    end)

    bind("GetConditionEvaluator", function(typeName)
        return manager._evaluators[typeName]
    end)

    bind("MeetsConditions", function(subject, conditions)
        return WorldEventManager.MeetsConditions(subject, conditions, manager._evaluators)
    end)

    bind("MeetsCriteria", function(subject, criteriaMap)
        return WorldEventManager.MeetsCriteria(subject, criteriaMap, manager._evaluators)
    end)

    bind("AddEvent", function(options)
        assert(type(options) == "table", "AddEvent expects an options table or WorldEvent")
        local event = options
        local replace = false
        local activate = false
        if getmetatable(event) ~= WorldEvent then
            local actions = options.actions
            if actions == nil and type(options.action) == "function" then
                actions = { options.action }
            end
            event = WorldEvent.new(
                options.name,
                options.conditions,
                actions,
                options.linkedEvents,
                options.id,
                manager
            )
            if options.autoTrigger ~= nil then event.autoTrigger = not not options.autoTrigger end
            if options.repeatable ~= nil then event.repeatable = not not options.repeatable end
            replace = options.replace == true
            activate = options.active == true
        end
        assert(type(event._id) == "string" and event._id ~= "", "Event ID must be a non-empty string")
        assert(not event._parent or event._parent == manager, "Event belongs to another manager")
        local existing = manager.events[event._id]
        if existing and existing ~= event and not replace then
            error("Duplicate event ID: " .. tostring(event._id))
        end
        event._parent = manager
        manager.events[event._id] = event
        if activate then
            manager.ActivateEvent(event._id)
        end
        return event
    end)

    bind("RemoveEvent", function(id)
        if not manager.events[id] then return false end
        manager.DeactivateEvent(id)
        manager.events[id] = nil
        return true
    end)

    bind("GetEvent", function(id)
        return manager.events[id]
    end)

    bind("ListEvents", function()
        local out = {}
        for _, ev in pairs(manager.events) do
            out[#out + 1] = ev
        end
        table.sort(out, function(a, b) return a._id < b._id end)
        return out
    end)

    bind("ActivateEvent", function(id)
        if not manager.events[id] or manager._activeSet[id] then return false end
        manager._activeSet[id] = true
        table.insert(manager.activeEvents, id)
        return true
    end)

    bind("DeactivateEvent", function(id)
        if not manager._activeSet[id] then return false end
        manager._activeSet[id] = nil
        for i, activeId in ipairs(manager.activeEvents) do
            if activeId == id then
                table.remove(manager.activeEvents, i)
                return true
            end
        end
        return false
    end)

    bind("IsActive", function(id)
        return manager._activeSet[id] == true
    end)

    bind("GetExecutionCount", function(subject, id)
        return manager:_getCount(manager._keyOf(subject), id)
    end)

    bind("HasExecuted", function(subject, id)
        return manager:_getCount(manager._keyOf(subject), id) > 0
    end)

    bind("ResetHistory", function(subject, id)
        local subjectKey = manager._keyOf(subject)
        if historyStore and historyStore.clear then
            historyStore.clear(subjectKey, id)
            return
        end
        if id ~= nil then
            if memoryHistory[subjectKey] then
                memoryHistory[subjectKey][id] = nil
            end
        else
            memoryHistory[subjectKey] = nil
        end
    end)

    local function scan(subject, linked, force)
        local subjectKey = manager._keyOf(subject)
        local results, snapshot, visited = {}, {}, {}
        for i, id in ipairs(manager.activeEvents) do
            snapshot[i] = id
        end
        for _, id in ipairs(snapshot) do
            local event = manager.events[id]
            if not visited[id] and manager:_eligible(event, subject, subjectKey) then
                local triggered = false
                if force or event.autoTrigger then
                    triggered = event:Trigger(subject, linked, visited)
                end
                if force then
                    if triggered then
                        results[#results + 1] = id
                    end
                else
                    results[#results + 1] = { id = id, name = event.name, triggered = triggered }
                end
            end
        end
        return results
    end

    bind("CheckEvents", function(subject, linked)
        return scan(subject, linked, false)
    end)

    bind("TriggerEvents", function(subject, linked)
        return scan(subject, linked, true)
    end)

    bind("TriggerEvent", function(subject, id, linked, force)
        local event = manager.events[id]
        if not event then return false end
        local subjectKey = manager._keyOf(subject)
        if not event.repeatable and manager:_getCount(subjectKey, id) > 0 then
            return false
        end
        if not force and not event:MeetsConditions(subject) then
            return false
        end
        return event:Trigger(subject, linked)
    end)

    bind("GetPotentialEvents", function(subject)
        local subjectKey = manager._keyOf(subject)
        local results = {}
        for id, event in pairs(manager.events) do
            if manager:_eligible(event, subject, subjectKey) then
                results[#results + 1] = { id = id, name = event.name }
            end
        end
        table.sort(results, function(a, b) return a.id < b.id end)
        return results
    end)

    bind("EvaluateReactive", function(subject, linked)
        local subjectKey = manager._keyOf(subject)
        local state = manager._reactive[subjectKey]
        if not state then
            state = { busy = false, pending = false }
            manager._reactive[subjectKey] = state
        end
        state.pending = true
        if state.busy then
            return
        end
        state.busy = true
        local ok, err = pcall(function()
            local passes = 0
            while state.pending do
                state.pending = false
                passes = passes + 1
                assert(passes <= maxReactivePasses, "Reactive event evaluation did not converge")
                manager.CheckEvents(subject, linked)
            end
        end)
        state.busy = false
        manager._reactive[subjectKey] = nil
        if not ok then error(err, 0) end
    end)

    bind("Clear", function()
        manager.events = {}
        manager.activeEvents = {}
        manager._activeSet = {}
        manager._running = {}
        manager._reactive = {}
        memoryHistory = {}
    end)

    manager.CreateEvent = WorldEvent.new
    manager.new = WorldEventManager.new
    return manager
end

WorldEventManager.CreateEvent = WorldEvent.new

return setmetatable(WorldEventManager, {
    __call = function(_, opts)
        return WorldEventManager.new(opts)
    end,
})
