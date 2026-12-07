--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- Devices/Prefabs/Lamp.lua
-- Flyweight indicator lamp driven by boolean input 'on', casting a dynamic local point light when active.

local lampColors = {
    lamp_red = { r = 255, g = 55, b = 40 },
    lamp_green = { r = 90, g = 255, b = 60 },
    lamp_blue = { r = 45, g = 140, b = 255 },
}
local warmWhite = { r = 255, g = 216, b = 132 }

local function applyLamp(ent, isOn)
    if isOn then
        local color = lampColors[ent:GetPrefabId()] or warmWhite
        ent:SetColor(color.r, color.g, color.b, 255)
        ent:SetEmissive(true)
        if ent.SetLight then
            ent:SetLight({
                color = color,
                intensity = 2.0,
                radius = 12.0,
                offsetY = 0.55,
            })
        end
    else
        ent:SetColor(86, 92, 102, 255)
        ent:SetEmissive(false)
        if ent.ClearLight then
            ent:ClearLight()
        end
    end
end

function on_spawn(ctx)
    ctx.state.on = false
    applyLamp(ctx.entity, false)
end

function on_load(ctx)
    applyLamp(ctx.entity, ctx.state.on == true)
end

function on_input_changed(ctx)
    local isOn = ctx.value == true
    ctx.state.on = isOn
    applyLamp(ctx.entity, isOn)
end
