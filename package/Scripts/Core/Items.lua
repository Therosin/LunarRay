--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Core/Items.lua
-- Single authoritative item definition registry shared by Inventory, Containers,
-- Hotbar, Loot, Harvesting, and Crafting.

local Items = {
    _defs = {},
    _order = {},
}

local function normalizeId(id)
    if type(id) ~= "string" then return nil end
    local trimmed = id:match("^%s*(.-)%s*$")
    if not trimmed or trimmed == "" then return nil end
    return trimmed:lower()
end

--- Registers an item definition.
--- @param spec table { id, name?, shortLabel?, description?, category?, tags?, maxStack?, weight?, maxDurability?, equipSlot?, stats?, icon?, iconOverlays?, color?, toolTier?, toolTags?, onUse? }
function Items.Register(spec)
    assert(type(spec) == "table", "Items.Register expects a spec table")
    local id = normalizeId(spec.id)
    assert(id, "Item requires a non-empty string id")

    local tags = {}
    if type(spec.tags) == "table" then
        for i = 1, #spec.tags do
            local t = normalizeId(spec.tags[i])
            if t then tags[t] = true end
        end
    end

    local def = {
        id = id,
        rawId = spec.id,
        name = spec.name or spec.id,
        shortLabel = spec.shortLabel or (spec.name or spec.id):sub(1, 5):upper(),
        description = spec.description or "",
        category = spec.category or "Misc",
        kind = spec.kind or "item",
        tags = tags,
        maxStack = math.max(1, math.floor(tonumber(spec.maxStack) or (spec.equipSlot and 1 or 64))),
        weight = math.max(0, tonumber(spec.weight) or 0),
        maxDurability = spec.maxDurability and math.max(1, tonumber(spec.maxDurability)) or nil,
        equipSlot = spec.equipSlot and normalizeId(spec.equipSlot) or nil,
        stats = type(spec.stats) == "table" and spec.stats or nil,
        icon = spec.icon,
        iconOverlays = spec.iconOverlays,
        color = spec.color,
        toolTier = tonumber(spec.toolTier) or 0,
        toolTags = type(spec.toolTags) == "table" and spec.toolTags or nil,
        onUse = type(spec.onUse) == "function" and spec.onUse or nil,
    }

    if not Items._defs[id] then
        Items._order[#Items._order + 1] = id
    end
    Items._defs[id] = def
    return def
end

function Items.Unregister(id)
    local key = normalizeId(id)
    if not key or not Items._defs[key] then return false end
    Items._defs[key] = nil
    for i = 1, #Items._order do
        if Items._order[i] == key then
            table.remove(Items._order, i)
            break
        end
    end
    return true
end

function Items.Get(id)
    local key = normalizeId(id)
    return key and Items._defs[key] or nil
end

function Items.HasTag(id, tag)
    local def = Items.Get(id)
    local t = normalizeId(tag)
    return def ~= nil and t ~= nil and def.tags[t] == true
end

function Items.FindByTag(tag)
    local t = normalizeId(tag)
    local out = {}
    if not t then return out end
    for i = 1, #Items._order do
        local def = Items._defs[Items._order[i]]
        if def and def.tags[t] then
            out[#out + 1] = def
        end
    end
    return out
end

function Items.GetAll()
    local out = {}
    for i = 1, #Items._order do
        local def = Items._defs[Items._order[i]]
        if def then out[#out + 1] = def end
    end
    return out
end

function Items.Clear()
    Items._defs = {}
    Items._order = {}
end

--- Optional starter item set for the default LunarRay sandbox package.
function Items.RegisterDefaults()
    local defaults = {
        {
            id = "suit_lunar",
            name = "Lunar Exosuit",
            shortLabel = "SUIT",
            category = "Gear",
            tags = { "armor", "suit" },
            maxStack = 1,
            equipSlot = "armor",
            stats = { armor = 20, max_hp = 25 },
            color = { r = 135, g = 175, b = 245, a = 255 },
            description = "Equippable exosuit (+20 Armor, +25 Max HP)",
        },
        {
            id = "tool_plasma_wrench",
            name = "Plasma Wrench",
            shortLabel = "WRN",
            category = "Tools",
            tags = { "tool", "wrench", "pickaxe" },
            maxStack = 1,
            maxDurability = 200,
            toolTier = 2,
            toolTags = { "pickaxe", "wrench" },
            equipSlot = "mainhand",
            stats = { build_speed = 15, reach_bonus = 2 },
            color = { r = 245, g = 180, b = 85, a = 255 },
            description = "Multi-purpose engineer wrench (+15 Build Speed, +2 Reach)",
        },
        {
            id = "stone",
            name = "Stone",
            shortLabel = "STN",
            icon = "Textures/Blocks/default_stone.png",
            category = "Resources",
            tags = { "mineral", "stone", "building" },
            maxStack = 64,
            color = { r = 148, g = 154, b = 164, a = 255 },
            description = "Raw quarried stone.",
        },
        {
            id = "copper_ore",
            name = "Copper Ore",
            shortLabel = "CU",
            icon = "Textures/Blocks/default_stone.png",
            iconOverlays = { "Textures/Resources/default_mineral_copper.png" },
            category = "Resources",
            tags = { "ore", "metal" },
            maxStack = 64,
            color = { r = 212, g = 128, b = 78, a = 255 },
            description = "Unrefined copper ore.",
        },
        {
            id = "copper_ingot",
            name = "Copper Ingot",
            shortLabel = "CUI",
            icon = "Textures/Blocks/default_copper_block.png",
            category = "Materials",
            tags = { "ingot", "metal" },
            maxStack = 64,
            color = { r = 232, g = 148, b = 92, a = 255 },
            description = "Smelted copper ingot.",
        },
        {
            id = "medkit",
            name = "Field Medkit",
            shortLabel = "MED",
            category = "Consumables",
            tags = { "consumable", "healing" },
            maxStack = 10,
            color = { r = 82, g = 204, b = 124, a = 255 },
            description = "Restores 35 Health on use.",
            onUse = function(actor, item)
                local Containers = require("Core.Containers")
                local cid = require("Core.Inventory").GetContainerId(actor)
                local ok, plan = Containers.PlanRemoval(cid, { { id = item.id, count = 1 } })
                if not ok then return false, plan end
                local healed, result = require("Core.Vitals").Heal(actor, 35, {
                    source = item.id,
                    commitCost = function()
                        return Containers.CommitPlan(cid, plan, { silent = true })
                    end,
                })
                if not healed then return false, result end
                Containers.Publish(cid)
                return true
            end,
        },
    }
    for i = 1, #defaults do
        if not Items.Get(defaults[i].id) then
            Items.Register(defaults[i])
        end
    end
end

return Items
