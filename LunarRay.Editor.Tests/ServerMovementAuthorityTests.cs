using System.Diagnostics;
using System.Numerics;
using LunarRay.Core;
using LunarRay.Core.Networking;
using LunarRay.FileSystem;
using LunarRay.Lua;

namespace LunarRay.Editor.Tests;

/// <summary>
/// Regression coverage for issue #22: the authoritative server must execute the same Lua movement
/// controller as the client, at a fixed step, instead of substituting a clamped native model.
/// </summary>
[TestClass]
public sealed class ServerMovementAuthorityTests
{
    private const float StepDt = 1f / 60f;

    private sealed class Fixture : IDisposable
    {
        public readonly string Data = Path.Combine(Path.GetTempPath(), "lunarray_movement_" + Guid.NewGuid().ToString("N"));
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
                worldId: "movement_authority_" + Guid.NewGuid().ToString("N"),
                seedOverride: 4242,
                newWorld: true,
                isDedicated: true);
        }

        public MultiplayerClientSession Connect(string name, out long peerId)
        {
            var identity = PlayerIdentity.CreateEphemeral();
            var peer = Network.ConnectClient();
            peerId = peer.LocalPeerId;
            var client = new MultiplayerClientSession(peer, identity: identity);
            var joinTask = client.JoinAsync(name);
            var watch = Stopwatch.StartNew();
            while (!joinTask.IsCompleted && watch.ElapsedMilliseconds < 10000)
            {
                Pump();
                client.Pump();
                Thread.Sleep(1);
            }
            Assert.IsTrue(joinTask.IsCompleted, "Join handshake timed out.");
            _ = joinTask.GetAwaiter().GetResult();

            client.SendClientReady();
            watch.Restart();
            while (!Host.IsPlayerChunkLoaded(peerId) && watch.ElapsedMilliseconds < 10000)
            {
                Pump();
                client.Pump();
                Thread.Sleep(1);
            }
            Assert.IsTrue(Host.IsPlayerChunkLoaded(peerId), "Player collision chunks did not load.");
            return client;
        }

        public void Pump()
        {
            Network.PumpAll();
            Host.Tick(0.016f);
        }

        public void Move(MultiplayerClientSession client, float forward, float right, bool jump = false, bool sprint = false, bool jumpPressed = false, float yaw = 0f)
        {
            // Fast test loops can outrun asynchronous chunk generation on slower CI hosts.
            // Wait for the same collision readiness gate used by the real server before sending
            // the next command, so the test continues exercising the controller across chunks.
            long peerId = client.LocalJoinInfo!.PeerId;
            var watch = Stopwatch.StartNew();
            while (!Host.IsPlayerChunkLoaded(peerId) && watch.ElapsedMilliseconds < 10000)
            {
                Pump();
                client.Pump();
                Thread.Sleep(1);
            }
            Assert.IsTrue(Host.IsPlayerChunkLoaded(peerId), "Player collision chunks did not load during movement.");
            client.SendInput(forward, right, yaw, 0f, jump, sprint, crouch: false, dt: StepDt, jumpPressed: jumpPressed);
            Network.PumpAll();
            Host.Tick(StepDt);
            client.Pump();
        }

        /// <summary>Sends one command and ticks past any fractional accumulator, so exactly that command is observed.</summary>
        public void MoveSettled(MultiplayerClientSession client, float forward, float right, bool jump = false, bool jumpPressed = false)
        {
            client.SendInput(forward, right, 0f, 0f, jump, sprint: false, crouch: false, dt: StepDt, jumpPressed: jumpPressed);
            Network.PumpAll();
            Host.Tick(StepDt * 2f);
            client.Pump();
        }

        public PlayerNode PlayerOf(long peerId) => Host.Players[peerId].Node;

        public void Dispose()
        {
            Host.Dispose();
            Network.Dispose();
            try { if (Directory.Exists(Data)) Directory.Delete(Data, true); } catch { }
        }
    }

    private static float HorizontalSpeed(PlayerNode player)
        => MathF.Sqrt((player.Velocity.X * player.Velocity.X) + (player.Velocity.Z * player.Velocity.Z));

    [TestMethod]
    public void NativeFallback_HeldJumpTriggersAfterLanding()
    {
        using var fixture = new Fixture();
        using var client = fixture.Connect("Fallback", out long peerId);
        var player = fixture.PlayerOf(peerId);
        player.ReleaseScript();
        Assert.IsFalse(player.HasScriptedMovement);
        for (int i = 0; i < 300 && !player.IsGrounded; i++)
            fixture.Move(client, 0f, 0f);
        Assert.IsTrue(player.IsGrounded, "Player did not settle on the ground.");

        fixture.Move(client, 0f, 0f, jump: true);
        Assert.IsTrue(player.Velocity.Y > 0f, "Held jump without a new edge should initiate a jump.");
        bool landed = false;
        for (int i = 0; i < 300; i++)
        {
            fixture.Move(client, 0f, 0f, jump: true);
            if (player.IsGrounded) landed = true;
            else if (landed && player.Velocity.Y > 0f) return;
        }
        Assert.Fail("Holding jump should trigger another jump after landing.");
    }

    [TestMethod]
    public void NativeFallback_ClientAndServerAgreeWhileCrouching()
    {
        using var fixture = new Fixture();
        using var client = fixture.Connect("FallbackMatch", out long peerId);
        var server = fixture.PlayerOf(peerId);
        server.ReleaseScript();
        fixture.Host.Tick(1f);
        var predicted = new PlayerNode("predicted");
        predicted.BindWorld(fixture.Host.Streamer, settings: fixture.Settings, loadController: false);
        predicted.ApplyAuthoritativeMovementState(server.Position, server.Velocity, server.Yaw, server.Pitch, MovementFlags(server));
        var input = new PlayerInputSnapshot { forward = 1f, crouch_down = true };
        for (int i = 0; i < 20; i++)
        {
            client.SendInput(1f, 0f, predicted.Yaw, predicted.Pitch, false, false, true, StepDt);
            fixture.Network.PumpAll();
            fixture.Host.Tick(StepDt);
            client.Pump();
            predicted.Step(input, StepDt);
            Assert.AreEqual(predicted.Velocity.X, server.Velocity.X, 0.001f);
            Assert.AreEqual(predicted.Position.X, server.Position.X, 0.001f);
        }
        Assert.AreEqual(fixture.Settings.WalkSpeed * 0.52f, HorizontalSpeed(server), 0.01f);
    }

    [TestMethod]
    public void ServerAndClientControllers_MatchForIdenticalStateInputsAndStep()
    {
        using var fixture = new Fixture();
        using var alice = fixture.Connect("Alice", out long peerId);
        var serverPlayer = fixture.PlayerOf(peerId);

        using var lua = new LuaState();
        var clientPlayer = new PlayerNode("Prediction");
        clientPlayer.BindWorld(fixture.Host.Streamer, lua, fixture.Settings);

        // Flush the accumulator and settle authority, then mirror its engine and controller state.
        fixture.Host.Tick(1f);
        clientPlayer.ApplyAuthoritativeMovementState(
            serverPlayer.Position,
            serverPlayer.Velocity,
            serverPlayer.Yaw,
            serverPlayer.Pitch,
            MovementFlags(serverPlayer));
        clientPlayer.RestoreControllerState(serverPlayer.CaptureControllerState());

        var snapshot = new PlayerInputSnapshot
        {
            forward = 1f,
            sprint_down = true,
            captured = false,
        };

        for (int i = 0; i < 90; i++)
        {
            // After draining, one Tick(StepDt) runs exactly one authoritative step per command.
            alice.SendInput(1f, 0f, clientPlayer.Yaw, clientPlayer.Pitch, jump: false, sprint: true, crouch: false, dt: StepDt);
            fixture.Network.PumpAll();
            fixture.Host.Tick(StepDt);
            alice.Pump();
            clientPlayer.Step(snapshot, StepDt);

            Assert.AreEqual(clientPlayer.Velocity.X, serverPlayer.Velocity.X, 0.001f,
                $"Step {i}: client and server vx diverged.");
            Assert.AreEqual(clientPlayer.Velocity.Y, serverPlayer.Velocity.Y, 0.001f,
                $"Step {i}: client and server vy diverged.");
            Assert.AreEqual(clientPlayer.Velocity.Z, serverPlayer.Velocity.Z, 0.001f,
                $"Step {i}: client and server vz diverged.");
            Assert.AreEqual(clientPlayer.Position.X, serverPlayer.Position.X, 0.001f,
                $"Step {i}: client and server x diverged.");
            Assert.AreEqual(clientPlayer.Position.Y, serverPlayer.Position.Y, 0.001f,
                $"Step {i}: client and server y diverged.");
        }
    }

    private static byte MovementFlags(PlayerNode player)
        => (byte)(
            (player.IsGrounded ? 1 : 0) |
            (player.IsFlying ? 2 : 0) |
            (player.IsCrouching ? 4 : 0) |
            (player.IsSprinting ? 8 : 0) |
            (player.HitWall ? 16 : 0) |
            (player.HitCeiling ? 32 : 0));

    [TestMethod]
    public void ServerMovement_ExecutesBundledLuaController_AndAppliesConfiguredSettings()
    {
        using var fixture = new Fixture(settings =>
        {
            // Non-default values prove the server reads the shared [controls] configuration.
            return settings with { WalkSpeed = 5.0f };
        });
        using var alice = fixture.Connect("Alice", out long peerId);
        var player = fixture.PlayerOf(peerId);

        // Sprint forward on the ground long enough for ground acceleration to settle.
        for (int i = 0; i < 120; i++)
            fixture.Move(alice, forward: 1f, right: 0f, sprint: true);

        float expectedRun = fixture.Settings.WalkSpeed * fixture.Settings.SprintMultiplier;
        Assert.AreEqual(expectedRun, HorizontalSpeed(player), 0.35f,
            $"Expected server sprint speed {expectedRun:F2} from the shared controller/settings, got {HorizontalSpeed(player):F2}.");
    }

    [TestMethod]
    public void ServerMovement_HopChain_AccumulatesMomentumBeyondRunSpeed()
    {
        using var fixture = new Fixture();
        using var alice = fixture.Connect("Alice", out long peerId);
        var player = fixture.PlayerOf(peerId);

        for (int i = 0; i < 120; i++)
            fixture.Move(alice, forward: 1f, right: 0f, sprint: true);

        float runSpeed = fixture.Settings.WalkSpeed * fixture.Settings.SprintMultiplier;
        float maxObserved = HorizontalSpeed(player);

        // Hold jump: auto-bhop should chain takeoffs and accumulate forward momentum server-side.
        for (int i = 0; i < 360; i++)
        {
            fixture.Move(alice, forward: 1f, right: 0f, jump: true, sprint: true);
            maxObserved = MathF.Max(maxObserved, HorizontalSpeed(player));
        }

        Assert.IsGreaterThan(runSpeed * 1.05f, maxObserved,
            $"Expected server hop chain to exceed run speed by momentum gain, run={runSpeed:F2}, max={maxObserved:F2}.");
    }

    [TestMethod]
    public void ServerMovement_AdvancesWithoutFreshInputCommands()
    {
        using var fixture = new Fixture();
        using var alice = fixture.Connect("Alice", out long peerId);
        var player = fixture.PlayerOf(peerId);

        var lifted = new Vector3(player.Position.X, player.Position.Y + 5f, player.Position.Z);
        player.Position = lifted;
        player.Velocity = Vector3.Zero;

        // No input commands are sent: gravity and controller timers must still advance each step.
        for (int i = 0; i < 20; i++)
            fixture.Host.Tick(StepDt);

        Assert.IsLessThan(lifted.Y, player.Position.Y,
            "Authoritative simulation must advance gravity without fresh client input.");
    }

    [TestMethod]
    public void ServerMovement_DiagonalAirStrafe_AcceleratesBeyondRunSpeed()
    {
        using var fixture = new Fixture();
        using var alice = fixture.Connect("Alice", out long peerId);
        var player = fixture.PlayerOf(peerId);

        for (int i = 0; i < 120; i++)
            fixture.Move(alice, forward: 1f, right: 0f, sprint: true);
        float runSpeed = fixture.Settings.WalkSpeed * fixture.Settings.SprintMultiplier;
        float takeoffSpeed = HorizontalSpeed(player);

        fixture.Move(alice, forward: 1f, right: 0f, jump: true, sprint: true, jumpPressed: true);

        float maxObserved = HorizontalSpeed(player);
        for (int i = 0; i < 30; i++)
        {
            fixture.Move(alice, forward: 1f, right: 1f, jump: true, sprint: true);
            maxObserved = MathF.Max(maxObserved, HorizontalSpeed(player));
        }

        Assert.IsGreaterThan(MathF.Max(takeoffSpeed, runSpeed) + 0.1f, maxObserved,
            $"Expected diagonal air-strafe to add velocity, takeoff={takeoffSpeed:F2}, max={maxObserved:F2}.");
    }

    [TestMethod]
    public void ServerMovement_ControllerStateIsIsolatedBetweenPlayers()
    {
        using var fixture = new Fixture();
        using var alice = fixture.Connect("Alice", out long alicePeer);
        using var bob = fixture.Connect("Bob", out long bobPeer);
        var bobPlayer = fixture.PlayerOf(bobPeer);
        var bobStart = bobPlayer.Position;

        for (int i = 0; i < 90; i++)
            fixture.Move(alice, forward: 1f, right: 0f, sprint: true);

        Assert.AreEqual(bobStart.X, bobPlayer.Position.X, 0.001f, "Bob must not move from Alice's inputs.");
        Assert.AreEqual(bobStart.Z, bobPlayer.Position.Z, 0.001f, "Bob must not move from Alice's inputs.");
        Assert.IsLessThan(0.01f, bobPlayer.Velocity.LengthSquared(), "Bob's controller state must stay isolated.");
    }

    [TestMethod]
    public void ServerMovement_ExecutesReplacementControllerInsteadOfBundledRules()
    {
        string scriptsDir = Path.Combine(Path.GetTempPath(), "lunarray_scripts_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(scriptsDir, "Core"));
        File.WriteAllText(Path.Combine(scriptsDir, "Core", "Custom.lua"), """
            function on_init(player)
                player.walk_speed = 3.0
                player.mode_label = "custom"
            end

            function on_update(player, input, dt)
                player.vx = 7.0
                player.vz = 0.0
                player.vy = 0.0
                player:move_and_slide(dt, player.step_height)
            end

            function on_capture_state(player)
                return {}
            end

            function on_restore_state(player, snapshot)
            end
            """);

        try
        {
            using var fixture = new Fixture(settings => settings with { PlayerScript = "Core/Custom.lua" });
            // The bundled boot/server scripts must come from the package; only the player controller
            // is replaced for this test. Player controllers are loaded on join, after boot.
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsDir));
            using var alice = fixture.Connect("Alice", out long peerId);
            var player = fixture.PlayerOf(peerId);

            fixture.Move(alice, forward: 1f, right: 0f);

            Assert.AreEqual(7.0f, player.Velocity.X, 0.01f,
                "Server must execute the scripted controller supplied by the game, not its own movement model.");
            Assert.AreEqual("custom", player.ModeLabel);
        }
        finally
        {
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", TestLua.ScriptsRoot));
            try { Directory.Delete(scriptsDir, true); } catch { }
        }
    }

    [TestMethod]
    public void BinarySyncStream_CarriesAuthoritativeVelocityAndAckSequence()
    {
        var state = new SyncEntityState
        {
            NetId = 7,
            X = 1f,
            Y = 2f,
            Z = 3f,
            Yaw = 0.5f,
            Pitch = -0.25f,
            Flags = 1,
            Vx = 5.64f,
            Vy = -0.75f,
            Vz = -1.25f,
            AckSequence = 1234,
            ServerStep = 77,
        };

        var decoded = BinarySyncStream.Decode(BinarySyncStream.Encode([state]));

        Assert.HasCount(1, decoded);
        Assert.AreEqual(state.Vx!.Value, decoded[0].Vx!.Value, 0.02f);
        Assert.AreEqual(state.Vy!.Value, decoded[0].Vy!.Value, 0.02f);
        Assert.AreEqual(state.Vz!.Value, decoded[0].Vz!.Value, 0.02f);
        Assert.AreEqual(1234u, decoded[0].AckSequence!.Value);
        Assert.AreEqual(77u, decoded[0].ServerStep!.Value);

        var delta = BinarySyncStream.Diff(state, new SyncEntityState
        {
            NetId = state.NetId,
            X = state.X,
            Y = state.Y,
            Z = state.Z,
            Yaw = state.Yaw,
            Pitch = state.Pitch,
            Flags = state.Flags,
            Vx = 6.0f,
            Vy = state.Vy,
            Vz = state.Vz,
            AckSequence = 1235,
            ServerStep = 78,
        });
        Assert.IsNotNull(delta);
        Assert.AreEqual(6.0f, delta!.Vx!.Value, 0.02f);
        Assert.AreEqual(1235u, delta.AckSequence!.Value);
        Assert.AreEqual(78u, delta.ServerStep!.Value);
        Assert.AreEqual(state.Vz!.Value, delta.Vz!.Value, 0.02f, "A velocity delta must carry the full triple.");
    }

    [TestMethod]
    public void ServerMovement_PreservesHeldAndEdgeJumpInputsSeparately()
    {
        string scriptsDir = Path.Combine(Path.GetTempPath(), "lunarray_input_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(scriptsDir, "Core"));
        File.WriteAllText(Path.Combine(scriptsDir, "Core", "InputProbe.lua"), """
            local edges = 0

            function on_init(player)
                edges = 0
            end

            function on_update(player, input, dt)
                if input.jump_pressed then
                    edges = edges + 1
                end
                player.mode_label = tostring(edges) .. (input.jump_down and ":D" or ":U")
                player.vy = 0.0
                player:move_and_slide(dt, player.step_height)
            end
            """);

        try
        {
            using var fixture = new Fixture(settings => settings with { PlayerScript = "Core/InputProbe.lua" });
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsDir));
            using var alice = fixture.Connect("Alice", out long peerId);
            var player = fixture.PlayerOf(peerId);

            fixture.MoveSettled(alice, forward: 1f, right: 0f, jump: true, jumpPressed: true);
            Assert.AreEqual("1:D", player.ModeLabel, "The edge-triggered press must reach the controller exactly once.");

            fixture.MoveSettled(alice, forward: 1f, right: 0f, jump: true, jumpPressed: false);
            Assert.AreEqual("1:D", player.ModeLabel, "A held jump must not be re-consumed as an edge press.");

            fixture.MoveSettled(alice, forward: 1f, right: 0f, jump: false, jumpPressed: false);
            Assert.AreEqual("1:U", player.ModeLabel, "Released input must be reported as released.");
        }
        finally
        {
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", TestLua.ScriptsRoot));
            try { Directory.Delete(scriptsDir, true); } catch { }
        }
    }

    [TestMethod]
    public void LocalPrediction_ReplayPreservesUnacknowledgedMomentum()
    {
        // Minimal deterministic controller: every step adds 1 to horizontal velocity and moves.
        const string controller = """
            function on_init(player) end
            function on_update(player, input, dt)
                player.vx = player.vx + 1.0
                player:move_and_slide(dt, player.step_height)
            end
            function on_capture_state(player) return { marker = true } end
            function on_restore_state(player, snapshot) end
            """;

        using var lua = new LuaState();
        var predicted = new PlayerNode("Predicted");
        Assert.IsTrue(predicted.BindLuaSource(lua, controller, "test_controller.lua"));
        var mirror = new PlayerNode("Mirror");
        Assert.IsTrue(mirror.BindLuaSource(lua, controller, "test_controller.lua"));

        var predictor = new LocalPlayerPrediction(predicted, StepDt);
        var input = new PlayerInputSnapshot();

        for (int i = 0; i < 10; i++)
            predictor.Advance(StepDt, input, send: null);

        for (int i = 0; i < 5; i++)
            mirror.Step(input, StepDt);

        Assert.AreEqual(10f, predicted.Velocity.X, 0.001f, "Prediction should have simulated ten steps.");

        bool reconciled = predictor.Reconcile(5, 50, mirror.Position, mirror.Velocity, mirror.Yaw, mirror.Pitch, movementFlags: 0);

        Assert.IsTrue(reconciled);
        Assert.AreEqual(10f, predicted.Velocity.X, 0.001f,
            "Replay from the acknowledged state must re-apply the five unacknowledged steps without losing momentum.");
        Assert.AreEqual(5, predictor.PendingStepCount, "Only steps after the acknowledgement should remain pending.");

        Assert.IsFalse(predictor.Reconcile(5, 50, mirror.Position, mirror.Velocity, mirror.Yaw, mirror.Pitch, movementFlags: 0),
            "Re-applying the same server step every frame must be ignored.");
        Assert.AreEqual(10f, predicted.Velocity.X, 0.001f, "A repeated acknowledgement must not rewind momentum.");

        Assert.IsTrue(predictor.Reconcile(10, 100, predicted.Position, predicted.Velocity, predicted.Yaw, predicted.Pitch, movementFlags: 0));
        Assert.AreEqual(10f, predicted.Velocity.X, 0.001f, "A later acknowledgement must not rewind momentum.");
        Assert.AreEqual(0, predictor.PendingStepCount, "Acknowledged history should be dropped when fully caught up.");
    }
}
