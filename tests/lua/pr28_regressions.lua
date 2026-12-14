-- Run from the repository root: lua tests/lua/pr28_regressions.lua
-- Regression coverage for PR #28 review findings: Json trailing content,
-- Vitals lethal transitions, cross-actor inventory transfer, co-located
-- timed-craft persistence, and authoritative MP build placement/removal.
package.path = 'package/Scripts/?.lua;package/Scripts/?/init.lua;' .. package.path

-- In-memory PlayerData mock: profiles[file][section] = value, mirroring the
-- engine store where one profile flushes as one atomic file.
local profiles = {}
PlayerData = {
    Get = function(key, section)
        local p = profiles[key]
        return p and p[section] or nil
    end,
    Set = function(key, section, value)
        profiles[key] = profiles[key] or {}
        profiles[key][section] = value
        return true
    end,
    Has = function(key, section)
        local p = profiles[key]
        return p ~= nil and p[section] ~= nil
    end,
}
Tasks = { set_interval = function() return 1 end, cancel = function() end }
Screen = { IsCursorUnlocked = function() return false end }
World = { IsEditMode = function() return false end, Preview = { Clear = function() end } }

-- 1. Json.Decode rejects trailing non-whitespace.
local Json = require('lib.Json')
assert(Json.Decode('{"a":1}').a == 1)
assert(Json.Decode('  [1,2]  ')[2] == 2, 'trailing whitespace stays valid')
assert(Json.Decode('{"a":1} garbage') == nil, 'trailing content must be rejected')
local _, jsonErr = Json.Decode('{"a":1} {"b":2}')
assert(jsonErr ~= nil and jsonErr:match('trailing'), 'expected trailing-content error, got ' .. tostring(jsonErr))
assert(Json.Decode('null') == nil and Json.Decode('nullx') == nil, 'null plus junk must be rejected, not silently null')
print('json trailing content: ok')

-- 2. Vitals: lethal minimum kills via Set, Modify and Tick drain, exactly once.
local Session = require('Core.Session')
local Vitals = require('Core.Vitals')
Vitals.Init()
local diedCount = 0
local diedSub = Session.On('game.vitals.died', function() diedCount = diedCount + 1 end)
local actor = 'player:Patient'
assert(not Vitals.IsDead(actor))
Vitals.Set(actor, 'health', 0)
assert(Vitals.IsDead(actor), 'Set to zero health must kill')
assert(diedCount == 1, 'died dispatched once, got ' .. diedCount)
Vitals.Set(actor, 'health', 0)
assert(diedCount == 1, 'repeated lethal Set must not re-dispatch died')
Vitals.Respawn(actor)
assert(not Vitals.IsDead(actor) and Vitals.Get(actor, 'health') > 0, 'respawn restores life')
Vitals.Modify(actor, 'health', -9999)
assert(Vitals.IsDead(actor) and diedCount == 2, 'Modify past zero must kill')
Vitals.Respawn(actor)
Vitals.RegisterPool({ id = 'doom', defaultMax = 10, drainRate = 100, lethal = true })
Vitals.Set(actor, 'doom', 10)
Vitals.Tick(1)
assert(Vitals.IsDead(actor), 'lethal pool drained to minimum by Tick must kill')
assert(diedCount == 3, 'drain death dispatched once, got ' .. diedCount)
Vitals.Set(actor, 'stamina', 0)
Session.Off(diedSub)
print('vitals lethal transitions: ok')

-- 3. Inventory.Transfer gifts between distinct actors; generic container
-- transfer into another actor's private inventory stays denied.
local Inventory = require('Core.Inventory')
local Containers = require('Core.Containers')
Containers.Init()
Inventory.Init({ starterGear = false })
local giver, receiver = 'player:Giver', 'player:Receiver'
Inventory.Add(giver, 'copper_ore', 3)
assert(Inventory.Transfer(giver, receiver, 'copper_ore', 2), 'authoritative gift must succeed')
assert(Inventory.Count(giver, 'copper_ore') == 1 and Inventory.Count(receiver, 'copper_ore') == 2)
assert(not Inventory.Transfer(giver, receiver, 'copper_ore', 99), 'insufficient funds must fail')
assert(Inventory.Count(giver, 'copper_ore') == 1 and Inventory.Count(receiver, 'copper_ore') == 2,
    'failed transfer must not move items')
local okGeneric = Containers.Transfer(
    Inventory.GetContainerId(giver), Inventory.GetContainerId(receiver), 'copper_ore', 1, giver)
assert(not okGeneric, 'non-trusted transfer into a private inventory must stay denied')
print('cross-actor transfer: ok')

-- 4. Timed craft queues persist into the input container's own profile.
local Crafting = require('Core.Crafting')
Crafting.RegisterRecipe({
    id = 'timed_ingot', name = 'Timed Ingot', craftTime = 5,
    inputs = { { id = 'copper_ore', count = 1 } },
    outputs = { { id = 'copper_ingot', count = 1 } },
})
Crafting.Init()
local invId = Inventory.GetContainerId(giver)
assert(Crafting.Craft('timed_ingot', invId, invId, { actorId = giver }))
local colocated = profiles['container:' .. invId]['crafting_queue']
assert(type(colocated) == 'table' and #colocated == 1 and colocated[1].recipeId == 'timed_ingot',
    'timed job must persist in the input container profile')
local globalStore = profiles['crafting:queues'] and profiles['crafting:queues']['queues']
assert(not (globalStore and globalStore[invId]), 'co-located queue must not also live in the global store')
Crafting.Shutdown()
Crafting.Init()
local adopted = Crafting.GetQueue(invId)
assert(#adopted == 1 and adopted[1].recipeId == 'timed_ingot', 'queue must be adopted from the container profile after restart')
Crafting.Tick(10)
assert(Inventory.Count(giver, 'copper_ingot') == 1, 'adopted job must complete exactly once')
assert(#Crafting.GetQueue(invId) == 0)
local cleared = profiles['container:' .. invId]['crafting_queue']
assert(type(cleared) ~= 'table' or #cleared == 0, 'completed queue section must be cleared, not resurrected')
print('co-located craft queues: ok')

-- 5. MP build placement/removal goes through the authoritative channel.
local sessionStub = {
    _isServer = false, _isClient = true, _channel = nil,
}
local channelStub = { handlers = {}, requests = {} }
channelStub.Handle = function(event, fn) channelStub.handlers[event] = fn end
channelStub.RequestServer = function(event, payload, cb)
    channelStub.requests[#channelStub.requests + 1] = { event = event, payload = payload }
    if cb then cb(nil, { ok = true }) end
end
function channelStub.Close() end
sessionStub.OpenChannel = function() return channelStub end
sessionStub.IsServer = function() return sessionStub._isServer end
sessionStub.IsClient = function() return sessionStub._isClient end
sessionStub.IsAuthoritative = function() return sessionStub._isServer end
sessionStub.GetSenderActorId = function(peer) return peer and 'player:Builder' or nil end
sessionStub.GetServerPlayer = function()
    return { GetPosition = function() return { x = 0, y = 0, z = 0 } end }
end
sessionStub.IsWithinReach = function() return true end
sessionStub.NormalizeActorId = function(id) return id end
sessionStub.Dispatch = function(name, ctx)
    sessionStub._lastDispatch = { name = name, ctx = ctx }
    if sessionStub._cancelNextDispatch then
        sessionStub._cancelNextDispatch = false
        ctx.cancel, ctx.reason = true, 'stocked'
        return false
    end
    return true
end
package.loaded['Core.Session'] = sessionStub

local inventoryStub = { affordable = true, consumed = 0 }
inventoryStub.HasAll = function() return inventoryStub.affordable end
inventoryStub.ConsumeAll = function() inventoryStub.consumed = inventoryStub.consumed + 1; return true end
package.loaded['Core.Inventory'] = inventoryStub
local hotbarStub = { active = 'paid_block' }
package.loaded['Core.Hotbar'] = { GetActiveItemId = function() return hotbarStub.active end }

local spawnedGrids, spawnedEntities, destroyed, placedVoxels, removedVoxels = 0, 0, {}, {}, {}
local fakeGrid = { id = 'grid1' }
function fakeGrid:IsValid() return true end
function fakeGrid:HasVoxelGrid() return true end
function fakeGrid:GetId() return self.id end
function fakeGrid:GetName() return 'Grid' end
function fakeGrid:GetPosition() return 0, 0, 0 end
function fakeGrid:PlaceVoxel(x, y, z) placedVoxels[#placedVoxels + 1] = { x, y, z }; return true end
function fakeGrid:RemoveVoxel(x, y, z) removedVoxels[#removedVoxels + 1] = { x, y, z }; return true end
function fakeGrid:GetCellBaseWorldPosition() return 1, 0, 0 end
local fakeChest = { id = 'chest9' }
function fakeChest:IsValid() return true end
function fakeChest:HasVoxelGrid() return false end
function fakeChest:GetId() return self.id end
function fakeChest:GetName() return 'Chest' end
function fakeChest:GetPosition() return 0, 0, 0 end
Entities = {
    SnapToGrid = function() return 2, 0, 2 end,
    SpawnBuildableGrid = function() spawnedGrids = spawnedGrids + 1; return fakeGrid end,
    Spawn = function() spawnedEntities = spawnedEntities + 1; return fakeChest end,
    SpawnModelYaml = function() spawnedEntities = spawnedEntities + 1; return fakeChest end,
    AttachToGrid = function() end,
    Destroy = function(ent) destroyed[#destroyed + 1] = ent:GetId(); return true end,
    Get = function(id) return id == 'grid1' and fakeGrid or (id == 'chest9' and fakeChest or nil) end,
}
Access = { Can = function() return true end }

local Catalog = require('Core.Build.Catalog')
Catalog.Register({ id = 'paid_block', name = 'Paid Block', kind = 'grid_block', brush = 'stone', cost = { ore = 1 } })
Catalog.Register({ id = 'dev1', name = 'Device', kind = 'entity', prefabId = 'dev1' })
Catalog.Register({ id = 'tool_deconstruct', name = 'Deconstruct', kind = 'tool' })
local GridBuilder = require('Core.Build.GridBuilder')
GridBuilder.SetCreativeMode(false)

local terrainHit = { kind = 'terrain', hitX = 2, hitY = 0, hitZ = 2, normalX = 0, normalY = 1, normalZ = 0 }
GridBuilder.Init()
assert(GridBuilder.PrimaryAction('player:Builder', terrainHit), 'client placement request must be accepted optimistically')
assert(spawnedGrids == 0, 'client must not spawn locally in MP')
assert(#channelStub.requests == 1 and channelStub.requests[1].event == 'place'
    and channelStub.requests[1].payload.mode == 'new_grid'
    and channelStub.requests[1].payload.entryId == 'paid_block', 'client must request authoritative new_grid placement')
inventoryStub.affordable = false
assert(GridBuilder.PrimaryAction('player:Builder', terrainHit), 'client forwards even when the local preview says unaffordable; the server decides')
assert(#channelStub.requests == 2, 'local affordability must not suppress the authoritative request')
inventoryStub.affordable = true
local extendHit = { kind = 'entity', entity = fakeGrid, adjacentCellX = 1, adjacentCellY = 2, adjacentCellZ = 3 }
assert(GridBuilder.PrimaryAction('player:Builder', extendHit))
assert(channelStub.requests[3].payload.mode == 'extend' and channelStub.requests[3].payload.entityId == 'grid1')
hotbarStub.active = 'dev1'
assert(GridBuilder.PrimaryAction('player:Builder', terrainHit))
assert(channelStub.requests[4].payload.mode == 'entity' and channelStub.requests[4].payload.entryId == 'dev1')
assert(spawnedEntities == 0, 'client must not spawn devices locally in MP')
hotbarStub.active = 'tool_deconstruct'
sessionStub._lastDispatch = nil
assert(GridBuilder.SecondaryAction('player:Builder', { kind = 'entity', entity = fakeChest }))
assert(channelStub.requests[5].event == 'remove' and channelStub.requests[5].payload.entityId == 'chest9'
    and channelStub.requests[5].payload.x == nil, 'chest removal must go to the server without voxel coords')
assert(sessionStub._lastDispatch == nil, 'client must not run before_remove locally (it cannot see contents)')

-- Server side: handlers validate, debit and spawn.
GridBuilder.Shutdown()
channelStub.handlers, channelStub.requests = {}, {}
sessionStub._isServer, sessionStub._isClient = true, false
GridBuilder.Init()
local place, remove = channelStub.handlers.place, channelStub.handlers.remove
assert(place and remove, 'server must register place/remove handlers')
inventoryStub.affordable = false
local denied = place('peer1', { mode = 'new_grid', entryId = 'paid_block', x = 2, y = 0, z = 2 })
assert(not denied.ok and denied.error:match('Insufficient'), 'server must reject unaffordable placement')
assert(spawnedGrids == 0)
inventoryStub.affordable = true
local placed = place('peer1', { mode = 'new_grid', entryId = 'paid_block', x = 2, y = 0, z = 2, yaw = 90 })
assert(placed.ok and spawnedGrids == 1 and inventoryStub.consumed == 1, 'server must spawn and debit cost together')
local extended = place('peer1', { mode = 'extend', entryId = 'paid_block', entityId = 'grid1', x = 4, y = 5, z = 6 })
assert(extended.ok and #placedVoxels == 1, 'server must extend the authoritative grid')
local removed = remove('peer1', { entityId = 'chest9' })
assert(removed.ok and destroyed[#destroyed] == 'chest9', 'empty chest removal must succeed on the server')
sessionStub._cancelNextDispatch = true
local stocked = remove('peer1', { entityId = 'chest9' })
assert(not stocked.ok and stocked.error == 'stocked', 'stocked chest removal must be cancelled by server before_remove')
print('authoritative build channel: ok')

print('pr28 regressions: ok')
