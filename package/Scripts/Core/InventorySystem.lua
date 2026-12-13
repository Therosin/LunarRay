--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Core/InventorySystem.lua: optional player inventory and character UI.
local Inventory = require("Core.Inventory")
local Stats = require("Core.Stats")
local Hotbar = require("Core.Hotbar")
local HotbarSystem = require("Core.HotbarSystem")
local InventoryUI = require("GUI.Inventory")
local InventorySystem = { Inventory = Inventory, Stats = Stats, UI = InventoryUI, _items = {}, _unsubs = {} }
function InventorySystem.RegisterItem(spec)
    assert(type(spec) == "table" and type(spec.id) == "string" and spec.id ~= "", "Item needs an id")
    InventorySystem._items[spec.id] = spec
    return spec
end
function InventorySystem.GetItem(id) return InventorySystem._items[id] end
local function registerDefaults()
    -- Example equippable gear.
    InventorySystem.RegisterItem({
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
    InventorySystem.RegisterItem({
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

end
local function seed(actor, opts)
    Stats.EnsureDefaults(actor, opts.defaultStats or { hp = 100, max_hp = 100, armor = 0, build_speed = 100 })
    if opts.starterGear == false then return end
    local meta = PlayerData and PlayerData.Get and PlayerData.Get(actor, "build_pack")
    local has = PlayerData and PlayerData.Has
    if (type(meta) == "table" and meta.starterGearGranted) or (has and (PlayerData.Has(actor, "inventory") or PlayerData.Has(actor, "equipment"))) or (InventorySystem._seeded and InventorySystem._seeded[actor]) then return end
    Inventory.Add(actor, "suit_lunar", 1)
    Inventory.Add(actor, "tool_plasma_wrench", 1)
    if PlayerData and PlayerData.Set then PlayerData.Set(actor, "build_pack", { starterGearGranted = true }) else InventorySystem._seeded = InventorySystem._seeded or {}; InventorySystem._seeded[actor] = true end
end
function InventorySystem.Init(opts)
    if InventorySystem._initialized then return InventorySystem end
    opts = opts or {}; InventorySystem._initialized = true
    local actor = opts.actorId or "player:Player01"
    if opts.registerDefaults ~= false then registerDefaults() end
    seed(actor, opts)
    HotbarSystem.Acquire("inventory", actor, InventorySystem.GetItem, opts.showHotbar ~= false)
    if Save and Save.OnWorldLoaded then table.insert(InventorySystem._unsubs, Save.OnWorldLoaded(function()
        seed(actor, opts); HotbarSystem.Refresh(); if InventoryUI.IsOpen() then InventoryUI.Refresh() end
    end)) end
    if Input and Input.RegisterPressAction then
        table.insert(InventorySystem._unsubs, Input.RegisterPressAction("toggle_inventory", function()
            if InventoryUI.IsOpen() then InventoryUI.Close(); return true end
            if Input.Suppress and Input.Suppress.IsActive and Input.Suppress.IsActive() then return false end
            InventoryUI.Open(actor, InventorySystem.GetItem); return true
        end, 50))
        table.insert(InventorySystem._unsubs, Input.RegisterPressAction("build_place", function()
            if HotbarSystem.IsBlocked() then return false end
            if Screen and ((Screen.IsCursorUnlocked and Screen.IsCursorUnlocked()) or (Screen.IsPointerOverUI and Screen.IsPointerOverUI())) then return false end
            local item = InventorySystem.GetItem(Hotbar.GetActiveItemId(actor))
            if not item or not Inventory.Has(actor, item.id, 1) then return false end
            if type(item.onUse) == "function" then return item.onUse(actor, item) == true end
            if item.equipSlot then return Inventory.Equip(actor, item.equipSlot, item.id, Stats, item.stats) == true end
            return false
        end, 10))
    end
    return InventorySystem
end
function InventorySystem.Shutdown()
    if not InventorySystem._initialized then return end
    for _, unsub in ipairs(InventorySystem._unsubs) do if type(unsub) == "function" then pcall(unsub) end end
    InventorySystem._unsubs = {}; InventoryUI.Close(); HotbarSystem.Release("inventory"); InventorySystem._initialized = false
end
return InventorySystem
