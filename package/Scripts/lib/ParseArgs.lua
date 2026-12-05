-- Copyright (c) 2025 SvalTek
--
-- This software is released under the MIT License.
-- https://opensource.org/licenses/MIT






---@class ArgParser
---@field flags table<string, boolean>
---@field kvargs table<string, string|number>
---@field args (string|number)[]
local ArgParser = {}
ArgParser.__index = ArgParser

---@param name string
---@param default boolean?
---@return boolean?
function ArgParser:getFlag(name, default)
    local v = self.flags[name]
    if v == nil then return default end
    return v
end

---@param key string
---@param default string?
---@return string|number|nil
function ArgParser:getParam(key, default)
    local v = self.kvargs[key]
    if v == nil then return default end
    return v
end

---@param index integer
---@param default string?
---@return string|number|nil
function ArgParser:getArg(index, default)
    return self.args[index] or default
end

---@param name string
---@return boolean
function ArgParser:hasFlag(name)
    return self.flags[name] ~= nil
end

---@param key string
---@return boolean
function ArgParser:hasParam(key)
    return self.kvargs[key] ~= nil
end

---@param schema table
---@return boolean, string?
function ArgParser:validate(schema)
    -- Validate kvargs
    if schema.kvargs then
        for key, rules in pairs(schema.kvargs) do
            local val = self.kvargs[key]
            if val == nil then
                if rules.required then
                    return false, "Missing required param: " .. key
                elseif rules.default ~= nil then
                    self.kvargs[key] = tostring(rules.default)
                    val = self.kvargs[key]
                end
            end
            if val and rules.kind == "number" then
                local num = tonumber(val)
                if not num then
                    return false, "Param '" .. key .. "' must be a number"
                end
                self.kvargs[key] = num
            end
        end
    end

    -- Validate positional args
    if schema.args then
        for index, rules in pairs(schema.args) do
            local val = self.args[index]
            if val == nil and rules.required then
                return false,
                    "Missing required argument at position " ..
                    index .. (rules.name and (" (" .. rules.name .. ")") or "")
            end
            if val and rules.kind == "number" then
                local num = tonumber(val)
                if not num then
                    return false, "Argument " .. index .. " must be a number"
                end
                self.args[index] = num
            end
        end
    end

    return true
end

--- parses flags, key-value params, and args from a string, respecting quoted strings
--- +flag becomes true, -flag becomes false, --key=value becomes kvarg
---@usage
--- ```lua
--- local arg = parseArgs('+flag1 -flag2 --mode="fast mode" "arg with spaces" hello')
--- print(arg:getFlag("flag1")) -- true
--- print(arg:getFlag("flag2")) -- false
--- print(arg:getParam("mode")) -- "fast mode"
--- print(arg:getArg(1)) -- "arg with spaces"
--- print(arg:getArg(2)) -- "hello"
--- ```
---@param args string: The argument string to parse
---@return ArgParser
local function parseArgs(args)
    local result = { flags = {}, kvargs = {}, args = {} }
    local currentArg = ""
    local inQuotes = false
    local sawToken = false

    local function handleArg(arg)
        if arg:sub(1, 2) == "--" and arg:find("=", 3) then
            local eq = arg:find("=", 3)
            local key = arg:sub(3, eq - 1)
            local value = arg:sub(eq + 1)
            result.kvargs[key] = value
        elseif arg:sub(1, 1) == "+" and #arg > 1 and not tonumber(arg) then
            result.flags[arg:sub(2)] = true
        elseif arg:sub(1, 1) == "-" and #arg > 1 and not tonumber(arg) then
            result.flags[arg:sub(2)] = false
        else
            table.insert(result.args, arg)
        end
    end

    for i = 1, #args do
        local char = args:sub(i, i)

        if char == '"' then
            inQuotes = not inQuotes
            sawToken = true
        elseif (char == ' ' or char == '\t') and not inQuotes then
            if sawToken then
                handleArg(currentArg)
                currentArg = ""
                sawToken = false
            end
        else
            currentArg = currentArg .. char
            sawToken = true
        end
    end

    if sawToken then
        handleArg(currentArg)
    end

    return setmetatable(result, ArgParser)
end

-- local function dump(t)
--     local result = "{ "
--     for k, v in pairs(t) do
--         if type(v) == "table" then
--             result = result .. k .. " = " .. dump(v) .. ", "
--         else
--             result = result .. k .. " = " .. tostring(v) .. ", "
--         end
--     end
--     return result .. "}"
-- end

-- local args = parseArgs('!command +flag1 -flag2 --mode="fast mode" "arg with spaces"')
-- print(dump(args)) -- Output includes flags.flag1, flags.flag2, kvargs.mode, args[1], args[2]


return {
    parseArgs = parseArgs,
    ArgParser = ArgParser
}
