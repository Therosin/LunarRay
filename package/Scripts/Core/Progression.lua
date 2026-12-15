--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- XP is a base stat. Level gates read that same value on the authority and
-- from the owning client's Stats snapshot. Equipment cannot grant levels.
local Session = require("Core.Session")
local Stats = require("Core.Stats")

local Progression = {}
local tracks = {}

local function positiveInteger(n)
    return type(n) == "number" and n > 0 and n % 1 == 0 and n <= 9007199254740991
end

--- thresholds[i] is the cumulative XP needed to reach level i, starting at level zero.
function Progression.RegisterTrack(id, spec)
    assert(type(id) == "string" and id:match("^[a-z][a-z0-9_]*$"), "invalid track id")
    assert(not tracks[id], "duplicate progression track: " .. id)
    local thresholds = {}
    for i, xp in ipairs(spec.thresholds) do
        assert(positiveInteger(xp) and xp > (thresholds[i - 1] or 0), "expected increasing XP thresholds")
        thresholds[i] = xp
    end
    assert(#thresholds > 0, "expected at least one XP threshold")
    local bonuses = {}
    for stat, amount in pairs(spec.perLevel or {}) do
        assert(type(stat) == "string" and stat ~= "" and type(amount) == "number"
            and math.abs(amount) < math.huge, "invalid per-level bonus")
        bonuses[stat] = amount
    end
    tracks[id] = { name = spec.name or id, thresholds = thresholds, bonuses = bonuses }
end

local function levelAt(track, xp)
    local level = 0
    while track.thresholds[level + 1] and xp >= track.thresholds[level + 1] do
        level = level + 1
    end
    return level
end

--- Returns level, total XP and the next threshold (nil at maximum level).
function Progression.Get(actorId, id)
    local track = assert(tracks[id], "unknown progression track")
    local xp = Stats.GetBase(actorId, "xp:" .. id)
    local level = levelAt(track, xp)
    return level, xp, track.thresholds[level + 1]
end

--- Returns a condition usable directly by recipes and harvest targets.
function Progression.Requires(id, level)
    local track = assert(tracks[id], "unknown progression track")
    assert(positiveInteger(level) and track.thresholds[level], "invalid required level")
    return function(actorId)
        if type(actorId) ~= "string" or not actorId:find("%S") then return false, "requires an actor" end
        local current, xp = Progression.Get(actorId, id)
        if current >= level then return true end
        return false, string.format("Requires %s %d (%d/%d XP)", track.name, level, xp, track.thresholds[level])
    end
end

function Progression.Reconcile(actorId, id)
    if not Session.IsAuthoritative() then return end
    local level = Progression.Get(actorId, id)
    local values = {}
    for stat, bonus in pairs(tracks[id].bonuses) do values[stat] = bonus * level end
    Stats.ReplaceModifiers(actorId, "progression:" .. id, values)
end

function Progression.Award(actorId, id, amount)
    if not Session.IsAuthoritative() then return false, "not authoritative" end
    if type(actorId) ~= "string" or not actorId:find("%S") then return false, "requires an actor" end
    local track = tracks[id]
    if not track or not positiveInteger(amount) then return false, "invalid XP award" end

    local actor = Session.NormalizeActorId(actorId)
    local previous, xp = Progression.Get(actor, id)
    local total = math.min(track.thresholds[#track.thresholds], xp + amount)
    if total <= xp then return true, previous end

    local level = levelAt(track, total)
    Stats.SetBase(actor, "xp:" .. id, total)
    if level > previous then
        Progression.Reconcile(actor, id)
        Session.Dispatch("game.progression.level_up", {
            actorId = actor, track = id, previousLevel = previous, level = level, xp = total,
        }, false)
    end
    return true, level
end

return Progression
