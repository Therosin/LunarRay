--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Build/Catalog.lua
-- Lua-driven library of placeable buildables, voxel grid blocks, devices, tools, and equippable items.
-- Everything is registered, instanced, and configured purely in Lua — zero C# item/recipe hardcoding.

local Catalog = {
    _entries = {},
    _order = {},
    _defaultsLoaded = false,
}

local function normalizeId(id)
    if type(id) ~= "string" then return nil end
    local s = id:match("^%s*(.-)%s*$")
    if s == "" then return nil end
    return s:lower()
end

function Catalog.Register(spec)
    assert(type(spec) == "table", "Catalog.Register expects a table spec.")
    local id = normalizeId(spec.id)
    assert(id, "Catalog entry requires a non-empty string id.")

    local isNew = Catalog._entries[id] == nil
    local entry = {
        id = id,
        name = spec.name or id,
        shortLabel = spec.shortLabel or (spec.name or id):sub(1, 4):upper(),
        category = spec.category or "Misc",
        kind = spec.kind or "entity", -- "grid_block" | "entity" | "tool" | "item"
        color = spec.color or { r = 130, g = 148, b = 175, a = 255 },
        icon = spec.icon,
        brush = spec.brush,
        prefabId = spec.prefabId,
        modelPath = spec.modelPath,
        modelYaml = spec.modelYaml,
        voxelScale = tonumber(spec.voxelScale) or 1.0,
        enforceConnectivity = (spec.enforceConnectivity ~= nil and spec.enforceConnectivity ~= false)
            or (spec.enforceConnectivity == nil and spec.connectivity ~= false),
        connectivity = (spec.enforceConnectivity ~= nil and spec.enforceConnectivity ~= false)
            or (spec.enforceConnectivity == nil and spec.connectivity ~= false),
        size = spec.size or { x = 1.0, y = 1.0, z = 1.0 },
        cost = spec.cost,
        equipSlot = spec.equipSlot,
        stats = spec.stats,
        description = spec.description or "",
        onPrimary = spec.onPrimary,
        onSecondary = spec.onSecondary,
        onUse = spec.onUse,
    }

    Catalog._entries[id] = entry
    if isNew then
        table.insert(Catalog._order, id)
    end
    return entry
end

function Catalog.Unregister(id)
    local key = normalizeId(id)
    if not key or not Catalog._entries[key] then return false end
    Catalog._entries[key] = nil
    for i = #Catalog._order, 1, -1 do
        if Catalog._order[i] == key then
            table.remove(Catalog._order, i)
            break
        end
    end
    return true
end

function Catalog.Get(id)
    local key = normalizeId(id)
    return key and Catalog._entries[key] or nil
end

function Catalog.List(category)
    local out = {}
    local filter = (type(category) == "string" and category ~= "" and category:lower() ~= "all") and category:lower() or nil
    for i = 1, #Catalog._order do
        local entry = Catalog._entries[Catalog._order[i]]
        if entry and (not filter or entry.category:lower() == filter) then
            table.insert(out, entry)
        end
    end
    return out
end

function Catalog.Categories()
    local seen = {}
    local list = {}
    for i = 1, #Catalog._order do
        local entry = Catalog._entries[Catalog._order[i]]
        if entry and not seen[entry.category] then
            seen[entry.category] = true
            table.insert(list, entry.category)
        end
    end
    return list
end

function Catalog.Clear()
    Catalog._entries = {}
    Catalog._order = {}
    Catalog._defaultsLoaded = false
end

--- Populates a starter catalog of buildable grid blocks, bundled devices, tools, and example equippable gear.
--- Game authors may call Catalog.Clear() or add/replace any entry from their own scripts.
function Catalog.RegisterDefaultPack()
    if Catalog._defaultsLoaded then
        return Catalog
    end
    Catalog._defaultsLoaded = true

    -- 1. Buildable Voxel Grid Blocks
    Catalog.Register({
        id = "grid_stone",
        name = "Stone Block",
        shortLabel = "STN",
        category = "Blocks",
        kind = "grid_block",
        brush = "stone",
        voxelScale = 1.0,
        icon = "Textures/Blocks/default_stone.png",
        color = { r = 138, g = 148, b = 160, a = 255 },
        description = "1m structural stone block (starts or extends a buildable grid)",
    })
    Catalog.Register({
        id = "grid_wood",
        name = "Timber Block",
        shortLabel = "WOD",
        category = "Blocks",
        kind = "grid_block",
        brush = "wood",
        voxelScale = 1.0,
        icon = "Textures/Blocks/default_wood.png",
        color = { r = 148, g = 104, b = 68, a = 255 },
        description = "1m structural timber block",
    })
    Catalog.Register({
        id = "grid_cobble",
        name = "Cobble Block",
        shortLabel = "CBL",
        category = "Blocks",
        kind = "grid_block",
        brush = "cobble",
        voxelScale = 1.0,
        icon = "Textures/Blocks/default_cobble.png",
        color = { r = 112, g = 118, b = 128, a = 255 },
        description = "1m cobblestone block",
    })
    Catalog.Register({
        id = "grid_glass",
        name = "Glass Block",
        shortLabel = "GLS",
        category = "Blocks",
        kind = "grid_block",
        brush = "glass",
        voxelScale = 1.0,
        icon = "Textures/Blocks/default_glass.png",
        color = { r = 120, g = 200, b = 235, a = 255 },
        description = "1m clear glass block",
    })
    Catalog.Register({
        id = "grid_copper",
        name = "Copper Stone",
        shortLabel = "CPR",
        category = "Blocks",
        kind = "grid_block",
        brush = "stone+copper",
        voxelScale = 1.0,
        icon = "Textures/Resources/default_mineral_copper.png",
        color = { r = 204, g = 136, b = 78, a = 255 },
        description = "1m copper-veined stone block",
    })
    Catalog.Register({
        id = "grid_micro_stone",
        name = "Micro Stone (0.5m)",
        shortLabel = "M.5",
        category = "Blocks",
        kind = "grid_block",
        brush = "stone",
        voxelScale = 0.5,
        icon = "Textures/Blocks/default_stone.png",
        color = { r = 160, g = 175, b = 195, a = 255 },
        description = "0.5m fine-scale structural grid block",
    })

    -- 2. Entity Devices & Logic Prefabs (auto-discovered if loaded)
    local lampSheet = "Textures/Atlas/LunarRay/indicator-lamps.png"
    local dirtySheet2 = "Textures/Atlas/DirtySpaceRedux/t002.png"
    local devicePresets = {
        { id = "switch", name = "Toggle Switch", shortLabel = "SW", category = "Devices", icon = dirtySheet2 .. "#4,0@16x16", color = { r = 80, g = 200, b = 135, a = 255 }, size = { x = 0.6, y = 0.6, z = 0.6 } },
        { id = "button", name = "Momentary Button", shortLabel = "BTN", category = "Devices", icon = "Textures/Atlas/LunarRay/logic-buttons.png#0,3@2x4", color = { r = 235, g = 165, b = 70, a = 255 }, size = { x = 0.5, y = 0.4, z = 0.5 } },
        { id = "lamp", name = "Indicator Lamp", shortLabel = "LMP", category = "Devices", icon = lampSheet .. "#1,0@2x4", color = { r = 245, g = 215, b = 110, a = 255 }, size = { x = 0.7, y = 0.7, z = 0.7 } },
        { id = "lamp_red", name = "Red Indicator Lamp", shortLabel = "RED", category = "Devices", icon = lampSheet .. "#1,1@2x4", color = { r = 255, g = 55, b = 40, a = 255 }, size = { x = 0.7, y = 0.7, z = 0.7 } },
        { id = "lamp_green", name = "Green Indicator Lamp", shortLabel = "GRN", category = "Devices", icon = lampSheet .. "#1,2@2x4", color = { r = 90, g = 255, b = 60, a = 255 }, size = { x = 0.7, y = 0.7, z = 0.7 } },
        { id = "lamp_blue", name = "Blue Indicator Lamp", shortLabel = "BLU", category = "Devices", icon = lampSheet .. "#1,3@2x4", color = { r = 45, g = 140, b = 255, a = 255 }, size = { x = 0.7, y = 0.7, z = 0.7 } },
        { id = "auto_door", name = "Automatic Door", shortLabel = "DOR", category = "Devices", icon = dirtySheet2 .. "#11,1@16x16", color = { r = 105, g = 155, b = 210, a = 255 }, size = { x = 1.0, y = 2.0, z = 0.3 } },
        { id = "programmable_block", name = "Programmable Block", shortLabel = "CPU", category = "Devices", icon = dirtySheet2 .. "#8,2@16x16", color = { r = 90, g = 145, b = 225, a = 255 }, size = { x = 1.0, y = 1.0, z = 1.0 } },
        { id = "logic_and", name = "AND Gate", shortLabel = "AND", category = "Logic", icon = "Textures/Atlas/LunarRay/logic-buttons.png#0,0@2x4", color = { r = 120, g = 190, b = 235, a = 255 }, size = { x = 0.8, y = 0.8, z = 0.8 } },
        { id = "logic_or", name = "OR Gate", shortLabel = "OR", category = "Logic", icon = "Textures/Atlas/LunarRay/logic-buttons.png#0,1@2x4", color = { r = 120, g = 215, b = 175, a = 255 }, size = { x = 0.8, y = 0.8, z = 0.8 } },
        { id = "logic_not", name = "NOT Gate", shortLabel = "NOT", category = "Logic", icon = "Textures/Atlas/LunarRay/logic-buttons.png#0,2@2x4", color = { r = 225, g = 115, b = 115, a = 255 }, size = { x = 0.8, y = 0.8, z = 0.8 } },
        { id = "logic_xor", name = "XOR Gate", shortLabel = "XOR", category = "Logic", icon = "Textures/Atlas/LunarRay/logic-controls.png#0,0@2x2", color = { r = 190, g = 145, b = 235, a = 255 }, size = { x = 0.8, y = 0.8, z = 0.8 } },
        { id = "logic_delay", name = "Delay Gate", shortLabel = "DLY", category = "Logic", icon = "Textures/Atlas/LunarRay/logic-controls.png#0,1@2x2", color = { r = 225, g = 190, b = 105, a = 255 }, size = { x = 0.8, y = 0.8, z = 0.8 } },
        { id = "treasure_chest", name = "Supply Chest", shortLabel = "SUP", category = "Devices", icon = "Textures/UI/treasure_chest.png", color = { r = 195, g = 145, b = 70, a = 255 }, size = { x = 0.9, y = 0.8, z = 0.9 } },
    }

    local available = {}
    if Entities and Entities.GetPrefabIds then
        for _, pid in ipairs(Entities.GetPrefabIds() or {}) do
            available[pid:lower()] = true
        end
    end

    for _, d in ipairs(devicePresets) do
        if next(available) == nil or available[d.id] then
            Catalog.Register({
                id = d.id,
                name = d.name,
                shortLabel = d.shortLabel,
                category = d.category,
                kind = "entity",
                prefabId = d.id,
                icon = d.icon,
                color = d.color,
                size = d.size,
                description = "Placeable " .. d.name .. " entity (mounts onto terrain or buildable grids)",
            })
        end
    end

    if available.scout_npc then
        Catalog.Register({
            id = "scout_npc",
            name = "Frontier Scout",
            shortLabel = "SCT",
            category = "NPCs",
            kind = "entity",
            prefabId = "scout_npc",
            color = { r = 110, g = 185, b = 220, a = 255 },
            size = { x = 0.8, y = 1.8, z = 0.8 },
            description = "Placeable scout NPC",
        })
    end

    -- Auto-register any additional custom entity prefabs authored by the game!
    for pid, _ in pairs(available) do
        if not Catalog.Get(pid) then
            Catalog.Register({
                id = pid,
                name = pid,
                shortLabel = pid:sub(1, 3):upper(),
                category = "Devices",
                kind = "entity",
                prefabId = pid,
                color = { r = 145, g = 165, b = 200, a = 255 },
                description = "Custom entity prefab (" .. pid .. ")",
            })
        end
    end

    -- 3. Tools
    Catalog.Register({
        id = "tool_deconstruct",
        name = "Deconstruct Tool",
        shortLabel = "REM",
        category = "Tools",
        kind = "tool",
        color = { r = 225, g = 90, b = 90, a = 255 },
        description = "Removes targeted voxel grid blocks or deconstructs entities",
    })

    -- 4. Example Equippable Gear (demonstrates persisted PlayerData equipment & stats!)
    Catalog.Register({
        id = "suit_lunar",
        name = "Lunar Exosuit",
        shortLabel = "SUIT",
        category = "Gear",
        kind = "item",
        equipSlot = "armor",
        stats = { armor = 20, max_hp = 25 },
        color = { r = 135, g = 175, b = 245, a = 255 },
        description = "Equippable exosuit (+20 Armor, +25 Max HP)",
    })
    Catalog.Register({
        id = "tool_plasma_wrench",
        name = "Plasma Wrench",
        shortLabel = "WRN",
        category = "Gear",
        kind = "item",
        equipSlot = "mainhand",
        stats = { build_speed = 15, reach_bonus = 2 },
        color = { r = 245, g = 180, b = 85, a = 255 },
        description = "Equippable engineer wrench (+15 Build Speed, +2 Reach)",
    })

    return Catalog
end

return Catalog
