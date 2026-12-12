--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- LunarRay Boot Script (Scripts/init.lua)
-- Runs BEFORE world creation in the shared global Lua environment.
-- Globals defined here (e.g. AppState) remain available when Scripts/main.lua executes
-- after a world is loaded via Game.LoadWorld(...).
require "common"

AppState = {
    booted = true,
    sessionCount = 0,
}

-- Stage 1: invoked once VFS, Window, Audio, Screen, Settings, and Game APIs are ready (no world loaded yet).
function OnInitPreloaded()
    local MainMenu = require("GUI.MainMenu")
    MainMenu.Show()
end

function OnGameStateChanged(state)
    local MainMenu = require("GUI.MainMenu")
    local LoadingScreen = require("GUI.LoadingScreen")
    if state == "loading" then
        MainMenu.Hide()
        LoadingScreen.Show()
    elseif state == "playing" or state == "paused" then
        MainMenu.Hide()
        LoadingScreen.Hide()
    elseif state == "menu" then
        LoadingScreen.Hide()
        MainMenu.Show()
    end
end

-- Stage 3: invoked during deferred loading and chunk-burst warmup (progress in [0, 1]).
function OnLoadProgress(stage, progress, detail)
    local LoadingScreen = require("GUI.LoadingScreen")
    LoadingScreen.SetProgress(stage, progress, detail)
end

-- Stage 4: invoked once the player's chunk and initial terrain ring have streamed and uploaded.
function OnWorldReady(worldId)
end

function OnReturnToMenu()
    OnGameStateChanged("menu")
end

return {
    game = {
        title = "LunarRay - Octree World Engine",
        -- player_script intentionally inherits [controls].player_script from engine.toml.
        -- A game-specific init.lua may still override it explicitly.
        main_script = "main.lua",
        defer_world_load = true,
    },

    world = {
        -- Minimum world height is 128; sea_level defaults automatically to floor(height / 3).
        -- Omit height to inherit [world].world_height from engine.toml (default 256 => sea_level 85).
        chunk_depth = 4,             -- 16x16x16 chunks
        organic_biomes = true,
        -- Leave biomes omitted or empty to auto-discover every YAML in Assets/World/Biomes/
        -- biomes = { "Plains", "Highlands", "Islands" },
        spawn = { x = 24, z = 24 },
    },
}
