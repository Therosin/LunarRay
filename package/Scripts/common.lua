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
--]]

local unpack_args = table.unpack or unpack

local function pack_args(...)
    return { n = select("#", ...), ... }
end

if type(ExpandString) ~= "function" then
    --- Expand a string containing ${var} or $var substitutions.
    --- Substitution values should be strings or numbers.
    --- Unresolved variables retain their original representation.
    --- The host registers a native ExpandString; this Lua fallback keeps plain-Lua
    --- tooling working when common.lua is loaded outside the engine.
    --- @param s string
    --- @param subst table|function
    --- @return string
    function ExpandString(s, subst)
        local function resolve(key, original)
            local value

            if type(subst) == "function" then
                value = subst(key)
            else
                value = subst[key]
            end

            if type(value) == "string" or type(value) == "number" then
                return tostring(value)
            end

            return original
        end

        return (s:gsub("(%$%{?)([%w_]+)(}?)", function(prefix, key, suffix)
            if prefix == "${" and suffix ~= "}" then
                return prefix .. key .. suffix
            elseif prefix == "$" then
                return resolve(key, prefix .. key) .. suffix
            end

            return resolve(key, prefix .. key .. suffix)
        end))
    end
end

--- Validate an argument's runtime type.
--- Returns nil if valid, or true and an error message otherwise.
--- Returns the error without interrupting execution.
--- @param idx number Argument position
--- @param val any Argument value
--- @param tp string Expected Lua type
--- @return boolean?
--- @return string?
function AssertArg(idx, val, tp)
    local actual = type(val)

    if actual == tp then
        return nil
    end

    local name = "<anonymous>"

    if type(debug) == "table" and type(debug.getinfo) == "function" then
        local ok, info = pcall(debug.getinfo, 2, "n")

        if ok and info and info.name then
            name = info.name
        end
    end

    local msg = string.format(
        "Invalid Param in [%s()]> Argument:%s Type: %q Expected: %q",
        name,
        tostring(idx),
        actual,
        tp
    )

    return true, msg
end


--- Wrap a callable object or function in an ordinary function.
--- @param obj any Callable object
--- @return function
function MakeCallable(obj)
    return function(...)
        return obj(...)
    end
end


--- Create a function with pre-bound arguments.
--- Additional arguments are appended when called.
--- Preserves nil arguments and multiple return values.
--- @param func function
--- @param ... any Arguments to bind
--- @return function
function Bind(func, ...)
    assert(type(func) == "function", "Bind expects a function")

    local saved = pack_args(...)

    return function(...)
        local incoming = pack_args(...)
        local args = {}

        for i = 1, saved.n do
            args[i] = saved[i]
        end

        for i = 1, incoming.n do
            args[saved.n + i] = incoming[i]
        end

        return func(unpack_args(args, 1, saved.n + incoming.n))
    end
end


--- Bind a method to its owning object.
--- Equivalent to Bind(t[k], t, ...).
--- @param t table
--- @param k any
--- @param ... any Additional bound arguments
--- @return function
function BindSelf(t, k, ...)
    return Bind(t[k], t, ...)
end


--- Create a getter bound to a particular table and key.
--- @param t table
--- @param k any
--- @return function
function BindGetter(t, k)
    return function()
        if type(t) ~= "table" then
            return nil, "Bound object is not a table"
        elseif t[k] == nil then
            return nil, "Bound key does not exist"
        end

        return t[k], "Fetched bound key"
    end
end


--- Create a setter bound to an existing table key.
--- @param t table
--- @param k any
--- @return function
function BindSetter(t, k)
    return function(v)
        if type(t) ~= "table" then
            return nil, "Bound object is not a table"
        elseif t[k] == nil then
            return nil, "Bound key does not exist"
        end

        t[k] = v

        return true, "Set bound key"
    end
end


--- Create a getter bound to a table.
--- @param t table
--- @return function?
--- @return string?
function Getter(t)
    if type(t) ~= "table" then
        return nil, "Bound object is not a table"
    end

    return function(k)
        return t[k]
    end
end


--- Create a setter bound to a table.
--- Supports both existing and new keys.
--- @param t table
--- @return function?
--- @return string?
function Setter(t)
    if type(t) ~= "table" then
        return nil, "Bound object is not a table"
    end

    return function(k, v)
        t[k] = v
        return true
    end
end


--- Iterate over key/value pairs using a callback.
--- @generic K, V
--- @param tbl table<K, V>
--- @param func fun(k: K, v: V)
function ForEach(tbl, func)
    for k, v in pairs(tbl) do
        func(k, v)
    end
end


--- Iterate over sequential array entries using a callback.
--- @generic V
--- @param tbl V[]
--- @param func fun(i: integer, v: V)
function ForEachArr(tbl, func)
    for i, v in ipairs(tbl) do
        func(i, v)
    end
end


--- Map a table into a new table while preserving its keys.
--- @generic K, V, R
--- @param tbl table<K, V>
--- @param func fun(k: K, v: V): R
--- @return table<K, R>
function MapTable(tbl, func)
    local out = {}

    for k, v in pairs(tbl) do
        out[k] = func(k, v)
    end

    return out
end


--- Check whether a value exists in a sequential array.
--- @param tbl table
--- @param ent any
--- @return boolean
function IsInsideTable(tbl, ent)
    for _, v in ipairs(tbl) do
        if v == ent then
            return true
        end
    end

    return false
end


--- Insert a value into an array unless already present.
--- @param tbl table
--- @param ent any
--- @return boolean inserted
function InsertIntoTable(tbl, ent)
    if ent == nil or IsInsideTable(tbl, ent) then
        return false
    end

    table.insert(tbl, ent)

    return true
end


--- Find the first array entry containing a matching field.
--- Non-table entries are ignored.
--- @param tbl table
--- @param keyname any
--- @param keyvalue any
--- @return table?
function FindInTable(tbl, keyname, keyvalue)
    for _, v in ipairs(tbl) do
        if type(v) == "table" and v[keyname] == keyvalue then
            return v
        end
    end

    return nil
end
