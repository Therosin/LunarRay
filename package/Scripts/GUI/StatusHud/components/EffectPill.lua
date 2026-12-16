--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- GUI/StatusHud/components/EffectPill.lua
-- Active status effect badge showing name, stack count, and remaining time.

local Badge = require("GUI.Components.Badge")

local EffectPill = {}

local function formatEffect(effect)
    local parts = { effect.name or effect.id }
    if (tonumber(effect.stacks) or 1) > 1 then
        parts[#parts + 1] = ExpandString("x$stacks", { stacks = effect.stacks })
    end
    if effect.remaining ~= nil then
        parts[#parts + 1] = ExpandString("${seconds}s", { seconds = math.ceil(effect.remaining) })
    end
    return table.concat(parts, " ")
end

function EffectPill.Create(effect)
    return Badge({
        name = "status_effect_" .. tostring(effect.id),
        text = formatEffect(effect),
        tone = effect.tone or "info",
        height = 22,
        padding = { x = 8, y = 2 },
    })
end

return EffectPill
