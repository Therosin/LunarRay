--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/VitalsHud/components/PoolBar.lua
-- Thin vital-pool adapter over GUI.Components.StatBar.

local StatBar = require("GUI.Components.StatBar")
local Theme = require("GUI.Components.Theme")

local DEFAULT_COLORS = {
    health  = { fill = Theme.Colors.success, warn = Theme.Colors.warning, low = Theme.Colors.danger },
    stamina = { fill = Theme.Colors.accent,  warn = Theme.Colors.warning, low = Theme.Colors.danger },
    oxygen  = { fill = Theme.Colors.info,    warn = Theme.Colors.warning, low = Theme.Colors.danger },
    hunger  = { fill = Theme.Colors.warning, warn = Theme.Colors.warning, low = Theme.Colors.danger },
    shield  = { fill = Theme.Colors.info,    warn = Theme.Colors.info,    low = Theme.Colors.accent },
}

local PoolBar = {}

function PoolBar.Create(pool)
    local palette = DEFAULT_COLORS[pool.id] or { fill = Theme.Colors.accent }
    return StatBar({
        name = "vital_pool_" .. tostring(pool.id),
        label = pool.name or pool.id,
        value = pool.value or 0,
        max = pool.max or 100,
        barHeight = 10,
        fillColor = pool.color or palette.fill,
        warnColor = pool.warnColor or palette.warn,
        lowColor = pool.lowColor or palette.low,
    })
end

return PoolBar
