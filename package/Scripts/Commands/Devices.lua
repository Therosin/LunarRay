-- Commands/Devices.lua
local Command = require("Core.Command")
local CommandManager = require("Core.Command.Manager")

local DevicesCommand = Command {
    name = "devices",
    aliases = { "entities" },
    summary = "List nearby entities (or all entities) with IDs, prefabs, positions, and IO ports",
    usage = "devices [radius]",
    run = function(ctx, args)
        if not Entities then
            ctx:Error("Entities API is not available.")
            return
        end

        local list
        local radius = tonumber(args and args[1])
        if radius and Player then
            list = Entities.QueryRadius(Player.x, Player.y, Player.z, radius) or {}
            ctx:Print(string.format("Entities within %.1fm (%d):", radius, #list))
        else
            list = Entities.GetAll() or {}
            ctx:Print(string.format("All entities (%d):", #list))
        end

        for _, ent in ipairs(list) do
            local x, y, z = ent:GetPosition()
            local portSummary = ""
            if ent:HasIO() and IO and IO.GetPorts then
                local p = IO.GetPorts(ent)
                local ins, outs = {}, {}
                for _, ip in ipairs(p.inputs or {}) do table.insert(ins, ip.name .. "=" .. tostring(ip.value)) end
                for _, op in ipairs(p.outputs or {}) do table.insert(outs, op.name .. "=" .. tostring(op.value)) end
                portSummary = string.format(" | in:[%s] out:[%s]", table.concat(ins, ","), table.concat(outs, ","))
            end
            ctx:Print(string.format("  %s (%s) @ (%.1f, %.1f, %.1f)%s",
                ent:GetId(), ent:GetPrefabId(), x, y, z, portSummary))
        end
    end,
}

CommandManager.Register(DevicesCommand)
