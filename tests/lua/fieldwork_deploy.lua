-- Run from the repository root: lua tests/lua/fieldwork_deploy.lua
-- Field workshop deployment is all-or-nothing: a partial spawn must roll back
-- every entity and must not consume the field kit.
package.path = 'package/Scripts/?.lua;package/Scripts/?/init.lua;' .. package.path

local kit = 1
local kitConsumed = false
local destroyed, spawned = {}, {}
local failOnPrefab = nil
local registeredItem = nil

local sessionStub = {
    IsAuthoritative = function() return true end,
    IsStandalone = function() return false end,
    IsServer = function() return true end,
    IsClient = function() return false end,
    NormalizeActorId = function(a) return a end,
    GetSenderActorId = function() return 'player:P' end,
    GetServerPlayer = function()
        return { GetPosition = function() return { x = 0, y = 0, z = 0 } end }
    end,
    Dispatch = function() return true end,
    On = function() return 1 end,
    Off = function() end,
}
package.loaded['Core.Session'] = sessionStub

package.loaded['Core.Inventory'] = {
    GetContainerId = function(actor) return 'inv:' .. tostring(actor) end,
    Add = function() return 1 end,
}

package.loaded['Core.Containers'] = {
    PlanRemoval = function(_, reqs)
        local need = (reqs and reqs[1] and reqs[1].count) or 1
        if kit >= need then return true, { reserved = need } end
        return false, 'missing field kit'
    end,
    CommitPlan = function()
        if kit <= 0 then return false, 'missing field kit' end
        kit = kit - 1
        kitConsumed = true
        return true
    end,
    GetSlots = function() return {} end,
    Open = function() end,
}

package.loaded['Core.Items'] = {
    Register = function(def) registeredItem = def end,
    Get = function() return nil end,
}
package.loaded['Core.Interaction'] = {
    RegisterPrefab = function() end,
}
package.loaded['Core.Harvesting'] = {
    RegisterTarget = function() end,
    Harvest = function() return true end,
}
package.loaded['Core.Crafting'] = {
    RegisterStation = function() end,
}

local function newEntity(prefabId)
    local e = { id = prefabId .. '#' .. (#spawned + 1) }
    function e.IsValid() return true end
    function e.GetId(self) return self.id end
    function e.GetPrefabId(self) return prefabId end
    return e
end

Entities = {
    Spawn = function(prefabId)
        if failOnPrefab == prefabId then return nil end
        local e = newEntity(prefabId)
        spawned[#spawned + 1] = e
        return e
    end,
    Destroy = function(ent)
        destroyed[#destroyed + 1] = ent and ent.id or 'nil'
        return true
    end,
    Interact = function() return true end,
    Get = function() return nil end,
}

World = {
    Raycast = function()
        return { kind = 'terrain', normalY = 1.0, hitX = 1, hitY = 0, hitZ = 2 }
    end,
}
Tasks = { set_timeout = function() return 1 end, cancel = function() end }
PlayerData = {
    Get = function() return nil end,
    Has = function() return false end,
    Set = function() end,
}
Access = { Can = function() return true end }

local Fieldwork = require('Core.Fieldwork')
Fieldwork.Init()
assert(type(registeredItem) == 'table' and type(registeredItem.onUse) == 'function',
    'Fieldwork.Init must register the field kit item')

-- Happy path: three sites spawn, the kit is consumed, nothing is rolled back.
assert(registeredItem.onUse('player:P') == true, 'a clean deploy must succeed')
assert(#spawned == 3, 'expected three workshop entities, got ' .. #spawned)
assert(#destroyed == 0, 'a clean deploy must not destroy anything')
assert(kitConsumed and kit == 0, 'the field kit must be consumed exactly once')

-- Partial spawn: the third site fails, so the first two must be rolled back
-- and the kit must survive.
kit, kitConsumed, spawned, destroyed = 1, false, {}, {}
failOnPrefab = 'field_bench'
local ok, err = registeredItem.onUse('player:P')
assert(ok ~= true, 'a partial deploy must fail')
assert(tostring(err):match('failed to deploy'), 'expected a deploy error, got ' .. tostring(err))
assert(#spawned == 1, 'one site spawned before the failure, got ' .. #spawned)
assert(#destroyed == 1, 'every already-spawned site must be rolled back, got ' .. #destroyed)
assert(kitConsumed == false and kit == 1, 'a failed deploy must not consume the field kit')

-- Ground rejection happens before any spawn or debit.
kit, kitConsumed, spawned, destroyed = 1, false, {}, {}
failOnPrefab = nil
local savedRaycast = World.Raycast
World.Raycast = function() return nil end
local groundOk, groundErr = registeredItem.onUse('player:P')
assert(groundOk ~= true and tostring(groundErr):match('open, level ground'),
    'unusable ground must reject before spending anything, got ' .. tostring(groundErr))
assert(#spawned == 0 and kitConsumed == false, 'a rejected site must not spawn or consume')
World.Raycast = savedRaycast

print('field workshop deploy rollback: ok')
