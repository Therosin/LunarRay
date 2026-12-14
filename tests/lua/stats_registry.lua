-- Run from the repository root: lua tests/lua/stats_registry.lua
-- Stat registry, seeded defaults, carry weight and the stamina mirror.
package.path = 'package/Scripts/?.lua;package/Scripts/?/init.lua;' .. package.path

local store = {}
PlayerData = {
    Get = function(actor, section)
        local a = store[actor]
        return a and a[section] or nil
    end,
    Has = function(actor, section)
        local a = store[actor]
        return a ~= nil and a[section] ~= nil
    end,
    Set = function(actor, section, value)
        store[actor] = store[actor] or {}
        store[actor][section] = value
        return true
    end,
}
Tasks = { set_interval = function() return 1 end, cancel = function() end }
Screen = { IsCursorUnlocked = function() return false end }
World = { IsEditMode = function() return false end, Preview = { Clear = function() end } }

local Stats = require('Core.Stats')
local Items = require('Core.Items')
local Containers = require('Core.Containers')
local Inventory = require('Core.Inventory')
local Vitals = require('Core.Vitals')
local Stamina = require('Core.Stamina')
local Session = require('Core.Session')

local actor = 'player:Stats'
-- Core.Stamina targets the local actor in standalone mode.
Session.SetLocalActorId(actor)

-- 1. Registry: canonical set is registered by Init and ordered.
Stats.Init()
local defs = Stats.GetDefs()
assert(#defs >= 10, 'the default stat set must be registered, got ' .. #defs)

local seen = {}
for i = 1, #defs do
    assert(defs[i].id and defs[i].label and defs[i].group, 'every def needs id/label/group')
    assert(not seen[defs[i].id], 'duplicate stat def: ' .. defs[i].id)
    seen[defs[i].id] = true
end
for _, id in ipairs({
    'max_hp', 'hp_regen', 'max_stamina', 'stamina_regen',
    'armor', 'physical_resist',
    'move_speed', 'jump_height',
    'build_speed', 'max_carry_weight', 'reach_bonus',
}) do
    assert(seen[id], 'missing canonical stat: ' .. id)
end
assert(Stats.GetDef('max_stamina').group == 'Vitals')
assert(Stats.GetDef('hp').hidden == true, 'legacy hp must stay hidden')
print('stat registry: ok')

-- 2. EnsureDefaults seeds every visible stat once and never clobbers a value.
Containers.Init()
Stats.EnsureDefaults(actor)
local function value(id) return Stats.Get(actor, id) end
assert(value('max_hp') == 100)
assert(value('max_stamina') == 100)
assert(value('stamina_regen') == 14)
assert(value('armor') == 0)
assert(value('build_speed') == 100)
assert(value('move_speed') == 100)
assert(value('jump_height') == 100)
assert(value('max_carry_weight') == 60)
assert(value('reach_bonus') == 0)
assert(Stats.GetAll(actor).hp == nil, 'hidden legacy hp must not be seeded')

Stats.SetBase(actor, 'max_hp', 140)
Stats.EnsureDefaults(actor)
assert(value('max_hp') == 140, 'EnsureDefaults must not clobber an existing stat')

-- An explicit default pins a starting value on a fresh actor (overriding the
-- registry seed), but never resets a value the actor already has.
local freshActor = 'player:Fresh'
Stats.EnsureDefaults(freshActor, { armor = 100, max_hp = 250 })
assert(Stats.Get(freshActor, 'armor') == 100,
    'an explicit default must override the registry seed on a fresh actor')
assert(Stats.Get(freshActor, 'max_hp') == 250)
assert(Stats.Get(freshActor, 'stamina_regen') == 14, 'other registry defaults still seed')
Stats.EnsureDefaults(freshActor, { armor = 0 })
assert(Stats.Get(freshActor, 'armor') == 100,
    'a later explicit default must not reset an existing value')
print('seeded defaults: ok')

-- 3. Content can register a stat and it becomes part of the seeded set.
Stats.RegisterStat({ id = 'luck', label = 'Luck', group = 'Meta', default = 5, precision = 0 })
Stats.EnsureDefaults(actor)
assert(value('luck') == 5, 'a registered stat must be seeded')
assert(Stats.GetDef('luck').label == 'Luck')
print('content stat registration: ok')

-- 4. Item weight feeds the carry-weight foundation.
Items.Register({ id = 'ore_chunk', weight = 2.5, maxStack = 64 })
assert(Inventory.Add(actor, 'ore_chunk', 3) == 3)
assert(math.abs(Inventory.GetWeight(actor) - 7.5) < 1e-6,
    'carried weight must sum item weight x count, got ' .. tostring(Inventory.GetWeight(actor)))
Items.Register({ id = 'feather', weight = 0 })
Inventory.Add(actor, 'feather', 5)
assert(math.abs(Inventory.GetWeight(actor) - 7.5) < 1e-6, 'weightless items must not add weight')
print('carry weight: ok')

-- 5. The stamina pool no longer regenerates itself; the controller owns it.
Vitals.Init()
local pool = Vitals._pools['stamina']
assert(pool and pool.regenRate == 0 and pool.regenStat == nil,
    'the stamina pool must not run its own regen while the controller mirrors it')
assert(Vitals.GetMax(actor, 'stamina') == 100)

-- 6. Core.Stamina configures the controller from stats and mirrors it back.
local node = {
    stamina = 80,
    stamina_max = 100,
    stamina_regen = 0,
    move_speed_scale = 1,
    jump_height_scale = 1,
}
function node:ConfigureResources(maxStamina, regen, moveScale, jumpScale)
    self.stamina_max = maxStamina
    self.stamina_regen = regen
    self.move_speed_scale = moveScale
    self.jump_height_scale = jumpScale
end
function node:GetStamina() return self.stamina end
function node:RefillStamina() self.stamina = self.stamina_max end
Player = node

Stamina.Init()
assert(node.stamina_max == 100, 'max_stamina must reach the controller, got ' .. tostring(node.stamina_max))
assert(math.abs(node.stamina_regen - 14) < 1e-6, 'stamina_regen must reach the controller')
assert(math.abs(node.move_speed_scale - 1.0) < 1e-6)
assert(math.abs(Vitals.Get(actor, 'stamina') - 80) < 0.6, 'controller stamina must mirror into Vitals')

-- 7. Improving the stats moves the controller, so the player naturally goes further.
Stats.SetBase(actor, 'max_stamina', 150)
Stats.SetBase(actor, 'stamina_regen', 20)
Stats.SetBase(actor, 'move_speed', 150)
Stats.SetBase(actor, 'jump_height', 90)
Stamina.Sync()
assert(node.stamina_max == 150, 'a raised max_stamina must reach the controller')
assert(math.abs(node.stamina_regen - 20) < 1e-6)
assert(math.abs(node.move_speed_scale - 1.5) < 1e-6, 'move_speed is a percentage of tuning')
assert(math.abs(node.jump_height_scale - 0.9) < 1e-6)

-- 8. Respawn refills the controller, not just the pool, so the mirror cannot
--    write the pre-death value straight back over the refill.
node.stamina = 3
Stamina.Sync()
assert(Vitals.Get(actor, 'stamina') < 5)
Stamina.Refill(actor)
assert(node.stamina == 150, 'respawn refill must restore controller stamina to its cap')
assert(Vitals.Get(actor, 'stamina') == 150, 'respawn refill must reach the pool')
Stamina.Sync()
assert(Vitals.Get(actor, 'stamina') == 150, 'the mirror must not undo a refill')
print('stamina mirror: ok')

Stamina.Shutdown()
print('stats registry: ok')
