using System.Diagnostics;
using LunarRay.Core;
using LunarRay.Core.Networking;
using LunarRay.FileSystem;
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Editor.Tests;

/// <summary>
/// Regression coverage for PR #25 review findings about queued movement input: edges belong to
/// their dequeued command, expired inputs are retired, and before_step hooks observe the selected
/// step's aim and held input together.
/// </summary>
[TestClass]
public sealed class ServerMovementInputLifecycleTests
{
    private const float StepDt = 1f / 60f;

    private sealed class Client : IDisposable
    {
        public required MultiplayerClientSession Session { get; init; }
        public required LoopbackPeer Peer { get; init; }
        public required long PeerId { get; init; }

        public void Dispose()
        {
            Session.Dispose();
            Peer.Dispose();
        }
    }

    private sealed class Fixture : IDisposable
    {
        public readonly string Data = Path.Combine(Path.GetTempPath(), "lunarray_input_lifecycle_" + Guid.NewGuid().ToString("N"));
        public readonly LoopbackNetwork Network = new();
        public readonly ServerWorldHost Host;
        public readonly EngineSettings Settings;

        public Fixture(Func<EngineSettings, EngineSettings>? customize = null)
        {
            LuaMainThread.MarkMainThread();
            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", TestLua.AssetsRoot));
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", TestLua.ScriptsRoot));

            var settings = EngineSettings.Default with
            {
                RenderDistance = 1,
                ChunkLoadsPerTick = 64,
                ChunkBackgroundSchedulesPerTick = 64,
                ChunkGpuUploadsPerTick = 64,
                AutosaveIntervalSeconds = 0,
                SaveOnExit = false,
                MovementTickHz = 60,
            };
            Settings = customize?.Invoke(settings) ?? settings;

            Host = ServerWorldHost.Create(
                Network.Server,
                Settings,
                Data,
                worldId: "input_lifecycle_" + Guid.NewGuid().ToString("N"),
                seedOverride: 4242,
                newWorld: true,
                isDedicated: true);
        }

        public Client Connect(string name)
        {
            var identity = PlayerIdentity.CreateEphemeral();
            var peer = Network.ConnectClient();
            long peerId = peer.LocalPeerId;
            var session = new MultiplayerClientSession(peer, identity: identity);

            var joinTask = session.JoinAsync(name);
            var watch = Stopwatch.StartNew();
            while (!joinTask.IsCompleted && watch.ElapsedMilliseconds < 10000)
            {
                Pump();
                session.Pump();
                Thread.Sleep(1);
            }
            Assert.IsTrue(joinTask.IsCompleted, "Join handshake timed out.");
            _ = joinTask.GetAwaiter().GetResult();

            session.SendClientReady();
            watch.Restart();
            while (!Host.IsPlayerChunkLoaded(peerId) && watch.ElapsedMilliseconds < 10000)
            {
                Pump();
                session.Pump();
                Thread.Sleep(1);
            }
            Assert.IsTrue(Host.IsPlayerChunkLoaded(peerId), "Player collision chunks did not load.");

            return new Client { Session = session, Peer = peer, PeerId = peerId };
        }

        public void Pump()
        {
            Network.PumpAll();
            Host.Tick(0.016f);
        }

        public void Dispose()
        {
            Host.Dispose();
            Network.Dispose();
            try { if (Directory.Exists(Data)) Directory.Delete(Data, true); } catch { }
        }
    }

    private static string WriteController(string fileName, string source)
    {
        string scriptsDir = Path.Combine(Path.GetTempPath(), "lunarray_scripts_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(scriptsDir, "Core"));
        File.WriteAllText(Path.Combine(scriptsDir, "Core", fileName), source);
        return scriptsDir;
    }

    private static void RestorePackageScripts(string scriptsDir)
    {
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", TestLua.ScriptsRoot));
        try { Directory.Delete(scriptsDir, true); } catch { }
    }

    private const string EdgeProbeController = """
        local jumpEdgeForward = -1.0
        local flyEdgeCount = 0

        function on_init(player)
            jumpEdgeForward = -1.0
            flyEdgeCount = 0
            player.vy = 0.0
        end

        function on_update(player, input, dt)
            if input.jump_pressed then
                jumpEdgeForward = input.forward
            end
            if input.fly_toggle_pressed then
                flyEdgeCount = flyEdgeCount + 1
            end
            player.vy = 0.0
            player:move_and_slide(dt, player.step_height)
        end

        function on_capture_state(player)
            return { jumpEdgeForward = jumpEdgeForward, flyEdgeCount = flyEdgeCount }
        end

        function on_restore_state(player, snapshot)
        end
        """;

    private const string ForwardProbeController = """
        local moves = 0

        function on_init(player)
            moves = 0
            player.mode_label = "0"
            player.vy = 0.0
        end

        function on_update(player, input, dt)
            if input.forward > 0 then
                moves = moves + 1
            end
            player.mode_label = tostring(moves)
            player.vy = 0.0
            player:move_and_slide(dt, player.step_height)
        end
        """;

    private const string NoOpController = """
        function on_init(player) end
        function on_update(player, input, dt) end
        """;

    private static int ParseLabel(PlayerNode player)
        => int.TryParse(player.ModeLabel, out int value) ? value : -1;

    [TestMethod]
    public void BurstEdges_AreConsumedByTheirOwnQueuedCommands()
    {
        string scriptsDir = WriteController("EdgeProbe.lua", EdgeProbeController);
        try
        {
            using var fixture = new Fixture(settings => settings with
            {
                PlayerScript = "Core/EdgeProbe.lua",
                AllowClientFlight = true,
            });
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsDir));

            using var client = fixture.Connect("BurstEdges");
            var player = fixture.Host.Players[client.PeerId].Node;

            // Flush the movement accumulator so the next tick drains exactly the burst.
            fixture.Host.Tick(1f);

            client.Session.SendCommand(new PlayerInputCommand(
                1, 0.1f, 0f, 0f, 0f, Jump: false, Sprint: false, Crouch: false, Dt: StepDt));
            client.Session.SendCommand(new PlayerInputCommand(
                2, 0.2f, 0f, 0f, 0f, Jump: true, Sprint: false, Crouch: false, Dt: StepDt,
                JumpPressed: true, FlyTogglePressed: true));
            client.Session.SendCommand(new PlayerInputCommand(
                3, 0.3f, 0f, 0f, 0f, Jump: false, Sprint: false, Crouch: false, Dt: StepDt));
            client.Session.SendCommand(new PlayerInputCommand(
                4, 0.4f, 0f, 0f, 0f, Jump: false, Sprint: false, Crouch: false, Dt: StepDt,
                JumpPressed: false, FlyTogglePressed: true));
            fixture.Network.PumpAll();

            fixture.Host.Tick(StepDt * 4.5f);

            var state = player.CaptureControllerState();
            Assert.IsNotNull(state, "The edge probe controller must expose its edge state.");
            Assert.AreEqual(0.2f, (float)state.Get("jumpEdgeForward").Number, 0.001f,
                "The jump edge must be consumed by the second command, not an earlier dequeued command.");
            Assert.AreEqual(2, (int)state.Get("flyEdgeCount").Number,
                "Two queued flight toggles must remain two distinct edges.");
        }
        finally
        {
            RestorePackageScripts(scriptsDir);
        }
    }

    [TestMethod]
    public void BlockedStep_PreservesQueuedEdgesUntilTheCommandRuns()
    {
        string scriptsDir = WriteController("EdgeProbe.lua", EdgeProbeController);
        try
        {
            using var fixture = new Fixture(settings => settings with
            {
                PlayerScript = "Core/EdgeProbe.lua",
                AllowClientFlight = true,
            });
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsDir));

            using var client = fixture.Connect("BlockedEdge");
            var player = fixture.Host.Players[client.PeerId].Node;
            fixture.Host.Tick(1f);

            float originalRadius = player.Radius;
            player.Radius = 64f;
            Assert.IsFalse(fixture.Host.IsPlayerChunkLoaded(client.PeerId),
                "The oversized collider must make the next step collision-blocked.");

            client.Session.SendInput(0.7f, 0f, 0f, 0f, jump: true, sprint: false, crouch: false, dt: StepDt,
                jumpPressed: true);
            fixture.Network.PumpAll();

            // Blocked: the command must not be dequeued and its jump edge must not be cleared.
            fixture.Host.Tick(StepDt);
            player.Radius = originalRadius;
            fixture.Host.Tick(StepDt * 2f);

            var state = player.CaptureControllerState();
            Assert.IsNotNull(state, "The edge probe controller must expose its edge state.");
            Assert.AreEqual(0.7f, (float)state.Get("jumpEdgeForward").Number, 0.001f,
                "A blocked step must preserve the queued command's jump edge until it is consumed.");
            Assert.AreEqual(1u, fixture.Host.Players[client.PeerId].LastProcessedSequence,
                "The command should be acknowledged only after it actually runs.");
        }
        finally
        {
            RestorePackageScripts(scriptsDir);
        }
    }

    [TestMethod]
    public void CancelledBeforeStep_KeepsTheCommandAndItsEdge()
    {
        string scriptsDir = WriteController("EdgeProbe.lua", EdgeProbeController);
        try
        {
            using var fixture = new Fixture(settings => settings with { PlayerScript = "Core/EdgeProbe.lua" });
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsDir));

            using var client = fixture.Connect("CancelledStep");
            var player = fixture.Host.Players[client.PeerId].Node;
            fixture.Host.Tick(1f);

            fixture.Host.Lua.Execute("""
                local cancelled = false
                Server.On("player.before_step", function(evt)
                    if not cancelled then
                        cancelled = true
                        evt.cancel = true
                    end
                end)
                """);

            client.Session.SendInput(0.6f, 0f, MathF.PI / 2f, 0f, jump: true, sprint: false, crouch: false,
                dt: StepDt, jumpPressed: true);
            fixture.Network.PumpAll();

            // First step is cancelled; the command must remain queued and run on a later step.
            fixture.Host.Tick(StepDt * 1.5f);
            fixture.Host.Tick(StepDt * 1.5f);

            var state = player.CaptureControllerState();
            Assert.IsNotNull(state, "The edge probe controller must expose its edge state.");
            Assert.AreEqual(0.6f, (float)state.Get("jumpEdgeForward").Number, 0.001f,
                "Cancelling before_step must not drop the queued command's jump edge.");
            Assert.AreEqual(1u, fixture.Host.Players[client.PeerId].LastProcessedSequence,
                "The command should be acknowledged only when a non-cancelled step consumes it.");
            Assert.AreEqual(MathF.PI / 2f, player.Yaw, 0.001f,
                "The selected command's aim should apply once the step is allowed to run.");
        }
        finally
        {
            RestorePackageScripts(scriptsDir);
        }
    }

    [TestMethod]
    public void ExpiredQueuedInput_IsRetiredWhileCollisionIsBlocked()
    {
        string scriptsDir = WriteController("ForwardProbe.lua", ForwardProbeController);
        try
        {
            using var fixture = new Fixture(settings => settings with { PlayerScript = "Core/ForwardProbe.lua" });
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsDir));

            using var client = fixture.Connect("ExpiredInput");
            var session = fixture.Host.Players[client.PeerId];
            var player = session.Node;
            fixture.Host.Tick(1f);

            float originalRadius = player.Radius;
            player.Radius = 64f;
            Assert.IsFalse(fixture.Host.IsPlayerChunkLoaded(client.PeerId),
                "The oversized collider must make movement steps collision-blocked.");

            client.Session.SendInput(1f, 0f, 0f, 0f, jump: false, sprint: false, crouch: false, dt: StepDt);
            client.Session.SendInput(1f, 0f, 0f, 0f, jump: false, sprint: false, crouch: false, dt: StepDt);
            client.Session.SendInput(1f, 0f, 0f, 0f, jump: false, sprint: false, crouch: false, dt: StepDt);
            fixture.Network.PumpAll();

            // Deliver the burst, then advance beyond the stale-input window while blocked.
            fixture.Host.Tick(StepDt);
            fixture.Host.Tick(0.4f);

            Assert.AreEqual(session.LastAckedSequence, session.LastProcessedSequence,
                "Expired commands must be retired in the acknowledgement watermark.");
            Assert.IsGreaterThanOrEqualTo(3, session.DroppedInputCount,
                "All three expired commands should be discarded.");

            player.Radius = originalRadius;
            fixture.Host.Tick(StepDt * 3f);

            Assert.AreEqual(0, ParseLabel(player),
                "Expired inputs must not resume moving the player after collision unblocks.");
        }
        finally
        {
            RestorePackageScripts(scriptsDir);
        }
    }

    [TestMethod]
    public void NewlyReceivedInput_RemainsFreshDuringLongCatchupTick()
    {
        string scriptsDir = WriteController("NoOp.lua", NoOpController);
        try
        {
            using var fixture = new Fixture(settings => settings with { PlayerScript = "Core/NoOp.lua" });
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsDir));
            using var client = fixture.Connect("CatchupInput");
            fixture.Host.Lua.Execute("""
                probe = {}
                Server.On("player.before_step", function(evt)
                    probe[#probe + 1] = evt.player:GetInput().forward
                end)
                """);
            client.Session.SendInput(0.75f, 0f, 0f, 0f, false, false, false, StepDt);
            fixture.Host.Tick(0.4f);
            var probe = fixture.Host.Lua.Execute("return probe").Table;
            Assert.IsNotNull(probe);
            Assert.IsGreaterThan(1, probe.Length);
            for (int i = 1; i <= probe.Length; i++)
                Assert.AreEqual(0.75, probe.Get(i).Number, 0.001);
        }
        finally { RestorePackageScripts(scriptsDir); }
    }

    [TestMethod]
    public void BeforeStep_SeesSelectedCommandsAimAndHeldInput()
    {
        string scriptsDir = WriteController("NoOp.lua", NoOpController);
        try
        {
            using var fixture = new Fixture(settings => settings with { PlayerScript = "Core/NoOp.lua" });
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsDir));

            using var client = fixture.Connect("HookAim");
            var player = fixture.Host.Players[client.PeerId].Node;

            // Flush without a handler so it does not record uninteresting idle steps.
            fixture.Host.Tick(1f);

            fixture.Host.Lua.Execute("""
                probe = {}
                Server.On("player.before_step", function(evt)
                    local look = evt.player:GetLookDirection()
                    local input = evt.player:GetInput()
                    probe[#probe + 1] = {
                        lookX = look.x,
                        lookY = look.y,
                        lookZ = look.z,
                        forward = input.forward,
                        jump = input.jump,
                        vx = look.x * 2.0,
                        vz = look.z * 2.0,
                    }
                    evt.overrideVelocity = true
                    evt.vx = look.x * 2.0
                    evt.vy = 0.0
                    evt.vz = look.z * 2.0
                end)
                """);

            // Both commands land before the tick; the hook must see each step's own aim and input.
            client.Session.SendInput(0.75f, 0f, 0f, 0f, jump: true, sprint: false, crouch: false, dt: StepDt);
            client.Session.SendInput(0.25f, 0f, MathF.PI / 2f, 0f, jump: false, sprint: false, crouch: false, dt: StepDt);
            fixture.Network.PumpAll();
            fixture.Host.Tick(StepDt * 2.5f);

            var probe = fixture.Host.Lua.Execute("return probe").Table;
            Assert.IsNotNull(probe, "The before_step hook should have recorded at least one step.");
            var first = probe.Get(1).Table;
            var second = probe.Get(2).Table;
            Assert.IsNotNull(first);
            Assert.IsNotNull(second);

            Assert.AreEqual(0.75f, (float)first.Get("forward").Number, 0.001f,
                "The first hook must see the first command's held input, not the newest command.");
            Assert.IsTrue(first.Get("jump").Boolean, "The first hook must see the first command's jump state.");
            Assert.AreEqual(1f, (float)first.Get("lookX").Number, 0.01f,
                "The first hook must see the first command's aim (yaw 0).");
            Assert.AreEqual(0f, (float)first.Get("lookZ").Number, 0.01f);
            Assert.AreEqual(2f, (float)first.Get("vx").Number, 0.01f,
                "An override derived from the hook's look direction must use the selected aim.");
            Assert.AreEqual(0f, (float)first.Get("vz").Number, 0.01f);

            Assert.AreEqual(0.25f, (float)second.Get("forward").Number, 0.001f,
                "The second hook must see the second command's held input.");
            Assert.IsFalse(second.Get("jump").Boolean);
            Assert.AreEqual(0f, (float)second.Get("lookX").Number, 0.01f,
                "The second hook must see the second command's turned aim (yaw pi/2).");
            Assert.AreEqual(1f, (float)second.Get("lookZ").Number, 0.01f);
            Assert.AreEqual(0f, (float)second.Get("vx").Number, 0.01f);
            Assert.AreEqual(2f, (float)second.Get("vz").Number, 0.01f);

            Assert.IsGreaterThan(1f, MathF.Abs(player.Velocity.Z),
                "The authoritative override should follow the selected command's turned look direction.");
            Assert.IsLessThan(1f, MathF.Abs(player.Velocity.X));
        }
        finally
        {
            RestorePackageScripts(scriptsDir);
        }
    }

    [TestMethod]
    public void OversizedEdgeArrays_AreRejectedBeforeSessionStateChanges()
    {
        string scriptsDir = WriteController("NoOp.lua", NoOpController);
        try
        {
            using var fixture = new Fixture(settings => settings with { PlayerScript = "Core/NoOp.lua" });
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsDir));
            using var client = fixture.Connect("OversizedEdges");

            // 65 entries in each array exceeds the server's 64-entry per-input edge limit.
            uint[] jumpIds = Enumerable.Range(1, 65).Select(i => (uint)i).ToArray();
            uint[] flyIds = Enumerable.Range(1, 65).Select(i => (uint)i).ToArray();
            client.Session.SendCommand(new PlayerInputCommand(
                65, 0f, 0f, 0f, 0f, Jump: false, Sprint: false, Crouch: false, Dt: StepDt,
                JumpEdgeIds: jumpIds, FlyToggleEdgeIds: flyIds));
            fixture.Network.PumpAll();

            var session = fixture.Host.Players[client.PeerId];
            Assert.AreEqual(0u, session.LastAckedSequence,
                "An oversized input command must not advance the acknowledgement watermark.");
            Assert.IsNull(session.ReceivedLatestInput,
                "An oversized input command must not become the session's latest input.");
            Assert.AreEqual(0, session.InputQueue.Count,
                "An oversized input command must not be queued.");
            Assert.AreEqual(0, session.PendingEdges.Count,
                "No edge from an oversized input command may be queued for simulation.");
            Assert.AreEqual(0, session.SeenJumpEdgeIds.Count,
                "No jump edge from an oversized input command may be marked as seen.");
            Assert.AreEqual(0, session.SeenFlyEdgeIds.Count,
                "No fly-toggle edge from an oversized input command may be marked as seen.");
        }
        finally { RestorePackageScripts(scriptsDir); }
    }

    [TestMethod]
    public void LargestLegitimateEdgeBatch_IsAcceptedAndNotRetainedOnQueuedCommand()
    {
        string scriptsDir = WriteController("NoOp.lua", NoOpController);
        try
        {
            using var fixture = new Fixture(settings => settings with
            {
                PlayerScript = "Core/NoOp.lua",
                AllowClientFlight = true,
            });
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsDir));
            using var client = fixture.Connect("MaxEdgeBatch");

            // Exactly the server's per-input limit in both arrays must still be accepted.
            uint[] jumpIds = Enumerable.Range(1, 64).Select(i => (uint)i).ToArray();
            uint[] flyIds = Enumerable.Range(1, 64).Select(i => (uint)i).ToArray();
            client.Session.SendCommand(new PlayerInputCommand(
                64, 0f, 0f, 0f, 0f, Jump: false, Sprint: false, Crouch: false, Dt: StepDt,
                JumpEdgeIds: jumpIds, FlyToggleEdgeIds: flyIds));
            fixture.Network.PumpAll();

            var session = fixture.Host.Players[client.PeerId];
            Assert.AreEqual(64u, session.LastAckedSequence,
                "A command carrying the maximum legitimate edge batch must be accepted.");
            Assert.AreEqual(128, session.PendingEdges.Count,
                "All 64 jump and 64 fly-toggle edges must be queued for simulation.");
            Assert.AreEqual(64, session.SeenJumpEdgeIds.Count);
            Assert.AreEqual(64, session.SeenFlyEdgeIds.Count);
            Assert.IsNotNull(session.ReceivedLatestInput);
            Assert.IsNull(session.ReceivedLatestInput!.JumpEdgeIds,
                "The queued command must not retain the wire jump-edge array once edges are extracted.");
            Assert.IsNull(session.ReceivedLatestInput!.FlyToggleEdgeIds,
                "The queued command must not retain the wire fly-toggle-edge array once edges are extracted.");
        }
        finally { RestorePackageScripts(scriptsDir); }
    }
}
