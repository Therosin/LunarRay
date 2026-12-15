--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Core/WorldEditor/Tools.lua
-- Tool state and operation dispatch for the optional Lua terrain editor.
-- All actual geometry work is delegated to World.Edit.* (local authority) or
-- Net.EditTerrainOp (remote clients). This module contains no octree algorithms.

local Tools = {}

Tools.CARVE_PLACE = "carve_place"
Tools.FACE = "face"
Tools.CORNER = "corner"
Tools.PAINT = "paint"
Tools.ALL = { Tools.CARVE_PLACE, Tools.FACE, Tools.CORNER, Tools.PAINT }

local VALID_TOOLS = {
    [Tools.CARVE_PLACE] = true,
    [Tools.FACE] = true,
    [Tools.CORNER] = true,
    [Tools.PAINT] = true,
}

--- True when the value is a persistent editor tool id.
function Tools.IsTool(value)
    return type(value) == "string" and VALID_TOOLS[value] == true
end

--- Single source of truth for the effective tool.
-- Held modifiers override the persistent selection; releasing them restores it.
-- Face wins when both modifiers are held, matching the engine's historical
-- wheel precedence.
function Tools.ResolveEffectiveTool(selected, faceDown, cornerDown)
    if faceDown then return Tools.FACE end
    if cornerDown then return Tools.CORNER end
    return Tools.IsTool(selected) and selected or Tools.CARVE_PLACE
end

--- Preview highlight mode consumed by World.Preview.SetSelection.
function Tools.PreviewMode(tool)
    if tool == Tools.FACE then return "face" end
    if tool == Tools.CORNER then return "corner" end
    return "default"
end

function Tools.IsRemoteClient()
    return Net ~= nil and Net.IsClient ~= nil and Net.IsClient() == true
end

local function complete(ctx, ok, err)
    ok = ok == true
    if ctx and ctx.onResult then
        ctx.onResult(ok, err)
    end
    return ok, err
end

local function brushFields(brush)
    brush = brush or {}
    return {
        block = brush.block or brush.label or "stone",
        resource = brush.resource,
        cover = brush.cover,
        effect = brush.effect,
    }
end

local function runNetwork(ctx, action, fields)
    if not Net or not Net.EditTerrainOp then
        return complete(ctx, false, "Authoritative terrain editing is unavailable.")
    end

    fields.action = action
    fields.depth = ctx.depth
    Net.EditTerrainOp(fields, function(ok, err)
        if ctx.onResult then ctx.onResult(ok == true, err) end
    end)
    -- The request is in flight; the callback reports the authoritative result.
    return true, nil
end

local function runLocal(ctx, action, fields)
    local edit = World and World.Edit
    if not edit then
        return complete(ctx, false, "Terrain editing is unavailable.")
    end

    local ok
    if action == "break" then
        ok = edit.Carve(ctx.hit, ctx.depth)
    elseif action == "place" then
        ok = edit.Place(ctx.hit, ctx.depth, fields.block, fields.resource, fields.cover, fields.effect)
    elseif action == "paint" then
        ok = edit.Paint(ctx.hit, ctx.depth, fields.block, fields.singleFace == true, fields.resource, fields.cover)
    elseif action == "cover" then
        ok = edit.CycleCover(ctx.hit, ctx.depth)
    elseif action == "effect" then
        ok = edit.CycleEffect(ctx.hit, ctx.depth)
    elseif action == "push_face" then
        ok = edit.PushFace(ctx.hit, ctx.depth, fields.delta, fields.block)
    elseif action == "push_corner" then
        ok = edit.PushCorner(ctx.hit, ctx.depth, fields.corner,
            fields.deltaX, fields.deltaY, fields.deltaZ, fields.block)
    else
        return complete(ctx, false, "Unknown terrain action.")
    end

    return complete(ctx, ok, ok and nil or "Terrain edit rejected.")
end

local function dispatch(ctx, action, fields)
    local remote = ctx.useNetwork
    if remote == nil then remote = Tools.IsRemoteClient() end
    if remote then
        return runNetwork(ctx, action, fields)
    end
    return runLocal(ctx, action, fields)
end

--- Execute one tool action.
-- ctx = {
--   tool, hit, selection, depth, brush, sculptStep,
--   scrollDir?, button? ("left"/"right"), useNetwork?, onResult?(ok, err)
-- }
function Tools.Run(ctx)
    if type(ctx) ~= "table" or not ctx.hit or type(ctx.depth) ~= "number" then
        return false, "No terrain target."
    end

    local tool = Tools.IsTool(ctx.tool) and ctx.tool or Tools.CARVE_PLACE
    local layers = brushFields(ctx.brush)
    local step = tonumber(ctx.sculptStep) or 0.125
    local dir = (tonumber(ctx.scrollDir) or 1) > 0 and 1 or -1
    local button = ctx.button

    -- LMB/RMB are the historical paint controls and keep working in every tool.
    if button ~= nil then
        local singleFace = button ~= "right"
        local resource, cover = nil, nil
        if not singleFace then
            resource, cover = layers.resource, layers.cover
        end
        return dispatch(ctx, "paint", {
            block = layers.block,
            resource = resource,
            cover = cover,
            singleFace = singleFace,
        })
    end

    if tool == Tools.FACE then
        return dispatch(ctx, "push_face", {
            block = layers.block,
            delta = dir > 0 and -step or step,
        })
    end

    if tool == Tools.CORNER then
        local selection = ctx.selection
        if not selection or not selection.nearestCorner then
            return false, "No corner selection."
        end
        local nx = tonumber(selection.faceNormalX) or 0
        local ny = tonumber(selection.faceNormalY) or 1
        local nz = tonumber(selection.faceNormalZ) or 0
        local sign = dir > 0 and -1 or 1
        return dispatch(ctx, "push_corner", {
            block = layers.block,
            corner = selection.nearestCorner,
            deltaX = nx * step * sign,
            deltaY = ny * step * sign,
            deltaZ = nz * step * sign,
        })
    end

    if tool == Tools.PAINT then
        return dispatch(ctx, "paint", {
            block = layers.block,
            singleFace = true,
        })
    end

    if dir > 0 then
        return dispatch(ctx, "break", {})
    end
    return dispatch(ctx, "place", {
        block = layers.block,
        resource = layers.resource,
        cover = layers.cover,
        effect = layers.effect,
    })
end

--- Cycle a cover or effect layer at the current selection.
-- kind = "cover" | "effect"
function Tools.Cycle(kind, ctx)
    if kind ~= "cover" and kind ~= "effect" then
        return false, "Unknown layer cycle."
    end
    if type(ctx) ~= "table" or not ctx.hit or type(ctx.depth) ~= "number" then
        return false, "No terrain target."
    end
    return dispatch(ctx, kind, {})
end

function Tools.Undo(ctx)
    local edit = World and World.Edit
    if edit and edit.IsLocalAuthority and not edit.IsLocalAuthority() then
        return complete(ctx, false, "Undo is unavailable in multiplayer.")
    end
    return complete(ctx, edit and edit.Undo and edit.Undo() or false, "Nothing to undo.")
end

function Tools.Redo(ctx)
    local edit = World and World.Edit
    if edit and edit.IsLocalAuthority and not edit.IsLocalAuthority() then
        return complete(ctx, false, "Redo is unavailable in multiplayer.")
    end
    return complete(ctx, edit and edit.Redo and edit.Redo() or false, "Nothing to redo.")
end

return Tools
