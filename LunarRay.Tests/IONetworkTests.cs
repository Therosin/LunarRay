using System.Numerics;
using LunarRay.Core.Access;
using LunarRay.Core.Entities;
using LunarRay.Core.IO;
using LunarRay.Core.World.Content;
using LunarRay.Lua;

namespace LunarRay.Tests;

[TestClass]
public sealed class IONetworkTests
{
    [TestInitialize]
    public void Setup() => LuaMainThread.MarkMainThread();

    [TestMethod]
    public void IOValue_TypeCoercionAndCompatibility_EnforcesRulesAndRejectsCycles()
    {
        Assert.IsTrue(IOValue.ArePortTypesCompatible(IOPortType.Boolean, IOPortType.Number));
        Assert.IsTrue(IOValue.ArePortTypesCompatible(IOPortType.Number, IOPortType.Boolean));
        Assert.IsTrue(IOValue.ArePortTypesCompatible(IOPortType.String, IOPortType.Any));
        Assert.IsFalse(IOValue.ArePortTypesCompatible(IOPortType.String, IOPortType.Number));
        Assert.IsFalse(IOValue.ArePortTypesCompatible(IOPortType.String, IOPortType.Boolean));

        Assert.IsTrue(IOValue.FromNumber(42).TryCoerceTo(IOPortType.Boolean, out var asBool));
        Assert.IsTrue(asBool.BoolValue);
        Assert.IsTrue(IOValue.Zero.TryCoerceTo(IOPortType.Boolean, out var zeroBool));
        Assert.IsFalse(zeroBool.BoolValue);
        Assert.IsTrue(IOValue.True.TryCoerceTo(IOPortType.Number, out var asNum));
        Assert.AreEqual(1.0, asNum.NumberValue, 1e-9);
        Assert.IsFalse(IOValue.FromString("abc").TryCoerceTo(IOPortType.Number, out _));

        // Reject Lua functions & cyclic tables
        using var lua = new LuaState();
        var fn = lua.Global.DoString("return function() end");
        Assert.ThrowsExactly<MoonSharp.Interpreter.ScriptRuntimeException>(() => IOValue.FromDynValue(fn));

        var cyclic = lua.Global.DoString("local t = {}; t.self = t; return t");
        Assert.ThrowsExactly<MoonSharp.Interpreter.ScriptRuntimeException>(() => IOValue.FromDynValue(cyclic));

        // Preserve mixed numeric, string, and boolean Lua table keys losslessly on round-trip
        var mixedIn = lua.Global.DoString("""return { [1] = "numeric", ["1"] = "string", [false] = "bool_false", ["42"] = "str_num" }""");
        var ioVal = IOValue.FromDynValue(mixedIn);
        var mixedOut = ioVal.ToDynValue(lua.Global.Script);
        Assert.AreEqual("numeric", mixedOut.Table.Get(1).String);
        Assert.AreEqual("string", mixedOut.Table.Get("1").String);
        Assert.AreEqual("bool_false", mixedOut.Table.Get(false).String);
        Assert.AreEqual("str_num", mixedOut.Table.Get("42").String);
        Assert.IsTrue(mixedOut.Table.Get(42).IsNil(), "Numeric-looking string key '42' must remain a string key, not integer 42.");
    }

    [TestMethod]
    public void TwoPhasePropagation_NotGateSelfLoopOscillatesCleanlyWithoutStackOverflow()
    {
        using var lua = new LuaState();
        var content = new WorldContentRegistry();
        content.RegisterPrefab(new PrefabDefinition
        {
            Id = "logic_not",
            Name = "NOT Gate",
            Kind = "entity",
            Io = new PrefabIOSpec
            {
                Inputs = new Dictionary<string, PrefabIOPortSpec> { ["in"] = new() { Type = "boolean", Mode = "single", Default = false } },
                Outputs = new Dictionary<string, PrefabIOPortSpec> { ["out"] = new() { Type = "boolean", Default = true } },
            },
            Script = new ScriptSpec
            {
                Source = """
                    function on_spawn(ctx)
                        ctx.entity:SetOutput("out", true)
                    end
                    function on_input_changed(ctx)
                        ctx.entity:SetOutput("out", not ctx.value)
                    end
                """,
                Events = new Dictionary<string, string>
                {
                    ["on_spawn"] = "on_spawn",
                    ["on_input_changed"] = "on_input_changed",
                },
            },
        }, lua);

        var access = new AccessManager();
        var entities = new EntityManager(content, access, null, lua);
        using var io = new IONetworkManager(entities, access, lua, logicTickHz: 20f);
        entities.BindLua(lua);
        io.BindLua(lua);

        var gate = entities.Spawn("logic_not", Vector3.Zero);
        Assert.IsTrue(io.TryConnect(gate.EntityId, "out", gate.EntityId, "in", out var wireId, out var err));
        Assert.IsNotNull(wireId);
        Assert.IsNull(err);

        // Each tick flips the output deterministically (true -> false -> true -> false ...)
        var trace = new List<bool>();
        for (int i = 0; i < 6; i++)
        {
            io.StepTick();
            trace.Add(io.GetOutput(gate.EntityId, "out").BoolValue);
        }

        CollectionAssert.AreEqual(new[] { false, true, false, true, false, true }, trace);
    }

    [TestMethod]
    public void MultiModeAndGate_AndSingleModeDoor_AndEntityDestroyReset_WorkEndToEnd()
    {
        using var lua = new LuaState();
        var content = new WorldContentRegistry();

        content.RegisterPrefab(new PrefabDefinition
        {
            Id = "switch",
            Name = "Switch",
            Kind = "entity",
            Io = new PrefabIOSpec
            {
                Outputs = new Dictionary<string, PrefabIOPortSpec> { ["out"] = new() { Type = "boolean", Default = false } },
            },
            Script = new ScriptSpec
            {
                Source = """
                    function on_spawn(ctx) ctx.state.on = false end
                    function on_interact(ctx)
                        ctx.state.on = not ctx.state.on
                        ctx.entity:SetOutput("out", ctx.state.on)
                    end
                """,
                Events = new Dictionary<string, string> { ["on_spawn"] = "on_spawn", ["on_interact"] = "on_interact" },
            },
        }, lua);

        content.RegisterPrefab(new PrefabDefinition
        {
            Id = "logic_and",
            Name = "AND Gate",
            Kind = "entity",
            Io = new PrefabIOSpec
            {
                Inputs = new Dictionary<string, PrefabIOPortSpec> { ["in"] = new() { Type = "boolean", Mode = "multi", Default = false } },
                Outputs = new Dictionary<string, PrefabIOPortSpec> { ["out"] = new() { Type = "boolean", Default = false } },
            },
            Script = new ScriptSpec
            {
                Source = """
                    function on_input_changed(ctx)
                        local vals = ctx.entity:GetInputValues("in")
                        local allOn = #vals > 0
                        for i = 1, #vals do
                            if not vals[i] then allOn = false break end
                        end
                        ctx.entity:SetOutput("out", allOn)
                    end
                """,
                Events = new Dictionary<string, string> { ["on_input_changed"] = "on_input_changed" },
            },
        }, lua);

        content.RegisterPrefab(new PrefabDefinition
        {
            Id = "door",
            Name = "Auto Door",
            Kind = "entity",
            Solid = true,
            Io = new PrefabIOSpec
            {
                Inputs = new Dictionary<string, PrefabIOPortSpec> { ["open"] = new() { Type = "boolean", Mode = "single", Default = false } },
                Outputs = new Dictionary<string, PrefabIOPortSpec> { ["is_open"] = new() { Type = "boolean", Default = false } },
            },
            Script = new ScriptSpec
            {
                Source = """
                    function on_input_changed(ctx)
                        local open = ctx.value == true
                        ctx.entity:SetSolid(not open)
                        ctx.entity:SetOutput("is_open", open)
                    end
                """,
                Events = new Dictionary<string, string> { ["on_input_changed"] = "on_input_changed" },
            },
        }, lua);

        var access = new AccessManager();
        var entities = new EntityManager(content, access, null, lua);
        using var io = new IONetworkManager(entities, access, lua);
        entities.BindLua(lua);
        io.BindLua(lua);

        var sw1 = entities.Spawn("switch", new Vector3(0, 0, 0));
        var sw2 = entities.Spawn("switch", new Vector3(2, 0, 0));
        var andGate = entities.Spawn("logic_and", new Vector3(4, 0, 0));
        var door = entities.Spawn("door", new Vector3(6, 0, 0));

        // Multi-input accepts BOTH switches
        Assert.IsTrue(io.TryConnect(sw1.EntityId, "out", andGate.EntityId, "in", out _, out _));
        Assert.IsTrue(io.TryConnect(sw2.EntityId, "out", andGate.EntityId, "in", out _, out _));
        Assert.IsTrue(io.TryConnect(andGate.EntityId, "out", door.EntityId, "open", out _, out _));
        Assert.AreEqual(3, io.WireCount);

        // Single-mode door replaces prior driver if wired directly from sw1, then rewire back to andGate
        Assert.IsTrue(io.TryConnect(sw1.EntityId, "out", door.EntityId, "open", out _, out _));
        Assert.HasCount(1, io.GetIncomingWires(door.EntityId, "open"));
        Assert.IsTrue(io.TryConnect(andGate.EntityId, "out", door.EntityId, "open", out _, out _));
        Assert.HasCount(1, io.GetIncomingWires(door.EntityId, "open"));

        // Flip only sw1 -> AND stays false -> door stays closed
        Assert.IsTrue(entities.Interact(sw1.EntityId, "player:Player01", out _));
        io.StepTick(); // sw1 -> andGate
        io.StepTick(); // andGate -> door
        Assert.IsTrue(door.IsSolid);

        // Flip sw2 -> AND becomes true -> door opens (IsSolid = false)!
        Assert.IsTrue(entities.Interact(sw2.EntityId, "player:Player01", out _));
        io.StepTick(); // sw2 -> andGate evaluates true & stages output
        io.StepTick(); // andGate -> door evaluates true & opens!
        Assert.IsFalse(door.IsSolid, "Door should open when both AND inputs are active.");
        Assert.IsTrue(io.GetOutput(door.EntityId, "is_open").BoolValue);

        // Destroy andGate -> wire to door severs and door resets back to closed default on next tick!
        Assert.IsTrue(entities.Destroy(andGate.EntityId));
        Assert.AreEqual(0, io.WireCount);
        io.StepTick();
        Assert.IsTrue(door.IsSolid, "Destroying upstream driver should reset door input to false default.");
    }

    [TestMethod]
    public void AccessFilteredNetworkBfs_DistanceQuery_AndWireOverlayLuaSurface()
    {
        using var lua = new LuaState();
        var content = new WorldContentRegistry();
        content.RegisterPrefab(new PrefabDefinition
        {
            Id = "node",
            Name = "IO Node",
            Kind = "entity",
            Io = new PrefabIOSpec
            {
                Inputs = new Dictionary<string, PrefabIOPortSpec> { ["in"] = new() { Type = "number", Default = 0 } },
                Outputs = new Dictionary<string, PrefabIOPortSpec> { ["out"] = new() { Type = "boolean", Default = false } },
            },
        }, lua);

        var access = new AccessManager();
        var entities = new EntityManager(content, access, null, lua);
        using var io = new IONetworkManager(entities, access, lua);
        var overlay = new WireOverlayRenderer(io, entities);

        entities.BindLua(lua);
        access.BindLua(lua, entities);
        io.BindLua(lua, overlay);

        // Chain: playerA -> playerB -> npcSecret
        var a = entities.Spawn("node", new Vector3(0f, 0f, 0f), ownerId: "player:Player01");
        var b = entities.Spawn("node", new Vector3(5f, 0f, 0f), ownerId: "player:Player01");
        var npc = entities.Spawn("node", new Vector3(10f, 0f, 0f), ownerId: "npc:NPC01");

        // Player can wire A -> B (boolean -> number auto-coercion allowed!)
        Assert.IsTrue(io.TryConnect(a.EntityId, "out", b.EntityId, "in", out _, out _, actorId: "player:Player01"));
        // Player CANNOT wire B -> npc (lacks Configure on npc)
        Assert.IsFalse(io.TryConnect(b.EntityId, "out", npc.EntityId, "in", out _, out var denyErr, actorId: "player:Player01"));
        StringAssert.Contains(denyErr!, "Permission denied");

        // System connects B -> npc
        Assert.IsTrue(io.TryConnect(b.EntityId, "out", npc.EntityId, "in", out _, out _, actorId: "system"));

        // Player BFS network from A sees {A, B} ONLY (stops at npc due to lack of Inspect permission)
        var playerNet = io.GetConnectedNetwork(a.EntityId, "player:Player01");
        Assert.HasCount(2, playerNet.EntityIds);
        Assert.HasCount(1, playerNet.Wires);

        // System BFS sees all 3 entities and both wires
        var sysNet = io.GetConnectedNetwork(a.EntityId, "system");
        Assert.HasCount(3, sysNet.EntityIds);
        Assert.HasCount(2, sysNet.Wires);

        // Lua WireOverlay + distance check
        var res = lua.Global.DoString($"""
            local net = IO.GetConnectedNetwork("{a.EntityId}", "player:Player01")
            IO.WireOverlay.Show(net.entities)
            local vis = IO.WireOverlay.IsVisible()
            local hasA = IO.WireOverlay.Contains("{a.EntityId}")
            local hasNpc = IO.WireOverlay.Contains("{npc.EntityId}")
            local nearDist = IO.GetMinDistanceToNetwork(IO.WireOverlay.GetVisibleEntities(), 5, 0.5, 0)
            local farDist = IO.GetMinDistanceToNetwork(IO.WireOverlay.GetVisibleEntities(), 50, 0.5, 0)
            IO.WireOverlay.Clear()
            local visAfter = IO.WireOverlay.IsVisible()
            return vis, hasA, not hasNpc, nearDist, farDist, not visAfter
        """);

        Assert.IsTrue(res.Tuple[0].Boolean);
        Assert.IsTrue(res.Tuple[1].Boolean);
        Assert.IsTrue(res.Tuple[2].Boolean);
        Assert.IsLessThan(0.1, res.Tuple[3].Number);
        Assert.IsGreaterThan(40.0, res.Tuple[4].Number);
        Assert.IsTrue(res.Tuple[5].Boolean);
    }

    [TestMethod]
    public void ChannelPubSubMessaging_IsolatesWiredNetworks_SupportsRadiusAndGlobal_AndPreventsPingPongRecursion()
    {
        using var lua = new LuaState();
        var content = new WorldContentRegistry();
        content.RegisterPrefab(new PrefabDefinition
        {
            Id = "computer",
            Name = "Computer",
            Kind = "entity",
            Io = new PrefabIOSpec
            {
                Inputs = new Dictionary<string, PrefabIOPortSpec> { ["bus"] = new() { Type = "any", Mode = "multi" } },
                Outputs = new Dictionary<string, PrefabIOPortSpec> { ["bus"] = new() { Type = "any" } },
            },
            Script = new ScriptSpec
            {
                Source = """
                    function on_spawn(ctx)
                        ctx.state.received = {}
                        ctx.state.pingCount = 0
                    end
                    function on_message(ctx)
                        table.insert(ctx.state.received, {
                            channel = ctx.channel,
                            sender = ctx.senderId,
                            code = type(ctx.payload) == "table" and ctx.payload.code or ctx.payload,
                        })
                        if ctx.channel == "ping" and ctx.state.pingCount < 3 then
                            ctx.state.pingCount = ctx.state.pingCount + 1
                            ctx.entity:Publish("ping", { code = ctx.state.pingCount })
                        end
                    end
                """,
                Events = new Dictionary<string, string>
                {
                    ["on_spawn"] = "on_spawn",
                    ["on_message"] = "on_message",
                },
            },
        }, lua);

        var access = new AccessManager();
        var entities = new EntityManager(content, access, null, lua);
        using var io = new IONetworkManager(entities, access, lua);
        entities.BindLua(lua);
        io.BindLua(lua);

        // Network 1: compA <-> compB (wired together)
        // Network 2: compIsolated (NOT wired to Network 1, 5m away)
        // Distant radio node: compFar (100m away)
        var compA = entities.Spawn("computer", new Vector3(0, 0, 0));
        var compB = entities.Spawn("computer", new Vector3(2, 0, 0));
        var compIsolated = entities.Spawn("computer", new Vector3(5, 0, 0));
        var compFar = entities.Spawn("computer", new Vector3(100, 0, 0));

        Assert.IsTrue(io.TryConnect(compA.EntityId, "bus", compB.EntityId, "bus", out _, out _));

        // Subscribe all to "security.alert"
        Assert.IsTrue(io.Subscribe(compA.EntityId, "security.alert"));
        Assert.IsTrue(io.Subscribe(compB.EntityId, "security.alert"));
        Assert.IsTrue(io.Subscribe(compIsolated.EntityId, "security.alert"));
        Assert.IsTrue(io.Subscribe(compFar.EntityId, "security.alert"));

        // 1. Default scope ("network"): compA publishes structured table -> ONLY compB receives it (not compA, not compIsolated, not compFar)
        var res = lua.Global.DoString($$"""
            local a = Entities.Get("{{compA.EntityId}}")
            local b = Entities.Get("{{compB.EntityId}}")
            local iso = Entities.Get("{{compIsolated.EntityId}}")
            local far = Entities.Get("{{compFar.EntityId}}")

            a:Publish("security.alert", { code = "BREACH_01", zone = 4 })
            IO.StepTick()

            local aCount = #a:GetState().received
            local bCount = #b:GetState().received
            local bCode = bCount == 1 and b:GetState().received[1].code or ""
            local isoCount = #iso:GetState().received
            local farCount = #far:GetState().received

            -- 2. Radius scope (10m): compB and compIsolated receive, compFar does not
            a:Publish("security.alert", { code = "RADIO_10M" }, { scope = "radius", range = 10 })
            IO.StepTick()
            local isoAfterRadio = #iso:GetState().received
            local farAfterRadio = #far:GetState().received

            -- 3. Global scope: compFar receives
            a:Publish("security.alert", { code = "GLOBAL_ALL" }, { scope = "global" })
            IO.StepTick()
            local farAfterGlobal = #far:GetState().received

            -- 4. SilenceChannel blocks delivery cleanly
            IO.SilenceChannel("security.alert")
            a:Publish("security.alert", { code = "MUTED" }, { scope = "global" })
            IO.StepTick()
            local farAfterMuted = #far:GetState().received
            IO.UnsilenceChannel("security.alert")

            -- 5. Ping-pong loop between A and B advances 1 hop per tick (never recurses synchronously)
            a:Subscribe("ping")
            b:Subscribe("ping")
            a:Publish("ping", { code = 0 })
            IO.StepTick() -- B receives ping #0 and stages ping #1 for NEXT tick
            local aPingsT1 = a:GetState().pingCount
            local bPingsT1 = b:GetState().pingCount
            IO.StepTick() -- A receives ping #1 and stages ping #2 for NEXT tick
            local aPingsT2 = a:GetState().pingCount

            return aCount, bCount, bCode, isoCount, farCount,
                   isoAfterRadio, farAfterRadio, farAfterGlobal, farAfterMuted,
                   aPingsT1, bPingsT1, aPingsT2
        """);

        Assert.AreEqual(0.0, res.Tuple[0].Number, "Sender should not receive own message unless includeSelf=true.");
        Assert.AreEqual(1.0, res.Tuple[1].Number, "Wired peer compB should receive network-scoped message.");
        Assert.AreEqual("BREACH_01", res.Tuple[2].String);
        Assert.AreEqual(0.0, res.Tuple[3].Number, "Unwired compIsolated must not receive network-scoped message.");
        Assert.AreEqual(0.0, res.Tuple[4].Number);
        Assert.AreEqual(1.0, res.Tuple[5].Number, "Radius-scoped message should reach nearby compIsolated.");
        Assert.AreEqual(0.0, res.Tuple[6].Number, "Radius-scoped message must not reach 100m compFar.");
        Assert.AreEqual(1.0, res.Tuple[7].Number, "Global message should reach compFar.");
        Assert.AreEqual(1.0, res.Tuple[8].Number, "Silenced channel must not deliver messages.");
        Assert.AreEqual(0.0, res.Tuple[9].Number, "Ping-pong reply must wait until next tick (no sync recursion).");
        Assert.AreEqual(1.0, res.Tuple[10].Number);
        Assert.AreEqual(1.0, res.Tuple[11].Number);

        // Destroying compB automatically removes all its subscriptions
        Assert.IsTrue(entities.Destroy(compB.EntityId));
        Assert.IsEmpty(io.GetSubscriptions(compB.EntityId));

        // Custom voxel entities spawned after IONetworkManager construction get IONetwork initialized immediately
        var grid = entities.SpawnBuildableGrid("stone", new Vector3(1, 0, 1));
        var gridHandleCheck = lua.Global.DoString($$"""
            local g = Entities.Get("{{grid.EntityId}}")
            local subOk = g:Subscribe("grid.bus")
            local pubOk = g:Publish("grid.bus", { ok = true }, { scope = "global", includeSelf = true })
            local unsubOk = g:Unsubscribe("grid.bus")
            return subOk, pubOk, unsubOk
        """);
        Assert.IsTrue(gridHandleCheck.Tuple[0].Boolean, "Buildable grid handle should support Subscribe without dummy IO ports.");
        Assert.IsTrue(gridHandleCheck.Tuple[1].Boolean, "Buildable grid handle should support Publish without dummy IO ports.");
        Assert.IsTrue(gridHandleCheck.Tuple[2].Boolean, "Buildable grid handle should support Unsubscribe without dummy IO ports.");
    }

    [TestMethod]
    public void LuaEventManagerLib_WorksCleanlyUnderMoonSharp()
    {
        var scriptsPath = TestPaths.FindScriptsPath();
        LunarRay.FileSystem.LuaFSBinder.ClearMountedVFS();
        LunarRay.FileSystem.LuaFSBinder.MountVFS(new LunarRay.FileSystem.VirtualFileSystem("scripts", scriptsPath));
        try
        {
            using var lua = new LuaState();
            var res = lua.Global.DoString("""
                local EventManager = require("lib.EventManager")
                local bus = EventManager("test_bus")
                local log = {}

                -- Observing missing event without do_create safely returns nil (no crash)
                local nilHandle = bus:observe("missing", function() end)

                local cb1
                cb1 = bus:observe("msg", function(ev, data, ch)
                    table.insert(log, ev.type .. ":" .. tostring(ev.data.text) .. ":" .. tostring(ch))
                    bus:unobserve("msg", cb1) -- mutating during emit must not skip cb2!
                end, true)

                bus:observe("msg", function(ev, data, ch)
                    error("boom from observer 2")
                end)

                bus:observe("msg", function(ev, data, ch)
                    table.insert(log, "cb3:" .. tostring(data.text))
                end)

                bus:emit("msg", { text = "hello" }, "ch1")
                bus:silence("msg")
                bus:emit("msg", { text = "silenced" }, "ch1")
                bus:unsilence("msg")
                bus:emit("msg", { text = "second" }, "ch2")

                return nilHandle == nil, #log, log[1], log[2], log[3]
            """);

            Assert.IsTrue(res.Tuple[0].Boolean);
            Assert.AreEqual(3.0, res.Tuple[1].Number);
            Assert.AreEqual("msg:hello:ch1", res.Tuple[2].String);
            Assert.AreEqual("cb3:hello", res.Tuple[3].String);
            Assert.AreEqual("cb3:second", res.Tuple[4].String);
        }
        finally
        {
            LunarRay.FileSystem.LuaFSBinder.ClearMountedVFS();
        }
    }
}
