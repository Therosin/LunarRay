--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/Inventory.lua: character inventory, equipment and stats.
local UI = require("lib.LunarUI")
local Hotbar = require("Core.Hotbar")
local Inventory = require("Core.Inventory")
local Stats = require("Core.Stats")
local InventoryUI = { _actorId = "player:Player01", _resolve = function() return nil end }

--- Equips a stack's item definition, when it declares an `equipSlot`.
function InventoryUI.EquipItem(actor, id)
    local entry = InventoryUI._resolve and InventoryUI._resolve(id)
    if not (entry and entry.equipSlot) then return false end
    -- Equip the stack id, not the resolved spec id: legacy packs may register mixed-case ids.
    return Inventory.Equip(actor, entry.equipSlot, id, Stats, entry.stats) == true
end

--- Puts a stack on the active hotbar slot so `build_place` can use/equip it.
function InventoryUI.AssignToActiveSlot(actor, id)
    if type(id) ~= "string" or id == "" then return false end
    return Hotbar.SetSlot(actor, Hotbar.GetActiveIndex(actor), id)
end

local function buildInventory(body, actor)
    local cols = body:Row({ style = { width = "100%", flexGrow = 1, minHeight = 160, gap = 10 } })

    -- Left column: Stats & Equipment
    local left = cols:ScrollView({
        style = { width = "46%", height = "100%", gap = 6, padding = 8, background = UI.Theme.surface },
    })
    left:Label({ text = "Actor Stats (" .. actor .. ")", style = { fontSize = 13, color = UI.Theme.accent } })

    local allStats = Stats.GetAll(actor)
    local statKeys = {}
    for k in pairs(allStats) do table.insert(statKeys, k) end
    table.sort(statKeys)
    if #statKeys == 0 then
        left:Label({ text = "No stats set yet.", style = { fontSize = 12, color = UI.Theme.muted } })
    else
        for _, k in ipairs(statKeys) do
            left:Label({
                text = string.format("  %s: %s", k, tostring(allStats[k])),
                style = { fontSize = 12, color = UI.Theme.text },
            })
        end
    end

    left:Label({ text = "Equipped Gear", style = { fontSize = 13, color = UI.Theme.accent } })
    local equip = Inventory.GetEquipment(actor)
    local eqSlots = {}
    for slot in pairs(equip) do table.insert(eqSlots, slot) end
    table.sort(eqSlots)
    if #eqSlots == 0 then
        left:Label({ text = "Nothing equipped.", style = { fontSize = 12, color = UI.Theme.muted } })
    else
        for _, slot in ipairs(eqSlots) do
            local itemId = equip[slot]
            local entry = InventoryUI._resolve(itemId)
            local btn = left:Button({
                text = string.format("%s: %s [Unequip]", slot, entry and entry.name or itemId),
                style = { width = "100%", height = 26, fontSize = 12 },
            })
            btn:On("Click", function()
                Inventory.Unequip(actor, slot, Stats)
                InventoryUI.Refresh()
            end)
        end
    end

    -- Right column: Persisted Inventory Stacks
    local right = cols:ScrollView({
        style = { width = "52%", height = "100%", gap = 4, padding = 8, background = UI.Theme.surface },
    })
    right:Label({ text = "Inventory", style = { fontSize = 13, color = UI.Theme.accent } })

    local inv = Inventory.GetAll(actor)
    local itemIds = {}
    for id in pairs(inv) do table.insert(itemIds, id) end
    table.sort(itemIds)
    if #itemIds == 0 then
        right:Label({ text = "Your inventory is empty.", style = { fontSize = 12, color = UI.Theme.muted } })
    else
        local activeSlot = Hotbar.GetActiveIndex(actor)
        for _, id in ipairs(itemIds) do
            local qty = inv[id]
            local entry = InventoryUI._resolve(id)
            local row = right:Row({ style = { width = "100%", height = 26, gap = 4, alignItems = "center" } })
            row:Label({
                text = string.format("%s  x%d", entry and entry.name or id, qty),
                style = { flexGrow = 1, height = 24, fontSize = 12, color = UI.Theme.text },
            })
            -- Gear keeps both entry points: equip it, or put it on the hotbar so build_place can
            -- use its onUse. Equip alone made gear unreachable from the quickbar.
            if entry and entry.equipSlot then
                local equipBtn = row:Button({ text = "Equip", style = { width = 60, height = 24, fontSize = 12 } })
                equipBtn:On("Click", function()
                    InventoryUI.EquipItem(actor, id)
                    InventoryUI.Refresh()
                end)
            end
            local assignBtn = row:Button({ text = "-> Slot " .. activeSlot, style = { width = 86, height = 24, fontSize = 12 } })
            assignBtn:On("Click", function()
                InventoryUI.AssignToActiveSlot(actor, id)
                InventoryUI.Refresh()
            end)
        end
    end
end


local function releaseLease()
    if InventoryUI._release then local release = InventoryUI._release; InventoryUI._release = nil; release() end
end
function InventoryUI.IsOpen()
    return InventoryUI._window ~= nil and InventoryUI._window.visible == true and not InventoryUI._window.destroyed
end
function InventoryUI.Close()
    if InventoryUI._window then InventoryUI._window:SetVisible(false) end
    releaseLease()
    if Screen and Screen.ClearFocus then Screen.ClearFocus() end
end
function InventoryUI.Refresh()
    if not InventoryUI._body then return end
    InventoryUI._body:Clear(true)
    buildInventory(InventoryUI._body, InventoryUI._actorId)
end
function InventoryUI.Open(actorId, resolve)
    InventoryUI._actorId = actorId or InventoryUI._actorId or "player:Player01"
    InventoryUI._resolve = resolve or InventoryUI._resolve or function() return nil end
    if not InventoryUI._token and Tokens and Tokens.Create then
        InventoryUI._token = Tokens.Create("inventory", { description = "Inventory window" })
        if Screen and Screen.Cursor and Screen.Cursor.BindToken then Screen.Cursor.BindToken(InventoryUI._token) end
        if Input and Input.Suppress and Input.Suppress.BindToken then Input.Suppress.BindToken(InventoryUI._token) end
    end
    if not InventoryUI._window or InventoryUI._window.destroyed then
        local win = UI.Window({ name = "lunar_inventory", title = "Inventory", draggable = true, resizable = true, closeable = true,
            style = { position = "absolute", alignX = "center", alignY = "center", width = 680, height = 470,
                minWidth = 520, minHeight = 380, direction = "column", gap = 6, padding = 8, zIndex = 90,
                background = UI.Color(18, 22, 30, 238), borderColor = UI.Theme.border, borderWidth = 1 } })
        win:On("ViewportResize", function(_, evt)
            if win.style.left ~= nil or win.style.top ~= nil then
                local width = win.bounds and win.bounds.width or 680
                local height = win.bounds and win.bounds.height or 470
                win:SetPosition(
                    math.max(0, math.min(win.style.left or 0, math.max(0, (evt.width or 1280) - math.min(width, 120)))),
                    math.max(0, math.min(win.style.top or 0, math.max(0, (evt.height or 720) - math.min(height, 80))))
                )
            end
        end)
        win:On("Closed", function() releaseLease(); if Screen and Screen.ClearFocus then Screen.ClearFocus() end end)
        InventoryUI._body = win:Column({ name = "inventory_body", style = { width = "100%", flexGrow = 1, minHeight = 180, gap = 6 } })
        InventoryUI._window = win
        if Screen and Screen.AddRoot then Screen.AddRoot(win) end
    end
    InventoryUI.Refresh()
    InventoryUI._window:SetVisible(true)
    if InventoryUI._token and not InventoryUI._release then
        InventoryUI._release = InventoryUI._token:Acquire({ owner = "Inventory", reason = "open" })
    end
end
function InventoryUI.Destroy()
    releaseLease()
    if Screen and Screen.ClearFocus then Screen.ClearFocus() end
    if InventoryUI._window then
        if Screen and Screen.RemoveRoot then Screen.RemoveRoot(InventoryUI._window) end
        InventoryUI._window:Destroy()
        InventoryUI._window = nil
    end
    InventoryUI._body = nil
    InventoryUI._release = nil
    InventoryUI._actorId = nil
    InventoryUI._resolve = nil
end
return InventoryUI
