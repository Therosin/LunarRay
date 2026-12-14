--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- lib/Json.lua
-- Compact, zero-dependency JSON encoder/decoder compatible with both MoonSharp and Lua 5.1.

local Json = {}

local ESCAPE_MAP = {
    ['"'] = '\\"',
    ['\\'] = '\\\\',
    ['\b'] = '\\b',
    ['\f'] = '\\f',
    ['\n'] = '\\n',
    ['\r'] = '\\r',
    ['\t'] = '\\t',
}

local function encodeString(s)
    return '"' .. s:gsub('[%z\1-\31\\"]', function(c)
        return ESCAPE_MAP[c] or string.format("\\u%04x", string.byte(c))
    end) .. '"'
end

local function isArray(t)
    local count = 0
    local maxIdx = 0
    for k in pairs(t) do
        if type(k) ~= "number" or k < 1 or math.floor(k) ~= k then
            return false, 0
        end
        count = count + 1
        if k > maxIdx then maxIdx = k end
    end
    return count > 0 and maxIdx == count, count
end

local function encodeValue(v, seen)
    local tv = type(v)
    if v == nil then
        return "null"
    elseif tv == "boolean" then
        return v and "true" or "false"
    elseif tv == "number" then
        if v ~= v or v == math.huge or v == -math.huge then
            return "null"
        end
        return tostring(v)
    elseif tv == "string" then
        return encodeString(v)
    elseif tv == "table" then
        if seen[v] then error("Json.Encode: circular reference") end
        seen[v] = true
        local arr, len = isArray(v)
        local out = {}
        if arr then
            for i = 1, len do
                out[i] = encodeValue(v[i], seen)
            end
            seen[v] = nil
            return "[" .. table.concat(out, ",") .. "]"
        else
            for k, val in pairs(v) do
                if type(k) == "string" or type(k) == "number" then
                    if type(val) ~= "function" and type(val) ~= "userdata" and type(val) ~= "thread" then
                        out[#out + 1] = encodeString(tostring(k)) .. ":" .. encodeValue(val, seen)
                    end
                end
            end
            seen[v] = nil
            return "{" .. table.concat(out, ",") .. "}"
        end
    end
    return "null"
end

function Json.Encode(value)
    return encodeValue(value, {})
end

local UNESCAPE = {
    ['"'] = '"',
    ['\\'] = '\\',
    ['/'] = '/',
    ['b'] = '\b',
    ['f'] = '\f',
    ['n'] = '\n',
    ['r'] = '\r',
    ['t'] = '\t',
}

local function skipWs(str, idx)
    local _, nextIdx = str:find("^[ \t\r\n]*", idx)
    return (nextIdx or (idx - 1)) + 1
end

local parseValue

local function parseString(str, idx)
    idx = idx + 1
    local out = {}
    local len = #str
    while idx <= len do
        local c = str:sub(idx, idx)
        if c == '"' then
            return table.concat(out), idx + 1
        elseif c == '\\' then
            local esc = str:sub(idx + 1, idx + 1)
            if esc == 'u' then
                local hex = str:sub(idx + 2, idx + 5)
                local code = tonumber(hex, 16)
                out[#out + 1] = (code and code < 128) and string.char(code) or "?"
                idx = idx + 6
            else
                out[#out + 1] = UNESCAPE[esc] or esc
                idx = idx + 2
            end
        else
            out[#out + 1] = c
            idx = idx + 1
        end
    end
    return nil, idx, "unterminated string"
end

local function parseNumber(str, idx)
    local s, e = str:find("^%-?%d+%.?%d*[eE]?[%+%-]?%d*", idx)
    if not s then return nil, idx, "invalid number" end
    local num = tonumber(str:sub(s, e))
    if not num then return nil, idx, "invalid number" end
    return num, e + 1
end

local function parseArray(str, idx)
    idx = skipWs(str, idx + 1)
    local arr = {}
    if str:sub(idx, idx) == "]" then return arr, idx + 1 end
    -- JSON null has no Lua equivalent. Storing it would leave a hole whose
    -- behaviour under #, ipairs and re-encoding is undefined, so reject it
    -- instead of silently shifting or corrupting later elements.
    local n = 0
    while idx <= #str do
        local val, nextIdx, err = parseValue(str, idx)
        if err then return nil, nextIdx, err end
        if val == nil then return nil, nextIdx, "null array element is not representable" end
        n = n + 1
        arr[n] = val
        idx = skipWs(str, nextIdx)
        local c = str:sub(idx, idx)
        if c == "]" then return arr, idx + 1 end
        if c ~= "," then return nil, idx, "expected ',' or ']'" end
        idx = skipWs(str, idx + 1)
    end
    return nil, idx, "unterminated array"
end

local function parseObject(str, idx)
    idx = skipWs(str, idx + 1)
    local obj = {}
    if str:sub(idx, idx) == "}" then return obj, idx + 1 end
    while idx <= #str do
        if str:sub(idx, idx) ~= '"' then return nil, idx, "expected string key" end
        local key, nextIdx, err = parseString(str, idx)
        if err then return nil, nextIdx, err end
        idx = skipWs(str, nextIdx)
        if str:sub(idx, idx) ~= ":" then return nil, idx, "expected ':'" end
        idx = skipWs(str, idx + 1)
        local val, valNext, vErr = parseValue(str, idx)
        if vErr then return nil, valNext, vErr end
        obj[key] = val
        idx = skipWs(str, valNext)
        local c = str:sub(idx, idx)
        if c == "}" then return obj, idx + 1 end
        if c ~= "," then return nil, idx, "expected ',' or '}'" end
        idx = skipWs(str, idx + 1)
    end
    return nil, idx, "unterminated object"
end

parseValue = function(str, idx)
    idx = skipWs(str, idx)
    local c = str:sub(idx, idx)
    if c == '"' then
        return parseString(str, idx)
    elseif c == '{' then
        return parseObject(str, idx)
    elseif c == '[' then
        return parseArray(str, idx)
    elseif c == 't' and str:sub(idx, idx + 3) == "true" then
        return true, idx + 4
    elseif c == 'f' and str:sub(idx, idx + 4) == "false" then
        return false, idx + 5
    elseif c == 'n' and str:sub(idx, idx + 3) == "null" then
        return nil, idx + 4
    elseif c == '-' or (c >= '0' and c <= '9') then
        return parseNumber(str, idx)
    end
    return nil, idx, "unexpected token at " .. tostring(idx)
end

function Json.Decode(str)
    if type(str) ~= "string" or str == "" then return nil, "empty input" end
    local val, nextIdx, err = parseValue(str, 1)
    if err then return nil, err end
    if skipWs(str, nextIdx or #str + 1) <= #str then
        return nil, "trailing content at " .. tostring(skipWs(str, nextIdx or #str + 1))
    end
    return val, nil
end

return Json
