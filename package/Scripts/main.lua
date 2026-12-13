--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- LunarRay Gameplay Entry Point (Scripts/main.lua)
-- Executes in the SAME shared global Lua environment as Scripts/init.lua once a world finishes loading.

local Console = require("GUI.Console")
local Devices = require("Core.Devices")
local BuildSystem = require("Core.BuildSystem")
local InventorySystem = require("Core.InventorySystem")
local WorldEditor = require("Core.WorldEditor")
local PauseMenu = require("GUI.PauseMenu")

-- Stage 2: invoked after World, ContentRegistry, Biomes, Player01, Entities, and IO are ready.
function OnInitAllLoaded()
    if AppState then
        AppState.sessionCount = (AppState.sessionCount or 0) + 1
    end

    -- Load all self-registering commands in Scripts/Commands/
    local loaded = Script.LoadScriptFolder("Commands")
    print(string.format("[main.lua] Loaded %d console command(s) from Scripts/Commands (session #%d).",
        loaded.count or 0, (AppState and AppState.sessionCount) or 1))

    -- Initialize gameplay UI & systems
    Console.Init({ visible = false })
    Devices.Init()
    InventorySystem.Init()
    BuildSystem.Init()
    WorldEditor.Init()
    PauseMenu.Init()
end

function OnPauseChanged(paused)
    PauseMenu.SetVisible(paused == true)
end

-- Invoked when Game.ReturnToMenu() unloads the active world.
function OnWorldUnloading()
    PauseMenu.Destroy()
    if WorldEditor.Shutdown then WorldEditor.Shutdown() end
    if BuildSystem.Shutdown then BuildSystem.Shutdown() end
    if InventorySystem.Shutdown then InventorySystem.Shutdown() end
    if Devices.Shutdown then Devices.Shutdown() end
    if Console.Destroy then Console.Destroy() end
end
