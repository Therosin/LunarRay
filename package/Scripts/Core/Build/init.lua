--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Core/Build/init.lua
-- Opt-in Grid Builder, Placeables Catalog, Persisted Inventory/Stats/Hotbar, and HUD/Catalog windows.
-- Game authors opt in by calling require("Core.Build").Init() inside Scripts/main.lua,
-- or omit it to build their own building/inventory/HUD layer on top of PlayerData.* and World.Preview.*.

local Catalog = require("Core.Build.Catalog")
local GridBuilder = require("Core.Build.GridBuilder")
local TextureMode = require("Core.Build.TextureMode")
local Hotbar = require("Core.Hotbar")
local Inventory = require("Core.Inventory")
local Stats = require("Core.Stats")
local HotbarUI = require("GUI.Hotbar")
local BuildCatalogUI = require("GUI.BuildCatalog")

local Build = {
    _initialized = false,
    _unsubs = {},
    _frameTaskId = nil,
    Catalog = Catalog,
    GridBuilder = GridBuilder,
    TextureMode = TextureMode,
    Hotbar = Hotbar,
    Inventory = Inventory,
    Stats = Stats,
    HotbarUI = HotbarUI,
    BuildCatalogUI = BuildCatalogUI,
}

local DEFAULT_HOTBAR = {
    "grid_stone",
    "grid_wood",
    "grid_glass",
    "switch",
    "lamp",
    "auto_door",
    "logic_and",
    "programmable_block",
    "tool_deconstruct",
}

local DEFAULT_STATS = {
    hp = 100,
    max_hp = 100,
    armor = 0,
    build_speed = 100,
}

local BUILD_META_SECTION = "build_pack"

local function hasPersistedSection(actorId, section)
    return PlayerData ~= nil and PlayerData.Has ~= nil and PlayerData.Has(actorId, section)
end

local function ensureActorDefaults(actorId, defaultStats, defaultHotbar)
    Stats.EnsureDefaults(actorId, defaultStats or DEFAULT_STATS)
    Hotbar.EnsureDefaults(actorId, defaultHotbar or DEFAULT_HOTBAR)

    -- Grant starter example gear strictly once per fresh actor/new-game so ordinary world reloads
    -- never replenish dropped/consumed gear and authored InitialData inventories are never overwritten.
    local meta = (PlayerData and PlayerData.Get) and PlayerData.Get(actorId, BUILD_META_SECTION) or nil
    local alreadySeeded = (type(meta) == "table" and meta.starterGearGranted == true)
        or hasPersistedSection(actorId, "inventory")
        or hasPersistedSection(actorId, "equipment")

    if not alreadySeeded then
        Inventory.Add(actorId, "suit_lunar", 1)
        Inventory.Add(actorId, "tool_plasma_wrench", 1)
        if PlayerData and PlayerData.Set then
            PlayerData.Set(actorId, BUILD_META_SECTION, { starterGearGranted = true })
        end
    end
end

function Build.Init(opts)
    if Build._initialized then
        return Build
    end
    Build._initialized = true

    opts = opts or {}
    local actorId = opts.actorId or "player:Player01"
    local defaultStats = opts.defaultStats or DEFAULT_STATS
    local defaultHotbar = opts.defaultHotbar or DEFAULT_HOTBAR
    GridBuilder._actorId = actorId
    if opts.reach then GridBuilder._reach = tonumber(opts.reach) or 12.0 end
    if opts.creativeMode ~= nil then GridBuilder.SetCreativeMode(opts.creativeMode == true) end

    if opts.registerDefaults ~= false then
        Catalog.RegisterDefaultPack()
    end

    ensureActorDefaults(actorId, defaultStats, defaultHotbar)

    if Save and Save.OnWorldLoaded then
        table.insert(Build._unsubs, Save.OnWorldLoaded(function(_worldId, _isNewGame)
            ensureActorDefaults(actorId, defaultStats, defaultHotbar)
            HotbarUI.Refresh()
            if BuildCatalogUI.IsOpen() then
                BuildCatalogUI.Refresh()
            end
        end))
    end

    if opts.showHotbar ~= false then
        HotbarUI.Init(actorId)
    end
    TextureMode.Init(actorId)

    if Input and Input.RegisterPressAction then
        -- Hotbar quick-slot keys 1..9 (active only when NOT in Sauerbraten sculpt edit mode)
        for i = 1, Hotbar.SLOT_COUNT do
            local slotIdx = i
            table.insert(Build._unsubs, Input.RegisterPressAction("palette_" .. slotIdx, function()
                if (World and World.IsEditMode and World.IsEditMode()) or TextureMode.IsActive() then
                    return false
                end
                Hotbar.Select(actorId, slotIdx)
                return true
            end))
        end

        table.insert(Build._unsubs, Input.RegisterPressAction("build_rotate", function()
            if (World and World.IsEditMode and World.IsEditMode()) or TextureMode.IsActive() then
                return false
            end
            GridBuilder.Rotate(90)
            return true
        end))

        table.insert(Build._unsubs, Input.RegisterPressAction("build_place", function()
            if (World and World.IsEditMode and World.IsEditMode()) or TextureMode.IsActive() then
                return false
            end
            if Screen and (Screen.IsCursorUnlocked() or Screen.IsPointerOverUI()) then
                return false
            end
            local ok = GridBuilder.PrimaryAction(actorId)
            return ok == true
        end))

        table.insert(Build._unsubs, Input.RegisterPressAction("build_remove", function()
            if (World and World.IsEditMode and World.IsEditMode()) or TextureMode.IsActive() then
                return false
            end
            if Screen and (Screen.IsCursorUnlocked() or Screen.IsPointerOverUI()) then
                return false
            end
            local ok = GridBuilder.SecondaryAction(actorId)
            return ok == true
        end))

        table.insert(Build._unsubs, Input.RegisterPressAction("toggle_inventory", function()
            if BuildCatalogUI.IsOpen() then
                BuildCatalogUI.Close()
                return true
            end
            if Input and Input.Suppress and Input.Suppress.IsActive and Input.Suppress.IsActive() then
                return false
            end
            BuildCatalogUI.Open(actorId)
            return true
        end, 50))
    end

    if Tasks and Tasks.on_frame then
        Build._frameTaskId = Tasks.on_frame(function()
            TextureMode.Update()
            local inEdit = World and World.IsEditMode and World.IsEditMode()
            local inTex = TextureMode.IsActive()
            HotbarUI.SetVisible(not inEdit and not inTex)

            -- The optional terrain editor owns the shared preview channel while active.
            -- Inactive modes must not clear or overwrite it every frame.
            if inEdit then
                return
            end

            if inTex then
                if World and World.Preview then
                    World.Preview.Clear()
                end
                return
            end

            if Input and Input.GetMouseWheel and Screen and not Screen.IsCursorUnlocked() and not Screen.IsPointerOverUI() then
                local wheel = Input.GetMouseWheel()
                if wheel and wheel ~= 0 then
                    Hotbar.Cycle(actorId, wheel > 0 and -1 or 1)
                end
            end

            GridBuilder.UpdatePreview(actorId)
        end)
    end

    return Build
end

function Build.Shutdown()
    for _, unsub in ipairs(Build._unsubs) do
        if type(unsub) == "function" then
            pcall(unsub)
        end
    end
    Build._unsubs = {}
    if Build._frameTaskId and Tasks and Tasks.cancel then
        pcall(Tasks.cancel, Build._frameTaskId)
        Build._frameTaskId = nil
    end
    if World and World.Preview then
        World.Preview.Clear()
    end
    BuildCatalogUI.Close()
    TextureMode.Destroy()
    HotbarUI.Destroy()
    Build._initialized = false
end

return Build
