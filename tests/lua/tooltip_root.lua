-- Run from the repository root: lua tests/lua/tooltip_root.lua
-- Tooltips must be screen roots positioned from the cursor, never window children.
package.path = 'package/Scripts/?.lua;package/Scripts/?/init.lua;' .. package.path

local roots = {}
Screen = {
    AddRoot = function(root) roots[#roots + 1] = root end,
    RemoveRoot = function(root)
        for i = #roots, 1, -1 do if roots[i] == root then table.remove(roots, i) end end
    end,
    GetWidth = function() return 1280 end,
    GetHeight = function() return 720 end,
}

local UI = require('lib.LunarUI')
local Tooltip = require('GUI.Components.Tooltip')
local ItemSlot = require('GUI.Components.ItemSlot')

local function isRoot(el)
    for i = 1, #roots do if roots[i] == el then return true end end
    return false
end

-- 1. Attach registers a screen root; Show positions in viewport coords.
local tip = Tooltip.Attach(Tooltip({ name = 'tip_probe' }))
assert(isRoot(tip), 'Tooltip.Attach must register the tooltip as a screen root')
tip:Show({ title = 'Plasma Wrench' }, 100, 200)
assert(tip.visible, 'Show must make the tooltip visible')
assert(tip.style.left == 114 and tip.style.top == 216,
    'tooltip must offset from the cursor position, got ' .. tostring(tip.style.left) .. ',' .. tostring(tip.style.top))

-- 2. Near the viewport edge the tooltip flips instead of running off-screen.
tip:Show({ title = 'Plasma Wrench' }, 1200, 680)
assert(tip.style.left < 1200 and tip.style.top < 680,
    'tooltip near the edge must flip left/up, got ' .. tostring(tip.style.left) .. ',' .. tostring(tip.style.top))
Tooltip.Detach(tip)
assert(not isRoot(tip), 'Tooltip.Detach must remove the screen root')

-- 3. ItemSlot forwards the cursor position through the hover chain.
local seen = nil
local slot = ItemSlot({ index = 1, onHover = function(_, _, _, entered, e)
    seen = { entered = entered, e = e }
end })
slot:Emit('PointerEnter', { x = 500, y = 300 })
assert(seen and seen.entered == true and type(seen.e) == 'table'
    and seen.e.x == 500 and seen.e.y == 300,
    'PointerEnter must forward the cursor event to onHover')
slot:Emit('PointerLeave', { x = 501, y = 301 })
assert(seen.entered == false, 'PointerLeave must forward entered=false')

print('screen-root tooltip: ok')
