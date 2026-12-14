local Theme = require("GUI.Components.Theme")

return function(root)
    local thumbFrame = root:Panel({
        name = "texmode_thumb_frame",
        pointerEvents = false,
        style = {
            width = 60,
            height = 60,
            padding = 2,
            background = Theme.Colors.panelAlt,
            borderColor = Theme.Colors.border,
            borderWidth = 1,
        },
    })
    return thumbFrame:Image({
        name = "texmode_thumb_img",
        texture = "",
        pointerEvents = false,
        style = { width = 54, height = 54 },
    })

end
