--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/WorldEditor.lua
-- Retained LunarUI terrain editor HUD panel: tool cards, layer/effect actions and editor status.

local UI = require("lib.LunarUI")

local WorldEditor = {
    _root = nil,
    _callbacks = {},
    _cards = {},
    _buttons = {},
    _statusLbl = nil,
    _footerGrid = nil,
    _footerBrush = nil,
    _footerStep = nil,
}

local PANEL_W = 660
local CARD_H = 58

local COLOR_PANEL = UI.Color(18, 22, 30, 238)
local COLOR_CARD = UI.Color(38, 44, 56, 255)
local COLOR_CARD_HOVER = UI.Color(48, 56, 72, 255)
local COLOR_CARD_PRESSED = UI.Color(56, 66, 84, 255)
local COLOR_CARD_SELECTED = UI.Color(24, 52, 72, 255)
local COLOR_PILL_BG = UI.Color(32, 112, 66, 255)
local COLOR_PILL_BORDER = UI.Color(72, 190, 116, 255)
local COLOR_WARN = UI.Color(236, 120, 110)

-- Formats a number without trailing zeros: 1, 0.5, 0.125.
local function fmtNumber(n)
    n = tonumber(n) or 0
    if n == math.floor(n) then
        return string.format("%d", n)
    end
    local s = string.format("%.4f", n)
    s = s:gsub("0+$", ""):gsub("%.$", "")
    return s
end

local function capitalize(s)
    s = tostring(s or "")
    if s == "" then return s end
    return s:sub(1, 1):upper() .. s:sub(2)
end

-- 18x18 geometric icons drawn with filled rectangles (Raylib's font has no glyphs for symbols).
local function drawCubeIcon(self, ctx)
    local r, c = self.contentBounds, self.style.color
    local function box(x, y, w, h) ctx.draw.fill({ x = r.x + x, y = r.y + y, width = w, height = h }, c) end
    -- Front face
    box(3, 6, 10, 2)
    box(3, 14, 10, 2)
    box(3, 6, 2, 10)
    box(11, 6, 2, 10)
    -- Top / back face
    box(6, 3, 10, 2)
    box(14, 3, 2, 10)
    -- Depth edges
    box(4, 5, 2, 1)
    box(5, 4, 1, 2)
    box(12, 5, 2, 1)
    box(13, 4, 1, 2)
    box(14, 15, 2, 1)
    box(15, 14, 1, 2)
end

local function drawFaceIcon(self, ctx)
    local r, c = self.contentBounds, self.style.color
    local function box(x, y, w, h) ctx.draw.fill({ x = r.x + x, y = r.y + y, width = w, height = h }, c) end
    -- Left arrow, pointing up
    box(6, 8, 2, 7)
    box(4, 7, 6, 1)
    box(5, 6, 4, 1)
    box(6, 5, 2, 1)
    -- Right arrow, pointing down
    box(10, 4, 2, 7)
    box(8, 11, 6, 1)
    box(9, 12, 4, 1)
    box(10, 13, 2, 1)
end

local function drawCornerIcon(self, ctx)
    local r, c = self.contentBounds, self.style.color
    local function box(x, y, w, h) ctx.draw.fill({ x = r.x + x, y = r.y + y, width = w, height = h }, c) end
    -- Corner frame
    box(4, 4, 2, 11)
    box(4, 13, 11, 2)
    -- Diagonal shaft
    box(6, 11, 2, 2)
    box(8, 9, 2, 2)
    box(10, 7, 2, 2)
    -- Arrow head at the top-right
    box(9, 5, 6, 2)
    box(11, 4, 2, 6)
end

local function drawPaintIcon(self, ctx)
    local r, c = self.contentBounds, self.style.color
    local function box(x, y, w, h) ctx.draw.fill({ x = r.x + x, y = r.y + y, width = w, height = h }, c) end
    -- Bristles
    box(4, 12, 4, 3)
    box(5, 15, 2, 1)
    -- Ferrule
    box(6, 10, 3, 3)
    -- Slanted handle
    box(8, 8, 2, 2)
    box(10, 6, 2, 2)
    box(12, 4, 2, 2)
end

local ICON_DRAWERS = {
    carve_place = drawCubeIcon,
    face = drawFaceIcon,
    corner = drawCornerIcon,
    paint = drawPaintIcon,
}

local TOOL_DEFS = {
    { id = "carve_place", title = "Carve / Place", staticHint = "Scroll" },
    { id = "face", title = "Face", hintKey = "face" },
    { id = "corner", title = "Corner", hintKey = "corner" },
    { id = "paint", title = "Paint", staticHint = "LMB/RMB" },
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

    WorldEditor._root = nil
    WorldEditor._cards = {}
    WorldEditor._buttons = {}

    local root = UI.Panel({
        name = "lunar_world_editor",
        visible = false,
        style = {
            position = "absolute",
            alignX = "center",
            bottom = 44,
            width = PANEL_W,
            direction = "column",
            gap = 8,
            padding = 10,
            background = COLOR_PANEL,
            borderColor = UI.Theme.border,
            borderWidth = 1,
            zIndex = 23,
        },
    })

    -- Title row: title, flexible status, active pill.
    local titleRow = root:Row({
        name = "world_editor_title_row",
        pointerEvents = false,
        style = { width = "100%", height = 22, gap = 8, alignItems = "center" },
    })
    titleRow:Label({
        name = "world_editor_title",
        text = "TERRAIN EDITOR",
        pointerEvents = false,
        style = { height = 20, fontSize = 13, color = UI.Theme.text },
    })
    WorldEditor._statusLbl = titleRow:Label({
        name = "world_editor_status",
        text = "",
        pointerEvents = false,
        style = { flexGrow = 1, height = 20, fontSize = 11, color = UI.Theme.muted, overflow = "hidden" },
    })
    titleRow:Label({
        name = "world_editor_active_pill",
        text = "Active",
        align = "center",
        pointerEvents = false,
        style = {
            width = 58,
            height = 20,
            fontSize = 11,
            color = UI.Theme.text,
            background = COLOR_PILL_BG,
            borderColor = COLOR_PILL_BORDER,
            borderWidth = 1,
        },
    })

    -- Tool row: four equal-width selectable cards.
    local toolRow = root:Row({
        name = "world_editor_tools",
        pointerEvents = false,
        style = { width = "100%", height = CARD_H, gap = 6 },
    })
    for _, def in ipairs(TOOL_DEFS) do
        local card = toolRow:Panel({
            name = "world_editor_tool_" .. def.id,
            style = {
                flexGrow = 1,
                height = CARD_H,
                direction = "column",
                alignItems = "center",
                justifyContent = "center",
                gap = 2,
                padding = 4,
                background = COLOR_CARD,
                borderColor = UI.Theme.border,
                borderWidth = 1,
            },
            events = {
                Click = function()
                    local cb = WorldEditor._callbacks.onSelectTool
                    if cb then cb(def.id) end
                end,
            },
        })

        local icon = card:Add(UI.Element({
            name = "world_editor_icon_" .. def.id,
            pointerEvents = false,
            style = { width = 18, height = 18, color = UI.Theme.text },
        }))
        icon.Draw = ICON_DRAWERS[def.id]

        local titleLbl = card:Label({
            name = "world_editor_label_" .. def.id,
            text = def.title,
            align = "center",
            pointerEvents = false,
            style = { width = "100%", height = 14, fontSize = 12, color = UI.Theme.text },
        })
        local hintLbl = card:Label({
            name = "world_editor_hint_" .. def.id,
            text = def.staticHint or "",
            align = "center",
            pointerEvents = false,
            style = { width = "100%", height = 12, fontSize = 10, color = UI.Theme.muted },
        })

        WorldEditor._cards[def.id] = {
            panel = card,
            icon = icon,
            title = titleLbl,
            hint = hintLbl,
        }
    end

    -- Action row: Cover/Effect on the left, Undo/Redo/Exit on the right.
    local actionRow = root:Row({
        name = "world_editor_actions",
        pointerEvents = false,
        style = { width = "100%", height = 24, gap = 6, alignItems = "center" },
    })
    local function addButton(id, label, callbackKey)
        local btn = actionRow:Button({
            name = "world_editor_btn_" .. id,
            text = label,
            style = { height = 24, fontSize = 11, padding = { x = 6, y = 2 } },
            events = {
                Click = function()
                    local cb = WorldEditor._callbacks[callbackKey]
                    if cb then cb() end
                end,
            },
        })
        WorldEditor._buttons[id] = btn
        return btn
    end
    addButton("cover", "Cover", "onCycleCover")
    addButton("effect", "Effect", "onCycleEffect")
    actionRow:Add(UI.Element({
        name = "world_editor_action_spacer",
        pointerEvents = false,
        style = { flexGrow = 1, height = 1 },
    }))
    addButton("undo", "Undo", "onUndo")
    addButton("redo", "Redo", "onRedo")
    addButton("exit", "Exit", "onExit")

    -- Footer row: grid, brush and step readouts spread across the panel.
    local footer = root:Row({
        name = "world_editor_footer",
        pointerEvents = false,
        style = {
            width = "100%",
            height = 16,
            alignItems = "center",
            justifyContent = "space-between",
        },
    })
    WorldEditor._footerGrid = footer:Label({
        name = "world_editor_footer_grid",
        text = "Grid 1m (d4)",
        pointerEvents = false,
        style = { height = 16, fontSize = 11, color = UI.Theme.muted },
    })
    WorldEditor._footerBrush = footer:Label({
        name = "world_editor_footer_brush",
        text = "Brush None",
        pointerEvents = false,
        style = { height = 16, fontSize = 11, color = UI.Theme.muted },
    })
    WorldEditor._footerStep = footer:Label({
        name = "world_editor_footer_step",
        text = "Step 1m",
        pointerEvents = false,
        style = { height = 16, fontSize = 11, color = UI.Theme.muted },
    })

    WorldEditor._root = root
    if Screen and Screen.AddRoot then
        Screen.AddRoot(root)
    end
    return WorldEditor
end

function WorldEditor.SetVisible(visible)
    local root = WorldEditor._root
    if root and not root.destroyed then
        root:SetVisible(visible == true)
    end
end

function WorldEditor.UpdateView(state)
    if not WorldEditor._root or WorldEditor._root.destroyed or type(state) ~= "table" then
        return
    end

    local hints = state.hints or {}

    -- Title-row status: transient message wins, otherwise the target description.
    if WorldEditor._statusLbl then
        local text = ""
        local color = UI.Theme.muted
        if state.status and state.status ~= "" then
            text = state.status
            color = state.statusIsError and COLOR_WARN or UI.Theme.accent
        elseif state.target then
            text = state.target
        end
        WorldEditor._statusLbl:SetText(text)
        WorldEditor._statusLbl:SetStyle({ color = color })
    end

    -- Tool cards: selection follows the effective (modifier-overridden) tool.
    for _, def in ipairs(TOOL_DEFS) do
        local card = WorldEditor._cards[def.id]
        if card then
            local selected = state.effectiveTool == def.id
            local background
            if selected then
                background = COLOR_CARD_SELECTED
            elseif card.panel.pressed then
                background = COLOR_CARD_PRESSED
            elseif card.panel.hovered then
                background = COLOR_CARD_HOVER
            else
                background = COLOR_CARD
            end
            card.panel:SetStyle({
                background = background,
                borderColor = selected and UI.Theme.accent or UI.Theme.border,
                borderWidth = selected and 2 or 1,
            })
            card.icon:SetStyle({ color = selected and UI.Theme.accent or UI.Theme.text })
            card.hint:SetText((def.hintKey and hints[def.hintKey]) or def.staticHint or "")
        end
    end

    -- Action buttons re-render their configured key hint.
    local function setButtonText(id, label, hint)
        local btn = WorldEditor._buttons[id]
        if not btn then return end
        if hint and hint ~= "" then
            btn:SetText(label .. " (" .. hint .. ")")
        else
            btn:SetText(label)
        end
    end
    setButtonText("cover", "Cover", hints.cover)
    setButtonText("effect", "Effect", hints.effect)
    setButtonText("undo", "Undo", hints.undo)
    setButtonText("redo", "Redo", hints.redo)
    setButtonText("exit", "Exit", hints.exit)

    if WorldEditor._buttons.undo then
        WorldEditor._buttons.undo:SetEnabled(state.undoEnabled ~= false)
    end
    if WorldEditor._buttons.redo then
        WorldEditor._buttons.redo:SetEnabled(state.redoEnabled ~= false)
    end

    -- Footer readouts.
    if WorldEditor._footerGrid then
        WorldEditor._footerGrid:SetText(string.format("Grid %sm (d%s)",
            fmtNumber(state.gridSize), fmtNumber(state.gridDepth)))
    end
    if WorldEditor._footerBrush then
        WorldEditor._footerBrush:SetText("Brush " .. capitalize(state.brushLabel or "none"))
    end
    if WorldEditor._footerStep then
        WorldEditor._footerStep:SetText("Step " .. fmtNumber(state.sculptStep) .. "m")
    end
end

function WorldEditor.Destroy()
    local root = WorldEditor._root
    WorldEditor._root = nil
    WorldEditor._callbacks = {}
    WorldEditor._cards = {}
    WorldEditor._buttons = {}
    WorldEditor._statusLbl = nil
    WorldEditor._footerGrid = nil
    WorldEditor._footerBrush = nil
    WorldEditor._footerStep = nil

    if root and not root.destroyed then
        if Screen and Screen.RemoveRoot then
            Screen.RemoveRoot(root)
        end
        root:Destroy()
    end
end

function WorldEditor.GetRoot()
    return WorldEditor._root
end

return WorldEditor
