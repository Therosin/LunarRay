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
-- Features combined-budget input planning (safe for overlapping tags), lossless exact rollback,
-- authoritative station entity validation, and persisted/cancellable timed queues.

local Session = require("Core.Session")
local Containers = require("Core.Containers")
local Inventory = require("Core.Inventory")
local Stats = require("Core.Stats")

local Crafting = {
    _recipes = {},
    _order = {},
    _stationsByEntity = {},
    _stationsByPrefab = {},
    _queues = {},
    _channel = nil,
    _tickTask = nil,
    _initialized = false,
}

local QUEUE_STORE_KEY = "crafting:queues"
local QUEUE_SECTION = "queues"
-- Timed-craft queues whose queueId is their input container are persisted
-- INTO that container's PlayerData profile (one section alongside its
-- slots). A world save flushes each profile as a single atomic file, so
-- the input debit and its reservation can no longer be split across an
-- interrupted save. Split-container jobs (queueId ~= inputId, or a
-- different output container) keep the legacy global store and remain
-- best-effort across profiles; same-container jobs (the bundled
-- inventory/machine paths) are single-file atomic.
local COLOCATED_SECTION = "crafting_queue"
local colocatedWritten = {}
local CHANNEL_NAME = "lr:crafting"
local TICK_MS = 100

local function normalizeId(id)
    if type(id) ~= "string" then return nil end
    local trimmed = id:match("^%s*(.-)%s*$")
    if not trimmed or trimmed == "" then return nil end
    return trimmed:lower()
end

local function persistQueues()
    if not (PlayerData and PlayerData.Set) then return end
    local globalQueues = {}
    local currentColocated = {}
    for queueId, jobs in pairs(Crafting._queues) do
        -- Co-located only when every job in the queue is a same-container
        -- craft (queueId == inputId == outputId). A mixed-container or
        -- split-container queue keeps the legacy global store path.
        local colocated = type(jobs) == "table" and #jobs > 0
        if colocated then
            for i = 1, #jobs do
                local job = jobs[i]
                if type(job) ~= "table" or job.inputId ~= queueId or job.outputId ~= queueId then
                    colocated = false
                    break
                end
            end
        end
        if colocated then
            PlayerData.Set("container:" .. queueId, COLOCATED_SECTION, jobs)
            currentColocated[queueId] = true
        else
            globalQueues[queueId] = jobs
        end
    end
    -- Clear sections of queues that emptied since the last persist, so a
    -- completed colocated queue is not resurrected on the next load.
    for queueId in pairs(colocatedWritten) do
        if not currentColocated[queueId] then
            PlayerData.Set("container:" .. queueId, COLOCATED_SECTION, {})
        end
    end
    colocatedWritten = currentColocated
    PlayerData.Set(QUEUE_STORE_KEY, QUEUE_SECTION, globalQueues)
end

--- Adopts a persisted co-located queue for `queueId` on first touch. The
--- section lives in the container's own profile, so it is discoverable
--- without enumerating profiles: we only need the container ID.
local function adoptQueue(queueId)
    if type(queueId) ~= "string" or Crafting._queues[queueId] then return end
    if not (PlayerData and PlayerData.Get) then return end
    local saved = PlayerData.Get("container:" .. queueId, COLOCATED_SECTION)
    if type(saved) == "table" and #saved > 0 then
        Crafting._queues[queueId] = saved
        colocatedWritten[queueId] = true
    end
end

local adoptedContainers = {}
local function adoptLoadedQueues()
    if not (Containers.LoadedIds) then return end
    -- Only probe each container's profile once per session; Tick runs 10x/sec.
    for _, id in ipairs(Containers.LoadedIds()) do
        if type(id) == "string" and not adoptedContainers[id] then
            adoptedContainers[id] = true
            adoptQueue(id)
        end
    end
end

local function loadQueues()
    Crafting._queues = {}
    adoptedContainers = {}
    if not (PlayerData and PlayerData.Get) then return end
    local saved = PlayerData.Get(QUEUE_STORE_KEY, QUEUE_SECTION)
    if type(saved) == "table" then
        for qid, jobs in pairs(saved) do
            if type(jobs) == "table" and #jobs > 0 then
                Crafting._queues[qid] = jobs
            end
        end
    end
end

--- Registers a crafting station tag for a specific world entity or prefab ID.
function Crafting.RegisterStation(entityOrPrefabId, stationTag, opts)
    assert(type(entityOrPrefabId) == "string" and entityOrPrefabId ~= "", "station id required")
    local tag = normalizeId(stationTag)
    assert(tag, "stationTag required")
    opts = opts or {}
    local entry = {
        tag = tag,
        range = tonumber(opts.range) or 6.0,
        accessAction = opts.accessAction,
    }
    if opts.isPrefab then
        Crafting._stationsByPrefab[entityOrPrefabId] = entry
    else
        Crafting._stationsByEntity[entityOrPrefabId] = entry
    end
    return entry
end

--- Authoritatively resolves a station tag from a station entity ID (verifying reach & Access).
function Crafting.ResolveStationTag(actorId, stationEntityId)
    if not stationEntityId or stationEntityId == "" then return nil end
    local entry = Crafting._stationsByEntity[stationEntityId]
    if not entry and Entities and Entities.Get then
        local ent = Entities.Get(stationEntityId)
        if ent and ent:IsValid() then
            entry = Crafting._stationsByPrefab[ent:GetPrefabId()]
        end
    end
    if not entry then return nil, "unknown crafting station" end

    local reachOk, reachErr = Session.IsWithinReach(actorId, stationEntityId,
        entry.range + Stats.Get(actorId, "reach_bonus"))
    if not reachOk then return nil, reachErr or "station out of reach" end

    if entry.accessAction then
        if not (Access and Access.Can) or Access.Can(actorId, stationEntityId, entry.accessAction) ~= true then
            return nil, "station access denied"
        end
    end
    return entry.tag
end

--- Registers a crafting recipe.
function Crafting.RegisterRecipe(spec)
    assert(type(spec) == "table", "Crafting.RegisterRecipe expects a spec table")
    local id = normalizeId(spec.id)
    assert(id, "Recipe requires a non-empty id")
    assert(type(spec.inputs) == "table" and type(spec.outputs) == "table", "Recipe requires inputs and outputs")

    assert(#spec.outputs > 0, "recipe needs at least one output")
    for _, o in ipairs(spec.outputs) do
        local qty = tonumber(o.count or 1)
        assert(normalizeId(o.id) and qty and qty > 0 and qty % 1 == 0, "invalid recipe output")
    end
    local def = {
        id = id,
        name = spec.name or spec.id,
        category = spec.category or "General",
        stationTag = spec.stationTag and normalizeId(spec.stationTag) or nil,
        useBuildSpeed = spec.useBuildSpeed == true,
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

    if recipe.condition then
        local allowed, reason = recipe.condition(opts.actorId, opts)
        if not allowed then return false, reason or "requirements not met" end
    end

    local ok, planOrErr = Containers.PlanRemoval(inputContainerId, recipe.inputs)
    if not ok then
        return false, planOrErr
    end
    return true, nil, recipe, planOrErr
end

local function buildOutputItems(recipe)
    local out = {}
    for i = 1, #recipe.outputs do
        local o = recipe.outputs[i]
        local qty = math.max(1, math.floor(tonumber(o.count) or 1))
        out[#out + 1] = { id = normalizeId(o.id), count = qty, durability = o.durability, meta = o.meta }
    end
    return out
end

--- Authoritatively crafts (instant) or enqueues (timed) a recipe between any input & output containers.
function Crafting.Craft(recipeId, inputContainerId, outputContainerId, opts)
    if not Session.IsAuthoritative() then return false, "not authoritative" end
    opts = opts or {}
    outputContainerId = outputContainerId or inputContainerId

    if opts.stationEntityId then
        local resolvedTag, stErr = Crafting.ResolveStationTag(opts.actorId, opts.stationEntityId)
        if not resolvedTag then return false, stErr end
        opts = {
            actorId = opts.actorId,
            stationTag = resolvedTag,
            stationEntityId = opts.stationEntityId,
            instant = opts.instant,
            queueId = opts.queueId,
        }
    end

    local ok, err, recipe, plan = Crafting.CanCraft(recipeId, inputContainerId, opts)
    if not ok then return false, err end
    if recipe == nil then error("Recipe somehow undefined", 2) end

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

    if recipe.craftTime <= 0 or opts.instant == true then
        local inBackup = Containers.SnapshotSlots(inputContainerId)
        local cOk, removed = Containers.CommitPlan(inputContainerId, plan, { silent = true })
        if not cOk then return false, removed end

        local outItems = buildOutputItems(recipe)
        local outOk, outErr = Containers.AddExact(outputContainerId, outItems, { silent = true })
        if not outOk then
            Containers.RestoreSlots(inputContainerId, inBackup, false)
            return false, outErr or "output container full"
        end

        -- Commit both containers cleanly after all checks succeed
        Containers.Publish(inputContainerId)
        if outputContainerId ~= inputContainerId then
            Containers.Publish(outputContainerId)
        end

        ctx.outputs = outItems
        Session.Dispatch("game.craft.completed", ctx, false)
        return true, outItems
    end

    -- Timed craft: commit plan and store exact reservedItems on persisted job
    local cOk, reservedItems = Containers.CommitPlan(inputContainerId, plan, { silent = true })
    if not cOk then return false, reservedItems end

    local queueId = opts.queueId or inputContainerId
    adoptQueue(queueId)
    Crafting._queues[queueId] = Crafting._queues[queueId] or {}
    local speed = recipe.useBuildSpeed and opts.actorId and Stats.Get(opts.actorId, "build_speed") or 0
    local job = {
        recipeId = recipe.id,
        name = recipe.name,
        inputId = inputContainerId,
        outputId = outputContainerId,
        actorId = opts.actorId,
        elapsed = 0,
        duration = recipe.craftTime * 100 / (speed > 0 and speed or 100),
        reservedItems = reservedItems,
        outputs = buildOutputItems(recipe),
    }
    Crafting._queues[queueId][#Crafting._queues[queueId] + 1] = job
    -- Order mirrors the completion path: persisted state must never hold a
    -- reservation (or an output) whose debit/removal is not persisted, because
    -- that state would duplicate items on the next load. Both writes are
    -- in-memory PlayerData sections, so this is defence in depth, not a crash
    -- window; it only matters if something starts saving mid-callback.
    Containers.Publish(inputContainerId)
    persistQueues()
    Session.Dispatch("game.craft.queued", { queueId = queueId, job = job }, false)
    return true, job
end

--- Cancels a queued timed craft and refunds exact reserved inputs back into its input container.
function Crafting.CancelJob(queueId, jobIndex)
    if not Session.IsAuthoritative() then return false, "not authoritative" end
    adoptQueue(queueId)
    local q = Crafting._queues[queueId]
    if not q or #q == 0 then return false, "queue empty" end
    local idx = jobIndex or 1
    local job = q[idx]
    if not job then return false, "job not found" end

    if type(job.reservedItems) == "table" and #job.reservedItems > 0 then
        local refundOk, refundErr = Containers.AddExact(job.inputId, job.reservedItems, { silent = true })
        if not refundOk then
            return false, refundErr or "cannot refund inputs"
        end
    end

    table.remove(q, idx)
    if #q == 0 then Crafting._queues[queueId] = nil end
    persistQueues()
    Containers.Publish(job.inputId)
    Session.Dispatch("game.craft.cancelled", { queueId = queueId, job = job }, false)
    return true
end

function Crafting.GetQueue(queueId)
    adoptQueue(queueId)
    return Crafting._queues[queueId] or {}
end

function Crafting.Tick(dt)
    if not Session.IsAuthoritative() then return end
    dt = tonumber(dt) or 0
    if dt <= 0 then return end
    adoptLoadedQueues()

    local dirty = false
    local completed = {}
    for queueId, q in pairs(Crafting._queues) do
        local job = type(q) == "table" and q[1] or nil
        if type(q) ~= "table" then
            Crafting._queues[queueId] = nil
            dirty = true
        elseif job ~= nil and type(job) ~= "table" then
            -- Corrupt or foreign queue entry: drop it rather than retrying a
            -- malformed job every tick and stalling every other queue.
            Crafting._queues[queueId] = nil
            dirty = true
        elseif job then
            local duration = tonumber(job.duration) or 0
            local elapsed = tonumber(job.elapsed) or 0
            if elapsed < duration then
                job.elapsed = math.min(duration, elapsed + dt)
                dirty = true
            end
            if (tonumber(job.elapsed) or 0) >= duration then
                local recipe = Crafting.GetRecipe(job.recipeId)
                local outItems = job.outputs or (recipe and buildOutputItems(recipe))
                local outOk = false
                if type(job.outputId) == "string" and outItems then
                    outOk = Containers.AddExact(job.outputId, outItems, { silent = true }) == true
                end
                if outOk then
                    dirty = true
                    table.remove(q, 1)
                    if #q == 0 then Crafting._queues[queueId] = nil end
                    completed[#completed + 1] = { queueId = queueId, job = job, outputs = outItems }
                end
            end
        end
    end
    if not dirty then return end
    -- Persist queue state before publishing containers or dispatching
    -- completion events, so a save or a listener can never observe the
    -- credited output alongside a stale persisted queue.
    persistQueues()
    for i = 1, #completed do
        Containers.Publish(completed[i].job.outputId)
    end
    for i = 1, #completed do
        local c = completed[i]
        local job = c.job
        Session.Dispatch("game.craft.completed", {
            recipeId = job.recipeId,
            queueId = c.queueId,
            inputContainerId = job.inputId,
            outputContainerId = job.outputId,
            actorId = job.actorId,
            outputs = c.outputs,
        }, false)
    end
end

--- Client-friendly craft request. In MP, only sends stationEntityId (server validates tag/reach).
function Crafting.RequestCraft(recipeId, stationOpts, callback)
    stationOpts = stationOpts or {}

    if Session.IsClient() then
        if Crafting._channel then
            Crafting._channel.RequestServer("craft", {
                recipeId = recipeId,
                stationEntityId = stationOpts.stationEntityId,
            }, function(err, res)
                if type(callback) == "function" then
                    callback(not err and res and res.ok == true, err or (res and res.error) or nil)
                end
            end)
            return true
        end
        if type(callback) == "function" then callback(false, "no channel") end
        return false, "no channel"
    end

    local actor = Session.GetLocalActorId()
    local invId = Inventory.GetContainerId(actor)
    local ok, res = Crafting.Craft(recipeId, invId, invId, {
        actorId = actor,
        stationEntityId = stationOpts.stationEntityId,
    })
    if type(callback) == "function" then
        callback(ok, not ok and res or nil)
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
    if Session.IsAuthoritative() then
        loadQueues()
    end

    Crafting._channel = Session.OpenChannel(CHANNEL_NAME, "core_crafting")
    if Crafting._channel and Session.IsServer() then
        Crafting._channel.Handle("craft", function(peerId, req)
            local actor = Session.GetSenderActorId(peerId)
            if not actor or type(req) ~= "table" then return { ok = false, error = "invalid" } end
            local invId = Inventory.GetContainerId(actor)
            -- Never trust a client-supplied stationTag: resolve strictly from stationEntityId
            local ok, res = Crafting.Craft(req.recipeId, invId, invId, {
                actorId = actor,
                stationEntityId = req.stationEntityId,
            })
            return { ok = ok == true, error = not ok and tostring(res) or nil }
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
    if Crafting._channel then
        Crafting._channel.Close()
        Crafting._channel = nil
    end
    if Crafting._initialized and Session.IsAuthoritative() then
        persistQueues()
    end
    colocatedWritten = {}
    adoptedContainers = {}
    Crafting._queues = {}
    Crafting._stationsByEntity = {}
    Crafting._initialized = false
end

return Crafting
