local StatBar = require("GUI.Components.StatBar")

return function()
    return StatBar({
        name = "lunar_loading_progress", barHeight = 10, label = "Loading",
        formatter = function(_, _, ratio)
            return ExpandString("$percent%", { percent = math.floor(ratio * 100 + 0.5) })
        end,
        style = { width = "100%", height = 32 },
    })
end
