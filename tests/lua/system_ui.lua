-- Run from repository root: lua tests/lua/system_ui.lua
package.path = 'package/Scripts/?.lua;package/Scripts/?/init.lua;' .. package.path
-- Model both gates by token claim count: Acquire raises a token's claims, and releasing the
-- returned lease lowers them, so closing a window must leave Screen.Cursor and Input.Suppress empty.
local leases, roots, suppressedBindings = 0, {}, 0
local cursorTokens, suppressTokens = {}, {}
Tokens = { Create = function(name)
    assert(type(name) == 'string' and name ~= '', 'Tokens.Create requires a non-empty name')
    local token = { name = name, claims = 0 }
    function token:Acquire()
        leases = leases + 1
        self.claims = self.claims + 1
        local done = false
        return function()
            if done then return end
            done = true
            leases = leases - 1
            self.claims = self.claims - 1
        end
    end
    return token
end }
Input = { Suppress = { BindToken = function(token)
    suppressedBindings = suppressedBindings + 1
    table.insert(suppressTokens, token)
end } }
Screen = { Cursor = { BindToken = function(token) table.insert(cursorTokens, token) end },
    AddRoot = function(root) table.insert(roots, root) end,
    RemoveRoot = function() end, ClearFocus = function() end }
local function claims(tokens)
    local total = 0
    for _, token in ipairs(tokens) do total = total + (token.claims or 0) end
    return total
end

local items = require('Core.Items')
local inventory = require('Core.Inventory')
local stats = require('Core.Stats')
local hotbar = require('Core.Hotbar')
local inventoryUI = require('GUI.Inventory')
local catalogUI = require('GUI.BuildCatalog')
local hotbarUI = require('GUI.Hotbar')
local catalog = require('Core.Build.Catalog')
local actor = 'player:Player01'

local tile = 'Textures/Atlas/LunarRay/indicator-lamps.png#1,0@2x4'
local item = items.Register({ id = 'helm', icon = tile, name = 'Helmet', equipSlot = 'head', stats = { armor = 2 } })
local mixed = items.Register({ id = 'Helm_Case', name = 'Mixed Helmet', equipSlot = 'head' })
local function resolveItem(id)
    if id == 'helm' then return item end
    if id == 'helm_case' then return mixed end
    return nil
end

inventory.Add(actor, 'helm', 1)
inventory.Add(actor, 'helm_case', 1)
inventory.Add(actor, 'unknown_resource', 2)
stats.EnsureDefaults(actor, { hp = 100 })
hotbar.SetSlot(actor, 1, 'unknown_resource')
hotbarUI.Init(actor, resolveItem)
hotbarUI.Refresh()
assert(hotbarUI._titleLabel.text:find('unknown_resource'))
hotbar.SetSlot(actor, 1, 'helm')
hotbarUI.Refresh()

local slot = hotbarUI._grid:GetSlot(1)
assert(slot._icon.visible and slot._icon.texture == tile and slot._labelEl.text == '')
hotbar.SetSlot(actor, 1, 'helm_case')
assert(not slot._icon.visible and slot._labelEl.text == mixed.shortLabel)
hotbar.SetSlot(actor, 1, 'helm')
hotbar.ClearSlot(actor, 1)
assert(not slot._icon.visible and slot._icon.texture == '' and slot._labelEl.text == '')

-- The hotbar HUD is display-only. LunarUI hit-testing descends into children,
-- so the grid, its row panels and its slots must all refuse pointer hits or
-- Screen.IsPointerOverUI() suppresses wheel cycling over the bar.
assert(hotbarUI._grid.pointerEvents == false, 'the hotbar grid must be click-through')
assert(hotbarUI._grid:GetSlot(1).pointerEvents == false, 'hotbar slots must not consume pointer hits')
assert(slot._icon.pointerEvents == false and slot._labelEl.pointerEvents == false,
    'hotbar slot descendants must not consume pointer hits')

inventoryUI.Open(actor, resolveItem)
local first = inventoryUI._grid:GetSlot(1)
assert(first._icon.visible and first._icon.texture == tile and not first._icon.pointerEvents)

-- The inventory grid is sized from the container capacity, not a hard-coded 27.
assert(inventoryUI._grid:GetSlotCount() == inventory.DEFAULT_CAPACITY,
    'the inventory grid must size itself from the container capacity')
inventoryUI._grid:SetLayout(9, 1, 9)
assert(inventoryUI._grid:GetSlotCount() == 9, 'SetLayout must resize the grid')
inventoryUI.Refresh()
assert(inventoryUI._grid:GetSlotCount() == inventory.DEFAULT_CAPACITY,
    'Refresh must restore the authoritative capacity')
assert(inventoryUI.IsOpen() and leases == 1)
assert(suppressedBindings == 1, 'opening the inventory must bind its token to Input.Suppress')
assert(claims(suppressTokens) == 1 and claims(cursorTokens) == 1, 'open inventory must claim both gates')

hotbar.Select(actor, 2)
assert(inventoryUI.AssignToActiveSlot(actor, 'helm'))
assert(hotbar.GetSlot(actor, 2) == 'helm', 'gear must be assignable to the active hotbar slot')
assert(inventoryUI.EquipItem(actor, 'helm'))
assert(inventory.GetEquipped(actor, 'head') == 'helm', 'the equip action must still work')
assert(inventoryUI.EquipItem(actor, 'helm_case'))
assert(inventory.GetEquipped(actor, 'head') == 'helm_case',
    'the equip action must key equipment by the owned stack id')
assert(not inventoryUI.EquipItem(actor, 'unknown_resource'), 'non-equippable items must not equip')

inventoryUI.Refresh()
-- A selection is by identity: if the stack at the selected index changed, the
-- action buttons must not act on whatever moved in.
local selSlot = inventoryUI._grid:GetSlot(1)
assert(selSlot, 'slot 1 must exist')
selSlot:Emit('Click', {})
assert(inventoryUI._selectedIndex == 1 and inventoryUI._selectedId == 'helm',
    'clicking a slot must record the selected item id')
inventory.Remove(actor, 'helm', 1)
inventory.Add(actor, 'stone', 1)
inventoryUI.Refresh()
assert(inventoryUI._selectedIndex == nil,
    'a changed stack must clear the selection instead of targeting the new item')
assert(inventoryUI._selection.text:find('Select an item'),
    'the action label must fall back to the empty-selection hint')
inventoryUI.Close()
assert(not inventoryUI.IsOpen() and leases == 0)
assert(claims(suppressTokens) == 0 and claims(cursorTokens) == 0, 'closing the inventory must release both gates')

catalog.Register({ id = 'test_block', name = 'Test Block', kind = 'grid_block' })
catalogUI.Open(actor); assert(catalogUI.IsOpen() and leases == 1)
assert(suppressedBindings == 2, 'opening the build catalog must bind its token to Input.Suppress')
assert(claims(suppressTokens) == 1 and claims(cursorTokens) == 1, 'open build catalog must claim both gates')
catalogUI.Refresh(); catalogUI.Close()
assert(leases == 0 and claims(suppressTokens) == 0 and claims(cursorTokens) == 0)

-- Catalog.Clear must cleanly reset a non-empty catalog without calling deleted hooks
catalog.Clear()
assert(catalog.Get('test_block') == nil)

inventoryUI.Destroy()
assert(not inventoryUI.IsOpen() and leases == 0)
assert(claims(suppressTokens) == 0 and claims(cursorTokens) == 0, 'Destroy must release the lease and both gates')
hotbarUI.Destroy()
print('real LunarUI windows and shared hotbar: ok')
