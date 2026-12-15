local Theme = require("GUI.Components.Theme")

return function(getVal, setVal)
    local function addSliderRow(parent, label, sec, key, minV, maxV, step, fmt, fallback)
        local cur = tonumber(getVal(sec, key, fallback)) or fallback
        local row = parent:Row({
            style = { width = "100%", height = 34, gap = 10, align = "center" },
        })
        row:Label({
            text = label,
            style = { width = 195, height = 24, fontSize = 14, color = Theme.Colors.text },
        })
        local valLabel = row:Label({
            text = string.format(fmt or "%.0f", cur),
            align = "end",
            style = { width = 62, height = 24, fontSize = 14, color = Theme.Colors.accent },
        })
        local slider = row:Slider({
            min = minV,
            max = maxV,
            step = step,
            value = cur,
            style = { flexGrow = 1, height = 26 },
        })
        slider:On("Change", function(_, e)
            local v = e.value
            valLabel:SetText(string.format(fmt or "%.0f", v))
            setVal(sec, key, v)
        end)
    end

    local function addToggleRow(parent, label, sec, key, fallback)
        local cur = getVal(sec, key, fallback) == true
        local toggle = parent:Toggle({
            text = label,
            value = cur,
            style = { width = "100%", height = 32 },
        })
        toggle:On("Change", function(_, e)
            setVal(sec, key, e.value == true)
        end)
    end

    return addSliderRow, addToggleRow
end
