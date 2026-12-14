--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/Container/init.lua
-- Dual-pane container transfer window (Player Inventory <-> World Container / Chest / Machine).
-- Dynamically sizes panes to actual container capacities and watches world containers over Net.Channel.

local UI = require("lib.LunarUI")
local Theme = require("GUI.Components.Theme")
local Tooltip = require("GUI.Components.Tooltip")
local ContainerPane = require("GUI.Container.components.ContainerPane")
local Session = require("Core.Session")
local Containers = require("Core.Containers")
local Inventory = require("Core.Inventory")

local ContainerUI = {
    _root = nil,
    _row = nil,
    _playerPane = nil,
    _targetPane = nil,
    _playerCap = 0,
    _targetCap = 0,
    _tooltip = nil,
    _gate = Theme.CreateModalGate("gui_container", "Container window"),
    _actorId = nil,
    _targetContainerId = nil,
    _subId = nil,
}

local function quickMove(fromId, slotIndex, toId, actorId)
    -- Never send a client-computed destination slot: the local cache can be a
    -- sync behind, and an index that turned out to be occupied would be applied
    -- authoritatively as a swap. The server resolves "wherever it fits".
    Containers.MoveSlot(fromId, slotIndex, toId, nil, nil, actorId)
end

local function onSlotHover(_, item, entered, slotSelf, e)
    if not ContainerUI._tooltip then return end
    if entered and item then
        -- Prefer the cursor position (a tooltip only exists on hover); fall back
        -- to the slot origin, which is already in viewport coordinates.
        local x, y
        if type(e) == "table" and e.x ~= nil and e.y ~= nil then
            x, y = e.x, e.y
        else
            local b = slotSelf and slotSelf.bounds or { x = 0, y = 0 }
            x, y = b.x, b.y
        end
        ContainerUI._tooltip:Show({
            title = item.name or item.id,
            subtitle = item.category,
            body = item.description,
        }, x, y)
    else
        ContainerUI._tooltip:Hide()
    end
end

local function rebuildPanes(playerCap, targetCap, targetTitle)
    if not ContainerUI._row or ContainerUI._row.destroyed then return end
    if ContainerUI._playerPane and ContainerUI._playerCap == playerCap
        and ContainerUI._targetPane and ContainerUI._targetCap == targetCap then
        ContainerUI._targetPane:SetTitle(targetTitle or "Container")
        return
    end

    ContainerUI._row:Clear(true)
    ContainerUI._playerCap = playerCap
    ContainerUI._targetCap = targetCap

    ContainerUI._playerPane = ContainerPane.Create({
        name = "player_inv_pane",
        title = "Your Inventory",
        cols = 6,
        capacity = playerCap,
        onSlotClick = function(idx)
            if ContainerUI._targetContainerId and ContainerUI._actorId then
                quickMove(Inventory.GetContainerId(ContainerUI._actorId), idx, ContainerUI._targetContainerId, ContainerUI._actorId)
            end
        end,
        onSlotHover = onSlotHover,
    })

    ContainerUI._targetPane = ContainerPane.Create({
        name = "world_container_pane",
        title = targetTitle or "Container",
        cols = 6,
        capacity = targetCap,
        onSlotClick = function(idx)
            if ContainerUI._targetContainerId and ContainerUI._actorId then
                quickMove(ContainerUI._targetContainerId, idx, Inventory.GetContainerId(ContainerUI._actorId), ContainerUI._actorId)
            end
        end,
        onSlotHover = onSlotHover,
    })

    ContainerUI._row:Add(ContainerUI._playerPane.root)
    ContainerUI._row:Add(ContainerUI._targetPane.root)
end

local function ensureBuilt()
    if ContainerUI._root and not ContainerUI._root.destroyed then return end

    local win = UI.Window({
        name = "lunar_container_window",
        title = "Container",
        visible = false,
        resizable = false,
        style = {
            position = "absolute",
            alignX = "center",
            alignY = "center",
            width = 740,
            height = 430,
            background = Theme.Colors.panel,
            borderColor = Theme.Colors.border,
            borderWidth = 1,
            padding = 12,
            gap = 10,
            direction = "column",
        },
        events = {
            Closed = function()
                if ContainerUI._targetContainerId then
                    Containers.Unwatch(ContainerUI._targetContainerId)
                end
                ContainerUI._gate:Release()
                ContainerUI._targetContainerId = nil
                if ContainerUI._tooltip then ContainerUI._tooltip:Hide() end
            end,
        },
    })

    ContainerUI._row = win:Add(UI.Panel({
        style = { direction = "row", gap = 12, alignItems = "start", justifyContent = "space-between" },
    }))

    ContainerUI._tooltip = Tooltip.Attach(Tooltip({ name = "container_tooltip" }))
    ContainerUI._root = win

    if Screen and Screen.AddRoot then
        Screen.AddRoot(win)
    end

    if not ContainerUI._subId then
        ContainerUI._subId = Session.On("game.container.changed", function(snap)
            if not ContainerUI.IsOpen() or not snap then return end
            local invId = ContainerUI._actorId and Inventory.GetContainerId(ContainerUI._actorId)
            if snap.revoked and snap.id == ContainerUI._targetContainerId then
                ContainerUI.Close()
            elseif snap.id == invId or snap.id == ContainerUI._targetContainerId then
                ContainerUI.Refresh()
            end
        end, "gui_container")
    end
end

function ContainerUI.Open(targetContainerId, opts)
    opts = opts or {}
    ensureBuilt()
    if ContainerUI.IsOpen() then ContainerUI.Close() end
    ContainerUI._actorId = opts.actorId or Session.GetLocalActorId()
    ContainerUI._targetContainerId = targetContainerId

    local invId = Inventory.GetContainerId(ContainerUI._actorId)
    local playerCap = Containers.GetCapacity(invId)
    if playerCap == 0 then playerCap = Inventory.DEFAULT_CAPACITY end
    local targetCap = Containers.GetCapacity(targetContainerId)
    if targetCap == 0 then targetCap = tonumber(opts.capacity) or Inventory.DEFAULT_CAPACITY end

    rebuildPanes(playerCap, targetCap, opts.title or "Container")
    ContainerUI._root.title = opts.title or "Container"
    ContainerUI._root:SetVisible(true)
    ContainerUI._gate:Acquire()
    Containers.Watch(targetContainerId, function(ok)
        if ContainerUI._targetContainerId ~= targetContainerId then return end
        if not ok then ContainerUI.Close() return end
        if ContainerUI.IsOpen() then
            local watchedCap = Containers.GetCapacity(targetContainerId)
            if watchedCap > 0 and watchedCap ~= ContainerUI._targetCap then
                rebuildPanes(ContainerUI._playerCap, watchedCap, opts.title or "Container")
            end
            ContainerUI.Refresh()
        end
    end)

    ContainerUI.Refresh()
    return ContainerUI
end

function ContainerUI.Refresh()
    if not ContainerUI._root or ContainerUI._root.destroyed then return end
    if ContainerUI._actorId and ContainerUI._playerPane then
        ContainerUI._playerPane:Refresh(Inventory.GetContainerId(ContainerUI._actorId))
    end
    if ContainerUI._targetContainerId and ContainerUI._targetPane then
        ContainerUI._targetPane:Refresh(ContainerUI._targetContainerId)
    end
end

function ContainerUI.Close()
    if ContainerUI._targetContainerId then
        Containers.Unwatch(ContainerUI._targetContainerId)
    end
    if ContainerUI._root and not ContainerUI._root.destroyed then
        ContainerUI._root:SetVisible(false)
    end
    if ContainerUI._tooltip then ContainerUI._tooltip:Hide() end
    ContainerUI._gate:Release()
    ContainerUI._targetContainerId = nil
end

function ContainerUI.IsOpen()
    return ContainerUI._root ~= nil and not ContainerUI._root.destroyed and ContainerUI._root.visible == true
end

function ContainerUI.GetRoot()
    return ContainerUI._root
end

function ContainerUI.Destroy()
    ContainerUI.Close()
    if ContainerUI._subId then
        Session.Off(ContainerUI._subId)
        ContainerUI._subId = nil
    end
    if ContainerUI._tooltip and not ContainerUI._tooltip.destroyed then
        Tooltip.Detach(ContainerUI._tooltip)
        ContainerUI._tooltip:Destroy()
    end
    if ContainerUI._root and not ContainerUI._root.destroyed then
        if Screen and Screen.RemoveRoot then Screen.RemoveRoot(ContainerUI._root) end
        ContainerUI._root:Destroy()
    end
    ContainerUI._root = nil
    ContainerUI._row = nil
    ContainerUI._playerPane = nil
    ContainerUI._targetPane = nil
    ContainerUI._playerCap = 0
    ContainerUI._targetCap = 0
    ContainerUI._tooltip = nil
end

return ContainerUI
