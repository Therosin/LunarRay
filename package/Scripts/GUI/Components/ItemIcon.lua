--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

local UI = require("lib.LunarUI")
local ItemIcon = UI.Image:Extend("LunarItemIcon")

function ItemIcon:SetItem(item)
    local texture = item and item.icon
    local visible = type(texture) == "string" and texture ~= ""
    self:SetTexture(visible and texture or "")
    self.overlays = visible and item.iconOverlays or nil
    self:SetVisible(visible)
    return self
end

function ItemIcon:Draw(ctx)
    UI.Image.Draw(self, ctx)
    if type(self.overlays) == "table" and ctx.draw.image then
        for _, texture in ipairs(self.overlays) do
            ctx.draw.image(texture, self.contentBounds, self.tint or { r = 255, g = 255, b = 255, a = 255 })
        end
    end
end

return ItemIcon
