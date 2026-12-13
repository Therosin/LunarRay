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
-- with the exact same abstraction, Access control, persistence, and multi-viewer Net.Channel sync.

local Session = require("Core.Session")
local Items = require("Core.Items")

local Containers = {
    _containers = {},   -- [containerId] = { id, capacity, slots = {}, ownerActorId?, entityId?, accessAction?, viewers = {} }
    _clientCache = {},  -- [containerId] = { id, capacity, slots = {} }
    _channel = nil,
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
    for k, v in pairs(meta) do copy[k] = v end
    return copy
end

local function metaEqual(a, b)
    if a == b then return true end
    if type(a) ~= "table" or type(b) ~= "table" then return false end
    for k, v in pairs(a) do if b[k] ~= v then return false end end
    for k, v in pairs(b) do if a[k] ~= v then return false end end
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
    local storeKey = "container:" .. c.id
    PlayerData.Set(storeKey, SECTION, {
        capacity = c.capacity,
        slots = c.slots,
        ownerActorId = c.ownerActorId,
        entityId = c.entityId,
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
            slots[i] = {
                id = s.id,
                count = s.count,
                durability = s.durability,
                meta = cloneMeta(s.meta),
            }
        end
    end
    return {
        id = c.id,
        capacity = c.capacity,
        entityId = c.entityId,
        slots = slots,
    }
end

local function notifyContainer(c)
    local snap = buildSnapshot(c)
    Session.Dispatch("game.container.changed", snap, false)
    if Containers._channel and Session.IsServer() then
        local sent = {}
        if c.ownerActorId then
            local peer = Session.GetPeerForActor(c.ownerActorId)
            if peer then
                sent[peer] = true
                Containers._channel:Emit(peer, "sync", snap)
            end
        end
        for peerId in pairs(c.viewers) do
            if not sent[peerId] then
                Containers._channel:Emit(peerId, "sync", snap)
            end
        end
    end
end

local function checkAccess(c, actorId)
    if not c or not actorId then return true end
    if c.ownerActorId and Session.NormalizeActorId(c.ownerActorId) == Session.NormalizeActorId(actorId) then
        return true
    end
    if c.entityId and Access and Access.Can then
        return Access.Can(actorId, c.entityId, c.accessAction or "container") == true
    end
    return true
end

function Containers.Init()
    if Containers._initialized then return Containers end
    Containers._initialized = true
    Containers._channel = Session.OpenChannel(CHANNEL_NAME, "core_containers")
    if Containers._channel then
        if Session.IsClient() then
            Containers._channel:On("sync", function(payload)
                if type(payload) ~= "table" or type(payload.id) ~= "string" then return end
                Containers._clientCache[payload.id] = payload
                Session.Dispatch("game.container.changed", payload, false)
            end)
        elseif Session.IsServer() then
            Containers._channel:Handle("move_slot", function(req, peerId)
                local actor = Session.GetSenderActorId(peerId)
                if not actor or type(req) ~= "table" then return { ok = false, error = "invalid request" } end
                local ok, err = Containers.MoveSlot(req.fromId, req.fromIndex, req.toId, req.toIndex, req.amount, actor)
                return { ok = ok, error = err }
            end)
            Containers._channel:Handle("watch", function(req, peerId)
                local actor = Session.GetSenderActorId(peerId)
                if not actor or type(req) ~= "table" or type(req.id) ~= "string" then
                    return { ok = false, error = "invalid request" }
                end
                local c = Containers._containers[req.id]
                if not c then return { ok = false, error = "container not found" } end
                if not checkAccess(c, actor) then return { ok = false, error = "access denied" } end
                if req.watch == false then
                    c.viewers[peerId] = nil
                    return { ok = true }
                end
                c.viewers[peerId] = true
                return { ok = true, snapshot = buildSnapshot(c) }
            end)
        end
    end
    return Containers
end

function Containers.Shutdown()
    if Containers._channel and Containers._channel.Off then
        Containers._channel:Off()
    end
    Containers._channel = nil
    Containers._containers = {}
    Containers._clientCache = {}
    Containers._initialized = false
end

--- Opens or creates a container by ID.
--- @param containerId string
--- @param opts table? { capacity?, ownerActorId?, entityId?, accessAction? }
function Containers.Open(containerId, opts)
    assert(type(containerId) == "string" and containerId ~= "", "containerId required")
    opts = opts or {}
    local existing = Containers._containers[containerId]
    if existing then
        if opts.ownerActorId then existing.ownerActorId = Session.NormalizeActorId(opts.ownerActorId) end
        if opts.entityId then existing.entityId = opts.entityId end
        return existing
    end

    local saved = loadPersistedContainer(containerId)
    local capacity = math.max(1, tonumber(opts.capacity) or (saved and tonumber(saved.capacity)) or 27)
    local slots = {}
    if saved and type(saved.slots) == "table" then
        for i = 1, capacity do
            local s = saved.slots[i] or saved.slots[tostring(i)]
            if type(s) == "table" and type(s.id) == "string" and (tonumber(s.count) or 0) > 0 then
                slots[i] = {
                    id = normalizeItemId(s.id),
                    count = math.floor(tonumber(s.count)),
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
        ownerActorId = opts.ownerActorId and Session.NormalizeActorId(opts.ownerActorId) or (saved and saved.ownerActorId) or nil,
        entityId = opts.entityId or (saved and saved.entityId) or nil,
        accessAction = opts.accessAction or "container",
        viewers = {},
    }
    Containers._containers[containerId] = c
    return c
end

function Containers.Get(containerId)
    if Session.IsClient() then
        return Containers._clientCache[containerId]
    end
    return Containers._containers[containerId]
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
        out[i] = c.slots[i]
    end
    return out
end

function Containers.GetSlot(containerId, index)
    local c = Containers.Get(containerId)
    if not c then return nil end
    return c.slots[index]
end

function Containers.Count(containerId, itemId)
    local key = normalizeItemId(itemId)
    local c = Containers.Get(containerId)
    if not key or not c then return 0 end
    local total = 0
    for i = 1, c.capacity do
        local s = c.slots[i]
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
        local s = c.slots[i]
        if s and Items.HasTag(s.id, tag) then
            total = total + s.count
        end
    end
    return total
end

function Containers.Has(containerId, itemId, amount)
    return Containers.Count(containerId, itemId) >= (tonumber(amount) or 1)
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
    local maxStack = getMaxStack(key)
    local def = Items.Get(key)
    local durability = opts.durability ~= nil and opts.durability or (def and def.maxDurability or nil)
    local meta = cloneMeta(opts.meta)
    local remaining = qty

    -- Pass 1: top up existing compatible stacks
    for i = 1, c.capacity do
        if remaining <= 0 then break end
        local s = c.slots[i]
        if s and canStackTogether(s, key, durability, meta) and s.count < maxStack then
            local space = maxStack - s.count
            local take = math.min(space, remaining)
            s.count = s.count + take
            remaining = remaining - take
        end
    end

    -- Pass 2: fill empty slots
    for i = 1, c.capacity do
        if remaining <= 0 then break end
        if c.slots[i] == nil then
            local take = math.min(maxStack, remaining)
            c.slots[i] = {
                id = key,
                count = take,
                durability = durability,
                meta = cloneMeta(meta),
            }
            remaining = remaining - take
        end
    end

    local added = qty - remaining
    if added > 0 then
        persistContainer(c)
        notifyContainer(c)
    end
    return added, remaining
end

--- Atomically removes `amount` of `itemId`. Fails with false if insufficient quantity.
function Containers.Remove(containerId, itemId, amount)
    if not Session.IsAuthoritative() then return false, "not authoritative" end
    local key = normalizeItemId(itemId)
    local qty = math.floor(tonumber(amount) or 0)
    if not key or qty <= 0 then return false, "invalid amount" end

    local c = Containers.Open(containerId)
    if Containers.Count(containerId, key) < qty then
        return false, "insufficient items"
    end

    local remaining = qty
    for i = c.capacity, 1, -1 do
        if remaining <= 0 then break end
        local s = c.slots[i]
        if s and s.id == key then
            local take = math.min(s.count, remaining)
            s.count = s.count - take
            remaining = remaining - take
            if s.count <= 0 then
                c.slots[i] = nil
            end
        end
    end

    persistContainer(c)
    notifyContainer(c)
    return true
end

--- Atomically removes `amount` of any items matching `tag`.
function Containers.RemoveByTag(containerId, tag, amount)
    if not Session.IsAuthoritative() then return false, "not authoritative" end
    local qty = math.floor(tonumber(amount) or 0)
    if type(tag) ~= "string" or qty <= 0 then return false, "invalid args" end

    local c = Containers.Open(containerId)
    if Containers.CountByTag(containerId, tag) < qty then
        return false, "insufficient tagged items"
    end

    local remaining = qty
    for i = c.capacity, 1, -1 do
        if remaining <= 0 then break end
        local s = c.slots[i]
        if s and Items.HasTag(s.id, tag) then
            local take = math.min(s.count, remaining)
            s.count = s.count - take
            remaining = remaining - take
            if s.count <= 0 then
                c.slots[i] = nil
            end
        end
    end

    persistContainer(c)
    notifyContainer(c)
    return true
end

--- Atomic slot-to-slot move, merge, split, or swap between any two containers (or within one).
function Containers.MoveSlot(fromId, fromIndex, toId, toIndex, amount, actorId)
    if Session.IsClient() then
        if Containers._channel then
            Containers._channel:Request("move_slot", {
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

    local src = Containers.Open(fromId)
    local dst = Containers.Open(toId)
    if not checkAccess(src, actorId) or not checkAccess(dst, actorId) then
        return false, "access denied"
    end
    if fromIndex < 1 or fromIndex > src.capacity or toIndex < 1 or toIndex > dst.capacity then
        return false, "slot out of bounds"
    end
    if fromId == toId and fromIndex == toIndex then
        return true
    end

    local srcSlot = src.slots[fromIndex]
    if not srcSlot or srcSlot.count <= 0 then
        return false, "source slot empty"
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
        -- Full slot swap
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

--- Atomic cross-container transfer by item ID with cancellable before_transfer hook.
function Containers.Transfer(fromId, toId, itemId, amount, actorId)
    if not Session.IsAuthoritative() then return false, "not authoritative" end
    local key = normalizeItemId(itemId)
    local qty = math.floor(tonumber(amount) or 0)
    if not key or qty <= 0 then return false, "invalid amount" end

    local src = Containers.Open(fromId)
    local dst = Containers.Open(toId)
    if not checkAccess(src, actorId) or not checkAccess(dst, actorId) then
        return false, "access denied"
    end
    if Containers.Count(fromId, key) < qty then
        return false, "insufficient items"
    end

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

    -- Check capacity before mutating: attempt add and rollback if overflow
    local added, overflow = Containers.Add(toId, key, qty)
    if overflow > 0 then
        if added > 0 then
            Containers.Remove(toId, key, added)
        end
        return false, "destination full"
    end
    Containers.Remove(fromId, key, qty)
    Session.Dispatch("game.container.transferred", ctx, false)
    return true
end

return Containers
