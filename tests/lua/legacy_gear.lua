-- Run from the repository root: lua tests/lua/legacy_gear.lua
package.path = 'package/Scripts/?.lua;package/Scripts/?/init.lua;' .. package.path

local handlers, sections = {}, {}
PlayerData = {
    Get = function(actor, section) return sections[actor] and sections[actor][section] end,
    Has = function(actor, section) return sections[actor] ~= nil and sections[actor][section] ~= nil end,
    Set = function(actor, section, value)
        sections[actor] = sections[actor] or {}
        sections[actor][section] = value
    end,
}
Input = {
    RegisterPressAction = function(action, fn, priority)
        handlers[action] = handlers[action] or {}
        local item = { fn = fn, priority = priority or 0 }
        table.insert(handlers[action], item)
        return function()
            for i, v in ipairs(handlers[action]) do
                if v == item then table.remove(handlers[action], i); break end
            end
        end
    end,
    RegisterBinding = function() end,
    GetBinding = function() return nil end,
}
Screen = {
    IsCursorUnlocked = function() return false end,
    IsPointerOverUI = function() return false end,
}
World = { IsEditMode = function() return false end }

local inventoryUIDestroyed = 0
package.loaded['GUI.Inventory'] = {
    IsOpen = function() return false end,
    Open = function() end,
    Close = function() end,
    Refresh = function() end,
    Destroy = function() inventoryUIDestroyed = inventoryUIDestroyed + 1 end,
}
package.loaded['GUI.Hotbar'] = {
    Init = function() end,
    Refresh = function() end,
    Destroy = function() end,
    SetVisible = function() end,
}

local inventorySystem = require('Core.InventorySystem')
local catalog = require('Core.Build.Catalog')
local inventory = require('Core.Inventory')
local stats = require('Core.Stats')
local hotbar = require('Core.Hotbar')
local hotbarSystem = require('Core.HotbarSystem')
local actor = 'player:Player01'

local function invoke(action)
    local list = handlers[action] or {}
    table.sort(list, function(a, b) return a.priority > b.priority end)
    for _, item in ipairs(list) do
        if item.fn() then return true end
    end
    return false
end

-- A legacy pack registers gear through the documented catalog API.
local gear = {
    id = 'gear_test',
    name = 'Test Gear',
    shortLabel = 'TEST',
    category = 'Gear',
    kind = 'item',
    equipSlot = 'mainhand',
    stats = { build_speed = 5 },
    description = 'Legacy catalog gear',
}
catalog.Register(gear)

local entry = catalog.Get('gear_test')
assert(entry and entry.kind == 'item', 'legacy hotbar IDs must still resolve through Catalog.Get')
assert(inventorySystem.GetItem('gear_test') == gear, 'forwarded spec must be stored unchanged')
assert(gear.id == 'gear_test' and gear.name == 'Test Gear', 'caller spec must not be mutated')

-- Catalog ids are normalized to lowercase and hotbar slots store that form; mixed-case
-- registrations must still resolve through the inventory.
local MixedCase = { id = 'Gear_Case', name = 'Case Gear', kind = 'item', equipSlot = 'offhand' }
catalog.Register(MixedCase)
assert(MixedCase.id == 'Gear_Case', 'caller id must not be rewritten')
assert(inventorySystem.GetItem('gear_case') == MixedCase, 'lookup by catalog-normalized id must resolve')

local spaced = { id = '  Gear_Spaced  ', kind = 'item' }
local spacedUse
spaced.onUse = function(usedActor, usedItem, stackId)
    spacedUse = { usedActor, usedItem, stackId }
end
catalog.Register(spaced)
assert(spaced.id == '  Gear_Spaced  ' and inventorySystem.GetItem('gear_spaced') == spaced,
    'normalized catalog lookup must preserve the original spaced spec')

-- The Build Library is placeables-only; Categories must not advertise an item-only category.
for _, listed in ipairs(catalog.List('All')) do
    assert(listed.id ~= 'gear_test' and listed.kind ~= 'item', 'items must not appear in the Build Library')
end
for _, category in ipairs(catalog.Categories()) do
    assert(category ~= 'Gear', 'item-only categories must not be advertised')
end

-- build_place equips forwarded gear and applies its stat modifier.
inventory.Add(actor, 'gear_test', 1)
hotbar.SetSlot(actor, 1, 'gear_test')
hotbar.Select(actor, 1)
local acquire = hotbarSystem.Acquire
hotbarSystem.Acquire = function(owner, ...)
    assert(inventorySystem._initialized, 'acquire must refresh after inventory becomes active')
    return acquire(owner, ...)
end
inventorySystem.Init({ actorId = actor, registerDefaults = false, starterGear = false, defaultStats = {} })
hotbarSystem.Acquire = acquire
assert(invoke('build_place'))
assert(inventory.GetEquipped(actor, 'mainhand') == 'gear_test')
assert(stats.Get(actor, 'build_speed') == 5, 'equipment stats must reach the Stats module')
inventory.Add(actor, 'gear_spaced', 1)
hotbar.SetSlot(actor, 1, 'gear_spaced')
hotbar.Select(actor, 1)
assert(invoke('build_place'))
assert(spacedUse[1] == actor and spacedUse[2] == spaced and spacedUse[3] == 'gear_spaced',
    'normalized stack use must receive the original spec and owned stack id')
assert(catalog.Unregister('gear_spaced'))
assert(not inventorySystem.GetItem('gear_spaced'), 'unregister must retract the normalized key')
catalog.Register({ id = '  Replace_Spaced  ', kind = 'item' })
local spacedReplacement = { id = ' replace_spaced ', kind = 'item' }
catalog.Register(spacedReplacement)
assert(inventorySystem.GetItem('replace_spaced') == spacedReplacement)
catalog.Register({ id = ' REPLACE_SPACED ', kind = 'entity' })
assert(not inventorySystem.GetItem('replace_spaced'), 'replacement must retract the normalized key')

local spacedIndependent = { id = 'Spaced_Independent', kind = 'item' }
inventorySystem.RegisterItem(spacedIndependent)
catalog.Register({ id = ' spaced_independent ', kind = 'item' })
assert(inventorySystem.GetItem('spaced_independent') == spacedIndependent)
local rawIndependent = { id = '  Raw_Independent  ', kind = 'item' }
inventorySystem.RegisterItem(rawIndependent)
catalog.Register({ id = '  Raw_Independent  ', kind = 'item' })
assert(inventorySystem.GetItem('  Raw_Independent  ') == rawIndependent,
    'forwarding must not take ownership of a directly registered raw id')
assert(catalog.Unregister('raw_independent'))
assert(inventorySystem.GetItem('  Raw_Independent  ') == rawIndependent)
assert(catalog.Unregister('spaced_independent'))
assert(inventorySystem.GetItem('spaced_independent') == spacedIndependent)

-- Mixed-case legacy ids still work: the stack is keyed by the slot id, not the spec's casing.
inventory.Add(actor, 'gear_case', 1)
hotbar.SetSlot(actor, 1, 'gear_case')
hotbar.Select(actor, 1)
assert(invoke('build_place'))
assert(inventory.GetEquipped(actor, 'offhand') == 'gear_case',
    'a mixed-case legacy item must equip from its hotbar slot id')

-- The mirror direction too: a slot that kept the spec's casing still finds the stack stored
-- under the normalized id.
hotbar.SetSlot(actor, 1, 'Gear_Case')
hotbar.Select(actor, 1)
assert(invoke('build_place'))
assert(inventory.GetEquipped(actor, 'offhand') == 'gear_case',
    'a stack stored under the normalized id must still be found from a mixed-case slot')

-- When onUse is present it wins and the item is not equipped.
local usedItems = {}
local usable
usable = {
    id = 'gear_usable',
    name = 'Usable Gear',
    kind = 'item',
    equipSlot = 'head',
    stats = { armor = 99 },
    onUse = function(usedActor, usedItem)
        table.insert(usedItems, usedActor)
        return usedItem == usable
    end,
}
catalog.Register(usable)
inventory.Add(actor, 'gear_usable', 1)
hotbar.SetSlot(actor, 1, 'gear_usable')
hotbar.Select(actor, 1)
assert(invoke('build_place'))
assert(#usedItems == 1 and usedItems[1] == actor)
assert(inventory.GetEquipped(actor, 'head') == nil, 'onUse must not equip')
assert(stats.Get(actor, 'armor') == 0)

-- A plain Lua onUse returns nothing; it still claims the press and must not fall through to
-- equipping the item.
local nilUseRan
catalog.Register({
    id = 'gear_niluse', name = 'Nil Use Gear', kind = 'item', equipSlot = 'head',
    onUse = function(_, _, stackId) nilUseRan = stackId end,
})
inventory.Add(actor, 'gear_niluse', 1)
hotbar.SetSlot(actor, 1, 'gear_niluse')
hotbar.Select(actor, 1)
assert(invoke('build_place'))
assert(nilUseRan == 'gear_niluse' and inventory.GetEquipped(actor, 'head') == nil,
    'an onUse without an explicit return must still claim the press')

-- Unregistering a forwarded item retracts its inventory definition, so it stops resolving.
assert(inventorySystem.GetItem('gear_case') ~= nil)
assert(catalog.Unregister('gear_case'))
assert(inventorySystem.GetItem('gear_case') == nil,
    'unregistering a catalog item must retract the forwarded inventory definition')

-- Replacement retracts the old forwarded key even when the new spec changes case or kind.
catalog.Register({ id = 'Replace_Gear', kind = 'item' })
local replacement = { id = 'replace_gear', kind = 'item' }
catalog.Register(replacement)
assert(inventorySystem.GetItem('Replace_Gear') == replacement)
catalog.Register({ id = 'REPLACE_GEAR', kind = 'entity' })
assert(not inventorySystem.GetItem('replace_gear'), 'replacing gear with a placeable must retract it')

-- Direct registration can take over a previously forwarded canonical ID.
catalog.Register({ id = '  Takeover_Gear  ', kind = 'item' })
local takeover = { id = ' Takeover_Gear ', kind = 'item' }
inventorySystem.RegisterItem(takeover)
assert(inventorySystem.GetItem('takeover_gear') == takeover)
assert(inventorySystem.GetItem('Takeover_Gear') == takeover)
assert(catalog.Unregister('takeover_gear'))
assert(inventorySystem.GetItem(' Takeover_Gear ') == takeover)
assert(takeover.id == ' Takeover_Gear ', 'registry normalization must not rewrite the spec ID')
local lowercase = { id = 'case_exact' }
local mixedCase = { id = 'Case_Exact' }
inventorySystem.RegisterItem(lowercase)
inventorySystem.RegisterItem(mixedCase)
assert(inventorySystem.GetItem('case_exact') == lowercase and inventorySystem.GetItem('Case_Exact') == mixedCase,
    'exact IDs retain precedence for independently registered definitions')

-- Neither an independent replacement nor another casing belongs to the catalog.
local shared = { id = 'owned_gear', kind = 'item' }
catalog.Register(shared)
inventorySystem.RegisterItem(shared)
assert(catalog.Unregister('owned_gear'))
assert(inventorySystem.GetItem('owned_gear') == shared, 'direct re-registration transfers ownership')
local liveIndependent = { id = 'Live_Independent', kind = 'item' }
inventorySystem.RegisterItem(liveIndependent)
catalog.Register({ id = 'live_independent', kind = 'item' })
assert(inventorySystem.GetItem('live_independent') == liveIndependent,
    'live forwarding must respect an independent item with different casing')
catalog.Register({ id = 'LIVE_INDEPENDENT', kind = 'item' })
assert(inventorySystem.GetItem('live_independent') == liveIndependent,
    'catalog replacement must not overwrite an independent item')
assert(catalog.Unregister('live_independent'))
assert(inventorySystem.GetItem('Live_Independent') == liveIndependent)
local sameIdIndependent = { id = 'live_exact', kind = 'item' }
inventorySystem.RegisterItem(sameIdIndependent)
catalog.Register({ id = 'live_exact', kind = 'item' })
assert(inventorySystem.GetItem('live_exact') == sameIdIndependent,
    'live forwarding must respect an independent item with the same id')
catalog.Register({ id = 'Clear_Gear', kind = 'item' })
local independent = { id = 'clear_gear', kind = 'item' }
inventorySystem.RegisterItem(independent)
catalog.Register({ id = 'clear_forwarded', kind = 'item' })
catalog.Clear()
assert(inventorySystem.GetItem('clear_gear') == independent, 'clear must preserve independent casing')
assert(inventorySystem.GetItem('owned_gear') == shared, 'clear must preserve independent items')
assert(not inventorySystem.GetItem('clear_forwarded'), 'clear must retract forwarded items')

-- Shutdown releases the inventory UI through Destroy when it exists.
local release = hotbarSystem.Release
hotbarSystem.Release = function(owner)
    assert(not inventorySystem._initialized, 'release must refresh after inventory becomes inactive')
    return release(owner)
end
inventorySystem.Shutdown()
hotbarSystem.Release = release
assert(inventoryUIDestroyed == 1)

-- Builder-only install: with no InventorySystem loaded, catalog registration must not error.
local inventoryModule = package.loaded['Core.InventorySystem']
local catalogModule = package.loaded['Core.Build.Catalog']
package.loaded['Core.InventorySystem'] = nil
package.loaded['Core.Build.Catalog'] = nil
local builderCatalog = require('Core.Build.Catalog')
assert(builderCatalog.Register({ id = 'builder_only_gear', kind = 'item', equipSlot = 'mainhand' }))
assert(builderCatalog.Register({ id = 'adopt_collision', kind = 'item' }))
assert(builderCatalog.Register({ id = 'adopt_clear', kind = 'item' }))
assert(builderCatalog.Register({ id = 'adopt_replace', kind = 'item' }))
local lateSpaced = { id = '  Adopt_Spaced  ', kind = 'item' }
local lateUse
lateSpaced.onUse = function(_, item, stackId) lateUse = { item, stackId } end
builderCatalog.Register(lateSpaced)
builderCatalog.Register({ id = '  Adopt_Spaced_Replace  ', kind = 'item' })
builderCatalog.Register({ id = '  Adopt_Spaced_Clear  ', kind = 'item' })
assert(builderCatalog.Get('builder_only_gear'))
assert(not inventorySystem.GetItem('builder_only_gear'))

-- Late load: gear registered before the inventory module existed is adopted on Init.
package.loaded['Core.InventorySystem'] = nil
local lateInventory = require('Core.InventorySystem')
local lateIndependent = { id = 'Adopt_Collision', kind = 'item' }
lateInventory.RegisterItem(lateIndependent)
lateInventory.Init({ actorId = actor, starterGear = false })
assert(lateInventory.GetItem('builder_only_gear'), 'catalog gear must be adopted when the inventory loads later')
assert(lateInventory.GetItem('adopt_collision') == lateIndependent, 'adoption must respect independent casing')
assert(lateInventory.GetItem('adopt_spaced') == lateSpaced, 'adoption must preserve the original spec')
inventory.Add(actor, 'adopt_spaced', 1)
hotbar.SetSlot(actor, 1, 'adopt_spaced')
hotbar.Select(actor, 1)
assert(invoke('build_place'))
assert(lateUse[1] == lateSpaced and lateUse[2] == 'adopt_spaced', 'adopted callback must receive the original spec')
assert(builderCatalog.Unregister('adopt_spaced'))
assert(not lateInventory.GetItem('adopt_spaced'), 'unregister must retract a spaced adopted item')
builderCatalog.Register({ id = ' adopt_spaced_replace ', kind = 'entity' })
assert(not lateInventory.GetItem('adopt_spaced_replace'), 'replacement must retract a spaced adopted item')
assert(builderCatalog.Unregister('adopt_collision'))
assert(lateInventory.GetItem('Adopt_Collision') == lateIndependent, 'unregister must preserve non-adopted items')
assert(builderCatalog.Unregister('builder_only_gear'))
assert(not lateInventory.GetItem('builder_only_gear'), 'unregister must retract adopted items')
builderCatalog.Register({ id = 'adopt_replace', kind = 'entity' })
assert(not lateInventory.GetItem('adopt_replace'), 'replacement must retract adopted items')
builderCatalog.Clear()
assert(not lateInventory.GetItem('adopt_clear'), 'clear must retract adopted items')
assert(not lateInventory.GetItem('adopt_spaced_clear'), 'clear must retract a spaced adopted item')
lateInventory.Shutdown()

package.loaded['Core.Build.Catalog'] = catalogModule
package.loaded['Core.InventorySystem'] = inventoryModule

print('legacy catalog gear bridge: ok')
