-- Run from the repository root: lua5.1 tests/lua/ui_dismiss.lua
-- Contextual dismissal: one topmost dismissible layer per press, drawn-order aware.
package.path = 'package/Scripts/?.lua;package/Scripts/?/init.lua;' .. package.path

local UI = require('lib.LunarUI')
local draw = {
    fill = function() end, border = function() end, text = function() end,
    measure = function(s, size) return #tostring(s) * (size or 12) * 0.5, size or 12 end,
    clip = function() return true end, unclip = function() end, clipStack = true,
}
local ctx = UI.Context({ renderer = draw })

local closed = {}
local function track(name, win)
    win:On('Closed', function() closed[#closed + 1] = name end)
    return win
end

local mainMenu = UI.Panel({ name = 'main_menu', visible = true })
local outside = track('outside', UI.Window({
    name = 'outside', visible = true, style = { width = 100, height = 100, zIndex = 5 },
}))
local stack = track('stack', UI.Window({
    name = 'stack', visible = true, style = { width = 100, height = 100, zIndex = 10 },
}))
local nested = track('nested', UI.Window({
    name = 'nested', visible = true, style = { width = 60, height = 60 },
}))
stack:Add(nested)
local hidden = UI.Window({ name = 'hidden', visible = false, style = { width = 100, height = 100 } })
local guard = UI.Window({ name = 'guard', visible = true, style = { width = 100, height = 100, zIndex = 20 } })
guard:On('Closing', function(_, e) e:PreventDefault() end)
local destroyed = UI.Window({ name = 'destroyed', visible = true })
destroyed:Destroy()

local roots = { mainMenu, outside, stack, hidden, guard, destroyed }

-- A layer that vetoes Closing still consumes the intent and stays open.
assert(ctx:DismissTop(roots), 'a dismissible layer must consume the intent')
assert(guard.visible and #closed == 0, 'Closing.preventDefault must keep the layer open')

guard:SetVisible(false)
assert(ctx:DismissTop(roots))
assert(table.concat(closed, ',') == 'nested', 'nested dialogs are above their parent window')
assert(ctx:DismissTop(roots))
assert(table.concat(closed, ',') == 'nested,stack')
assert(ctx:DismissTop(roots))
assert(table.concat(closed, ',') == 'nested,stack,outside')
assert(not ctx:DismissTop(roots), 'non-dismissible screens and hidden/destroyed roots never consume')
assert(mainMenu.visible, 'the main menu must not close on dismiss')

-- A dismissible element whose Dismiss is still a no-op must not swallow the intent.
local lower = UI.Window({ name = 'lower', visible = true })
local noop = UI.Panel({ name = 'noop', dismissible = true, visible = true, style = { zIndex = 99 } })
roots[#roots + 1] = lower
roots[#roots + 1] = noop
assert(ctx:DismissTop(roots), 'the no-op layer must fall through to the real window')
assert(not lower.visible)

print('contextual UI dismissal: ok')
