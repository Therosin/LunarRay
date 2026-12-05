--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Commands/Audio.lua
-- Console command for inspecting audio bus volumes, muting buses, and testing VFS sound playback.

local Command = require("Core.Command")
local CommandManager = require("Core.Command.Manager")

local function argAt(parsed, index)
    if not parsed then return nil end
    if type(parsed.getArg) == "function" then
        return parsed:getArg(index)
    end
    return parsed[index]
end

local AudioCommand = Command {
    name = "audio",
    summary = "Inspect audio buses, adjust volume/mute, or play a VFS sound",
    usage = "audio [vol <bus> <0..1> | mute <bus> <on|off> | play <vfsPath> | stop]",
    run = function(ctx, args)
        if not Audio then
            ctx:Warn("Audio API unavailable.")
            return
        end

        local raw1 = argAt(args, 1)
        local sub = raw1 ~= nil and tostring(raw1):lower() or nil
        if not sub then
            local st = Audio.GetState()
            ctx:Print(string.format("Audio: enabled=%s device=%s sounds=%d ambients=%d | master=%.2f sfx=%.2f music=%.2f ambient=%.2f ui=%.2f",
                tostring(st.enabled), tostring(st.deviceReady), st.loadedSounds, st.activeAmbients,
                st.master, st.sfx, st.music, st.ambient, st.ui))
            return
        end

        if sub == "vol" or sub == "volume" then
            local bus = argAt(args, 2)
            local v = tonumber(argAt(args, 3))
            if not bus or not v then
                ctx:Warn("Usage: audio vol <master|sfx|music|ambient|ui> <0..1>")
                return
            end
            Audio.SetBusVolume(tostring(bus), v)
            ctx:Print(string.format("Audio bus '%s' volume = %.2f", tostring(bus), Audio.GetBusVolume(tostring(bus))))
        elseif sub == "mute" then
            local bus = argAt(args, 2)
            local flag = argAt(args, 3)
            if not bus then
                ctx:Warn("Usage: audio mute <master|sfx|music|ambient|ui> [on|off]")
                return
            end
            local busStr = tostring(bus)
            local muted
            if flag == nil then
                muted = not Audio.IsMuted(busStr)
            else
                local fs = tostring(flag):lower()
                muted = (fs == "on" or fs == "true" or fs == "1")
            end
            Audio.SetMuted(busStr, muted)
            ctx:Print(string.format("Audio bus '%s' muted = %s", busStr, tostring(Audio.IsMuted(busStr))))
        elseif sub == "play" then
            local path = argAt(args, 2)
            if not path then
                ctx:Warn("Usage: audio play <Audio/file.wav>")
                return
            end
            local ok = Audio.Play(tostring(path))
            ctx:Print(ok and ("Played " .. tostring(path)) or ("Could not play " .. tostring(path)))
        elseif sub == "stop" then
            Audio.StopAll()
            ctx:Print("Stopped all audio.")
        else
            ctx:Warn("Usage: audio [vol <bus> <0..1> | mute <bus> <on|off> | play <vfsPath> | stop]")
        end
    end,
}

CommandManager.Register(AudioCommand)
