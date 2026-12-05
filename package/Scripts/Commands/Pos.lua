-- Commands/Pos.lua
local Command = require("Core.Command")
local CommandManager = require("Core.Command.Manager")

local PosCommand = Command {
    name = "pos",
    aliases = { "where" },
    summary = "Print current player position, biome, and terrain elevation",
    usage = "pos",
    run = function(ctx)
        if not Player then
            ctx:Warn("No active Player bound.")
            return
        end
        local biome = World and World.Biomes and World.Biomes.GetAt(Player.x, Player.z) or "?"
        local groundY = World and World.GetTerrainHeight and World.GetTerrainHeight(Player.x, Player.z) or 0
        ctx:Print(string.format(
            "Pos: (%.2f, %.2f, %.2f) | GroundY: %.2f | Biome: %s | State: %s",
            Player.x, Player.y, Player.z, groundY, tostring(biome), tostring(Player.mode_label)))
    end,
}

CommandManager.Register(PosCommand)
