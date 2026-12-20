-- Host fixture for ShippedContextBindingsAcrossWorlds. Requires the running Scripts/main.lua environment.
-- PressKey drives the registry's input backend and normal Update dispatch.
local Context = require('Core.InteractionContext')
local Hotbar = require('Core.Hotbar')
local actor = require('Core.Session').GetLocalActorId()

local function check(name)
    assert(Context.GetActive() == name, 'expected context ' .. name)
    assert(Hotbar.GetProfile(actor) == name, 'expected hotbar ' .. name)
end

check('play')
assert(Context.IsRegistered('build'))
if Input.GetBinding('toggle_context') ~= 'Tab' then
    PressKey('Tab')
    check('play')
end

local changes = 0
Context.OnChanged(function() changes = changes + 1 end)
Hotbar.SetSlot(actor, 2, 'play_item')
Hotbar.Select(actor, 2)
PressKey(Input.GetBinding('toggle_context'))
check('build')
Hotbar.SetSlot(actor, 4, 'build_item')
Hotbar.Select(actor, 4)
PressKey(Input.GetBinding('toggle_context'))
check('play')
assert(Hotbar.GetActiveIndex(actor) == 2 and Hotbar.GetActiveItemId(actor) == 'play_item')
PressKey(Input.GetBinding('toggle_context'))
check('build')
assert(Hotbar.GetActiveIndex(actor) == 4 and Hotbar.GetActiveItemId(actor) == 'build_item')
assert(changes == 3)
