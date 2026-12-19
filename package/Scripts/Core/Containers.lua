--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Core/Containers.lua
-- Universal slot-based container & atomic transaction engine.
-- Powers player inventories, world chests/crates, crafting stations, and automated machines
-- with strict ownership/reach validation, exact slot-delta planning & rollback,
-- durability/metadata-preserving transfers, and Net.Channel watch/sync.

local Session = require("Core.Session")
local Items = require("Core.Items")
local Stats = require("Core.Stats")

local Containers = {
    _containers = {},
    _clientCache = {},
    _channel = nil,
    _syncSub = nil,
    _initialized = false,
}

local SECTION = "container_slots"
local CHANNEL_NAME = "lr:containers"

local function normalizeItemId(id)
    if type(id) ~= "string" then return nil end
    local trimmed = id:match("^%s*(.-)%s*$")
    if not trimmed or trimmed == "" then return nil end
    return trimmed:lower()
end

local function cloneMeta(meta)
    if type(meta) ~= "table" then return nil end
    local copy = {}
    for k, v in pairs(meta) do
        copy[k] = type(v) == "table" and cloneMeta(v) or v
    end
    return copy
end

local function cloneSlot(s)
    if not s then return nil end
    return {
        id = s.id,
        count = s.count,
        durability = s.durability,
        meta = cloneMeta(s.meta),
    }
end

local function metaEqual(a, b)
    if a == b then return true end
    if type(a) ~= "table" or type(b) ~= "table" then return false end
    for k, v in pairs(a) do if not metaEqual(v, b[k]) then return false end end
    for k in pairs(b) do if a[k] == nil then return false end end
    return true
end

local function canStackTogether(slotA, itemId, durability, meta)
    if not slotA or slotA.id ~= itemId then return false end
    if slotA.durability ~= durability then return false end
    return metaEqual(slotA.meta, meta)
end

local function getMaxStack(itemId)
    local def = Items.Get(itemId)
    return def and def.maxStack or 64
end

local function persistContainer(c)
    if not (PlayerData and PlayerData.Set) then return end
    PlayerData.Set("container:" .. c.id, SECTION, {
        capacity = c.capacity,
        slots = c.slots,
        ownerActorId = c.ownerActorId,
        entityId = c.entityId,
        accessAction = c.accessAction,
        public = c.public,
        range = c.range,
    })
end

local function loadPersistedContainer(containerId)
    if not (PlayerData and PlayerData.Get) then return nil end
    local data = PlayerData.Get("container:" .. containerId, SECTION)
    if type(data) == "table" then return data end
    return nil
end

local function buildSnapshot(c)
    local slots = {}
    for i = 1, c.capacity do
        local s = c.slots[i]
        if s then
            slots[i] = cloneSlot(s)
        end
    end
    return {
        id = c.id,
        capacity = c.capacity,
        entityId = c.entityId,
        slots = slots,
    }
end

local function checkAccess(c, actorId)
    if not c then return false, "container not found" end
    if actorId == nil then return true end -- trusted automation
    if c.entityId then
        local near, reason = Session.IsWithinReach(actorId, c.entityId,
            c.range + Stats.Get(actorId, "reach_bonus"))
        if not near then return false, reason end
        if not (Access and Access.Can and Access.Can(actorId, c.entityId, c.accessAction)) then
            return false, "access denied"
        end
    elseif c.ownerActorId and not c.public and not Session.SameActor(c.ownerActorId, actorId) then
        return false, "access denied"
    end
    return true
end

function Containers.FindInsertSlot(containerId, item)
    local c = Containers.Get(containerId)
    if not c then return nil end
    local empty
    for i = 1, c.capacity do
        local slot = c.slots[i]
        if not slot then
            empty = empty or i
        elseif canStackTogether(slot, item.id, item.durability, item.meta) and slot.count < getMaxStack(item.id) then
            return i
        end
    end
    return empty
end

local watched = {}

local function updateViewers(c, snap, owner)
    local channel = Containers._channel
    if channel == nil then error("Channel somehow nil", 2) end

    for peer, watchedBy in pairs(c.viewers) do
        local actor = Session.GetSenderActorId(peer)
        if not Session.SameActor(actor, watchedBy) or not checkAccess(c, actor) then
            c.viewers[peer] = nil
            if actor then channel.Emit(peer, "revoked", { id = c.id }) end
        elseif snap and peer ~= owner then
            channel.Emit(peer, "sync", snap)
        end
    end
    if not next(c.viewers) then watched[c] = nil end
end

local function notifyContainer(c)
    local snap = buildSnapshot(c)
    local revision = (c.revision or 0) + 1
    c.revision = revision
    Session.Dispatch("game.container.changed", snap, false)
    -- A listener may publish a newer snapshot, e.g. while reclaiming legacy overflow.
    if c.revision ~= revision then return end
    local channel = Containers._channel
    if not (channel and Session.IsServer()) then return end
    local owner = not c.entityId and c.ownerActorId and Session.GetPeerForActor(c.ownerActorId)
    if owner then channel.Emit(owner, "sync", snap) end
    updateViewers(c, snap, owner)
end

local function normalizeSnapshot(snap)
    if type(snap) ~= "table" then return snap end
    local normalized = {}
    if type(snap.slots) == "table" then
        for k, v in pairs(snap.slots) do
            local idx = tonumber(k)
            if idx and type(v) == "table" then
                normalized[idx] = v
            end
        end
    end
    snap.slots = normalized
    return snap
end

function Containers.Init()
    if Containers._initialized then return Containers end
    Containers._initialized = true
    Containers._channel = Session.OpenChannel(CHANNEL_NAME, "core_containers")
    if Containers._channel then
        if Session.IsClient() then
            Containers._channel.On("revoked", function(_, payload)
                if type(payload) ~= "table" or type(payload.id) ~= "string" then return end
                Containers._clientCache[payload.id] = nil
                Session.Dispatch("game.container.changed", { id = payload.id, revoked = true }, false)
            end)
            Containers._channel.On("sync", function(_, payload)
                if type(payload) ~= "table" or type(payload.id) ~= "string" then return end
                local snap = normalizeSnapshot(payload)
                Containers._clientCache[snap.id] = snap
                Session.Dispatch("game.container.changed", snap, false)
            end)
        elseif Session.IsServer() then
            Containers._channel.Handle("move_slot", function(peerId, req)
                local actor = Session.GetSenderActorId(peerId)
                if not actor or type(req) ~= "table" then return { ok = false, error = "invalid request" } end
                local ok, err = Containers.MoveSlot(req.fromId, req.fromIndex, req.toId, req.toIndex, req.amount, actor)
                return { ok = ok == true, error = not ok and tostring(err) or nil }
            end)
            Containers._channel.Handle("watch", function(peerId, req)
                local actor = Session.GetSenderActorId(peerId)
                if not actor or type(req) ~= "table" or type(req.id) ~= "string" then
                    return { ok = false, error = "invalid request" }
                end
                local c = Containers._containers[req.id]
                if not c then return { ok = false, error = "container not found" } end
                if req.watch == false then
                    c.viewers[peerId] = nil
                    if not next(c.viewers) then watched[c] = nil end
                    return { ok = true }
                end
                local allowed, err = checkAccess(c, actor)
                if not allowed then return { ok = false, error = err or "access denied" } end
                c.viewers[peerId] = actor
                watched[c] = true
                return { ok = true, snapshot = buildSnapshot(c) }
            end)
        end
    end

    if Session.IsServer() and not Containers._syncSub then
        if Tasks and Tasks.set_interval then
            Containers._watchTask = Tasks.set_interval(function()
                for c in pairs(watched) do updateViewers(c) end
            end, 500)
        end
        Containers._leaveSub = Session.On("player.left", function(ctx)
            for c in pairs(watched) do
                c.viewers[ctx.peerId] = nil
                if not next(c.viewers) then watched[c] = nil end
            end
        end, "core_containers")
        Containers._syncSub = Session.On("game.session.client_sync", function(ctx)
            if ctx and ctx.peerId and ctx.actorId and Containers._channel then
                local norm = Session.NormalizeActorId(ctx.actorId)
                local invId = "inv:" .. norm
                local c = Containers.Open(invId, { ownerActorId = norm })
                Containers._channel.Emit(ctx.peerId, "sync", buildSnapshot(c))
            end
        end, "core_containers")
    end
    return Containers
end

function Containers.Shutdown()
    if Containers._watchTask then Tasks.cancel(Containers._watchTask) end
    Containers._watchTask = nil
    watched = {}
    if Containers._syncSub then
        Session.Off(Containers._leaveSub)
        Containers._leaveSub = nil
        Session.Off(Containers._syncSub)
        Containers._syncSub = nil
    end
    if Containers._channel then
        Containers._channel.Close()
        Containers._channel = nil
    end
    Containers._containers = {}
    Containers._clientCache = {}
    Containers._initialized = false
end

function Containers.Open(containerId, opts)
    assert(type(containerId) == "string" and containerId ~= "", "containerId required")
    opts = opts or {}
    local existing = Containers._containers[containerId]
    if existing then
        if opts.ownerActorId then existing.ownerActorId = Session.NormalizeActorId(opts.ownerActorId) end
        if opts.entityId then existing.entityId = opts.entityId end
        if opts.accessAction then existing.accessAction = opts.accessAction end
        if opts.public ~= nil then existing.public = opts.public == true end
        if opts.range ~= nil then existing.range = tonumber(opts.range) end
        return existing
    end

    local saved = loadPersistedContainer(containerId)
    local capacity = math.max(1, (saved and tonumber(saved.capacity)) or tonumber(opts.capacity) or 27)
    local slots = {}
    if saved and type(saved.slots) == "table" then
        for i = 1, capacity do
            local s = saved.slots[i] or saved.slots[tostring(i)]
            if type(s) == "table" and type(s.id) == "string" and (tonumber(s.count) or 0) > 0 then
                slots[i] = {
                    id = normalizeItemId(s.id),
                    count = math.floor(tonumber(s.count) or 0),
                    durability = s.durability,
                    meta = cloneMeta(s.meta),
                }
            end
        end
    end

    local c = {
        id = containerId,
        capacity = capacity,
        slots = slots,
        ownerActorId = opts.ownerActorId and Session.NormalizeActorId(opts.ownerActorId) or
        (saved and saved.ownerActorId) or nil,
        entityId = opts.entityId or (saved and saved.entityId) or nil,
        accessAction = opts.accessAction or (saved and saved.accessAction) or "operate",
        public = opts.public == true or (saved and saved.public == true) or false,
        range = tonumber(opts.range) or (saved and tonumber(saved.range)) or 6.0,
        viewers = {},
    }
    Containers._containers[containerId] = c
    return c
end

function Containers.Watch(containerId, callback)
    if not Session.IsClient() then
        local c = Containers.Get(containerId)
        local snap = c and buildSnapshot(c) or nil
        if type(callback) == "function" then callback(snap ~= nil, snap) end
        return snap ~= nil
    end
    if not Containers._channel then
        if type(callback) == "function" then callback(false, "no channel") end
        return false
    end
    Containers._channel.RequestServer("watch", { id = containerId, watch = true }, function(err, res)
        if not err and type(res) == "table" and res.ok and type(res.snapshot) == "table" then
            local snap = normalizeSnapshot(res.snapshot)
            Containers._clientCache[containerId] = snap
            Session.Dispatch("game.container.changed", snap, false)
            if type(callback) == "function" then callback(true, snap) end
            return
        end
        if type(callback) == "function" then callback(false, err or (res and res.error) or "watch failed") end
    end)
    return true
end

function Containers.Unwatch(containerId)
    if Session.IsClient() and Containers._channel and containerId then
        Containers._clientCache[containerId] = nil
        Containers._channel.RequestServer("watch", { id = containerId, watch = false }, nil)
    end
end

function Containers.Get(containerId)
    if Session.IsClient() then
        return Containers._clientCache[containerId]
    end
    return Containers._containers[containerId]
end

--- IDs of containers currently loaded in memory (authoritative side only).
--- Lets sibling systems lazily adopt per-container persisted state (e.g.
--- Crafting's co-located queues) once a container has been opened.
function Containers.LoadedIds()
    local ids = {}
    if Session.IsClient() then return ids end
    for id in pairs(Containers._containers or {}) do
        ids[#ids + 1] = id
    end
    return ids
end

function Containers.GetCapacity(containerId)
    local c = Containers.Get(containerId)
    return c and c.capacity or 0
end

function Containers.GetSlots(containerId)
    local c = Containers.Get(containerId)
    if not c then return {} end
    local out = {}
    for i = 1, c.capacity do
        out[i] = c.slots[i] or c.slots[tostring(i)]
    end
    return out
end

function Containers.GetSlot(containerId, index)
    local c = Containers.Get(containerId)
    if not c then return nil end
    return c.slots[index] or c.slots[tostring(index)]
end

function Containers.Count(containerId, itemId)
    local key = normalizeItemId(itemId)
    local c = Containers.Get(containerId)
    if not key or not c then return 0 end
    local total = 0
    for i = 1, c.capacity do
        local s = c.slots[i] or c.slots[tostring(i)]
        if s and s.id == key then
            total = total + s.count
        end
    end
    return total
end

function Containers.CountByTag(containerId, tag)
    local c = Containers.Get(containerId)
    if not c or type(tag) ~= "string" then return 0 end
    local total = 0
    for i = 1, c.capacity do
        local s = c.slots[i] or c.slots[tostring(i)]
        if s and Items.HasTag(s.id, tag) then
            total = total + s.count
        end
    end
    return total
end

function Containers.Has(containerId, itemId, amount)
    return Containers.Count(containerId, itemId) >= (tonumber(amount) or 1)
end

--- Deep-copies all slots of a container for exact rollback.
function Containers.SnapshotSlots(containerId)
    local c = Containers._containers[containerId]
    if not c then return nil end
    local snap = {}
    for i = 1, c.capacity do
        if c.slots[i] then
            snap[i] = cloneSlot(c.slots[i])
        end
    end
    return snap
end

--- Publish a staged change only after all related state (including queues) is committed.
function Containers.Publish(containerId)
    if not Session.IsAuthoritative() then return false end
    local c = Containers._containers[containerId]
    if not c then return false end
    persistContainer(c)
    notifyContainer(c)
    return true
end

--- Restores a slot snapshot without discarding container metadata.
function Containers.RestoreSlots(containerId, snap, notify)
    if not Session.IsAuthoritative() then return false end
    local c = Containers._containers[containerId]
    if not c or type(snap) ~= "table" then return false end
    c.slots = {}
    for i = 1, c.capacity do
        if snap[i] then
            c.slots[i] = cloneSlot(snap[i])
        end
    end
    if notify ~= false then
        persistContainer(c)
        notifyContainer(c)
    end
    return true
end

--- Plans a multi-requirement removal against exact per-slot virtual remaining counts
--- without double-counting slots with overlapping tags.
--- @param containerId string
--- @param requirements table array of { id = string?, tag = string?, count = number }
--- @return boolean ok, table|string planOrError
function Containers.PlanRemoval(containerId, requirements)
    local c = Containers.Get(containerId)
    if not c then return false, "container not found" end

    -- Each row owns slices of compatible slots. If a later requirement needs
    -- a reserved stack, recursively move the earlier allocation to an alternative.
    local rows, free = {}, {}
    for i, slot in pairs(c.slots) do free[i] = slot.count end
    local function reserve(row, amount, seen)
        for _, i in ipairs(row.matches) do
            if not seen[i] then
                seen[i] = true
                local take = math.min(amount, free[i])
                if take == 0 then
                    for _, other in ipairs(rows) do
                        local held = other.used[i] or 0
                        if held > 0 then
                            take = reserve(other, math.min(amount, held), seen)
                            if take > 0 then
                                other.used[i] = held - take
                                free[i] = free[i] + take
                                break
                            end
                        end
                    end
                end
                if take > 0 then
                    free[i] = free[i] - take
                    row.used[i] = (row.used[i] or 0) + take
                    return take
                end
            end
        end
        return 0
    end

    for _, req in ipairs(requirements or {}) do
        local need = tonumber(req.count or 1)
        if not need or need < 1 or need % 1 ~= 0 then return false, "invalid requirement count" end
        local id, tag = normalizeItemId(req.id), normalizeItemId(req.tag)
        if not id and not tag then return false, "invalid requirement" end
        local row = { matches = {}, used = {} }
        for i = c.capacity, 1, -1 do
            local slot = c.slots[i]
            if slot and (slot.id == id or (tag and Items.HasTag(slot.id, tag))) then
                row.matches[#row.matches + 1] = i
            end
        end
        while need > 0 do
            local taken = reserve(row, need, {})
            if taken == 0 then return false, "missing " .. (id or ("tag:" .. tag)) end
            need = need - taken
        end
        rows[#rows + 1] = row
    end

    local plan = {}
    for _, row in ipairs(rows) do
        for _, i in ipairs(row.matches) do
            if (row.used[i] or 0) > 0 then
                local item = cloneSlot(c.slots[i])
                if item == nil then error("Item undefined", 2) end
                item.count = row.used[i]
                plan[#plan + 1] = { index = i, take = item.count, item = item }
            end
        end
    end
    return true, plan
end

--- Executes a pre-validated removal plan atomically and returns the exact removed items.
function Containers.CommitPlan(containerId, plan, opts)
    if not Session.IsAuthoritative() then return false, "not authoritative" end
    local c = Containers._containers[containerId]
    if not c then return false, "container not found" end
    opts = opts or {}

    -- Decision hooks can change slots after planning. Validate every slice,
    -- including repeated draws from the same slot, before touching live state.
    local totals = {}
    for i = 1, #plan do
        local step = plan[i]
        local item = step.item
        if type(step.take) ~= "number" or step.take <= 0 or step.take % 1 ~= 0 or not item
            or not canStackTogether(c.slots[step.index], item.id, item.durability, item.meta) then
            return false, "plan stale"
        end
        totals[step.index] = (totals[step.index] or 0) + step.take
        if totals[step.index] > c.slots[step.index].count then return false, "plan stale" end
    end

    local removed = {}
    for i = 1, #plan do
        local step = plan[i]
        local s = c.slots[step.index]
        removed[#removed + 1] = {
            id = s.id,
            count = step.take,
            durability = s.durability,
            meta = cloneMeta(s.meta),
        }
        s.count = s.count - step.take
        if s.count <= 0 then
            c.slots[step.index] = nil
        end
    end

    if opts.silent ~= true then
        persistContainer(c)
        notifyContainer(c)
    end
    return true, removed
end

local function insertIntoSlotArray(slots, capacity, itemId, qty, durability, meta)
    local maxStack = getMaxStack(itemId)
    local remaining = qty

    for i = 1, capacity do
        if remaining <= 0 then break end
        local s = slots[i]
        if s and canStackTogether(s, itemId, durability, meta) and s.count < maxStack then
            local space = maxStack - s.count
            local take = math.min(space, remaining)
            s.count = s.count + take
            remaining = remaining - take
        end
    end

    for i = 1, capacity do
        if remaining <= 0 then break end
        if slots[i] == nil then
            local take = math.min(maxStack, remaining)
            slots[i] = {
                id = itemId,
                count = take,
                durability = durability,
                meta = cloneMeta(meta),
            }
            remaining = remaining - take
        end
    end

    return qty - remaining, remaining
end

--- Atomically inserts a list of exact item slices (preserving durability & meta).
--- Either ALL items fit and are committed, or NO slots are modified (no intermediate events).
function Containers.AddExact(containerId, itemsList, opts)
    if not Session.IsAuthoritative() then return false, "not authoritative" end
    local c = Containers.Open(containerId)
    opts = opts or {}

    -- Stage onto a clone first so overflow never mutates live state or emits intermediate notifications
    local staged = {}
    for i = 1, c.capacity do
        if c.slots[i] then staged[i] = cloneSlot(c.slots[i]) end
    end

    for i = 1, #(itemsList or {}) do
        local entry = itemsList[i]
        local key = normalizeItemId(entry.id)
        local qty = tonumber(entry.count)
        if not key or not qty or qty <= 0 or qty % 1 ~= 0 then return false, "invalid item" end
        local def = Items.Get(key)
        local dur = entry.durability ~= nil and entry.durability or (def and def.maxDurability or nil)
        local _, overflow = insertIntoSlotArray(staged, c.capacity, key, qty, dur, entry.meta)
        if overflow > 0 then return false, "container full" end
    end

    c.slots = staged
    if opts.silent ~= true then
        persistContainer(c)
        notifyContainer(c)
    end
    return true
end

--- Wear the first owned instance, matching equipment's item-ID semantics.
function Containers.WearTool(containerId, itemId, silent)
    if not Session.IsAuthoritative() then return false, "not authoritative" end
    local c = Containers.Get(containerId)
    if not c then return false, "container not found" end
    for i = 1, c.capacity do
        local slot = c.slots[i]
        if slot and slot.id == itemId then
            if not slot.durability then return true end
            if slot.count ~= 1 then return false, "durable tools must be unstacked" end
            slot.durability = slot.durability - 1
            if slot.durability <= 0 then c.slots[i] = nil end
            if not silent then Containers.Publish(containerId) end
            return true
        end
    end
    return false, "tool not owned"
end

--- Adds items to a container, stacking onto compatible slots first.
--- Returns (addedCount, overflowCount).
function Containers.Add(containerId, itemId, amount, opts)
    if not Session.IsAuthoritative() then return 0, tonumber(amount) or 0 end
    local key = normalizeItemId(itemId)
    local qty = math.floor(tonumber(amount) or 0)
    if not key or qty <= 0 then return 0, 0 end

    local c = Containers.Open(containerId)
    opts = opts or {}
    local def = Items.Get(key)
    local durability = opts.durability ~= nil and opts.durability or (def and def.maxDurability or nil)
    local added, remaining = insertIntoSlotArray(c.slots, c.capacity, key, qty, durability, opts.meta)
    if added > 0 and opts.silent ~= true then
        persistContainer(c)
        notifyContainer(c)
    end
    return added, remaining
end

--- Atomically removes `amount` of `itemId` using PlanRemoval + CommitPlan.
function Containers.Remove(containerId, itemId, amount)
    if not Session.IsAuthoritative() then return false, "not authoritative" end
    local key = normalizeItemId(itemId)
    local qty = math.floor(tonumber(amount) or 0)
    if not key or qty <= 0 then return false, "invalid amount" end

    Containers.Open(containerId)
    local ok, planOrErr = Containers.PlanRemoval(containerId, { { id = key, count = qty } })
    if not ok then return false, planOrErr end
    return Containers.CommitPlan(containerId, planOrErr)
end

--- Atomically removes `amount` of any items matching `tag` using PlanRemoval + CommitPlan.
function Containers.RemoveByTag(containerId, tag, amount)
    if not Session.IsAuthoritative() then return false, "not authoritative" end
    local qty = math.floor(tonumber(amount) or 0)
    if type(tag) ~= "string" or qty <= 0 then return false, "invalid args" end

    Containers.Open(containerId)
    local ok, planOrErr = Containers.PlanRemoval(containerId, { { tag = tag, count = qty } })
    if not ok then return false, planOrErr end
    return Containers.CommitPlan(containerId, planOrErr)
end

--- Atomic slot-to-slot move, merge, split, or swap between any two existing containers.
function Containers.MoveSlot(fromId, fromIndex, toId, toIndex, amount, actorId)
    if Session.IsClient() then
        if Containers._channel then
            Containers._channel.RequestServer("move_slot", {
                fromId = fromId,
                fromIndex = fromIndex,
                toId = toId,
                toIndex = toIndex,
                amount = amount,
            })
            return true
        end
        return false, "no channel"
    end

    local src = Containers._containers[fromId]
    local dst = Containers._containers[toId]
    if not src or not dst then
        return false, "container not found"
    end
    local okSrc, errSrc = checkAccess(src, actorId)
    if not okSrc then return false, errSrc end
    local okDst, errDst = checkAccess(dst, actorId)
    if not okDst then return false, errDst end

    if type(fromIndex) ~= "number" or fromIndex % 1 ~= 0
        or fromIndex < 1 or fromIndex > src.capacity then
        return false, "slot out of bounds"
    end

    local srcSlot = src.slots[fromIndex]
    if not srcSlot or srcSlot.count <= 0 then
        return false, "source slot empty"
    end

    -- A nil destination means "put this stack wherever it fits". The authority
    -- resolves it here: clients must never send a slot index computed from a
    -- possibly stale cache, because an index that is now occupied would turn
    -- the move into a swap.
    if toIndex == nil then
        toIndex = Containers.FindInsertSlot(toId, srcSlot)
        if not toIndex then return false, "destination full" end
    elseif type(toIndex) ~= "number" or toIndex % 1 ~= 0
        or toIndex < 1 or toIndex > dst.capacity then
        return false, "slot out of bounds"
    end
    if fromId == toId and fromIndex == toIndex then
        return true
    end

    local moveCount = amount and math.min(srcSlot.count, math.floor(tonumber(amount) or 0)) or srcSlot.count
    if moveCount <= 0 then return false, "invalid amount" end

    local dstSlot = dst.slots[toIndex]
    if dstSlot == nil then
        dst.slots[toIndex] = {
            id = srcSlot.id,
            count = moveCount,
            durability = srcSlot.durability,
            meta = cloneMeta(srcSlot.meta),
        }
        srcSlot.count = srcSlot.count - moveCount
        if srcSlot.count <= 0 then src.slots[fromIndex] = nil end
    elseif canStackTogether(dstSlot, srcSlot.id, srcSlot.durability, srcSlot.meta) then
        local space = getMaxStack(srcSlot.id) - dstSlot.count
        if space <= 0 then return false, "destination stack full" end
        local take = math.min(space, moveCount)
        dstSlot.count = dstSlot.count + take
        srcSlot.count = srcSlot.count - take
        if srcSlot.count <= 0 then src.slots[fromIndex] = nil end
    elseif moveCount == srcSlot.count then
        src.slots[fromIndex] = dstSlot
        dst.slots[toIndex] = srcSlot
    else
        return false, "cannot split into occupied slot"
    end

    persistContainer(src)
    notifyContainer(src)
    if dst ~= src then
        persistContainer(dst)
        notifyContainer(dst)
    end
    return true
end

--- Atomic cross-container transfer by item ID preserving exact durability and metadata.
--- Validates capacity before publishing any state change.
--- opts.trusted skips generic container access checks for authority-only moves
--- (e.g. gifting between two actors' private inventories); actorId still
--- identifies the initiator to before_transfer hooks. Client-driven moves
--- must not pass trusted.
function Containers.Transfer(fromId, toId, itemId, amount, actorId, opts)
    if not Session.IsAuthoritative() then return false, "not authoritative" end
    local key = normalizeItemId(itemId)
    local qty = math.floor(tonumber(amount) or 0)
    if not key or qty <= 0 then return false, "invalid amount" end

    local src = Containers._containers[fromId]
    local dst = Containers._containers[toId]
    if not src or not dst then return false, "container not found" end

    if not (opts and opts.trusted) then
        local okSrc, errSrc = checkAccess(src, actorId)
        if not okSrc then return false, errSrc end
        local okDst, errDst = checkAccess(dst, actorId)
        if not okDst then return false, errDst end
    end

    local planOk, planOrErr = Containers.PlanRemoval(fromId, { { id = key, count = qty } })
    if not planOk then return false, planOrErr end

    local ctx = {
        fromId = fromId,
        toId = toId,
        itemId = key,
        amount = qty,
        actorId = actorId,
    }
    if not Session.Dispatch("game.container.before_transfer", ctx, true) then
        return false, ctx.reason or "cancelled"
    end

    local srcBackup = Containers.SnapshotSlots(fromId)
    local committed, removedSlices = Containers.CommitPlan(fromId, planOrErr, { silent = true })
    if not committed then return false, removedSlices end
    local addOk, addErr = Containers.AddExact(toId, removedSlices, { silent = true })
    if not addOk then
        Containers.RestoreSlots(fromId, srcBackup, false)
        return false, addErr or "destination full"
    end

    persistContainer(src)
    notifyContainer(src)
    if dst ~= src then
        persistContainer(dst)
        notifyContainer(dst)
    end
    Session.Dispatch("game.container.transferred", ctx, false)
    return true
end

return Containers
