--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/BuildCatalog.lua
-- LunarUI build library for assigning placeables to the shared hotbar.
-- Acquires a dedicated Tokens lease bound to Screen.Cursor and Input.Suppress.

local UI = require("lib.LunarUI")
local ActionBar = require("GUI.Components.ActionBar")
local Catalog = require("Core.Build.Catalog")
local Hotbar = require("Core.Hotbar")

local BuildCatalog = {
    _window = nil,
    _body = nil,
    _statusLabel = nil,
    _token = nil,
    _release = nil,
    _actorId = "player:Player01",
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
        BuildCatalog._token = Tokens.Create("build_catalog", { description = "Build Library window" })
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

function BuildCatalog.Refresh()
    if not BuildCatalog._body then return end
    BuildCatalog._body:Clear(true)

    buildLibraryTab(BuildCatalog._body, BuildCatalog._actorId)
end

function BuildCatalog.Open(actorId)
    if type(actorId) == "string" and actorId ~= "" then
        BuildCatalog._actorId = actorId
    end
    ensureToken()

    if not BuildCatalog._window or BuildCatalog._window.destroyed then
        local w, h = 680, 470

        local win = UI.Window({
            name = "lunar_build_catalog",
            title = "Build Library",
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
                background = UI.Color(18, 22, 30, 238),
                borderColor = UI.Theme.border, borderWidth = 1,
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
