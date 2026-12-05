-- Commands/Tp.lua
local Command = require("Core.Command")
local CommandManager = require("Core.Command.Manager")

local TpCommand = Command {
    name = "tp",
    aliases = { "teleport" },
    summary = "Teleport player to (x, z) on terrain or exact (x, y, z)",
    usage = "tp <x> [y] <z> [+snap]",
    cheat = true,
    help = "Usage:\n  tp <x> <z>          Teleport to (x, z) and land on terrain surface\n  tp <x> <y> <z>      Teleport to exact 3D coordinates\n  tp <x> <y> <z> +snap  Teleport and snap to ground",
    run = function(ctx, args)
        if not Player then
            ctx:Warn("No active Player bound.")
            return
        end

        local a1 = tonumber(args:getArg(1))
        local a2 = tonumber(args:getArg(2))
        local a3 = tonumber(args:getArg(3))

        if not a1 or not a2 then
            ctx:Error("Usage: tp <x> [y] <z>")
            return
        end

        local x, y, z
        local snap = args:getFlag("snap", false)
        if a3 then
            x, y, z = a1, a2, a3
        else
            x, z = a1, a2
            y = (World and World.GetTerrainHeight and World.GetTerrainHeight(x, z) or Player.y) + 1.5
            snap = true
        end

        Player.x = x
        Player.y = y
        Player.z = z
        Player.vx = 0
        Player.vy = 0
        Player.vz = 0
        if snap then
            Player:snap_to_ground()
        end

        local biome = World and World.Biomes and World.Biomes.GetAt(Player.x, Player.z) or "?"
        ctx:Print(string.format("Teleported to (%.1f, %.1f, %.1f) [%s]", Player.x, Player.y, Player.z, tostring(biome)))
    end,
}

CommandManager.Register(TpCommand)
