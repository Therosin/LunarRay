-- Run from the repository root with lua5.1 tests/lua/world_events.lua
package.path = 'package/Scripts/?.lua;package/Scripts/?/init.lua;' .. package.path

local function assert_throws(fn, needle, label)
    local ok, err = pcall(fn)
    assert(not ok, (label or 'expected error') .. ' but succeeded')
    if needle then
        assert(tostring(err):find(needle, 1, true),
            string.format('expected error containing %q, got: %s', needle, tostring(err)))
    end
end

-- ============================================================================
-- 1. Standalone lib.WorldEventManager
-- ============================================================================
local WEM = require('lib.WorldEventManager')

do
    assert(WEM.CompareNumber(5, 5) == true)
    assert(WEM.CompareNumber(4, 5) == false)
    assert(WEM.CompareNumber(-8, -7, '<=') == true)
    assert(WEM.CompareNumber(-6, -7, '<=') == false)
    assert(WEM.CompareNumber(3, 3, '==') == true)
    assert(WEM.CompareNumber(3, 4, '~=') == true)
    assert(WEM.CompareNumber(5, 4, '>') == true)
    assert(WEM.CompareNumber(3, 4, '<') == true)
    assert_throws(function() WEM.CompareNumber(1, 2, '!=') end, 'Invalid numeric operator')

    local subject = {
        id = 'subj:1',
        attributes = { bravery = 3 },
        relationships = { mentor = -4 },
        loreKeys = { met_mentor = true },
    }
    assert(WEM.MeetsConditions(subject, {
        { type = 'attribute', name = 'bravery', value = 3 },
        { type = 'relationship', name = 'mentor', value = -3, op = '<=' },
        { type = 'loreKey', name = 'met_mentor', value = true },
        { type = 'loreKey', name = 'missing_key', value = false },
        function(s) return s.id == 'subj:1' end,
    }))

    local criteria = WEM.MeetsCriteria(subject, {
        pass = { { type = 'attribute', name = 'bravery', value = 2 } },
        fail = { { type = 'loreKey', name = 'missing_key', value = true } },
    })
    assert(criteria.pass == true and criteria.fail == false)

    -- Event graph, linked cascade, cycle protection, reentrancy & error isolation
    local mgr = WEM({
        conditions = {
            flag = function(s, c) return (s.flags and s.flags[c.name] == true) == c.value end,
        },
        maxReactivePasses = 5,
    })

    local log = {}
    local subj = { id = 'hero', attributes = { power = 0 }, relationships = {}, loreKeys = {}, flags = {} }

    mgr:AddEvent({
        id = 'step_1',
        name = 'Step 1',
        active = true,
        autoTrigger = true,
        conditions = { { type = 'flag', name = 'start', value = true } },
        linkedEvents = { 'step_2' },
        action = function(s)
            log[#log + 1] = 'step_1'
            s.attributes.power = s.attributes.power + 5
        end,
    })
    mgr:AddEvent({
        id = 'step_2',
        name = 'Step 2',
        active = true,
        autoTrigger = false,
        conditions = { { type = 'attribute', name = 'power', value = 5 } },
        linkedEvents = { 'step_1' }, -- cycle back to step_1
        actions = {
            function(s)
                log[#log + 1] = 'step_2'
                s.loreKeys.awakened = true
            end,
        },
    })

    -- Before flag is set, nothing is potential
    assert(#mgr:GetPotentialEvents(subj) == 0)

    subj.flags.start = true
    local potential = mgr:GetPotentialEvents(subj)
    assert(#potential == 1 and potential[1].id == 'step_1')

    mgr:EvaluateReactive(subj, true)
    assert(#log == 2 and log[1] == 'step_1' and log[2] == 'step_2')
    assert(mgr:HasExecuted(subj, 'step_1') and mgr:GetExecutionCount(subj, 'step_2') == 1)

    -- Non-repeatable events do not re-fire
    mgr:EvaluateReactive(subj, true)
    assert(#log == 2)

    -- Reentrancy protection inside action + action error leaves locks clean and history unchanged
    mgr:AddEvent({
        id = 'reentrant_err',
        name = 'Reentrant Error',
        active = true,
        action = function(s)
            assert(mgr:TriggerEvent(s, 'reentrant_err') == false, 'reentrant trigger must be blocked')
            error('boom inside action')
        end,
    })
    assert_throws(function() mgr:TriggerEvent(subj, 'reentrant_err') end, 'boom inside action')
    assert(mgr:GetExecutionCount(subj, 'reentrant_err') == 0, 'failed action must not record execution')

    -- Once fixed, it can execute normally (running lock was cleared)
    mgr:AddEvent({
        id = 'reentrant_err',
        name = 'Fixed',
        replace = true,
        active = true,
        action = function() log[#log + 1] = 'recovered' end,
    })
    assert(mgr:TriggerEvent(subj, 'reentrant_err') == true)
    assert(log[3] == 'recovered')

    -- Runaway reactive loop trips convergence guard
    mgr:AddEvent({
        id = 'runaway',
        name = 'Runaway',
        active = true,
        autoTrigger = true,
        repeatable = true,
        conditions = { { type = 'attribute', name = 'power', value = 5 } },
        action = function(s)
            s.attributes.power = s.attributes.power + 1
            mgr:EvaluateReactive(s, false)
        end,
    })
    assert_throws(function() mgr:EvaluateReactive(subj, false) end, 'did not converge')

    assert(mgr:RemoveEvent('runaway') == true and mgr:GetEvent('runaway') == nil)
    mgr:Clear()
    assert(#mgr:ListEvents() == 0)
end

-- ============================================================================
-- 2. LunarRay Core Integration: ActorMeta + WorldEvents + Stats/Progression/Crafting
-- ============================================================================
local store = {}
local pdListeners = {}

PlayerData = {
    NormalizeActorId = function(id)
        return (tostring(id or ''):match('^%s*(.-)%s*$')):upper()
    end,
    Get = function(actorId, section)
        local a = store[PlayerData.NormalizeActorId(actorId)]
        return a and a[section] or nil
    end,
    Has = function(actorId, section)
        local a = store[PlayerData.NormalizeActorId(actorId)]
        if not a then return false end
        if section == nil then return next(a) ~= nil end
        return a[section] ~= nil
    end,
    Set = function(actorId, section, value)
        local key = PlayerData.NormalizeActorId(actorId)
        store[key] = store[key] or {}
        local old = store[key][section]
        store[key][section] = value
        for _, fn in ipairs(pdListeners) do
            fn(key, section, value, old)
        end
        return true
    end,
    OnChanged = function(fn)
        pdListeners[#pdListeners + 1] = fn
        return function()
            for i, existing in ipairs(pdListeners) do
                if existing == fn then
                    table.remove(pdListeners, i)
                    break
                end
            end
        end
    end,
}

local fakeKeys = {}
GameKeys = {
    Create = function(name, initial)
        if not fakeKeys[name] then
            local state, val = 'normal', initial
            fakeKeys[name] = {
                GetName = function() return name end,
                GetValue = function() return val end,
                SetValue = function(_, v) val = v; return true end,
                GetState = function() return state end,
                Burn = function() state = 'burned'; return true, val end,
            }
        end
        return fakeKeys[name]
    end,
    Get = function(name)
        return fakeKeys[name]
    end,
}

local Session = require('Core.Session')
local Stats = require('Core.Stats')
local Items = require('Core.Items')
local Containers = require('Core.Containers')
local Inventory = require('Core.Inventory')
local Crafting = require('Core.Crafting')
local Harvesting = require('Core.Harvesting')
local Progression = require('Core.Progression')
local ActorMeta = require('Core.ActorMeta')
local WorldEvents = require('Core.WorldEvents')

local actor = 'player:Explorer'
Session.SetLocalActorId(actor)
Session.Init()
Stats.Init()
ActorMeta.Init()
Containers.Init()
Items.RegisterDefaults()
Harvesting.RegisterDefaults()
Crafting.Init()
WorldEvents.Init()

Inventory.EnsureActor(actor)
Stats.EnsureDefaults(actor)
Progression.RegisterTrack('exploration', {
    name = 'Exploration',
    thresholds = { 10, 25 },
    perLevel = { reach_bonus = 1.0 },
})

-- ActorMeta attribute delegation shares single source of truth with Core.Stats
ActorMeta.SetAttribute(actor, 'insight', 4)
assert(Stats.Get(actor, 'insight') == 4 and ActorMeta.GetAttribute(actor, 'insight') == 4)
ActorMeta.AddAttribute(actor, 'insight', 2)
assert(Stats.GetBase(actor, 'insight') == 6)

-- Relationships: bounds, clamping, tiers, and game.actor_meta events
local relEvents = {}
local relSub = Session.On('game.actor_meta.relationship_changed', function(ctx)
    relEvents[#relEvents + 1] = ctx
end)

ActorMeta.SetRelationshipBounds(-10, 10)
assert(ActorMeta.GetRelationship(actor, 'npc:aria') == 0)
assert(ActorMeta.GetRelationshipTier(actor, 'npc:aria').id == 'neutral')
assert(ActorMeta.AddRelationship(actor, 'npc:aria', 7) == 7)
assert(ActorMeta.GetRelationshipTier(actor, 'npc:aria').id == 'trusted_ally')
assert(ActorMeta.AddRelationship(actor, 'npc:aria', 99) == 10)
assert(ActorMeta.GetRelationshipTier(actor, 'npc:aria').id == 'deep_bond')
assert(ActorMeta.SetRelationship(actor, 'npc:rival', -20) == -10)
assert(ActorMeta.GetRelationshipTier(actor, 'npc:rival').id == 'hatred')
assert(#relEvents == 3)
assert(ActorMeta.ClearRelationship(actor, 'npc:rival') == true)
assert(ActorMeta.GetRelationship(actor, 'npc:rival') == 0)
Session.Off(relSub)

-- Lore keys + ActorMeta.Requires gating Crafting and Harvesting
assert(not ActorMeta.HasLoreKey(actor, 'found_lunar_relic'))
Crafting.RegisterRecipe({
    id = 'craft_relic_lens',
    name = 'Relic Lens',
    inputs = { { id = 'stone', count = 1 } },
    outputs = { { id = 'copper_ore', count = 1 } },
    condition = ActorMeta.Requires({
        { type = 'loreKey', name = 'found_lunar_relic', value = true },
        { type = 'relationship', name = 'npc:aria', value = 5 },
    }, 'Requires lunar relic lore and Aria trust'),
})
Harvesting.RegisterTarget('relic_node', {
    condition = ActorMeta.Requires({
        { type = 'loreKey', name = 'found_lunar_relic', value = true },
    }, 'Requires lunar relic discovery'),
    drops = { { id = 'stone', count = 1 } },
})

local inv = Inventory.GetContainerId(actor)
Inventory.Add(actor, 'stone', 2)
local canCraft, craftReason = Crafting.CanCraft('craft_relic_lens', inv, { actorId = actor })
assert(not canCraft and craftReason == 'Requires lunar relic lore and Aria trust')
assert(not Harvesting.Harvest(actor, 'relic_node'))

ActorMeta.SetLoreKey(actor, 'found_lunar_relic', true)
assert(ActorMeta.HasLoreKey(actor, 'found_lunar_relic'))
assert(Crafting.CanCraft('craft_relic_lens', inv, { actorId = actor }))
assert(Harvesting.Harvest(actor, 'relic_node'))
assert(ActorMeta.ClearLoreKey(actor, 'found_lunar_relic') == true)
assert(not ActorMeta.HasLoreKey(actor, 'found_lunar_relic'))

-- Core.WorldEvents: reactive multi-condition chains across Stats, Progression, ActorMeta, Inventory, GameKeys
local seal = GameKeys.Create('lunar_seal', false)
local triggeredLog = {}
local trigSub = Session.On('game.world_events.triggered', function(ctx)
    triggeredLog[#triggeredLog + 1] = ctx.eventId
end)

WorldEvents.Register({
    id = 'quest:seal_awakened',
    name = 'Lunar Seal Awakened',
    active = true,
    autoTrigger = true,
    conditions = {
        { type = 'gameKey', name = 'lunar_seal', value = true },
        { type = 'loreKey', name = 'decoded_glyphs', value = true },
        { type = 'stat', name = 'insight', value = 6 },
        { type = 'progression', name = 'exploration', value = 1 },
        { type = 'relationship', name = 'npc:aria', value = 7 },
        { type = 'item', name = 'stone', value = 2 },
    },
    linkedEvents = { 'quest:aria_gift' },
    action = function(a)
        ActorMeta.SetLoreKey(a, 'seal_acknowledged', true)
    end,
})

WorldEvents.Register({
    id = 'quest:aria_gift',
    name = "Aria's Gift",
    active = true,
    autoTrigger = false,
    conditions = {
        { type = 'event', name = 'quest:seal_awakened', value = true },
        { type = 'loreKey', name = 'seal_acknowledged', value = true },
    },
    action = function(a)
        Inventory.Add(a, 'copper_ingot', 1)
    end,
})

-- Veto test via game.world_events.before_trigger
local vetoActive = true
local vetoSub = Session.On('game.world_events.before_trigger', function(ctx)
    if vetoActive and ctx.eventId == 'quest:seal_awakened' then
        ctx.cancel = true
    end
end)

seal:SetValue(true)
Progression.Award(actor, 'exploration', 10)
ActorMeta.SetLoreKey(actor, 'decoded_glyphs', true)
assert(not WorldEvents.HasExecuted(actor, 'quest:seal_awakened'), 'veto should block reactive trigger')

vetoActive = false
Session.Off(vetoSub)
-- Any tracked update triggers reactive evaluation; awakening chains into Aria's Gift
Stats.AddBase(actor, 'insight', 1)
assert(WorldEvents.HasExecuted(actor, 'quest:seal_awakened'))
assert(WorldEvents.HasExecuted(actor, 'quest:aria_gift'))
assert(Inventory.Count(actor, 'copper_ingot') == 1)
assert(#triggeredLog == 2 and triggeredLog[1] == 'quest:seal_awakened' and triggeredLog[2] == 'quest:aria_gift')

-- Persisted history survives Shutdown() + Init() without re-firing one-shot events
WorldEvents.Shutdown()
ActorMeta.Shutdown()
ActorMeta.Init()
WorldEvents.Init()
assert(WorldEvents.GetExecutionCount(actor, 'quest:seal_awakened') == 1)
Stats.AddBase(actor, 'insight', 1)
assert(WorldEvents.GetExecutionCount(actor, 'quest:seal_awakened') == 1)
assert(#triggeredLog == 2)

-- Manual TriggerEvent, ResetHistory, and non-authoritative client guard
WorldEvents.Register({
    id = 'manual:inspect_obelisk',
    name = 'Inspect Obelisk',
    active = true,
    autoTrigger = false,
    conditions = {
        { type = 'gameKey', name = 'lunar_seal', state = 'burned' },
        { type = 'predicate', fn = function(a) return ActorMeta.GetRelationship(a, 'npc:aria') >= 10 end },
    },
    action = function(a)
        ActorMeta.SetLoreKey(a, 'obelisk_inspected', true)
    end,
})
assert(not WorldEvents.TriggerEvent(actor, 'manual:inspect_obelisk', false))
seal:Burn()
assert(WorldEvents.TriggerEvent(actor, 'manual:inspect_obelisk', false))
assert(ActorMeta.HasLoreKey(actor, 'obelisk_inspected'))
assert(WorldEvents.ResetHistory(actor, 'manual:inspect_obelisk'))
assert(not WorldEvents.HasExecuted(actor, 'manual:inspect_obelisk'))

-- Client guard check (stub Net.IsClient)
Net = { IsServer = function() return false end, IsClient = function() return true end, IsDedicated = function() return false end }
assert(not Session.IsAuthoritative())
local beforeRel = ActorMeta.GetRelationship(actor, 'npc:aria')
assert(ActorMeta.SetRelationship(actor, 'npc:aria', -5) == beforeRel)
assert(ActorMeta.SetLoreKey(actor, 'client_forged', true) == false)
local trigOk, trigErr = WorldEvents.TriggerEvent(actor, 'manual:inspect_obelisk', false, true)
assert(not trigOk and trigErr == 'not authoritative')
Net = nil

Session.Off(trigSub)
WorldEvents.Shutdown()
ActorMeta.Shutdown()
Crafting.Shutdown()
Inventory.Shutdown()
Containers.Shutdown()
Stats.Shutdown()
Session.Shutdown()
WorldEvents.Clear()

print('world_events + actor_meta + WorldEventManager: ok')
