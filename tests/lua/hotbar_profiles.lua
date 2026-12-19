-- Run from the repository root: lua tests/lua/hotbar_profiles.lua
package.path = 'package/Scripts/?.lua;package/Scripts/?/init.lua;' .. package.path

local sections = {}
PlayerData = {
    Get = function(actor, section) return sections[actor] and sections[actor][section] end,
    Has = function(actor, section) return sections[actor] ~= nil and sections[actor][section] ~= nil end,
    Set = function(actor, section, value) sections[actor] = sections[actor] or {}; sections[actor][section] = value end,
}

local Hotbar = require('Core.Hotbar')
local actor = 'PLAYER:PROFILETESTER'

-- Existing legacy/default behavior and preservation of legacy data.
sections[actor] = sections[actor] or {}
sections[actor].hotbar = { active = 2, slots = { [1] = 'legacy_item' } }
assert(Hotbar.GetProfile(actor) == 'default')
assert(Hotbar.GetSlot(actor, 1) == 'legacy_item')
assert(Hotbar.GetActiveIndex(actor) == 2)

-- Profile-aware EnsureDefaults for the default profile does not overwrite legacy data.
Hotbar.EnsureDefaults(actor, { 'default_item' })
assert(Hotbar.GetSlot(actor, 1) == 'legacy_item', 'legacy slot must be preserved')

-- Independent named profile assignments and selected slot.
Hotbar.SetProfile(actor, 'build')
assert(Hotbar.GetProfile(actor) == 'build')
Hotbar.EnsureDefaults(actor, { 'build_default' }, 'build')
assert(Hotbar.GetSlot(actor, 1) == 'build_default')
Hotbar.SetSlot(actor, 1, 'build_item')
Hotbar.Select(actor, 3)
assert(Hotbar.GetSlot(actor, 1) == 'build_item')
assert(Hotbar.GetActiveIndex(actor) == 3)

-- Switching away restores the default profile state.
Hotbar.SetProfile(actor, 'default')
assert(Hotbar.GetProfile(actor) == 'default')
assert(Hotbar.GetSlot(actor, 1) == 'legacy_item')
assert(Hotbar.GetActiveIndex(actor) == 2)

-- Switching back restores the named profile state.
Hotbar.SetProfile(actor, 'build')
assert(Hotbar.GetSlot(actor, 1) == 'build_item')
assert(Hotbar.GetActiveIndex(actor) == 3)

-- Deliberately empty profile is preserved.
Hotbar.SetProfile(actor, 'empty')
Hotbar.EnsureDefaults(actor, {}, 'empty')
assert(Hotbar.GetSlot(actor, 1) == nil, 'empty profile slot must remain nil')
Hotbar.EnsureDefaults(actor, { 'should_not_apply' }, 'empty')
assert(Hotbar.GetSlot(actor, 1) == nil, 'empty profile must not be overwritten')

-- Independent actor state.
local other = 'player:Other'
Hotbar.SetProfile(other, 'build')
Hotbar.SetSlot(other, 1, 'other_build_item')
Hotbar.SetProfile(actor, 'build')
assert(Hotbar.GetSlot(actor, 1) == 'build_item', 'actors must not share profile slots')

-- Profile change notification.
local notices = 0
local lastState = nil
local lastProfile = nil
local unsub = Hotbar.OnChanged(function(changedActor, state, profile)
    if changedActor == actor then
        notices = notices + 1
        lastState = state
        lastProfile = profile
    end
end)
Hotbar.SetProfile(actor, 'play')
assert(notices == 1, 'profile change must notify once')
assert(lastProfile == 'play', 'notification must report the changed profile')
assert(Hotbar.GetProfile(actor) == 'play')
assert(lastState.active == Hotbar.GetActiveIndex(actor))
-- Same profile does not notify.
Hotbar.SetProfile(actor, 'play')
assert(notices == 1, 'same profile must not notify')
unsub()

-- Invalid profile names are rejected.
assert(not Hotbar.SetProfile(actor, ''))
assert(not Hotbar.SetProfile(actor, 42))
assert(Hotbar.GetProfile(actor) == 'play')

-- Returning to the default profile clears runtime selection.
Hotbar.SetProfile(actor, nil)
assert(Hotbar.GetProfile(actor) == 'default')

-- EnsureDefaults targets the currently selected profile when profile is omitted.
local defaultsActor = 'player:Defaults'
Hotbar.SetProfile(defaultsActor, 'play')
Hotbar.EnsureDefaults(defaultsActor, { 'selected_default' })
assert(Hotbar.GetSlot(defaultsActor, 1) == 'selected_default')
assert(Hotbar.GetProfile(defaultsActor) == 'play')

-- EnsureDefaults can explicitly initialize an inactive profile.
Hotbar.EnsureDefaults(defaultsActor, { 'inactive_default' }, 'inactive')
Hotbar.SetProfile(defaultsActor, 'inactive')
assert(Hotbar.GetSlot(defaultsActor, 1) == 'inactive_default')

-- Invalid profile arguments are rejected and do not modify legacy data.
local invalidActor = 'PLAYER:INVALIDDEFAULTS'
sections[invalidActor] = sections[invalidActor] or {}
sections[invalidActor].hotbar = { active = 1, slots = { [1] = 'legacy_keep' } }
assert(not Hotbar.EnsureDefaults(invalidActor, { 'bad' }, ''))
assert(Hotbar.GetSlot(invalidActor, 1) == 'legacy_keep')

-- EnsureDefaults reports the initialized profile in its notification.
local initActor = 'PLAYER:INITNOTIFY'
local initNoticeCount = 0
local initNoticeProfile = nil
local initUnsub = Hotbar.OnChanged(function(changedActor, state, profile)
    if changedActor == initActor then
        initNoticeCount = initNoticeCount + 1
        initNoticeProfile = profile
    end
end)
Hotbar.EnsureDefaults(initActor, { 'init_item' }, 'init_profile')
assert(initNoticeCount == 1)
assert(initNoticeProfile == 'init_profile')
initUnsub()

-- Subscription removal during notification does not skip later listeners.
local removalActor = 'PLAYER:REMOVAL'
Hotbar.SetProfile(removalActor, 'one')
local removalOrder = {}
local removalUnsubX, removalUnsubY
removalUnsubX = Hotbar.OnChanged(function(changedActor, state, profile)
    if changedActor == removalActor then
        table.insert(removalOrder, 'X')
        if removalUnsubY then removalUnsubY() end
    end
end)
removalUnsubY = Hotbar.OnChanged(function(changedActor, state, profile)
    if changedActor == removalActor then
        table.insert(removalOrder, 'Y')
    end
end)
Hotbar.SetProfile(removalActor, 'two')
assert(removalOrder[1] == 'X' and removalOrder[2] == 'Y', 'listener snapshot must include Y')
removalUnsubX()
removalUnsubY()

-- Fallback storage isolation when PlayerData is unavailable.
local savedPlayerData = PlayerData
PlayerData = nil
local fallbackActor = 'player:Fallback'
Hotbar.SetProfile(fallbackActor, ' OnE ')
Hotbar.SetSlot(fallbackActor, 1, 'one_item')
assert(Hotbar.GetProfile(' PLAYER:FALLBACK ') == 'one')
Hotbar.SetProfile(fallbackActor, 'two')
Hotbar.SetSlot(fallbackActor, 1, 'two_item')
Hotbar.SetProfile(fallbackActor, 'one')
assert(Hotbar.GetSlot(fallbackActor, 1) == 'one_item', 'fallback profiles must be isolated')
Hotbar.SetProfile(nil, 'TOOLS')
Hotbar.SetSlot('player:Player01', 3, 'tool')
Hotbar.SetProfile('  ', 'Default')
assert(Hotbar.GetProfile() == 'default' and Hotbar.GetSlot(nil, 3) == nil)
Hotbar.SetProfile('PLAYER:PLAYER01', 'tools')
assert(Hotbar.GetSlot(nil, 3) == 'tool')
PlayerData = savedPlayerData

-- Runtime selection cleanup.
Hotbar.SetProfile(actor, 'build')
Hotbar.Shutdown()
assert(Hotbar.GetProfile(actor) == 'default', 'shutdown must clear runtime profile selection')

print('Core.Hotbar profiles: ok')
