--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Core/Build/init.lua
-- Opt-in builder and placeables catalog. Inventory is an independent system.
-- Game authors opt in with require("Core.BuildSystem").Init() in Scripts/main.lua.

local Catalog = require("Core.Build.Catalog")
local GridBuilder = require("Core.Build.GridBuilder")
local TextureMode = require("Core.Build.TextureMode")
local Hotbar = require("Core.Hotbar")
local HotbarSystem = require("Core.HotbarSystem")
local BuildCatalogUI = require("GUI.BuildCatalog")

local Build = {
    _initialized = false,
    _unsubs = {},
    _frameTaskId = nil,
    Catalog = Catalog,
    GridBuilder = GridBuilder,
    TextureMode = TextureMode,
    Hotbar = Hotbar,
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

function Build.Init(opts)
    if Build._initialized then
        return Build
    end
    opts = opts or {}
    local actorId = opts.actorId or "player:Player01"
    -- Validate before mutating shared state, so a corrected retry still initializes.
    HotbarSystem.ValidateActor(actorId)
    Build._initialized = true

    local defaultHotbar = opts.defaultHotbar or DEFAULT_HOTBAR
    GridBuilder._actorId = actorId
    if opts.reach then GridBuilder._reach = tonumber(opts.reach) or 12.0 end
    if opts.creativeMode ~= nil then GridBuilder.SetCreativeMode(opts.creativeMode == true) end

    if opts.registerDefaults ~= false then
        Catalog.RegisterDefaultPack()
    end

    GridBuilder.Init(opts)

    Hotbar.EnsureDefaults(actorId, defaultHotbar, "default")

    if Save and Save.OnWorldLoaded then
        table.insert(Build._unsubs, Save.OnWorldLoaded(function(_worldId, _isNewGame)
            Hotbar.EnsureDefaults(actorId, defaultHotbar, "default")
            HotbarSystem.Refresh()
            if BuildCatalogUI.IsOpen() then
                BuildCatalogUI.Refresh()
            end
        end))
    end

    HotbarSystem.Acquire("build", actorId, Catalog.Get, opts.showHotbar ~= false, TextureMode.IsActive)
    TextureMode.Init(actorId)

    if Input and Input.RegisterPressAction then
        table.insert(Build._unsubs, Input.RegisterPressAction("toggle_build", function()
            if BuildCatalogUI.IsOpen() then
                -- This window is still open; a focused text field means another control owns the
                -- keystroke, so don't close underneath it.
                if Screen and Screen.IsTextInputActive and Screen.IsTextInputActive() then return false end
                BuildCatalogUI.Close()
                return true
            end
            if Input.Suppress and Input.Suppress.IsActive and Input.Suppress.IsActive() then return false end
            if type(opts.canOpenCatalog) == "function" and not opts.canOpenCatalog(actorId) then return false end
            BuildCatalogUI.Open(actorId)
            return true
        end, 50, { suppressible = false }))

        table.insert(Build._unsubs, Input.RegisterPressAction("build_rotate", function()
            if (World and World.IsEditMode and World.IsEditMode()) or TextureMode.IsActive() then
                return false
            end
            if Screen and Screen.IsCursorUnlocked and Screen.IsCursorUnlocked() then return false end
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
    end

    if Tasks and Tasks.on_frame then
        Build._frameTaskId = Tasks.on_frame(function()
            TextureMode.Update()
            local inEdit = World and World.IsEditMode and World.IsEditMode()
            local inTex = TextureMode.IsActive()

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

            GridBuilder.UpdatePreview(actorId)
        end)
    end

    return Build
end

function Build.Shutdown()
    GridBuilder.Shutdown()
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
    Build._initialized = false
    HotbarSystem.Release("build")
end

return Build
