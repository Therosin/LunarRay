---@diagnostic disable: lowercase-global

-- Devices/Prefabs/AutoDoor.lua
-- Flyweight automatic door: toggles collision (SetSolid) and animates visual slide/tint.
-- Driven by 'open' input when wired, or toggled manually via interact when unwired.

local openAnim = Animation and Animation()
    :parallel(function(anim)
        anim:tween { duration = 0.35, easing = "outCubic" }
            :visualScaleTo(1.0, 0.14, 1.0)
        anim:tween { duration = 0.35, easing = "outCubic" }
            :visualOffsetTo(0.0, 0.86, 0.0)
        anim:tween { duration = 0.25, easing = "outQuad" }
            :colorTo(78, 178, 162, 150)
    end) or nil

local closeAnim = Animation and Animation()
    :parallel(function(anim)
        anim:tween { duration = 0.35, easing = "inOutCubic" }
            :visualScaleTo(1.0, 1.0, 1.0)
        anim:tween { duration = 0.35, easing = "inOutCubic" }
            :visualOffsetTo(0.0, 0.0, 0.0)
        anim:tween { duration = 0.25, easing = "outQuad" }
            :colorTo(122, 134, 150, 255)
    end)
    :call(function(ctx)
        if ctx and ctx.entity and ctx.entity:IsValid() then
            ctx.entity:SetSolid(true)
        end
    end) or nil

local function applyInstant(ctx, open)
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

local function setDoorOpen(ctx, open, instant)
    ctx.state.is_open = open
    ctx.entity:SetOutput("is_open", open)

    if instant or not openAnim or not closeAnim then
        ctx.entity:SetSolid(not open)
        applyInstant(ctx, open)
        return
    end

    if open then
        ctx.entity:SetSolid(false)
        openAnim:run(ctx, { replace = true })
    else
        closeAnim:run(ctx, { replace = true })
    end
end

function on_spawn(ctx)
    setDoorOpen(ctx, false, true)
end

function on_input_changed(ctx)
    if ctx.port ~= "open" then return end
    setDoorOpen(ctx, ctx.value == true, false)
end

function on_interact(ctx)
    -- Allow manual toggle only when no external wire is actively driving 'open'
    if IO and IO.GetWires then
        local wires = IO.GetWires(ctx.entity)
        if wires and wires.incoming and #wires.incoming > 0 then
            return
        end
    end
    setDoorOpen(ctx, not ctx.state.is_open, false)
end
