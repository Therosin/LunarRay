-- Run from repository root: lua tests/lua/system_ui.lua
package.path = 'package/Scripts/?.lua;package/Scripts/?/init.lua;' .. package.path
local leases, roots, suppressedBindings = 0, {}, 0
Tokens = { Create = function() return { Acquire = function() leases = leases + 1; local done = false; return function() if not done then leases = leases - 1; done = true end end end } end }
Input = { Suppress = { BindToken = function() suppressedBindings = suppressedBindings + 1 end } }
Screen = { Cursor = { BindToken = function() end }, AddRoot = function(root) table.insert(roots, root) end,
    RemoveRoot = function() end, ClearFocus = function() end }
local inventory = require('Core.Inventory')
local stats = require('Core.Stats')
local hotbar = require('Core.Hotbar')
local inventoryUI = require('GUI.Inventory')
local catalogUI = require('GUI.BuildCatalog')
local hotbarUI = require('GUI.Hotbar')
local catalog = require('Core.Build.Catalog')
local actor = 'player:Player01'
local item = { id = 'helm', name = 'Helmet', equipSlot = 'head', stats = { armor = 2 } }
inventory.Add(actor, 'helm', 1)
inventory.Add(actor, 'unknown_resource', 2)
stats.EnsureDefaults(actor, { hp = 100 })
hotbar.SetSlot(actor, 1, 'unknown_resource')
hotbarUI.Init(actor, function(id) if id == 'helm' then return item end end)
hotbarUI.Refresh()
assert(hotbarUI._titleLabel.text:find('unknown_resource'))
hotbar.SetSlot(actor, 1, 'helm')
hotbarUI.Refresh() -- registered items may omit optional color and category
inventoryUI.Open(actor, function(id) if id == 'helm' then return item end end)
assert(inventoryUI.IsOpen() and leases == 1)
inventoryUI.Refresh()
inventoryUI.Close(); assert(not inventoryUI.IsOpen() and leases == 0 and suppressedBindings == 0)
catalog.Register({ id = 'test_block', name = 'Test Block', kind = 'grid_block' })
catalogUI.Open(actor); assert(catalogUI.IsOpen() and leases == 1)
catalogUI.Refresh(); catalogUI.Close(); assert(leases == 0 and suppressedBindings == 0)
hotbarUI.Destroy()
print('real LunarUI windows and shared hotbar: ok')
