--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Commands/Build.lua
-- Console commands for the Placeables Catalog, persisted Inventory, and GridBuilder mode.

local Command = require("Core.Command")
local CommandManager = require("Core.Command.Manager")
local Catalog = require("Core.Build.Catalog")
local GridBuilder = require("Core.Build.GridBuilder")
local Inventory = require("Core.Inventory")

local function argAt(parsed, index)
    if not parsed then return nil end
    if type(parsed.getArg) == "function" then
        return parsed:getArg(index)
    end
    return parsed[index]
end

local CatalogCommand = Command {
    name = "catalog",
    summary = "List registered buildable/placeable catalog entries (optionally filtered by category)",
    usage = "catalog [category]",
    run = function(ctx, args)
        Catalog.RegisterDefaultPack()
        local cat = argAt(args, 1)
        local items = Catalog.List(cat)
        ctx:Print(string.format("Catalog (%d entries%s):", #items, cat and (" in " .. cat) or ""))
        for _, e in ipairs(items) do
            ctx:Print(string.format("  %-20s [%s] (%s) - %s", e.id, e.category, e.kind, e.name))
        end
    end,
}

local GiveCommand = Command {
    name = "give",
    summary = "Add an item to a player's persisted inventory: give <itemId> [qty] [actorId]",
    usage = "give <itemId> [qty] [actorId]",
    cheat = true,
    run = function(ctx, args)
        local itemId = argAt(args, 1)
        if not itemId or itemId == "" then
            ctx:Warn("Usage: give <itemId> [qty] [actorId]")
            return
        end
        local qty = math.max(1, math.floor(tonumber(argAt(args, 2)) or 1))
        local rawActor = argAt(args, 3)
        local actor = (rawActor and rawActor ~= "") and tostring(rawActor) or "player:Player01"
        local total = Inventory.Add(actor, tostring(itemId), qty)
        ctx:Print(string.format("Gave %dx '%s' to %s (now %d).", qty, tostring(itemId), actor, total))
    end,
}

local BuildModeCommand = Command {
    name = "buildmode",
    summary = "Switch GridBuilder between creative (free placement) and survival (inventory costs)",
    usage = "buildmode [creative|survival]",
    run = function(ctx, args)
        local rawMode = argAt(args, 1)
        local mode = rawMode ~= nil and tostring(rawMode):lower() or nil
        if mode == "creative" or mode == "free" then
            GridBuilder.SetCreativeMode(true)
        elseif mode == "survival" or mode == "cost" then
            GridBuilder.SetCreativeMode(false)
        end
        ctx:Print("GridBuilder mode: " .. (GridBuilder.IsCreativeMode() and "creative" or "survival"))
    end,
}

CommandManager.Register(CatalogCommand)
CommandManager.Register(GiveCommand)
CommandManager.Register(BuildModeCommand)
