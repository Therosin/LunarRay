-- Run from repository root: lua tests/lua/console_input.lua
package.path = 'package/Scripts/?.lua;package/Scripts/?/init.lua;' .. package.path
local handler, options, priority, focused = nil, nil, nil, nil
local binding, suppressed = "Grave", false
local suppressBindings = 0
Input = {
    RegisterPressAction = function(action, fn, prio, opts)
        assert(action == 'toggle_console')
        handler, priority, options = fn, prio, opts
        return function() handler = nil end
    end,
    GetBinding = function() return binding end,
    -- Text input claims this gate in the engine, so a focused field suppresses normal actions.
    Suppress = { IsActive = function() return suppressed end,
        BindToken = function() suppressBindings = suppressBindings + 1 end },
}
local roots = {}
Screen = { GetWidth = function() return 1280 end, GetHeight = function() return 720 end,
    AddRoot = function(root) roots[#roots + 1] = root end, RemoveRoot = function() end,
    Focus = function(el) focused = el end, ClearFocus = function() focused = nil end,
    Cursor = { BindToken = function() end } }
local leases = 0
Tokens = { Create = function() return { Acquire = function() leases = leases + 1; return function() leases = leases - 1 end end } end }
local console = require('GUI.Console')
console.Init()
assert(handler ~= nil, 'console must register toggle_console')
assert(priority == 100 and options and options.suppressible == false,
    'toggle_console must opt out of Input.Suppress so it works while text input is focused')
assert(suppressBindings == 1,
    'the console lease must claim the Input.Suppress gate while it is open')
local function dispatch()
    -- Mirrors the engine: suppressed actions are skipped unless the handler opted out.
    if suppressed and not (options and options.suppressible == false) then return false end
    return handler() == true
end
assert(dispatch())
assert(console.IsOpen() and focused and leases == 1)
focused:Emit('TextInput', { text = 'h' }, true)
assert(console.IsOpen() and focused.text == 'h')
-- UI events are no longer a second toggle implementation: the toggle key types like any other.
focused:Emit('TextInput', { text = '`' }, true)
assert(console.IsOpen() and focused.text == 'h`', 'typing the toggle key must not close the console')
focused:Emit('KeyDown', { key = 'Grave' }, true)
assert(console.IsOpen(), 'KeyDown must not reimplement the console toggle')
-- The action system closes the console even while the focused field suppresses normal actions.
suppressed = true
assert(dispatch())
assert(not console.IsOpen() and leases == 0 and console._input.text == 'h`')
-- A mouse-bound chord produces no KeyDown/TextInput, so only action dispatch can close the console.
suppressed = false
binding = 'MouseLeft'
assert(dispatch()); assert(console.IsOpen() and focused)
focused:Emit('TextInput', { text = 'x' }, true)
suppressed = true
assert(dispatch())
assert(not console.IsOpen() and leases == 0 and console._input.text == 'h`x',
    'mouse-bound toggle must close the console while text input is focused')
-- Another focused text field must not open the console: only the close path ignores suppression.
suppressed = true
assert(not dispatch() and not console.IsOpen(), 'a focused text field must not open the console')
suppressed = false
-- Escape is not a console-local exception. It is a contextual dismiss intent: the topmost
-- dismissible layer closes even when no child (e.g. the command input) has focus.
assert(dispatch()); assert(console.IsOpen() and leases == 1)
Screen.ClearFocus()
assert(focused == nil)
local UI = require('lib.LunarUI')
local ctx = UI.Context({ renderer = {
    fill = function() end, border = function() end, text = function() end,
    measure = function(s, size) return #tostring(s) * (size or 12) * 0.5, size or 12 end,
    clip = function() return true end, unclip = function() end, clipStack = true,
} })
assert(ctx:DismissTop(roots), 'generic dismiss must close the topmost dismissible window')
assert(not console.IsOpen() and leases == 0, 'Closed lifecycle must release the console lease')
console.Destroy()
assert(handler == nil)
print('console action dispatch and focused text input: ok')
