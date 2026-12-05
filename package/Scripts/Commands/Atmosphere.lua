--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Commands/Atmosphere.lua
-- Console commands for inspecting and tuning time-of-day, directional shadows, and atmospheric height fog.

local Command = require("Core.Command")
local CommandManager = require("Core.Command.Manager")

local function argAt(parsed, index)
    if not parsed then return nil end
    if type(parsed.getArg) == "function" then
        return parsed:getArg(index)
    end
    return parsed[index]
end

local TimeCommand = Command {
    name = "time",
    summary = "Inspect or change world time of day and day/night cycle speed",
    usage = "time [hours | dawn | noon | dusk | night | scale <hrsPerSec> | pause]",
    run = function(ctx, args)
        if not Atmosphere then
            ctx:Warn("Atmosphere API unavailable.")
            return
        end

        local raw1 = argAt(args, 1)
        local sub = raw1 ~= nil and tostring(raw1):lower() or nil
        if not sub then
            local st = Atmosphere.GetState()
            ctx:Print(string.format("Time: %.2f h | scale=%.4f h/s | sunY=%.2f", st.timeOfDay, st.timeScale, st.sunY))
            return
        end

        if sub == "dawn" then
            Atmosphere.SetTimeOfDay(6.25)
        elseif sub == "noon" then
            Atmosphere.SetTimeOfDay(12.0)
        elseif sub == "dusk" or sub == "sunset" then
            Atmosphere.SetTimeOfDay(17.75)
        elseif sub == "night" or sub == "midnight" then
            Atmosphere.SetTimeOfDay(0.5)
        elseif sub == "pause" then
            Atmosphere.SetTimeScale(0)
            ctx:Print("Paused time progression.")
            return
        elseif sub == "scale" then
            local s = tonumber(argAt(args, 2))
            if not s then
                ctx:Warn("Usage: time scale <hoursPerSec>")
                return
            end
            Atmosphere.SetTimeScale(s)
            ctx:Print(string.format("Time scale set to %.4f hours/sec.", Atmosphere.GetTimeScale()))
            return
        else
            local h = tonumber(sub)
            if not h then
                ctx:Warn("Usage: time [hours | dawn | noon | dusk | night | scale <hrsPerSec> | pause]")
                return
            end
            Atmosphere.SetTimeOfDay(h)
        end

        ctx:Print(string.format("Time of day set to %.2f h.", Atmosphere.GetTimeOfDay()))
    end,
}

local ShadowsCommand = Command {
    name = "shadows",
    summary = "Toggle or tune directional shadow map quality and independent shadow radius",
    usage = "shadows [on | off | dist <units> | strength <0..1> | size <512..4096>]",
    run = function(ctx, args)
        if not Atmosphere then
            ctx:Warn("Atmosphere API unavailable.")
            return
        end

        local raw1 = argAt(args, 1)
        local sub = raw1 ~= nil and tostring(raw1):lower() or nil
        if not sub then
            local st = Atmosphere.GetState()
            ctx:Print(string.format("Shadows: enabled=%s | size=%d | dist=%.1f | strength=%.2f",
                tostring(st.shadowsEnabled), st.shadowMapSize, st.shadowDistance, st.shadowStrength))
            return
        end

        if sub == "on" or sub == "true" then
            Atmosphere.SetShadowsEnabled(true)
        elseif sub == "off" or sub == "false" then
            Atmosphere.SetShadowsEnabled(false)
        elseif sub == "dist" or sub == "distance" then
            local d = tonumber(argAt(args, 2))
            if d then Atmosphere.SetShadowDistance(d) end
        elseif sub == "strength" then
            local s = tonumber(argAt(args, 2))
            if s then Atmosphere.SetShadowStrength(s) end
        elseif sub == "size" then
            local sz = tonumber(argAt(args, 2))
            if sz then Atmosphere.SetShadowMapSize(math.floor(sz)) end
        else
            ctx:Warn("Usage: shadows [on | off | dist <units> | strength <0..1> | size <512..4096>]")
            return
        end

        local st = Atmosphere.GetState()
        ctx:Print(string.format("Shadows: enabled=%s | size=%d | dist=%.1f | strength=%.2f",
            tostring(st.shadowsEnabled), st.shadowMapSize, st.shadowDistance, st.shadowStrength))
    end,
}

local FogCommand = Command {
    name = "fog",
    summary = "Toggle or tune atmospheric height & distance fog",
    usage = "fog [on | off | density <0..0.08> | falloff <0..0.25> | base <y>]",
    run = function(ctx, args)
        if not Atmosphere then
            ctx:Warn("Atmosphere API unavailable.")
            return
        end

        local raw1 = argAt(args, 1)
        local sub = raw1 ~= nil and tostring(raw1):lower() or nil
        if not sub then
            local st = Atmosphere.GetState()
            ctx:Print(string.format("Fog: enabled=%s | density=%.4f | falloff=%.4f | baseY=%.1f",
                tostring(st.fogEnabled), st.fogDensity, st.fogHeightFalloff, st.fogBaseHeight))
            return
        end

        if sub == "on" or sub == "true" then
            Atmosphere.SetFog({ enabled = true })
        elseif sub == "off" or sub == "false" then
            Atmosphere.SetFog({ enabled = false })
        elseif sub == "density" then
            local v = tonumber(argAt(args, 2))
            if v then Atmosphere.SetFog({ density = v }) end
        elseif sub == "falloff" then
            local v = tonumber(argAt(args, 2))
            if v then Atmosphere.SetFog({ heightFalloff = v }) end
        elseif sub == "base" then
            local v = tonumber(argAt(args, 2))
            if v then Atmosphere.SetFog({ baseHeight = v }) end
        else
            ctx:Warn("Usage: fog [on | off | density <0..0.08> | falloff <0..0.25> | base <y>]")
            return
        end

        local st = Atmosphere.GetState()
        ctx:Print(string.format("Fog: enabled=%s | density=%.4f | falloff=%.4f | baseY=%.1f",
            tostring(st.fogEnabled), st.fogDensity, st.fogHeightFalloff, st.fogBaseHeight))
    end,
}

CommandManager.Register(TimeCommand)
CommandManager.Register(ShadowsCommand)
CommandManager.Register(FogCommand)
