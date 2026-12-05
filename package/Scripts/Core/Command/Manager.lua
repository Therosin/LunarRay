-- Core/Command/Manager.lua
-- Central command registry & execution dispatcher (UI-agnostic; usable by Console, chat, scripts, or headless servers).

local ParseArgs = require("lib.ParseArgs")

local Manager = {
    _commands = {},       -- [canonicalName] = { cmd = Command, opts = table }
    _aliases = {},        -- [alias] = canonicalName
    _cheatsEnabled = true,
}

local function normalize(name)
    if type(name) ~= "string" then return nil end
    local s = name:match("^%s*(.-)%s*$")
    if s == "" then return nil end
    return s:lower()
end

local function makeDefaultContext()
    return {
        source = "script",
        Print = function(_, msg) print(tostring(msg or "")) end,
        Warn = function(_, msg) LogWarning(tostring(msg or "")) end,
        Error = function(_, msg) LogError(tostring(msg or "")) end,
        Clear = function(_) end,
    }
end

--- Enables or disables cheat-flagged commands globally.
function Manager.SetCheatsEnabled(enabled)
    Manager._cheatsEnabled = enabled == true
end

function Manager.GetCheatsEnabled()
    return Manager._cheatsEnabled
end

--- Registers (or hot-replaces) a Command definition and its aliases.
function Manager.Register(cmd, opts)
    assert(type(cmd) == "table" and type(cmd.name) == "string" and type(cmd.run) == "function",
        "CommandManager.Register expects a Command object")

    local key = normalize(cmd.name)
    assert(key, "Command name cannot be empty")

    -- Clean up any previous registration & stale aliases so hot-reloading is idempotent
    if Manager._commands[key] then
        Manager.Unregister(key)
    end

    -- Protect against a new command name colliding with another command's alias
    local aliasOwner = Manager._aliases[key]
    if aliasOwner and aliasOwner ~= key then
        LogWarning("Command '" .. key .. "' overrides alias previously owned by '" .. aliasOwner .. "'.")
        Manager._aliases[key] = nil
    end

    local entryOpts = type(opts) == "table" and opts or {}
    Manager._commands[key] = {
        cmd = cmd,
        opts = entryOpts,
    }

    if type(cmd.aliases) == "table" then
        for i = 1, #cmd.aliases do
            local alias = normalize(cmd.aliases[i])
            if alias and alias ~= key then
                if Manager._commands[alias] then
                    LogWarning("Ignoring alias '" .. alias .. "' for command '" .. key .. "': collides with command '" .. alias .. "'.")
                elseif Manager._aliases[alias] and Manager._aliases[alias] ~= key then
                    LogWarning("Ignoring alias '" .. alias .. "' for command '" .. key .. "': already bound to '" .. Manager._aliases[alias] .. "'.")
                else
                    Manager._aliases[alias] = key
                end
            end
        end
    end

    return cmd
end

--- Removes a command and any aliases pointing to it.
function Manager.Unregister(name)
    local key = normalize(name)
    if not key then return false end
    key = Manager._aliases[key] or key

    if not Manager._commands[key] then
        return false
    end

    Manager._commands[key] = nil
    for alias, target in pairs(Manager._aliases) do
        if target == key then
            Manager._aliases[alias] = nil
        end
    end
    return true
end

function Manager.Clear()
    Manager._commands = {}
    Manager._aliases = {}
end

--- Looks up a command by canonical name or alias.
function Manager.Find(name)
    local key = normalize(name)
    if not key then return nil, nil end
    local canonical = Manager._aliases[key] or key
    local entry = Manager._commands[canonical]
    if not entry then return nil, nil end
    return entry.cmd, entry.opts
end

--- Returns a sorted list of registered Command objects.
function Manager.List(includeHidden)
    local list = {}
    for _, entry in pairs(Manager._commands) do
        if includeHidden or not entry.cmd.hidden then
            list[#list + 1] = entry.cmd
        end
    end
    table.sort(list, function(a, b) return a.name < b.name end)
    return list
end

--- Parses and executes a command line (optional leading '/' or '!' is stripped automatically).
--- @param rawLine string
--- @param ctx? table Output context providing Print/Warn/Error/Clear methods
--- @return boolean ok, string? errorOrMessage
function Manager.Execute(rawLine, ctx)
    ctx = ctx or makeDefaultContext()
    if type(rawLine) ~= "string" then
        return false, "Command line must be a string."
    end

    local trimmed = rawLine:match("^%s*(.-)%s*$")
    if trimmed == "" then
        return true, nil
    end

    -- Strip optional chat/console prefix ('/' or '!')
    local first = trimmed:sub(1, 1)
    if first == "/" or first == "!" then
        trimmed = trimmed:sub(2):match("^%s*(.-)%s*$")
    end
    if trimmed == "" then
        return true, nil
    end

    local cmdName, rest = trimmed:match("^(%S+)%s*(.*)$")
    if not cmdName then
        return false, "Empty command."
    end

    local cmd, opts = Manager.Find(cmdName)
    if not cmd then
        local err = "Unknown command '" .. cmdName .. "'. Type 'help' to list commands."
        ctx:Error(err)
        return false, err
    end

    if cmd.cheat and not Manager._cheatsEnabled then
        local err = "Command '" .. cmd.name .. "' requires cheats enabled."
        ctx:Warn(err)
        return false, err
    end

    local parsed = ParseArgs.parseArgs(rest or "")
    parsed.raw = rest or ""
    parsed.commandName = cmd.name

    local valid, validationErr = cmd:Validate(parsed)
    if not valid then
        ctx:Error(validationErr)
        ctx:Print("Usage: " .. cmd.usage)
        return false, validationErr
    end

    ctx.command = cmd
    ctx.opts = opts

    local ok, result = pcall(cmd.run, ctx, parsed)
    if not ok then
        local msg = "Command '" .. cmd.name .. "' failed: " .. tostring(result)
        ctx:Error(msg)
        return false, msg
    end

    return true, result
end

return Manager
