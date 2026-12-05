-- Devices/Prefabs/Delay.lua
-- Flyweight signal delay gate with configurable numeric 'delay' input (seconds).

function on_spawn(ctx)
    ctx.state.elapsed = 0
    ctx.state.queue = {}
    ctx.state.out = false
    ctx.entity:SetOutput("out", false)
    ctx.entity:SetEmissive(false)
end

function on_input_changed(ctx)
    if ctx.port ~= "in" then return end
    local delaySec = tonumber(ctx.entity:GetInput("delay")) or 0.5
    if delaySec < 0 then delaySec = 0 end
    local nextVal = ctx.value == true
    local deliverAt = (ctx.state.elapsed or 0) + delaySec
    table.insert(ctx.state.queue, { at = deliverAt, value = nextVal })
end

function on_update(ctx)
    ctx.state.elapsed = (ctx.state.elapsed or 0) + (ctx.dt or 0)
    local q = ctx.state.queue
    if not q or #q == 0 then return end

    while #q > 0 and q[1].at <= ctx.state.elapsed do
        local item = table.remove(q, 1)
        if ctx.state.out ~= item.value then
            ctx.state.out = item.value
            ctx.entity:SetOutput("out", item.value)
            ctx.entity:SetEmissive(item.value)
        end
    end
end
