-- Run from the repository root with lua5.1 tests/lua/npc_bridge.lua
package.path = 'package/Scripts/?.lua;package/Scripts/?/init.lua;' .. package.path

local emitted = {}

local function make_npc(opts)
    local tags = opts.tags or {}
    local emotion = opts.emotion or { stress = 0.1, excitement = 0.2, frustration = 0.0, boredom = 0.3 }
    local traits = opts.traits or { greed = 40, curiosity = 80, industrious = 50, courage = 65, patience = 60, teamwork = 75 }
    local ent = {
        _id = opts.id,
        _socialId = opts.socialId,
        _x = opts.x or 10,
        _y = opts.y or 2,
        _z = opts.z or -4,
        _tags = tags,
        _emotion = emotion,
        _traits = traits,
    }
    function ent:IsValid() return true end
    function ent:GetId() return self._id end
    function ent:GetSocialId() return self._socialId end
    function ent:GetTags() return self._tags end
    function ent:HasTag(tag)
        for i = 1, #self._tags do
            if self._tags[i]:lower() == tostring(tag):lower() then return true end
        end
        return false
    end
    function ent:GetPosition() return self._x, self._y, self._z end
    function ent:GetEmotion() return self._emotion end
    function ent:GetTraits() return self._traits end
    return ent
end

local aria = make_npc({
    id = 'ent_aria_1',
    socialId = 'npc:aria',
    x = 12, y = 4, z = 8,
    tags = { 'npc:aria', 'scout', 'faction:lunar_corps' },
    emotion = { stress = 0.72, excitement = 0.3, frustration = 0.1, boredom = 0.1 },
    traits = { curiosity = 85, courage = 70 },
})

local taggedNpc = make_npc({
    id = 'ent_guard_1',
    tags = { 'guard', 'faction:outpost' },
})

local plainNpc = make_npc({
    id = 'ent_plain_1',
    tags = { 'citizen' },
})

local entityMap = {
    [aria:GetId()] = aria,
    [taggedNpc:GetId()] = taggedNpc,
    [plainNpc:GetId()] = plainNpc,
}

Entities = {
    Get = function(id) return entityMap[id] end,
    GetAll = function() return { aria, taggedNpc, plainNpc } end,
    EmitStimulus = function(x, y, z, kind, opts)
        emitted[#emitted + 1] = { x = x, y = y, z = z, kind = kind, opts = opts or {} }
    end,
}

Player = { x = 2, y = 4, z = -2 }

local Session = require('Core.Session')
local Stats = require('Core.Stats')
local ActorMeta = require('Core.ActorMeta')
local WorldEvents = require('Core.WorldEvents')
local NpcBridge = require('Core.NpcBridge')

local actor = 'player:Scout01'
Session.SetLocalActorId(actor)
Session.Init()
Stats.Init()
ActorMeta.Init()
WorldEvents.Init()
NpcBridge.Init()
NpcBridge.Init() -- idempotent

-- Social ID resolution hierarchy
assert(NpcBridge.GetSocialId(aria) == 'npc:aria')
assert(NpcBridge.GetSocialId(aria:GetId()) == 'npc:aria')
assert(NpcBridge.GetSocialId(taggedNpc) == 'faction:outpost')
assert(NpcBridge.GetSocialId(plainNpc) == 'ent_plain_1')
assert(NpcBridge.GetSocialId('npc:custom') == 'npc:custom')

-- Relationship helpers + automatic relationship_changed stimulus
assert(NpcBridge.GetRelationship(actor, aria) == 0)
assert(NpcBridge.AddRelationship(actor, aria, 4) == 4)
assert(NpcBridge.GetRelationshipTier(actor, aria).id == 'friendly')
assert(#emitted == 1 and emitted[1].kind == 'relationship_changed')
assert(emitted[1].x == 12 and emitted[1].y == 4 and emitted[1].z == 8)
assert(emitted[1].opts.targetId == 'ent_aria_1' and emitted[1].opts.actorId == actor)

-- AI condition evaluators in Core.WorldEvents (npcEmotion, npcTrait, npcTag)
WorldEvents.Register({
    id = 'ai:calm_aria',
    name = 'Calm Aria Down',
    active = true,
    autoTrigger = false,
    conditions = {
        { type = 'npcEmotion', entity = aria:GetId(), name = 'stress', value = 0.6, op = '>=' },
        { type = 'npcTrait', entity = aria:GetId(), name = 'curiosity', value = 80 },
        { type = 'npcTag', entity = aria:GetId(), name = 'scout', value = true },
        { type = 'relationship', name = 'npc:aria', value = 4 },
    },
    action = function(a)
        ActorMeta.SetLoreKey(a, 'calmed_aria', true)
    end,
})

assert(WorldEvents.MeetsConditions(actor, WorldEvents.Get('ai:calm_aria').conditions))

-- Candidate suggestions: potential event waiting -> Socialize toward player
local candidates = {}
local fakeCtx = {
    entity = aria,
    AddCandidate = function(_, task, label, score, params)
        candidates[#candidates + 1] = { task = task, label = label, score = score, params = params }
    end,
}

local kindSuggested = NpcBridge.SuggestNarrativeCandidates(fakeCtx, actor, { eventPrefix = 'ai:' })
assert(kindSuggested == 'quest' and #candidates == 1)
assert(candidates[1].task == 'Socialize' and candidates[1].params.x == 2 and candidates[1].params.z == -2)

-- Triggering a WorldEvent emits a world_event stimulus at player position
assert(WorldEvents.TriggerEvent(actor, 'ai:calm_aria', false))
assert(ActorMeta.HasLoreKey(actor, 'calmed_aria'))
assert(#emitted == 2 and emitted[2].kind == 'world_event')
assert(emitted[2].x == 2 and emitted[2].y == 4 and emitted[2].z == -2)

-- NotifyInteraction emits a targeted player_greet stimulus
assert(NpcBridge.NotifyInteraction(actor, aria, { kind = 'player_greet' }))
assert(#emitted == 3 and emitted[3].kind == 'player_greet')
assert(emitted[3].opts.actorId == actor and emitted[3].opts.targetId == 'ent_aria_1')

-- Hatred relationship -> SuggestNarrativeCandidates injects FleeDanger away from player
ActorMeta.SetRelationship(actor, 'npc:aria', -8)
candidates = {}
local fleeSuggested = NpcBridge.SuggestNarrativeCandidates(fakeCtx, actor)
assert(fleeSuggested == 'flee' and #candidates == 1)
assert(candidates[1].task == 'FleeDanger' and candidates[1].params.x > aria._x)

-- SetEmitStimuli(false) + Shutdown stops stimulus broadcasts
local countBeforeMute = #emitted
NpcBridge.SetEmitStimuli(false)
NpcBridge.AddRelationship(actor, aria, 1)
assert(#emitted == countBeforeMute)
NpcBridge.SetEmitStimuli(true)

NpcBridge.Shutdown()
NpcBridge.AddRelationship(actor, aria, 1)
assert(#emitted == countBeforeMute)

WorldEvents.Shutdown()
ActorMeta.Shutdown()
Stats.Shutdown()
Session.Shutdown()
WorldEvents.Clear()

print('npc_bridge: ok')
