-- Commands/Fly.lua
local Command = require("Core.Command")
local CommandManager = require("Core.Command.Manager")

local FlyCommand = Command {
    name = "fly",
    summary = "Toggle or explicitly set player flight mode",
    usage = "fly [on|off]",
    cheat = true,
    run = function(ctx, args)
        if not Player then
            ctx:Warn("No active Player bound.")
            return
        end

        local mode = args:getArg(1)
        if mode then
            local s = tostring(mode):lower()
            if s == "on" or s == "true" or s == "1" then
                Player.is_flying = true
            elseif s == "off" or s == "false" or s == "0" then
                Player.is_flying = false
            else
                ctx:Error("Expected 'on' or 'off'.")
                return
            end
        else
            Player.is_flying = not Player.is_flying
        end

        ctx:Print("Flight mode: " .. (Player.is_flying and "ON" or "OFF"))
    end,
}

CommandManager.Register(FlyCommand)
