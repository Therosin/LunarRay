-- lib.predicates.lua

--- A predicate is a function that returns a boolean value.
--- @alias Predicate fun():boolean

--- @class PredicateLib
--- Composable boolean helpers for Conditions.Observe or any polling logic.
local P = {}

--- Returns a predicate that is true only if ALL given predicates are true.
--- @param ... Predicate  Predicates to combine
--- @return Predicate     Combined predicate
function P.all(...)
    local n = select("#", ...)
    local fns = { ... }
    return function()
        for i = 1, n do
            local fn = fns[i]
            if not fn or not fn() then return false end
        end
        return true
    end
end

--- Returns a predicate that is true if ANY of the given predicates are true.
--- @param ... Predicate  Predicates to combine
--- @return Predicate     Combined predicate
function P.any(...)
    local n = select("#", ...)
    local fns = { ... }
    return function()
        for i = 1, n do
            local fn = fns[i]
            if fn and fn() then return true end
        end
        return false
    end
end

--- Returns a predicate that inverts another predicate.
--- @param fn Predicate   Predicate to negate
--- @return Predicate     Negated predicate
function P.never(fn)
    return function()
        return not fn()
    end
end

--- Returns a predicate reading another observed condition's last sampled value
--- (from the default Conditions observer, or a custom observer handle).
--- @param name string           Observed condition name
--- @param observer? table       Optional custom observer created via Conditions.Create()
--- @return Predicate
function P.state(name, observer)
    if observer then
        return function()
            return observer:Is(name)
        end
    end
    return function()
        return Conditions.Is(name)
    end
end

--- Returns a predicate that only flips after N consecutive true/false samples.
--- Useful for debouncing noisy states (e.g. biome borders or shallow water).
--- @param fn Predicate   Predicate to stabilize
--- @param rise? integer  Samples required for false→true (default = 1)
--- @param fall? integer  Samples required for true→false (default = rise)
--- @return Predicate     Stabilized predicate
function P.stable(fn, rise, fall)
    rise = rise or 1
    fall = fall or rise
    local counter, state = 0, false
    return function()
        local cur = fn() and true or false
        if cur ~= state then
            counter = counter + 1
            if (cur and counter >= rise) or (not cur and counter >= fall) then
                state = cur
                counter = 0
            end
        else
            counter = 0
        end
        return state
    end
end

--- Returns a pulse predicate that is true for a single sample the first time
--- the wrapped predicate becomes true, then returns false thereafter.
--- (Inside ConditionObserver, this fires :Enter then :Exit on the next sample.)
--- @param fn Predicate   Predicate to fire once
--- @return Predicate     One-shot pulse predicate
function P.once(fn)
    local fired = false
    return function()
        if not fired and fn() then
            fired = true
            return true
        end
        return false
    end
end

--- Returns a latching predicate that becomes true the first time the wrapped
--- predicate returns true, and remains true permanently thereafter.
--- (Inside ConditionObserver, this fires :Enter once and never fires :Exit.)
--- @param fn Predicate   Predicate to latch
--- @return Predicate     Latching predicate
function P.latch(fn)
    local latched = false
    return function()
        if not latched and fn() then
            latched = true
        end
        return latched
    end
end

--- Returns a predicate that delays truthiness for N consecutive samples
--- after the wrapped predicate first goes true.
--- @param fn Predicate    Predicate to delay
--- @param samples integer Consecutive true samples before returning true
--- @return Predicate      Delayed predicate
function P.delay(fn, samples)
    local timer = 0
    return function()
        if fn() then
            if timer < samples then
                timer = timer + 1
                return false
            else
                return true
            end
        else
            timer = 0
            return false
        end
    end
end

--- Returns a predicate that pulses true at most once every N+1 samples
--- while the wrapped predicate stays true.
--- @param fn Predicate    Predicate to throttle
--- @param samples integer Cooldown samples between pulses
--- @return Predicate      Throttled predicate
function P.cooldown(fn, samples)
    local counter = 0
    return function()
        if fn() then
            if counter <= 0 then
                counter = samples
                return true
            else
                counter = counter - 1
                return false
            end
        else
            counter = 0
            return false
        end
    end
end

---@overload fun(...:Predicate):Predicate
local exports = setmetatable(P, {
    __index = {
        __Name = "Predicates",
        __Version = "1.1.0",
        __Description = "Composable boolean helpers for Conditions.Observe or any polling logic",
    },
    __newindex = function(_, key)
        error("Cannot set field '" .. tostring(key) .. "' on Predicates library", 2)
    end,
    __call = function(_, ...) return P.all(...) end,
    __metatable = true,
})

--- @type PredicateLib
return exports
