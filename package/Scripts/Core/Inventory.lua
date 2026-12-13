--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Core/Inventory.lua
-- Actor inventory & equipment built directly on Core.Containers, Core.Items, and Core.Stats.
-- Single source of truth (replaces the old Inventory + InventorySystem split).

local Session = require("Core.Session")
local Items = require("Core.Items")
local Containers = require("Core.Containers")
local Stats = require("Core.Stats")

local Inventory = {
    _equipFallback = {},
    _clientEquip = {},
    _channel = nil,
    _initialized = false,
    DEFAULT_CAPACITY = 27,
}

local SECTION_EQUIP = "equipment"
local CHANNEL_NAME = "lr:inventory"

local function resolveActor(actorId)
    return Session.NormalizeActorId(actorId)
end

function Inventory.GetContainerId(actorId)
    return "inv:" .. resolveActor(actorId)
end

local function readEquip(actorId)
    local actor = resolveActor(actorId)
    if Session.IsClient() then
        return Inventory._clientEquip[actor] or {}
    end
    if PlayerData and PlayerData.Get then
        local eq = PlayerData.Get(actor, SECTION_EQUIP)
        if type(eq) == "table" then return eq end
        return {}
    end
    Inventory._equipFallback[actor] = Inventory._equipFallback[actor] or {}
    return Inventory._equipFallback[actor]
end

local function writeEquip(actorId, eq)
    local actor = resolveActor(actorId)
    if PlayerData and PlayerData.Set then
        PlayerData.Set(actor, SECTION_EQUIP, eq)
    else
        Inventory._equipFallback[actor] = eq
    end
end

local function syncEquip(actorId)
    local actor = resolveActor(actorId)
    local eq = readEquip(actor)
    Session.Dispatch("game.inventory.equipment_changed", {
        actorId = actor,
        equipment = eq,
    }, false)
    if Inventory._channel and Session.IsServer() then
        local peer = Session.GetPeerForActor(actor)
        if peer then
            Inventory._channel:Emit(peer, "equip_sync", {
                actorId = actor,
                equipment = eq,
            })
        end
    end
end

function Inventory.Init(opts)
    if Inventory._initialized then return Inventory end
    opts = opts or {}
    Inventory._initialized = true

    Stats.Init()
    Containers.Init()
    if opts.registerDefaults ~= false then
        Items.RegisterDefaults()
    end

    Inventory._channel = Session.OpenChannel(CHANNEL_NAME, "core_inventory")
    if Inventory._channel then
        if Session.IsClient() then
            Inventory._channel:On("equip_sync", function(payload)
                if type(payload) ~= "table" or type(payload.actorId) ~= "string" then return end
                local actor = resolveActor(payload.actorId)
                Inventory._clientEquip[actor] = payload.equipment or {}
                Session.Dispatch("game.inventory.equipment_changed", {
                    actorId = actor,
                    equipment = Inventory._clientEquip[actor],
                }, false)
            end)
        elseif Session.IsServer() then
            Inventory._channel:Handle("equip", function(req, peerId)
                local actor = Session.GetSenderActorId(peerId)
                if not actor or type(req) ~= "table" then return { ok = false, error = "invalid" } end
                local ok, err = Inventory.Equip(actor, req.slot, req.itemId)
                return { ok = ok, error = err }
            end)
            Inventory._channel:Handle("unequip", function(req, peerId)
                local actor = Session.GetSenderActorId(peerId)
                if not actor or type(req) ~= "table" then return { ok = false, error = "invalid" } end
                local ok, err = Inventory.Unequip(actor, req.slot)
                return { ok = ok, error = err }
            end)
            Inventory._channel:Handle("use", function(req, peerId)
                local actor = Session.GetSenderActorId(peerId)
                if not actor or type(req) ~= "table" then return { ok = false, error = "invalid" } end
                local ok, err = Inventory.UseItem(actor, req.itemId, req.ctx)
                return { ok = ok, error = err }
            end)
        end
    end

    -- Ensure local actor container exists in standalone
    if Session.IsStandalone() then
        local actor = opts.actorId or Session.GetLocalActorId()
        Containers.Open(Inventory.GetContainerId(actor), {
            capacity = opts.capacity or Inventory.DEFAULT_CAPACITY,
            ownerActorId = actor,
        })
        Stats.EnsureDefaults(actor, opts.defaultStats or { hp = 100, max_hp = 100, armor = 0, build_speed = 100 })
        if opts.starterGear ~= false then
            local meta = PlayerData and PlayerData.Get and PlayerData.Get(actor, "starter_gear")
            if not (type(meta) == "table" and meta.granted) and Inventory.Count(actor, "suit_lunar") == 0 then
                Inventory.Add(actor, "suit_lunar", 1)
                Inventory.Add(actor, "tool_plasma_wrench", 1)
                if PlayerData and PlayerData.Set then
                    PlayerData.Set(actor, "starter_gear", { granted = true })
                end
            end
        end
    end

    return Inventory
end

function Inventory.Shutdown()
    if Inventory._channel and Inventory._channel.Off then
        Inventory._channel:Off()
    end
    Inventory._channel = nil
    Inventory._clientEquip = {}
    Inventory._initialized = false
end

function Inventory.EnsureActor(actorId, capacity)
    local actor = resolveActor(actorId)
    return Containers.Open(Inventory.GetContainerId(actor), {
        capacity = capacity or Inventory.DEFAULT_CAPACITY,
        ownerActorId = actor,
    })
end

function Inventory.GetSlots(actorId)
    Inventory.EnsureActor(actorId)
    return Containers.GetSlots(Inventory.GetContainerId(actorId))
end

function Inventory.Add(actorId, itemId, amount, opts)
    Inventory.EnsureActor(actorId)
    return Containers.Add(Inventory.GetContainerId(actorId), itemId, amount, opts)
end

function Inventory.Remove(actorId, itemId, amount)
    Inventory.EnsureActor(actorId)
    return Containers.Remove(Inventory.GetContainerId(actorId), itemId, amount)
end

function Inventory.Count(actorId, itemId)
    Inventory.EnsureActor(actorId)
    return Containers.Count(Inventory.GetContainerId(actorId), itemId)
end

function Inventory.Has(actorId, itemId, amount)
    Inventory.EnsureActor(actorId)
    return Containers.Has(Inventory.GetContainerId(actorId), itemId, amount)
end

function Inventory.GetAll(actorId)
    local slots = Inventory.GetSlots(actorId)
    local totals = {}
    for _, s in pairs(slots) do
        if s and s.id and (s.count or 0) > 0 then
            totals[s.id] = (totals[s.id] or 0) + s.count
        end
    end
    return totals
end

function Inventory.Transfer(fromActor, toActor, itemId, amount)
    Inventory.EnsureActor(fromActor)
    Inventory.EnsureActor(toActor)
    return Containers.Transfer(
        Inventory.GetContainerId(fromActor),
        Inventory.GetContainerId(toActor),
        itemId,
        amount,
        fromActor
    )
end

function Inventory.GetEquipment(actorId)
    return readEquip(actorId)
end

function Inventory.GetEquipped(actorId, slot)
    if type(slot) ~= "string" then return nil end
    local eq = readEquip(actorId)
    return eq[slot:lower()]
end

function Inventory.Equip(actorId, slot, itemId)
    local actor = resolveActor(actorId)
    local slotKey = type(slot) == "string" and slot:lower() or nil
    if not slotKey or slotKey == "" then return false, "invalid slot" end

    if Session.IsClient() then
        if Inventory._channel then
            Inventory._channel:Request("equip", { slot = slotKey, itemId = itemId })
            return true
        end
        return false, "no channel"
    end

    local def = Items.Get(itemId)
    if def and def.equipSlot and def.equipSlot ~= slotKey then
        return false, "item cannot be equipped in slot " .. slotKey
    end
    if not Inventory.Has(actor, itemId, 1) then
        return false, "item not owned"
    end

    local eq = readEquip(actor)
    local sourceKey = "equip:" .. slotKey
    Stats.RemoveSource(actor, sourceKey)
    eq[slotKey] = def and def.id or itemId:lower()
    writeEquip(actor, eq)

    if def and type(def.stats) == "table" then
        for statName, delta in pairs(def.stats) do
            Stats.SetModifier(actor, sourceKey, statName, delta)
        end
    end
    syncEquip(actor)
    return true
end

function Inventory.Unequip(actorId, slot)
    local actor = resolveActor(actorId)
    local slotKey = type(slot) == "string" and slot:lower() or nil
    if not slotKey then return false end

    if Session.IsClient() then
        if Inventory._channel then
            Inventory._channel:Request("unequip", { slot = slotKey })
            return true
        end
        return false, "no channel"
    end

    local eq = readEquip(actor)
    if not eq[slotKey] then return false end
    eq[slotKey] = nil
    writeEquip(actor, eq)
    Stats.RemoveSource(actor, "equip:" .. slotKey)
    syncEquip(actor)
    return true
end

function Inventory.UseItem(actorId, itemId, ctx)
    local actor = resolveActor(actorId)
    if Session.IsClient() then
        if Inventory._channel then
            Inventory._channel:Request("use", { itemId = itemId, ctx = ctx })
            return true
        end
        return false, "no channel"
    end

    local def = Items.Get(itemId)
    if not def then return false, "unknown item" end
    if not Inventory.Has(actor, def.id, 1) then return false, "item not owned" end

    if def.equipSlot then
        return Inventory.Equip(actor, def.equipSlot, def.id)
    end
    if type(def.onUse) == "function" then
        local ok, err = def.onUse(actor, def, ctx or {})
        if ok == false then return false, err end
        Session.Dispatch("game.inventory.item_used", { actorId = actor, itemId = def.id }, false)
        return true
    end
    return false, "item is not usable"
end

return Inventory
