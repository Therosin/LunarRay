using MoonSharp.Interpreter;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class CoreGameplaySystemsTests
{
    [TestMethod]
    public void StatsStatusEffectsAndVitalsComposeCleanly()
    {
        var script = TestLua.CreateScript();
        script.DoString("""
            local Session = require('Core.Session')
            local Stats = require('Core.Stats')
            local StatusEffects = require('Core.StatusEffects')
            local Vitals = require('Core.Vitals')

            Stats.Init()
            StatusEffects.Init()
            Vitals.Init()

            local actor = 'player:TestHero'
            Stats.EnsureDefaults(actor, { max_hp = 100, armor = 100 })
            assert(Stats.Get(actor, 'max_hp') == 100)
            Stats.SetModifier(actor, 'gear', 'max_hp', 20)
            Stats.SetMultiplier(actor, 'buff', 'max_hp', 1.5)
            assert(Stats.Get(actor, 'max_hp') == 180)
            Stats.RemoveSource(actor, 'buff')
            Stats.RemoveSource(actor, 'gear')
            assert(Stats.Get(actor, 'max_hp') == 100)

            -- Status effect with stat modifier, stacking, periodic tick, and expiration
            local ticks = 0
            StatusEffects.Register({
                id = 'burn',
                name = 'Burning',
                tone = 'danger',
                duration = 2.0,
                maxStacks = 3,
                stackPolicy = 'stack',
                tickInterval = 0.5,
                modifiers = { armor = -25 },
                onTick = function(a, inst)
                    ticks = ticks + inst.stacks
                    Vitals.Damage(a, 5 * inst.stacks, { type = 'true', source = 'burn', bypassInvuln = true })
                end,
            })

            local ok = StatusEffects.Apply(actor, 'burn')
            assert(ok and StatusEffects.GetStacks(actor, 'burn') == 1)
            assert(Stats.Get(actor, 'armor') == 75)
            StatusEffects.Apply(actor, 'burn')
            assert(StatusEffects.GetStacks(actor, 'burn') == 2)
            assert(Stats.Get(actor, 'armor') == 50)

            -- Advance 1.0s => 2 ticks * 2 stacks = 4 tick-units, 20 true damage
            StatusEffects.Tick(1.0)
            assert(ticks == 4, 'expected 4 stacked ticks, got ' .. tostring(ticks))
            assert(Vitals.Get(actor, 'health') == 80, 'expected 80 hp, got ' .. tostring(Vitals.Get(actor, 'health')))

            -- Advance remaining 1.1s => expires and restores armor
            StatusEffects.Tick(1.1)
            assert(not StatusEffects.Has(actor, 'burn'))
            assert(Stats.Get(actor, 'armor') == 100)

            -- Armor mitigation: 100 armor with armorScale=100 halves physical damage
            local before = Vitals.Get(actor, 'health')
            local dmgOk, dmgCtx = Vitals.Damage(actor, 20, { type = 'physical', source = 'slime' })
            assert(dmgOk and math.abs(dmgCtx.amount - 10) < 0.01)
            assert(math.abs(Vitals.Get(actor, 'health') - (before - 10)) < 0.01)

            -- Cancellable before_damage hook
            local shieldSub = Session.On('game.vitals.before_damage', function(ctx)
                if ctx.source == 'blocked' then ctx.cancel = true end
            end, 'test_shield')
            local blockedOk = Vitals.Damage(actor, 50, { type = 'true', source = 'blocked' })
            assert(not blockedOk)
            Session.Off(shieldSub)

            -- Lethal damage -> death -> respawn restores health
            local diedFired = false
            local diedSub = Session.On('game.vitals.died', function() diedFired = true end, 'test_death')
            Vitals.Damage(actor, 500, { type = 'true', source = 'lava' })
            assert(Vitals.IsDead(actor) and diedFired)
            assert(Vitals.Respawn(actor))
            assert(not Vitals.IsDead(actor) and Vitals.Get(actor, 'health') == 100)
            Session.Off(diedSub)
            """);
    }

    [TestMethod]
    public void ContainersInventoryLootHarvestingAndCraftingWorkAcrossPlayerAndMachines()
    {
        var script = TestLua.CreateScript();
        script.DoString("""
            local Items = require('Core.Items')
            local Containers = require('Core.Containers')
            local Inventory = require('Core.Inventory')
            local Stats = require('Core.Stats')
            local Interaction = require('Core.Interaction')
            local Loot = require('Core.Loot')
            local Harvesting = require('Core.Harvesting')
            local Crafting = require('Core.Crafting')

            Stats.Init()
            Containers.Init()
            Inventory.Init({ starterGear = false })
            Interaction.Init()
            Harvesting.RegisterDefaults()
            Crafting.Init()

            local actor = 'player:Crafter'
            local invId = Inventory.GetContainerId(actor)

            -- Equip plasma wrench (pickaxe tier 2) -> grants stats & unlocks harvesting
            Inventory.Add(actor, 'tool_plasma_wrench', 1)
            assert(Inventory.Equip(actor, 'mainhand', 'tool_plasma_wrench'))
            assert(Stats.Get(actor, 'build_speed') == 15)

            -- Deterministic harvesting into player inventory
            local hOk, drops = Harvesting.Harvest(actor, 'copper', { rng = function() return 0.5 end })
            assert(hOk and #drops == 1 and drops[1].id == 'copper_ore' and drops[1].count >= 1)

            -- Transfer between player inventory and an automated machine container
            local machineIn = 'machine:smelter_1:in'
            local machineOut = 'machine:smelter_1:out'
            Containers.Open(machineIn, { capacity = 4 })
            Containers.Open(machineOut, { capacity = 4 })
            Inventory.Add(actor, 'copper_ore', 4)
            assert(Containers.Transfer(invId, machineIn, 'copper_ore', 4, actor))
            assert(Containers.Count(machineIn, 'copper_ore') == 4)

            -- Timed crafting recipe running on the machine's containers (not a player!)
            Crafting.RegisterRecipe({
                id = 'machine_smelt',
                name = 'Smelt Copper (Timed)',
                stationTag = 'smelter',
                craftTime = 1.0,
                inputs = { { tag = 'ore', count = 2 } },
                outputs = { { id = 'copper_ingot', count = 1 } },
            })
            assert(not Crafting.CanCraft('machine_smelt', machineIn, {})) -- missing stationTag
            local cOk = Crafting.Craft('machine_smelt', machineIn, machineOut, {
                stationTag = 'smelter',
                queueId = 'smelter_1',
            })
            assert(cOk)
            assert(Containers.Count(machineIn, 'copper_ore') == 2)
            assert(Containers.Count(machineOut, 'copper_ingot') == 0)

            Crafting.Tick(1.1)
            assert(Containers.Count(machineOut, 'copper_ingot') == 1)

            -- SlotGrid / MoveSlot swap & move
            assert(Containers.MoveSlot(machineOut, 1, invId, 5, 1, actor))
            assert(Containers.GetSlot(invId, 5).id == 'copper_ingot')

            -- Interaction registry
            local opened = false
            Interaction.Register('chest_1', {
                label = 'Open Chest',
                onInteract = function(a, target) opened = (a == actor and target == 'chest_1') end,
            })
            local iOk = Interaction.TryInteract(actor, 'chest_1')
            assert(iOk and opened)
            """);
    }

    [TestMethod]
    public void ComponentizedGuiWidgetsAndScreensLayoutDrawAndReleaseModalGates()
    {
        var script = TestLua.CreateScript();
        script.DoString("""
            local leases, roots = 0, {}
            Tokens = {
                Create = function()
                    local t = { claims = 0 }
                    function t:Acquire()
                        leases = leases + 1
                        self.claims = self.claims + 1
                        local done = false
                        return function()
                            if done then return end
                            done = true
                            leases = leases - 1
                            self.claims = self.claims - 1
                        end
                    end
                    return t
                end
            }
            Input = { Suppress = { BindToken = function() end } }
            Screen = {
                Cursor = { BindToken = function() end },
                AddRoot = function(r) roots[#roots + 1] = r end,
                RemoveRoot = function() end,
                ClearFocus = function() end,
            }

            local UI = require('lib.LunarUI')
            local Inventory = require('Core.Inventory')
            local Containers = require('Core.Containers')
            local Vitals = require('Core.Vitals')
            local StatusEffects = require('Core.StatusEffects')
            local Crafting = require('Core.Crafting')

            Vitals.Init()
            StatusEffects.Init()
            Inventory.Init()
            Crafting.Init()

            local HotbarUI = require('GUI.Hotbar')
            local InventoryUI = require('GUI.Inventory')
            local ContainerUI = require('GUI.Container')
            local CraftingUI = require('GUI.Crafting')
            local VitalsHud = require('GUI.VitalsHud')
            local StatusHud = require('GUI.StatusHud')
            local RespawnModal = require('GUI.RespawnModal')
            local Notifications = require('GUI.Notifications')
            local InteractionHud = require('GUI.InteractionHud')

            HotbarUI.Init('player:Player01')
            VitalsHud.Init()
            StatusHud.Init()
            RespawnModal.Init()
            Notifications.Init()
            InteractionHud.Init()
            InteractionHud.Show({ label = 'Open Crate', keyHint = 'E', progress = 0.5 })
            Notifications.Push('Picked up Copper Ore', { tone = 'success' })

            InventoryUI.Open('player:Player01')
            assert(InventoryUI.IsOpen() and leases == 1)
            InventoryUI.Close()
            assert(not InventoryUI.IsOpen() and leases == 0)

            Containers.Open('world:crate_1', { capacity = 18 })
            ContainerUI.Open('world:crate_1', { title = 'Supply Crate' })
            assert(ContainerUI.IsOpen() and leases == 1)
            ContainerUI.Close()
            assert(leases == 0)

            CraftingUI.Open({ actorId = 'player:Player01' })
            assert(CraftingUI.IsOpen() and leases == 1)
            CraftingUI.Close()
            assert(leases == 0)

            -- Layout & draw pass across active HUD roots
            local draw = {
                fill = function() end,
                border = function() end,
                text = function() end,
                measure = function(s, size) return #tostring(s) * (size or 12) * 0.5, size or 12 end,
                image = function() end,
                clip = function() return true end,
                unclip = function() end,
                clipStack = true,
            }
            local ctx = UI.Context({ renderer = draw })
            local viewport = { x = 0, y = 0, width = 1280, height = 720 }
            local idle = { pointerActive = false, x = 0, y = 0, down = false,
                pressed = false, released = false, wheel = 0, keys = {}, text = '' }
            ctx:Frame({
                HotbarUI.GetRoot(),
                VitalsHud.GetRoot(),
                StatusHud.GetRoot(),
                Notifications.GetRoot(),
                InteractionHud.GetRoot(),
            }, viewport, idle)

            HotbarUI.Destroy()
            InventoryUI.Destroy()
            ContainerUI.Destroy()
            CraftingUI.Destroy()
            VitalsHud.Destroy()
            StatusHud.Destroy()
            RespawnModal.Destroy()
            Notifications.Destroy()
            InteractionHud.Destroy()
            assert(leases == 0)
            """);
    }
}
