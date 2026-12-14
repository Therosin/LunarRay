--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Core/Build/GridBuilder.lua
-- Interactive Lua Grid Builder & Placeable spawner driving World.Preview.*, Entities.*,
-- Access.*, Catalog, Hotbar, and Inventory for optional resource costs.

local Catalog = require("Core.Build.Catalog")
local Hotbar = require("Core.Hotbar")
local Inventory = require("Core.Inventory")
local Session = require("Core.Session")

local GridBuilder = {
    _actorId = "player:Player01",
    _yawDeg = 0,
    _reach = 12.0,
    _creativeMode = true,
}

local function resolveActor(actorId)
    return (type(actorId) == "string" and actorId ~= "") and actorId or GridBuilder._actorId
end

function GridBuilder.SetCreativeMode(enabled)
    GridBuilder._creativeMode = enabled == true
end

function GridBuilder.IsCreativeMode()
    return GridBuilder._creativeMode
end

function GridBuilder.GetYaw()
    return GridBuilder._yawDeg
end

function GridBuilder.SetYaw(deg)
    local y = (math.floor(((tonumber(deg) or 0) + 45) / 90) * 90) % 360
    if y < 0 then y = y + 360 end
    GridBuilder._yawDeg = y
    return y
end

function GridBuilder.Rotate(deltaDeg)
    return GridBuilder.SetYaw(GridBuilder._yawDeg + (tonumber(deltaDeg) or 90))
end

local function canAfford(actor, entry)
    if GridBuilder._creativeMode or not entry or not entry.cost then
        return true
    end
    return Inventory.HasAll(actor, entry.cost)
end

local function consumeCost(actor, entry)
    if GridBuilder._creativeMode or not entry or not entry.cost then
        return true
    end
    return Inventory.ConsumeAll(actor, entry.cost)
end

local function getActiveEntry(actor)
    local itemId = Hotbar.GetActiveItemId(actor)
    if not itemId then return nil end
    return Catalog.Get(itemId)
end

function GridBuilder.UpdatePreview(actorId, hitOverride)
    if not World or not World.Preview then return false end
    if World.IsEditMode and World.IsEditMode() then
        -- The terrain editor is the active mode; it owns the shared preview channel.
        return false
    end
    if Screen and Screen.IsCursorUnlocked and Screen.IsCursorUnlocked() then
        World.Preview.Clear()
        return false
    end

    local actor = resolveActor(actorId)
    local entry = getActiveEntry(actor)
    if not entry then
        World.Preview.Clear()
        return false
    end

    local hit = hitOverride or (World.RaycastFromCamera and World.RaycastFromCamera(GridBuilder._reach))
    if not hit then
        World.Preview.Clear()
        return false
    end

    if entry.kind == "tool" and entry.id == "tool_deconstruct" then
        if hit.kind == "entity" and hit.entity and hit.entity:IsValid() then
            local canDel = not Access or Access.Can(actor, hit.entity, "configure")
            if hit.entity:HasVoxelGrid() and hit.hitCellX ~= nil then
                World.Preview.SetGridCell(hit.entity, hit.hitCellX, hit.hitCellY, hit.hitCellZ, {
                    valid = false,
                    label = canDel and ("Remove " .. hit.entity:GetName()) or "No Permission",
                })
                return true
            end
            local cx, cy, cz = hit.entity:GetCenter()
            World.Preview.SetBox({
                x = cx, y = cy, z = cz,
                sx = 1.05, sy = 1.05, sz = 1.05,
                yaw = hit.entity:GetYaw(),
                valid = false,
                showArrow = false,
                label = canDel and ("Deconstruct " .. hit.entity:GetName()) or "No Permission",
            })
            return true
        end
        World.Preview.Clear()
        return false
    end

    if entry.kind == "grid_block" then
        local affordable = canAfford(actor, entry)
        if hit.kind == "entity" and hit.entity and hit.entity:IsValid()
            and hit.entity:HasVoxelGrid() and hit.adjacentCellX ~= nil then
            local canEdit = not Access or Access.Can(actor, hit.entity, "configure")
            World.Preview.SetGridCell(hit.entity, hit.adjacentCellX, hit.adjacentCellY, hit.adjacentCellZ, {
                valid = canEdit and affordable,
                showArrow = false,
                label = entry.name,
            })
            return true
        end

        local gx, gy, gz = Entities.SnapToGrid(hit.hitX, hit.hitY, hit.hitZ, hit.normalX, hit.normalY, hit.normalZ)
        local sc = entry.voxelScale or 1.0
        World.Preview.SetBox({
            x = gx, y = gy + (sc * 0.5), z = gz,
            sx = sc, sy = sc, sz = sc,
            yaw = GridBuilder._yawDeg,
            valid = affordable,
            showArrow = true,
            label = entry.name,
        })
        return true
    end

    if entry.kind == "entity" then
        local affordable = canAfford(actor, entry)
        local sz = entry.size or { x = 1, y = 1, z = 1 }
        local sx = sz.x or 1
        local sy = sz.y or 1
        local szz = sz.z or 1
        if hit.kind == "entity" and hit.entity and hit.entity:IsValid()
            and hit.entity:HasVoxelGrid() and hit.hitCellX ~= nil then
            local canEdit = not Access or Access.Can(actor, hit.entity, "configure")
            local bx, by, bz = hit.entity:GetCellBaseWorldPosition(hit.hitCellX, hit.hitCellY + 1, hit.hitCellZ)
            if bx ~= nil then
                local combinedYaw = ((hit.entity:GetYaw() or 0) + GridBuilder._yawDeg) % 360
                World.Preview.SetBox({
                    x = bx,
                    y = by + (sy * 0.5),
                    z = bz,
                    sx = sx,
                    sy = sy,
                    sz = szz,
                    yaw = combinedYaw,
                    valid = canEdit and affordable,
                    showArrow = true,
                    label = entry.name,
                })
                return true
            end
        end

        local gx, gy, gz = Entities.SnapToGrid(hit.hitX, hit.hitY, hit.hitZ, hit.normalX, hit.normalY, hit.normalZ)
        World.Preview.SetBox({
            x = gx, y = gy + (sy * 0.5), z = gz,
            sx = sx, sy = sy, sz = szz,
            yaw = GridBuilder._yawDeg,
            valid = affordable,
            showArrow = true,
            label = entry.name,
        })
        return true
    end

    World.Preview.Clear()
    return false
end

function GridBuilder.PrimaryAction(actorId, hitOverride)
    if not Entities then return false, "Entities API unavailable." end
    if World and World.IsEditMode and World.IsEditMode() then return false, "Edit mode active." end
    if Screen and Screen.IsCursorUnlocked and Screen.IsCursorUnlocked() then return false, "Cursor unlocked." end

    local actor = resolveActor(actorId)
    local entry = getActiveEntry(actor)
    if not entry then return false, "No active hotbar item." end

    local hit = hitOverride or (World and World.RaycastFromCamera and World.RaycastFromCamera(GridBuilder._reach))

    -- Custom tool callback or built-in deconstruct tool
    if entry.kind == "tool" then
        if type(entry.onPrimary) == "function" then
            return entry.onPrimary(actor, hit, entry)
        end
        if entry.id == "tool_deconstruct" then
            return GridBuilder.SecondaryAction(actor, hit)
        end
        return false, "Tool has no action."
    end

    if not hit then return false, "No placement target." end

    if entry.kind == "grid_block" then
        if not canAfford(actor, entry) then
            return false, "Insufficient resources."
        end

        -- Extend an existing buildable grid when aiming at its face
        if hit.kind == "entity" and hit.entity and hit.entity:IsValid()
            and hit.entity:HasVoxelGrid() and hit.adjacentCellX ~= nil then
            if Access and not Access.Can(actor, hit.entity, "configure") then
                return false, "Permission denied (configure)."
            end
            local ok = hit.entity:PlaceVoxel(hit.adjacentCellX, hit.adjacentCellY, hit.adjacentCellZ, entry.brush or "stone")
            if ok then
                if not consumeCost(actor, entry) then
                    hit.entity:RemoveVoxel(hit.adjacentCellX, hit.adjacentCellY, hit.adjacentCellZ)
                    return false, "Resources changed during placement."
                end
                if Audio and Audio.Play3D then
                    Audio.Play3D("Audio/block_place.wav", hit.hitX, hit.hitY, hit.hitZ, { volume = 0.65, pitchJitter = 0.08 })
                end
                return true, hit.entity:GetId()
            end
            return false, "Failed to place voxel on grid."
        end

        -- Start a brand new buildable voxel grid on terrain/world
        local gx, gy, gz = Entities.SnapToGrid(hit.hitX, hit.hitY, hit.hitZ, hit.normalX, hit.normalY, hit.normalZ)
        local grid = Entities.SpawnBuildableGrid(entry.brush or "stone", gx, gy, gz, {
            yaw = GridBuilder._yawDeg,
            voxelScale = entry.voxelScale or 1.0,
            enforceConnectivity = entry.enforceConnectivity ~= false,
            owner = actor,
            name = entry.name .. " Grid",
        })
        if not consumeCost(actor, entry) then
            Entities.Destroy(grid)
            return false, "Resources changed during placement."
        end
        if Audio and Audio.Play3D then
            Audio.Play3D("Audio/block_place.wav", gx, gy, gz, { volume = 0.65, pitchJitter = 0.08 })
        end
        return true, grid:GetId()
    end

    if entry.kind == "entity" then
        if not canAfford(actor, entry) then
            return false, "Insufficient resources."
        end

        local attachParent = nil
        local attachCellX, attachCellY, attachCellZ = nil, nil, nil
        local sx, sy, sz

        if hit.kind == "entity" and hit.entity and hit.entity:IsValid()
            and hit.entity:HasVoxelGrid() and hit.hitCellX ~= nil then
            if Access and not Access.Can(actor, hit.entity, "configure") then
                return false, "Permission denied (configure)."
            end
            attachParent = hit.entity
            attachCellX, attachCellY, attachCellZ = hit.hitCellX, hit.hitCellY, hit.hitCellZ
            sx, sy, sz = hit.hitX, hit.hitY, hit.hitZ
        else
            sx, sy, sz = Entities.SnapToGrid(hit.hitX, hit.hitY, hit.hitZ, hit.normalX, hit.normalY, hit.normalZ)
        end

        local spawned
        if entry.modelYaml and entry.modelYaml ~= "" then
            spawned = Entities.SpawnModelYaml(entry.modelYaml, sx, sy, sz, {
                yaw = GridBuilder._yawDeg,
                voxelScale = entry.voxelScale or 1.0,
                owner = actor,
                name = entry.name,
            })
        elseif entry.modelPath and Assets and Assets.ReadAllText then
            local yaml = Assets.ReadAllText(entry.modelPath)
            spawned = Entities.SpawnModelYaml(yaml, sx, sy, sz, {
                yaw = GridBuilder._yawDeg,
                voxelScale = entry.voxelScale or 1.0,
                owner = actor,
                name = entry.name,
            })
        elseif entry.prefabId then
            spawned = Entities.Spawn(entry.prefabId, sx, sy, sz, {
                yaw = GridBuilder._yawDeg,
                owner = actor,
                name = entry.name,
            })
        else
            return false, "Entity catalog entry missing prefabId or model."
        end

        if attachParent and attachCellX ~= nil then
            Entities.AttachToGrid(spawned, attachParent, attachCellX, attachCellY, attachCellZ, {
                yaw = GridBuilder._yawDeg,
            })
        end

        if not consumeCost(actor, entry) then
            Entities.Destroy(spawned)
            return false, "Resources changed during placement."
        end
        if Audio and Audio.Play3D then
            local px, py, pz = spawned:GetPosition()
            Audio.Play3D("Audio/block_place.wav", px, py, pz, { volume = 0.65, pitch = 1.08, pitchJitter = 0.06 })
        end
        return true, spawned:GetId()
    end

    return false, "Unsupported catalog kind."
end

function GridBuilder.SecondaryAction(actorId, hitOverride)
    if not Entities then return false, "Entities API unavailable." end
    if World and World.IsEditMode and World.IsEditMode() then return false, "Edit mode active." end
    if Screen and Screen.IsCursorUnlocked and Screen.IsCursorUnlocked() then return false, "Cursor unlocked." end

    local actor = resolveActor(actorId)
    local hit = hitOverride or (World and World.RaycastFromCamera and World.RaycastFromCamera(GridBuilder._reach))
    if not hit or hit.kind ~= "entity" or not hit.entity or not hit.entity:IsValid() then
        return false, "No entity targeted."
    end

    local target = hit.entity
    if Access and not Access.Can(actor, target, "configure") then
        print("[Build] Permission denied (configure) on " .. target:GetName())
        return false, "Permission denied (configure)."
    end

    local tx, ty, tz = target:GetPosition()
    if target:HasVoxelGrid() and hit.hitCellX ~= nil then
        local removed = target:RemoveVoxel(hit.hitCellX, hit.hitCellY, hit.hitCellZ)
        if removed and Audio and Audio.Play3D then
            Audio.Play3D("Audio/block_break.wav", hit.hitX or tx, hit.hitY or ty, hit.hitZ or tz, { volume = 0.65, pitchJitter = 0.08 })
        end
        return removed, removed and "removed_voxel" or "Could not remove voxel."
    end

    local ctx = { actorId = actor, entity = target }
    if not Session.Dispatch("game.build.before_remove", ctx, true) then
        return false, ctx.reason or "Removal cancelled"
    end
    local ok = Entities.Destroy(target)
    if ok and Audio and Audio.Play3D then
        Audio.Play3D("Audio/block_break.wav", tx, ty, tz, { volume = 0.65, pitchJitter = 0.08 })
    end
    return ok, ok and "destroyed_entity" or "Could not destroy entity."
end

return GridBuilder
