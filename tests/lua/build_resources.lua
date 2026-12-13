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
print('survival costs and creative placement: ok')
