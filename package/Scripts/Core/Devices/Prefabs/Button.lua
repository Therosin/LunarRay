-- Devices/Prefabs/Button.lua
-- Flyweight momentary pulse button (emits true for 0.5s on interact).

local PULSE_DURATION = 0.5

local function applyVisual(ent, active)
    if active then
        ent:SetColor(245, 118, 92, 255)
        ent:SetEmissive(true)
    else
        ent:SetColor(165, 92, 84, 255)
        ent:SetEmissive(false)
    end
end

function on_spawn(ctx)
    ctx.state.remaining = 0
    ctx.state.active = false
    ctx.entity:SetOutput("out", false)
    applyVisual(ctx.entity, false)
end

function on_interact(ctx)
    ctx.state.remaining = PULSE_DURATION
    if not ctx.state.active then
        ctx.state.active = true
        ctx.entity:SetOutput("out", true)
        applyVisual(ctx.entity, true)
    end
end

function on_update(ctx)
    if not ctx.state.active then return end
    ctx.state.remaining = (ctx.state.remaining or 0) - (ctx.dt or 0)
    if ctx.state.remaining <= 0 then
        ctx.state.remaining = 0
        ctx.state.active = false
        ctx.entity:SetOutput("out", false)
        applyVisual(ctx.entity, false)
    end
end
