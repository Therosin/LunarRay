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
local Session = require("Core.Session")
local Devices = require("Core.Devices")
local DeviceEditor = require("GUI.DeviceEditor")
local Stats = require("Core.Stats")
local ActorMeta = require("Core.ActorMeta")
local StatusEffects = require("Core.StatusEffects")
local Vitals = require("Core.Vitals")
local Containers = require("Core.Containers")
local Inventory = require("Core.Inventory")
local Stamina = require("Core.Stamina")
local Interaction = require("Core.Interaction")
local InteractionContext = require("Core.InteractionContext")
local Hotbar = require("Core.Hotbar")
local HotbarUI = require("GUI.Hotbar")
local Harvesting = require("Core.Harvesting")
local Crafting = require("Core.Crafting")
local Engineering = require("Core.Engineering")
local Fieldwork = require("Core.Fieldwork")
local WorldEvents = require("Core.WorldEvents")
local NpcBridge = require("Core.NpcBridge")
local BuildSystem = require("Core.BuildSystem")
local WorldEditor = require("Core.WorldEditor")

local VitalsHud = require("GUI.VitalsHud")
local StatusHud = require("GUI.StatusHud")
local RespawnModal = require("GUI.RespawnModal")
local InteractionHud = require("GUI.InteractionHud")
local Notifications = require("GUI.Notifications")
local InventoryUI = require("GUI.Inventory")
local CraftingUI = require("GUI.Crafting")
local ProgressionUI = require("GUI.Progression")
local ContainerUI = require("GUI.Container")
local PauseMenu = require("GUI.PauseMenu")

local _inputUnsubs = {}
local _contextUnsubs = {}

local function bindWindowToggle(action, uiModule, openFn)
    if not (Input and Input.RegisterPressAction) then return end
    -- Mirror Core/Build/init.lua: non-suppressible so the key can close the open window
    -- while its own modal gate is active, while respecting text input & external suppression when closed.
    _inputUnsubs[#_inputUnsubs + 1] = Input.RegisterPressAction(action, function()
        if uiModule.IsOpen() then
            if Screen and Screen.IsTextInputActive and Screen.IsTextInputActive() then return false end
            uiModule.Close()
            return true
        end
        if Game and Game.IsPaused and Game.IsPaused() then return false end
        if Screen and Screen.IsTextInputActive and Screen.IsTextInputActive() then return false end
        if Input.Suppress and Input.Suppress.IsActive and Input.Suppress.IsActive() then return false end
        openFn()
        return true
    end, 50, { suppressible = false })
end

-- Stage 2: invoked after World, ContentRegistry, Biomes, Player01, Entities, and IO are ready.
function OnInitAllLoaded()
    if AppState then
        AppState.sessionCount = (AppState.sessionCount or 0) + 1
    end

    local loaded = Script.LoadScriptFolder("Commands")
    print(string.format("[main.lua] Loaded %d console command(s) from Scripts/Commands (session #%d).",
        loaded.count or 0, (AppState and AppState.sessionCount) or 1))

    -- Initialize session & Core subsystems (authority-first: works in standalone & MP)
    Session.Init()
    Stats.Init()
    ActorMeta.Init()
    StatusEffects.Init()
    Vitals.Init()
    Containers.Init()
    Hotbar.Init({ pageCount = 3 })
    Inventory.Init()
    Stamina.Init()
    Interaction.Init()
    Harvesting.RegisterDefaults()
    Crafting.Init()
    Engineering.Init()
    Fieldwork.Init()
    WorldEvents.Init()
    NpcBridge.Init()
    local actor = Session.GetLocalActorId()
    Devices.Init({ actorId = actor })

    -- Game-defined interaction contexts (Lua gameplay state only).
    InteractionContext.Init()
    InteractionContext.Register("play")
    InteractionContext.Register("build")

    BuildSystem.Init({
        actorId = actor,
        canOpenCatalog = function(id)
            return InteractionContext.IsActive("build") and Hotbar.GetProfile(id) == "build"
        end,
    })
    WorldEditor.Init()

    -- Keep the catalog consistent even if another gameplay system switches profiles directly.
    table.insert(_contextUnsubs, Hotbar.OnChanged(function(changedActor)
        if Session.SameActor(changedActor, actor) and Hotbar.GetProfile(actor) ~= "build"
            and BuildSystem.BuildCatalogUI.IsOpen() then
            BuildSystem.BuildCatalogUI.Close()
        end
    end))

    table.insert(_contextUnsubs, InteractionContext.OnChanged(function(previous, current)
        if current == "play" then
            Hotbar.SetProfile(actor, "play")
        elseif current == "build" then
            Hotbar.SetProfile(actor, "build")
        end
        HotbarUI.SetMode(current)
        if current ~= "build" and BuildSystem.BuildCatalogUI.IsOpen() then
            BuildSystem.BuildCatalogUI.Close()
        end
    end))

    InteractionContext.Switch("play")

    if Input and Input.RegisterDefaultBinding then
        local release = Input.RegisterDefaultBinding("toggle_context", "Tab")
        if release then table.insert(_inputUnsubs, release) end
    end
    if Input and Input.RegisterPressAction then
        table.insert(_inputUnsubs, Input.RegisterPressAction("toggle_context", function()
            if World and World.IsEditMode and World.IsEditMode() then return false end
            if Game and Game.IsPaused and Game.IsPaused() then return false end
            if Screen and Screen.IsTextInputActive and Screen.IsTextInputActive() then return false end
            if Input.Suppress and Input.Suppress.IsActive and Input.Suppress.IsActive() then return false end
            local current = InteractionContext.GetActive()
            local nextContext = (current == "play") and "build" or "play"
            InteractionContext.Switch(nextContext)
            return true
        end))
    end

    -- Initialize componentized HUDs & menus
    Console.Init({ visible = false })
    -- VitalsHud.Init()
    -- StatusHud.Init()
    RespawnModal.Init()
    InteractionHud.Init()
    Notifications.Init()
    ProgressionUI.Init()
    PauseMenu.Init()

    bindWindowToggle("toggle_crafting", CraftingUI, CraftingUI.Open)
    bindWindowToggle("toggle_progression", ProgressionUI, ProgressionUI.Open)

    -- Acquire authoritative actor identity and initial snapshots in MP
    Session.RequestInitialSync()
end

function OnPauseChanged(paused)
    PauseMenu.SetVisible(paused == true)
end

-- Invoked when Game.ReturnToMenu() unloads the active world; isolated with pcall so one failure never aborts teardown.
function OnWorldUnloading()
    HotbarUI.SetMode(nil)
    for i = 1, #_contextUnsubs do
        if type(_contextUnsubs[i]) == "function" then pcall(_contextUnsubs[i]) end
    end
    _contextUnsubs = {}

    for i = 1, #_inputUnsubs do
        if type(_inputUnsubs[i]) == "function" then pcall(_inputUnsubs[i]) end
    end
    _inputUnsubs = {}

    local cleanups = {
        PauseMenu.Destroy,
        ContainerUI.Destroy,
        CraftingUI.Destroy,
        ProgressionUI.Destroy,
        InventoryUI.Destroy,
        Notifications.Destroy,
        InteractionHud.Destroy,
        RespawnModal.Destroy,
        StatusHud.Destroy,
        VitalsHud.Destroy,
        WorldEditor.Shutdown,
        BuildSystem.Shutdown,
        DeviceEditor.Destroy,
        Devices.Shutdown,
        InteractionContext.Shutdown,
        NpcBridge.Shutdown,
        WorldEvents.Shutdown,
        Fieldwork.Shutdown,
        Engineering.Shutdown,
        Crafting.Shutdown,
        Interaction.Shutdown,
        Inventory.Shutdown,
        Hotbar.Shutdown,
        Containers.Shutdown,
        Stamina.Shutdown,
        Vitals.Shutdown,
        StatusEffects.Shutdown,
        ActorMeta.Shutdown,
        Stats.Shutdown,
        Session.Shutdown,
        Console.Destroy,
    }
    for i = 1, #cleanups do
        if type(cleanups[i]) == "function" then
            pcall(cleanups[i])
        end
    end
end
