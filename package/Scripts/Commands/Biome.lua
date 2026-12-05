-- Commands/Biome.lua
local Command = require("Core.Command")
local CommandManager = require("Core.Command.Manager")

local BiomeCommand = Command {
    name = "biome",
    summary = "Inspect biome and surface height at current position or given (x, z)",
    usage = "biome [x] [z]",
    run = function(ctx, args)
        local x = tonumber(args:getArg(1)) or (Player and Player.x or 0)
        local z = tonumber(args:getArg(2)) or (Player and Player.z or 0)
        local biome = World and World.Biomes and World.Biomes.GetAt(x, z) or "Unknown"
        local height = World and World.GetTerrainHeight and World.GetTerrainHeight(x, z) or 0
        local sea = World and World.GetSeaLevel and World.GetSeaLevel() or 0
        ctx:Print(string.format(
            "Biome at (%.1f, %.1f): %s | SurfaceY: %.2f (SeaLevel: %.0f)",
            x, z, tostring(biome), height, sea))
    end,
}

CommandManager.Register(BiomeCommand)
