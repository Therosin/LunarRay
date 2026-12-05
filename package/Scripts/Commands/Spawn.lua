-- Commands/Spawn.lua
local Command = require("Core.Command")
local CommandManager = require("Core.Command.Manager")

local function snapYaw90(yawRad)
    local deg = (yawRad or 0) * (180 / math.pi)
    return (math.floor((deg + 45) / 90) * 90) % 360
end

local SpawnCommand = Command {
    name = "spawn",
    aliases = { "place" },
    summary = "Spawn an entity prefab snapped in front of the crosshair (or list prefabs)",
    usage = "spawn <prefabId|list> [distance]",
    run = function(ctx, args)
        if not Entities then
            ctx:Error("Entities API is not available.")
            return
        end

        local prefabId = args and args[1]
        if not prefabId or prefabId == "" or prefabId == "list" then
            local ids = Entities.GetPrefabIds() or {}
            ctx:Print("Entity prefabs (" .. tostring(#ids) .. "): " .. table.concat(ids, ", "))
            return
        end

        local x, y, z = 0, 0, 0
        local yaw = 0

        if Player then
            yaw = snapYaw90(Player.yaw)
        end

        local dist = tonumber(args[2])
        local hit = (not dist) and World and World.RaycastFromCamera and World.RaycastFromCamera(24) or nil
        if hit then
            x, y, z = Entities.SnapToGrid(hit.hitX, hit.hitY, hit.hitZ, hit.normalX, hit.normalY, hit.normalZ)
        elseif Player then
            local d = dist or 4.0
            local fx = math.cos(Player.yaw)
            local fz = math.sin(Player.yaw)
            local px = Player.x + fx * d
            local pz = Player.z + fz * d
            local py = (World and World.GetTerrainHeight and World.GetTerrainHeight(px, pz)) or Player.y
            x, y, z = Entities.SnapToGrid(px, py, pz, 0, 1, 0)
        end

        local ok, entOrErr = pcall(function()
            return Entities.Spawn(prefabId, x, y, z, { yaw = yaw, owner = "player:Player01" })
        end)
        if not ok then
            ctx:Error("Spawn failed: " .. tostring(entOrErr))
            return
        end

        ctx:Print(string.format("Spawned %s (%s) at (%.1f, %.1f, %.1f) yaw=%d",
            entOrErr:GetName(), entOrErr:GetId(), x, y, z, yaw))
    end,
}

CommandManager.Register(SpawnCommand)
