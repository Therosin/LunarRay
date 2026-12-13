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
local InventorySystem = { Inventory = Inventory, Stats = Stats, UI = InventoryUI, _items = {}, _catalogItems = {}, _unsubs = {} }
-- Item definitions come from two paths: a game registering directly, and the legacy catalog
-- bridge, which forwards (or adopts, after this module loads) the catalog entry.
local function trimId(id)
    return type(id) == "string" and id:match("^%s*(.-)%s*$") or nil
end
function InventorySystem.RegisterItem(spec)
    local raw = type(spec) == "table" and trimId(spec.id)
    assert(raw and raw ~= "", "Item needs an id")
    local canonical = raw:lower()
    if InventorySystem._catalogItems[canonical] then
        InventorySystem._items[canonical] = nil
        InventorySystem._catalogItems[canonical] = nil
    end
    -- Keep exact legacy lookups without changing the spec or owned stack keys.
    InventorySystem._items[raw] = spec
    return spec
end
-- Track the catalog entry, not just the spec: an independent re-registration can
-- intentionally reuse the same table and must still take ownership.
function InventorySystem.RegisterCatalogItem(spec, entry)
    local id = entry.id
    if InventorySystem.GetItem(id) or InventorySystem.GetItem(spec.id) then return end
    InventorySystem._items[id] = spec
    InventorySystem._catalogItems[id] = entry
end
function InventorySystem.UnregisterCatalogItem(entry)
    for key, owner in pairs(InventorySystem._catalogItems) do
        if owner == entry then
            InventorySystem._items[key] = nil
            InventorySystem._catalogItems[key] = nil
        end
    end
end
function InventorySystem.GetItem(id)
    local raw = trimId(id)
    if not raw or raw == "" then return nil end
    local canonical = raw:lower()
    local item = InventorySystem._items[raw] or InventorySystem._items[canonical]
    if item then return item end
    for key, spec in pairs(InventorySystem._items) do
        if key:lower() == canonical then return spec end
    end
    return nil
end

-- Adopts gear that legacy packs registered through Core.Build.Catalog before this module loaded.
local function adoptCatalogItems()
    local catalog = package.loaded["Core.Build.Catalog"]
    if not (catalog and catalog._entries) then return end
    for id, entry in pairs(catalog._entries) do
        if type(entry) == "table" and entry.kind == "item" and type(id) == "string"
            and not InventorySystem.GetItem(id) then
            local spec = catalog._itemSpecs and catalog._itemSpecs[entry] or entry
            InventorySystem.RegisterCatalogItem(spec, entry)
        end
    end
end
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
    opts = opts or {}
    local actor = opts.actorId or "player:Player01"
    -- Validate before mutating shared state, so a corrected retry still initializes.
    HotbarSystem.ValidateActor(actor)
    InventorySystem._initialized = true
    if opts.registerDefaults ~= false then registerDefaults() end
    adoptCatalogItems()
    seed(actor, opts)
    HotbarSystem.Acquire("inventory", actor, InventorySystem.GetItem, opts.showHotbar ~= false)
    if Save and Save.OnWorldLoaded then table.insert(InventorySystem._unsubs, Save.OnWorldLoaded(function()
        seed(actor, opts); HotbarSystem.Refresh(); if InventoryUI.IsOpen() then InventoryUI.Refresh() end
    end)) end
    if Input and Input.RegisterPressAction then
        table.insert(InventorySystem._unsubs, Input.RegisterPressAction("toggle_inventory", function()
            if InventoryUI.IsOpen() then
                -- This window is still open; a focused text field means another control owns the
                -- keystroke, so don't close underneath it.
                if Screen and Screen.IsTextInputActive and Screen.IsTextInputActive() then return false end
                InventoryUI.Close(); return true
            end
            if Input.Suppress and Input.Suppress.IsActive and Input.Suppress.IsActive() then return false end
            InventoryUI.Open(actor, InventorySystem.GetItem); return true
        end, 50, { suppressible = false }))
        table.insert(InventorySystem._unsubs, Input.RegisterPressAction("build_place", function()
            if HotbarSystem.IsBlocked() then return false end
            if Screen and ((Screen.IsCursorUnlocked and Screen.IsCursorUnlocked()) or (Screen.IsPointerOverUI and Screen.IsPointerOverUI())) then return false end
            -- Resolve and consume by the owned stack id. Catalog ids are lowercase while a
            -- legacy spec may keep its original case, and the inventory keys stacks by the
            -- stored id.
            local slotId = Hotbar.GetActiveItemId(actor)
            local stackId = type(slotId) == "string" and Inventory.ResolveId(actor, slotId) or nil
            local item = type(stackId) == "string" and InventorySystem.GetItem(stackId) or nil
            if not item or not Inventory.Has(actor, stackId, 1) then return false end
            if type(item.onUse) == "function" then
                -- Only an explicit `false` declines the press; the common Lua callback that
                -- returns nothing still counts as handled instead of falling through. The third
                -- argument is the owned stack id, so mixed-case legacy ids stay consumable.
                return item.onUse(actor, item, stackId) ~= false
            end
            if item.equipSlot then return Inventory.Equip(actor, item.equipSlot, stackId, Stats, item.stats) == true end
            return false
        end, 10))
    end
    return InventorySystem
end
function InventorySystem.Shutdown()
    if not InventorySystem._initialized then return end
    for _, unsub in ipairs(InventorySystem._unsubs) do if type(unsub) == "function" then pcall(unsub) end end
    InventorySystem._unsubs = {}
    InventoryUI.Close()
    if InventoryUI and InventoryUI.Destroy then InventoryUI.Destroy() end
    InventorySystem._initialized = false
    HotbarSystem.Release("inventory")
end
return InventorySystem
