--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Build/Catalog.lua
-- Lua-driven library of placeable buildables, voxel grid blocks, devices, and tools.
-- Everything is registered, instanced, and configured purely in Lua — zero C# item/recipe hardcoding.
-- Item definitions live in Core.Items; Catalog owns placeables.

local Catalog = {
    _entries = {},
    _order = {},
    _defaultsLoaded = false,
    _brushesEnabled = false,
    _brushSource = nil,
    _brushRevision = nil,
    _brushEntries = {},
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
        subcategory = spec.subcategory or spec.subCategory or nil,
        kind = spec.kind or "entity", -- "grid_block" | "entity" | "tool" | "item"
        color = spec.color or { r = 130, g = 148, b = 175, a = 255 },
        icon = spec.icon,
        iconOverlays = spec.iconOverlays,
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
    if Catalog._brushesEnabled then Catalog.SyncBrushes() end
    local key = normalizeId(id)
    return key and Catalog._entries[key] or nil
end

function Catalog.List(category, subcategory)
    if Catalog._brushesEnabled then Catalog.SyncBrushes() end
    local out = {}
    local filter = (type(category) == "string" and category ~= "" and category:lower() ~= "all") and category:lower() or nil
    local subFilter = (type(subcategory) == "string" and subcategory ~= "" and subcategory:lower() ~= "all") and subcategory:lower() or nil
    for i = 1, #Catalog._order do
        local entry = Catalog._entries[Catalog._order[i]]
        -- Items live in the Inventory window; the Build Library lists placeables only.
        if entry and entry.kind ~= "item"
            and (not filter or entry.category:lower() == filter)
            and (not subFilter or (entry.subcategory and entry.subcategory:lower() == subFilter)) then
            table.insert(out, entry)
        end
    end
    return out
end

function Catalog.Categories()
    if Catalog._brushesEnabled then Catalog.SyncBrushes() end
    local seen = {}
    local list = {}
    for i = 1, #Catalog._order do
        local entry = Catalog._entries[Catalog._order[i]]
        -- Do not advertise a category whose only entries are catalog-registered items.
        if entry and entry.kind ~= "item" and not seen[entry.category] then
            seen[entry.category] = true
            table.insert(list, entry.category)
        end
    end
    return list
end

--- Returns sorted unique subcategories for a given top-level category.
--- Pass "all" or nil to aggregate across all categories.
function Catalog.Subcategories(category)
    if Catalog._brushesEnabled then Catalog.SyncBrushes() end
    local seen = {}
    local list = {}
    local filter = (type(category) == "string" and category ~= "" and category:lower() ~= "all") and category:lower() or nil
    for i = 1, #Catalog._order do
        local entry = Catalog._entries[Catalog._order[i]]
        if entry and entry.kind ~= "item" and (not filter or entry.category:lower() == filter) then
            local sub = entry.subcategory
            if type(sub) == "string" and sub ~= "" and not seen[sub] then
                seen[sub] = true
                table.insert(list, sub)
            end
        end
    end
    table.sort(list)
    return list
end

function Catalog.Clear()
    Catalog._entries = {}
    Catalog._order = {}
    Catalog._defaultsLoaded = false
    Catalog._brushesEnabled = false
    Catalog._brushSource = nil
    Catalog._brushRevision = nil
    Catalog._brushEntries = {}
end

local function gridId(label)
    -- Keep the ID used by existing hotbars for this original starter item.
    if label:lower() == "stone+copper" then return "grid_copper" end
    return "grid_" .. label:lower():gsub("[^a-z0-9_]", function(c)
        return string.format("~%02x", c:byte())
    end)
end

--- Projects the engine palette into build entries. Explicit Catalog.Register entries take priority.
function Catalog.SyncBrushes()
    Catalog._brushesEnabled = true
    if not Brushes or not Brushes.GetAll then return Catalog end
    local revision = Brushes.GetRevision and Brushes.GetRevision() or nil
    if revision ~= nil and Catalog._brushSource == Brushes.GetAll and Catalog._brushRevision == revision then
        return Catalog
    end
    local previous = Catalog._brushEntries
    local current = {}
    local function add(id, spec)
        if Catalog._entries[id] == nil or Catalog._entries[id] == previous[id] then
            spec.id = id
            current[id] = Catalog.Register(spec)
        end
    end
    for _, brush in ipairs(Brushes.GetAll() or {}) do
        if type(brush.label) == "string" and brush.label ~= "" then
            local name = brush.name or brush.label:gsub("[%+_%-]+", " "):gsub("^%l", string.upper)
            local id = gridId(brush.label)
            add(id, { name = name, category = "Blocks", kind = "grid_block", brush = brush.label, icon = brush.icon, iconOverlays = brush.iconOverlays })
            if id == "grid_stone" then
                add("grid_micro_stone", {
                    name = "Micro Stone (0.5m)", shortLabel = "M.5", category = "Blocks",
                    kind = "grid_block", brush = brush.label, icon = brush.icon, iconOverlays = brush.iconOverlays, voxelScale = 0.5,
                })
            end
        end
    end
    for id, entry in pairs(previous) do
        if not current[id] and Catalog._entries[id] == entry then Catalog.Unregister(id) end
    end
    Catalog._brushEntries = current
    Catalog._brushSource = Brushes.GetAll
    Catalog._brushRevision = revision
    return Catalog
end

--- Populates a starter catalog of buildable grid blocks, bundled devices and tools.
--- Game authors may call Catalog.Clear() or add/replace any entry from their own scripts.
function Catalog.RegisterDefaultPack()
    if Catalog._defaultsLoaded then
        return Catalog
    end
    Catalog._defaultsLoaded = true

    Catalog.SyncBrushes()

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
        { id = "torch", name = "Standing Torch", shortLabel = "TOR", category = "Devices", color = { r = 245, g = 160, b = 56, a = 255 }, size = { x = 0.4, y = 1.45, z = 0.4 } },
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

    -- 2b. Structure prefabs (modular building parts)
    local structurePresets = {
        -- Medieval Village Kit
        { id = "floor_wood_dark", name = "Wood Floor (Dark)", shortLabel = "FLR", subcategory = "Foundations", prefabId = "floor_wood_dark", color = { r = 120, g = 90, b = 55, a = 255 }, size = { x = 1.0, y = 0.15, z = 1.0 } },
        { id = "wall_plaster_straight", name = "Plaster Wall", shortLabel = "WAL", subcategory = "Walls", prefabId = "wall_plaster_straight", color = { r = 195, g = 185, b = 165, a = 255 }, size = { x = 1.0, y = 2.0, z = 0.3 } },
        { id = "wall_plaster_door_flat", name = "Plaster Wall (Door)", shortLabel = "DOR", subcategory = "Walls", prefabId = "wall_plaster_door_flat", color = { r = 195, g = 185, b = 165, a = 255 }, size = { x = 1.0, y = 2.0, z = 0.3 } },
        { id = "wall_plaster_window_wide", name = "Plaster Wall (Window)", shortLabel = "WIN", subcategory = "Walls", prefabId = "wall_plaster_window_wide", color = { r = 195, g = 185, b = 165, a = 255 }, size = { x = 1.0, y = 2.0, z = 0.3 } },
        { id = "roof_roundtiles_4x4", name = "Round Tile Roof (4x4)", shortLabel = "ROF", subcategory = "Roofs", prefabId = "roof_roundtiles_4x4", color = { r = 160, g = 100, b = 60, a = 255 }, size = { x = 4.0, y = 0.5, z = 4.0 } },
        { id = "stairs_exterior_straight", name = "Exterior Stairs", shortLabel = "STR", subcategory = "Stairs", prefabId = "stairs_exterior_straight", color = { r = 170, g = 160, b = 140, a = 255 }, size = { x = 1.0, y = 1.0, z = 2.0 } },
        { id = "balcony_simple_straight", name = "Balcony (Simple)", shortLabel = "BAL", subcategory = "Balconies", prefabId = "balcony_simple_straight", color = { r = 150, g = 130, b = 100, a = 255 }, size = { x = 1.0, y = 0.3, z = 1.0 } },
        -- Medieval Camp Kit
        { id = "tent_01", name = "Tent (Small)", shortLabel = "TNT", subcategory = "Tents", prefabId = "tent_01", color = { r = 140, g = 110, b = 70, a = 255 }, size = { x = 2.0, y = 1.5, z = 2.0 } },
        { id = "tent_02", name = "Tent (Medium)", shortLabel = "TNT", subcategory = "Tents", prefabId = "tent_02", color = { r = 140, g = 110, b = 70, a = 255 }, size = { x = 3.0, y = 2.0, z = 3.0 } },
        { id = "tent_03", name = "Tent (Large)", shortLabel = "TNT", subcategory = "Tents", prefabId = "tent_03", color = { r = 140, g = 110, b = 70, a = 255 }, size = { x = 4.0, y = 2.5, z = 4.0 } },
        { id = "camp_flooring", name = "Camp Flooring", shortLabel = "FLR", subcategory = "Foundations", prefabId = "camp_flooring", color = { r = 110, g = 90, b = 60, a = 255 }, size = { x = 2.0, y = 0.1, z = 2.0 } },
        -- Survival Kit
        { id = "tent_survival_a", name = "Survival Tent", shortLabel = "TNT", subcategory = "Tents", prefabId = "tent_survival_a", color = { r = 100, g = 120, b = 80, a = 255 }, size = { x = 2.5, y = 1.8, z = 2.0 } },
        { id = "tent_assembled", name = "Assembled Tent", shortLabel = "TNT", subcategory = "Tents", prefabId = "tent_assembled", color = { r = 100, g = 120, b = 80, a = 255 }, size = { x = 3.0, y = 2.0, z = 2.5 } },
        -- Post-Apocalyptic
        { id = "pa_wall_1", name = "Makeshift Wall", shortLabel = "WAL", subcategory = "Walls", prefabId = "pa_wall_1", color = { r = 130, g = 120, b = 100, a = 255 }, size = { x = 2.0, y = 2.0, z = 0.3 } },
        { id = "pa_wall_brick", name = "Brick Wall (Makeshift)", shortLabel = "BRK", subcategory = "Walls", prefabId = "pa_wall_brick", color = { r = 140, g = 110, b = 90, a = 255 }, size = { x = 2.0, y = 2.0, z = 0.3 } },
        { id = "pa_wall_door_boarded", name = "Boarded Door Wall", shortLabel = "DOR", subcategory = "Walls", prefabId = "pa_wall_door_boarded", color = { r = 130, g = 110, b = 85, a = 255 }, size = { x = 2.0, y = 2.0, z = 0.3 } },
        { id = "pa_wall_window", name = "Window Wall (Makeshift)", shortLabel = "WIN", subcategory = "Walls", prefabId = "pa_wall_window", color = { r = 130, g = 120, b = 100, a = 255 }, size = { x = 2.0, y = 2.0, z = 0.3 } },
        { id = "pa_wall_spiked", name = "Spiked Wall", shortLabel = "SPK", subcategory = "Defense", prefabId = "pa_wall_spiked", color = { r = 120, g = 110, b = 90, a = 255 }, size = { x = 2.0, y = 2.0, z = 0.5 } },
        { id = "pa_wooden_wall", name = "Wooden Wall", shortLabel = "WOD", subcategory = "Walls", prefabId = "pa_wooden_wall", color = { r = 120, g = 90, b = 55, a = 255 }, size = { x = 2.0, y = 2.0, z = 0.3 } },
        { id = "pa_wooden_spike_barricade", name = "Spike Barricade", shortLabel = "BAR", subcategory = "Defense", prefabId = "pa_wooden_spike_barricade", color = { r = 110, g = 85, b = 50, a = 255 }, size = { x = 2.0, y = 1.5, z = 0.5 } },
        { id = "pa_ground_planks", name = "Plank Floor", shortLabel = "PLK", subcategory = "Foundations", prefabId = "pa_ground_planks", color = { r = 115, g = 85, b = 50, a = 255 }, size = { x = 2.0, y = 0.1, z = 2.0 } },
    }

    for _, s in ipairs(structurePresets) do
        if next(available) == nil or available[s.id:lower()] then
            Catalog.Register({
                id = s.id,
                name = s.name,
                shortLabel = s.shortLabel,
                category = "Structures",
                subcategory = s.subcategory,
                kind = "entity",
                prefabId = s.prefabId,
                color = s.color,
                size = s.size,
                description = "Placeable structure: " .. s.name,
            })
        end
    end

    -- Auto-register any additional custom entity prefabs authored by the game!
    for pid, _ in pairs(available) do
        if not Catalog.Get(pid) then
            Catalog.Register({
                id = pid,
                name = pid,
                shortLabel = pid:sub(1, 3):upper(),
                category = "Devices",
                subcategory = "Misc",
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

    return Catalog
end

return Catalog
