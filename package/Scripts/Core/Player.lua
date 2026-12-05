--[[
 Copyright (C) 2026 Theros <https://github.com/therosin>

 This file is part of LunarRay.

 LunarRay is free software: you can redistribute it and/or modify
 it under the terms of the GNU General Public License as published by
 the Free Software Foundation, either version 3 of the License, or
 (at your option) any later version.
--]]

-- LunarRay Default First-Person Player Controller (Game Logic in Lua)
-- The C# engine provides octree collision sweeps (move_and_slide) & fluid sensors;
-- this script owns the arcady/forgiving movement feel, jumping, crouching, swimming, and fly mode.

local STAND_HEIGHT      = 1.75
local STAND_EYE_HEIGHT  = 1.56
local CROUCH_HEIGHT     = 1.32
local CROUCH_EYE_HEIGHT = 1.14

local GROUND_ACCEL      = 54.0
local GROUND_FRICTION   = 11.5
local AIR_ACCEL         = 20.0
local AIR_DRAG          = 1.2
local COYOTE_TIME       = 0.13   -- grace window to jump after stepping off a ledge
local JUMP_BUFFER_TIME  = 0.13   -- grace window when pressing jump slightly before landing

local SWIM_ACCEL        = 22.0
local SWIM_DRAG         = 4.8
local SWIM_UP_SPEED     = 4.8
local SWIM_DIVE_SPEED   = 4.4
local SWIM_GRAVITY      = 3.8

local state = {
    user_fly = false,
    coyote_timer = 0.0,
    jump_buffer = 0.0,
    was_jump_held = false,
}

local function clamp(v, lo, hi)
    if v < lo then return lo end
    if v > hi then return hi end
    return v
end

local function approach_zero(v, amount)
    if v > amount then return v - amount end
    if v < -amount then return v + amount end
    return 0.0
end

function on_init(player)
    player.radius = 0.34
    player.height = STAND_HEIGHT
    player.eye_height = STAND_EYE_HEIGHT
    player.is_flying = false
    player.mode_label = "Walking"
    player:log("Player controller initialized (scripts/player.lua)")
end

local function update_look(player, input)
    if not input.captured then
        return
    end
    player.yaw = player.yaw + (input.mouse_dx * input.mouse_sensitivity)
    local pitch_sign = input.invert_y and 1.0 or -1.0
    player.pitch = clamp(player.pitch + (input.mouse_dy * input.mouse_sensitivity * pitch_sign), -1.52, 1.52)
end

local function update_fly_movement(player, input, dt)
    local cos_pitch = math.cos(player.pitch)
    local fx = cos_pitch * math.cos(player.yaw)
    local fy = math.sin(player.pitch)
    local fz = cos_pitch * math.sin(player.yaw)

    -- Right vector = normalize(cross(forward, up))
    local rx = -math.sin(player.yaw)
    local rz =  math.cos(player.yaw)

    local mx = (fx * input.forward) + (rx * input.strafe)
    local my = (fy * input.forward)
    local mz = (fz * input.forward) + (rz * input.strafe)

    if input.jump_down then my = my + 1.0 end
    if input.crouch_down then my = my - 1.0 end

    local len = math.sqrt((mx * mx) + (my * my) + (mz * mz))
    local speed = player.fly_speed * (input.sprint_down and player.sprint_multiplier or 1.0)
    if len > 0.0001 then
        local inv = (speed * dt) / len
        player:move_noclip(mx * inv, my * inv, mz * inv)
    else
        player:move_noclip(0.0, 0.0, 0.0)
    end

    player.vx = 0.0
    player.vy = 0.0
    player.vz = 0.0
    player.is_flying = true
    player.is_crouching = false
    player.is_sprinting = input.sprint_down
    player.eye_height = STAND_EYE_HEIGHT
    player.mode_label = input.edit_mode and "Edit Fly" or "Flying [V]"
end

local function update_fluid_movement(player, input, dt)
    local visc = math.max(1, player.fluid_viscosity)
    local visc_factor = 1.0 / (1.0 + ((visc - 1) * 0.55))

    local fx = math.cos(player.yaw)
    local fz = math.sin(player.yaw)
    local rx = -fz
    local rz =  fx

    local wish_x = (fx * input.forward) + (rx * input.strafe)
    local wish_z = (fz * input.forward) + (rz * input.strafe)
    local wish_len = math.sqrt((wish_x * wish_x) + (wish_z * wish_z))
    if wish_len > 1.0 then
        wish_x = wish_x / wish_len
        wish_z = wish_z / wish_len
    end

    local max_swim = player.walk_speed * 0.72 * visc_factor * (input.sprint_down and 1.28 or 1.0)
    local accel = SWIM_ACCEL * visc_factor
    player.vx = player.vx + (wish_x * max_swim - player.vx) * math.min(1.0, accel * dt)
    player.vz = player.vz + (wish_z * max_swim - player.vz) * math.min(1.0, accel * dt)

    -- Fluid buoyancy, swimming upward, diving, and forgiving surface hop onto beaches
    if input.jump_down then
        if player.submersion < 0.60 and (player.hit_wall or player.is_grounded) then
            -- Easy hop out of water onto shoreline ledges
            player.vy = math.sqrt(2.0 * player.gravity * (player.jump_height * 0.72))
        else
            local target_up = SWIM_UP_SPEED * visc_factor
            player.vy = player.vy + (target_up - player.vy) * math.min(1.0, 9.0 * dt)
        end
    elseif input.crouch_down then
        local target_down = -SWIM_DIVE_SPEED * visc_factor
        player.vy = player.vy + (target_down - player.vy) * math.min(1.0, 8.0 * dt)
    else
        -- Gentle buoyancy drag + slight sink
        local sink = -SWIM_GRAVITY * visc_factor
        player.vy = player.vy + (sink - player.vy) * math.min(1.0, SWIM_DRAG * dt)
    end

    player.is_flying = false
    player.is_crouching = false
    player.is_sprinting = input.sprint_down and (wish_len > 0.1)
    player.height = STAND_HEIGHT
    player.eye_height = STAND_EYE_HEIGHT
    player:move_and_slide(dt, player.step_height)

    local fid = player.fluid_id ~= "" and player.fluid_id or "fluid"
    player.mode_label = player.is_head_in_fluid and ("Diving (" .. fid .. ")") or ("Swimming (" .. fid .. ")")
end

local function update_ground_movement(player, input, dt)
    local fx = math.cos(player.yaw)
    local fz = math.sin(player.yaw)
    local rx = -fz
    local rz =  fx

    local wish_x = (fx * input.forward) + (rx * input.strafe)
    local wish_z = (fz * input.forward) + (rz * input.strafe)
    local wish_len = math.sqrt((wish_x * wish_x) + (wish_z * wish_z))
    if wish_len > 1.0 then
        wish_x = wish_x / wish_len
        wish_z = wish_z / wish_len
    end

    -- Crouch & Sprint
    local crouching = input.crouch_down and player.is_grounded
    local sprinting = input.sprint_down and (not crouching) and (input.forward > 0.1)
    player.is_crouching = crouching
    player.is_sprinting = sprinting
    player.height = crouching and CROUCH_HEIGHT or STAND_HEIGHT
    player.eye_height = crouching and CROUCH_EYE_HEIGHT or STAND_EYE_HEIGHT

    local target_speed = player.walk_speed
    if crouching then
        target_speed = target_speed * 0.52
    elseif sprinting then
        target_speed = target_speed * math.min(player.sprint_multiplier, 1.75)
    end

    -- Coyote time & Jump buffer for forgiving platforming over uneven voxel terrain
    if player.is_grounded then
        state.coyote_timer = COYOTE_TIME
    else
        state.coyote_timer = math.max(0.0, state.coyote_timer - dt)
    end

    if input.jump_pressed then
        state.jump_buffer = JUMP_BUFFER_TIME
    else
        state.jump_buffer = math.max(0.0, state.jump_buffer - dt)
    end

    -- Horizontal velocity (snappy on ground, forgiving steering in air)
    if player.is_grounded then
        local speed = math.sqrt((player.vx * player.vx) + (player.vz * player.vz))
        if speed > 0.001 then
            local drop = speed * GROUND_FRICTION * dt
            local new_speed = math.max(0.0, speed - drop)
            local scale = new_speed / speed
            player.vx = player.vx * scale
            player.vz = player.vz * scale
        end

        if wish_len > 0.01 then
            local tvx = wish_x * target_speed
            local tvz = wish_z * target_speed
            local blend = math.min(1.0, (GROUND_ACCEL * dt) / math.max(target_speed, 1.0))
            player.vx = player.vx + ((tvx - player.vx) * blend)
            player.vz = player.vz + ((tvz - player.vz) * blend)
        elseif math.abs(player.vx) < 0.04 and math.abs(player.vz) < 0.04 then
            player.vx = 0.0
            player.vz = 0.0
        end
    else
        -- Air control & light air drag
        local drag = math.max(0.0, 1.0 - (AIR_DRAG * dt))
        player.vx = player.vx * drag
        player.vz = player.vz * drag

        if wish_len > 0.01 then
            player.vx = player.vx + (wish_x * AIR_ACCEL * dt)
            player.vz = player.vz + (wish_z * AIR_ACCEL * dt)
            local hspeed = math.sqrt((player.vx * player.vx) + (player.vz * player.vz))
            local max_air = target_speed * 1.08
            if hspeed > max_air then
                local s = max_air / hspeed
                player.vx = player.vx * s
                player.vz = player.vz * s
            end
        end
    end

    -- Execute jump when buffered & within coyote grace window
    if state.jump_buffer > 0.0 and state.coyote_timer > 0.0 then
        player.vy = math.sqrt(2.0 * player.gravity * player.jump_height)
        state.jump_buffer = 0.0
        state.coyote_timer = 0.0
    end

    -- Variable jump height: releasing Space early trims upward burst slightly
    if (not input.jump_down) and state.was_jump_held and player.vy > 3.0 then
        player.vy = player.vy * 0.62
    end
    state.was_jump_held = input.jump_down

    -- Gravity (clamped terminal velocity)
    player.vy = math.max(-42.0, player.vy - (player.gravity * dt))
    player.is_flying = false

    -- Run engine octree collision sweep with forgiving auto step-up
    player:move_and_slide(dt, player.step_height)

    -- Status label for HUD
    if not player.is_grounded then
        player.mode_label = player.vy >= 0.0 and "Jumping" or "Falling"
    elseif crouching then
        player.mode_label = "Crouching"
    elseif sprinting and wish_len > 0.1 then
        player.mode_label = "Sprinting"
    elseif wish_len > 0.1 then
        player.mode_label = "Walking"
    else
        player.mode_label = "Standing"
    end
end

function on_update(player, input, dt)
    update_look(player, input)

    if (not input.edit_mode) and input.fly_toggle_pressed then
        state.user_fly = not state.user_fly
        if not state.user_fly then
            player.vy = 0.0
        end
    end

    if input.edit_mode or state.user_fly then
        update_fly_movement(player, input, dt)
        return
    end

    if player.is_in_fluid then
        update_fluid_movement(player, input, dt)
        return
    end

    update_ground_movement(player, input, dt)
end
