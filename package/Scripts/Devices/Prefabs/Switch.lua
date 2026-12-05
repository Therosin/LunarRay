-- Devices/Prefabs/Switch.lua
-- Flyweight toggle switch script; per-instance state lives in ctx.state.

local function applyVisual(ent, on)
    if on then
        ent:SetColor(78, 212, 138, 255)
        ent:SetEmissive(true)
    else
        ent:SetColor(95, 110, 128, 255)
        ent:SetEmissive(false)
    end
end

function on_spawn(ctx)
    ctx.state.on = false
    ctx.entity:SetOutput("out", false)
    applyVisual(ctx.entity, false)
end

function on_interact(ctx)
    ctx.state.on = not ctx.state.on
    ctx.entity:SetOutput("out", ctx.state.on)
    applyVisual(ctx.entity, ctx.state.on)
end
