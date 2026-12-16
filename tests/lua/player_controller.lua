-- Run from the repository root: lua tests/lua/player_controller.lua
-- Movement controller contract: stamina drain/regen, exhaustion gating, the
-- bunny-hop budget for a fresh character, and the Shift tap lunge.
package.path = 'package/Scripts/?.lua;package/Scripts/?/init.lua;' .. package.path

package.path = 'package/Scripts/?.lua;package/Scripts/?/init.lua;' .. package.path
require('common')
local PATH = 'package/Scripts/Core/Player.lua'
local source = assert(io.open(PATH, 'r')):read('*a')

-- The controller is an isolated namespace script; load it into its own env so
-- its globals do not collide with the test harness.
local env = setmetatable({}, { __index = _G })
local chunk
if setfenv then
    chunk = assert(loadstring(source, PATH))
    setfenv(chunk, env)
else
    chunk = assert(load(source, PATH, 't', env))
end
chunk()

local DT = 1.0 / 60.0

local function newPlayer(overrides)
    local p = {
        x = 0, y = 0, z = 0,
        vx = 0, vy = 0, vz = 0,
        yaw = 0, pitch = 0,
        radius = 0.34, height = 1.75, eye_height = 1.56,
        walk_speed = 4.7, sprint_multiplier = 1.2,
        ground_accel = 10.0, ground_friction = 5.2,
        air_accel = 12.0, air_wish_ratio = 0.35,
        bhop_max_speed = 1.6, bhop_forward_gain = 0.10,
        fly_speed = 14.0, jump_height = 1.45, gravity = 24.0, step_height = 1.05,
        stamina = 100, stamina_max = 100, stamina_regen = 14,
        move_speed_scale = 1.0, jump_height_scale = 1.0,
        is_grounded = true, is_in_fluid = false, is_head_in_fluid = false,
        submersion = 0, fluid_id = '', fluid_viscosity = 1, fluid_damage = 0,
        hit_wall = false, hit_ceiling = false,
        is_flying = false, is_crouching = false, is_sprinting = false,
        mode_label = 'Standing',
    }
    function p:log() end
    function p:move_noclip(dx, dy, dz)
        self.x, self.y, self.z = self.x + dx, self.y + dy, self.z + dz
    end
    function p:move_and_slide(dt)
        self.x = self.x + self.vx * dt
        self.y = self.y + self.vy * dt
        self.z = self.z + self.vz * dt
        if self.y <= 0 then
            self.y = 0
            if self.vy < 0 then self.vy = 0 end
            self.is_grounded = true
        else
            self.is_grounded = false
        end
    end
    for k, v in pairs(overrides or {}) do p[k] = v end
    return p
end

local function newInput(overrides)
    local i = {
        forward = 0, strafe = 0,
        jump_down = false, jump_pressed = false, crouch_down = false,
        sprint_down = false, fly_toggle_pressed = false,
        mouse_dx = 0, mouse_dy = 0, mouse_sensitivity = 0.0024,
        invert_y = false, captured = true, edit_mode = false,
    }
    for k, v in pairs(overrides or {}) do i[k] = v end
    return i
end

local function step(p, input, frames)
    for _ = 1, frames do env.on_update(p, input, DT) end
end

local function fresh(overrides)
    local p = newPlayer(overrides)
    env.on_init(p)
    return p
end

local function capture(p)
    return env.on_capture_state(p)
end

-- 1. Sprinting forward drains stamina; standing still does not.
do
    local p = fresh()
    local walk = newInput({ forward = 1, sprint_down = true })
    step(p, walk, 60)
    assert(p.is_sprinting, 'holding sprint while moving forward must sprint')
    local drained = 100 - p.stamina
    assert(drained > 5 and drained < 12,
        'one second of sprinting must cost ~10 stamina, got ' .. tostring(drained))

    local idle = fresh({ stamina = 50 })
    local stand = newInput()
    for _ = 1, 60 do env.on_update(idle, stand, DT) end
    assert(idle.stamina > 50, 'standing still must recover stamina')
    assert(not idle.is_sprinting)
end
print('sprint drain and idle recovery: ok')

-- 2. Walk speed scaling comes from move_speed (percent of tuning).
do
    local slow = fresh({ move_speed_scale = 0.5 })
    step(slow, newInput({ forward = 1 }), 120)
    assert(math.abs(slow.vx - 2.35) < 0.35,
        'move_speed 50% must halve the tuned walk speed, got ' .. string.format('%.2f', slow.vx))
end
print('move speed scaling: ok')

-- 3. A fresh character can chain a few bunny hops, then runs dry.
do
    local p = fresh()
    local input = newInput({ forward = 1, sprint_down = true, jump_down = true })
    local jumps, prevVy = 0, 0
    local distance = 0
    for _ = 1, 60 * 6 do
        local before = p.x
        env.on_update(p, input, DT)
        if prevVy < 1 and p.vy > 3 then jumps = jumps + 1 end
        prevVy = p.vy
        distance = distance + (p.x - before)
        if p.stamina <= 0 then break end
    end
    assert(jumps >= 6 and jumps <= 8,
        'a default bar must allow ~7 bunny hops, got ' .. tostring(jumps))
    assert(distance > 12,
        'a default bar must carry a few metres of bunny hopping, got ' .. string.format('%.1f', distance))
    assert(p.stamina <= 0.001, 'chaining must eventually empty the bar')
end
print('bunny-hop stamina budget: ok')

-- 3b. Hopping from full sprint must build real forward momentum: each paid
-- ground hop adds bhop_forward_gain * run_speed, so within one bar the peak
-- horizontal speed should clear 1.3x run speed (4.7 * 1.2 = 5.64), ending the
-- old behaviour where hops only hovered just above run speed.
do
    local p = fresh()
    step(p, newInput({ forward = 1, sprint_down = true }), 120)
    local runSpeed = math.sqrt(p.vx * p.vx + p.vz * p.vz)
    assert(math.abs(runSpeed - 5.64) < 0.35,
        'pre-hop sprint must reach run speed, got ' .. string.format('%.2f', runSpeed))

    local input = newInput({ forward = 1, sprint_down = true, jump_down = true })
    local maxSpeed = runSpeed
    for _ = 1, 60 * 6 do
        env.on_update(p, input, DT)
        local speed = math.sqrt(p.vx * p.vx + p.vz * p.vz)
        if speed > maxSpeed then maxSpeed = speed end
        if p.stamina <= 0 then break end
    end
    assert(maxSpeed > runSpeed * 1.3,
        'bunny hopping from sprint must build forward momentum past 1.3x run speed, got ' ..
        string.format('%.2f (run %.2f)', maxSpeed, runSpeed))
end
print('bunny-hop momentum build: ok')

-- 4. Exhaustion latches until recovery passes the resume threshold.
do
    local p = fresh()
    local input = newInput({ forward = 1, sprint_down = true })
    step(p, input, 60 * 3)
    p.stamina = 0
    step(p, input, 2)
    assert(not p.is_sprinting, 'an empty bar must stop sprinting')

    p.stamina = 10
    step(p, input, 2)
    assert(not p.is_sprinting, 'sprint must stay locked below the resume threshold')

    p.stamina = 30
    step(p, input, 2)
    assert(p.is_sprinting, 'sprint must resume once recovery passes 25%')
end
print('exhaustion lockout: ok')

-- 5. Jumps stay available when spent, but stop paying bunny-hop momentum.
do
    local p = fresh()
    p.stamina = 0

    -- Grounded, moving forward at walk speed, already exhausted.
    local move = newInput({ forward = 1 })
    step(p, move, 30)
    assert(p.is_grounded and not p.is_sprinting, 'a spent player must be walking')

    local speedBefore = math.sqrt(p.vx * p.vx + p.vz * p.vz)
    local input = newInput({ forward = 1, sprint_down = true, jump_down = true })
    local jumped = false
    local maxSpeed = speedBefore
    for _ = 1, 40 do
        env.on_update(p, input, DT)
        if p.vy > 3 then jumped = true end
        local s = math.sqrt(p.vx * p.vx + p.vz * p.vz)
        if s > maxSpeed then maxSpeed = s end
    end
    assert(jumped, 'a spent player must still be able to jump')
    assert(maxSpeed <= speedBefore + 0.5,
        'jumping while spent must not build forward speed, went ' ..
        string.format('%.2f -> %.2f', speedBefore, maxSpeed))
end
print('spent jumps still traverse: ok')

-- 6. Tap Shift to lunge along the movement direction, with a small hop.
do
    local p = fresh()
    local move = newInput({ forward = 1 })
    step(p, move, 20)
    local vxBefore = p.vx

    local tap = newInput({ forward = 1, sprint_down = true })
    step(p, tap, 1)
    local staminaBefore = p.stamina
    step(p, move, 1) -- release inside the tap window

    assert(p.vx > vxBefore + 2.0,
        'a tap must add a forward lunge impulse, got ' .. string.format('%.2f -> %.2f', vxBefore, p.vx))
    assert(p.vy > 0, 'a grounded lunge must add a small upward impulse')
    local spent = staminaBefore - p.stamina
    assert(spent > 3.0 and spent < 5.5,
        'a lunge must cost ~4 stamina, got ' .. string.format('%.2f', spent))
    assert(capture(p).lunge_cooldown > 0, 'a lunge must start its cooldown')
end
print('tap lunge: ok')

-- 7. Holding Shift runs and never lunges.
do
    local p = fresh()
    local move = newInput({ forward = 1 })
    step(p, move, 20)
    local hold = newInput({ forward = 1, sprint_down = true })
    step(p, hold, 20) -- 0.33 s > tap window
    local vxBefore = p.vx
    local staminaBefore = p.stamina
    step(p, move, 1) -- release
    assert(p.vx < vxBefore + 1.5, 'releasing a held sprint must not lunge')
    assert(staminaBefore - p.stamina < 2.0, 'releasing a held sprint must not charge lunge stamina')
end
print('hold to run: ok')

-- 8. Lunge cannot be spam-farmed: cooldown blocks an immediate second lunge.
do
    local p = fresh()
    local move = newInput({ forward = 1 })
    step(p, move, 20)
    local tap = newInput({ forward = 1, sprint_down = true })
    step(p, tap, 1); step(p, move, 1)
    local staminaAfterFirst = p.stamina
    step(p, tap, 1); step(p, move, 1)
    assert(staminaAfterFirst - p.stamina < 2.0,
        'a second tap inside the cooldown must not lunge again')
end
print('lunge cooldown: ok')

-- 9. Replay state carries stamina and tap timing.
do
    local p = fresh()
    local snap = capture(p)
    assert(type(snap.stamina) == 'number' and snap.stamina_max == nil,
        'the snapshot must carry stamina without duplicating Core-owned caps')
    assert(snap.lunge_armed == false and snap.sprint_was_down == false)
    p.stamina = 42
    env.on_restore_state(p, { stamina = 42, exhausted = true, lunge_cooldown = 0.2 })
    assert(p.stamina == 42 and capture(p).exhausted == true and capture(p).lunge_cooldown == 0.2,
        'controller state must round-trip for prediction replay')
end
print('controller replay state: ok')

-- 10. Jump height scaling comes from jump_height (percent of tuning), like
-- move_speed: takeoff velocity must use the scaled height, not the raw tune.
do
    local function takeoffVy(scale)
        local p = fresh({ jump_height_scale = scale })
        env.on_update(p, newInput({ jump_down = true }), DT)
        return p.vy
    end
    local plain = takeoffVy(1.0)
    local boosted = takeoffVy(2.0)
    assert(plain > 3, 'a grounded jump must leave the ground, got vy=' .. tostring(plain))
    -- vy = sqrt(2 * g * h * scale): doubling the scale multiplies vy by sqrt(2).
    assert(math.abs(boosted / plain - math.sqrt(2.0)) < 0.05,
        'jump_height 200% must scale takeoff velocity by sqrt(2), got ' ..
        string.format('%.2f -> %.2f', plain, boosted))
end
print('jump height scaling: ok')

-- 11. A sprinting takeoff launches flatter and more forward than a standing
-- jump: less vertical velocity, extra forward drive along the wish direction.
do
    local function standingVy()
        local p = fresh()
        env.on_update(p, newInput({ jump_down = true }), DT)
        return p.vy
    end

    local p = fresh()
    step(p, newInput({ forward = 1, sprint_down = true }), 120)
    local vxBefore = p.vx
    assert(vxBefore > 5.0, 'pre-jump sprint must be moving, got vx=' .. tostring(vxBefore))
    env.on_update(p, newInput({ forward = 1, sprint_down = true, jump_down = true }), DT)

    local standing = standingVy()
    assert(p.vy > 3, 'sprinting jump must still leave the ground, got vy=' .. tostring(p.vy))
    assert(p.vy < standing * 0.95,
        'sprinting takeoff must shed vertical velocity vs a standing jump, got ' ..
        string.format('%.2f vs %.2f', p.vy, standing))
    assert(p.vx > vxBefore + 0.5,
        'sprinting takeoff must add forward drive, got vx ' ..
        string.format('%.2f -> %.2f', vxBefore, p.vx))
end
print('sprinting jump tilt: ok')

print('player controller: ok')
