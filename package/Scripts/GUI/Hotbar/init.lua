--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/Hotbar/init.lua
-- Retained 9-slot HUD built directly on GUI.Components.SlotGrid (1x9 strip).

local UI = require("lib.LunarUI")
local Theme = require("GUI.Components.Theme")
local SlotGrid = require("GUI.Components.SlotGrid")
local HotbarData = require("Core.Hotbar")
local Containers = require("Core.Containers")
local Items = require("Core.Items")
local Session = require("Core.Session")

local HotbarUI = {
    _root = nil,
    _titleLabel = nil,
    _modeLabel = nil,
    _mode = nil,
    _pageLabel = nil,
    _grid = nil,
    _actorId = "player:Player01",
    _resolve = nil,
    _unsubHotbar = nil,
    _subContainer = nil,
}

local SLOT_SIZE = 54
local SLOT_GAP = 6
local BAR_PAD = 6

local function resolveEntry(id)
    if not id or id == "" then return nil end
    if HotbarUI._resolve then
        local found = HotbarUI._resolve(id)
        if found then return found end
    end
    return Items.Get(id)
end

function HotbarUI.Init(actorId, resolve)
    HotbarUI._resolve = resolve or HotbarUI._resolve
    HotbarUI._actorId = (type(actorId) == "string" and actorId ~= "") and actorId or Session.GetLocalActorId()
    if HotbarUI._root and not HotbarUI._root.destroyed then
        HotbarUI.Refresh()
        return HotbarUI
    end

    local count = HotbarData.SLOT_COUNT or 9
    local totalW = (count * SLOT_SIZE) + ((count - 1) * SLOT_GAP) + (BAR_PAD * 2)

    local root = UI.Panel({
        name = "lunar_hotbar_hud",
        pointerEvents = false,
        style = {
            position = "absolute",
            alignX = "center",
            bottom = 14,
            width = totalW,
            direction = "column",
            gap = 4,
            padding = BAR_PAD,
            background = Theme.Colors.panel,
            borderColor = Theme.Colors.border,
            borderWidth = 1,
            zIndex = 20,
        },
    })

    local header = root:Panel({
        name = "hotbar_header",
        pointerEvents = false,
        style = { width = "100%", height = 18, direction = "row", alignItems = "center" },
    })
    header:Panel({ pointerEvents = false, style = { width = 90, height = 18 } })
    HotbarUI._titleLabel = header:Label({
        name = "hotbar_active_label",
        text = "",
        align = "center",
        pointerEvents = false,
        style = { flexGrow = 1, minWidth = 0, height = 18, fontSize = Theme.FontSize.sm, color = Theme.Colors.text },
    })
    HotbarUI._modeLabel = header:Label({
        name = "hotbar_mode_label",
        text = "",
        align = "end",
        pointerEvents = false,
        style = { width = 90, height = 18, fontSize = Theme.FontSize.xs, color = Theme.Colors.muted },
    })

    HotbarUI._pageLabel = root:Label({
        name = "hotbar_page_label",
        text = "",
        align = "center",
        pointerEvents = false,
        visible = false,
        style = { width = "100%", height = 14, fontSize = Theme.FontSize.xs, color = Theme.Colors.muted },
    })

    HotbarUI._grid = root:Add(SlotGrid({
        name = "hotbar_slots_grid",
        slotNamePrefix = "hotbar_slot_",
        cols = count,
        rows = 1,
        slotSize = SLOT_SIZE,
        gap = SLOT_GAP,
        showHotkeys = true,
        -- The HUD is display-only: slots must not consume pointer hits, or
        -- Screen.IsPointerOverUI() suppresses wheel cycling and world clicks
        -- while the cursor is over the bar.
        pointerEvents = false,
    }))

    HotbarUI._root = root
    if Screen and Screen.AddRoot then
        Screen.AddRoot(root)
    end

    if HotbarData.OnChanged and not HotbarUI._unsubHotbar then
        HotbarUI._unsubHotbar = HotbarData.OnChanged(function()
            HotbarUI.Refresh()
        end)
    end
    if not HotbarUI._subContainer then
        HotbarUI._subContainer = Session.On("game.container.changed", function()
            HotbarUI.Refresh()
        end, "gui_hotbar")
    end

    HotbarUI.Refresh()
    return HotbarUI
end

function HotbarUI.Refresh()
    if not HotbarUI._root or HotbarUI._root.destroyed or not HotbarUI._grid then return end
    local actor = HotbarUI._actorId
    local count = HotbarData.SLOT_COUNT or 9
    local activeIdx = HotbarData.GetActiveIndex(actor)
    if HotbarUI._modeLabel then
        HotbarUI._modeLabel:SetText((HotbarUI._mode or ""):upper())
    end
    local pageCount = HotbarData.GetPageCount(actor)
    local page = HotbarData.GetPage(actor)
    if HotbarUI._pageLabel then
        HotbarUI._pageLabel:SetText(tostring(page) .. " / " .. tostring(pageCount))
        HotbarUI._pageLabel:SetVisible(pageCount > 1)
    end

    local entries = {}
    local activeTitle = ""
    for i = 1, count do
        local itemId = HotbarData.GetSlot(actor, i)
        if itemId and itemId ~= "" then
            local def = resolveEntry(itemId)
            local owned = Containers.Count("inv:" .. Session.NormalizeActorId(actor), itemId)
            entries[i] = {
                id = itemId,
                item = def or { id = itemId, name = itemId, shortLabel = itemId:sub(1, 5):upper() },
                count = owned,
            }
            if i == activeIdx then
                activeTitle = (def and def.name) or itemId
            end
        end
    end

    HotbarUI._grid:SetSlots(entries)
    HotbarUI._grid:SetSelected(activeIdx)
    if HotbarUI._titleLabel then
        HotbarUI._titleLabel:SetText(activeTitle)
    end
end

-- Gameplay supplies the interaction context; profiles and contexts are independent.
function HotbarUI.SetMode(mode)
    HotbarUI._mode = type(mode) == "string" and mode or nil
    if HotbarUI._modeLabel then
        HotbarUI._modeLabel:SetText((HotbarUI._mode or ""):upper())
    end
end

function HotbarUI.SetVisible(visible)
    if HotbarUI._root and not HotbarUI._root.destroyed then
        HotbarUI._root:SetVisible(visible == true)
    end
end

function HotbarUI.GetRoot()
    return HotbarUI._root
end

function HotbarUI.Destroy()
    if type(HotbarUI._unsubHotbar) == "function" then
        pcall(HotbarUI._unsubHotbar)
    end
    HotbarUI._unsubHotbar = nil
    if HotbarUI._subContainer then
        Session.Off(HotbarUI._subContainer)
        HotbarUI._subContainer = nil
    end
    if HotbarUI._root and not HotbarUI._root.destroyed then
        if Screen and Screen.RemoveRoot then Screen.RemoveRoot(HotbarUI._root) end
        HotbarUI._root:Destroy()
    end
    HotbarUI._root = nil
    HotbarUI._titleLabel = nil
    HotbarUI._modeLabel = nil
    HotbarUI._pageLabel = nil
    HotbarUI._grid = nil
end

return HotbarUI
