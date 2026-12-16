--[[
  Copyright (C) 2026 Theros <https://github.com/therosin>

  This file is part of LunarRay.

  LunarRay is free software: you can redistribute it and/or modify
  it under the terms of the GNU General Public License as published by
  the Free Software Foundation, either version 3 of the License, or
  (at your option) any later version.
--]]

-- Devices/Prefabs/Torch.lua
-- Placeable standing torch driven by generic entity fire effects, dynamic/static
-- voxel lighting, AI affordances, E-interact toggling, and boolean IO input 'on'.

local function applyTorchState(ent, isOn)
    if ent.SetEffectEnabled then
        ent:SetEffectEnabled("flame", isOn)
    end

    if ent.SetLight then
        ent:SetLight({
            color = "#FFAD52",
            intensity = 1.7,
            radius = 13.0,
            offset = { 0.0, 1.45, 0.0 },
            enabled = isOn,
        })
    end

    if isOn then
        if ent.SetStaticLight then
            ent:SetStaticLight(12, { offsetY = 1.45 })
        end
        if ent.SetAffordances then
            ent:SetAffordances({
                comfort = 0.55,
                curiosity = 0.35,
                danger = 0.25,
                interaction = 0.50,
            })
        end
    else
        if ent.ClearStaticLight then
            ent:ClearStaticLight()
        end
        if ent.SetAffordances then
            ent:SetAffordances({
                comfort = 0.0,
                curiosity = 0.15,
                danger = 0.0,
                interaction = 0.50,
            })
        end
    end
end

function on_spawn(ctx)
    local isOn = ctx.state.on ~= false
    ctx.state.on = isOn
    applyTorchState(ctx.entity, isOn)
end

function on_load(ctx)
    local isOn = ctx.state.on ~= false
    ctx.state.on = isOn
    applyTorchState(ctx.entity, isOn)
end

function on_interact(ctx)
    local isOn = not (ctx.state.on ~= false)
    ctx.state.on = isOn
    applyTorchState(ctx.entity, isOn)
end

function on_input_changed(ctx)
    local isOn = ctx.value == true
    ctx.state.on = isOn
    applyTorchState(ctx.entity, isOn)
end
