-- Run from the repository root: lua5.1 tests/lua/hotbar_paging.lua
package.path = 'package/Scripts/?.lua;package/Scripts/?/init.lua;' .. package.path
local h = require('Core.Hotbar')
local actor, other = 'player:One', 'player:Two'

-- Existing calls work without initialization, and reads do not create a profile.
assert(h.GetPageCount(actor) == 1 and h.GetPage(actor) == 1)
assert(h.EnsureDefaults(actor, {'first'}))
assert(h.GetActiveItemId(actor) == 'first')
assert(h.SetSlot(actor, 2, 'second') and h.Select(actor, 2))
assert(h.GetActiveItemId(actor) == 'second')
assert(not h.SetPage(actor, 2))
assert(h.Init({pageCount = 3}) == h and h.Init({pageCount = 3}) == h)
assert(h.Init() == h and h.GetPageCount() == 3)
for _, invalid in ipairs({0, -1, 1.5, '2', math.huge, 0/0, false}) do
    assert(h.Init({pageCount = invalid}) == false and h.GetPageCount() == 3)
    assert(h.SetPage(actor, invalid) == false and h.GetPage(actor) == 1)
end
assert(h.Init(false) == false and not h.SetPage(actor, 4))

local changes = {}
local off = h.OnChanged(function(id, state, profile)
    changes[#changes + 1] = {id, state.active, state.slots[state.active], profile, h.GetPageCount(id)}
end)
-- A count change refreshes every known actor even when both remain on page 1.
assert(h.GetPage(other) == 1)
assert(h.Init({pageCount = 4}) == h and #changes == 2)
local noticed = {}
for _, change in ipairs(changes) do
    noticed[change[1]] = change
    assert(change[4] == 'default' and change[5] == 4)
end
assert(noticed['PLAYER:ONE'][2] == 2 and noticed['PLAYER:ONE'][3] == 'second')
assert(noticed['PLAYER:TWO'][2] == 1 and noticed['PLAYER:TWO'][3] == nil)
assert(h.GetPage(actor) == 1 and h.GetPage(other) == 1)
assert(h.Init({pageCount = 4}) == h and #changes == 2)
assert(h.Init({pageCount = 3}) == h and #changes == 4)
assert(h.GetPage(actor) == 1 and h.GetPage(other) == 1)
changes = {}
assert(h.SetPage(' PLAYER:ONE ', 2))
assert(#changes == 1 and changes[1][1] == 'PLAYER:ONE')
assert(changes[1][2] == 1 and changes[1][3] == nil and changes[1][4] == 'default')
assert(h.SetPage(actor, 2) and h.CyclePage(actor, 3) == 2 and #changes == 1)
h.SetSlot(actor, 4, 'page2')
h.Select(actor, 4)
assert(h.CyclePage(actor, -1) == 1 and h.GetActiveIndex(actor) == 2)
assert(h.GetActiveItemId(actor) == 'second')
assert(h.CyclePage(actor, -1) == 3 and h.GetActiveItemId(actor) == nil)
h.SetSlot(actor, 9, 'page3')
h.Select(actor, 9)
assert(h.CyclePage(actor, 1) == 1)
assert(h.SetProfile(actor, ' Build '))
assert(h.GetPage(actor) == 1 and h.GetActiveItemId(actor) == nil)
h.SetPage(actor, 2)
h.SetSlot(actor, 5, 'build')
h.Select(actor, 5)
h.SetPage(other, 3)
h.SetSlot(other, 1, 'other')
assert(h.GetPage(actor) == 2 and h.GetPage(other) == 3)
h.SetProfile(actor, 'default')
assert(h.GetPage(actor) == 1 and h.GetActiveItemId(actor) == 'second')
h.SetPage(actor, 2)
assert(h.GetActiveIndex(actor) == 4 and h.GetActiveItemId(actor) == 'page2')
h.SetProfile(actor, 'build')
assert(h.GetPage(actor) == 2 and h.GetActiveIndex(actor) == 5 and h.GetActiveItemId(actor) == 'build')
assert(h.EnsureDefaults(actor, {'replacement'}, 'default'))
h.SetProfile(actor, 'default')
h.SetPage(actor, 3)
h.ClearSlot(actor, 9)
assert(h.EnsureDefaults(actor, {'replacement'}))
assert(h.GetActiveIndex(actor) == 9 and h.GetActiveItemId(actor) == nil)
-- Reduction never discards data, including when writes happen while clamped.
h.SetSlot(actor, 9, 'retained')
local beforeReduction = #changes
assert(h.Init({pageCount = 3}) == h and #changes == beforeReduction)
h.Init({pageCount = 1})
local reducedNotice = false
for i = beforeReduction + 1, #changes do
    if changes[i][1] == 'PLAYER:ONE' and changes[i][2] == 2 and changes[i][3] == 'second' then reducedNotice = true end
end
assert(reducedNotice)
assert(h.GetPage(actor) == 1 and h.GetActiveItemId(actor) == 'second')
h.SetSlot(actor, 3, 'while-clamped')
local beforeIncrease = #changes
h.Init({pageCount = 3})
local increasedNotice = false
for i = beforeIncrease + 1, #changes do
    if changes[i][1] == 'PLAYER:ONE' and changes[i][2] == 9 and changes[i][3] == 'retained' then increasedNotice = true end
end
assert(increasedNotice)
assert(h.GetPage(actor) == 3 and h.GetActiveItemId(actor) == 'retained')
h.SetPage(actor, 1)
assert(h.GetSlot(actor, 3) == 'while-clamped')
off()
local count = #changes
h.SetPage(actor, 2)
assert(#changes == count)
h.SetProfile(actor, 'build')
h.Shutdown()
assert(h.GetPageCount() == 1 and h.GetProfile(actor) == 'default')
assert(h.GetSlot(actor, 1) == nil)
h.Init({pageCount = 3})
h.SetPage(actor, 2)
assert(#changes == count)
-- Writing a different page normalizes page 1 before exporting legacy fields.
local records = {activePage = 2, pages = {
    [1] = {active = 99, slots = 'invalid'},
    [2] = {active = 1, slots = {}}
}}
PlayerData = {
    Get = function() return records end,
    Set = function(_, _, value) records = value end,
}
assert(h.SetSlot('player:legacy', 2, 'item'))
assert(records.active == 1 and type(records.slots) == 'table')
assert(records.pages[1].active == 1 and type(records.pages[1].slots) == 'table')
PlayerData = nil
print('Core.Hotbar paging: ok')
