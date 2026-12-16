--[[
  Copyright (C) 2026 Theros <https://github.com/therosin>

  This file is part of LunarRay.

  LunarRay is free software: you can redistribute it and/or modify
  it under the terms of the GNU General Public License as published by
  the Free Software Foundation, either version 3 of the License, or
  (at your option) any later version.

  LunarRay is distributed in the hope that it will be useful,
  but WITHOUT ANY WARRANTY; without even the implied warranty of
  MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
  GNU General Public License for more details.

  You should have received a copy of the GNU General Public License
  along with LunarRay.  If not, see <https://www.gnu.org/licenses/>.
]]

-- Core/NpcBridge.lua
-- Bridges LunarRay's C# AI simulation (Entities, StimulusBus, UtilityScorer, DialogueDirector)
-- with Core.ActorMeta and Core.WorldEvents:
--   - Resolves stable NPC/faction social IDs for relationship tracking
--   - Registers npcEmotion / npcTrait / npcTag conditions in Core.WorldEvents
--   - Broadcasts story/relationship changes into StimulusBus for AI appraisal & dialogue
--   - Provides prefab AI helpers (NotifyInteraction, SuggestNarrativeCandidates)

local Session = require("Core.Session")
local ActorMeta = require("Core.ActorMeta")
local WorldEvents = require("Core.WorldEvents")
local WorldEventManager = require("lib.WorldEventManager")

local NpcBridge = {
    _initialized = false,
    _emitStimuli = true,
    _subs = {},
}

local function is_valid_entity(ent)
    if type(ent) ~= "table" and type(ent) ~= "userdata" then
        return false
    end
    if ent.IsValid then
        return ent:IsValid() == true
    end
    return ent.GetId ~= nil
end

local function resolve_entity(entityOrId)
    if is_valid_entity(entityOrId) then
        return entityOrId
    end
    if type(entityOrId) == "string" and entityOrId ~= "" and Entities and Entities.Get then
        local ent = Entities.Get(entityOrId)
        if is_valid_entity(ent) then
            return ent
        end
    end
    return nil
end

local function resolve_entity_position(ent)
    if not ent then return nil end
    if ent.GetPosition then
        local x, y, z = ent:GetPosition()
        if type(x) == "table" then
            return x.x, x.y, x.z
        end
        if type(x) == "number" and type(y) == "number" and type(z) == "number" then
            return x, y, z
        end
    end
    if type(ent.x) == "number" and type(ent.y) == "number" and type(ent.z) == "number" then
        return ent.x, ent.y, ent.z
    end
    return nil
end

local function resolve_actor_position(actorId)
    local player = Session.GetServerPlayer(actorId)
    if player and player.GetPosition then
        local pos, py, pz = player:GetPosition()
        if type(pos) == "table" then
            return pos.x, pos.y, pos.z
        elseif type(pos) == "number" and type(py) == "number" and type(pz) == "number" then
            return pos, py, pz
        end
    end
    if Session.IsStandalone() and Player and type(Player.x) == "number" and type(Player.y) == "number" and type(Player.z) == "number" then
        return Player.x, Player.y, Player.z
    end
    local ent = resolve_entity(actorId)
    if ent then
        return resolve_entity_position(ent)
    end
    return nil
end

--- Resolve the stable social/relationship key for an NPC entity handle or ID.
--- Prefers C# `ent:GetSocialId()`, then `npc:*`/`faction:*` tags, then entity ID.
function NpcBridge.GetSocialId(entityOrId)
    local ent = resolve_entity(entityOrId)
    if ent then
        if ent.GetSocialId then
            local sid = ent:GetSocialId()
            if type(sid) == "string" and sid ~= "" then
                return sid
            end
        end
        if ent.GetTags then
            local tags = ent:GetTags()
            if type(tags) == "table" then
                for i = 1, #tags do
                    local tag = tags[i]
                    if type(tag) == "string" then
                        local lower = tag:lower()
                        if lower:sub(1, 4) == "npc:" or lower:sub(1, 8) == "faction:" then
                            return tag
                        end
                    end
                end
            end
        end
        if ent.GetId then
            return ent:GetId()
        end
    end
    if type(entityOrId) == "string" then
        return entityOrId:match("^%s*(.-)%s*$")
    end
    return ""
end

function NpcBridge.GetRelationship(actorId, entityOrId)
    local socialId = NpcBridge.GetSocialId(entityOrId)
    assert(socialId ~= "", "NpcBridge.GetRelationship requires a valid entity or social ID")
    return ActorMeta.GetRelationship(actorId, socialId)
end

function NpcBridge.AddRelationship(actorId, entityOrId, delta)
    local socialId = NpcBridge.GetSocialId(entityOrId)
    assert(socialId ~= "", "NpcBridge.AddRelationship requires a valid entity or social ID")
    return ActorMeta.AddRelationship(actorId, socialId, delta)
end

function NpcBridge.GetRelationshipTier(actorId, entityOrId)
    local socialId = NpcBridge.GetSocialId(entityOrId)
    assert(socialId ~= "", "NpcBridge.GetRelationshipTier requires a valid entity or social ID")
    return ActorMeta.GetRelationshipTier(actorId, socialId)
end

function NpcBridge.SetEmitStimuli(enabled)
    NpcBridge._emitStimuli = enabled == true
end

function NpcBridge.GetEmitStimuli()
    return NpcBridge._emitStimuli
end

--- Emit a player-targeted interaction stimulus so DialogueDirector evaluates
--- relationship & lore facts for that specific player and NPC.
function NpcBridge.NotifyInteraction(actorId, entityOrId, opts)
    opts = opts or {}
    local ent = resolve_entity(entityOrId)
    if not ent then return false end

    local actor = Session.NormalizeActorId(actorId)
    local targetId = ent:GetId()
    local kind = opts.kind or "player_greet"
    local stimOpts = {
        actorId = actor,
        targetId = targetId,
        entityId = targetId,
        tags = opts.tags or { "social", "interaction" },
        radius = opts.radius or 16,
        intensity = opts.intensity or 0.5,
        loud = opts.loud == true,
    }

    if Entities and Entities.EmitStimulus then
        local ex, ey, ez = resolve_entity_position(ent)
        if ex then
            Entities.EmitStimulus(ex, ey, ez, kind, stimOpts)
            return true
        end
    end
    if ent.EmitStimulus then
        ent:EmitStimulus(kind, stimOpts)
        return true
    end
    return false
end

local function matches_event_filter(eventId, opts)
    if opts.eventIds then
        if opts.eventIds[eventId] == true then
            return true
        end
        for i = 1, #opts.eventIds do
            if opts.eventIds[i] == eventId then
                return true
            end
        end
        return false
    end
    if type(opts.eventPrefix) == "string" and opts.eventPrefix ~= "" then
        return eventId:sub(1, #opts.eventPrefix) == opts.eventPrefix
    end
    return true
end

--- Helper for prefab `on_ai_candidates(ctx)`: adds a `FleeDanger` candidate when
--- relationship is hostile or a `Socialize` approach candidate when a story event is waiting.
function NpcBridge.SuggestNarrativeCandidates(ctx, actorId, opts)
    opts = opts or {}
    if not (ctx and ctx.entity and ctx.AddCandidate) then return nil end
    if type(actorId) ~= "string" or not actorId:find("%S") then return nil end

    local nx, ny, nz = resolve_entity_position(ctx.entity)
    if not nx then return nil end

    local px, py, pz
    if type(opts.playerPos) == "table" then
        px, py, pz = opts.playerPos.x, opts.playerPos.y, opts.playerPos.z
    else
        px, py, pz = resolve_actor_position(actorId)
    end
    if not px then return nil end

    local rel = NpcBridge.GetRelationship(actorId, ctx.entity)
    local fleeThreshold = opts.fleeThreshold or -7
    if rel <= fleeThreshold then
        local dx, dz = nx - px, nz - pz
        local len = math.sqrt(dx * dx + dz * dz)
        if len < 1e-4 then
            dx, dz = 1, 0
        else
            dx, dz = dx / len, dz / len
        end
        local fleeDist = opts.fleeDistance or 10
        ctx:AddCandidate("FleeDanger", opts.fleeLabel or ("Avoid " .. tostring(actorId)), opts.fleeScore or 72, {
            x = nx + dx * fleeDist,
            y = ny,
            z = nz + dz * fleeDist,
            duration = opts.duration or 3.0,
        })
        return "flee"
    end

    local potential = WorldEvents.GetPotential(actorId)
    for i = 1, #potential do
        if matches_event_filter(potential[i].id, opts) then
            ctx:AddCandidate("Socialize", opts.questLabel or ("Approach " .. tostring(actorId)), opts.questScore or 68, {
                x = px,
                y = py,
                z = pz,
                duration = opts.duration or 3.5,
            })
            return "quest"
        end
    end

    return nil
end

local function find_entity_by_social_id(target)
    local direct = resolve_entity(target)
    if direct then return direct end
    if not (Entities and Entities.GetAll and type(target) == "string" and target ~= "") then
        return nil
    end
    local targetLower = target:lower()
    local all = Entities.GetAll()
    if type(all) ~= "table" then return nil end
    for i = 1, #all do
        local ent = all[i]
        if is_valid_entity(ent) and NpcBridge.GetSocialId(ent):lower() == targetLower then
            return ent
        end
    end
    return nil
end

local function eval_npc_emotion(_, cond)
    local ent = resolve_entity(cond.entity)
    if not (ent and ent.GetEmotion) then return false end
    local emo = ent:GetEmotion()
    if type(emo) ~= "table" then return false end
    local val = emo[cond.name]
    if val == nil then return false end
    return WorldEventManager.CompareNumber(val, cond.value, cond.op)
end

local function eval_npc_trait(_, cond)
    local ent = resolve_entity(cond.entity)
    if not (ent and ent.GetTraits) then return false end
    local traits = ent:GetTraits()
    if type(traits) ~= "table" then return false end
    local val = traits[cond.name]
    if val == nil then return false end
    return WorldEventManager.CompareNumber(val, cond.value, cond.op)
end

local function eval_npc_tag(_, cond)
    local ent = resolve_entity(cond.entity)
    if not (ent and ent.HasTag) then return false end
    assert(type(cond.name) == "string" and cond.name ~= "", "npcTag condition requires a tag name")
    local expected = cond.value == nil and true or (cond.value == true)
    return ent:HasTag(cond.name) == expected
end

function NpcBridge.Init(opts)
    if NpcBridge._initialized then return NpcBridge end
    NpcBridge._initialized = true
    opts = opts or {}
    if opts.emitStimuli ~= nil then
        NpcBridge._emitStimuli = opts.emitStimuli == true
    end

    WorldEvents.RegisterCondition("npcEmotion", eval_npc_emotion)
    WorldEvents.RegisterCondition("npcTrait", eval_npc_trait)
    WorldEvents.RegisterCondition("npcTag", eval_npc_tag)

    if Session.IsAuthoritative() then
        NpcBridge._subs[#NpcBridge._subs + 1] = Session.On("game.world_events.triggered", function(ctx)
            if not (NpcBridge._emitStimuli and Entities and Entities.EmitStimulus) then return end
            if type(ctx) ~= "table" or type(ctx.actorId) ~= "string" then return end
            local px, py, pz = resolve_actor_position(ctx.actorId)
            if not px then
                px, py, pz = 0, 0, 0
            end
            Entities.EmitStimulus(px, py, pz, "world_event", {
                actorId = ctx.actorId,
                radius = 24,
                intensity = 0.6,
                tags = { "story", "world_event", tostring(ctx.eventId) },
            })
        end, "core_npc_bridge")

        NpcBridge._subs[#NpcBridge._subs + 1] = Session.On("game.actor_meta.relationship_changed", function(ctx)
            if not (NpcBridge._emitStimuli and Entities and Entities.EmitStimulus) then return end
            if type(ctx) ~= "table" or type(ctx.target) ~= "string" then return end
            local ent = find_entity_by_social_id(ctx.target)
            if not ent then return end
            local ex, ey, ez = resolve_entity_position(ent)
            if not ex then return end
            local delta = (tonumber(ctx.newValue) or 0) - (tonumber(ctx.oldValue) or 0)
            local intensity = math.min(1.0, math.max(0.2, math.abs(delta) / 5.0))
            local tierId = ctx.tier and ctx.tier.id or "neutral"
            Entities.EmitStimulus(ex, ey, ez, "relationship_changed", {
                actorId = ctx.actorId,
                targetId = ent:GetId(),
                entityId = ent:GetId(),
                radius = 16,
                intensity = intensity,
                tags = { "social", delta >= 0 and "friendly" or "hostile", tierId },
            })
        end, "core_npc_bridge")
    end

    return NpcBridge
end

function NpcBridge.Shutdown()
    for i = 1, #NpcBridge._subs do
        Session.Off(NpcBridge._subs[i])
    end
    NpcBridge._subs = {}
    NpcBridge._initialized = false
end

return NpcBridge
