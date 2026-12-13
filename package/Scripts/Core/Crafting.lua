--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Core/Crafting.lua
-- Composable, container-agnostic recipe and crafting-queue engine.
-- Operates on ANY inputContainerId / outputContainerId so the exact same system
-- powers player hand-crafting, workbenches, and automated industrial machines.

local Session = require("Core.Session")
local Items = require("Core.Items")
local Containers = require("Core.Containers")
local Inventory = require("Core.Inventory")

local Crafting = {
    _recipes = {},
    _order = {},
    _queues = {}, -- [queueId] = { { recipeId, inputId, outputId, actorId, elapsed, duration } }
    _channel = nil,
    _tickTask = nil,
    _initialized = false,
}

local CHANNEL_NAME = "lr:crafting"
local TICK_MS = 100

local function normalizeId(id)
    if type(id) ~= "string" then return nil end
    local trimmed = id:match("^%s*(.-)%s*$")
    if not trimmed or trimmed == "" then return nil end
    return trimmed:lower()
end

--- Registers a crafting recipe.
--- @param spec table { id, name?, category?, stationTag?, craftTime?, inputs = { { id?|tag?, count } }, outputs = { { id, count } }, condition? }
function Crafting.RegisterRecipe(spec)
    assert(type(spec) == "table", "Crafting.RegisterRecipe expects a spec table")
    local id = normalizeId(spec.id)
    assert(id, "Recipe requires a non-empty id")
    assert(type(spec.inputs) == "table" and type(spec.outputs) == "table", "Recipe requires inputs and outputs")

    local def = {
        id = id,
        name = spec.name or spec.id,
        category = spec.category or "General",
        stationTag = spec.stationTag and normalizeId(spec.stationTag) or nil,
        craftTime = math.max(0, tonumber(spec.craftTime) or 0),
        inputs = spec.inputs,
        outputs = spec.outputs,
        condition = type(spec.condition) == "function" and spec.condition or nil,
    }
    if not Crafting._recipes[id] then
        Crafting._order[#Crafting._order + 1] = id
    end
    Crafting._recipes[id] = def
    return def
end

function Crafting.GetRecipe(recipeId)
    local key = normalizeId(recipeId)
    return key and Crafting._recipes[key] or nil
end

function Crafting.GetAllRecipes(stationTag)
    local tag = stationTag and normalizeId(stationTag) or nil
    local out = {}
    for i = 1, #Crafting._order do
        local r = Crafting._recipes[Crafting._order[i]]
        if r and (not tag or r.stationTag == nil or r.stationTag == tag) then
            out[#out + 1] = r
        end
    end
    return out
end

function Crafting.CanCraft(recipeId, inputContainerId, opts)
    opts = opts or {}
    local recipe = Crafting.GetRecipe(recipeId)
    if not recipe then return false, "unknown recipe" end

    if recipe.stationTag then
        local activeStation = opts.stationTag and normalizeId(opts.stationTag) or nil
        if activeStation ~= recipe.stationTag then
            return false, "requires station: " .. recipe.stationTag
        end
    end

    if recipe.condition and not recipe.condition(opts.actorId, opts) then
        return false, "requirements not met"
    end

    for i = 1, #recipe.inputs do
        local ing = recipe.inputs[i]
        local need = math.max(1, math.floor(tonumber(ing.count) or 1))
        if ing.id then
            if Containers.Count(inputContainerId, ing.id) < need then
                return false, "missing " .. tostring(ing.id)
            end
        elseif ing.tag then
            if Containers.CountByTag(inputContainerId, ing.tag) < need then
                return false, "missing tag:" .. tostring(ing.tag)
            end
        end
    end
    return true, nil, recipe
end

local function consumeInputs(inputContainerId, recipe)
    local consumed = {}
    for i = 1, #recipe.inputs do
        local ing = recipe.inputs[i]
        local need = math.max(1, math.floor(tonumber(ing.count) or 1))
        local ok
        if ing.id then
            ok = Containers.Remove(inputContainerId, ing.id, need)
            if ok then consumed[#consumed + 1] = { id = normalizeId(ing.id), count = need } end
        elseif ing.tag then
            ok = Containers.RemoveByTag(inputContainerId, ing.tag, need)
        end
        if not ok then
            -- Rollback exact-id removals
            for j = 1, #consumed do
                Containers.Add(inputContainerId, consumed[j].id, consumed[j].count)
            end
            return false
        end
    end
    return true, consumed
end

local function deliverOutputs(outputContainerId, recipe)
    local addedAll = {}
    for i = 1, #recipe.outputs do
        local out = recipe.outputs[i]
        local qty = math.max(1, math.floor(tonumber(out.count) or 1))
        local added, overflow = Containers.Add(outputContainerId, out.id, qty)
        if added > 0 then
            addedAll[#addedAll + 1] = { id = normalizeId(out.id), count = added }
        end
        if overflow > 0 then
            -- Rollback outputs on overflow
            for j = 1, #addedAll do
                Containers.Remove(outputContainerId, addedAll[j].id, addedAll[j].count)
            end
            return false, "output container full"
        end
    end
    return true, addedAll
end

--- Authoritatively crafts (instant) or enqueues (timed) a recipe between any input & output containers.
function Crafting.Craft(recipeId, inputContainerId, outputContainerId, opts)
    if not Session.IsAuthoritative() then return false, "not authoritative" end
    opts = opts or {}
    outputContainerId = outputContainerId or inputContainerId
    local ok, err, recipe = Crafting.CanCraft(recipeId, inputContainerId, opts)
    if not ok then return false, err end

    local ctx = {
        recipeId = recipe.id,
        inputContainerId = inputContainerId,
        outputContainerId = outputContainerId,
        actorId = opts.actorId,
        stationTag = opts.stationTag,
    }
    if not Session.Dispatch("game.craft.before", ctx, true) then
        return false, ctx.reason or "cancelled"
    end

    local consumedOk, consumed = consumeInputs(inputContainerId, recipe)
    if not consumedOk then return false, "failed to consume inputs" end

    if recipe.craftTime <= 0 or opts.instant == true then
        local outOk, outRes = deliverOutputs(outputContainerId, recipe)
        if not outOk then
            for i = 1, #(consumed or {}) do
                Containers.Add(inputContainerId, consumed[i].id, consumed[i].count)
            end
            return false, outRes
        end
        ctx.outputs = outRes
        Session.Dispatch("game.craft.completed", ctx, false)
        return true, outRes
    end

    local queueId = opts.queueId or inputContainerId
    Crafting._queues[queueId] = Crafting._queues[queueId] or {}
    local job = {
        recipeId = recipe.id,
        name = recipe.name,
        inputId = inputContainerId,
        outputId = outputContainerId,
        actorId = opts.actorId,
        elapsed = 0,
        duration = recipe.craftTime,
    }
    Crafting._queues[queueId][#Crafting._queues[queueId] + 1] = job
    Session.Dispatch("game.craft.queued", { queueId = queueId, job = job }, false)
    return true, job
end

function Crafting.GetQueue(queueId)
    return Crafting._queues[queueId] or {}
end

function Crafting.Tick(dt)
    if not Session.IsAuthoritative() then return end
    dt = tonumber(dt) or 0
    if dt <= 0 then return end

    for queueId, q in pairs(Crafting._queues) do
        local job = q[1]
        if job then
            job.elapsed = job.elapsed + dt
            if job.elapsed >= job.duration then
                local recipe = Crafting.GetRecipe(job.recipeId)
                local outOk, outputs = recipe and deliverOutputs(job.outputId, recipe) or false
                if outOk then
                    table.remove(q, 1)
                    Session.Dispatch("game.craft.completed", {
                        recipeId = job.recipeId,
                        queueId = queueId,
                        inputContainerId = job.inputId,
                        outputContainerId = job.outputId,
                        actorId = job.actorId,
                        outputs = outputs,
                    }, false)
                else
                    -- Keep at 100% until output space frees up
                    job.elapsed = job.duration
                end
            end
        end
    end
end

--- Client-friendly craft request for the local player's inventory.
function Crafting.RequestCraft(recipeId, stationTag, callback)
    if Session.IsClient() then
        if Crafting._channel then
            Crafting._channel:Request("craft", { recipeId = recipeId, stationTag = stationTag }, function(res)
                if type(callback) == "function" then
                    callback(res and res.ok == true, res and res.error or nil)
                end
            end)
            return true
        end
        return false, "no channel"
    end

    local actor = Session.GetLocalActorId()
    local invId = Inventory.GetContainerId(actor)
    local ok, res = Crafting.Craft(recipeId, invId, invId, { actorId = actor, stationTag = stationTag })
    if type(callback) == "function" then
        callback(ok, ok and nil or res)
    end
    return ok, res
end

function Crafting.RegisterDefaults()
    if not Crafting.GetRecipe("smelt_copper") then
        Crafting.RegisterRecipe({
            id = "smelt_copper",
            name = "Copper Ingot",
            category = "Smelting",
            craftTime = 0,
            inputs = { { id = "copper_ore", count = 2 } },
            outputs = { { id = "copper_ingot", count = 1 } },
        })
    end
    if not Crafting.GetRecipe("craft_medkit") then
        Crafting.RegisterRecipe({
            id = "craft_medkit",
            name = "Field Medkit",
            category = "Medical",
            craftTime = 0,
            inputs = { { id = "copper_ingot", count = 1 }, { id = "stone", count = 1 } },
            outputs = { { id = "medkit", count = 1 } },
        })
    end
end

function Crafting.Init(opts)
    if Crafting._initialized then return Crafting end
    opts = opts or {}
    Crafting._initialized = true
    if opts.registerDefaults ~= false then
        Crafting.RegisterDefaults()
    end

    Crafting._channel = Session.OpenChannel(CHANNEL_NAME, "core_crafting")
    if Crafting._channel and Session.IsServer() then
        Crafting._channel:Handle("craft", function(req, peerId)
            local actor = Session.GetSenderActorId(peerId)
            if not actor or type(req) ~= "table" then return { ok = false, error = "invalid" } end
            local invId = Inventory.GetContainerId(actor)
            local ok, res = Crafting.Craft(req.recipeId, invId, invId, {
                actorId = actor,
                stationTag = req.stationTag,
            })
            return { ok = ok, error = ok and nil or tostring(res) }
        end)
    end

    if Session.IsAuthoritative() and Tasks and Tasks.set_interval then
        Crafting._tickTask = Tasks.set_interval(function()
            Crafting.Tick(TICK_MS / 1000)
        end, TICK_MS)
    end
    return Crafting
end

function Crafting.Shutdown()
    if Crafting._tickTask and Tasks and Tasks.cancel then
        Tasks.cancel(Crafting._tickTask)
    end
    Crafting._tickTask = nil
    if Crafting._channel and Crafting._channel.Off then
        Crafting._channel:Off()
    end
    Crafting._channel = nil
    Crafting._queues = {}
    Crafting._initialized = false
end

return Crafting
