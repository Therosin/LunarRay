-- Commands/Help.lua
local Command = require("Core.Command")
local CommandManager = require("Core.Command.Manager")

local HelpCommand = Command {
    name = "help",
    aliases = { "?" },
    summary = "List available commands or show detailed help for one command",
    usage = "help [command] [topic]",
    help = function(topic)
        if topic == "cheats" then
            return "Commands marked [cheat] require cheats enabled (CommandManager.SetCheatsEnabled(true))."
        end
        return "Usage: help [command] [topic]\nLists all registered commands, or prints help for a specific command.\nTry: help tp  |  help reload  |  help help cheats"
    end,
    run = function(ctx, args)
        local target = args:getArg(1)
        if target then
            local cmd = CommandManager.Find(tostring(target))
            if not cmd then
                ctx:Error("No command named '" .. tostring(target) .. "'.")
                return
            end
            ctx:Print(cmd:GetHelp(args:getArg(2)))
            return
        end

        local list = CommandManager.List(false)
        ctx:Print("Commands (" .. tostring(#list) .. "):")
        for i = 1, #list do
            local c = list[i]
            local tag = c.cheat and " [cheat]" or ""
            local summary = c.summary ~= "" and (" - " .. c.summary) or ""
            ctx:Print("  " .. c.name .. tag .. summary)
        end
        ctx:Print("Type 'help <command>' for usage details.")
    end,
}

CommandManager.Register(HelpCommand)
