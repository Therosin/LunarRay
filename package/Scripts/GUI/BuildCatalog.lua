--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/BuildCatalog.lua
-- Tabbed LunarUI Build Library + Inventory/Equipment/Stats window backed by Catalog & persisted PlayerData.
-- Acquires a dedicated Tokens lease bound to Screen.Cursor and Input.Suppress.

local UI = require("lib.LunarUI")
local ActionBar = require("GUI.Components.ActionBar")
local Catalog = require("Core.Build.Catalog")
local Hotbar = require("Core.Hotbar")
local Inventory = require("Core.Inventory")
local Stats = require("Core.Stats")

local BuildCatalog = {
    _window = nil,
    _body = nil,
    _statusLabel = nil,
    _token = nil,
    _release = nil,
    _actorId = "player:Player01",
    _activeTab = "library",   -- "library" | "character"
    _activeCategory = "All",
}

local function releaseLease()
    if BuildCatalog._release then
        local rel = BuildCatalog._release
        BuildCatalog._release = nil
        rel()
    end
end

local function ensureToken()
    if not BuildCatalog._token and Tokens and Tokens.Create then
        BuildCatalog._token = Tokens.Create("build_catalog", { description = "Build Library & Inventory window" })
        if Screen and Screen.Cursor and Screen.Cursor.BindToken then
            Screen.Cursor.BindToken(BuildCatalog._token)
        end
        if Input and Input.Suppress and Input.Suppress.BindToken then
            Input.Suppress.BindToken(BuildCatalog._token)
        end
    end
end

function BuildCatalog.IsOpen()
    return BuildCatalog._window ~= nil and BuildCatalog._window.visible == true and not BuildCatalog._window.destroyed
end

function BuildCatalog.Close()
    if BuildCatalog._window then
        BuildCatalog._window:SetVisible(false)
    end
    releaseLease()
    if Screen and Screen.ClearFocus then
        Screen.ClearFocus()
    end
end

local function buildLibraryTab(body, actor)
    -- Category filter row
    local cats = { "All" }
    for _, c in ipairs(Catalog.Categories()) do
        table.insert(cats, c)
    end
    local catItems = {}
    for _, cat in ipairs(cats) do
        local isSel = BuildCatalog._activeCategory == cat
        table.insert(catItems, {
            text = isSel and ("[" .. cat .. "]") or cat,
            onClick = function()
                BuildCatalog._activeCategory = cat
                BuildCatalog.Refresh()
            end,
        })
    end
    body:Add(ActionBar.Create({ name = "catalog_categories", items = catItems, height = 24 }))

    local entries = Catalog.List(BuildCatalog._activeCategory)
    local activeSlot = Hotbar.GetActiveIndex(actor)

    local grid = body:ScrollView({
        name = "catalog_items_scroll",
        style = { width = "100%", flexGrow = 1, minHeight = 140, gap = 6, padding = 6, background = UI.Theme.surface },
    })

    local perRow = 3
    local rowPanel = nil
    for i, entry in ipairs(entries) do
        if ((i - 1) % perRow) == 0 then
            rowPanel = grid:Row({ style = { width = "100%", height = 42, gap = 6 } })
        end
        local card = rowPanel:Row({
            pointerEvents = true,
            style = {
                flexGrow = 1,
                height = 40,
                padding = 4,
                gap = 8,
                alignItems = "center",
                background = UI.Theme.control,
                borderColor = UI.Theme.border,
                borderWidth = 1,
            },
        })
        if type(entry.icon) == "string" and entry.icon ~= "" then
            card:Image({
                texture = entry.icon,
                pointerEvents = false,
                style = { width = 30, height = 30 },
            })
        else
            local c = entry.color or { r = 110, g = 125, b = 150, a = 255 }
            card:Label({
                text = entry.shortLabel or "?",
                align = "center",
                pointerEvents = false,
                style = {
                    width = 30,
                    height = 30,
                    fontSize = 10,
                    background = UI.Color(math.floor(c.r * 0.45), math.floor(c.g * 0.45), math.floor(c.b * 0.45), 255),
                    color = UI.Theme.text,
                },
            })
        end
        card:Label({
            text = entry.name,
            pointerEvents = false,
            style = { flexGrow = 1, height = 28, fontSize = 12, color = UI.Theme.text },
        })
        card:On("PointerEnter", function()
            card:SetStyle({ background = UI.Theme.hover, borderColor = UI.Theme.accent })
        end)
        card:On("PointerLeave", function()
            card:SetStyle({ background = UI.Theme.control, borderColor = UI.Theme.border })
        end)
        card:On("Click", function()
            Hotbar.SetSlot(actor, activeSlot, entry.id)
            if BuildCatalog._statusLabel then
                BuildCatalog._statusLabel:SetText(string.format("Assigned '%s' to Hotbar slot %d.", entry.name, activeSlot))
            end
        end)
    end
end

local function buildCharacterTab(body, actor)
    local cols = body:Row({ style = { width = "100%", flexGrow = 1, minHeight = 160, gap = 10 } })

    -- Left column: Stats & Equipment
    local left = cols:Column({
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
            local entry = Catalog.Get(itemId)
            local btn = left:Button({
                text = string.format("%s: %s [Unequip]", slot, entry and entry.name or itemId),
                style = { width = "100%", height = 26, fontSize = 12 },
            })
            btn:On("Click", function()
                Inventory.Unequip(actor, slot, Stats)
                BuildCatalog.Refresh()
            end)
        end
    end

    -- Right column: Persisted Inventory Stacks
    local right = cols:Column({
        style = { width = "52%", height = "100%", gap = 4, padding = 8, background = UI.Theme.surface },
    })
    right:Label({ text = "Inventory (Persisted PlayerData)", style = { fontSize = 13, color = UI.Theme.accent } })

    local inv = Inventory.GetAll(actor)
    local itemIds = {}
    for id in pairs(inv) do table.insert(itemIds, id) end
    table.sort(itemIds)
    if #itemIds == 0 then
        right:Label({ text = "Inventory empty. Use 'give <itemId> [qty]' or assign from Build Library.", style = { fontSize = 12, color = UI.Theme.muted } })
    else
        local activeSlot = Hotbar.GetActiveIndex(actor)
        for _, id in ipairs(itemIds) do
            local qty = inv[id]
            local entry = Catalog.Get(id)
            local label = string.format("%s  x%d", entry and entry.name or id, qty)
            local actionText = (entry and entry.equipSlot) and (label .. " [Equip]") or (label .. " [-> Slot " .. activeSlot .. "]")
            local btn = right:Button({
                text = actionText,
                style = { width = "100%", height = 26, fontSize = 12 },
            })
            btn:On("Click", function()
                if entry and entry.equipSlot then
                    Inventory.Equip(actor, entry.equipSlot, entry.id, Stats, entry.stats)
                else
                    Hotbar.SetSlot(actor, activeSlot, id)
                end
                BuildCatalog.Refresh()
            end)
        end
    end
end

function BuildCatalog.Refresh()
    if not BuildCatalog._body then return end
    BuildCatalog._body:Clear(true)

    local actor = BuildCatalog._actorId
    if BuildCatalog._activeTab == "character" then
        buildCharacterTab(BuildCatalog._body, actor)
    else
        buildLibraryTab(BuildCatalog._body, actor)
    end
end

function BuildCatalog.Open(actorId)
    if type(actorId) == "string" and actorId ~= "" then
        BuildCatalog._actorId = actorId
    end
    ensureToken()

    if not BuildCatalog._window then
        local w, h = 680, 470

        local win = UI.Window({
            name = "lunar_build_catalog",
            title = "Build Library & Character  [I to toggle | Esc to close]",
            draggable = true,
            resizable = true,
            closeable = true,
            style = {
                position = "absolute",
                alignX = "center",
                alignY = "center",
                width = w,
                height = h,
                minWidth = 520,
                minHeight = 380,
                direction = "column",
                gap = 6,
                padding = 8,
                zIndex = 90,
            },
        })
        win:On("ViewportResize", function(_, evt)
            if win.style.left ~= nil or win.style.top ~= nil then
                local curW = win.bounds and win.bounds.width or w
                local curH = win.bounds and win.bounds.height or h
                local maxX = math.max(0, (evt.width or 1280) - math.min(curW, 120))
                local maxY = math.max(0, (evt.height or 720) - math.min(curH, 80))
                win:SetPosition(
                    math.max(0, math.min(win.style.left or 0, maxX)),
                    math.max(0, math.min(win.style.top or 0, maxY))
                )
            end
        end)
        win:On("Closed", function()
            releaseLease()
            if Screen and Screen.ClearFocus then
                Screen.ClearFocus()
            end
        end)

        win:Add(ActionBar.Create({
            name = "catalog_tabs",
            items = {
                {
                    text = "Build Library",
                    onClick = function()
                        BuildCatalog._activeTab = "library"
                        BuildCatalog.Refresh()
                    end,
                },
                {
                    text = "Character & Inventory",
                    onClick = function()
                        BuildCatalog._activeTab = "character"
                        BuildCatalog.Refresh()
                    end,
                },
                {
                    text = "Close",
                    onClick = function()
                        BuildCatalog.Close()
                    end,
                },
            },
        }))

        BuildCatalog._body = win:Column({
            name = "catalog_body",
            style = { width = "100%", flexGrow = 1, minHeight = 180, gap = 6 },
        })

        BuildCatalog._statusLabel = win:Label({
            text = "Click any buildable to assign it to the active hotbar slot.",
            style = { fontSize = 12, color = UI.Theme.muted },
        })

        BuildCatalog._window = win
        if Screen and Screen.AddRoot then
            Screen.AddRoot(win)
        end
    end

    BuildCatalog.Refresh()
    BuildCatalog._window:SetVisible(true)
    if BuildCatalog._token and not BuildCatalog._release then
        BuildCatalog._release = BuildCatalog._token:Acquire({ owner = "BuildCatalog", reason = "open" })
    end
end

function BuildCatalog.Toggle(actorId)
    if BuildCatalog.IsOpen() then
        BuildCatalog.Close()
    else
        BuildCatalog.Open(actorId)
    end
end

return BuildCatalog
