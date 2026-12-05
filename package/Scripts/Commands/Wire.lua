-- Commands/Wire.lua
local Command = require("Core.Command")
local CommandManager = require("Core.Command.Manager")

local WireCommand = Command {
    name = "wire",
    summary = "Connect two entity IO ports: wire <srcId> <srcPort> <dstId> <dstPort>",
    usage = "wire <srcId> <srcPort> <dstId> <dstPort>",
    run = function(ctx, args)
        if not IO then
            ctx:Error("IO API is not available.")
            return
        end
        if not args or #args < 4 then
            ctx:Warn("Usage: wire <srcId> <srcPort> <dstId> <dstPort>")
            return
        end
        local wireId, err = IO.Connect(args[1], args[2], args[3], args[4], "player:Player01")
        if wireId then
            ctx:Print(string.format("Connected %s.%s -> %s.%s (%s)", args[1], args[2], args[3], args[4], wireId))
        else
            ctx:Error(tostring(err or "Failed to connect wire."))
        end
    end,
}

local UnwireCommand = Command {
    name = "unwire",
    summary = "Disconnect an IO wire by endpoints or wire ID",
    usage = "unwire <wireId> | unwire <srcId> <srcPort> <dstId> <dstPort>",
    run = function(ctx, args)
        if not IO then
            ctx:Error("IO API is not available.")
            return
        end
        if not args or #args < 1 then
            ctx:Warn("Usage: unwire <wireId> | unwire <srcId> <srcPort> <dstId> <dstPort>")
            return
        end
        local ok, err
        if #args == 1 then
            ok, err = IO.DisconnectWire(args[1], "player:Player01")
        elseif #args >= 4 then
            ok, err = IO.Disconnect(args[1], args[2], args[3], args[4], "player:Player01")
        else
            ctx:Warn("Usage: unwire <wireId> | unwire <srcId> <srcPort> <dstId> <dstPort>")
            return
        end
        if ok then
            ctx:Print("Disconnected.")
        else
            ctx:Error(tostring(err or "Failed to disconnect wire."))
        end
    end,
}

CommandManager.Register(WireCommand)
CommandManager.Register(UnwireCommand)
