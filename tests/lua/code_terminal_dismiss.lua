-- Run from the repository root: lua5.1 tests/lua/code_terminal_dismiss.lua
-- Contextual dismiss must not silently discard Code Terminal edits; close lifecycle still runs.
package.path = 'package/Scripts/?.lua;package/Scripts/?/init.lua;' .. package.path

local UI = require('lib.LunarUI')
local roots, leases = {}, 0
Screen = {
    GetWidth = function() return 1280 end,
    GetHeight = function() return 720 end,
    AddRoot = function(root) roots[#roots + 1] = root end,
    RemoveRoot = function() end,
    Focus = function() end,
    ClearFocus = function() end,
    Cursor = { BindToken = function() end },
}
Tokens = {
    Create = function()
        return { Acquire = function()
            leases = leases + 1
            return function() leases = leases - 1 end
        end }
    end,
}
Input = {
    Suppress = { BindToken = function() end },
    GetBinding = function() return 'Escape' end,
}
local source = 'print("old")'
local vm = {
    GetSource = function() return source end,
    GetStatus = function() return 'ready' end,
    GetLastError = function() return nil end,
    GetLogs = function() return {} end,
    GetMemoryKeys = function() return {} end,
    GetMemoryValue = function() return nil end,
    Load = function(_, text) source = text end,
    Call = function() end,
    ClearLogs = function() end,
    ClearMemory = function() end,
}
Sandbox = { Get = function(id) return id == 'vm1' and vm or nil end }
Entities = {
    Get = function(id)
        return {
            IsValid = function() return true end,
            GetId = function() return id end,
            GetName = function() return 'PB' end,
            GetState = function() return { vmId = 'vm1' } end,
        }
    end,
}
IO = { GetPorts = function() return { inputs = {}, outputs = {} } end }

local CodeTerminal = require('GUI.DeviceEditor').CodeTerminal
CodeTerminal.Open(Entities.Get('entity1'))
assert(CodeTerminal._window and CodeTerminal._window.visible and leases == 1)

local draw = {
    fill = function() end, border = function() end, text = function() end,
    measure = function(s, size) return #tostring(s) * (size or 12) * 0.5, size or 12 end,
    clip = function() return true end, unclip = function() end, clipStack = true,
}
local ctx = UI.Context({ renderer = draw })

CodeTerminal._editor:SetText('print("new")', true)
assert(ctx:DismissTop(roots), 'the first dismiss is consumed by the unsaved guard')
assert(CodeTerminal._window.visible, 'unsaved edits must not be discarded on the first dismiss')
assert(CodeTerminal._window.title:find('unsaved'), 'the title must warn about unsaved changes')

assert(ctx:DismissTop(roots), 'the second dismiss is also consumed')
assert(not CodeTerminal._window.visible, 'the second dismiss discards and closes')
assert(leases == 0, 'Closed lifecycle must release the code terminal lease')

-- Explicit Close/X keep their existing immediate-close semantics.
CodeTerminal.Open(Entities.Get('entity1'))
CodeTerminal._editor:SetText('print("explicit")', true)
CodeTerminal._window:Close()
assert(not CodeTerminal._window.visible and leases == 0,
    'explicit close must not be blocked by the contextual dismiss guard')

-- VM sources may use CRLF while the editor normalizes to LF; that is not an edit.
source = 'print("a")\r\nprint("b")'
CodeTerminal.Open(Entities.Get('entity1'))
assert(CodeTerminal._editor:GetText() == 'print("a")\nprint("b")')
assert(ctx:DismissTop(roots), 'a clean CRLF source dismisses immediately')
assert(not CodeTerminal._window.visible and leases == 0,
    'CRLF vs normalized LF must not be reported as unsaved changes')

print('code terminal unsaved dismiss guard: ok')
