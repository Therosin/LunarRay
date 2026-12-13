--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Core/Vitals.lua
-- Composable data-driven resource pools (health, stamina, oxygen, hunger, shield),
-- typed damage/healing pipeline with mitigation & invulnerability windows,
-- and death/respawn lifecycle. Authority-first with Net.Channel sync.

local Session = require("Core.Session")
local Stats = require("Core.Stats")
local StatusEffects = require("Core.StatusEffects")

local Vitals = {
    _pools = {},
    _poolOrder = {},
    _damageTypes = {},
    _state = {},       -- [actorId] = { pools = {}, dead = bool, invulnUntil = num, spawn = {x,y,z} }
    _clientCache = {}, -- [actorId] = snapshot
    _clock = 0,
    _channel = nil,
    _tickTask = nil,
    _initialized = false,
}

local SECTION = "vitals"
local CHANNEL_NAME = "lr:vitals"
local TICK_MS = 200

local function resolveActor(actorId)
    return Session.NormalizeActorId(actorId)
end

local function clamp(v, lo, hi)
    if v < lo then return lo end
    if v > hi then return hi end
    return v
end

local function ensureState(actorId)
    local actor = resolveActor(actorId)
    if Vitals._state[actor] then
        return Vitals._state[actor]
    end
    local saved = (PlayerData and PlayerData.Get) and PlayerData.Get(actor, SECTION) or nil
    local st = {
        pools = {},
        dead = type(saved) == "table" and saved.dead == true or false,
        invulnUntil = 0,
        spawn = type(saved) == "table" and saved.spawn or nil,
        lastDamageSource = nil,
    }
    if type(saved) == "table" and type(saved.pools) == "table" then
        for k, v in pairs(saved.pools) do
            st.pools[k] = tonumber(v) or 0
        end
    end
    for i = 1, #Vitals._poolOrder do
        local id = Vitals._poolOrder[i]
        if st.pools[id] == nil then
            st.pools[id] = Vitals.GetMax(actor, id)
        end
    end
    Vitals._state[actor] = st
    return st
end

local function persistState(actorId)
    local actor = resolveActor(actorId)
    local st = Vitals._state[actor]
    if not st or not (PlayerData and PlayerData.Set) then return end
    PlayerData.Set(actor, SECTION, {
        pools = st.pools,
        dead = st.dead,
        spawn = st.spawn,
    })
end

local function buildSnapshot(actor)
    local st = ensureState(actor)
    local pools = {}
    for i = 1, #Vitals._poolOrder do
        local id = Vitals._poolOrder[i]
        local def = Vitals._pools[id]
        local maxV = Vitals.GetMax(actor, id)
        local curV = clamp(st.pools[id] ~= nil and st.pools[id] or maxV, def.min, maxV)
        pools[id] = {
            id = id,
            name = def.name,
            value = curV,
            max = maxV,
            min = def.min,
            color = def.color,
            warnColor = def.warnColor,
            lowColor = def.lowColor,
        }
    end
    return {
        actorId = actor,
        dead = st.dead,
        pools = pools,
        order = Vitals._poolOrder,
        spawn = st.spawn,
    }
end

local function syncActor(actor)
    local snap = buildSnapshot(actor)
    Session.Dispatch("game.vitals.changed", snap, false)
    if Vitals._channel and Session.IsServer() then
        local peerId = Session.GetPeerForActor(actor)
        if peerId then
            Vitals._channel:Emit(peerId, "sync", snap)
        end
    end
end

--- Registers a vital resource pool.
--- @param spec table { id, name?, defaultMax?, maxStat?, regenStat?, regenRate?, drainRate?, min?, lethal?, color?, warnColor?, lowColor? }
function Vitals.RegisterPool(spec)
    assert(type(spec) == "table" and type(spec.id) == "string" and spec.id ~= "", "Pool requires an id")
    local id = spec.id:lower()
    if not Vitals._pools[id] then
        Vitals._poolOrder[#Vitals._poolOrder + 1] = id
    end
    Vitals._pools[id] = {
        id = id,
        name = spec.name or spec.id,
        defaultMax = tonumber(spec.defaultMax) or 100,
        maxStat = spec.maxStat,
        regenStat = spec.regenStat,
        regenRate = tonumber(spec.regenRate) or 0,
        drainRate = tonumber(spec.drainRate) or 0,
        min = tonumber(spec.min) or 0,
        lethal = spec.lethal == true,
        color = spec.color,
        warnColor = spec.warnColor,
        lowColor = spec.lowColor,
    }
    return Vitals._pools[id]
end

--- Registers a damage type with optional resistance stat and armor bypass.
function Vitals.RegisterDamageType(spec)
    assert(type(spec) == "table" and type(spec.id) == "string" and spec.id ~= "", "DamageType requires an id")
    local id = spec.id:lower()
    Vitals._damageTypes[id] = {
        id = id,
        resistanceStat = spec.resistanceStat,
        ignoreArmor = spec.ignoreArmor == true,
        armorScale = tonumber(spec.armorScale) or 100, -- mitigation = armor / (armor + armorScale)
    }
    return Vitals._damageTypes[id]
end

--- Optional starter pools for games that want health + stamina out of the box.
function Vitals.RegisterDefaults()
    if not Vitals._pools["health"] then
        Vitals.RegisterPool({
            id = "health",
            name = "Health",
            defaultMax = 100,
            maxStat = "max_hp",
            regenStat = "hp_regen",
            lethal = true,
        })
    end
    if not Vitals._pools["stamina"] then
        Vitals.RegisterPool({
            id = "stamina",
            name = "Stamina",
            defaultMax = 100,
            maxStat = "max_stamina",
            regenRate = 8,
            regenStat = "stamina_regen",
            lethal = false,
        })
    end
    if not Vitals._damageTypes["physical"] then
        Vitals.RegisterDamageType({ id = "physical", resistanceStat = "physical_resist", ignoreArmor = false })
    end
    if not Vitals._damageTypes["true"] then
        Vitals.RegisterDamageType({ id = "true", ignoreArmor = true })
    end
end

function Vitals.Init(opts)
    if Vitals._initialized then return Vitals end
    opts = opts or {}
    Vitals._initialized = true
    if opts.registerDefaults ~= false and #Vitals._poolOrder == 0 then
        Vitals.RegisterDefaults()
    end

    Vitals._channel = Session.OpenChannel(CHANNEL_NAME, "core_vitals")
    if Vitals._channel then
        if Session.IsClient() then
            Vitals._channel:On("sync", function(payload)
                if type(payload) ~= "table" or type(payload.actorId) ~= "string" then return end
                local actor = resolveActor(payload.actorId)
                Vitals._clientCache[actor] = payload
                Session.Dispatch("game.vitals.changed", payload, false)
            end)
        elseif Session.IsServer() then
            Vitals._channel:Handle("respawn", function(_, peerId)
                local actor = Session.GetSenderActorId(peerId)
                if not actor then return { ok = false, error = "unknown actor" } end
                local ok, err = Vitals.Respawn(actor)
                return { ok = ok, error = err }
            end)
        end
    end

    if Session.IsAuthoritative() and Tasks and Tasks.set_interval then
        Vitals._tickTask = Tasks.set_interval(function()
            Vitals.Tick(TICK_MS / 1000)
        end, TICK_MS)
    end
    return Vitals
end

function Vitals.Shutdown()
    if Vitals._tickTask and Tasks and Tasks.cancel then
        Tasks.cancel(Vitals._tickTask)
    end
    Vitals._tickTask = nil
    if Vitals._channel and Vitals._channel.Off then
        Vitals._channel:Off()
    end
    Vitals._channel = nil
    Vitals._state = {}
    Vitals._clientCache = {}
    Vitals._initialized = false
end

function Vitals.GetMax(actorId, poolId)
    local id = type(poolId) == "string" and poolId:lower() or ""
    local def = Vitals._pools[id]
    if not def then return 0 end
    if def.maxStat then
        local fromStat = Stats.Get(actorId, def.maxStat)
        if fromStat > 0 then return fromStat end
    end
    return def.defaultMax
end

function Vitals.Get(actorId, poolId)
    local actor = resolveActor(actorId)
    local id = type(poolId) == "string" and poolId:lower() or ""
    if Session.IsClient() then
        local cached = Vitals._clientCache[actor]
        return cached and cached.pools and cached.pools[id] and cached.pools[id].value or 0
    end
    local def = Vitals._pools[id]
    if not def then return 0 end
    local st = ensureState(actor)
    local maxV = Vitals.GetMax(actor, id)
    local val = st.pools[id]
    if val == nil then
        val = maxV
        st.pools[id] = val
    end
    return clamp(val, def.min, maxV)
end

function Vitals.IsDead(actorId)
    local actor = resolveActor(actorId)
    if Session.IsClient() then
        local cached = Vitals._clientCache[actor]
        return cached and cached.dead == true or false
    end
    return ensureState(actor).dead == true
end

function Vitals.GetSnapshot(actorId)
    local actor = resolveActor(actorId)
    if Session.IsClient() then
        return Vitals._clientCache[actor] or { actorId = actor, dead = false, pools = {}, order = Vitals._poolOrder }
    end
    return buildSnapshot(actor)
end

function Vitals.Set(actorId, poolId, value)
    if not Session.IsAuthoritative() then return Vitals.Get(actorId, poolId) end
    local id = type(poolId) == "string" and poolId:lower() or ""
    local def = Vitals._pools[id]
    if not def then return 0 end
    local actor = resolveActor(actorId)
    local st = ensureState(actor)
    local maxV = Vitals.GetMax(actor, id)
    local nextV = clamp(tonumber(value) or 0, def.min, maxV)
    if st.pools[id] ~= nextV then
        st.pools[id] = nextV
        persistState(actor)
        syncActor(actor)
    end
    return nextV
end

function Vitals.Modify(actorId, poolId, delta)
    return Vitals.Set(actorId, poolId, Vitals.Get(actorId, poolId) + (tonumber(delta) or 0))
end

function Vitals.Damage(actorId, amount, opts)
    if not Session.IsAuthoritative() then return false, "not authoritative" end
    amount = tonumber(amount) or 0
    if amount <= 0 or amount == math.huge then return false, "invalid amount" end

    opts = opts or {}
    local actor = resolveActor(actorId)
    local poolId = (opts.pool or "health"):lower()
    local def = Vitals._pools[poolId]
    if not def then return false, "unknown pool: " .. poolId end

    local st = ensureState(actor)
    if st.dead then return false, "already dead" end
    if not opts.bypassInvuln and Vitals._clock < (st.invulnUntil or 0) then
        return false, "invulnerable"
    end

    local dmgType = Vitals._damageTypes[(opts.type or "physical"):lower()]
    local mitigated = amount
    if dmgType then
        if not dmgType.ignoreArmor then
            local armor = math.max(0, Stats.Get(actor, "armor"))
            if armor > 0 then
                mitigated = mitigated * (dmgType.armorScale / (dmgType.armorScale + armor))
            end
        end
        if dmgType.resistanceStat then
            local resist = clamp(Stats.Get(actor, dmgType.resistanceStat), -1, 0.9)
            mitigated = mitigated * (1 - resist)
        end
    end

    local ctx = {
        actorId = actor,
        pool = poolId,
        rawAmount = amount,
        amount = mitigated,
        type = opts.type or "physical",
        source = opts.source,
    }
    if not Session.Dispatch("game.vitals.before_damage", ctx, true) or (tonumber(ctx.amount) or 0) <= 0 then
        return false, ctx.reason or "cancelled"
    end

    local cur = Vitals.Get(actor, poolId)
    local nextV = clamp(cur - ctx.amount, def.min, Vitals.GetMax(actor, poolId))
    st.pools[poolId] = nextV
    st.lastDamageSource = opts.source
    if opts.invulnDuration and opts.invulnDuration > 0 then
        st.invulnUntil = Vitals._clock + opts.invulnDuration
    end

    local died = false
    if def.lethal and nextV <= def.min then
        st.dead = true
        died = true
    end

    persistState(actor)
    ctx.value = nextV
    ctx.died = died
    Session.Dispatch("game.vitals.damaged", ctx, false)
    if died then
        StatusEffects.ClearOnDeath(actor)
        Session.Dispatch("game.vitals.died", {
            actorId = actor,
            source = opts.source,
            type = ctx.type,
            pool = poolId,
        }, false)
    end
    syncActor(actor)
    return true, ctx
end

function Vitals.Heal(actorId, amount, opts)
    if not Session.IsAuthoritative() then return false, "not authoritative" end
    amount = tonumber(amount) or 0
    if amount <= 0 or amount == math.huge then return false, "invalid amount" end

    opts = opts or {}
    local actor = resolveActor(actorId)
    local poolId = (opts.pool or "health"):lower()
    local def = Vitals._pools[poolId]
    if not def then return false, "unknown pool: " .. poolId end

    local st = ensureState(actor)
    if st.dead then return false, "actor is dead" end

    local ctx = {
        actorId = actor,
        pool = poolId,
        amount = amount,
        source = opts.source,
    }
    if not Session.Dispatch("game.vitals.before_heal", ctx, true) or (tonumber(ctx.amount) or 0) <= 0 then
        return false, ctx.reason or "cancelled"
    end

    local maxV = Vitals.GetMax(actor, poolId)
    local nextV = clamp(Vitals.Get(actor, poolId) + ctx.amount, def.min, maxV)
    st.pools[poolId] = nextV
    persistState(actor)
    ctx.value = nextV
    Session.Dispatch("game.vitals.healed", ctx, false)
    syncActor(actor)
    return true, ctx
end

function Vitals.SetSpawnPoint(actorId, pos)
    if not Session.IsAuthoritative() or type(pos) ~= "table" then return false end
    local actor = resolveActor(actorId)
    local st = ensureState(actor)
    st.spawn = { x = tonumber(pos.x) or 0, y = tonumber(pos.y) or 0, z = tonumber(pos.z) or 0 }
    persistState(actor)
    return true
end

function Vitals.GetSpawnPoint(actorId)
    local st = ensureState(actorId)
    return st.spawn
end

function Vitals.Respawn(actorId, opts)
    local actor = resolveActor(actorId)
    if Session.IsClient() then
        if Vitals._channel then
            Vitals._channel:Request("respawn", {})
            return true
        end
        return false, "no channel"
    end

    opts = opts or {}
    local st = ensureState(actor)
    local ctx = {
        actorId = actor,
        spawn = opts.spawn or st.spawn,
    }
    if not Session.Dispatch("game.vitals.before_respawn", ctx, true) then
        return false, ctx.reason or "cancelled"
    end

    st.dead = false
    st.invulnUntil = Vitals._clock + (tonumber(opts.spawnProtection) or 2.0)
    for i = 1, #Vitals._poolOrder do
        local id = Vitals._poolOrder[i]
        st.pools[id] = Vitals.GetMax(actor, id)
    end
    persistState(actor)

    Session.Dispatch("game.vitals.respawned", ctx, false)
    syncActor(actor)
    return true, ctx
end

function Vitals.Tick(dt)
    if not Session.IsAuthoritative() then return end
    dt = tonumber(dt) or 0
    if dt <= 0 then return end
    Vitals._clock = Vitals._clock + dt

    for actor, st in pairs(Vitals._state) do
        if not st.dead then
            local changed = false
            for i = 1, #Vitals._poolOrder do
                local id = Vitals._poolOrder[i]
                local def = Vitals._pools[id]
                local regen = def.regenRate + (def.regenStat and Stats.Get(actor, def.regenStat) or 0)
                local netRate = regen - def.drainRate
                if netRate ~= 0 then
                    local maxV = Vitals.GetMax(actor, id)
                    local cur = st.pools[id] ~= nil and st.pools[id] or maxV
                    local nextV = clamp(cur + netRate * dt, def.min, maxV)
                    if math.abs(nextV - cur) > 1e-6 then
                        st.pools[id] = nextV
                        changed = true
                    end
                end
            end
            if changed then
                persistState(actor)
                syncActor(actor)
            end
        end
    end
end

return Vitals
