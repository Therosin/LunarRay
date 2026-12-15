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
-- Enforces equipment ownership invariant, supports atomic HasAll/ConsumeAll for survival building,
-- migrates legacy actor "inventory" counts once, and syncs over Net.Channel in MP.

local Session = require("Core.Session")
local Items = require("Core.Items")
local Containers = require("Core.Containers")
local Stats = require("Core.Stats")
local Hotbar = require("Core.Hotbar")

local Inventory = {
    _equipFallback = {},
    _clientEquip = {},
    _channel = nil,
    _syncSub = nil,
    _containerSub = nil,
    _inputUnsubs = {},
    _hotbarOwned = false,
    _reconciling = {},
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
        return Inventory._clientEquip[actor:lower()] or {}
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
            Inventory._channel.Emit(peer, "equip_sync", {
                actorId = actor,
                equipment = eq,
            })
        end
    end
end

local function applyEquipStats(actor, slotKey, itemId)
    local sourceKey = "equip:" .. slotKey
    Stats.RemoveSource(actor, sourceKey)
    local def = Items.Get(itemId)
    if def and type(def.stats) == "table" then
        for statName, delta in pairs(def.stats) do
            Stats.SetModifier(actor, sourceKey, statName, delta)
        end
    end
end

--- Enforces the invariant that an actor can only keep equipped items they still own.
--- Unequips and removes stat modifiers for missing items, and optionally restores modifiers on load.
function Inventory.ReconcileEquipment(actorId, reapplyStats)
    if not Session.IsAuthoritative() then return false end
    local actor = resolveActor(actorId)
    if Inventory._reconciling[actor] then return false end
    Inventory._reconciling[actor] = true

    local ok, res = pcall(function()
        local eq = readEquip(actor)
        local changed = false
        for slotKey, itemId in pairs(eq) do
            if type(itemId) == "string" and itemId ~= "" then
                if Containers.Count(Inventory.GetContainerId(actor), itemId) <= 0 then
                    eq[slotKey] = nil
                    Stats.RemoveSource(actor, "equip:" .. slotKey)
                    changed = true
                elseif reapplyStats == true then
                    applyEquipStats(actor, slotKey, itemId)
                end
            end
        end
        if changed then
            writeEquip(actor, eq)
            syncEquip(actor)
        end
        return changed
    end)

    Inventory._reconciling[actor] = nil
    if not ok then error(res) end
    return res
end

-- Once a marker exists only the unclaimed remainder can be imported.
local pendingOverflow = {}
local function migrateLegacyInventory(actor)
    if not (PlayerData and PlayerData.Get and PlayerData.Has and PlayerData.Set) then return false end
    local marker = PlayerData.Get(actor, "inventory_migrated")
    local legacy
    if marker ~= nil then
        if type(marker) ~= "table" or type(marker.overflow) ~= "table" then return false end
        legacy = marker.overflow
    else
        if not PlayerData.Has(actor, "inventory") then return false end
        legacy = PlayerData.Get(actor, "inventory")
        if type(legacy) ~= "table" then legacy = {} end
    end

    local cid = Inventory.GetContainerId(actor)
    local migratedCount = 0
    local overflow = {}
    for itemId, count in pairs(legacy) do
        local qty = math.floor(tonumber(count) or 0)
        if type(itemId) == "string" and itemId ~= "" and qty > 0 then
            local added, rem = Containers.Add(cid, itemId, qty, { silent = true })
            migratedCount = migratedCount + added
            if rem > 0 then
                overflow[itemId] = rem
            end
        end
    end
    pendingOverflow[actor] = next(overflow) and true or nil
    if marker and migratedCount == 0 then return false end
    PlayerData.Set(actor, "inventory_migrated", {
        migrated = true,
        items = (marker and tonumber(marker.items) or 0) + migratedCount,
        overflow = next(overflow) and overflow or nil,
    })
    if migratedCount > 0 then Containers.Publish(cid) end
    return migratedCount > 0
end

function Inventory.GrantStarterGear(actorId)
    if not Session.IsAuthoritative() then return end
    local actor = resolveActor(actorId)
    if PlayerData and (PlayerData.Has(actor, "starter_gear") or PlayerData.Has(actor, "inventory_migrated")) then return end
    if Inventory.Count(actor, "suit_lunar") > 0 then return end
    local ok = Containers.AddExact(Inventory.GetContainerId(actor), {
        { id = "suit_lunar", count = 1 }, { id = "tool_plasma_wrench", count = 1 },
    })
    if ok and PlayerData then PlayerData.Set(actor, "starter_gear", { granted = true }) end
end

function Inventory.Init(opts)
    if Inventory._initialized then return Inventory end
    opts = opts or {}

    local isDedicated = Session.IsDedicated()
    local actor = opts.actorId or Session.GetLocalActorId()
    local HotbarSystem = not isDedicated and require("Core.HotbarSystem") or nil
    if HotbarSystem then
        -- Validate shared hotbar ownership before committing initialization state.
        HotbarSystem.ValidateActor(actor)
    end

    Inventory._initialized = true

    Stats.Init()
    Containers.Init()
    if opts.registerDefaults ~= false then
        Items.RegisterDefaults()
    end

    Inventory._channel = Session.OpenChannel(CHANNEL_NAME, "core_inventory")
    if Inventory._channel then
        if Session.IsClient() then
            Inventory._channel.On("equip_sync", function(_, payload)
                if type(payload) ~= "table" or type(payload.actorId) ~= "string" then return end
                local targetActor = resolveActor(payload.actorId)
                Inventory._clientEquip[targetActor:lower()] = payload.equipment or {}
                Session.Dispatch("game.inventory.equipment_changed", {
                    actorId = targetActor,
                    equipment = Inventory._clientEquip[targetActor:lower()],
                }, false)
            end)
        elseif Session.IsServer() then
            Inventory._channel.Handle("equip", function(peerId, req)
                local senderActor = Session.GetSenderActorId(peerId)
                if not senderActor or type(req) ~= "table" then return { ok = false, error = "invalid" } end
                local ok, err = Inventory.Equip(senderActor, req.slot, req.itemId)
                return { ok = ok == true, error = not ok and tostring(err) or nil }
            end)
            Inventory._channel.Handle("unequip", function(peerId, req)
                local senderActor = Session.GetSenderActorId(peerId)
                if not senderActor or type(req) ~= "table" then return { ok = false, error = "invalid" } end
                local ok, err = Inventory.Unequip(senderActor, req.slot)
                return { ok = ok == true, error = not ok and tostring(err) or nil }
            end)
            Inventory._channel.Handle("use", function(peerId, req)
                local senderActor = Session.GetSenderActorId(peerId)
                if not senderActor or type(req) ~= "table" then return { ok = false, error = "invalid" } end
                local ok, err = Inventory.UseItem(senderActor, req.itemId)
                return { ok = ok == true, error = not ok and tostring(err) or nil }
            end)
        end
    end

    if Session.IsServer() and not Inventory._syncSub then
        Inventory._syncSub = Session.On("game.session.client_sync", function(ctx)
            if ctx and ctx.peerId and ctx.actorId then
                local targetActor = resolveActor(ctx.actorId)
                Inventory.EnsureActor(targetActor)
                if Inventory._channel then
                    Inventory._channel.Emit(ctx.peerId, "equip_sync", {
                        actorId = targetActor,
                        equipment = readEquip(targetActor),
                    })
                end
            end
        end, "core_inventory")
    end

    if Session.IsAuthoritative() and not Inventory._containerSub then
        Inventory._containerSub = Session.On("game.container.changed", function(snap)
            if snap and type(snap.id) == "string" and snap.id:sub(1, 4) == "inv:" then
                local owner = snap.id:sub(5)
                Inventory.ReconcileEquipment(owner)
                if pendingOverflow[owner] then migrateLegacyInventory(owner) end
            end
        end, "core_inventory")
    end

    if Session.IsStandalone() then
        Inventory.EnsureActor(actor, opts.capacity)
        Stats.EnsureDefaults(actor, opts.defaultStats)
        if opts.starterGear ~= false then
            Inventory.GrantStarterGear(actor)
        end
    end

    if not isDedicated and HotbarSystem then
        HotbarSystem.Acquire("inventory", actor, Items.Get, opts.showHotbar ~= false)
        Inventory._hotbarOwned = true

        if Input and Input.RegisterPressAction and opts.bindInputs ~= false then
            local InventoryUI = require("GUI.Inventory")
            table.insert(Inventory._inputUnsubs, Input.RegisterPressAction("toggle_inventory", function()
                if InventoryUI.IsOpen() then
                    if Screen and Screen.IsTextInputActive and Screen.IsTextInputActive() then return false end
                    InventoryUI.Close()
                    return true
                end
                if Game and Game.IsPaused and Game.IsPaused() then return false end
                if Screen and Screen.IsTextInputActive and Screen.IsTextInputActive() then return false end
                if Input.Suppress and Input.Suppress.IsActive and Input.Suppress.IsActive() then return false end
                InventoryUI.Open(Session.GetLocalActorId(), Items.Get)
                return true
            end, 50, { suppressible = false }))

            table.insert(Inventory._inputUnsubs, Input.RegisterPressAction("build_place", function()
                if World and World.IsEditMode and World.IsEditMode() then return false end
                if Screen and ((Screen.IsCursorUnlocked and Screen.IsCursorUnlocked()) or (Screen.IsPointerOverUI and Screen.IsPointerOverUI())) then
                    return false
                end
                local activeActor = Session.IsStandalone() and actor or Session.GetLocalActorId()
                local itemId = Hotbar.GetActiveItemId(activeActor)
                if type(itemId) ~= "string" or itemId == "" then return false end
                local def = Items.Get(itemId)
                if not def then return false end
                return Inventory.UseItem(activeActor, def.id) == true
            end, 20))
        end
    end

    return Inventory
end

function Inventory.Shutdown()
    if not Inventory._initialized then return end
    Inventory._initialized = false
    for i = 1, #Inventory._inputUnsubs do
        if type(Inventory._inputUnsubs[i]) == "function" then
            pcall(Inventory._inputUnsubs[i])
        end
    end
    Inventory._inputUnsubs = {}
    if Inventory._hotbarOwned then
        Inventory._hotbarOwned = false
        local okUI, InventoryUI = pcall(require, "GUI.Inventory")
        if okUI and InventoryUI and InventoryUI.Close then
            pcall(InventoryUI.Close)
        end
        local HotbarSystem = require("Core.HotbarSystem")
        HotbarSystem.Release("inventory")
    end
    if Inventory._syncSub then
        Session.Off(Inventory._syncSub)
        Inventory._syncSub = nil
    end
    if Inventory._containerSub then
        Session.Off(Inventory._containerSub)
        Inventory._containerSub = nil
    end
    if Inventory._channel then
        Inventory._channel.Close()
        Inventory._channel = nil
    end
    Inventory._clientEquip = {}
    pendingOverflow = {}
end

function Inventory.EnsureActor(actorId, capacity)
    local actor = resolveActor(actorId)
    local cid = Inventory.GetContainerId(actor)
    local isNew = Containers.Get(cid) == nil
    local c = Containers.Open(cid, {
        capacity = capacity or Inventory.DEFAULT_CAPACITY,
        ownerActorId = actor,
    })
    if isNew and Session.IsAuthoritative() then
        migrateLegacyInventory(actor)
        Inventory.ReconcileEquipment(actor, true)
    end
    return c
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

local function costMapToRequirements(costMap)
    local reqs = {}
    if type(costMap) ~= "table" then return reqs end
    for itemId, qty in pairs(costMap) do
        local n = math.floor(tonumber(qty) or 0)
        if type(itemId) == "string" and n > 0 then
            reqs[#reqs + 1] = { id = itemId, count = n }
        end
    end
    table.sort(reqs, function(a, b) return a.id < b.id end)
    return reqs
end

--- Checks whether an actor owns all items in `costMap` ({ [itemId] = count }).
function Inventory.HasAll(actorId, costMap)
    Inventory.EnsureActor(actorId)
    local reqs = costMapToRequirements(costMap)
    if #reqs == 0 then return true end
    local ok = Containers.PlanRemoval(Inventory.GetContainerId(actorId), reqs)
    return ok == true
end

--- Atomically consumes all items in `costMap` ({ [itemId] = count }).
function Inventory.ConsumeAll(actorId, costMap)
    if not Session.IsAuthoritative() then return false end
    Inventory.EnsureActor(actorId)
    local reqs = costMapToRequirements(costMap)
    if #reqs == 0 then return true end
    local ok, planOrErr = Containers.PlanRemoval(Inventory.GetContainerId(actorId), reqs)
    if not ok then return false, planOrErr end
    local committed = Containers.CommitPlan(Inventory.GetContainerId(actorId), planOrErr)
    return committed == true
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

--- Total carried weight (item `weight` x stack count). Foundation for
--- `max_carry_weight`; nothing enforces a cap yet.
function Inventory.GetWeight(actorId)
    local slots = Inventory.GetSlots(actorId)
    local total = 0
    for _, s in pairs(slots) do
        if s and s.id and (s.count or 0) > 0 then
            local def = Items.Get(s.id)
            local w = def and tonumber(def.weight) or 0
            if w and w > 0 then
                total = total + w * s.count
            end
        end
    end
    return total
end

--- Authority-only gift between two actors' private inventories. The caller
--- names both actors explicitly, so generic per-container access (which would
--- reject a deposit into another player's private inventory) does not apply;
--- client-driven container moves keep their access checks in Containers.
function Inventory.Transfer(fromActor, toActor, itemId, amount)
    if not Session.IsAuthoritative() then return false, "not authoritative" end
    Inventory.EnsureActor(fromActor)
    Inventory.EnsureActor(toActor)
    return Containers.Transfer(
        Inventory.GetContainerId(fromActor),
        Inventory.GetContainerId(toActor),
        itemId,
        amount,
        fromActor,
        { trusted = true }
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
            Inventory._channel.RequestServer("equip", { slot = slotKey, itemId = itemId })
            return true
        end
        return false, "no channel"
    end

    local def = Items.Get(itemId)
    if not def or def.equipSlot ~= slotKey then
        return false, "item cannot be equipped in slot " .. slotKey
    end
    if not Inventory.Has(actor, itemId, 1) then
        return false, "item not owned"
    end

    local eq = readEquip(actor)
    local idNorm = def.id
    eq[slotKey] = idNorm
    writeEquip(actor, eq)
    applyEquipStats(actor, slotKey, idNorm)
    syncEquip(actor)
    return true
end

function Inventory.Unequip(actorId, slot)
    local actor = resolveActor(actorId)
    local slotKey = type(slot) == "string" and slot:lower() or nil
    if not slotKey then return false end

    if Session.IsClient() then
        if Inventory._channel then
            Inventory._channel.RequestServer("unequip", { slot = slotKey })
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
            Inventory._channel.RequestServer("use", { itemId = itemId }, function(err, result)
                if err or not (result and result.ok) then
                    Session.Dispatch("game.inventory.use_failed", { reason = err or (result and result.error) }, false)
                end
            end)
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
        if ok == false then
            if Session.IsStandalone() then Session.Dispatch("game.inventory.use_failed", { reason = err }, false) end
            return false, err
        end
        Session.Dispatch("game.inventory.item_used", { actorId = actor, itemId = def.id }, false)
        return true
    end
    return false, "item is not usable"
end

return Inventory
