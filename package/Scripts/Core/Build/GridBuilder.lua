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
local Stats = require("Core.Stats")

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

local function normalizeYaw(deg)
    local y = (math.floor(((tonumber(deg) or 0) + 45) / 90) * 90) % 360
    if y < 0 then y = y + 360 end
    return y
end

function GridBuilder.SetYaw(deg)
    GridBuilder._yawDeg = normalizeYaw(deg)
    return GridBuilder._yawDeg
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

-- Multiplayer placement/removal is authoritative: a client-side spawn is
-- local-only (replication flows server -> client), and Inventory.ConsumeAll
-- always fails on a client. So on a client we send the derived placement to
-- the server channel below, which re-validates entry, reach and access from
-- its own catalog and debits the cost there before spawning.
local BUILD_CHANNEL = "lr:build"

--- Voxel cell indices reach C# as `int`. tonumber alone accepts fractions and
--- non-finite values, which the engine binding would truncate or reject
--- mid-call, so cell indices are validated as finite integers here.
local function toCellIndex(v)
    local n = tonumber(v)
    if not n then return nil end
    if n ~= n or n == math.huge or n == -math.huge then return nil end
    if n % 1 ~= 0 then return nil end
    return n
end

local function reachOkForCoords(actor, x, y, z)
    x, y, z = tonumber(x), tonumber(y), tonumber(z)
    if not (x and y and z) then return false, "invalid position" end
    local player = Session.GetServerPlayer(actor)
    local pos = player and player:GetPosition()
    if not pos then return false, "player position unavailable" end
    local reach = GridBuilder._reach + 2 + Stats.Get(actor, "reach_bonus") -- slack for camera-vs-feet offset
    local dx, dy, dz = pos.x - x, pos.y - y, pos.z - z
    if dx * dx + dy * dy + dz * dz <= reach * reach then return true end
    return false, "out of reach"
end

local function reachOkForEntity(actor, entityId, cellX, cellY, cellZ)
    -- Prefer the targeted cell's world position; fall back to the entity origin.
    local ent = Entities and Entities.Get and Entities.Get(entityId)
    if ent and ent.IsValid and ent:IsValid() and cellX ~= nil and ent.GetCellBaseWorldPosition then
        local bx, by, bz = ent:GetCellBaseWorldPosition(cellX, cellY, cellZ)
        if bx ~= nil then return reachOkForCoords(actor, bx, by, bz) end
    end
    return Session.IsWithinReach(actor, entityId, GridBuilder._reach + 2)
end

-- Removal preflight: deleting a grid cell (or the grid itself) can destroy
-- entities attached to it -- directly when the support cell goes, or via the
-- engine's next-tick connectivity prune (EntityManager.Tick) when the cell's
-- component disconnects from the anchor, and recursively when a destroyed
-- child's own attachments go with it. Those attached entities never see a
-- before_remove dispatch on their own, so a stocked chest attached to the
-- grid would be destroyed with its contents stranded. Identify the attached
-- descendants this edit would destroy and dispatch before_remove for each of
-- them BEFORE committing the removal; any cancellation aborts the edit.
--
-- The Lua surface exposes HasVoxel/GetVoxelCount/GetAnchorCell and an
-- attachment's parent grid id, but not its support cell or the occupied-cell
-- set, so affected attachments are identified exactly only when that data
-- proves it: BFS the occupied cells from the anchor (cross-checked against
-- GetVoxelCount), recompute reachability without the removed cell, and match
-- each direct child's support cell by its engine-derived position above the
-- support cell (the default AttachToGrid offset). Whenever anything cannot
-- be proven -- missing APIs, undiscovered occupied cells, unidentified
-- support (e.g. custom attachment offsets) -- fall back to treating every
-- descendant of the grid as affected, which is safe if over-broad.
local NEIGHBORS = { { 1, 0, 0 }, { -1, 0, 0 }, { 0, 1, 0 }, { 0, -1, 0 }, { 0, 0, 1 }, { 0, 0, -1 } }

local function cellKey(x, y, z)
    return tostring(x) .. "," .. tostring(y) .. "," .. tostring(z)
end

local function collectDescendants(root)
    local order, childrenOf = {}, {}
    if not (root and type(root.GetId) == "function" and Entities and type(Entities.GetAll) == "function") then
        return order, childrenOf
    end
    local rootId = root:GetId()
    if type(rootId) ~= "string" then return order, childrenOf end
    local ok, all = pcall(Entities.GetAll)
    if not ok or type(all) ~= "table" then return order, childrenOf end
    for _, e in ipairs(all) do
        if e ~= nil and type(e.GetParentGridId) == "function" and type(e.GetId) == "function" then
            local valid = true
            if type(e.IsValid) == "function" then
                local okValid, v = pcall(function() return e:IsValid() end)
                valid = okValid and v == true
            end
            if valid then
                local parentId = e:GetParentGridId()
                if type(parentId) == "string" then
                    childrenOf[parentId] = childrenOf[parentId] or {}
                    childrenOf[parentId][#childrenOf[parentId] + 1] = e
                end
            end
        end
    end
    local seen, queue = { [rootId] = true }, { rootId }
    while #queue > 0 do
        local id = table.remove(queue, 1)
        for _, child in ipairs(childrenOf[id] or {}) do
            local childId = child:GetId()
            if type(childId) == "string" and not seen[childId] then
                seen[childId] = true
                order[#order + 1] = child
                queue[#queue + 1] = childId
            end
        end
    end
    return order, childrenOf
end

-- Support cell of an attachment placed with the default offset sits exactly
-- one cell below the child's position. Returns the matching occupied cell's
-- key, or nil unless exactly one occupied cell matches.
local function identifySupportCell(gridEnt, child, occupied)
    if type(child.GetPosition) ~= "function" or type(gridEnt.GetCellBaseWorldPosition) ~= "function" then
        return nil
    end
    local cx, cy, cz = child:GetPosition()
    cx, cy, cz = tonumber(cx), tonumber(cy), tonumber(cz)
    if not (cx and cy and cz) then return nil end
    local match, matches = nil, 0
    for key, cell in pairs(occupied) do
        local bx, by, bz = gridEnt:GetCellBaseWorldPosition(cell.x, cell.y + 1, cell.z)
        bx, by, bz = tonumber(bx), tonumber(by), tonumber(bz)
        if bx and by and bz then
            local dx, dy, dz = bx - cx, by - cy, bz - cz
            if dx * dx + dy * dy + dz * dz < 1e-6 then
                match, matches = key, matches + 1
            end
        end
    end
    if matches == 1 then return match end
    return nil
end

-- Direct attachments of gridEnt destroyed by removing cell (rx,ry,rz):
-- supports inside the removed cell's disconnected remainder. Returns nil
-- when the affected set cannot be proven exactly.
local function affectedDirectChildren(gridEnt, direct, rx, ry, rz)
    if type(gridEnt.HasVoxel) ~= "function" or type(gridEnt.GetVoxelCount) ~= "function"
        or type(gridEnt.GetAnchorCell) ~= "function" then
        return nil
    end
    local ax, ay, az = gridEnt:GetAnchorCell()
    ax, ay, az = tonumber(ax), tonumber(ay), tonumber(az)
    if not (ax and ay and az) then return nil end
    local function reachable(excludeKey)
        local visited, queue = {}, {}
        local anchorKey = cellKey(ax, ay, az)
        if anchorKey ~= excludeKey and gridEnt:HasVoxel(ax, ay, az) then
            visited[anchorKey] = { x = ax, y = ay, z = az }
            queue[1] = visited[anchorKey]
        end
        while #queue > 0 do
            local cur = table.remove(queue, 1)
            for _, d in ipairs(NEIGHBORS) do
                local nx, ny, nz = cur.x + d[1], cur.y + d[2], cur.z + d[3]
                local key = cellKey(nx, ny, nz)
                if not visited[key] and key ~= excludeKey and gridEnt:HasVoxel(nx, ny, nz) then
                    visited[key] = { x = nx, y = ny, z = nz }
                    queue[#queue + 1] = visited[key]
                end
            end
        end
        return visited
    end
    local before = reachable(nil)
    local count = 0
    for _ in pairs(before) do count = count + 1 end
    if count ~= gridEnt:GetVoxelCount() then return nil end
    local after = reachable(cellKey(rx, ry, rz))
    local affected = {}
    for _, child in ipairs(direct) do
        local supportKey = identifySupportCell(gridEnt, child, before)
        if supportKey == nil then return nil end
        if not after[supportKey] then affected[child:GetId()] = true end
    end
    return affected
end

-- Dispatches before_remove for every descendant of ent that removing cell
-- (or nil cell: destroying ent itself) would destroy. Returns false and the
-- cancelling handler's reason when any of them vetoes the removal.
local function removalPreflight(actor, ent, cell)
    local order, childrenOf = collectDescendants(ent)
    if #order == 0 then return true end
    local rootId = ent:GetId()
    local targets = order
    if cell ~= nil then
        local direct = childrenOf[rootId] or {}
        local affectedDirect = affectedDirectChildren(ent, direct, cell.x, cell.y, cell.z)
        if affectedDirect ~= nil then
            local keep, queue = {}, {}
            for id in pairs(affectedDirect) do queue[#queue + 1] = id end
            while #queue > 0 do
                local id = table.remove(queue, 1)
                if not keep[id] then
                    keep[id] = true
                    for _, child in ipairs(childrenOf[id] or {}) do
                        queue[#queue + 1] = child:GetId()
                    end
                end
            end
            targets = {}
            for _, desc in ipairs(order) do
                if keep[desc:GetId()] then targets[#targets + 1] = desc end
            end
        end
    end
    for _, desc in ipairs(targets) do
        local ctx = { actorId = actor, entity = desc }
        if not Session.Dispatch("game.build.before_remove", ctx, true) then
            return false, ctx.reason or "Removal cancelled"
        end
    end
    return true
end

local function getNearbyEntities(cx, cy, cz, radius)
    if not Entities then return nil end
    if type(Entities.QueryRadius) == "function" then
        return Entities.QueryRadius(cx, cy, cz, radius)
    end
    if type(Entities.GetAll) == "function" then
        return Entities.GetAll()
    end
    return nil
end

local function isSpaceOccupied(baseX, baseY, baseZ, sx, sy, sz, ignoreEntityId)
    baseX, baseY, baseZ = tonumber(baseX), tonumber(baseY), tonumber(baseZ)
    if not (baseX and baseY and baseZ) then return false end
    sx = tonumber(sx) or 1.0
    sy = tonumber(sy) or 1.0
    sz = tonumber(sz) or 1.0

    local cx = baseX
    local cy = baseY + (sy * 0.5)
    local cz = baseZ
    local radius = math.max(sx, sy, sz) * 0.6 + 0.5

    local candidates = getNearbyEntities(cx, cy, cz, radius)
    if type(candidates) ~= "table" then return false end

    -- Shrink Y slightly so entities resting on top of a surface/grid do not collide across the shared boundary.
    local candMinY = baseY + 0.05
    local candMaxY = baseY + sy - 0.05
    if candMaxY < candMinY then
        candMinY, candMaxY = cy, cy
    end

    local halfX = math.max(0.25, sx * 0.45)
    local halfZ = math.max(0.25, sz * 0.45)

    for _, other in ipairs(candidates) do
        if other and (type(other.IsValid) ~= "function" or other:IsValid()) then
            local otherId = type(other.GetId) == "function" and other:GetId() or nil
            if ignoreEntityId == nil or otherId ~= ignoreEntityId then
                local ox, oy, oz
                if type(other.GetCenter) == "function" then
                    ox, oy, oz = other:GetCenter()
                end
                local px, py, pz
                if type(other.GetPosition) == "function" then
                    px, py, pz = other:GetPosition()
                end
                if ox == nil then ox, oy, oz = px, py, pz end
                if px == nil then px, py, pz = ox, oy, oz end

                if ox ~= nil and math.abs(ox - cx) < halfX and math.abs(oz - cz) < halfZ then
                    local halfH = math.max(0.25, math.abs(oy - py))
                    local otherMinY = math.min(py, oy - halfH)
                    local otherMaxY = math.max(py + 0.25, oy + halfH)
                    if otherMaxY > candMinY and otherMinY < candMaxY then
                        return true
                    end
                end
            end
        end
    end

    return false
end

local function isGridCellOccupied(gridEnt, cx, cy, cz, sx, sy, sz)
    if not gridEnt then return false end
    if type(gridEnt.HasVoxel) == "function" and gridEnt:HasVoxel(cx, cy, cz) then
        return true
    end
    if type(gridEnt.GetCellBaseWorldPosition) == "function" then
        local bx, by, bz = gridEnt:GetCellBaseWorldPosition(cx, cy, cz)
        if bx ~= nil then
            local sc = 1.0
            if sx == nil or sy == nil or sz == nil then
                local _, by2 = gridEnt:GetCellBaseWorldPosition(cx, cy + 1, cz)
                if by2 ~= nil and math.abs(by2 - by) > 0.01 then
                    sc = math.abs(by2 - by)
                end
            end
            local ignoreId = type(gridEnt.GetId) == "function" and gridEnt:GetId() or nil
            return isSpaceOccupied(bx, by, bz, sx or sc, sy or sc, sz or sc, ignoreId)
        end
    end
    return false
end

local function requestBuild(event, payload)
    if not GridBuilder._channel then return false, "build channel unavailable" end
    GridBuilder._channel.RequestServer(event, payload, function(err, res)
        if err or not (res and res.ok) then
            print("[Build] server rejected " .. event .. ": " .. tostring(err or (res and res.error)))
        end
    end)
    return true
end

local function serverPlace(actor, entry, req)
    if entry.kind == "grid_block" and req.mode == "extend" then
        local ent = Entities.Get(req.entityId)
        if not ent or not ent:IsValid() or not ent:HasVoxelGrid() then return false, "grid not found" end
        local x, y, z = toCellIndex(req.x), toCellIndex(req.y), toCellIndex(req.z)
        if not (x and y and z) then return false, "invalid cell" end
        local reachOk, reachErr = reachOkForEntity(actor, req.entityId, x, y, z)
        if not reachOk then return false, reachErr end
        if Access and not Access.Can(actor, ent, "configure") then return false, "Permission denied (configure)." end
        -- PlaceVoxel overwrites an occupied cell and still reports success,
        -- so a build extension must require an empty destination before it
        -- mutates the grid or charges the player. (The overwrite primitive
        -- itself stays available to intentional repaint callers.)
        if isGridCellOccupied(ent, x, y, z, entry.voxelScale, entry.voxelScale, entry.voxelScale) then
            return false, "Cell already occupied."
        end
        if not canAfford(actor, entry) then return false, "Insufficient resources." end
        local ok = ent:PlaceVoxel(x, y, z, entry.brush or "stone")
        if not ok then return false, "Failed to place voxel on grid." end
        if not consumeCost(actor, entry) then
            ent:RemoveVoxel(x, y, z)
            return false, "Resources changed during placement."
        end
        return true, req.entityId
    end

    if entry.kind == "grid_block" and req.mode == "new_grid" then
        local gx, gy, gz = tonumber(req.x), tonumber(req.y), tonumber(req.z)
        local reachOk, reachErr = reachOkForCoords(actor, gx, gy, gz)
        if not reachOk then return false, reachErr end
        local sc = entry.voxelScale or 1.0
        if isSpaceOccupied(gx, gy, gz, sc, sc, sc, nil) then
            return false, "Space already occupied."
        end
        if not canAfford(actor, entry) then return false, "Insufficient resources." end
        local grid = Entities.SpawnBuildableGrid(entry.brush or "stone", gx, gy, gz, {
            yaw = normalizeYaw(req.yaw),
            voxelScale = entry.voxelScale or 1.0,
            enforceConnectivity = entry.enforceConnectivity ~= false,
            owner = actor,
            name = entry.name .. " Grid",
        })
        if not grid then return false, "Failed to create grid." end
        if not consumeCost(actor, entry) then
            Entities.Destroy(grid)
            return false, "Resources changed during placement."
        end
        return true, grid:GetId()
    end

    if entry.kind == "entity" and req.mode == "entity" then
        local sizeSpec = entry.size or { x = 1, y = 1, z = 1 }
        local esx = sizeSpec.x or 1
        local esy = sizeSpec.y or 1
        local esz = sizeSpec.z or 1
        local attachParent = nil
        local cellX, cellY, cellZ = toCellIndex(req.cellX), toCellIndex(req.cellY), toCellIndex(req.cellZ)
        local spawnX, spawnY, spawnZ
        if req.attachEntityId ~= nil then
            attachParent = Entities.Get(req.attachEntityId)
            if not attachParent or not attachParent:IsValid() then return false, "grid not found" end
            if cellX == nil or cellY == nil or cellZ == nil then return false, "invalid cell" end
            local reachOk, reachErr = reachOkForEntity(actor, req.attachEntityId, cellX, cellY, cellZ)
            if not reachOk then return false, reachErr end
            if Access and not Access.Can(actor, attachParent, "configure") then return false, "Permission denied (configure)." end
            -- The server derives the spawn position from the validated parent
            -- cell; client-supplied coordinates are never used for attachments.
            -- If the position cannot be derived, the placement is rejected.
            if type(attachParent.GetCellBaseWorldPosition) ~= "function" then
                return false, "cannot resolve cell position"
            end
            local bx, by, bz = attachParent:GetCellBaseWorldPosition(cellX, cellY + 1, cellZ)
            if bx == nil then return false, "cannot resolve cell position" end
            if isGridCellOccupied(attachParent, cellX, cellY + 1, cellZ, esx, esy, esz) then
                return false, "Space already occupied."
            end
            spawnX, spawnY, spawnZ = bx, by, bz
        else
            spawnX, spawnY, spawnZ = tonumber(req.x), tonumber(req.y), tonumber(req.z)
            local reachOk, reachErr = reachOkForCoords(actor, spawnX, spawnY, spawnZ)
            if not reachOk then return false, reachErr end
            if isSpaceOccupied(spawnX, spawnY, spawnZ, esx, esy, esz, nil) then
                return false, "Space already occupied."
            end
        end
        if not canAfford(actor, entry) then return false, "Insufficient resources." end
        local yaw = normalizeYaw(req.yaw)
        local spawned
        if entry.modelYaml and entry.modelYaml ~= "" then
            spawned = Entities.SpawnModelYaml(entry.modelYaml, spawnX, spawnY, spawnZ, {
                yaw = yaw, voxelScale = entry.voxelScale or 1.0, owner = actor, name = entry.name,
            })
        elseif entry.modelPath and Assets and Assets.ReadAllText then
            spawned = Entities.SpawnModelYaml(Assets.ReadAllText(entry.modelPath), spawnX, spawnY, spawnZ, {
                yaw = yaw, voxelScale = entry.voxelScale or 1.0, owner = actor, name = entry.name,
            })
        elseif entry.prefabId then
            spawned = Entities.Spawn(entry.prefabId, spawnX, spawnY, spawnZ, { yaw = yaw, owner = actor, name = entry.name })
        else
            return false, "Entity catalog entry missing prefabId or model."
        end
        if not spawned then return false, "Failed to spawn entity." end
        if attachParent then
            local attached = Entities.AttachToGrid(spawned, attachParent, cellX, cellY, cellZ, { yaw = yaw })
            if not attached then
                Entities.Destroy(spawned)
                return false, "Failed to attach entity to grid."
            end
        end
        if not consumeCost(actor, entry) then
            Entities.Destroy(spawned)
            return false, "Resources changed during placement."
        end
        return true, spawned:GetId()
    end

    return false, "invalid placement"
end

local function serverRemove(actor, req)
    local ent = Entities and Entities.Get and Entities.Get(req.entityId)
    if not ent or not ent:IsValid() then return false, "entity not found" end
    if Access and not Access.Can(actor, ent, "configure") then return false, "Permission denied (configure)." end
    if req.x ~= nil then
        local x, y, z = toCellIndex(req.x), toCellIndex(req.y), toCellIndex(req.z)
        if not (x and y and z) then return false, "invalid cell" end
        local reachOk, reachErr = reachOkForEntity(actor, req.entityId, x, y, z)
        if not reachOk then return false, reachErr end
        local preOk, preErr = removalPreflight(actor, ent, { x = x, y = y, z = z })
        if not preOk then return false, preErr end
        local removed = ent:RemoveVoxel(x, y, z)
        return removed == true, removed and nil or "Could not remove voxel."
    end
    local reachOk, reachErr = reachOkForEntity(actor, req.entityId)
    if not reachOk then return false, reachErr end
    -- Authoritative before_remove (e.g. Fieldwork's stocked-chest guard)
    -- runs here on the server, where container contents are visible.
    local ctx = { actorId = actor, entity = ent }
    if not Session.Dispatch("game.build.before_remove", ctx, true) then
        return false, ctx.reason or "Removal cancelled"
    end
    -- Destroying the grid recursively destroys everything attached to it;
    -- those descendants get their own before_remove say before we commit.
    local preOk, preErr = removalPreflight(actor, ent, nil)
    if not preOk then return false, preErr end
    local ok = Entities.Destroy(ent)
    return ok == true, ok and nil or "Could not destroy entity."
end

--- Opens the build channel. On a dedicated server this also registers the
--- default catalog and the authoritative place/remove handlers; the server's
--- own creative-mode/reach settings govern cost debiting there. Call from
--- Build.Init (client/standalone) and from the server entry point.
function GridBuilder.Init(opts)
    if GridBuilder._channelInit then return GridBuilder end
    GridBuilder._channelInit = true
    opts = opts or {}
    if opts.creativeMode ~= nil then GridBuilder.SetCreativeMode(opts.creativeMode == true) end
    if opts.reach then GridBuilder._reach = tonumber(opts.reach) or GridBuilder._reach end
    GridBuilder._channel = Session.OpenChannel(BUILD_CHANNEL, "core_build")
    if GridBuilder._channel and Session.IsServer() then
        Catalog.RegisterDefaultPack()
        GridBuilder._channel.Handle("place", function(peerId, req)
            local actor = Session.GetSenderActorId(peerId)
            if not actor or type(req) ~= "table" or type(req.entryId) ~= "string" then
                return { ok = false, error = "invalid" }
            end
            local entry = Catalog.Get(req.entryId)
            if not entry or entry.kind == "tool" or entry.kind == "item" then
                return { ok = false, error = "unknown entry" }
            end
            local ok, err = serverPlace(actor, entry, req)
            return { ok = ok == true, error = not ok and tostring(err) or nil }
        end)
        GridBuilder._channel.Handle("remove", function(peerId, req)
            local actor = Session.GetSenderActorId(peerId)
            if not actor or type(req) ~= "table" or type(req.entityId) ~= "string" then
                return { ok = false, error = "invalid" }
            end
            local ok, err = serverRemove(actor, req)
            return { ok = ok == true, error = not ok and tostring(err) or nil }
        end)
    end
    return GridBuilder
end

function GridBuilder.Shutdown()
    if GridBuilder._channel then GridBuilder._channel.Close() end
    GridBuilder._channel = nil
    GridBuilder._channelInit = false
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
            local occupied = isGridCellOccupied(hit.entity, hit.adjacentCellX, hit.adjacentCellY, hit.adjacentCellZ,
                entry.voxelScale, entry.voxelScale, entry.voxelScale)
            World.Preview.SetGridCell(hit.entity, hit.adjacentCellX, hit.adjacentCellY, hit.adjacentCellZ, {
                valid = canEdit and affordable and not occupied,
                showArrow = false,
                label = occupied and "Space occupied" or (not canEdit and "No Permission" or entry.name),
            })
            return true
        end

        local gx, gy, gz = Entities.SnapToGrid(hit.hitX, hit.hitY, hit.hitZ, hit.normalX, hit.normalY, hit.normalZ)
        local sc = entry.voxelScale or 1.0
        local occupied = isSpaceOccupied(gx, gy, gz, sc, sc, sc, nil)
        World.Preview.SetBox({
            x = gx, y = gy + (sc * 0.5), z = gz,
            sx = sc, sy = sc, sz = sc,
            yaw = GridBuilder._yawDeg,
            valid = affordable and not occupied,
            showArrow = true,
            label = occupied and "Space occupied" or entry.name,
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
                local occupied = isGridCellOccupied(hit.entity, hit.hitCellX, hit.hitCellY + 1, hit.hitCellZ, sx, sy, szz)
                local combinedYaw = ((hit.entity:GetYaw() or 0) + GridBuilder._yawDeg) % 360
                World.Preview.SetBox({
                    x = bx,
                    y = by + (sy * 0.5),
                    z = bz,
                    sx = sx,
                    sy = sy,
                    sz = szz,
                    yaw = combinedYaw,
                    valid = canEdit and affordable and not occupied,
                    showArrow = true,
                    label = occupied and "Space occupied" or (not canEdit and "No Permission" or entry.name),
                })
                return true
            end
        end

        local gx, gy, gz = Entities.SnapToGrid(hit.hitX, hit.hitY, hit.hitZ, hit.normalX, hit.normalY, hit.normalZ)
        local occupied = isSpaceOccupied(gx, gy, gz, sx, sy, szz, nil)
        World.Preview.SetBox({
            x = gx, y = gy + (sy * 0.5), z = gz,
            sx = sx, sy = sy, sz = szz,
            yaw = GridBuilder._yawDeg,
            valid = affordable and not occupied,
            showArrow = true,
            label = occupied and "Space occupied" or entry.name,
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
        -- On a client, affordability is preview-only (UpdatePreview): the
        -- local container cache may be stale, so always forward the request
        -- and let the server authoritatively accept or reject it.
        if Session.IsClient() then
            if hit.kind == "entity" and hit.entity and hit.entity:IsValid()
                and hit.entity:HasVoxelGrid() and hit.adjacentCellX ~= nil then
                local sent = requestBuild("place", {
                    mode = "extend", entryId = entry.id, entityId = hit.entity:GetId(),
                    x = hit.adjacentCellX, y = hit.adjacentCellY, z = hit.adjacentCellZ,
                })
                return sent, sent and "placement requested" or "build channel unavailable"
            end
            local gx, gy, gz = Entities.SnapToGrid(hit.hitX, hit.hitY, hit.hitZ, hit.normalX, hit.normalY, hit.normalZ)
            local sent = requestBuild("place", {
                mode = "new_grid", entryId = entry.id, x = gx, y = gy, z = gz, yaw = GridBuilder._yawDeg,
            })
            return sent, sent and "placement requested" or "build channel unavailable"
        end

        if not canAfford(actor, entry) then
            return false, "Insufficient resources."
        end

        -- Extend an existing buildable grid when aiming at its face
        if hit.kind == "entity" and hit.entity and hit.entity:IsValid()
            and hit.entity:HasVoxelGrid() and hit.adjacentCellX ~= nil then
            if Access and not Access.Can(actor, hit.entity, "configure") then
                return false, "Permission denied (configure)."
            end
            -- Same empty-destination rule as the server path: PlaceVoxel
            -- overwrites occupied cells, so never charge for a repaint via
            -- build extension (and never roll back by deleting that cell).
            if isGridCellOccupied(hit.entity, hit.adjacentCellX, hit.adjacentCellY, hit.adjacentCellZ,
                entry.voxelScale, entry.voxelScale, entry.voxelScale) then
                return false, "Cell already occupied."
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
        local sc = entry.voxelScale or 1.0
        if isSpaceOccupied(gx, gy, gz, sc, sc, sc, nil) then
            return false, "Space already occupied."
        end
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
        -- Same preview-only rule as above: forward and let the server decide.
        if Session.IsClient() then
            local payload = { mode = "entity", entryId = entry.id, yaw = GridBuilder._yawDeg }
            if hit.kind == "entity" and hit.entity and hit.entity:IsValid()
                and hit.entity:HasVoxelGrid() and hit.hitCellX ~= nil then
                payload.attachEntityId = hit.entity:GetId()
                payload.cellX, payload.cellY, payload.cellZ = hit.hitCellX, hit.hitCellY, hit.hitCellZ
                local bx, by, bz = hit.entity:GetCellBaseWorldPosition(hit.hitCellX, hit.hitCellY + 1, hit.hitCellZ)
                payload.x, payload.y, payload.z = bx, by, bz
            else
                payload.x, payload.y, payload.z = Entities.SnapToGrid(hit.hitX, hit.hitY, hit.hitZ, hit.normalX, hit.normalY, hit.normalZ)
            end
            local sent = requestBuild("place", payload)
            return sent, sent and "placement requested" or "build channel unavailable"
        end

        if not canAfford(actor, entry) then
            return false, "Insufficient resources."
        end

        local sizeSpec = entry.size or { x = 1, y = 1, z = 1 }
        local esx = sizeSpec.x or 1
        local esy = sizeSpec.y or 1
        local esz = sizeSpec.z or 1
        local attachParent = nil
        local attachCellX, attachCellY, attachCellZ = nil, nil, nil
        local sx, sy, sz

        if hit.kind == "entity" and hit.entity and hit.entity:IsValid()
            and hit.entity:HasVoxelGrid() and hit.hitCellX ~= nil then
            if Access and not Access.Can(actor, hit.entity, "configure") then
                return false, "Permission denied (configure)."
            end
            if isGridCellOccupied(hit.entity, hit.hitCellX, hit.hitCellY + 1, hit.hitCellZ, esx, esy, esz) then
                return false, "Space already occupied."
            end
            attachParent = hit.entity
            attachCellX, attachCellY, attachCellZ = hit.hitCellX, hit.hitCellY, hit.hitCellZ
            sx, sy, sz = hit.hitX, hit.hitY, hit.hitZ
        else
            sx, sy, sz = Entities.SnapToGrid(hit.hitX, hit.hitY, hit.hitZ, hit.normalX, hit.normalY, hit.normalZ)
            if isSpaceOccupied(sx, sy, sz, esx, esy, esz, nil) then
                return false, "Space already occupied."
            end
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
    if Session.IsClient() then
        -- Never spawn/destroy locally on a client: ask the authority, whose
        -- before_remove hooks see the real container contents (stocked chests).
        local payload = { entityId = target:GetId() }
        if target:HasVoxelGrid() and hit.hitCellX ~= nil then
            payload.x, payload.y, payload.z = hit.hitCellX, hit.hitCellY, hit.hitCellZ
        end
        local sent = requestBuild("remove", payload)
        return sent, sent and "removal requested" or "build channel unavailable"
    end
    if target:HasVoxelGrid() and hit.hitCellX ~= nil then
        local preOk, preErr = removalPreflight(actor, target,
            { x = hit.hitCellX, y = hit.hitCellY, z = hit.hitCellZ })
        if not preOk then return false, preErr end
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
    local preOk, preErr = removalPreflight(actor, target, nil)
    if not preOk then return false, preErr end
    local ok = Entities.Destroy(target)
    if ok and Audio and Audio.Play3D then
        Audio.Play3D("Audio/block_break.wav", tx, ty, tz, { volume = 0.65, pitchJitter = 0.08 })
    end
    return ok, ok and "destroyed_entity" or "Could not destroy entity."
end

return GridBuilder
