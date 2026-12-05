--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/Hotbar.lua
-- Retained LunarUI 9-slot bottom-center game hotbar HUD backed by lib.Hotbar, Build.Catalog, and lib.Inventory.

local UI = require("lib.LunarUI")
local HotbarData = require("lib.Hotbar")
local Catalog = require("Build.Catalog")
local Inventory = require("lib.Inventory")

local HotbarUI = {
    _root = nil,
    _titleLabel = nil,
    _slotPanels = {},
    _actorId = "player:Player01",
    _unsubHotbar = nil,
    _unsubPlayerData = nil,
}

local SLOT_SIZE = 52
local SLOT_GAP = 6
local BAR_PAD = 6

function HotbarUI.Init(actorId)
    HotbarUI._actorId = (type(actorId) == "string" and actorId ~= "") and actorId or "player:Player01"
    if HotbarUI._root and not HotbarUI._root.destroyed then
        HotbarUI.Refresh()
        return HotbarUI
    end

    local totalW = (HotbarData.SLOT_COUNT * SLOT_SIZE) + ((HotbarData.SLOT_COUNT - 1) * SLOT_GAP) + (BAR_PAD * 2)
    local totalH = SLOT_SIZE + 28 + (BAR_PAD * 2)
    local sw = (Screen and Screen.GetWidth and Screen.GetWidth()) or 1280
    local sh = (Screen and Screen.GetHeight and Screen.GetHeight()) or 720

    local root = UI.Panel({
        name = "lunar_hotbar_hud",
        pointerEvents = false,
        style = {
            position = "absolute",
            left = math.floor((sw - totalW) * 0.5),
            top = math.max(16, sh - totalH - 14),
            width = totalW,
            height = totalH,
            direction = "column",
            gap = 4,
            padding = BAR_PAD,
            background = UI.Color(16, 20, 28, 205),
            borderColor = UI.Theme.border,
            borderWidth = 1,
            zIndex = 20,
        },
    })

    HotbarUI._titleLabel = root:Label({
        name = "hotbar_active_label",
        text = "",
        align = "center",
        pointerEvents = false,
        style = { width = "100%", height = 18, fontSize = 13, color = UI.Theme.text },
    })

    local row = root:Row({
        name = "hotbar_slots_row",
        pointerEvents = false,
        style = { width = "100%", height = SLOT_SIZE, gap = SLOT_GAP },
    })

    HotbarUI._slotPanels = {}
    for i = 1, HotbarData.SLOT_COUNT do
        local slotPanel = row:Column({
            name = "hotbar_slot_" .. i,
            pointerEvents = false,
            style = {
                width = SLOT_SIZE,
                height = SLOT_SIZE,
                padding = 3,
                gap = 2,
                background = UI.Color(26, 32, 44, 230),
                borderColor = UI.Theme.border,
                borderWidth = 1,
            },
        })
        local keyLbl = slotPanel:Label({
            text = tostring(i),
            pointerEvents = false,
            style = { width = "100%", height = 12, fontSize = 10, color = UI.Theme.muted },
        })
        local badgeLbl = slotPanel:Label({
            text = "",
            align = "center",
            pointerEvents = false,
            style = { width = "100%", height = 18, fontSize = 12, color = UI.Theme.text },
        })
        local countLbl = slotPanel:Label({
            text = "",
            align = "end",
            pointerEvents = false,
            style = { width = "100%", height = 12, fontSize = 10, color = UI.Theme.muted },
        })
        HotbarUI._slotPanels[i] = {
            panel = slotPanel,
            key = keyLbl,
            badge = badgeLbl,
            count = countLbl,
        }
    end

    HotbarUI._root = root
    if Screen and Screen.AddRoot then
        Screen.AddRoot(root)
    end

    HotbarUI._unsubHotbar = HotbarData.OnChanged(function()
        HotbarUI.Refresh()
    end)
    if PlayerData and PlayerData.OnChanged then
        HotbarUI._unsubPlayerData = PlayerData.OnChanged(function(actor, section)
            if actor == HotbarUI._actorId and (section == "inventory" or section == "hotbar") then
                HotbarUI.Refresh()
            end
        end)
    end

    HotbarUI.Refresh()
    return HotbarUI
end

function HotbarUI.Refresh()
    if not HotbarUI._root or HotbarUI._root.destroyed then return end

    -- Keep centered at bottom if window resized
    if Screen and Screen.GetWidth and Screen.GetHeight then
        local sw, sh = Screen.GetWidth(), Screen.GetHeight()
        local w = HotbarUI._root.style.width or 530
        local h = HotbarUI._root.style.height or 92
        HotbarUI._root:SetPosition(math.floor((sw - w) * 0.5), math.max(16, sh - h - 14))
    end

    local actor = HotbarUI._actorId
    local activeIdx = HotbarData.GetActiveIndex(actor)
    local activeEntry = nil

    for i = 1, HotbarData.SLOT_COUNT do
        local ui = HotbarUI._slotPanels[i]
        if ui then
            local itemId = HotbarData.GetSlot(actor, i)
            local entry = itemId and Catalog.Get(itemId) or nil
            local isActive = (i == activeIdx)
            if isActive then activeEntry = entry end

            ui.panel:SetStyle({
                borderColor = isActive and UI.Theme.accent or UI.Theme.border,
                borderWidth = isActive and 2 or 1,
                background = entry and UI.Color(
                    math.floor((entry.color.r or 120) * 0.30 + 18),
                    math.floor((entry.color.g or 120) * 0.30 + 22),
                    math.floor((entry.color.b or 120) * 0.30 + 30),
                    235) or UI.Color(24, 30, 42, 220),
            })

            ui.badge:SetText(entry and entry.shortLabel or "-")
            if entry then
                local qty = Inventory.Count(actor, entry.id)
                ui.count:SetText(qty > 0 and ("x" .. tostring(qty)) or "")
            else
                ui.count:SetText("")
            end
        end
    end

    if HotbarUI._titleLabel then
        if activeEntry then
            HotbarUI._titleLabel:SetText(string.format("[%d] %s  (%s)  |  Q: Rotate  I: Library",
                activeIdx, activeEntry.name, activeEntry.category))
        else
            HotbarUI._titleLabel:SetText(string.format("[%d] Empty Slot  |  Press I to open Build Library", activeIdx))
        end
    end
end

function HotbarUI.SetVisible(visible)
    if HotbarUI._root then
        HotbarUI._root:SetVisible(visible == true)
    end
end

function HotbarUI.Destroy()
    if HotbarUI._unsubHotbar then pcall(HotbarUI._unsubHotbar); HotbarUI._unsubHotbar = nil end
    if HotbarUI._unsubPlayerData then pcall(HotbarUI._unsubPlayerData); HotbarUI._unsubPlayerData = nil end
    if HotbarUI._root then
        if Screen and Screen.RemoveRoot then Screen.RemoveRoot(HotbarUI._root) end
        HotbarUI._root:Destroy()
        HotbarUI._root = nil
    end
    HotbarUI._slotPanels = {}
end

return HotbarUI
