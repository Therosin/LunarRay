-- Run from the repository root: lua tests/lua/systems.lua
package.path = 'package/Scripts/?.lua;package/Scripts/?/init.lua;' .. package.path
local handlers, tasks, nextTask, bindings = {}, {}, 0, { toggle_edit = 'B' }
local pressed, suppressed, typing, paused = {}, false, false, false
local bindingWrites = {} -- every RegisterBinding call made from Lua
local sections = {}
local function copyBindings()
    local out = {}
    for k, v in pairs(bindings) do out[k] = v end
    return out
end
local function bindingsEqual(a, b)
    for k, v in pairs(a) do if b[k] ~= v then return false end end
    for k, v in pairs(b) do if a[k] ~= v then return false end end
    return true
end
PlayerData = {
    Get = function(actor, section) return sections[actor] and sections[actor][section] end,
    Has = function(actor, section) return sections[actor] ~= nil and sections[actor][section] ~= nil end,
    Set = function(actor, section, value) sections[actor] = sections[actor] or {}; sections[actor][section] = value end,
}
Input = {
    RegisterPressAction = function(action, fn, priority, opts)
        handlers[action] = handlers[action] or {}
        local item = { fn = fn, priority = priority or 0,
            suppressible = not (opts and opts.suppressible == false) }
        table.insert(handlers[action], item)
        return function() for i, v in ipairs(handlers[action]) do if v == item then table.remove(handlers[action], i); break end end end
    end,
    RegisterBinding = function(action, chord)
        table.insert(bindingWrites, { action = action, chord = chord })
        bindings[action] = chord
    end,
    GetBinding = function(action) return bindings[action] end,
    WasPressed = function(action) return pressed[action] == true end,
    GetMouseWheel = function() return 0 end,
    Suppress = { IsActive = function() return suppressed end },
}
Tasks = { on_frame = function(fn) nextTask = nextTask + 1; tasks[nextTask] = fn; return nextTask end,
          cancel = function(id) tasks[id] = nil end }
Screen = { IsCursorUnlocked = function() return false end, IsPointerOverUI = function() return false end,
           IsTextInputActive = function() return typing end }
Game = { IsPaused = function() return paused end }
World = { IsEditMode = function() return false end, Preview = { Clear = function() end } }
local function fakeWindow()
    local ui = { open = false, opens = 0, closes = 0 }
    ui.IsOpen = function() return ui.open end
    ui.Open = function() ui.open = true; ui.opens = ui.opens + 1 end
    ui.Close = function() if ui.open then ui.closes = ui.closes + 1 end; ui.open = false end
    ui.Refresh = function() end
    return ui
end
local inventoryUI, buildUI = fakeWindow(), fakeWindow()
package.loaded['GUI.Inventory'] = inventoryUI
package.loaded['GUI.BuildCatalog'] = buildUI
local hotbarUI = { starts = 0, stops = 0 }
hotbarUI.Init = function() hotbarUI.starts = hotbarUI.starts + 1 end
hotbarUI.Destroy = function() hotbarUI.stops = hotbarUI.stops + 1 end
hotbarUI.Refresh = function()
    hotbarUI.buildActive = package.loaded['Core.Build'] and package.loaded['Core.Build']._initialized
    hotbarUI.inventoryActive = package.loaded['Core.InventorySystem'] and package.loaded['Core.InventorySystem']._initialized
end
hotbarUI.SetVisible = function() end
package.loaded['GUI.Hotbar'] = hotbarUI
package.loaded['Core.Build.TextureMode'] = { Init = function() end, Destroy = function() end,
    Update = function() end, IsActive = function() return false end }
local function frame() for _, fn in pairs(tasks) do fn() end; pressed = {} end
local function invoke(action)
    local list = handlers[action] or {}; table.sort(list, function(a,b) return a.priority > b.priority end)
    for _, item in ipairs(list) do if item.fn() then return true end end
    return false
end
local function isSuppressible(action)
    for _, item in ipairs(handlers[action] or {}) do if item.suppressible then return true end end
    return false
end
local inventory = require('Core.InventorySystem')
local data = require('Core.Inventory')
local hotbar = require('Core.Hotbar')
local build = require('Core.Build')
local catalog = require('Core.Build.Catalog')
local actor = 'player:Player01'

-- Inventory has its own UI, equipment metadata and hotbar lifecycle, without Build.Init.
inventory.Init()
assert(data.Count(actor, 'suit_lunar') == 1)
assert(invoke('toggle_inventory') and inventoryUI.IsOpen())
typing = true
assert(not invoke('toggle_inventory') and inventoryUI.IsOpen(),
    'a focused text field must not let another toggle close an open window')
typing = false
assert(invoke('toggle_inventory') and not inventoryUI.IsOpen())
hotbar.SetSlot(actor, 1, 'suit_lunar')
assert(invoke('build_place') and data.GetEquipped(actor, 'armor') == 'suit_lunar')
assert(not catalog.Get('suit_lunar'))

-- Actor ownership is validated before an Init commits state, so a rejected Init can be retried
-- with the right actor instead of leaving a permanently half-initialized module.
do
    local saved = package.loaded['Core.InventorySystem']
    package.loaded['Core.InventorySystem'] = nil
    local probe = require('Core.InventorySystem')
    assert(not pcall(probe.Init, { actorId = 'player:Other' }), 'mismatched actor must throw')
    assert(not probe._initialized, 'a rejected Init must not commit initialization')
    package.loaded['Core.InventorySystem'] = saved
end
do
    local saved = package.loaded['Core.Build']
    package.loaded['Core.Build'] = nil
    local probe = require('Core.Build')
    assert(not pcall(probe.Init, { actorId = 'player:Other' }), 'mismatched actor must throw')
    assert(not probe._initialized, 'a rejected Init must not commit initialization')
    package.loaded['Core.Build'] = saved
end

-- Builder joins the same hotbar and opens only its own window.
local bindingsBefore = copyBindings()
build.Init()
-- Key defaults belong to the engine (core/EngineSettings.DefaultKeyBindings). Lua must not
-- register or rewrite bindings, otherwise user rebinds are shadowed and existing configs get
-- no Settings row for actions invented at runtime.
assert(#bindingWrites == 0, 'Build.Init must not register keybindings')
assert(bindingsEqual(bindings, bindingsBefore), 'Build.Init must not mutate keybindings')
assert(hotbarUI.starts == 2) -- both owners call Init; the real UI reuses the live root
assert(not inventoryUI.IsOpen())
assert(invoke('toggle_build') and buildUI.IsOpen() and not inventoryUI.IsOpen())
typing = true
assert(not invoke('toggle_build') and buildUI.IsOpen(),
    'a focused text field must not let another toggle close an open window')
typing = false
assert(invoke('toggle_build') and not buildUI.IsOpen())
for i = 1, 100 do
    assert(invoke('toggle_build') and buildUI.IsOpen())
    frame()
    assert(buildUI.IsOpen())
    assert(invoke('toggle_build') and not buildUI.IsOpen())
end
suppressed = true; assert(not invoke('toggle_build') and not buildUI.IsOpen()); suppressed = false
-- Window toggles opt out of suppression (a window holds the suppress lease while open, so a
-- suppressible toggle could never close it). Gameplay actions stay suppressible.
assert(not isSuppressible('toggle_build') and not isSuppressible('toggle_inventory'))
assert(isSuppressible('build_place'))
assert(invoke('toggle_build'))
suppressed = true
assert(invoke('toggle_build') and not buildUI.IsOpen(), 'toggle must close while its own lease suppresses')
suppressed = false
pressed.toggle_build = true; frame(); assert(not buildUI.IsOpen(), 'frame tasks must not poll the build key')

-- Removing either owner leaves the other's inputs and UI alive.
build.Shutdown(); assert(hotbarUI.stops == 0)
assert(not hotbarUI.buildActive and hotbarUI.inventoryActive, 'release must refresh hints after build becomes inactive')
assert(invoke('toggle_inventory')); assert(invoke('toggle_inventory'))
inventory.Shutdown(); assert(hotbarUI.stops == 1)
assert(not invoke('toggle_inventory'))
assert(data.Remove(actor, 'suit_lunar', 1))
inventory.Init(); assert(data.Count(actor, 'suit_lunar') == 0, 'starter gear replenished on reinitialization')
inventory.Shutdown()
build.Init(); assert(not handlers.toggle_inventory or #handlers.toggle_inventory == 0)
assert(invoke('toggle_build') and buildUI.IsOpen())
inventory.Init()
inventory.Shutdown()
assert(hotbarUI.buildActive and not hotbarUI.inventoryActive, 'release must refresh hints after inventory becomes inactive')
build.Shutdown(); assert(not buildUI.IsOpen())
assert(next(tasks) == nil, 'frame tasks leaked')
print('independent systems, toggles, shared hotbar and persistence: ok')
