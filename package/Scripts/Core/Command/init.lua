-- Core/Command/init.lua
-- Reusable Command definition class for LunarRay.
-- Commands are pure runtime descriptors; register them into Core.Command.Manager.

local Command = {}
Command.__index = Command

local function normalizeName(name)
    assert(type(name) == "string", "Command name must be a string")
    local trimmed = name:match("^%s*(.-)%s*$")
    assert(trimmed ~= "", "Command name cannot be empty")
    return trimmed:lower()
end

local function copyArray(t)
    local out = {}
    if type(t) ~= "table" then return out end
    for i = 1, #t do
        local v = t[i]
        if type(v) == "string" and v:match("%S") then
            out[#out + 1] = v:match("^%s*(.-)%s*$"):lower()
        end
    end
    return out
end

--- Constructs a new Command definition.
--- @param spec table { name, aliases?, summary?, usage?, help?, cheat?, hidden?, schema?, run }
function Command.new(spec)
    assert(type(spec) == "table", "Command spec must be a table")
    local name = normalizeName(spec.name)
    local run = spec.run or spec.execute or spec.handler
    assert(type(run) == "function", "Command '" .. name .. "' requires a 'run(ctx, args)' function")

    local self = setmetatable({
        name = name,
        aliases = copyArray(spec.aliases),
        summary = tostring(spec.summary or ""),
        usage = tostring(spec.usage or name),
        help = spec.help,
        cheat = (spec.cheat == true) or (spec.CHEAT == true),
        hidden = spec.hidden == true,
        schema = spec.schema,
        run = run,
        meta = spec.meta or {},
    }, Command)

    return self
end

--- Resolves command help text for an optional topic (supports string or fun(topic):string).
function Command:GetHelp(topic)
    if type(self.help) == "function" then
        local ok, result = pcall(self.help, topic, self)
        if ok and result ~= nil then
            return tostring(result)
        end
    elseif type(self.help) == "string" and self.help ~= "" then
        return self.help
    end

    local lines = { "Usage: " .. self.usage }
    if self.summary ~= "" then
        lines[#lines + 1] = self.summary
    end
    if #self.aliases > 0 then
        lines[#lines + 1] = "Aliases: " .. table.concat(self.aliases, ", ")
    end
    if self.cheat then
        lines[#lines + 1] = "Note: Requires cheats enabled."
    end
    return table.concat(lines, "\n")
end

--- Validates parsed arguments against this command's optional ParseArgs schema.
function Command:Validate(parsedArgs)
    if not self.schema then
        return true, nil
    end
    return parsedArgs:validate(self.schema)
end

function Command:__tostring()
    return "Command(" .. self.name .. ")"
end

return setmetatable(Command, {
    __call = function(_, spec)
        return Command.new(spec)
    end,
})
