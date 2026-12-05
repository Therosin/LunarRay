-- GUI/Components/ActionBar.lua
-- Reusable horizontal LunarUI toolbar component shared across game/tool windows.

local UI = require("lib.LunarUI")

local ActionBar = {}

--- Creates a horizontal row of compact action buttons.
--- @param opts table { name?, gap?, items = { { text, onClick, width? }, ... } }
function ActionBar.Create(opts)
    opts = opts or {}
    local row = UI.Panel({
        name = opts.name or "action_bar",
        style = {
            direction = "row",
            gap = opts.gap or 6,
            height = opts.height or 26,
            alignItems = "stretch",
        },
    })

    local items = opts.items or {}
    for i = 1, #items do
        local item = items[i]
        row:Button({
            name = item.name or ("btn_" .. tostring(i)),
            text = item.text or "Action",
            style = {
                height = opts.height or 26,
                width = item.width,
                minWidth = item.minWidth or 54,
                fontSize = 14,
                padding = { x = 8, y = 2 },
            },
            events = {
                Click = function(self, e)
                    if type(item.onClick) == "function" then
                        item.onClick(self, e)
                    end
                end,
            },
        })
    end

    return row
end

return ActionBar
