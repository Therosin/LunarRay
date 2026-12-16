-- Run from repository root: lua tests/lua/build_resources.lua
package.path = 'package/Scripts/?.lua;package/Scripts/?/init.lua;' .. package.path
local inventory = require('Core.Inventory')
local hotbar = require('Core.Hotbar')
local catalog = require('Core.Build.Catalog')
local builder = require('Core.Build.GridBuilder')
local actor, spawned = 'survivor', 0
Entities = {
    SnapToGrid = function() return 0, 0, 0 end,
    SpawnBuildableGrid = function() spawned = spawned + 1; return { GetId = function() return 'grid' end } end,
}
World = { IsEditMode = function() return false end }
local hit = { kind = 'terrain', hitX = 0, hitY = 0, hitZ = 0, normalX = 0, normalY = 1, normalZ = 0 }
catalog.Register({ id = 'expensive', kind = 'grid_block', cost = { ore = 3 } })
hotbar.SetSlot(actor, 1, 'expensive')
builder.SetCreativeMode(false)
assert(not builder.PrimaryAction(actor, hit) and spawned == 0)
inventory.Add(actor, 'ore', 3)
assert(builder.PrimaryAction(actor, hit) and spawned == 1)
assert(inventory.Count(actor, 'ore') == 0)
builder.SetCreativeMode(true)
assert(builder.PrimaryAction(actor, hit) and spawned == 2)
assert(inventory.Count(actor, 'ore') == 0)
builder.SetCreativeMode(false)
inventory.Add(actor, 'ore', 3)
local destroyed
Entities.SpawnBuildableGrid = function()
    assert(inventory.Remove(actor, 'ore', 1))
    return { id = 'race' }
end
Entities.Destroy = function(grid) destroyed = grid.id end
assert(not builder.PrimaryAction(actor, hit))
assert(destroyed == 'race' and inventory.Count(actor, 'ore') == 2)
-- Build extension must require an empty destination: PlaceVoxel overwrites
-- occupied cells and reports success, so a second extension to the same cell
-- must leave the grid and the inventory untouched (no double charge).
local function makeGrid(cells)
    local g = { id = 'grid1', cells = {}, placedCalls = 0, removedCalls = 0 }
    for _, c in ipairs(cells) do g.cells[c[1] .. ',' .. c[2] .. ',' .. c[3]] = true end
    function g:IsValid() return true end
    function g:GetId() return self.id end
    function g:GetName() return 'Grid' end
    function g:GetPrefabId() return 'build_grid' end
    function g:HasVoxelGrid() return true end
    function g:GetPosition() return 0, 0, 0 end
    function g:GetParentGridId() return nil end
    function g:HasVoxel(x, y, z) return self.cells[x .. ',' .. y .. ',' .. z] == true end
    function g:GetVoxelCount()
        local n = 0
        for _ in pairs(self.cells) do n = n + 1 end
        return n
    end
    function g:GetAnchorCell() return 0, 0, 0 end
    function g:GetCellBaseWorldPosition(x, y, z) return x, y, z end
    function g:PlaceVoxel(x, y, z)
        self.placedCalls = self.placedCalls + 1
        self.cells[x .. ',' .. y .. ',' .. z] = true
        return true
    end
    function g:RemoveVoxel(x, y, z)
        self.removedCalls = self.removedCalls + 1
        if self.cells[x .. ',' .. y .. ',' .. z] then
            self.cells[x .. ',' .. y .. ',' .. z] = nil
            return true
        end
        return false
    end
    return g
end

local extGrid = makeGrid({ { 0, 0, 0 } })
Entities.GetAll = function() return { extGrid } end
inventory.Add(actor, 'ore', 4)
local oreBefore = inventory.Count(actor, 'ore')
local extHit = { kind = 'entity', entity = extGrid, adjacentCellX = 1, adjacentCellY = 0, adjacentCellZ = 0,
    hitX = 0, hitY = 0, hitZ = 0 }
assert(builder.PrimaryAction(actor, extHit), 'first extension to an empty cell must succeed')
assert(extGrid.placedCalls == 1 and inventory.Count(actor, 'ore') == oreBefore - 3)
assert(not builder.PrimaryAction(actor, extHit), 'second extension to the same cell must be rejected')
assert(extGrid.placedCalls == 1, 'rejected extension must not mutate the grid')
assert(inventory.Count(actor, 'ore') == oreBefore - 3, 'rejected extension must not charge again')
local occupiedHit = { kind = 'entity', entity = extGrid, adjacentCellX = 0, adjacentCellY = 0, adjacentCellZ = 0,
    hitX = 0, hitY = 0, hitZ = 0 }
assert(not builder.PrimaryAction(actor, occupiedHit), 'extension onto a pre-occupied cell must be rejected')
assert(extGrid.placedCalls == 1 and inventory.Count(actor, 'ore') == oreBefore - 3)

-- Removing a support cell (or a cell whose removal disconnects the support
-- from the anchor) must consult the attached chest's before_remove guard
-- BEFORE committing. A stocked chest vetoes; an empty one does not.
local Session = require('Core.Session')
Session.On('game.build.before_remove', function(ctx)
    local e = ctx.entity
    if e and type(e.GetPrefabId) == 'function' and e:GetPrefabId() == 'treasure_chest' and e.stocked then
        ctx.cancel, ctx.reason = true, 'Empty the chest before removing it'
    end
end, 'test_chest_guard')
local function makeChest(px, py, pz, stocked)
    local c = { id = 'chest1', stocked = stocked }
    function c:IsValid() return true end
    function c:GetId() return self.id end
    function c:GetName() return 'Chest' end
    function c:GetPrefabId() return 'treasure_chest' end
    function c:GetParentGridId() return 'grid1' end
    function c:GetPosition() return px, py, pz end
    return c
end
local destroyedGrid
Entities.Destroy = function(ent) destroyedGrid = ent:GetId(); return true end
local function removalSetup(chestPos, stocked)
    local g = makeGrid({ { 0, 0, 0 }, { 1, 0, 0 }, { 2, 0, 0 } })
    local chest = makeChest(chestPos[1], chestPos[2], chestPos[3], stocked)
    Entities.GetAll = function() return { g, chest } end
    return g
end
local function cellHit(g, x, y, z)
    return { kind = 'entity', entity = g, hitCellX = x, hitCellY = y, hitCellZ = z, hitX = 0, hitY = 0, hitZ = 0 }
end

-- Support-cell removal, stocked chest: vetoed before any mutation.
local g1 = removalSetup({ 2, 1, 0 }, true)
local ok1, err1 = builder.SecondaryAction(actor, cellHit(g1, 2, 0, 0))
assert(not ok1 and tostring(err1):match('Empty the chest'), 'stocked chest must veto support removal')
assert(g1.removedCalls == 0 and g1:HasVoxel(2, 0, 0), 'vetoed support removal must not mutate the grid')

-- Support-cell removal, empty chest: allowed.
local g2 = removalSetup({ 2, 1, 0 }, false)
assert(builder.SecondaryAction(actor, cellHit(g2, 2, 0, 0)) and g2.removedCalls == 1
    and not g2:HasVoxel(2, 0, 0), 'empty chest must not block support removal')

-- Connectivity pruning: removing the middle cell disconnects the support.
local g3 = removalSetup({ 2, 1, 0 }, true)
local ok3, err3 = builder.SecondaryAction(actor, cellHit(g3, 1, 0, 0))
assert(not ok3 and tostring(err3):match('Empty the chest') and g3.removedCalls == 0,
    'stocked chest must veto removal that disconnects its support')
local g4 = removalSetup({ 2, 1, 0 }, false)
assert(builder.SecondaryAction(actor, cellHit(g4, 1, 0, 0)) and g4.removedCalls == 1,
    'empty chest must not block a disconnecting removal')

-- Unrelated removal with a proven-safe support (anchor) is not vetoed.
local g5 = removalSetup({ 0, 1, 0 }, true)
assert(builder.SecondaryAction(actor, cellHit(g5, 2, 0, 0)) and g5.removedCalls == 1,
    'removing an unrelated leaf cell must not consult the stocked chest')

-- Unidentifiable support (custom offset): conservative fallback consults it.
local g6 = removalSetup({ 9, 9, 9 }, true)
local ok6 = builder.SecondaryAction(actor, cellHit(g6, 2, 0, 0))
assert(not ok6 and g6.removedCalls == 0, 'unidentifiable support must fall back to consulting descendants')

-- Destroying the whole grid recursively destroys attachments: same guard.
local g7 = removalSetup({ 2, 1, 0 }, true)
destroyedGrid = nil
local ok7, err7 = builder.SecondaryAction(actor, { kind = 'entity', entity = g7, hitX = 0, hitY = 0, hitZ = 0 })
assert(not ok7 and tostring(err7):match('Empty the chest') and destroyedGrid == nil,
    'stocked attached chest must veto destroying its grid')
local g8 = removalSetup({ 2, 1, 0 }, false)
destroyedGrid = nil
assert(builder.SecondaryAction(actor, { kind = 'entity', entity = g8, hitX = 0, hitY = 0, hitZ = 0 })
    and destroyedGrid == 'grid1', 'empty attached chest must not block destroying its grid')

print('survival costs and creative placement: ok')
print('build extension empty-cell and attached-chest removal preflight: ok')

-- Same-session placement occupancy checks: preview and placement must reject
-- overlapping entities/grids immediately, not only after world reload.
do
    local lastPreview = nil
    World.Preview = {
        Clear = function() lastPreview = nil end,
        SetBox = function(opts) lastPreview = opts end,
        SetGridCell = function(_ent, _cx, _cy, _cz, opts) lastPreview = opts end,
    }

    local worldEntities = {}
    local nextEntId = 0
    local function makePlacedEntity(prefabId, x, y, z, size)
        nextEntId = nextEntId + 1
        local id = 'placed_' .. tostring(nextEntId)
        local sx = (size and size.x) or 1.0
        local sy = (size and size.y) or 1.0
        local sz = (size and size.z) or 1.0
        local e = {
            id = id,
            prefabId = prefabId,
            x = x, y = y, z = z,
            sx = sx, sy = sy, sz = sz,
        }
        function e:IsValid() return true end
        function e:GetId() return self.id end
        function e:GetName() return prefabId end
        function e:GetPrefabId() return self.prefabId end
        function e:GetYaw() return 0 end
        function e:HasVoxelGrid() return false end
        function e:GetPosition() return self.x, self.y, self.z end
        function e:GetCenter() return self.x, self.y + self.sy * 0.5, self.z end
        return e
    end

    Entities.QueryRadius = function(cx, cy, cz, radius)
        local out = {}
        for _, ent in ipairs(worldEntities) do
            local ox, oy, oz = ent:GetCenter()
            local dx, dy, dz = ox - cx, oy - cy, oz - cz
            if math.sqrt(dx * dx + dy * dy + dz * dz) <= radius + 2.0 then
                out[#out + 1] = ent
            end
        end
        return out
    end
    Entities.GetAll = function() return worldEntities end
    Entities.SnapToGrid = function(hx, hy, hz)
        return math.floor(hx) + 0.5, math.floor(hy), math.floor(hz) + 0.5
    end
    Entities.Spawn = function(prefabId, x, y, z)
        local e = makePlacedEntity(prefabId, x, y, z, { x = 0.6, y = 0.6, z = 0.6 })
        worldEntities[#worldEntities + 1] = e
        return e
    end
    Entities.AttachToGrid = function(ent, parent, cx, cy, cz)
        local bx, by, bz = parent:GetCellBaseWorldPosition(cx, cy + 1, cz)
        ent.x, ent.y, ent.z = bx, by, bz
        return true
    end
    Entities.SpawnBuildableGrid = function(_brush, x, y, z)
        local g = makeGrid({ { 0, 0, 0 } })
        g.id = 'grid_occ_' .. tostring(#worldEntities + 1)
        g.GetYaw = function() return 0 end
        g.GetPosition = function() return x, y, z end
        g.GetCenter = function() return x, y + 0.5, z end
        g.GetCellBaseWorldPosition = function(_self, cx, cy, cz)
            return x + cx, y + cy, z + cz
        end
        worldEntities[#worldEntities + 1] = g
        return g
    end

    catalog.Register({
        id = 'occ_device',
        name = 'Test Device',
        kind = 'entity',
        prefabId = 'occ_device',
        size = { x = 0.6, y = 0.6, z = 0.6 },
    })
    catalog.Register({
        id = 'occ_block',
        name = 'Test Block',
        kind = 'grid_block',
        brush = 'wood',
    })

    builder.SetCreativeMode(true)
    hotbar.SetSlot(actor, 2, 'occ_device')
    hotbar.Select(actor, 2)

    -- 1. Free-placed device occupies its cell immediately in the same session.
    local terrainHit = { kind = 'terrain', hitX = 4.2, hitY = 0.0, hitZ = 4.3, normalX = 0, normalY = 1, normalZ = 0 }
    assert(builder.UpdatePreview(actor, terrainHit) and lastPreview and lastPreview.valid == true,
        'empty terrain spot preview must be valid')
    local okPlace1 = builder.PrimaryAction(actor, terrainHit)
    assert(okPlace1, 'first free device placement must succeed')
    assert(#worldEntities == 1)

    assert(builder.UpdatePreview(actor, terrainHit) and lastPreview and lastPreview.valid == false
        and lastPreview.label == 'Space occupied', 'same spot preview must turn red immediately after placing')
    local okPlace2, errPlace2 = builder.PrimaryAction(actor, terrainHit)
    assert(not okPlace2 and tostring(errPlace2):match('occupied'),
        'second free device placement at same spot must be rejected')
    assert(#worldEntities == 1)

    -- 2. Adjacent empty terrain cell 1m away must still be valid and placeable.
    local adjHit = { kind = 'terrain', hitX = 5.2, hitY = 0.0, hitZ = 4.3, normalX = 0, normalY = 1, normalZ = 0 }
    assert(builder.UpdatePreview(actor, adjHit) and lastPreview and lastPreview.valid == true,
        'adjacent empty terrain spot preview must stay valid')
    assert(builder.PrimaryAction(actor, adjHit) and #worldEntities == 2)

    -- 3. Cannot place a new_grid onto an already occupied terrain spot.
    hotbar.SetSlot(actor, 3, 'occ_block')
    hotbar.Select(actor, 3)
    assert(builder.UpdatePreview(actor, terrainHit) and lastPreview and lastPreview.valid == false
        and lastPreview.label == 'Space occupied', 'new_grid preview on occupied cell must be red')
    local okGridDup = builder.PrimaryAction(actor, terrainHit)
    assert(not okGridDup and #worldEntities == 2, 'new_grid placement on occupied cell must be rejected')

    -- 4. Place a grid at (10, 0, 10), attach a device on cell (0,0,0), then verify:
    --    - attaching another device onto (0,0,0) is red & rejected
    --    - extending a grid block into (0,1,0) (where the device sits) is red & rejected
    --    - attaching a device onto a cell whose (x, y+1, z) already has a voxel is red & rejected
    local gridTerrainHit = { kind = 'terrain', hitX = 10.2, hitY = 0.0, hitZ = 10.2, normalX = 0, normalY = 1, normalZ = 0 }
    assert(builder.PrimaryAction(actor, gridTerrainHit) and #worldEntities == 3)
    local placedGrid = worldEntities[3]

    hotbar.Select(actor, 2)
    local attachHit = { kind = 'entity', entity = placedGrid, hitCellX = 0, hitCellY = 0, hitCellZ = 0,
        hitX = 10.5, hitY = 1.0, hitZ = 10.5 }
    assert(builder.UpdatePreview(actor, attachHit) and lastPreview and lastPreview.valid == true)
    assert(builder.PrimaryAction(actor, attachHit) and #worldEntities == 4)

    assert(builder.UpdatePreview(actor, attachHit) and lastPreview and lastPreview.valid == false
        and lastPreview.label == 'Space occupied', 'duplicate attached device preview must be red')
    local okAttachDup = builder.PrimaryAction(actor, attachHit)
    assert(not okAttachDup and #worldEntities == 4, 'duplicate attached device placement must be rejected')

    hotbar.Select(actor, 3)
    local extendIntoDeviceHit = { kind = 'entity', entity = placedGrid,
        adjacentCellX = 0, adjacentCellY = 1, adjacentCellZ = 0,
        hitX = 10.5, hitY = 1.0, hitZ = 10.5 }
    assert(builder.UpdatePreview(actor, extendIntoDeviceHit) and lastPreview and lastPreview.valid == false
        and lastPreview.label == 'Space occupied', 'grid extend into occupied device cell must be red')
    local okExtIntoDev = builder.PrimaryAction(actor, extendIntoDeviceHit)
    assert(not okExtIntoDev and not placedGrid:HasVoxel(0, 1, 0),
        'grid extend into occupied device cell must be rejected')

    -- Extend grid at (1,0,0) and (1,1,0), then try attaching device on (1,0,0) (blocked by voxel at (1,1,0))
    assert(placedGrid:PlaceVoxel(1, 0, 0))
    assert(placedGrid:PlaceVoxel(1, 1, 0))
    hotbar.Select(actor, 2)
    local attachBlockedByVoxel = { kind = 'entity', entity = placedGrid, hitCellX = 1, hitCellY = 0, hitCellZ = 0,
        hitX = 11.5, hitY = 1.0, hitZ = 10.5 }
    assert(builder.UpdatePreview(actor, attachBlockedByVoxel) and lastPreview and lastPreview.valid == false
        and lastPreview.label == 'Space occupied', 'attach under existing voxel must be red')
    assert(not builder.PrimaryAction(actor, attachBlockedByVoxel) and #worldEntities == 4)

    print('same-session occupancy checks: ok')
end
