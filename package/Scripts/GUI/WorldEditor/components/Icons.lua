--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/WorldEditor/components/Icons.lua
-- 18x18 geometric icon drawers for the WorldEditor tool cards.

local Icons = {}

function Icons.Cube(self, ctx)
    local r, c = self.contentBounds, self.style.color
    local function box(x, y, w, h) ctx.draw.fill({ x = r.x + x, y = r.y + y, width = w, height = h }, c) end
    box(3, 6, 10, 2); box(3, 14, 10, 2); box(3, 6, 2, 10); box(11, 6, 2, 10)
    box(6, 3, 10, 2); box(14, 3, 2, 10)
    box(4, 5, 2, 1); box(5, 4, 1, 2); box(12, 5, 2, 1); box(13, 4, 1, 2); box(14, 15, 2, 1); box(15, 14, 1, 2)
end

function Icons.Face(self, ctx)
    local r, c = self.contentBounds, self.style.color
    local function box(x, y, w, h) ctx.draw.fill({ x = r.x + x, y = r.y + y, width = w, height = h }, c) end
    box(6, 8, 2, 7); box(4, 7, 6, 1); box(5, 6, 4, 1); box(6, 5, 2, 1)
    box(10, 4, 2, 7); box(8, 11, 6, 1); box(9, 12, 4, 1); box(10, 13, 2, 1)
end

function Icons.Corner(self, ctx)
    local r, c = self.contentBounds, self.style.color
    local function box(x, y, w, h) ctx.draw.fill({ x = r.x + x, y = r.y + y, width = w, height = h }, c) end
    box(4, 4, 2, 11); box(4, 13, 11, 2)
    box(6, 11, 2, 2); box(8, 9, 2, 2); box(10, 7, 2, 2)
    box(9, 5, 6, 2); box(11, 4, 2, 6)
end

function Icons.Paint(self, ctx)
    local r, c = self.contentBounds, self.style.color
    local function box(x, y, w, h) ctx.draw.fill({ x = r.x + x, y = r.y + y, width = w, height = h }, c) end
    box(4, 12, 4, 3); box(5, 15, 2, 1); box(6, 10, 3, 3)
    box(8, 8, 2, 2); box(10, 6, 2, 2); box(12, 4, 2, 2)
end

Icons.BY_TOOL = {
    carve_place = Icons.Cube,
    face = Icons.Face,
    corner = Icons.Corner,
    paint = Icons.Paint,
}

return Icons
