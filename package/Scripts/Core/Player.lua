--[[
  Copyright (C) 2026 Theros <https://github.com/therosin>

  This file is part of LunarRay.

  LunarRay is free software: you can redistribute it and/or modify
  it under the terms of the GNU General Public License as published by
  the Free Software Foundation, either version 3 of the License, or
  (at your option) any later version.
--]]

-- LunarRay Default First-Person Player Controller
--
-- Source-inspired movement with directional acceleration,
-- air strafing, bunny hopping and cumulative momentum.
--
-- The C# engine provides octree collision sweeps and fluid sensors.
-- This script owns movement behaviour and player state.

-- ============================================================
-- Configuration
-- ============================================================

local STAND_HEIGHT      = 1.75
local STAND_EYE_HEIGHT  = 1.56
local CROUCH_HEIGHT     = 1.32
local CROUCH_EYE_HEIGHT = 1.14

-- Ground movement
local GROUND_STOP_SPEED = 2.0
local CROUCH_MULTIPLIER = 0.52

-- Air movement
local AIR_DRAG          = 0.04

-- Bunny hopping
local AUTO_BHOP         = true
local BHOP_MIN_SPEED    = 0.85
local BHOP_ALIGNMENT    = 0.75

-- Tuning for acceleration, friction, air-strafe and bunny-hop momentum comes
-- from engine.toml [controls]: player.ground_accel, player.ground_friction,
-- player.air_accel, player.air_wish_ratio, player.bhop_max_speed and
-- player.bhop_forward_gain.

-- Jump assistance
local COYOTE_TIME       = 0.13
local JUMP_BUFFER_TIME  = 0.13
local TERMINAL_VELOCITY = 42.0

-- Swimming
local SWIM_ACCEL        = 22.0
local SWIM_DRAG         = 4.8
local SWIM_UP_SPEED     = 4.8
local SWIM_DIVE_SPEED   = 4.4
local SWIM_GRAVITY      = 3.8

-- ============================================================
-- Controller state
-- ============================================================

local state             = {
    user_fly = false,
    coyote_timer = 0.0,
    jump_buffer = 0.0,
    was_jump_held = false,
    jump_consumed = false,
}

-- ============================================================
-- Utilities
-- ============================================================

local function clamp(v, lo, hi)
    if v < lo then return lo end
    if v > hi then return hi end
    return v
end

local function horizontal_speed(player)
    return math.sqrt(
        player.vx * player.vx +
        player.vz * player.vz
    )
end

local function reset_jump_state()
    state.coyote_timer = 0.0
    state.jump_buffer = 0.0
    state.was_jump_held = false
    state.jump_consumed = false
end

local function get_wish_direction(player, input)
    local fx = math.cos(player.yaw)
    local fz = math.sin(player.yaw)

    local rx = -fz
    local rz = fx

    local wx = fx * input.forward + rx * input.strafe
    local wz = fz * input.forward + rz * input.strafe

    local length = math.sqrt(wx * wx + wz * wz)

    if length > 0.0001 then
        wx = wx / length
        wz = wz / length
    else
        wx = 0.0
        wz = 0.0
    end

    return wx, wz, math.min(length, 1.0), fx, fz
end

-- ============================================================
-- Movement physics
-- ============================================================

-- Accelerate along the requested direction rather than
-- interpolating the entire velocity vector.
--
-- This preserves perpendicular momentum and allows
-- Source-style air strafing.

local function accelerate(
    player,
    wx,
    wz,
    wish_speed,
    accel,
    dt,
    accel_reference_speed
)
    if wish_speed <= 0.0 then
        return
    end

    local current_speed =
        player.vx * wx +
        player.vz * wz

    local add_speed = wish_speed - current_speed

    if add_speed <= 0.0 then
        return
    end

    local reference_speed =
        accel_reference_speed or wish_speed

    local accel_speed = math.min(
        accel * reference_speed * dt,
        add_speed
    )

    player.vx = player.vx + wx * accel_speed
    player.vz = player.vz + wz * accel_speed
end

-- Ground friction is applied independently of acceleration.
-- Unlike velocity interpolation, this allows walking and
-- sprinting to reach their intended movement speeds.

local function apply_ground_friction(player, dt)
    local speed = horizontal_speed(player)

    if speed < 0.001 then
        player.vx = 0.0
        player.vz = 0.0
        return
    end

    local control = math.max(speed, GROUND_STOP_SPEED)
    local drop = control * player.ground_friction * dt

    local new_speed = math.max(0.0, speed - drop)
    local scale = new_speed / speed

    player.vx = player.vx * scale
    player.vz = player.vz * scale
end

-- Very light air drag to preserve momentum while preventing
-- indefinite movement without input.

local function apply_air_drag(player, dt)
    local drag = math.exp(-AIR_DRAG * dt)

    player.vx = player.vx * drag
    player.vz = player.vz * drag
end

local function limit_horizontal_speed(player, max_speed)
    local speed = horizontal_speed(player)

    if speed > max_speed and speed > 0.0001 then
        local scale = max_speed / speed

        player.vx = player.vx * scale
        player.vz = player.vz * scale
    end
end

-- Reward consecutive forward jumps with a small cumulative
-- momentum bonus.
--
-- Requires existing momentum and alignment with the player's
-- forward direction. Jumping from rest cannot generate speed.

local function apply_bhop_bonus(player, input, fx, fz, run_speed, forward_gain)
    if input.forward <= 0.1 then
        return
    end

    local speed = horizontal_speed(player)

    if speed < run_speed * BHOP_MIN_SPEED then
        return
    end

    local forward_speed =
        player.vx * fx +
        player.vz * fz

    local alignment = forward_speed / speed

    if alignment < BHOP_ALIGNMENT then
        return
    end

    local gain = run_speed * forward_gain

    player.vx = player.vx + fx * gain
    player.vz = player.vz + fz * gain
end

-- ============================================================
-- Initialization
-- ============================================================

function on_init(player)
    player.radius = 0.34
    player.height = STAND_HEIGHT
    player.eye_height = STAND_EYE_HEIGHT

    player.is_flying = false
    player.is_crouching = false
    player.is_sprinting = false

    player.mode_label = "Walking"

    state.user_fly = false
    reset_jump_state()

    player:log(
        "Player controller initialized (Source-inspired movement)"
    )
end

-- ============================================================
-- Camera
-- ============================================================

local function update_look(player, input)
    if not input.captured then
        return
    end

    player.yaw = player.yaw +
        input.mouse_dx * input.mouse_sensitivity

    local pitch_sign = input.invert_y and 1.0 or -1.0

    player.pitch = clamp(
        player.pitch +
        input.mouse_dy *
        input.mouse_sensitivity *
        pitch_sign,
        -1.52,
        1.52
    )
end

-- ============================================================
-- Fly movement
-- ============================================================

local function update_fly_movement(player, input, dt)
    local cos_pitch = math.cos(player.pitch)

    local fx = cos_pitch * math.cos(player.yaw)
    local fy = math.sin(player.pitch)
    local fz = cos_pitch * math.sin(player.yaw)

    local rx = -math.sin(player.yaw)
    local rz = math.cos(player.yaw)

    local mx = fx * input.forward + rx * input.strafe
    local my = fy * input.forward
    local mz = fz * input.forward + rz * input.strafe

    if input.jump_down then
        my = my + 1.0
    end

    if input.crouch_down then
        my = my - 1.0
    end

    local len = math.sqrt(
        mx * mx +
        my * my +
        mz * mz
    )

    local speed = player.fly_speed *
        (input.sprint_down and player.sprint_multiplier or 1.0)

    if len > 0.0001 then
        local inv = speed * dt / len

        player:move_noclip(
            mx * inv,
            my * inv,
            mz * inv
        )
    else
        player:move_noclip(0.0, 0.0, 0.0)
    end

    player.vx = 0.0
    player.vy = 0.0
    player.vz = 0.0

    player.is_flying = true
    player.is_crouching = false
    player.is_sprinting = input.sprint_down

    player.height = STAND_HEIGHT
    player.eye_height = STAND_EYE_HEIGHT

    player.mode_label =
        input.edit_mode and "Edit Fly" or "Flying [V]"

    reset_jump_state()
end

-- ============================================================
-- Fluid movement
-- ============================================================

local function update_fluid_movement(player, input, dt)
    local visc = math.max(1, player.fluid_viscosity)
    local visc_factor = 1.0 / (1.0 + ((visc - 1) * 0.55))

    local wx, wz, wish_len =
        get_wish_direction(player, input)

    local max_swim =
        player.walk_speed *
        0.72 *
        visc_factor *
        (input.sprint_down and 1.28 or 1.0)

    local accel = SWIM_ACCEL * visc_factor
    local blend = math.min(1.0, accel * dt)

    player.vx = player.vx +
        (wx * wish_len * max_swim - player.vx) * blend

    player.vz = player.vz +
        (wz * wish_len * max_swim - player.vz) * blend

    -- Buoyancy, diving and shoreline hopping.

    if input.jump_down then
        if player.submersion < 0.60 and
            (player.hit_wall or player.is_grounded)
        then
            player.vy = math.sqrt(
                2.0 *
                player.gravity *
                (player.jump_height * 0.72)
            )
        else
            local target_up = SWIM_UP_SPEED * visc_factor

            player.vy = player.vy +
                (target_up - player.vy) *
                math.min(1.0, 9.0 * dt)
        end
    elseif input.crouch_down then
        local target_down = -SWIM_DIVE_SPEED * visc_factor

        player.vy = player.vy +
            (target_down - player.vy) *
            math.min(1.0, 8.0 * dt)
    else
        local sink = -SWIM_GRAVITY * visc_factor

        player.vy = player.vy +
            (sink - player.vy) *
            math.min(1.0, SWIM_DRAG * dt)
    end

    player.is_flying = false
    player.is_crouching = false
    player.is_sprinting =
        input.sprint_down and wish_len > 0.1

    player.height = STAND_HEIGHT
    player.eye_height = STAND_EYE_HEIGHT

    player:move_and_slide(dt, player.step_height)

    local fid =
        player.fluid_id ~= "" and player.fluid_id or "fluid"

    player.mode_label = player.is_head_in_fluid
        and ("Diving (" .. fid .. ")")
        or ("Swimming (" .. fid .. ")")

    reset_jump_state()
end

-- ============================================================
-- Ground and air movement
-- ============================================================

local function update_ground_movement(player, input, dt)
    local wx, wz, wish_len, fx, fz =
        get_wish_direction(player, input)

    local grounded = player.is_grounded

    -- --------------------------------------------------------
    -- Crouching and sprinting
    -- --------------------------------------------------------

    local crouching =
        input.crouch_down and grounded

    local sprinting =
        input.sprint_down and
        not crouching and
        input.forward > 0.1

    player.is_crouching = crouching
    player.is_sprinting = sprinting

    player.height =
        crouching and CROUCH_HEIGHT or STAND_HEIGHT

    player.eye_height =
        crouching and CROUCH_EYE_HEIGHT or STAND_EYE_HEIGHT

    local walk_speed = player.walk_speed

    local run_speed = walk_speed * player.sprint_multiplier

    local target_speed = walk_speed

    if crouching then
        target_speed = walk_speed * CROUCH_MULTIPLIER
    elseif sprinting then
        target_speed = run_speed
    end

    local wish_speed = target_speed * wish_len

    -- Absolute momentum ceiling, independent of whether
    -- Shift remains held during a bunny-hop chain.

    local max_momentum_speed =
        run_speed * player.bhop_max_speed

    -- --------------------------------------------------------
    -- Coyote time
    -- --------------------------------------------------------

    if grounded and not state.jump_consumed then
        state.coyote_timer = COYOTE_TIME
    else
        state.coyote_timer = math.max(
            0.0,
            state.coyote_timer - dt
        )
    end

    -- Once genuinely airborne, the next landing may
    -- authorize another jump.

    if not grounded then
        state.jump_consumed = false
    end

    -- --------------------------------------------------------
    -- Jump buffering and automatic bunny hopping
    -- --------------------------------------------------------

    if input.jump_pressed then
        state.jump_buffer = JUMP_BUFFER_TIME
    elseif AUTO_BHOP and input.jump_down then
        state.jump_buffer = JUMP_BUFFER_TIME
    else
        state.jump_buffer = math.max(
            0.0,
            state.jump_buffer - dt
        )
    end

    local can_jump =
        not state.jump_consumed and
        (grounded or state.coyote_timer > 0.0)

    local jumped =
        state.jump_buffer > 0.0 and can_jump

    -- --------------------------------------------------------
    -- Jump before ground friction
    -- --------------------------------------------------------

    if jumped then
        -- Allow a jump from rest to receive normal movement
        -- acceleration, without applying ground friction.

        if grounded and wish_len > 0.01 then
            accelerate(
                player,
                wx,
                wz,
                wish_speed,
                player.ground_accel,
                dt
            )
        end

        -- Forward momentum gain only on real ground takeoff.
        -- Coyote jumps cannot generate an extra speed bonus.

        if grounded and not crouching then
            apply_bhop_bonus(
                player,
                input,
                fx,
                fz,
                run_speed,
                player.bhop_forward_gain
            )
        end

        player.vy = math.sqrt(
            2.0 *
            player.gravity *
            player.jump_height
        )

        state.jump_buffer = 0.0
        state.coyote_timer = 0.0
        state.jump_consumed = true
    end

    -- --------------------------------------------------------
    -- Ground acceleration
    -- --------------------------------------------------------

    if grounded and not jumped then
        apply_ground_friction(player, dt)

        if wish_len > 0.01 then
            accelerate(
                player,
                wx,
                wz,
                wish_speed,
                player.ground_accel,
                dt
            )
        end

        -- Normal grounded movement cannot accumulate
        -- unlimited speed through directional changes.
        --
        -- Existing excess momentum decays through friction
        -- instead of being abruptly discarded.

        local speed = horizontal_speed(player)

        if crouching then
            limit_horizontal_speed(player, target_speed)
        elseif speed > max_momentum_speed then
            limit_horizontal_speed(
                player,
                max_momentum_speed
            )
        end

        -- --------------------------------------------------------
        -- Air acceleration
        -- --------------------------------------------------------
    else
        -- Preserve all horizontal momentum on the takeoff tick.

        if not jumped then
            apply_air_drag(player, dt)
        end

        if wish_len > 0.01 then
            -- Cap projected speed along the wish direction,
            -- not the player's total horizontal speed.
            --
            -- Turning and strafing can therefore build
            -- momentum beyond ordinary sprint speed.

            local air_wish_speed =
                wish_speed * player.air_wish_ratio

            accelerate(
                player,
                wx,
                wz,
                air_wish_speed,
                player.air_accel,
                dt,
                wish_speed
            )
        end
    end

    -- Global safety ceiling for accumulated momentum.

    limit_horizontal_speed(
        player,
        max_momentum_speed
    )

    -- --------------------------------------------------------
    -- Variable jump height
    -- --------------------------------------------------------

    if not input.jump_down and
        state.was_jump_held and
        player.vy > 3.0
    then
        player.vy = player.vy * 0.62
    end

    state.was_jump_held = input.jump_down

    -- --------------------------------------------------------
    -- Gravity and collision
    -- --------------------------------------------------------

    player.vy = math.max(
        -TERMINAL_VELOCITY,
        player.vy - player.gravity * dt
    )

    player.is_flying = false

    player:move_and_slide(dt, player.step_height)

    -- Detect landing after the collision sweep so another
    -- jump can execute on the next movement tick.

    if player.is_grounded and not jumped then
        state.jump_consumed = false
    end

    -- --------------------------------------------------------
    -- Status and speed diagnostics
    -- --------------------------------------------------------

    local speed = horizontal_speed(player)
    local speed_label = string.format(" %.1f m/s", speed)

    if not player.is_grounded then
        if speed > run_speed * 1.05 then
            player.mode_label =
                "Bunny Hopping" .. speed_label
        elseif player.vy >= 0.0 then
            player.mode_label =
                "Jumping" .. speed_label
        else
            player.mode_label =
                "Falling" .. speed_label
        end
    elseif crouching then
        player.mode_label =
            "Crouching" .. speed_label
    elseif speed > run_speed * 1.05 then
        player.mode_label =
            "Momentum" .. speed_label
    elseif sprinting and wish_len > 0.1 then
        player.mode_label =
            "Sprinting" .. speed_label
    elseif wish_len > 0.1 then
        player.mode_label =
            "Walking" .. speed_label
    elseif speed > 0.1 then
        player.mode_label =
            "Sliding" .. speed_label
    else
        player.mode_label = "Standing"
    end
end

-- ============================================================
-- Controller-state snapshot
-- ============================================================
--
-- Replay after authoritative reconciliation needs the controller's
-- internal simulation state, not just position and velocity. These
-- hooks let the engine snapshot and restore it.

function on_capture_state(player)
    return {
        user_fly = state.user_fly,
        coyote_timer = state.coyote_timer,
        jump_buffer = state.jump_buffer,
        was_jump_held = state.was_jump_held,
        jump_consumed = state.jump_consumed,
    }
end

function on_restore_state(player, snapshot)
    if type(snapshot) ~= "table" then
        return
    end

    -- Authoritative flight state wins at the reconciliation boundary: replay must
    -- start from the server's IsFlying rather than the stale pre-acknowledgement
    -- client toggle intent captured in the snapshot.
    state.user_fly = player.is_flying == true
    state.coyote_timer = tonumber(snapshot.coyote_timer) or 0.0
    state.jump_buffer = tonumber(snapshot.jump_buffer) or 0.0
    state.was_jump_held = snapshot.was_jump_held == true
    state.jump_consumed = snapshot.jump_consumed == true
end

-- ============================================================
-- Main update
-- ============================================================

function on_update(player, input, dt)
    update_look(player, input)

    if not input.edit_mode and input.fly_toggle_pressed then
        state.user_fly = not state.user_fly

        reset_jump_state()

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
