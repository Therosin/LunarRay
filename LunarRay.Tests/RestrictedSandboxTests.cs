using System.Diagnostics;
using System.Numerics;
using LunarRay.Core.Access;
using LunarRay.Core.Entities;
using LunarRay.Core.IO;
using LunarRay.Core.Sandbox;
using LunarRay.Core.World.Content;
using LunarRay.FileSystem;
using LunarRay.Lua;

namespace LunarRay.Tests;

[TestClass]
public sealed class RestrictedSandboxTests
{
    [TestInitialize]
    public void Setup() => LuaMainThread.MarkMainThread();

    [TestMethod]
    public void SandboxIsolation_BlocksHostGlobalsAndDangerousModules()
    {
        using var hostLua = new LuaState();
        hostLua.Global.DoString("HOST_SECRET = 'top_secret'");

        using var vm = new RestrictedLuaInstance("iso_test");
        var res = vm.Load("""
            local blocked = {
                io = io == nil,
                os = os == nil,
                require = require == nil,
                dofile = dofile == nil,
                loadfile = loadfile == nil,
                load = load == nil,
                debug = debug == nil,
                world = World == nil,
                entities = Entities == nil,
                hostSecret = HOST_SECRET == nil,
            }
            for k, ok in pairs(blocked) do
                if not ok then error("Escape detected: " .. k) end
            end
            print("ALL_ISOLATED")
        """);

        Assert.IsTrue(res.Ok, res.ErrorMessage);
        Assert.AreEqual(SandboxStatus.Idle, vm.Status);
        CollectionAssert.Contains(vm.GetLogs().ToArray(), "ALL_ISOLATED");
        Assert.AreEqual("top_secret", hostLua.Global.GetValue("HOST_SECRET").String);
    }

    [TestMethod]
    public void SandboxBudgets_HaltInfiniteLoops_IncludingPcallTrapAndStackOverflow()
    {
        var tightBudget = new SandboxBudget(
            InstructionsPerSlice: 1_000,
            MaxInstructionsPerCall: 3_000,
            MaxSliceMilliseconds: 25,
            CooperativePreemption: false);

        using var vm = new RestrictedLuaInstance("budget_test", tightBudget);

        // 1. Top-level infinite loop
        var sw = Stopwatch.StartNew();
        var r1 = vm.Load("while true do end");
        sw.Stop();
        Assert.IsFalse(r1.Ok);
        Assert.AreEqual(SandboxStatus.Error, vm.Status);
        StringAssert.Contains(r1.ErrorMessage!, "budget");
        Assert.IsLessThan(1000L, sw.ElapsedMilliseconds, "Infinite loop must abort rapidly.");

        // 2. Callback infinite loop
        var r2Load = vm.Load("function spin() while true do end end");
        Assert.IsTrue(r2Load.Ok);
        var r2Call = vm.Call("spin");
        Assert.IsFalse(r2Call.Ok);
        StringAssert.Contains(r2Call.ErrorMessage!, "budget");

        // 3. Non-yieldable pcall trap: untrusted code cannot catch watchdog abort with pcall()!
        sw.Restart();
        var r3 = vm.Load("while true do pcall(function() while true do end end) end");
        sw.Stop();
        Assert.IsFalse(r3.Ok, "Watchdog must unwind straight through pcall() infinite loops.");
        Assert.AreEqual(SandboxStatus.Error, vm.Status);
        StringAssert.Contains(r3.ErrorMessage!, "budget");
        Assert.IsLessThan(1500L, sw.ElapsedMilliseconds, "pcall() trap must abort rapidly via watchdog.");

        // 4. Infinite recursion stack overflow handled cleanly without crashing host
        var r4 = vm.Load("local function f() return f() end f()");
        Assert.IsFalse(r4.Ok);
        Assert.AreEqual(SandboxStatus.Error, vm.Status);
    }

    [TestMethod]
    public void CooperativePreemption_ResumesAcrossMultipleTicksUntilCompletion()
    {
        var coopBudget = new SandboxBudget(
            InstructionsPerSlice: 300,
            MaxInstructionsPerCall: 50_000,
            MaxSliceMilliseconds: 50,
            CooperativePreemption: true);

        using var manager = new SandboxManager();
        var vm = manager.Create("coop_vm", coopBudget);

        var first = vm.Load("""
            local sum = 0
            for i = 1, 800 do
                sum = sum + i
            end
            memory.set("result", sum)
            print("COOP_DONE:" .. tostring(sum))
        """);

        Assert.IsTrue(first.Ok, first.ErrorMessage);
        Assert.IsTrue(first.Yielded, "Expected long cooperative loop to yield after first instruction slice.");
        Assert.AreEqual(SandboxStatus.Yielded, vm.Status);

        int ticks = 0;
        while (vm.Status == SandboxStatus.Yielded && ticks < 200)
        {
            manager.TickAll();
            ticks++;
        }

        Assert.AreEqual(SandboxStatus.Idle, vm.Status, $"Cooperative script should finish cleanly (err={vm.LastError}).");
        Assert.IsGreaterThan(0, ticks, "Expected script to span multiple ticks.");
        Assert.AreEqual(320400.0, vm.GetMemoryValue("result").NumberValue, 1e-6);
        CollectionAssert.Contains(vm.GetLogs().ToArray(), "COOP_DONE:320400");
    }

    [TestMethod]
    public void MemoryAndLogCaps_EnforceLimitsAndPersistAcrossReloads()
    {
        var budget = new SandboxBudget(
            MaxMemoryEntries: 2,
            MaxMemoryValueBytes: 64,
            MaxLogLines: 3,
            MaxLineLength: 20);

        using var vm = new RestrictedLuaInstance("caps_test", budget);

        var r1 = vm.Load("""
            memory.set("a", 123)
            memory.set("b", "ok")
            local ok3 = pcall(function() memory.set("c", 1) end)
            local okBig = pcall(function() memory.set("a", string.rep("x", 100)) end)
            print("1")
            print("2")
            print("3")
            print("4_very_long_line_that_must_be_clamped_by_budget")
            memory.set("a", (not ok3 and not okBig) and 999 or -1)
        """);

        Assert.IsTrue(r1.Ok, r1.ErrorMessage);
        Assert.AreEqual(999.0, vm.GetMemoryValue("a").NumberValue);

        var logs = vm.GetLogs();
        Assert.HasCount(3, logs, "Log ring buffer must retain only MaxLogLines entries.");
        Assert.AreEqual("2", logs[0]);
        Assert.AreEqual("3", logs[1]);
        Assert.IsLessThanOrEqualTo(23, logs[2].Length, "Oversized log line must be clamped.");

        // Memory persists across Load() reloads
        var r2 = vm.Load("print('RELOADED:' .. tostring(memory.get('a')))");
        Assert.IsTrue(r2.Ok);
        CollectionAssert.Contains(vm.GetLogs().ToArray(), "RELOADED:999");
    }

    [TestMethod]
    public void SandboxEntityIOCapability_WiresAndPubSubAndCustomCapabilitiesAndAutoDestroy()
    {
        using var lua = new LuaState();
        var content = new WorldContentRegistry();
        content.RegisterPrefab(new PrefabDefinition
        {
            Id = "pb",
            Name = "Programmable Block",
            Kind = "entity",
            Io = new PrefabIOSpec
            {
                Inputs = new Dictionary<string, PrefabIOPortSpec> { ["in1"] = new() { Type = "number", Default = 0 } },
                Outputs = new Dictionary<string, PrefabIOPortSpec> { ["out1"] = new() { Type = "number", Default = 0 } },
            },
        }, lua);

        var access = new AccessManager();
        var entities = new EntityManager(content, access, null, lua);
        using var io = new IONetworkManager(entities, access, lua);
        using var sandboxes = new SandboxManager(entities, io);

        entities.BindLua(lua);
        io.BindLua(lua);
        sandboxes.BindLua(lua);

        var res = lua.Global.DoString("""
            local a = Entities.Spawn("pb", 0, 0, 0)
            local b = Entities.Spawn("pb", 3, 0, 0)
            IO.Connect(a, "out1", b, "in1")

            local vmA = Sandbox.Create({ id = "vm_a", ownerEntityId = a:GetId() })
            local vmB = Sandbox.Create({ id = "vm_b", ownerEntityId = b:GetId() })
            vmA:AttachEntityIO(a)
            vmB:AttachEntityIO(b)

            -- Custom host-granted capability bridged safely across VMs
            vmA:SetCapability("mathExt", { double = function(x) return x * 2 end })

            local okA = vmA:Load([[
                function run()
                    io.write("out1", mathExt.double(21))
                    io.publish("telemetry", { temp = 88, label = "core" })
                end
            ]])
            local okB = vmB:Load([[
                io.subscribe("telemetry")
                function on_input(port, value)
                    memory.set("last_in", value)
                    print("IN:" .. port .. "=" .. tostring(value))
                end
                function on_message(ch, payload, sender)
                    memory.set("last_temp", payload.temp)
                    print("MSG:" .. ch .. ":" .. tostring(payload.label))
                end
            ]])

            local okRun = vmA:Call("run")
            IO.StepTick()

            local logsB = vmB:GetLogs()
            local countBeforeDestroy = Sandbox.Count()
            Entities.Destroy(a)
            local countAfterDestroy = Sandbox.Count()
            local vmAValidAfter = vmA:IsValid()

            return okA, okB, okRun, #logsB, logsB[1], logsB[2], countBeforeDestroy, countAfterDestroy, vmAValidAfter
        """);

        Assert.IsTrue(res.Tuple[0].Boolean);
        Assert.IsTrue(res.Tuple[1].Boolean);
        Assert.IsTrue(res.Tuple[2].Boolean);
        Assert.AreEqual(2.0, res.Tuple[3].Number);
        Assert.AreEqual("IN:in1=42", res.Tuple[4].String);
        Assert.AreEqual("MSG:telemetry:core", res.Tuple[5].String);
        Assert.AreEqual(2.0, res.Tuple[6].Number);
        Assert.AreEqual(1.0, res.Tuple[7].Number, "Destroying owner entity must auto-destroy its sandbox.");
        Assert.IsFalse(res.Tuple[8].Boolean);
    }

    [TestMethod]
    public void LunarUITextArea_SupportsMultiLineEditingNavigationAndMerging()
    {
        var scriptsPath = TestPaths.FindScriptsPath();
        LuaFSBinder.ClearMountedVFS();
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsPath));
        try
        {
            using var lua = new LuaState();
            var res = lua.Global.DoString("""
                local UI = require("lib.LunarUI")
                local draw = {
                    fill = function() end,
                    border = function() end,
                    text = function() end,
                    measure = function(s, sz) return #tostring(s or "") * ((sz or 14) * 0.6) end,
                    clip = function() end,
                    unclip = function() end,
                }
                local ctx = UI.Context({ renderer = draw })
                local root = UI.Panel({ style = { width = 400, height = 300 } })
                local ed = root:TextArea({ text = "abc" })

                local vp = { x = 0, y = 0, width = 400, height = 300 }
                ctx:SetFocus(ed)
                -- Type text, press Enter, press Tab, type line 2
                ctx:Frame({ root }, vp, { text = "def", keys = { "Enter", "Tab" } })
                ctx:Frame({ root }, vp, { text = "xy" })
                local afterType = ed:GetText()

                -- Navigate Home on line 2 and Backspace to merge back onto line 1
                ctx:Frame({ root }, vp, { keys = { "Home", "Backspace" } })
                local afterMerge = ed:GetText()

                -- Verify multi-line SetText + Delete merge
                ed:SetText("line1\nline2")
                ed.row = 1; ed.col = 5
                ctx:Frame({ root }, vp, { keys = { "Delete" } })
                local afterDeleteMerge = ed:GetText()

                return ed.capturesTextInput == true, afterType, afterMerge, afterDeleteMerge
            """);

            Assert.IsTrue(res.Tuple[0].Boolean);
            Assert.AreEqual("abcdef\n  xy", res.Tuple[1].String);
            Assert.AreEqual("abcdef  xy", res.Tuple[2].String);
            Assert.AreEqual("line1line2", res.Tuple[3].String);
        }
        finally
        {
            LuaFSBinder.ClearMountedVFS();
        }
    }

    [TestMethod]
    public void CooperativePreemption_QueuesIncomingIOCallbacksWithoutClobberingYieldedExecution()
    {
        using var lua = new LuaState();
        var content = new WorldContentRegistry();
        content.RegisterPrefab(new PrefabDefinition
        {
            Id = "pb_coop",
            Name = "Coop Programmable Block",
            Kind = "entity",
            Io = new PrefabIOSpec
            {
                Inputs = new Dictionary<string, PrefabIOPortSpec> { ["in1"] = new() { Type = "number", Default = 0 } },
                Outputs = new Dictionary<string, PrefabIOPortSpec> { ["out1"] = new() { Type = "number", Default = 0 } },
            },
        }, lua);

        var access = new AccessManager();
        var entities = new EntityManager(content, access, null, lua);
        using var io = new IONetworkManager(entities, access, lua);
        using var sandboxes = new SandboxManager(entities, io);

        var src = entities.Spawn("pb_coop", new Vector3(0, 0, 0));
        var dst = entities.Spawn("pb_coop", new Vector3(2, 0, 0));
        Assert.IsTrue(io.TryConnect(src.EntityId, "out1", dst.EntityId, "in1", out _, out _));

        var coopBudget = new SandboxBudget(
            InstructionsPerSlice: 250,
            MaxInstructionsPerCall: 50_000,
            MaxSliceMilliseconds: 50,
            CooperativePreemption: true);

        var vm = sandboxes.Create("coop_io_vm", coopBudget, dst.EntityId);
        vm.AttachEntityIO(io, dst);

        // Start a long-running top-level loop that yields across slices, while defining on_input first
        var loaded = vm.Load("""
            function on_input(port, val)
                memory.set("received_input", val)
            end

            local sum = 0
            for i = 1, 800 do
                sum = sum + i
            end
            memory.set("loop_sum", sum)
        """);

        Assert.IsTrue(loaded.Ok, loaded.ErrorMessage);
        Assert.IsTrue(loaded.Yielded, "Expected cooperative script to yield mid-loop.");
        Assert.AreEqual(SandboxStatus.Yielded, vm.Status);

        // Deliver an IO signal while the sandbox is Yielded — must queue instead of aborting the yielded loop
        Assert.IsTrue(io.SetOutput(src.EntityId, "out1", IOValue.FromNumber(77)));
        io.StepTick();
        Assert.AreEqual(SandboxStatus.Yielded, vm.Status);
        Assert.AreEqual(1, vm.PendingCallCount, "Incoming IO callback should be queued while cooperative execution is yielded.");

        int ticks = 0;
        while ((vm.Status == SandboxStatus.Yielded || vm.PendingCallCount > 0) && ticks < 200)
        {
            sandboxes.TickAll();
            ticks++;
        }

        Assert.AreEqual(SandboxStatus.Idle, vm.Status, $"Sandbox should finish both yielded work and queued callback (err={vm.LastError}).");
        Assert.AreEqual(0, vm.PendingCallCount);
        Assert.AreEqual(320400.0, vm.GetMemoryValue("loop_sum").NumberValue, 1e-6, "Yielded loop must complete without being clobbered.");
        Assert.AreEqual(77.0, vm.GetMemoryValue("received_input").NumberValue, 1e-6, "Queued IO callback must drain once yielded loop finishes.");
    }

    [TestMethod]
    public void LunarUITextArea_ManualWheelScrollPersistsAcrossFocusedFramesUntilCursorAction()
    {
        var scriptsPath = TestPaths.FindScriptsPath();
        LuaFSBinder.ClearMountedVFS();
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsPath));
        try
        {
            using var lua = new LuaState();
            var res = lua.Global.DoString("""
                local UI = require("lib.LunarUI")
                local draw = {
                    fill = function() end,
                    border = function() end,
                    text = function() end,
                    measure = function(s, sz) return #tostring(s or "") * ((sz or 14) * 0.6) end,
                    clip = function() end,
                    unclip = function() end,
                }
                local ctx = UI.Context({ renderer = draw })
                local root = UI.Panel({ style = { width = 300, height = 120 } })
                local lines = {}
                for i = 1, 40 do lines[i] = "line " .. i end
                local ed = root:TextArea({ text = table.concat(lines, "\n"), style = { width = 280, height = 100 } })

                local vp = { x = 0, y = 0, width = 300, height = 120 }
                ctx:SetFocus(ed)
                ed.row = 1; ed.col = 0
                -- Initial frame lays out bounds
                ctx:Frame({ root }, vp, {})
                local scrollStart = ed.scroll

                -- Manual wheel scroll down while focused (cursor still on line 1)
                ctx:Frame({ root }, vp, { x = 50, y = 50, wheel = -2 })
                local scrollAfterWheel = ed.scroll

                -- Subsequent focused redraw must keep manual scroll instead of snapping back to row 1
                ctx:Frame({ root }, vp, {})
                local scrollAfterIdleFrame = ed.scroll

                -- Moving the cursor should reveal the caret again (snap back near row 1)
                ctx:Frame({ root }, vp, { keys = { "Right" } })
                local scrollAfterKey = ed.scroll

                return scrollStart, scrollAfterWheel, scrollAfterIdleFrame, scrollAfterKey
            """);

            Assert.AreEqual(0.0, res.Tuple[0].Number, 1e-6);
            Assert.IsGreaterThan(0.0, res.Tuple[1].Number, "Mouse wheel down must advance TextArea scroll.");
            Assert.AreEqual(res.Tuple[1].Number, res.Tuple[2].Number, 1e-6, "Focused redraw must not snap manual wheel scroll back to caret.");
            Assert.AreEqual(0.0, res.Tuple[3].Number, 1e-6, "Cursor navigation should reveal the caret again.");
        }
        finally
        {
            LuaFSBinder.ClearMountedVFS();
        }
    }

    [TestMethod]
    public void MemorySet_RejectsSharedReferenceDagBombBeforeExpanding()
    {
        var budget = new SandboxBudget(
            MaxMemoryEntries: 8,
            MaxMemoryValueBytes: 2048);

        using var vm = new RestrictedLuaInstance("dag_bomb_test", budget);

        var sw = Stopwatch.StartNew();
        var res = vm.Load("""
            local t = {}
            for i = 1, 16 do
                t = { t, t, t, t }
            end
            memory.set("x", t)
        """);
        sw.Stop();

        Assert.IsFalse(res.Ok, "Shared-reference DAG bomb must be rejected by IOValue conversion budget.");
        Assert.AreEqual(SandboxStatus.Error, vm.Status);
        StringAssert.Contains(res.ErrorMessage!, "budget");
        Assert.IsLessThan(500L, sw.ElapsedMilliseconds, "DAG bomb must abort immediately without exponential expansion.");
    }
}
