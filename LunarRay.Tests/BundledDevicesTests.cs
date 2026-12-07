using System.Numerics;
using LunarRay.Assets;
using LunarRay.Core;
using LunarRay.Core.Access;
using LunarRay.Core.Entities;
using LunarRay.Core.IO;
using LunarRay.Core.Sandbox;
using LunarRay.Core.World.Content;
using LunarRay.FileSystem;
using LunarRay.Lua;

namespace LunarRay.Tests;

[TestClass]
public sealed class BundledDevicesTests
{
    [TestInitialize]
    public void Setup()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.ClearMountedVFS();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", TestPaths.FindAssetsPath()));
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", TestPaths.FindScriptsPath()));
        AssetLoader.SetVFS("assets");
    }

    [TestCleanup]
    public void Cleanup()
    {
        LuaFSBinder.ClearMountedVFS();
    }

    private static (LuaState Lua, WorldContentRegistry Content, AccessManager Access, EntityManager Entities, IONetworkManager IO, WireOverlayRenderer Overlay, SandboxManager Sandboxes) CreateRuntime()
    {
        var lua = new LuaState();
        var tokens = new TokenRegistry();
        tokens.BindLua(lua);
        var keys = new GameKeyRegistry();
        keys.BindLua(lua);

        var content = WorldContentRegistry.LoadFromAssetsVfs(lua);
        var access = new AccessManager();
        var entities = new EntityManager(content, access, null, lua);
        var io = new IONetworkManager(entities, access, lua, logicTickHz: 20f);
        var overlay = new WireOverlayRenderer(io, entities);
        var sandboxes = new SandboxManager(entities, io);

        entities.BindLua(lua);
        access.BindLua(lua, entities);
        io.BindLua(lua, overlay);
        sandboxes.BindLua(lua);

        return (lua, content, access, entities, io, overlay, sandboxes);
    }

    [TestMethod]
    public void BundledPrefabs_LoadAllTenDevices_AndExecuteLogicGatesButtonDelayAndOscillator()
    {
        var (lua, content, _, entities, io, _, sandboxes) = CreateRuntime();
        using (lua)
        using (io)
        using (sandboxes)
        {
            string[] expected = ["switch", "button", "logic_and", "logic_or", "logic_not", "logic_xor", "logic_delay", "lamp", "auto_door", "programmable_block"];
            foreach (var id in expected)
                Assert.IsTrue(content.TryGetPrefab(id, out var def) && def.IsEntityPrefab, $"Expected entity prefab '{id}' to load from Assets/Prefabs.");

            Assert.AreEqual("Textures/Atlas/LunarRay/logic-controls_EM.png", entities.Spawn("logic_xor", new Vector3(8, 0, 0)).VisualEmissiveTexture);

            var chest = entities.Spawn("treasure_chest", new Vector3(10, 0, 0));
            Assert.IsTrue(chest.TryResolveSurfaceOverride("front", out var front));
            Assert.AreEqual("Textures/Objects/default_chest_front.png", front.Texture);
            Assert.IsTrue(chest.TryResolveSurfaceOverride("top", out var top));
            Assert.AreEqual("Textures/Objects/default_chest_top.png", top.Texture);
            Assert.IsTrue(chest.TryResolveSurfaceOverride("left", out var side));
            Assert.AreEqual("Textures/Objects/default_chest_side.png", side.Texture);

            // Switch -> NOT -> Lamp
            var sw = entities.Spawn("switch", new Vector3(0, 0, 0));
            Assert.AreEqual("Textures/Atlas/SM0201/t002_EM.png", sw.VisualEmissiveTexture);
            var notGate = entities.Spawn("logic_not", new Vector3(2, 0, 0));
            var lamp = entities.Spawn("lamp", new Vector3(4, 0, 0));
            Assert.IsTrue(io.TryConnect(sw.EntityId, "out", notGate.EntityId, "in", out _, out _));
            Assert.IsTrue(io.TryConnect(notGate.EntityId, "out", lamp.EntityId, "on", out _, out _));

            io.StepTick(); // initial NOT out (true) -> lamp
            Assert.IsTrue(lamp.IsEmissive, "Lamp should start lit because NOT(false) = true.");

            Assert.IsTrue(entities.Interact(sw.EntityId, "player:Player01", out _)); // switch -> true
            io.StepTick(); // switch -> NOT
            io.StepTick(); // NOT -> lamp
            Assert.IsFalse(lamp.IsEmissive, "Lamp should turn off when switch turns on.");

            // Momentary button emits true for 0.5s then resets automatically
            var btn = entities.Spawn("button", new Vector3(0, 0, 4));
            Assert.IsTrue(entities.Interact(btn.EntityId, "player:Player01", out _));
            Assert.IsTrue(io.GetOutput(btn.EntityId, "out").BoolValue);
            entities.Tick(0.25f);
            Assert.IsTrue(io.GetOutput(btn.EntityId, "out").BoolValue);
            entities.Tick(0.30f);
            Assert.IsFalse(io.GetOutput(btn.EntityId, "out").BoolValue, "Button should reset to false after 0.5s.");

            // Delay gate delays rising edge by 0.5s
            var delay = entities.Spawn("logic_delay", new Vector3(2, 0, 4));
            var delayLamp = entities.Spawn("lamp", new Vector3(4, 0, 4));
            Assert.IsTrue(io.TryConnect(btn.EntityId, "out", delay.EntityId, "in", out _, out _));
            Assert.IsTrue(io.TryConnect(delay.EntityId, "out", delayLamp.EntityId, "on", out _, out _));

            Assert.IsTrue(entities.Interact(btn.EntityId, "player:Player01", out _));
            io.StepTick(); // btn true -> delay queued for +0.5s
            entities.Tick(0.2f);
            io.StepTick();
            Assert.IsFalse(delayLamp.IsEmissive, "Delay output should still be false before 0.5s.");
            entities.Tick(0.35f);
            io.StepTick();
            Assert.IsTrue(delayLamp.IsEmissive, "Delay output should fire true once 0.5s has elapsed.");

            // Self-wired NOT oscillator flips cleanly on each tick
            var osc = entities.Spawn("logic_not", new Vector3(10, 0, 0));
            Assert.IsTrue(io.TryConnect(osc.EntityId, "out", osc.EntityId, "in", out _, out _));
            io.StepTick();
            bool t1 = io.GetOutput(osc.EntityId, "out").BoolValue;
            io.StepTick();
            bool t2 = io.GetOutput(osc.EntityId, "out").BoolValue;
            Assert.AreNotEqual(t1, t2, "Self-wired logic_not should oscillate every tick.");
        }
    }

    [TestMethod]
    public void MultiInputAndLock_AutoDoor_WiringToolAutoHide_AndAccessControl_WorkEndToEnd()
    {
        var (lua, _, _, entities, io, overlay, sandboxes) = CreateRuntime();
        using (lua)
        using (io)
        using (sandboxes)
        {
            var sw1 = entities.Spawn("switch", new Vector3(0, 0, 0), ownerId: "player:Player01");
            var sw2 = entities.Spawn("switch", new Vector3(2, 0, 0), ownerId: "player:Player01");
            var andGate = entities.Spawn("logic_and", new Vector3(4, 0, 0), ownerId: "player:Player01");
            var door = entities.Spawn("auto_door", new Vector3(6, 0, 0), ownerId: "player:Player01");
            var npcDoor = entities.Spawn("auto_door", new Vector3(12, 0, 0), ownerId: "npc:NPC01", accessGroup: "npc_keep");

            Assert.IsTrue(io.TryConnect(sw1.EntityId, "out", andGate.EntityId, "in", out _, out _, "player:Player01"));
            Assert.IsTrue(io.TryConnect(sw2.EntityId, "out", andGate.EntityId, "in", out _, out _, "player:Player01"));
            Assert.IsTrue(io.TryConnect(andGate.EntityId, "out", door.EntityId, "open", out _, out _, "player:Player01"));

            // Only 1 switch ON -> door remains solid
            Assert.IsTrue(entities.Interact(sw1.EntityId, "player:Player01", out _));
            io.StepTick(); io.StepTick();
            Assert.IsTrue(door.IsSolid);

            // Both switches ON -> door opens & becomes non-solid
            Assert.IsTrue(entities.Interact(sw2.EntityId, "player:Player01", out _));
            io.StepTick(); io.StepTick();
            Assert.IsFalse(door.IsSolid);
            Assert.IsTrue(io.GetOutput(door.EntityId, "is_open").BoolValue);

            // WiringTool StarMade toggle + auto-hide on leaving 40m range + NPC inspect denial
            var res = lua.Global.DoString($$"""
                local WiringTool = require("Core.Devices.WiringTool")

                -- Show player network
                local okShow, state1 = WiringTool.ToggleNetworkForEntity("{{door.EntityId}}", "player:Player01")
                local visCount = #IO.WireOverlay.GetVisibleEntities()

                -- Inside range (10m) stays visible; leaving range (60m) auto-hides
                local hidNear = WiringTool.CheckAutoHide(10, 0, 0, 40)
                local visNear = IO.WireOverlay.IsVisible()
                local hidFar = WiringTool.CheckAutoHide(60, 0, 0, 40)
                local visFar = IO.WireOverlay.IsVisible()

                -- Re-show then toggle off by looking at another block in the same network
                WiringTool.ToggleNetworkForEntity("{{sw1.EntityId}}", "player:Player01")
                local okHide, state2 = WiringTool.ToggleNetworkForEntity("{{door.EntityId}}", "player:Player01")

                -- NPC door blocks inspect until a GameKeys-backed Lua policy grants it
                local npcDenied = not WiringTool.ToggleNetworkForEntity("{{npcDoor.EntityId}}", "player:Player01")
                local key = GameKeys.Create("npc_keep_badge", true)
                Access.SetPolicy(function(actor, ent, perm)
                    if actor == "player:Player01" and ent:GetAccessGroup() == "npc_keep" and perm == "inspect" then
                        return key:GetValue() == true
                    end
                    return nil
                end)
                local npcAllowed = WiringTool.ToggleNetworkForEntity("{{npcDoor.EntityId}}", "player:Player01")

                return okShow, state1, visCount, not hidNear, visNear, hidFar, not visFar, okHide, state2, npcDenied, npcAllowed
            """);

            Assert.IsTrue(res.Tuple[0].Boolean);
            Assert.AreEqual("shown", res.Tuple[1].String);
            Assert.AreEqual(4.0, res.Tuple[2].Number);
            Assert.IsTrue(res.Tuple[3].Boolean);
            Assert.IsTrue(res.Tuple[4].Boolean);
            Assert.IsTrue(res.Tuple[5].Boolean);
            Assert.IsTrue(res.Tuple[6].Boolean);
            Assert.IsTrue(res.Tuple[7].Boolean);
            Assert.AreEqual("hidden", res.Tuple[8].String);
            Assert.IsTrue(res.Tuple[9].Boolean);
            Assert.IsTrue(res.Tuple[10].Boolean);
        }
    }

    [TestMethod]
    public void ProgrammableBlock_RunsUserScriptDrivesLampHaltsRunawayAndCleansUpOnDestroy()
    {
        var (lua, _, _, entities, io, _, sandboxes) = CreateRuntime();
        using (lua)
        using (io)
        using (sandboxes)
        {
            var sw = entities.Spawn("switch", new Vector3(0, 0, 0), ownerId: "player:Player01");
            var pb = entities.Spawn("programmable_block", new Vector3(2, 0, 0), ownerId: "player:Player01");
            var lamp = entities.Spawn("lamp", new Vector3(4, 0, 0), ownerId: "player:Player01");

            Assert.IsTrue(io.TryConnect(sw.EntityId, "out", pb.EntityId, "in1", out _, out _));
            Assert.IsTrue(io.TryConnect(pb.EntityId, "out1", lamp.EntityId, "on", out _, out _));

            // Default programmable_block script forwards in1 -> out1
            Assert.IsTrue(entities.Interact(sw.EntityId, "player:Player01", out _));
            io.StepTick(); // switch -> pb (on_input writes out1 = true)
            io.StepTick(); // pb -> lamp
            Assert.IsTrue(lamp.IsEmissive, "Programmable block default script should forward in1 -> out1 to light the lamp.");

            // Runaway infinite loop inside player script is caught cleanly as error without freezing host
            var vm = sandboxes.Get($"pb_{pb.EntityId}");
            Assert.IsNotNull(vm);
            var bad = vm.Load("while true do end");
            Assert.IsFalse(bad.Ok);
            Assert.AreEqual(SandboxStatus.Error, vm.Status);

            // Commands folder loads all 12 commands including spawn, wire, unwire, devices cleanly
            var loadCmds = lua.Global.DoString("""
                local loaded = Script.LoadScriptFolder("Commands")
                local CM = require("Core.Command.Manager")
                return loaded.count, CM.Find("spawn") ~= nil, CM.Find("wire") ~= nil, CM.Find("unwire") ~= nil, CM.Find("devices") ~= nil
            """);
            Assert.IsGreaterThanOrEqualTo(12.0, loadCmds.Tuple[0].Number);
            Assert.IsTrue(loadCmds.Tuple[1].Boolean);
            Assert.IsTrue(loadCmds.Tuple[2].Boolean);
            Assert.IsTrue(loadCmds.Tuple[3].Boolean);
            Assert.IsTrue(loadCmds.Tuple[4].Boolean);

            // Destroying programmable_block destroys its sandbox VM
            Assert.IsTrue(entities.Destroy(pb.EntityId));
            Assert.AreEqual(0, sandboxes.Count);
        }
    }

    [TestMethod]
    public void DeviceEditorGuis_PortPickerAndCodeTerminal_OpenLayoutAndCloseCleanly()
    {
        var (lua, _, _, entities, io, _, sandboxes) = CreateRuntime();
        using (lua)
        using (io)
        using (sandboxes)
        {
            var pb = entities.Spawn("programmable_block", new Vector3(0, 0, 0), ownerId: "player:Player01");
            var delay = entities.Spawn("logic_delay", new Vector3(2, 0, 0), ownerId: "player:Player01");

            var res = lua.Global.DoString($$"""
                local UI = require("lib.LunarUI")
                local PortPicker = require("GUI.DeviceEditor.PortPicker")
                local CodeTerminal = require("GUI.DeviceEditor.CodeTerminal")

                local draw = {
                    fill = function() end,
                    border = function() end,
                    text = function() end,
                    measure = function(s, sz) return #tostring(s or "") * ((sz or 14) * 0.6) end,
                    clip = function() end,
                    unclip = function() end,
                }
                local ctx = UI.Context({ renderer = draw })
                local vp = { x = 0, y = 0, width = 1280, height = 720 }

                local pbEnt = Entities.Get("{{pb.EntityId}}")
                local delayEnt = Entities.Get("{{delay.EntityId}}")

                PortPicker.Open(pbEnt, delayEnt, "player:Player01")
                ctx:Frame({ PortPicker._window }, vp, {})
                local pickerVisible = PortPicker._window.visible == true
                PortPicker.Close()
                local pickerClosed = PortPicker._window.visible == false

                CodeTerminal.Open(pbEnt)
                ctx:Frame({ CodeTerminal._window }, vp, {})
                local termVisible = CodeTerminal._window.visible == true
                local editorHasDefault = CodeTerminal._editor:GetText():find("on_input", 1, true) ~= nil
                CodeTerminal.Close()
                local termClosed = CodeTerminal._window.visible == false

                return pickerVisible, pickerClosed, termVisible, editorHasDefault, termClosed
            """);

            Assert.IsTrue(res.Tuple[0].Boolean, "PortPicker should open and render a frame cleanly.");
            Assert.IsTrue(res.Tuple[1].Boolean, "PortPicker should hide cleanly on Close().");
            Assert.IsTrue(res.Tuple[2].Boolean, "CodeTerminal should open and render a frame cleanly.");
            Assert.IsTrue(res.Tuple[3].Boolean, "CodeTerminal editor should load the programmable block's Lua source.");
            Assert.IsTrue(res.Tuple[4].Boolean, "CodeTerminal should hide cleanly on Close().");
        }
    }

    [TestMethod]
    public void DevicesInit_RegistersAllFourPressActionsAndCleansUpOnShutdown()
    {
        var (lua, _, _, _, io, _, sandboxes) = CreateRuntime();
        using (lua)
        using (io)
        using (sandboxes)
        {
            var registry = new KeyBindingRegistry();
            registry.BindLua(lua);

            var res = lua.Global.DoString("""
                local registered = {}
                local unsubscribed = 0
                local origRegister = Input.RegisterPressAction
                Input.RegisterPressAction = function(action, fn, prio)
                    registered[#registered + 1] = action
                    local unsub = origRegister(action, fn, prio)
                    return function()
                        unsubscribed = unsubscribed + 1
                        if type(unsub) == "function" then unsub() end
                    end
                end

                local Devices = require("Core.Devices")
                Devices.Shutdown()
                Devices.Init()
                local countAfterInit = #registered
                local joined = table.concat(registered, ",")
                Devices.Shutdown()

                Input.RegisterPressAction = origRegister
                return countAfterInit, joined, unsubscribed
            """);

            Assert.AreEqual(4.0, res.Tuple[0].Number, "Devices.Init must register all 4 press actions via Input.RegisterPressAction.");
            Assert.AreEqual("interact,wire_toggle,wire_select,wire_connect", res.Tuple[1].String);
            Assert.AreEqual(4.0, res.Tuple[2].Number, "Devices.Shutdown must invoke all 4 unsubscribe callbacks.");
        }
    }
}
