using System.Diagnostics;
using System.Numerics;
using LunarRay.Core;
using LunarRay.Core.Networking;
using LunarRay.FileSystem;
using LunarRay.Lua;

namespace LunarRay.Editor.Tests;

/// <summary>
/// Regression coverage for PR #25 finding 4900144090: one-shot movement edges must survive
/// Sequenced input loss, be retransmitted until acknowledged, and apply exactly once.
/// </summary>
[TestClass]
public sealed class NetworkEdgeReliabilityTests
{
    private const float StepDt = 1f / 60f;

    private sealed class DropTransport : INetTransport
    {
        private readonly INetTransport _inner;

        public DropTransport(INetTransport inner) => _inner = inner;

        public bool DropNextInput { get; set; }

        public bool IsAvailable => _inner.IsAvailable;
        public bool IsServer => _inner.IsServer;
        public bool IsClient => _inner.IsClient;
        public long LocalPeerId => _inner.LocalPeerId;
        public long ServerPeerId => _inner.ServerPeerId;
        public long EverybodyPeerId => _inner.EverybodyPeerId;
        public IReadOnlyCollection<long> ConnectedPeers => _inner.ConnectedPeers;

        public Func<long, string, string, bool>? IncomingPeerFilter
        {
            get => _inner.IncomingPeerFilter;
            set => _inner.IncomingPeerFilter = value;
        }

        public event Action<long>? OnPeerConnected
        {
            add => _inner.OnPeerConnected += value;
            remove => _inner.OnPeerConnected -= value;
        }

        public event Action<long>? OnPeerDisconnected
        {
            add => _inner.OnPeerDisconnected += value;
            remove => _inner.OnPeerDisconnected -= value;
        }

        public IDisposable Subscribe(string channel, string eventName, bool responds,
            Func<NetMessage, byte[], byte[]> handler)
            => _inner.Subscribe(channel, eventName, responds, handler);

        public void Send(long targetPeerId, string channel, string eventName, byte[] payload,
            NetDelivery delivery = NetDelivery.ReliableOrdered)
        {
            if (DropNextInput
                && string.Equals(channel, ServerWorldHost.SessionChannelName, StringComparison.Ordinal)
                && string.Equals(eventName, "input", StringComparison.Ordinal))
            {
                DropNextInput = false;
                return;
            }
            _inner.Send(targetPeerId, channel, eventName, payload, delivery);
        }

        public Task<byte[]> RequestAsync(long targetPeerId, string channel, string eventName, byte[] payload,
            TimeSpan timeout, CancellationToken cancellationToken = default)
            => _inner.RequestAsync(targetPeerId, channel, eventName, payload, timeout, cancellationToken);

        public void PollEvents() => _inner.PollEvents();

        public void DisconnectPeer(long peerId, string? reason = null) => _inner.DisconnectPeer(peerId, reason);

        public void Dispose() => _inner.Dispose();
    }

    private sealed class Client : IDisposable
    {
        public required MultiplayerClientSession Session { get; init; }
        public required DropTransport Transport { get; init; }
        public required long PeerId { get; init; }

        public void Dispose()
        {
            Session.Dispose();
            Transport.Dispose();
        }
    }

    private sealed class Fixture : IDisposable
    {
        public readonly string Data = Path.Combine(Path.GetTempPath(), "lunarray_edges_" + Guid.NewGuid().ToString("N"));
        public readonly LoopbackNetwork Network = new();
        public readonly ServerWorldHost Host;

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
            settings = customize?.Invoke(settings) ?? settings;

            Host = ServerWorldHost.Create(
                Network.Server,
                settings,
                Data,
                worldId: "edges_" + Guid.NewGuid().ToString("N"),
                seedOverride: 4242,
                newWorld: true,
                isDedicated: true);
        }

        public Client Connect(string name)
        {
            var transport = new DropTransport(Network.ConnectClient());
            var session = new MultiplayerClientSession(transport);
            long peerId = transport.LocalPeerId;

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

            return new Client { Session = session, Transport = transport, PeerId = peerId };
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

    private const string NoOpController = """
        function on_init(player) end
        function on_update(player, input, dt) end
        """;

    [TestMethod]
    public void PredictionCommand_ServerAppliesMouseAndControllerAimOnce()
    {
        const string controller = """
            function on_init(player) end
            function on_update(player, input, dt)
                if input.captured then
                    player.yaw = player.yaw + input.mouse_dx * input.mouse_sensitivity
                    player.pitch = player.pitch - input.mouse_dy * input.mouse_sensitivity
                end
                player.yaw = player.yaw + 0.25
                player.pitch = player.pitch + 0.05
            end
            """;
        AssertAimParity(controller, checkHeldStep: true);
    }

    [TestMethod]
    public void PredictionCommand_ServerMatchesControllerThatIgnoresMouse()
    {
        const string controller = """
            function on_update(player, input, dt) end
            """;
        AssertAimParity(controller);
    }

    [TestMethod]
    public void PredictionCommand_ServerMatchesDefaultController()
    {
        string controller = File.ReadAllText(Path.Combine(TestLua.ScriptsRoot, "Core", "Player.lua"));
        AssertAimParity(controller, invertY: true);
    }

    [TestMethod]
    public void PredictionCommand_ServerMatchesCustomMouseInterpretation()
    {
        const string controller = """
            function on_update(player, input, dt)
                if input.captured then
                    player.yaw = player.yaw + input.mouse_dx * input.mouse_dx * input.mouse_sensitivity
                    if input.invert_y then
                        player.pitch = player.pitch + input.mouse_dy * input.mouse_sensitivity
                    end
                end
            end
            """;
        AssertAimParity(controller, invertY: true);
    }

    [TestMethod]
    public void ServerRejectsOutOfRangeLookInputBeforeAcceptingEdges()
    {
        using var fixture = new Fixture();
        using var client = fixture.Connect("InvalidLook");
        var session = fixture.Host.Players[client.PeerId];
        var invalid = new PlayerInputCommand(1, 0, 0, 0, 0, false, false, false, StepDt,
            JumpPressed: true, MouseDx: 32769, Captured: true);
        client.Session.SendCommand(invalid);
        fixture.Network.PumpAll();
        Assert.AreEqual(0u, session.LastAckedSequence);
        Assert.IsEmpty(session.PendingEdges);
        client.Session.SendCommand(invalid with { Sequence = 2, MouseDx = 0, MouseSensitivity = 0.021f });
        fixture.Network.PumpAll();
        Assert.AreEqual(0u, session.LastAckedSequence);
        Assert.IsEmpty(session.PendingEdges);
        client.Session.SendCommand(invalid with { Sequence = 3, MouseDx = 32768, MouseSensitivity = 0.02f });
        fixture.Network.PumpAll();
        Assert.AreEqual(3u, session.LastAckedSequence);
        Assert.HasCount(1, session.PendingEdges);
    }

    private static void AssertAimParity(string controller, bool checkHeldStep = false, bool invertY = false)
    {
        string scriptsDir = WriteController("Aim.lua", controller);
        try
        {
            using var fixture = new Fixture(settings => settings with { PlayerScript = "Core/Aim.lua" });
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsDir));
            using var client = fixture.Connect("Aim");
            var serverPlayer = fixture.Host.Players[client.PeerId].Node;
            using var lua = new LuaState();
            var predicted = new PlayerNode("PredictedAim") { Yaw = 0.4f, Pitch = -0.2f };
            Assert.IsTrue(predicted.BindLuaSource(lua, controller, "Aim.lua"));
            serverPlayer.Yaw = predicted.Yaw;
            serverPlayer.Pitch = predicted.Pitch;
            var predictor = new LocalPlayerPrediction(predicted, StepDt);
            predictor.Advance(StepDt, new PlayerInputSnapshot
            {
                captured = true, mouse_dx = 20f, mouse_dy = 10f, mouse_sensitivity = 0.01f,
                invert_y = invertY
            }, client.Session.SendCommand);
            fixture.Network.PumpAll();
            fixture.Host.Tick(StepDt);
            Assert.AreEqual(predicted.Yaw, serverPlayer.Yaw, 0.0001f);
            Assert.AreEqual(predicted.Pitch, serverPlayer.Pitch, 0.0001f);
            if (checkHeldStep)
            {
                float yaw = serverPlayer.Yaw;
                float pitch = serverPlayer.Pitch;
                fixture.Host.Tick(StepDt);
                Assert.AreEqual(yaw + 0.25f, serverPlayer.Yaw, 0.0001f,
                    "A held command must not reset aim or repeat its mouse delta.");
                Assert.AreEqual(pitch + 0.05f, serverPlayer.Pitch, 0.0001f);
            }
        }
        finally
        {
            RestorePackageScripts(scriptsDir);
        }
    }

    private const string EdgeCountController = """
        local jumps = 0
        local fly = 0

        function on_init(player)
            jumps = 0
            fly = 0
            player.vy = 0.0
        end

        function on_update(player, input, dt)
            if input.jump_pressed then jumps = jumps + 1 end
            if input.fly_toggle_pressed then fly = fly + 1 end
            player.vy = 0.0
            player:move_and_slide(dt, player.step_height)
        end

        function on_capture_state(player)
            return { jumps = jumps, fly = fly }
        end

        function on_restore_state(player, snapshot)
        end
        """;

    [TestMethod]
    public void Prediction_RetainsUnackedEdgeWhenLaterSequenceIsAcked()
    {
        LuaMainThread.MarkMainThread();
        using var lua = new LuaState();
        var player = new PlayerNode("EdgePredictor");
        Assert.IsTrue(player.BindLuaSource(lua, NoOpController, "noop.lua"));

        var predictor = new LocalPlayerPrediction(player, StepDt);
        var sent = new List<PlayerInputCommand>();
        bool acknowledgeEdge = false;

        void Send(PlayerInputCommand command)
        {
            if (acknowledgeEdge)
                command.AcknowledgedJumpEdgeIds = new uint[] { 1u };
            sent.Add(command);
        }

        void Advance(PlayerInputSnapshot input) => predictor.Advance(StepDt, input, Send);

        Advance(new PlayerInputSnapshot { captured = true, jump_pressed = true });
        Assert.HasCount(1, sent);
        Assert.IsNotNull(sent[0].JumpEdgeIds);
        Assert.AreEqual(1u, sent[0].JumpEdgeIds![0]);

        Advance(new PlayerInputSnapshot());
        Assert.IsNotNull(sent[1].JumpEdgeIds, "The unacknowledged edge must be retransmitted.");
        Assert.AreEqual(1u, sent[1].JumpEdgeIds![0]);

        // A later held-input acknowledgement passes the edge's original sequence. It must not
        // erase the edge; only an explicit edge acknowledgement may do that.
        predictor.Reconcile(2u, 2u, player.Position, player.Velocity, player.Yaw, player.Pitch, movementFlags: 0);
        Advance(new PlayerInputSnapshot());
        Assert.IsNotNull(sent[2].JumpEdgeIds);
        Assert.AreEqual(1u, sent[2].JumpEdgeIds![0]);
        Assert.HasCount(1, predictor.PendingJumpEdgeIds);

        acknowledgeEdge = true;
        Advance(new PlayerInputSnapshot());
        Assert.IsNotNull(sent[3].AcknowledgedJumpEdgeIds);
        Assert.AreEqual(1u, sent[3].AcknowledgedJumpEdgeIds![0]);
        Assert.IsEmpty(predictor.PendingJumpEdgeIds);

        acknowledgeEdge = false;
        Advance(new PlayerInputSnapshot());
        Assert.IsNull(sent[4].JumpEdgeIds, "The edge must stop retransmitting once acknowledged.");
    }

    [TestMethod]
    public void DroppedFirstEdgePacket_IsRecoveredAndDeduplicated()
    {
        string scriptsDir = WriteController("EdgeCount.lua", EdgeCountController);
        try
        {
            using var fixture = new Fixture(settings => settings with
            {
                PlayerScript = "Core/EdgeCount.lua",
                AllowClientFlight = true,
            });
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsDir));

            using var client = fixture.Connect("DropFirstEdge");
            fixture.Host.Tick(1f);
            client.Session.Pump();

            client.Transport.DropNextInput = true;
            client.Session.SendCommand(new PlayerInputCommand(
                1, 0.5f, 0f, 0f, 0f, Jump: false, Sprint: false, Crouch: false, Dt: StepDt,
                JumpPressed: false, FlyTogglePressed: false,
                JumpEdgeIds: new uint[] { 1u }));
            client.Session.SendCommand(new PlayerInputCommand(
                2, 0.5f, 0f, 0f, 0f, Jump: false, Sprint: false, Crouch: false, Dt: StepDt,
                JumpPressed: false, FlyTogglePressed: false,
                JumpEdgeIds: new uint[] { 1u }));
            client.Session.SendCommand(new PlayerInputCommand(
                3, 0.5f, 0f, 0f, 0f, Jump: false, Sprint: false, Crouch: false, Dt: StepDt,
                JumpPressed: false, FlyTogglePressed: false,
                JumpEdgeIds: new uint[] { 1u }));

            fixture.Network.PumpAll();
            fixture.Host.Tick(StepDt * 2f);
            client.Session.Pump();

            var state = fixture.Host.Players[client.PeerId].Node.CaptureControllerState();
            Assert.IsNotNull(state);
            Assert.AreEqual(1, (int)state.Get("jumps").Number,
                "A redundant copy must deliver the lost jump exactly once.");

            // The server's explicit edge acknowledgement must reach the next outgoing command.
            var next = new PlayerInputCommand(
                4, 0f, 0f, 0f, 0f, Jump: false, Sprint: false, Crouch: false, Dt: StepDt);
            client.Session.SendCommand(next);
            Assert.IsNotNull(next.AcknowledgedJumpEdgeIds);
            Assert.AreEqual(1u, next.AcknowledgedJumpEdgeIds![0]);
        }
        finally
        {
            RestorePackageScripts(scriptsDir);
        }
    }

    [TestMethod]
    public void ExpiredInputCommand_DoesNotDropQueuedEdge()
    {
        string scriptsDir = WriteController("EdgeCount.lua", EdgeCountController);
        try
        {
            using var fixture = new Fixture(settings => settings with
            {
                PlayerScript = "Core/EdgeCount.lua",
                AllowClientFlight = true,
            });
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsDir));

            using var client = fixture.Connect("ExpiredEdge");
            var player = fixture.Host.Players[client.PeerId].Node;
            fixture.Host.Tick(1f);
            client.Session.Pump();

            float originalRadius = player.Radius;
            player.Radius = 64f;
            Assert.IsFalse(fixture.Host.IsPlayerChunkLoaded(client.PeerId),
                "The oversized collider must make movement steps collision-blocked.");

            client.Session.SendCommand(new PlayerInputCommand(
                1, 0.5f, 0f, 0f, 0f, Jump: false, Sprint: false, Crouch: false, Dt: StepDt,
                JumpPressed: false, FlyTogglePressed: false,
                JumpEdgeIds: new uint[] { 1u }));
            fixture.Network.PumpAll();
            fixture.Host.Tick(StepDt);
            fixture.Host.Tick(0.4f);

            Assert.IsGreaterThanOrEqualTo(1, fixture.Host.Players[client.PeerId].DroppedInputCount,
                "The edge-bearing input command should have expired.");

            player.Radius = originalRadius;
            fixture.Host.Tick(StepDt * 2f);
            client.Session.Pump();

            var state = player.CaptureControllerState();
            Assert.IsNotNull(state);
            Assert.AreEqual(1, (int)state.Get("jumps").Number,
                "A queued edge must still apply after its carrying input command expires.");
        }
        finally
        {
            RestorePackageScripts(scriptsDir);
        }
    }

    [TestMethod]
    public void TwoFlightTogglesBeforeAck_ApplyExactlyTwice()
    {
        string scriptsDir = WriteController("EdgeCount.lua", EdgeCountController);
        try
        {
            using var fixture = new Fixture(settings => settings with
            {
                PlayerScript = "Core/EdgeCount.lua",
                AllowClientFlight = true,
            });
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsDir));

            using var client = fixture.Connect("TwoToggles");
            fixture.Host.Tick(1f);
            client.Session.Pump();

            client.Session.SendCommand(new PlayerInputCommand(
                1, 0.5f, 0f, 0f, 0f, Jump: false, Sprint: false, Crouch: false, Dt: StepDt,
                JumpPressed: false, FlyTogglePressed: false,
                FlyToggleEdgeIds: new uint[] { 1u }));
            client.Session.SendCommand(new PlayerInputCommand(
                2, 0.5f, 0f, 0f, 0f, Jump: false, Sprint: false, Crouch: false, Dt: StepDt,
                JumpPressed: false, FlyTogglePressed: false,
                FlyToggleEdgeIds: new uint[] { 1u, 2u }));
            client.Session.SendCommand(new PlayerInputCommand(
                3, 0.5f, 0f, 0f, 0f, Jump: false, Sprint: false, Crouch: false, Dt: StepDt,
                JumpPressed: false, FlyTogglePressed: false,
                FlyToggleEdgeIds: new uint[] { 1u, 2u }));

            fixture.Network.PumpAll();
            fixture.Host.Tick(StepDt * 3f);
            client.Session.Pump();

            var state = fixture.Host.Players[client.PeerId].Node.CaptureControllerState();
            Assert.IsNotNull(state);
            Assert.AreEqual(2, (int)state.Get("fly").Number,
                "Two pending flight toggles must apply on separate steps, exactly twice.");
        }
        finally
        {
            RestorePackageScripts(scriptsDir);
        }
    }
}
