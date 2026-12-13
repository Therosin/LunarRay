--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- LunarRay Gameplay Entry Point (Scripts/main.lua)
-- Executes in the shared global Lua environment once a world finishes loading.
-- Opts into composable Core subsystems and componentized GUI screens/HUDs.

local Console = require("GUI.Console")
local Devices = require("Core.Devices")
local Stats = require("Core.Stats")
local StatusEffects = require("Core.StatusEffects")
local Vitals = require("Core.Vitals")
local Containers = require("Core.Containers")
local Inventory = require("Core.Inventory")
local Interaction = require("Core.Interaction")
local Harvesting = require("Core.Harvesting")
local Crafting = require("Core.Crafting")
local BuildSystem = require("Core.BuildSystem")
local WorldEditor = require("Core.WorldEditor")

local VitalsHud = require("GUI.VitalsHud")
local StatusHud = require("GUI.StatusHud")
local RespawnModal = require("GUI.RespawnModal")
local InteractionHud = require("GUI.InteractionHud")
local Notifications = require("GUI.Notifications")
local InventoryUI = require("GUI.Inventory")
local CraftingUI = require("GUI.Crafting")
local ContainerUI = require("GUI.Container")
local PauseMenu = require("GUI.PauseMenu")

local _inputUnsubs = {}

local function bindWindowToggle(action, uiModule, openFn)
    if not (Input and Input.RegisterPressAction) then return end
    _inputUnsubs[#_inputUnsubs + 1] = Input.RegisterPressAction(action, function()
        if Screen and Screen.IsTextInputActive and Screen.IsTextInputActive() then return false end
        if Game and Game.IsPaused and Game.IsPaused() then return false end
        if uiModule.IsOpen() then
            uiModule.Close()
        else
            openFn()
        end
        return true
    end, 10)
end

-- Stage 2: invoked after World, ContentRegistry, Biomes, Player01, Entities, and IO are ready.
function OnInitAllLoaded()
    if AppState then
        AppState.sessionCount = (AppState.sessionCount or 0) + 1
    end

    -- Load all self-registering commands in Scripts/Commands/
    local loaded = Script.LoadScriptFolder("Commands")
    print(string.format("[main.lua] Loaded %d console command(s) from Scripts/Commands (session #%d).",
        loaded.count or 0, (AppState and AppState.sessionCount) or 1))

    -- Initialize composable Core subsystems (authority-first: works in standalone & MP)
    Stats.Init()
    StatusEffects.Init()
    Vitals.Init()
    Containers.Init()
    Inventory.Init()
    Interaction.Init()
    Harvesting.RegisterDefaults()
    Crafting.Init()
    Devices.Init()
    BuildSystem.Init()
    WorldEditor.Init()

    -- Initialize componentized HUDs & menus
    Console.Init({ visible = false })
    VitalsHud.Init()
    StatusHud.Init()
    RespawnModal.Init()
    InteractionHud.Init()
    Notifications.Init()
    PauseMenu.Init()

    bindWindowToggle("toggle_inventory", InventoryUI, function() InventoryUI.Open() end)
    bindWindowToggle("toggle_crafting", CraftingUI, function() CraftingUI.Open() end)
end

function OnPauseChanged(paused)
    PauseMenu.SetVisible(paused == true)
end

-- Invoked when Game.ReturnToMenu() unloads the active world.
function OnWorldUnloading()
    for i = 1, #_inputUnsubs do
        if type(_inputUnsubs[i]) == "function" then pcall(_inputUnsubs[i]) end
    end
    _inputUnsubs = {}

    PauseMenu.Destroy()
    ContainerUI.Destroy()
    CraftingUI.Destroy()
    InventoryUI.Destroy()
    Notifications.Destroy()
    InteractionHud.Destroy()
    RespawnModal.Destroy()
    StatusHud.Destroy()
    VitalsHud.Destroy()

    if WorldEditor.Shutdown then WorldEditor.Shutdown() end
    if BuildSystem.Shutdown then BuildSystem.Shutdown() end
    if Devices.Shutdown then Devices.Shutdown() end
    Crafting.Shutdown()
    Interaction.Shutdown()
    Inventory.Shutdown()
    Containers.Shutdown()
    Vitals.Shutdown()
    StatusEffects.Shutdown()
    Stats.Shutdown()
    if Console.Destroy then Console.Destroy() end
end
