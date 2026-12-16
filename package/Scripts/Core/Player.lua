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

-- Sprinting takeoff: a running jump launches a little flatter and drives a
-- little more forward than a standing one, instead of going straight up.
-- The shed vertical velocity is partly converted into forward speed along
-- the wish direction.
local SPRINT_JUMP_VY_SCALE          = 0.90
local SPRINT_JUMP_FORWARD_CONVERT   = 0.50

-- Tuning for acceleration, friction, air-strafe and bunny-hop momentum comes
-- from engine.toml [controls]: player.ground_accel, player.ground_friction,
-- player.air_accel, player.air_wish_ratio, player.bhop_max_speed and
-- player.bhop_forward_gain.

-- Jump assistance
local COYOTE_TIME       = 0.13
local JUMP_BUFFER_TIME  = 0.13
local TERMINAL_VELOCITY = 42.0

-- Stamina
-- Fresh characters get max_stamina 100 / stamina_regen 14 from Core.Stats.
-- One bunny-hop cycle costs the takeoff fee plus ~0.70 s of sprint drain,
-- so a full bar is roughly seven jumps (~35 m at the shipped gain): enough to cross ground in a
-- burst, not enough to hop across the map.
local STAMINA_JUMP_COST       = 7.0
local STAMINA_SPRINT_DRAIN    = 10.0
local STAMINA_REGEN_DELAY     = 0.5
local STAMINA_RESUME_FRACTION = 0.25
local STAMINA_MOVE_MIN_SPEED  = 0.75

-- Shift: hold to run, tap (release within this window) to lunge.
local LUNGE_TAP_MAX    = 0.22
local LUNGE_COOLDOWN   = 0.45
local LUNGE_FORWARD    = 3.4
local LUNGE_HOP_HEIGHT = 0.28
local LUNGE_STAMINA    = 4.0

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
    -- stamina & shift-tap tracking (part of replay state)
    stamina_idle = 0.0,
    exhausted = false,
    sprint_was_down = false,
    sprint_hold_time = 0.0,
    lunge_armed = false,
    lunge_cooldown = 0.0,
}

-- ============================================================
-- Utilities
-- ============================================================

local MOVE_EPSILON = 1e-4

local function clamp(v, lo, hi)
    if v < lo then return lo end
    if v > hi then return hi end
    return v
end

local function horizontal_speed(vx, vz)
    return math.sqrt(vx * vx + vz * vz)
end

local last_mode_label = nil

local function set_mode_label(player, label)
    if last_mode_label ~= label then
        last_mode_label = label
        player.mode_label = label
    end
end

local function reset_jump_state()
    state.coyote_timer = 0.0
    state.jump_buffer = 0.0
    state.was_jump_held = false
    state.jump_consumed = false
end

local function reset_lunge_state()
    state.sprint_was_down = false
    state.sprint_hold_time = 0.0
    state.lunge_armed = false
    state.lunge_cooldown = 0.0
end

--- Direction for a lunge: keep the momentum you already have, otherwise use
--- the requested move direction, otherwise the way you are facing.
local function lunge_direction(vx, vz, wx, wz, wish_len, fx, fz)
    local speed = horizontal_speed(vx, vz)
    if speed > 0.5 then
        return vx / speed, vz / speed
    end
    if wish_len > 0.1 then
        return wx, wz
    end
    return fx, fz
end

local function get_wish_direction(yaw, forward, strafe)
    local fx = math.cos(yaw)
    local fz = math.sin(yaw)

    local rx = -fz
    local rz = fx

    local wx = fx * forward + rx * strafe
    local wz = fz * forward + rz * strafe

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
    vx,
    vz,
    wx,
    wz,
    wish_speed,
    accel,
    dt,
    accel_reference_speed
)
    if wish_speed <= 0.0 then
        return vx, vz
    end

    local current_speed =
        vx * wx +
        vz * wz

    local add_speed = wish_speed - current_speed

    if add_speed <= 0.0 then
        return vx, vz
    end

    local reference_speed =
        accel_reference_speed or wish_speed

    local accel_speed = math.min(
        accel * reference_speed * dt,
        add_speed
    )

    return vx + wx * accel_speed, vz + wz * accel_speed
end

-- Ground friction is applied independently of acceleration.
-- Unlike velocity interpolation, this allows walking and
-- sprinting to reach their intended movement speeds.

local function apply_ground_friction(vx, vz, friction, dt)
    local speed = horizontal_speed(vx, vz)

    if speed < 0.001 then
        return 0.0, 0.0
    end

    local control = math.max(speed, GROUND_STOP_SPEED)
    local drop = control * friction * dt

    local new_speed = math.max(0.0, speed - drop)
    local scale = new_speed / speed

    return vx * scale, vz * scale
end

-- Very light air drag to preserve momentum while preventing
-- indefinite movement without input.

local function apply_air_drag(vx, vz, dt)
    local drag = math.exp(-AIR_DRAG * dt)

    return vx * drag, vz * drag
end

local function limit_horizontal_speed(vx, vz, max_speed)
    local speed = horizontal_speed(vx, vz)

    if speed > max_speed and speed > 0.0001 then
        local scale = max_speed / speed

        return vx * scale, vz * scale
    end
    return vx, vz
end

-- Reward consecutive forward jumps with a small cumulative
-- momentum bonus.
--
-- Requires existing momentum and alignment with the player's
-- forward direction. Jumping from rest cannot generate speed.

local function apply_bhop_bonus(vx, vz, forward, fx, fz, run_speed, forward_gain)
    if forward <= 0.1 then
        return vx, vz
    end

    local speed = horizontal_speed(vx, vz)

    if speed < run_speed * BHOP_MIN_SPEED then
        return vx, vz
    end

    local forward_speed =
        vx * fx +
        vz * fz

    local alignment = forward_speed / speed

    if alignment < BHOP_ALIGNMENT then
        return vx, vz
    end

    local gain = run_speed * forward_gain

    return vx + fx * gain, vz + fz * gain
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
    last_mode_label = "Walking"

    state.user_fly = false
    reset_jump_state()
    reset_lunge_state()
    state.exhausted = false
    state.stamina_idle = 0.0
    player.stamina = player.stamina_max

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

    local sensitivity = input.mouse_sensitivity
    local yaw = player.yaw + input.mouse_dx * sensitivity
    player.yaw = yaw

    local pitch_sign = input.invert_y and 1.0 or -1.0

    player.pitch = clamp(
        player.pitch +
        input.mouse_dy *
        sensitivity *
        pitch_sign,
        -1.52,
        1.52
    )
end

-- ============================================================
-- Fly movement
-- ============================================================

local function update_fly_movement(player, input, dt)
    local pitch = player.pitch
    local yaw = player.yaw
    local cos_pitch = math.cos(pitch)

    local cos_yaw = math.cos(yaw)
    local sin_yaw = math.sin(yaw)

    local fx = cos_pitch * cos_yaw
    local fy = math.sin(pitch)
    local fz = cos_pitch * sin_yaw

    local rx = -sin_yaw
    local rz = cos_yaw

    local forward = input.forward
    local strafe = input.strafe
    local jump_down = input.jump_down
    local crouch_down = input.crouch_down
    local sprint_down = input.sprint_down

    local mx = fx * forward + rx * strafe
    local my = fy * forward
    local mz = fz * forward + rz * strafe

    if jump_down then
        my = my + 1.0
    end

    if crouch_down then
        my = my - 1.0
    end

    local len = math.sqrt(
        mx * mx +
        my * my +
        mz * mz
    )

    local speed = player.fly_speed *
        (sprint_down and player.sprint_multiplier or 1.0)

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
    player.is_sprinting = sprint_down

    player.height = STAND_HEIGHT
    player.eye_height = STAND_EYE_HEIGHT

    set_mode_label(player,
        input.edit_mode and "Edit Fly" or "Flying [V]")

    reset_jump_state()
end

-- ============================================================
-- Fluid movement
-- ============================================================

local function update_fluid_movement(player, input, dt)
    local visc = math.max(1, player.fluid_viscosity)
    local visc_factor = 1.0 / (1.0 + ((visc - 1) * 0.55))

    local wx, wz, wish_len =
        get_wish_direction(player.yaw, input.forward, input.strafe)

    local sprint_down = input.sprint_down
    local jump_down = input.jump_down
    local crouch_down = input.crouch_down

    local max_swim =
        player.walk_speed *
        player.move_speed_scale *
        0.72 *
        visc_factor *
        (sprint_down and 1.28 or 1.0)

    local blend = math.min(1.0, SWIM_ACCEL * visc_factor * dt)

    local vx = player.vx
    local vy = player.vy
    local vz = player.vz

    vx = vx +
        (wx * wish_len * max_swim - vx) * blend

    vz = vz +
        (wz * wish_len * max_swim - vz) * blend

    -- Buoyancy, diving and shoreline hopping.

    if jump_down then
        if player.submersion < 0.60 and
            (player.hit_wall or player.is_grounded)
        then
            vy = math.sqrt(
                2.0 *
                player.gravity *
                (player.jump_height *
                    player.jump_height_scale * 0.72)
            )
        else
            local target_up = SWIM_UP_SPEED * visc_factor

            vy = vy +
                (target_up - vy) *
                math.min(1.0, 9.0 * dt)
        end
    elseif crouch_down then
        local target_down = -SWIM_DIVE_SPEED * visc_factor

        vy = vy +
            (target_down - vy) *
            math.min(1.0, 8.0 * dt)
    else
        local sink = -SWIM_GRAVITY * visc_factor

        vy = vy +
            (sink - vy) *
            math.min(1.0, SWIM_DRAG * dt)
    end

    player.is_flying = false
    player.is_crouching = false
    player.is_sprinting =
        sprint_down and wish_len > 0.1

    player.height = STAND_HEIGHT
    player.eye_height = STAND_EYE_HEIGHT

    player.vx = vx
    player.vy = vy
    player.vz = vz

    local move_x, move_y, move_z = vx * dt, vy * dt, vz * dt
    if math.abs(move_x) + math.abs(move_y) + math.abs(move_z) > MOVE_EPSILON then
        player:move_and_slide(dt, player.step_height)
    end

    local fluid_id = player.fluid_id
    local fid = fluid_id ~= "" and fluid_id or "fluid"

    set_mode_label(player, ExpandString("$mode ($fid)", {
        mode = player.is_head_in_fluid and "Diving" or "Swimming",
        fid = fid,
    }))

    reset_jump_state()
end

-- ============================================================
-- Ground and air movement
-- ============================================================

local function update_ground_movement(player, input, dt)
    local forward = input.forward
    local strafe = input.strafe
    local jump_down = input.jump_down
    local jump_pressed = input.jump_pressed
    local crouch_down = input.crouch_down
    local sprint_down = input.sprint_down

    local wx, wz, wish_len, fx, fz =
        get_wish_direction(player.yaw, forward, strafe)

    local grounded = player.is_grounded
    local gravity = player.gravity

    -- --------------------------------------------------------
    -- Stamina
    -- --------------------------------------------------------

    local stamina_max = math.max(1.0, player.stamina_max)
    local stamina = clamp(player.stamina, 0.0, stamina_max)

    -- Exhaustion latches until recovery passes the resume threshold, so an
    -- empty bar cannot be stutter-sprinted frame by frame.
    if state.exhausted and stamina >= stamina_max * STAMINA_RESUME_FRACTION then
        state.exhausted = false
    end

    -- --------------------------------------------------------
    -- Crouching and sprinting
    -- --------------------------------------------------------

    local crouching =
        crouch_down and grounded

    local wants_sprint =
        sprint_down and
        not crouching and
        forward > 0.1

    local sprinting =
        wants_sprint and
        not state.exhausted and
        stamina > 0.0

    player.is_crouching = crouching
    player.is_sprinting = sprinting

    player.height =
        crouching and CROUCH_HEIGHT or STAND_HEIGHT

    player.eye_height =
        crouching and CROUCH_EYE_HEIGHT or STAND_EYE_HEIGHT

    local walk_speed = player.walk_speed *
        player.move_speed_scale

    local run_speed = walk_speed * player.sprint_multiplier

    local vx = player.vx
    local vz = player.vz
    local vy = player.vy

    -- --------------------------------------------------------
    -- Shift tap: forward lunge, along the way you are moving
    -- --------------------------------------------------------

    if state.sprint_was_down and not sprint_down then
        if state.lunge_armed and
            state.lunge_cooldown <= 0.0 and
            not state.exhausted and
            stamina >= LUNGE_STAMINA
        then
            local dirx, dirz =
                lunge_direction(vx, vz, wx, wz, wish_len, fx, fz)

            vx = vx + dirx * LUNGE_FORWARD
            vz = vz + dirz * LUNGE_FORWARD

            if grounded then
                local hop =
                    math.sqrt(2.0 * gravity * LUNGE_HOP_HEIGHT)
                if vy < hop then
                    vy = hop
                end
            end

            stamina = stamina - LUNGE_STAMINA
            state.lunge_cooldown = LUNGE_COOLDOWN
            state.stamina_idle = 0.0
        end
        state.lunge_armed = false
    end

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

    if jump_pressed then
        state.jump_buffer = JUMP_BUFFER_TIME
    elseif AUTO_BHOP and jump_down then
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

    -- A jump always fires; only a jump you could afford builds bunny-hop
    -- momentum. That keeps jump usable as traversal when spent while stopping
    -- free speed chaining at an empty bar.
    local pays_jump = stamina >= STAMINA_JUMP_COST and not state.exhausted

    -- --------------------------------------------------------
    -- Jump before ground friction
    -- --------------------------------------------------------

    if jumped then
        -- Allow a jump from rest to receive normal movement
        -- acceleration, without applying ground friction.

        if grounded and wish_len > 0.01 then
            vx, vz = accelerate(
                vx,
                vz,
                wx,
                wz,
                wish_speed,
                player.ground_accel,
                dt
            )
        end

        -- Forward momentum gain only on real ground takeoff.
        -- Coyote jumps cannot generate an extra speed bonus.

        if grounded and not crouching and pays_jump then
            vx, vz = apply_bhop_bonus(
                vx,
                vz,
                forward,
                fx,
                fz,
                run_speed,
                player.bhop_forward_gain
            )
        end

        if pays_jump then
            stamina = stamina - STAMINA_JUMP_COST
            state.stamina_idle = 0.0
        end

        local jump_height = math.max(0.0, player.jump_height *
            player.jump_height_scale)

        vy = math.sqrt(
            2.0 *
            gravity *
            jump_height
        )

        -- Running jump: holding sprint at takeoff tilts the launch forward.
        -- Trade a slice of vertical velocity for forward drive along the
        -- wish direction so the arc reads as running-and-jumping, not
        -- jumping-straight-up. Standing/walking jumps are unchanged.
        if sprinting and pays_jump and wish_len > 0.1 and grounded then
            local along = vx * wx + vz * wz
            if along > 0.0 then
                local shed = vy * (1.0 - SPRINT_JUMP_VY_SCALE)
                vy = vy - shed
                local forward_gain = shed * SPRINT_JUMP_FORWARD_CONVERT
                vx = vx + wx * forward_gain
                vz = vz + wz * forward_gain
            end
        end

        state.jump_buffer = 0.0
        state.coyote_timer = 0.0
        state.jump_consumed = true
    end

    -- --------------------------------------------------------
    -- Ground acceleration
    -- --------------------------------------------------------

    if grounded and not jumped then
        vx, vz = apply_ground_friction(vx, vz, player.ground_friction, dt)

        if wish_len > 0.01 then
            vx, vz = accelerate(
                vx,
                vz,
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

        local speed = horizontal_speed(vx, vz)

        if crouching then
            vx, vz = limit_horizontal_speed(vx, vz, target_speed)
        elseif speed > max_momentum_speed then
            vx, vz = limit_horizontal_speed(
                vx,
                vz,
                max_momentum_speed
            )
        end

        -- --------------------------------------------------------
        -- Air acceleration
        -- --------------------------------------------------------
    else
        -- Preserve all horizontal momentum on the takeoff tick.

        if not jumped then
            vx, vz = apply_air_drag(vx, vz, dt)
        end

        if wish_len > 0.01 then
            -- Cap projected speed along the wish direction,
            -- not the player's total horizontal speed.
            --
            -- Turning and strafing can therefore build
            -- momentum beyond ordinary sprint speed.

            local air_wish_speed =
                wish_speed * player.air_wish_ratio

            vx, vz = accelerate(
                vx,
                vz,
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

    vx, vz = limit_horizontal_speed(
        vx,
        vz,
        max_momentum_speed
    )

    -- --------------------------------------------------------
    -- Variable jump height
    -- --------------------------------------------------------

    if not jump_down and
        state.was_jump_held and
        vy > 3.0
    then
        vy = vy * 0.62
    end

    state.was_jump_held = jump_down

    -- --------------------------------------------------------
    -- Gravity and collision
    -- --------------------------------------------------------

    vy = math.max(
        -TERMINAL_VELOCITY,
        vy - gravity * dt
    )

    player.is_flying = false

    player.vx = vx
    player.vy = vy
    player.vz = vz

    local move_x, move_y, move_z = vx * dt, vy * dt, vz * dt
    if math.abs(move_x) + math.abs(move_y) + math.abs(move_z) > MOVE_EPSILON then
        player:move_and_slide(dt, player.step_height)
    end

    local post_vx = player.vx
    local post_vy = player.vy
    local post_vz = player.vz

    -- --------------------------------------------------------
    -- Stamina drain and recovery
    -- --------------------------------------------------------

    local post_speed = horizontal_speed(post_vx, post_vz)
    local moving_fast = post_speed > STAMINA_MOVE_MIN_SPEED

    if sprinting and moving_fast then
        stamina = stamina - STAMINA_SPRINT_DRAIN * dt
        state.stamina_idle = 0.0
    else
        state.stamina_idle = state.stamina_idle + dt
        if state.stamina_idle >= STAMINA_REGEN_DELAY then
            stamina = stamina + math.max(0.0, player.stamina_regen) * dt
        end
    end

    stamina = clamp(stamina, 0.0, stamina_max)
    player.stamina = stamina

    if stamina <= 0.0 then
        state.exhausted = true
    end

    -- Detect landing after the collision sweep so another
    -- jump can execute on the next movement tick.

    local post_grounded = player.is_grounded

    if post_grounded and not jumped then
        state.jump_consumed = false
    end

    -- --------------------------------------------------------
    -- Status and speed diagnostics
    -- --------------------------------------------------------

    local speed = post_speed
    local mode_label

    if not post_grounded then
        if speed > run_speed * 1.05 then
            mode_label = "Bunny Hopping"
        elseif post_vy >= 0.0 then
            mode_label = "Jumping"
        else
            mode_label = "Falling"
        end
    elseif crouching then
        mode_label = "Crouching"
    elseif speed > run_speed * 1.05 then
        mode_label = "Momentum"
    elseif sprinting and wish_len > 0.1 then
        mode_label = "Sprinting"
    elseif state.exhausted and wish_len > 0.1 then
        mode_label = "Exhausted"
    elseif wish_len > 0.1 then
        mode_label = "Walking"
    elseif speed > 0.1 then
        mode_label = "Sliding"
    else
        mode_label = "Standing"
    end

    if mode_label ~= "Standing" then
        local tenths = math.floor(speed * 10 + 0.5)
        mode_label = ExpandString("$label $whole.$fraction m/s", {
            label = mode_label,
            whole = math.floor(tenths / 10),
            fraction = tenths % 10,
        })
    end

    set_mode_label(player, mode_label)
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
        stamina = player.stamina,
        stamina_idle = state.stamina_idle,
        exhausted = state.exhausted,
        sprint_was_down = state.sprint_was_down,
        sprint_hold_time = state.sprint_hold_time,
        lunge_armed = state.lunge_armed,
        lunge_cooldown = state.lunge_cooldown,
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

    -- Stamina is controller state, so it must be replayed too. Max/regen/scales
    -- are not restored: Core.Stamina owns those and refreshes them each tick.
    player.stamina = tonumber(snapshot.stamina) or player.stamina
    state.stamina_idle = tonumber(snapshot.stamina_idle) or 0.0
    state.exhausted = snapshot.exhausted == true
    state.sprint_was_down = snapshot.sprint_was_down == true
    state.sprint_hold_time = tonumber(snapshot.sprint_hold_time) or 0.0
    state.lunge_armed = snapshot.lunge_armed == true
    state.lunge_cooldown = tonumber(snapshot.lunge_cooldown) or 0.0
end

-- ============================================================
-- Main update
-- ============================================================

function on_update(player, input, dt)
    local edit_mode = input.edit_mode
    local sprint_down = input.sprint_down

    update_look(player, input)

    if not edit_mode and input.fly_toggle_pressed then
        state.user_fly = not state.user_fly

        reset_jump_state()

        if not state.user_fly then
            player.vy = 0.0
        end
    end

    if edit_mode or state.user_fly then
        update_fly_movement(player, input, dt)
    elseif player.is_in_fluid then
        update_fluid_movement(player, input, dt)
    else
        update_ground_movement(player, input, dt)
    end

    -- Shift tap tracking. A press arms a lunge; holding past the tap window
    -- disarms it, so "hold to run" never lunges. Release inside the window
    -- triggers the lunge on the movement pass above.
    if sprint_down then
        if not state.sprint_was_down then
            state.lunge_armed = true
            state.sprint_hold_time = 0.0
        end
        state.sprint_hold_time = state.sprint_hold_time + dt
        if state.sprint_hold_time > LUNGE_TAP_MAX then
            state.lunge_armed = false
        end
    else
        state.lunge_armed = false
    end
    state.sprint_was_down = sprint_down
    state.lunge_cooldown = math.max(0.0, state.lunge_cooldown - dt)
end
