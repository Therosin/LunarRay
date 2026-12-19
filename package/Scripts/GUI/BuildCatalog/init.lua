--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/BuildCatalog/init.lua
-- Componentized build library window composed from TabBar, SearchList, SelectableCard, and Theme.CreateModalGate.

local UI = require("lib.LunarUI")
local Theme = require("GUI.Components.Theme")
local TabBar = require("GUI.Components.TabBar")
local SearchList = require("GUI.Components.SearchList")
local SelectableCard = require("GUI.Components.SelectableCard")
local Catalog = require("Core.Build.Catalog")
local Hotbar = require("Core.Hotbar")
local HotbarShortcuts = require("GUI.Components.HotbarShortcuts")
local Session = require("Core.Session")

local BuildCatalog = {
    _window = nil,
    _tabs = nil,
    _contentRow = nil,
    _subTabs = nil,
    _list = nil,
    _statusLabel = nil,
    _gate = Theme.CreateModalGate("gui_build_catalog", "Build Catalog window"),
    _actorId = "player:Player01",
    _activeCategory = "All",
    _activeSubCategory = "All",
}

local function releaseHotbarShortcuts()
    if BuildCatalog._hotbarShortcuts then BuildCatalog._hotbarShortcuts() end
    BuildCatalog._hotbarShortcuts = nil
end

local function ensureBuilt()
    if BuildCatalog._window and not BuildCatalog._window.destroyed then return end

    local win = UI.Window({
        name = "lunar_build_catalog",
        title = "Build Catalog",
        visible = false,
        resizable = false,
        style = {
            position = "absolute",
            alignX = "center",
            alignY = "center",
            width = 620,
            height = 440,
            background = Theme.Colors.panel,
            borderColor = Theme.Colors.border,
            borderWidth = 1,
            padding = 12,
            gap = 8,
            direction = "column",
        },
        events = {
            Closed = function()
                releaseHotbarShortcuts()
                BuildCatalog._gate:Release()
                if Screen and Screen.ClearFocus then Screen.ClearFocus() end
            end,
        },
    })

    BuildCatalog._tabs = win:Add(TabBar({
        name = "catalog_category_tabs",
        height = 26,
        onSelect = function(cat)
            BuildCatalog._activeCategory = cat
            BuildCatalog._activeSubCategory = "All"
            BuildCatalog.Refresh()
        end,
    }))

    -- Content row: side-tabbed for Structures, flat list otherwise.
    BuildCatalog._contentRow = win:Add(UI.Panel({
        name = "catalog_content_row",
        style = {
            direction = "row",
            gap = 8,
            flexGrow = 1,
            minHeight = 0,
            alignItems = "stretch",
        },
    }))

    -- Vertical subcategory sidebar (only meaningful for Structures).
    BuildCatalog._subTabs = BuildCatalog._contentRow:Add(TabBar({
        name = "catalog_structure_sub_tabs",
        direction = "column",
        width = 130,
        gap = 3,
        onSelect = function(sub)
            BuildCatalog._activeSubCategory = sub
            BuildCatalog.Refresh()
        end,
    }))
    BuildCatalog._subTabs:SetVisible(false)

    BuildCatalog._list = BuildCatalog._contentRow:Add(SearchList({
        name = "catalog_items_list",
        placeholder = "Filter buildables...",
        emptyText = "No buildable items in this category.",
        renderItem = function(entry)
            return SelectableCard({
                name = "catalog_card_" .. tostring(entry.id),
                title = entry.name or entry.id,
                subtitle = entry.subcategory or entry.category or "General",
                icon = entry.icon,
                iconOverlays = entry.iconOverlays,
                swatchColor = entry.color or Theme.Colors.accent,
                badgeText = entry.shortLabel or "ADD",
                badgeTone = "neutral",
                height = 46,
                onClick = function()
                    local activeSlot = Hotbar.GetActiveIndex(BuildCatalog._actorId)
                    Hotbar.SetSlot(BuildCatalog._actorId, activeSlot, entry.id)
                    if BuildCatalog._statusLabel then
                        BuildCatalog._statusLabel:SetText(ExpandString("Assigned $name to slot $slot", {
                            name = entry.name or entry.id,
                            slot = activeSlot,
                        }))
                    end
                end,
            })
        end,
    }))

    BuildCatalog._statusLabel = win:Label({
        name = "catalog_status",
        text = "Click an item to assign it to the active hotbar slot.",
        style = { fontSize = Theme.FontSize.xs, color = Theme.Colors.muted },
    })

    BuildCatalog._window = win
    if Screen and Screen.AddRoot then
        Screen.AddRoot(win)
    end
end

function BuildCatalog.IsOpen()
    return BuildCatalog._window ~= nil and BuildCatalog._window.visible == true and not BuildCatalog._window.destroyed
end

function BuildCatalog.Open(actorId)
    ensureBuilt()
    BuildCatalog._actorId = actorId or Session.GetLocalActorId()
    BuildCatalog._activeSubCategory = BuildCatalog._activeSubCategory or "All"
    BuildCatalog.Refresh()
    BuildCatalog._window:SetVisible(true)
    BuildCatalog._gate:Acquire()
    if not BuildCatalog._hotbarShortcuts then
        BuildCatalog._hotbarShortcuts = HotbarShortcuts.Open("gui_build_catalog", function() return BuildCatalog._actorId end, BuildCatalog.IsOpen)
    end
    return BuildCatalog
end

function BuildCatalog.Refresh()
    if not BuildCatalog._window or BuildCatalog._window.destroyed then return end
    local cats = { { id = "All", label = "All" } }
    if Catalog.Categories then
        for _, c in ipairs(Catalog.Categories()) do
            cats[#cats + 1] = { id = c, label = c }
        end
    end
    BuildCatalog._tabs:SetTabs(cats, BuildCatalog._activeCategory)

    local isStructures = (BuildCatalog._activeCategory == "Structures")

    -- Toggle sidebar visibility and adjust window width.
    if BuildCatalog._subTabs then
        BuildCatalog._subTabs:SetVisible(isStructures)
    end
    if BuildCatalog._window and BuildCatalog._window.SetStyle then
        BuildCatalog._window:SetStyle({ width = isStructures and 760 or 620 })
    end

    if isStructures then
        -- Populate vertical subcategory tabs.
        local subs = { { id = "All", label = "All" } }
        if Catalog.Subcategories then
            for _, s in ipairs(Catalog.Subcategories("Structures")) do
                subs[#subs + 1] = { id = s, label = s }
            end
        end
        if #subs == 1 then
            -- No subcategories yet; hide sidebar.
            if BuildCatalog._subTabs then BuildCatalog._subTabs:SetVisible(false) end
            BuildCatalog._window:SetStyle({ width = 620 })
        end
        if BuildCatalog._subTabs then
            BuildCatalog._subTabs:SetTabs(subs, BuildCatalog._activeSubCategory)
        end
        local entries = Catalog.List("Structures", BuildCatalog._activeSubCategory)
        BuildCatalog._list:SetItems(entries)
    else
        local entries = Catalog.List(BuildCatalog._activeCategory)
        BuildCatalog._list:SetItems(entries)
    end
end

function BuildCatalog.Close()
    releaseHotbarShortcuts()
    if BuildCatalog._window and not BuildCatalog._window.destroyed then
        BuildCatalog._window:SetVisible(false)
    end
    BuildCatalog._gate:Release()
    if Screen and Screen.ClearFocus then
        Screen.ClearFocus()
    end
end

function BuildCatalog.Destroy()
    BuildCatalog.Close()
    if BuildCatalog._window and not BuildCatalog._window.destroyed then
        if Screen and Screen.RemoveRoot then Screen.RemoveRoot(BuildCatalog._window) end
        BuildCatalog._window:Destroy()
    end
    BuildCatalog._window = nil
    BuildCatalog._tabs = nil
    BuildCatalog._contentRow = nil
    BuildCatalog._subTabs = nil
    BuildCatalog._list = nil
    BuildCatalog._statusLabel = nil
end

return BuildCatalog
