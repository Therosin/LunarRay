--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/WorldEditor/init.lua
-- Componentized terrain editor HUD panel composed from ToolCards, ActionBar, Badge, and Footer.

local UI = require("lib.LunarUI")
local Theme = require("GUI.Components.Theme")
local Badge = require("GUI.Components.Badge")
local ActionBar = require("GUI.Components.ActionBar")
local ToolCards = require("GUI.WorldEditor.components.ToolCards")
local Footer = require("GUI.WorldEditor.components.Footer")

local WorldEditor = {
    _root = nil,
    _callbacks = {},
    _toolCards = nil,
    _footer = nil,
    _statusLbl = nil,
    _modeBadge = nil,
}

function WorldEditor.Init(opts)
    opts = opts or {}
    WorldEditor._callbacks = {
        onSelectTool = opts.onSelectTool,
        onCycleCover = opts.onCycleCover,
        onCycleEffect = opts.onCycleEffect,
        onUndo = opts.onUndo,
        onRedo = opts.onRedo,
        onExit = opts.onExit,
    }

    if WorldEditor._root and not WorldEditor._root.destroyed then
        return WorldEditor
    end

    local root = UI.Panel({
        name = "lunar_world_editor",
        visible = false,
        style = {
            position = "absolute",
            alignX = "center",
            bottom = 16,
            width = 660,
            padding = 10,
            gap = 8,
            direction = "column",
            background = Theme.Colors.panel,
            borderColor = Theme.Colors.border,
            borderWidth = 1,
        },
    })

    -- Header row
    local header = root:Add(UI.Panel({
        style = { direction = "row", justifyContent = "space-between", alignItems = "center" },
    }))
    header:Label({
        text = "World Editor",
        style = { fontSize = Theme.FontSize.md, color = Theme.Colors.text },
    })
    WorldEditor._modeBadge = header:Add(Badge({
        name = "world_editor_mode_badge",
        text = "LOCAL",
        tone = "success",
    }))

    -- Tool cards row
    WorldEditor._toolCards = ToolCards.Create(function(toolId)
        if type(WorldEditor._callbacks.onSelectTool) == "function" then
            WorldEditor._callbacks.onSelectTool(toolId)
        end
    end)
    root:Add(WorldEditor._toolCards.root)

    -- Actions row
    WorldEditor._actionBar = ActionBar.Create({
        name = "world_editor_actions",
        height = 26,
        items = {
            { name = "btn_cover",  text = "Cover",  onClick = function() if WorldEditor._callbacks.onCycleCover then WorldEditor._callbacks.onCycleCover() end end },
            { name = "btn_effect", text = "Effect", onClick = function() if WorldEditor._callbacks.onCycleEffect then WorldEditor._callbacks.onCycleEffect() end end },
            { name = "btn_undo",   text = "Undo",   onClick = function() if WorldEditor._callbacks.onUndo then WorldEditor._callbacks.onUndo() end end },
            { name = "btn_redo",   text = "Redo",   onClick = function() if WorldEditor._callbacks.onRedo then WorldEditor._callbacks.onRedo() end end },
            { name = "btn_exit",   text = "Exit",   tone = "danger", onClick = function() if WorldEditor._callbacks.onExit then WorldEditor._callbacks.onExit() end end },
        },
    })
    root:Add(WorldEditor._actionBar)

    -- Status line
    WorldEditor._statusLbl = root:Label({
        name = "world_editor_status",
        text = "",
        style = { fontSize = Theme.FontSize.xs, color = Theme.Colors.muted },
    })

    -- Footer
    WorldEditor._footer = Footer.Create()
    root:Add(WorldEditor._footer.root)

    WorldEditor._root = root
    if Screen and Screen.AddRoot then
        Screen.AddRoot(root)
    end
    return WorldEditor
end

function WorldEditor.SetVisible(visible)
    if WorldEditor._root and not WorldEditor._root.destroyed then
        WorldEditor._root:SetVisible(visible == true)
    end
end

function WorldEditor.UpdateView(view)
    if not WorldEditor._root or WorldEditor._root.destroyed or type(view) ~= "table" then return end
    if WorldEditor._modeBadge then
        WorldEditor._modeBadge:SetText(view.remote and "REMOTE" or "LOCAL")
        WorldEditor._modeBadge:SetTone(view.remote and "info" or "success")
    end
    if WorldEditor._toolCards then
        WorldEditor._toolCards:Update(view)
    end
    if WorldEditor._footer then
        WorldEditor._footer:Update(view)
    end
    if WorldEditor._actionBar then
        local undoBtn = WorldEditor._actionBar:Get("btn_undo")
        if undoBtn and view.undoEnabled ~= nil then undoBtn:SetEnabled(view.undoEnabled == true) end
        local redoBtn = WorldEditor._actionBar:Get("btn_redo")
        if redoBtn and view.redoEnabled ~= nil then redoBtn:SetEnabled(view.redoEnabled == true) end
    end
    if WorldEditor._statusLbl then
        local msg = view.status or view.target or ""
        WorldEditor._statusLbl:SetText(tostring(msg))
        WorldEditor._statusLbl:SetStyle({
            color = view.statusIsError and Theme.Colors.danger or Theme.Colors.muted,
        })
    end
end

function WorldEditor.GetRoot()
    return WorldEditor._root
end

function WorldEditor.Destroy()
    if WorldEditor._root and not WorldEditor._root.destroyed then
        if Screen and Screen.RemoveRoot then Screen.RemoveRoot(WorldEditor._root) end
        WorldEditor._root:Destroy()
    end
    WorldEditor._root = nil
    WorldEditor._actionBar = nil
    WorldEditor._toolCards = nil
    WorldEditor._footer = nil
    WorldEditor._statusLbl = nil
    WorldEditor._modeBadge = nil
end

return WorldEditor
