-- Devices/Prefabs/Lamp.lua
-- Flyweight indicator lamp driven by boolean input 'on'.

local function applyLamp(ent, isOn)
    if isOn then
        ent:SetColor(255, 224, 118, 255)
        ent:SetEmissive(true)
    else
        ent:SetColor(86, 92, 102, 255)
        ent:SetEmissive(false)
    end
end

function on_spawn(ctx)
    ctx.state.on = false
    applyLamp(ctx.entity, false)
end

function on_input_changed(ctx)
    local isOn = ctx.value == true
    ctx.state.on = isOn
    applyLamp(ctx.entity, isOn)
end
