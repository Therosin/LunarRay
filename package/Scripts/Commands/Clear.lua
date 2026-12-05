-- Commands/Clear.lua
local Command = require("Core.Command")
local CommandManager = require("Core.Command.Manager")

local ClearCommand = Command {
    name = "clear",
    aliases = { "cls" },
    summary = "Clear console output history",
    usage = "clear",
    run = function(ctx)
        if ctx.Clear then
            ctx:Clear()
        end
    end,
}

CommandManager.Register(ClearCommand)
