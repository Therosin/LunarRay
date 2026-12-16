--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Core/WorldEditor/Selection.lua
-- Pure selection helpers for the optional Lua terrain editor. The engine owns the
-- raycast and grid mathematics (World.Edit.Select); this module only formats and
-- validates the returned table so custom editors can reuse it.

local Selection = {}

local FACE_LABELS = {
    Top = "top",
    Bottom = "bottom",
    Left = "left",
    Right = "right",
    Front = "front",
    Back = "back",
}

local function trimNumber(value)
    local text = string.format("%.3f", value)
    text = text:gsub("0+$", "")
    text = text:gsub("%.$", "")
    if text == "-0" then return "0" end
    return text
end

--- Resolve the current grid selection for a terrain raycast hit.
-- Returns nil when the engine is unavailable, the hit is not terrain, or the
-- requested depth cannot be resolved.
function Selection.Resolve(hit, depth)
    if not hit or not World or not World.Edit or not World.Edit.Select then
        return nil
    end
    return World.Edit.Select(hit, depth)
end

--- Human-readable cell size with trailing zeros removed ("1", "0.5", "0.125").
function Selection.GridSizeLabel(size)
    if type(size) ~= "number" or size <= 0 or size ~= size then
        return "?"
    end
    return trimNumber(size)
end

--- Lower-case face name suitable for compact HUD text.
function Selection.FaceLabel(selection)
    if not selection or not selection.face then return nil end
    local face = tostring(selection.face)
    return FACE_LABELS[face] or face:lower()
end

--- Compose the hit layers into "stone+copper [grass] (wet) | face top".
-- Returns nil when there is no selection.
function Selection.Describe(selection)
    if not selection then return nil end

    local parts = {}
    local layers = World and World.Edit and World.Edit.Inspect and World.Edit.Inspect(selection) or nil
    if layers and layers.block then
        local text = tostring(layers.block)
        if layers.resource then text = ExpandString("$text+$resource", { text = text, resource = layers.resource }) end
        if layers.cover then text = ExpandString("$text [$cover]", { text = text, cover = layers.cover }) end
        if layers.effect then text = ExpandString("$text ($effect)", { text = text, effect = layers.effect }) end
        parts[#parts + 1] = text
    end

    local face = Selection.FaceLabel(selection)
    if face then parts[#parts + 1] = ExpandString("face $face", { face = face }) end
    if #parts == 0 then return nil end
    return table.concat(parts, "  |  ")
end

--- Cell centre in world space (useful for custom editors/debug overlays).
function Selection.Center(selection)
    if not selection or type(selection.cellSize) ~= "number" then return nil end
    local half = selection.cellSize * 0.5
    return {
        x = (selection.cellX or 0) + half,
        y = (selection.cellY or 0) + half,
        z = (selection.cellZ or 0) + half,
    }
end

return Selection
