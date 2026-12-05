-- Commands/Dist.lua
local Command = require("Core.Command")
local CommandManager = require("Core.Command.Manager")

local DistCommand = Command {
    name = "dist",
    aliases = { "viewdist", "renderdist" },
    summary = "Get or set chunk render distance (2..24) and show render stats",
    usage = "dist [radius]",
    schema = {
        args = {
            [1] = { name = "radius", kind = "number" },
        },
    },
    run = function(ctx, args)
        if not World or not World.GetRenderDistance then
            ctx:Warn("World streaming API unavailable.")
            return
        end

        local radius = args:getArg(1)
        if radius then
            World.SetRenderDistance(math.floor(radius))
        end

        local cur = World.GetRenderDistance()
        local chunks = World.GetActiveChunkCount and World.GetActiveChunkCount() or 0
        local draws = World.GetDrawCallCount and World.GetDrawCallCount() or 0
        local atlas = World.GetAtlasTileCount and World.GetAtlasTileCount() or 0
        local tris = World.GetTriangleCount and World.GetTriangleCount() or 0
        ctx:Print(string.format(
            "Render distance: %d chunks | Active: %d | Draws: %d (Atlas: %d) | Tris: %d",
            cur, chunks, draws, atlas, tris))
    end,
}

CommandManager.Register(DistCommand)
