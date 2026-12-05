--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Commands/Save.lua
-- Console commands for saving, loading, listing, and resetting worlds via Save.*.

local Command = require("Core.Command")
local CommandManager = require("Core.Command.Manager")

local SaveCommand = Command {
    name = "save",
    summary = "Save the active world (edited chunks, entities, grids, IO wires, sandboxes, GameKeys)",
    usage = "save",
    run = function(ctx)
        if not Save or not Save.SaveWorld then
            ctx:Error("Save API is not available.")
            return
        end
        local ok, err = Save.SaveWorld()
        if ok then
            ctx:Print(string.format("Saved world '%s' to %s", tostring(Save.GetWorldId()), tostring(Save.GetDataDir())))
        else
            ctx:Error("Save failed: " .. tostring(err))
        end
    end,
}

local function argAt(parsed, index)
    if not parsed then return nil end
    if type(parsed.getArg) == "function" then
        return parsed:getArg(index)
    end
    return parsed[index]
end

local LoadCommand = Command {
    name = "load",
    summary = "Reload the active world or switch to another saved world ID",
    usage = "load [worldId|list]",
    run = function(ctx, args)
        if not Save or not Save.LoadWorld then
            ctx:Error("Save API is not available.")
            return
        end
        local target = argAt(args, 1)
        if target == "list" then
            local worlds = Save.ListWorlds() or {}
            ctx:Print("Saved worlds (" .. tostring(#worlds) .. "): " .. table.concat(worlds, ", "))
            return
        end
        local ok, err = Save.LoadWorld(target ~= nil and tostring(target) or nil)
        if ok then
            ctx:Print(string.format("Loaded world '%s'.", tostring(Save.GetWorldId())))
        else
            ctx:Error("Load failed: " .. tostring(err))
        end
    end,
}

local NewGameCommand = Command {
    name = "newgame",
    summary = "Reset a world cleanly and materialize Assets/InitialData/ if packaged",
    usage = "newgame [worldId]",
    cheat = true,
    run = function(ctx, args)
        if not Save or not Save.NewGame then
            ctx:Error("Save API is not available.")
            return
        end
        local target = argAt(args, 1)
        local ok, err = Save.NewGame(target ~= nil and tostring(target) or nil)
        if ok then
            ctx:Print(string.format("Started new game for world '%s' (InitialData=%s).",
                tostring(Save.GetWorldId()), tostring(Save.HasInitialData())))
        else
            ctx:Error("NewGame failed: " .. tostring(err))
        end
    end,
}

CommandManager.Register(SaveCommand)
CommandManager.Register(LoadCommand)
CommandManager.Register(NewGameCommand)
