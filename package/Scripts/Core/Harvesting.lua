--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Core/Harvesting.lua
-- Composable harvesting / mining pipeline: tool tag & tier validation,
-- break progress, and authoritative loot deposit via Core.Loot + Core.Containers.

local Session = require("Core.Session")
local Items = require("Core.Items")
local Inventory = require("Core.Inventory")
local Containers = require("Core.Containers")
local Loot = require("Core.Loot")

local Harvesting = {
    _targets = {},
    _active = {}, -- [actorId] = { targetId, elapsed, duration }
}

local function normalizeId(id)
    if type(id) ~= "string" then return nil end
    local trimmed = id:match("^%s*(.-)%s*$")
    if not trimmed or trimmed == "" then return nil end
    return trimmed:lower()
end

local function hasToolTag(def, requiredTag)
    if not requiredTag then return true end
    local req = normalizeId(requiredTag)
    if not def then return false end
    if def.tags and def.tags[req] then return true end
    if type(def.toolTags) == "table" then
        for i = 1, #def.toolTags do
            if normalizeId(def.toolTags[i]) == req then return true end
        end
    end
    return false
end

--- Registers a harvestable block, resource, or world node type.
--- @param targetId string
--- @param spec table { hardness?, requiredToolTag?, minToolTier?, condition?, lootTable?, drops? }
function Harvesting.RegisterTarget(targetId, spec)
    local key = normalizeId(targetId)
    assert(key, "Harvest target requires an id")
    spec = spec or {}
    Harvesting._targets[key] = {
        id = key,
        hardness = math.max(0, tonumber(spec.hardness) or 1.0),
        requiredToolTag = spec.requiredToolTag and normalizeId(spec.requiredToolTag) or nil,
        minToolTier = math.max(0, tonumber(spec.minToolTier) or 0),
        condition = spec.condition,
        lootTable = spec.lootTable and normalizeId(spec.lootTable) or nil,
        drops = spec.drops, -- additional static drops: { { id = "stone", count = 1 } }
    }
    return Harvesting._targets[key]
end

function Harvesting.GetTarget(targetId)
    local key = normalizeId(targetId)
    return key and Harvesting._targets[key] or nil
end

function Harvesting.CanHarvest(actorId, targetId, toolItemId)
    local target = Harvesting.GetTarget(targetId)
    if not target then return false, "not harvestable" end

    if target.condition then
        local allowed, reason = target.condition(actorId, target)
        if not allowed then return false, reason or "requirements not met" end
    end
    local toolId = toolItemId or Inventory.GetEquipped(actorId, "mainhand")
    if toolId and not Inventory.Has(actorId, toolId, 1) then return false, "tool not owned" end
    local toolDef = toolId and Items.Get(toolId) or nil

    if target.requiredToolTag and not hasToolTag(toolDef, target.requiredToolTag) then
        return false, "requires tool: " .. target.requiredToolTag
    end
    local tier = toolDef and (tonumber(toolDef.toolTier) or 0) or 0
    if tier < target.minToolTier then
        return false, "tool tier too low"
    end
    return true, nil, target
end

--- Authoritatively completes a harvest and deposits loot into the actor's inventory (or target container).
function Harvesting.Harvest(actorId, targetId, opts)
    if not Session.IsAuthoritative() then return false, "not authoritative" end
    opts = opts or {}
    local actor = Session.NormalizeActorId(actorId)
    local ok, err, target = Harvesting.CanHarvest(actor, targetId, opts.toolItemId)
    if not ok then return false, err end

    local ctx = {
        actorId = actor,
        targetId = target.id,
        toolItemId = opts.toolItemId or Inventory.GetEquipped(actor, "mainhand"),
        containerId = opts.containerId or Inventory.GetContainerId(actor),
    }
    if not Session.Dispatch("game.harvest.before", ctx, true) then
        return false, ctx.reason or "cancelled"
    end

    local drops = target.lootTable and Loot.Roll(target.lootTable, ctx, opts.rng) or {}
    for _, item in ipairs(target.drops or {}) do
        drops[#drops + 1] = { id = normalizeId(item.id), count = item.count or 1 }
    end
    -- A full destination must neither wear the tool nor grant partial rewards.
    if #drops > 0 then
        local inv = Inventory.GetContainerId(actor)
        local wear = ctx.toolItemId and (target.requiredToolTag or target.minToolTier > 0)
        local backup = wear and Containers.SnapshotSlots(inv)
        if wear then
            local worn, reason = Containers.WearTool(inv, ctx.toolItemId, true)
            if not worn then return false, reason end
        end
        local added, reason = Containers.AddExact(ctx.containerId, drops, { silent = true })
        if not added then
            if backup then Containers.RestoreSlots(inv, backup, false) end
            return false, reason
        end
        Containers.Publish(ctx.containerId)
        if wear and inv ~= ctx.containerId then Containers.Publish(inv) end
        Session.Dispatch("game.loot.granted", {
            containerId = ctx.containerId, tableId = target.lootTable, actorId = actor, drops = drops,
        }, false)
    end

    ctx.drops = drops
    Session.Dispatch("game.harvest.completed", ctx, false)
    return true, drops
end

--- Progressive harvesting helper for hold-to-mine loops.
function Harvesting.StartProgress(actorId, targetId, opts)
    local actor = Session.NormalizeActorId(actorId)
    local ok, err, target = Harvesting.CanHarvest(actor, targetId, opts and opts.toolItemId)
    if not ok then return false, err end
    Harvesting._active[actor:lower()] = {
        targetId = target.id,
        elapsed = 0,
        duration = math.max(0.05, target.hardness),
        opts = opts,
    }
    return true
end

function Harvesting.AdvanceProgress(actorId, dt)
    local actor = Session.NormalizeActorId(actorId)
    local job = Harvesting._active[actor:lower()]
    if not job then return false, 0 end
    job.elapsed = job.elapsed + math.max(0, tonumber(dt) or 0)
    local ratio = math.min(1, job.elapsed / job.duration)
    if job.elapsed >= job.duration then
        Harvesting._active[actor:lower()] = nil
        local ok, drops = Harvesting.Harvest(actor, job.targetId, job.opts)
        return ok, 1, drops
    end
    return false, ratio
end

function Harvesting.CancelProgress(actorId)
    Harvesting._active[Session.NormalizeActorId(actorId):lower()] = nil
end

function Harvesting.RegisterDefaults()
    Loot.RegisterTable("harvest_stone", {
        rolls = 1,
        entries = { { item = "stone", weight = 10, min = 1, max = 2 } },
    })
    Loot.RegisterTable("harvest_copper", {
        rolls = 1,
        entries = { { item = "copper_ore", weight = 10, min = 1, max = 3 } },
    })
    Harvesting.RegisterTarget("stone", {
        hardness = 1.0,
        requiredToolTag = "pickaxe",
        minToolTier = 1,
        lootTable = "harvest_stone",
    })
    Harvesting.RegisterTarget("copper", {
        hardness = 1.5,
        requiredToolTag = "pickaxe",
        minToolTier = 1,
        lootTable = "harvest_copper",
    })
end

return Harvesting
