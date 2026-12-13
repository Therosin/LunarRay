-- Run from repository root: lua tests/lua/console_input.lua
package.path = 'package/Scripts/?.lua;package/Scripts/?/init.lua;' .. package.path
local pressed, handler, focused = false, nil, nil
local binding = "Grave"
Input = {
    RegisterPressAction = function(action, fn) assert(action == 'toggle_console'); handler = fn; return function() handler = nil end end,
    WasPressed = function(action) assert(action == 'toggle_console'); return pressed end,
    GetBinding = function() return binding end,
}
Screen = { GetWidth = function() return 1280 end, GetHeight = function() return 720 end,
    AddRoot = function() end, RemoveRoot = function() end, Focus = function(el) focused = el end, ClearFocus = function() focused = nil end,
    Cursor = { BindToken = function() end } }
local leases = 0
Tokens = { Create = function() return { Acquire = function() leases = leases + 1; return function() leases = leases - 1 end end } end }
local console = require('GUI.Console')
console.Init()
pressed = true; handler(); assert(console.IsOpen() and focused)
-- Opening action and UI input happen in the same render frame.
focused:Emit('KeyDown', { key = 'Grave' }, true)
focused:Emit('KeyDown', { key = 'LeftShift' }, true)
assert(console.IsOpen(), 'opening key must not immediately close the console')
pressed = false; focused:Emit('TextInput', { text = 'h' }, true)
assert(focused.text == 'h')
-- The documented focused text-input event closes the console without typing the toggle key.
pressed = true; focused:Emit('TextInput', { text = '`' }, true)
assert(not console.IsOpen() and leases == 0 and console._input.text == 'h')
pressed = true; handler(); assert(console.IsOpen())
focused:Emit('KeyDown', { key = 'Grave' }, true)
assert(console.IsOpen())
pressed = false; focused:Emit('KeyDown', { key = 'Left' }, true)
binding = 'F5'; pressed = true; focused:Emit('KeyDown', { key = 'F5' }, true)
assert(not console.IsOpen() and leases == 0, 'non-text rebindings must close the console')
console.Destroy()
assert(handler == nil)
print('console focused input and toggle: ok')
