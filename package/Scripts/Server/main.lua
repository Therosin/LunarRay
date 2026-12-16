--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Dedicated server entry point.
-- Loads the exact same composable Core subsystems as standalone mode so server
-- authority and singleplayer gameplay share one implementation.

local Session = require("Core.Session")
local Stats = require("Core.Stats")
local ActorMeta = require("Core.ActorMeta")
local StatusEffects = require("Core.StatusEffects")
local Vitals = require("Core.Vitals")
local Containers = require("Core.Containers")
local Inventory = require("Core.Inventory")
local Interaction = require("Core.Interaction")
local Harvesting = require("Core.Harvesting")
local Crafting = require("Core.Crafting")
local Engineering = require("Core.Engineering")
local Fieldwork = require("Core.Fieldwork")
local WorldEvents = require("Core.WorldEvents")
local NpcBridge = require("Core.NpcBridge")
local Stamina = require("Core.Stamina")
local GridBuilder = require("Core.Build.GridBuilder")

Server.ClearOwner("server_main")

Server.On("world.ready", function(event)
    Session.Init()
    Stats.Init()
    ActorMeta.Init()
    StatusEffects.Init()
    Vitals.Init()
    Containers.Init()
    Inventory.Init({ starterGear = false })
    Stamina.Init()
    Interaction.Init()
    Harvesting.RegisterDefaults()
    Crafting.Init()
    Engineering.Init()
    Fieldwork.Init()
    WorldEvents.Init()
    NpcBridge.Init()
    GridBuilder.Init()
    print("Lua server ready: " .. tostring(event.worldId))
end, "server_main")

Server.On("player.joined", function(event)
    local actorId = event.actorId
    if actorId then
        Inventory.EnsureActor(actorId)
        Inventory.GrantStarterGear(actorId)
        Fieldwork.GrantKit(actorId)
        Stats.EnsureDefaults(actorId)
    end
    print("Joined: " .. event.player:GetName() .. " (" .. tostring(actorId) .. ")")
end, "server_main")

Server.On("shutdown", function(event)
    local shutdowns = {
        GridBuilder.Shutdown,
        NpcBridge.Shutdown,
        WorldEvents.Shutdown,
        Fieldwork.Shutdown,
        Engineering.Shutdown,
        Crafting.Shutdown,
        Interaction.Shutdown,
        Inventory.Shutdown,
        Containers.Shutdown,
        Stamina.Shutdown,
        Vitals.Shutdown,
        StatusEffects.Shutdown,
        ActorMeta.Shutdown,
        Stats.Shutdown,
        Session.Shutdown,
    }
    for i = 1, #shutdowns do
        if type(shutdowns[i]) == "function" then
            pcall(shutdowns[i])
        end
    end
    print("Lua server stopping: " .. tostring(event.worldId))
end, "server_main")
