--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Optional field workshop. The authority derives placement from the player and terrain.
local Session = require("Core.Session")
local Inventory = require("Core.Inventory")
local Containers = require("Core.Containers")
local Items = require("Core.Items")
local Interaction = require("Core.Interaction")
local Harvesting = require("Core.Harvesting")
local Crafting = require("Core.Crafting")

local Fieldwork = {}
local layout = { "copper_seam", "field_bench", "treasure_chest" }
local cooldown = {}
local removeSub

local function deploy(actor)
    local player = Session.GetServerPlayer(actor)
    local pos = player and player:GetPosition() or (Session.IsStandalone() and Player)
    if not pos then return false, "Player unavailable" end
    local sites = {}
    for i = 1, #layout do
        local x, z = pos.x + (i - 2) * 1.65, pos.z + 2.5
        local hit = World.Raycast(x, pos.y + 2, z, 0, -1, 0, 5)
        if not hit or hit.kind ~= "terrain" or hit.normalY < 0.7 then
            return false, "Find open, level ground on the +Z side of your position"
        end
        sites[i] = hit
    end

    local inv = Inventory.GetContainerId(actor)
    local ok, plan = Containers.PlanRemoval(inv, { { id = "field_kit" } })
    if not ok then return false, plan end
    local spawned = {}
    local placed, reason = pcall(function()
        for i, id in ipairs(layout) do
            local hit = sites[i]
            local ent = Entities.Spawn(id, hit.hitX, hit.hitY, hit.hitZ, { owner = actor })
            if not ent or (ent.IsValid and not ent:IsValid()) then
                error("failed to deploy " .. id, 0)
            end
            spawned[i] = ent
        end
    end)
    -- A partial deploy must roll back every spawned entity so the kit is only
    -- consumed when the whole workshop exists.
    if not placed or not Containers.CommitPlan(inv, plan) then
        for _, entity in ipairs(spawned) do
            if entity then Entities.Destroy(entity) end
        end
        return false, placed and "Field kit no longer available" or tostring(reason)
    end
    return true
end

function Fieldwork.GrantKit(actor)
    if not Session.IsAuthoritative() or PlayerData.Has(actor, "field_kit") then return end
    if Inventory.Add(actor, "field_kit", 1) == 1 then
        PlayerData.Set(actor, "field_kit", { granted = true })
    end
end

function Fieldwork.Init()
    if removeSub then return end
    removeSub = Session.On("game.build.before_remove", function(ctx)
        local ent = ctx and ctx.entity
        if not ent or type(ent.GetPrefabId) ~= "function" or ent:GetPrefabId() ~= "treasure_chest" then return end
        local id = "chest:" .. ctx.entity:GetId()
        if Session.IsAuthoritative() then Containers.Open(id, { entityId = ctx.entity:GetId() }) end
        if Session.IsClient() or next(Containers.GetSlots(id)) then
            ctx.cancel, ctx.reason = true, "Empty the chest before removing it"
        end
    end, "core_fieldwork")
    Items.Register({
        id = "field_kit", name = "Field kit", shortLabel = "KIT", maxStack = 1,
        description = "Use on open ground to deploy a workshop (+Z).",
        onUse = deploy,
    })
    Harvesting.RegisterTarget("copper_seam", {
        requiredToolTag = "pickaxe", minToolTier = 1, lootTable = "harvest_copper",
        drops = { { id = "stone", count = 1 } },
    })
    Interaction.RegisterPrefab("copper_seam", {
        label = "Extract copper and stone", accessAction = "operate",
        onInteract = function(actor)
            if cooldown[actor] then return false, "Extractor cooling down" end
            cooldown[actor] = Tasks.set_timeout(function() cooldown[actor] = nil end, 1000)
            return Harvesting.Harvest(actor, "copper_seam")
        end,
    })
    Crafting.RegisterStation("field_bench", "workbench", { isPrefab = true, accessAction = "operate" })
    Interaction.RegisterPrefab("field_bench", { label = "Use workbench", accessAction = "operate" })
    Interaction.RegisterPrefab("treasure_chest", {
        label = "Open supply chest", accessAction = "operate",
        onInteract = function(actor, target)
            local ok, err = Entities.Interact(Entities.Get(target), actor)
            if not ok then return false, err end
            Containers.Open("chest:" .. target, { entityId = target, capacity = 18, range = 5 })
            return true
        end,
    })
    if Session.IsStandalone() then Fieldwork.GrantKit(Session.GetLocalActorId()) end
end

function Fieldwork.Shutdown()
    if removeSub then Session.Off(removeSub) end
    removeSub = nil
    for _, task in pairs(cooldown) do Tasks.cancel(task) end
    cooldown = {}
end

return Fieldwork
