--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- LunarRay Game Boot Script (runs BEFORE world creation).
-- Game authors can require() custom modules here and return overrides for
-- world dimensions, chunk depth, biome sets, player controller, and startup hooks.
-- To replace the built-in Console or Commands with your own, simply omit or swap
-- the Script.LoadScriptFolder("Commands") / require("GUI.Console") lines below.

return {
    game = {
        title = "LunarRay - Octree World Engine",
        player_script = "Core/Player.lua",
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

    -- Invoked after World, ContentRegistry, Biomes, and Player01 are initialized.
    on_world_ready = function()
        -- Load all self-registering commands in Scripts/Commands/
        local loaded = Script.LoadScriptFolder("Commands")
        print(string.format("[init.lua] Loaded %d console command(s) from Scripts/Commands.", loaded.count or 0))

        -- Initialize the built-in Lua Console UI (press ` / ~ to toggle)
        local Console = require("GUI.Console")
        Console.Init({ visible = false })

        -- Optional bundled logic devices & contextual wiring UX (E interact, H wires, X/Z wire tool).
        -- Remove or omit this block if your game provides its own device/wiring layer.
        local Devices = require("Devices")
        Devices.Init()

        -- Optional bundled Grid Builder, Placeables Catalog, Hotbar HUD & Character/Inventory UI (1-9, Q, I).
        -- Remove or omit this block if your game provides its own building/inventory UI.
        local Build = require("Build")
        Build.Init()

        require("test")
    end,
}
