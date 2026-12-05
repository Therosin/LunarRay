-- Commands/Lua.lua
local Command = require("Core.Command")
local CommandManager = require("Core.Command.Manager")
local Inspect = require("lib.Inspect")

local LuaCommand = Command {
    name = "lua",
    aliases = { "eval" },
    summary = "Evaluate a Lua expression or statement in the Global environment",
    usage = "lua <code_or_expression>",
    cheat = true,
    run = function(ctx, args)
        local code = args.raw or ""
        if code:match("^%s*$") then
            ctx:Error("Usage: lua <code_or_expression>")
            return
        end

        -- Try expression form first (`return <code>`), then fall back to raw statement chunk
        local fn, err = load("return " .. code, "console:lua")
        if not fn then
            fn, err = load(code, "console:lua")
        end
        if not fn then
            ctx:Error("Syntax error: " .. tostring(err))
            return
        end

        local ok, res = pcall(fn)
        if not ok then
            ctx:Error("Runtime error: " .. tostring(res))
            return
        end

        if res ~= nil then
            if type(res) == "table" then
                ctx:Print(Inspect(res))
            else
                ctx:Print(tostring(res))
            end
        end
    end,
}

CommandManager.Register(LuaCommand)
