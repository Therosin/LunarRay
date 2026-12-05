-- Devices/Prefabs/AutoDoor.lua
-- Flyweight automatic door: toggles collision (SetSolid) and visual slide/tint.
-- Driven by 'open' input when wired, or toggled manually via interact when unwired.

local function setDoorOpen(ctx, open)
    ctx.state.is_open = open
    ctx.entity:SetSolid(not open)
    ctx.entity:SetOutput("is_open", open)
    if open then
        ctx.entity:SetColor(78, 178, 162, 150)
        ctx.entity:SetVisualScale(1.0, 0.14, 1.0)
        ctx.entity:SetVisualOffset(0.0, 0.86, 0.0)
    else
        ctx.entity:SetColor(122, 134, 150, 255)
        ctx.entity:SetVisualScale(1.0, 1.0, 1.0)
        ctx.entity:SetVisualOffset(0.0, 0.0, 0.0)
    end
end

function on_spawn(ctx)
    setDoorOpen(ctx, false)
end

function on_input_changed(ctx)
    if ctx.port ~= "open" then return end
    setDoorOpen(ctx, ctx.value == true)
end

function on_interact(ctx)
    -- Allow manual toggle only when no external wire is actively driving 'open'
    if IO and IO.GetWires then
        local wires = IO.GetWires(ctx.entity)
        if wires and wires.incoming and #wires.incoming > 0 then
            return
        end
    end
    setDoorOpen(ctx, not ctx.state.is_open)
end
