--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/Inventory/init.lua
-- Componentized character inventory, equipment, and stats window.
-- Composes GUI.Components.SlotGrid, ActionBar, Tooltip, EquipmentPanel, and StatsPanel.

local UI = require("lib.LunarUI")
local Theme = require("GUI.Components.Theme")
local SlotGrid = require("GUI.Components.SlotGrid")
local ActionBar = require("GUI.Components.ActionBar")
local Tooltip = require("GUI.Components.Tooltip")
local EquipmentPanel = require("GUI.Inventory.components.EquipmentPanel")
local StatsPanel = require("GUI.Inventory.components.StatsPanel")
local Session = require("Core.Session")
local Items = require("Core.Items")
local Inventory = require("Core.Inventory")
local Containers = require("Core.Containers")
local Hotbar = require("Core.Hotbar")
local HotbarShortcuts = require("GUI.Components.HotbarShortcuts")

local GRID_COLS = 9

local InventoryUI = {
    _root = nil,
    _grid = nil,
    _equipPanel = nil,
    _statsPanel = nil,
    _tooltip = nil,
    _selectedIndex = nil,
    _selectedId = nil,
    _actorId = nil,
    _resolver = nil,
    _gate = Theme.CreateModalGate("gui_inventory", "Inventory window"),
    _subs = {},
}

local function resolveItem(id)
    if InventoryUI._resolver then
        local found = InventoryUI._resolver(id)
        if found then return found end
    end
    return Items.Get(id)
end

local function getSelectedSlot()
    if not InventoryUI._actorId or not InventoryUI._selectedIndex then return nil end
    local slots = Inventory.GetSlots(InventoryUI._actorId)
    local slot = slots[InventoryUI._selectedIndex]
    if not slot or not slot.id then return nil end
    -- Selection is by identity, not by position: the stack at this index can
    -- change (server reshuffle, another player, a consumed stack), and acting
    -- on whatever moved in would use a different item than the player picked.
    if InventoryUI._selectedId and slot.id ~= InventoryUI._selectedId then
        InventoryUI._selectedIndex = nil
        InventoryUI._selectedId = nil
        return nil
    end
    return slot
end

-- Capacity is data: a saved container profile can win over the requested size,
-- and a client only learns it from the authoritative snapshot. Never assume 27.
local function gridCapacity()
    local actor = InventoryUI._actorId or Session.GetLocalActorId()
    local cap = Containers.GetCapacity(Inventory.GetContainerId(actor))
    if not cap or cap <= 0 then cap = Inventory.DEFAULT_CAPACITY end
    return cap
end

local function syncGridLayout()
    if not InventoryUI._grid then return end
    local cap = gridCapacity()
    InventoryUI._grid:SetLayout(GRID_COLS, math.max(1, math.ceil(cap / GRID_COLS)), cap)
end

local function releaseHotbarShortcuts()
    if InventoryUI._hotbarShortcuts then InventoryUI._hotbarShortcuts() end
    InventoryUI._hotbarShortcuts = nil
end

local function ensureBuilt()
    if InventoryUI._root and not InventoryUI._root.destroyed then return end

    local win = UI.Window({
        name = "lunar_inventory_window",
        title = "Inventory",
        visible = false,
        resizable = false,
        style = {
            position = "absolute",
            alignX = "center",
            alignY = "center",
            width = 720,
            height = 410,
            background = Theme.Colors.panel,
            borderColor = Theme.Colors.border,
            borderWidth = 1,
            padding = 12,
            gap = 10,
            direction = "column",
        },
        events = {
            Closed = function()
                releaseHotbarShortcuts()
                InventoryUI._gate:Release()
                if InventoryUI._tooltip then InventoryUI._tooltip:Hide() end
            end,
        },
    })

    local body = win:Add(UI.Panel({
        style = { direction = "row", gap = 12, alignItems = "start", flexGrow = 1 },
    }))

    -- Left column: Equipment + Stats
    local leftCol = body:Add(UI.Panel({
        style = { direction = "column", gap = 8 },
    }))

    InventoryUI._equipPanel = EquipmentPanel.Create({
        onUnequip = function(slotKey)
            if InventoryUI._actorId then
                Inventory.Unequip(InventoryUI._actorId, slotKey)
                InventoryUI.Refresh()
            end
        end,
    })
    InventoryUI._statsPanel = StatsPanel.Create()
    leftCol:Add(InventoryUI._equipPanel.root)
    leftCol:Add(InventoryUI._statsPanel.root)

    -- Right column: SlotGrid + ActionBar
    local rightCol = body:Add(UI.Panel({
        style = { direction = "column", gap = 8, flexGrow = 1 },
    }))

    rightCol:Label({
        text = "Backpack",
        style = { fontSize = Theme.FontSize.sm, color = Theme.Colors.text },
    })

    local initialCap = gridCapacity()
    InventoryUI._grid = rightCol:Add(SlotGrid({
        name = "inventory_slot_grid",
        cols = GRID_COLS,
        rows = math.max(1, math.ceil(initialCap / GRID_COLS)),
        count = initialCap,
        slotSize = 50,
        onSlotClick = function(idx, item)
            InventoryUI._selectedIndex = idx
            InventoryUI._selectedId = item and item.id or nil
            InventoryUI.Refresh()
        end,
        onSlotHover = function(_, item, entered, slotSelf, e)
            if not InventoryUI._tooltip then return end
            if entered and item then
                local x, y
                if type(e) == "table" and e.x ~= nil and e.y ~= nil then
                    x, y = e.x, e.y
                else
                    local b = slotSelf and slotSelf.bounds or { x = 0, y = 0 }
                    x, y = b.x, b.y
                end
                InventoryUI._tooltip:Show({
                    title = item.name or item.id,
                    subtitle = item.category,
                    body = item.description,
                }, x, y)
            else
                InventoryUI._tooltip:Hide()
            end
        end,
    }))

    rightCol:Add(ActionBar.Create({
        name = "inventory_actions",
        height = 28,
        items = {
            {
                name = "btn_use_equip",
                text = "Use / Equip",
                tone = "accent",
                onClick = function()
                    local slot = getSelectedSlot()
                    if slot and slot.id and InventoryUI._actorId then
                        Inventory.UseItem(InventoryUI._actorId, slot.id)
                    end
                end,
            },
            {
                name = "btn_assign_hotbar",
                text = "Assign Hotbar",
                onClick = function()
                    local slot = getSelectedSlot()
                    if slot and slot.id and InventoryUI._actorId then
                        InventoryUI.AssignToActiveSlot(InventoryUI._actorId, slot.id)
                    end
                end,
            },
        },
    }))

    InventoryUI._selection = rightCol:Label({
        text = "", style = { fontSize = Theme.FontSize.sm, color = Theme.Colors.muted },
    })
    InventoryUI._tooltip = Tooltip.Attach(Tooltip({ name = "inventory_tooltip" }))
    InventoryUI._root = win

    if Screen and Screen.AddRoot then
        Screen.AddRoot(win)
    end

    if #InventoryUI._subs == 0 then
        InventoryUI._subs[#InventoryUI._subs + 1] = Session.On("game.container.changed", function()
            if InventoryUI.IsOpen() then InventoryUI.Refresh() end
        end, "gui_inventory")
        InventoryUI._subs[#InventoryUI._subs + 1] = Session.On("game.inventory.equipment_changed", function()
            if InventoryUI.IsOpen() then InventoryUI.Refresh() end
        end, "gui_inventory")
        InventoryUI._subs[#InventoryUI._subs + 1] = Session.On("game.stats.changed", function()
            if InventoryUI.IsOpen() then InventoryUI.Refresh() end
        end, "gui_inventory")
    end
end

function InventoryUI.EquipItem(actorId, itemId)
    local item = resolveItem(itemId)
    if not item or not item.equipSlot then return false end
    local ok = Inventory.Equip(actorId, item.equipSlot, itemId)
    if ok then InventoryUI.Refresh() end
    return ok == true
end

function InventoryUI.AssignToActiveSlot(actorId, itemId)
    if type(itemId) ~= "string" or itemId == "" then return false end
    local active = Hotbar.GetActiveIndex(actorId)
    Hotbar.SetSlot(actorId, active, itemId)
    return true
end

function InventoryUI.Open(actorId, resolver)
    ensureBuilt()
    InventoryUI._actorId = actorId or Session.GetLocalActorId()
    InventoryUI._resolver = resolver
    InventoryUI.Refresh()
    InventoryUI._root:SetVisible(true)
    InventoryUI._gate:Acquire()
    if not InventoryUI._hotbarShortcuts then
        InventoryUI._hotbarShortcuts = HotbarShortcuts.Open("gui_inventory", function() return InventoryUI._actorId end, InventoryUI.IsOpen)
    end
    return InventoryUI
end

function InventoryUI.Refresh()
    if not InventoryUI._root or InventoryUI._root.destroyed or not InventoryUI._actorId then return end
    syncGridLayout()
    local slots = Inventory.GetSlots(InventoryUI._actorId)
    local entries = {}
    for i = 1, InventoryUI._grid:GetSlotCount() do
        local s = slots[i]
        if s and s.id and (s.count or 0) > 0 then
            local def = resolveItem(s.id)
            entries[i] = {
                id = s.id,
                item = def,
                count = s.count,
                durability = s.durability,
                maxDurability = def and def.maxDurability or nil,
            }
        end
    end
    local selected = InventoryUI._selectedIndex and entries[InventoryUI._selectedIndex]
    if selected and InventoryUI._selectedId and selected.id ~= InventoryUI._selectedId then
        selected = nil
        InventoryUI._selectedIndex = nil
        InventoryUI._selectedId = nil
    end
    local label = "Select an item to use it or assign it to the hotbar."
    if selected then
        label = selected.item and selected.item.name or selected.id
        if selected.durability then
            local maxDurability = selected.maxDurability or selected.durability
            label = ExpandString("$label   /   Durability $current of $max", {
                label = label,
                current = math.floor(selected.durability),
                max = math.floor(maxDurability),
            })
        end
    end
    InventoryUI._selection:SetText(label)
    InventoryUI._grid:SetSlots(entries)
    InventoryUI._grid:SetSelected(InventoryUI._selectedIndex)
    InventoryUI._equipPanel:Refresh(InventoryUI._actorId, resolveItem)
    InventoryUI._statsPanel:Refresh(InventoryUI._actorId)
end

function InventoryUI.Close()
    releaseHotbarShortcuts()
    if InventoryUI._root and not InventoryUI._root.destroyed then
        InventoryUI._root:SetVisible(false)
    end
    if InventoryUI._tooltip then InventoryUI._tooltip:Hide() end
    InventoryUI._gate:Release()
end

function InventoryUI.IsOpen()
    return InventoryUI._root ~= nil and not InventoryUI._root.destroyed and InventoryUI._root.visible == true
end

function InventoryUI.GetRoot()
    return InventoryUI._root
end

function InventoryUI.Destroy()
    InventoryUI.Close()
    for i = 1, #InventoryUI._subs do
        Session.Off(InventoryUI._subs[i])
    end
    InventoryUI._subs = {}
    if InventoryUI._tooltip and not InventoryUI._tooltip.destroyed then
        Tooltip.Detach(InventoryUI._tooltip)
        InventoryUI._tooltip:Destroy()
    end
    if InventoryUI._root and not InventoryUI._root.destroyed then
        if Screen and Screen.RemoveRoot then Screen.RemoveRoot(InventoryUI._root) end
        InventoryUI._root:Destroy()
    end
    InventoryUI._root = nil
    InventoryUI._grid = nil
    InventoryUI._equipPanel = nil
    InventoryUI._statsPanel = nil
    InventoryUI._tooltip = nil
    InventoryUI._selection = nil
    InventoryUI._selectedIndex = nil
    InventoryUI._selectedId = nil
    InventoryUI._resolver = nil
end

return InventoryUI
