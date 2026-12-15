using System.Diagnostics;
using System.Numerics;
using System.Text;
using System.Text.Json;
using LunarRay.Core;
using LunarRay.Core.Access;
using LunarRay.Core.Entities;
using LunarRay.Core.Networking;
using LunarRay.Core.World.Content;
using LunarRay.FileSystem;
using LunarRay.Lua;
using Raylib_cs;

namespace LunarRay.Editor.Tests;

/// <summary>
/// Regression coverage for PR #25 snapshot findings: owner movement is a complete sequenced
/// snapshot, remote avatars remain delta-encoded, delta baselines advance only for transmitted
/// fields, and older delayed server steps cannot rewind client movement.
/// </summary>
[TestClass]
public sealed class ServerNetworkSnapshotTests
{
    private const float StepDt = 1f / 60f;

    private sealed record SentFrame(long Target, string Channel, string EventName, byte[] Payload, NetDelivery Delivery);

    private sealed class TestTransport : INetTransport
    {
        private readonly INetTransport _inner;
        private readonly List<SentFrame>? _sent;
        private bool _dropNextSync;
        private bool _delayNextSync;
        private Func<NetMessage, byte[], byte[]>? _delayedHandler;
        private NetMessage? _delayedMessage;
        private byte[]? _delayedPayload;

        public TestTransport(INetTransport inner, List<SentFrame>? sent = null)
        {
            _inner = inner;
            _sent = sent;
        }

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

        public IDisposable Subscribe(string channel, string eventName, bool responds, Func<NetMessage, byte[], byte[]> handler)
        {
            if (!string.Equals(channel, BinarySyncScope.ChannelName, StringComparison.Ordinal))
                return _inner.Subscribe(channel, eventName, responds, handler);

            return _inner.Subscribe(channel, eventName, responds, (message, payload) =>
            {
                if (_dropNextSync)
                {
                    _dropNextSync = false;
                    return [];
                }

                if (_delayNextSync)
                {
                    _delayNextSync = false;
                    _delayedHandler = handler;
                    _delayedMessage = message;
                    _delayedPayload = payload;
                    return [];
                }

                return handler(message, payload);
            });
        }

        public void DropNextSyncPacket() => _dropNextSync = true;

        public void DelayNextSyncPacket() => _delayNextSync = true;

        public void ReleaseDelayedSyncPacket()
        {
            var handler = _delayedHandler;
            var message = _delayedMessage;
            var payload = _delayedPayload;
            _delayedHandler = null;
            _delayedMessage = null;
            _delayedPayload = null;
            if (handler is not null && message is not null && payload is not null)
                handler(message, payload);
        }

        public void Send(long targetPeerId, string channel, string eventName, byte[] payload,
            NetDelivery delivery = NetDelivery.ReliableOrdered)
        {
            _sent?.Add(new SentFrame(targetPeerId, channel, eventName, payload, delivery));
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
        public required TestTransport Transport { get; init; }
        public required long PeerId { get; init; }

        public void Dispose()
        {
            Session.Dispose();
            Transport.Dispose();
        }
    }

    private sealed class Fixture : IDisposable
    {
        public readonly string Data = Path.Combine(Path.GetTempPath(), "lunarray_snapshots_" + Guid.NewGuid().ToString("N"));
        public readonly LoopbackNetwork Network = new();
        public readonly List<SentFrame> Sent = new();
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
                new TestTransport(Network.Server, Sent),
                Settings,
                Data,
                worldId: "snapshots_" + Guid.NewGuid().ToString("N"),
                seedOverride: 4242,
                newWorld: true,
                isDedicated: true);
        }

        public Client Connect(string name)
        {
            var transport = new TestTransport(Network.ConnectClient());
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

    private static SyncEntityState State(
        float x = 0f, float y = 0f, float z = 0f, float yaw = 0f, float pitch = 0f,
        byte flags = 0, float vx = 0f, float vy = 0f, float vz = 0f,
        uint ack = 1u, uint step = 1u,
        float height = 1.75f, float eyeHeight = 1.56f)
        => new()
        {
            NetId = 7,
            X = x, Y = y, Z = z, Yaw = yaw, Pitch = pitch,
            Flags = flags,
            Vx = vx, Vy = vy, Vz = vz,
            Height = height, EyeHeight = eyeHeight,
            AckSequence = ack,
            ServerStep = step,
        };

    [TestMethod]
    public void IdleStep_SendsOwnerSnapshotsWithoutRemoteDeltas()
    {
        string scriptsDir = WriteController("NoOp.lua", NoOpController);
        try
        {
            using var fixture = new Fixture(settings => settings with { PlayerScript = "Core/NoOp.lua" });
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsDir));
            using var alice = fixture.Connect("IdleAlice");
            using var bob = fixture.Connect("IdleBob");
            fixture.Host.Tick(1f);
            fixture.Sent.Clear();
            fixture.Host.Tick(StepDt);
            Assert.HasCount(2, fixture.Sent.Where(s => s.EventName == ServerWorldHost.OwnerPlayerSyncStreamName).ToArray());
            Assert.IsEmpty(fixture.Sent.Where(s => s.EventName == ServerWorldHost.PlayerSyncStreamName
                && s.Target == fixture.Network.Server.EverybodyPeerId).ToArray());
        }
        finally { RestorePackageScripts(scriptsDir); }
    }

    [TestMethod]
    public void Diff_ReplicatesControllerDefinedBodyDimensions()
    {
        var baseline = State();
        var crouched = State(height: 0.9f, eyeHeight: 0.72f);

        var delta = BinarySyncStream.Diff(baseline, crouched, step: 0.005f);
        Assert.IsNotNull(delta);
        Assert.AreEqual(0.9f, delta!.Height!.Value);
        Assert.AreEqual(0.72f, delta.EyeHeight!.Value);

        var merged = BinarySyncStream.MergeEmitted(baseline, delta);
        Assert.AreEqual(0.9f, merged.Height!.Value);
        Assert.AreEqual(0.72f, merged.EyeHeight!.Value);

        var decoded = BinarySyncStream.Decode(BinarySyncStream.Encode([delta]))[0];
        Assert.AreEqual(0.9f, decoded.Height!.Value);
        Assert.AreEqual(0.72f, decoded.EyeHeight!.Value);
    }

    [TestMethod]
    public void Diff_ComparesExactWireVelocityAcrossBroadcasts()
    {
        var baseline = State();
        var rawVelocities = new[] { 0.003f, 0.006f, 0.012f, 0.018f };
        var deltas = new List<SyncEntityState?>();

        foreach (float velocity in rawVelocities)
        {
            var current = State(vx: velocity, vy: velocity, vz: velocity);
            var delta = BinarySyncStream.Diff(baseline, current, step: 0.005f);
            deltas.Add(delta);
            if (delta is not null)
                baseline = BinarySyncStream.MergeEmitted(baseline, delta);
        }

        for (int i = 0; i < deltas.Count; i++)
        {
            Assert.IsNotNull(deltas[i]);
            Assert.AreEqual(rawVelocities[i], deltas[i]!.Vx!.Value);
        }
        Assert.IsNull(BinarySyncStream.Diff(baseline, State(vx: 0.018f, vy: 0.018f, vz: 0.018f)));
    }

    [TestMethod]
    public void Diff_KeepsUnsentFieldBaselineForRemoteDeltas()
    {
        var baseline = State(x: 1.0f, flags: 0);
        var flagsChanged = State(x: 1.001f, flags: 1);

        var delta = BinarySyncStream.Diff(baseline, flagsChanged, step: 0.005f);
        Assert.IsNotNull(delta);
        Assert.IsNull(delta!.X, "A sub-quantum position change must not be emitted.");
        Assert.AreEqual((byte)1, delta.Flags!.Value);

        baseline = BinarySyncStream.MergeEmitted(baseline, delta);
        Assert.AreEqual(1.0f, baseline.X!.Value, 0.0001f,
            "The unsent position baseline must not advance.");
        Assert.AreEqual((byte)1, baseline.Flags!.Value);

        var laterPosition = State(x: 1.006f, flags: 1);
        var laterDelta = BinarySyncStream.Diff(baseline, laterPosition, step: 0.005f);
        Assert.IsNotNull(laterDelta);
        Assert.AreEqual(1.005f, laterDelta!.X!.Value, 0.0001f,
            "The accumulated position change must be measured against the last emitted wire value.");
    }

    [TestMethod]
    public void Broadcast_SendsCompleteOwnerStateAndRemoteDeltas()
    {
        string scriptsDir = WriteController("NoOp.lua", NoOpController);
        try
        {
            using var fixture = new Fixture(settings => settings with { PlayerScript = "Core/NoOp.lua" });
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsDir));

            using var alice = fixture.Connect("SnapshotAlice");
            using var bob = fixture.Connect("SnapshotBob");

            // Establish remote baselines and drain the join-time full snapshots.
            fixture.Host.Tick(1f);
            alice.Session.Pump();
            bob.Session.Pump();
            fixture.Sent.Clear();

            var alicePlayer = fixture.Host.Players[alice.PeerId].Node;
            alicePlayer.Position = new Vector3(alicePlayer.Position.X + 1f, alicePlayer.Position.Y, alicePlayer.Position.Z);
            alicePlayer.Velocity = new Vector3(1.25f, 0f, -0.75f);

            fixture.Host.Tick(StepDt);
            alice.Session.Pump();
            bob.Session.Pump();

            var ownerSends = fixture.Sent
                .Where(s => s.EventName == ServerWorldHost.OwnerPlayerSyncStreamName)
                .ToArray();
            Assert.HasCount(2, ownerSends, "Each connected owner must receive its own complete snapshot.");

            foreach (var send in ownerSends)
            {
                var states = BinarySyncStream.Decode(send.Payload);
                Assert.HasCount(1, states);
                AssertComplete(states[0]);
                Assert.IsTrue(send.Target == alice.PeerId || send.Target == bob.PeerId,
                    "Owner snapshots must be unicast to the owning peer.");
            }

            var remoteStates = fixture.Sent
                .Where(s => s.EventName == ServerWorldHost.PlayerSyncStreamName
                    && s.Target == fixture.Network.Server.EverybodyPeerId)
                .SelectMany(s => BinarySyncStream.Decode(s.Payload))
                .ToArray();
            Assert.IsNotEmpty(remoteStates, "Remote avatar updates should still be broadcast.");

            uint aliceNetId = alice.Session.LocalJoinInfo!.NetId;
            var aliceDelta = remoteStates.Single(s => s.NetId == aliceNetId);
            Assert.IsTrue(aliceDelta.X.HasValue, "The changed remote position must be present.");
            Assert.IsNull(aliceDelta.Y, "Unchanged remote position components must stay delta-encoded.");
            Assert.IsNull(aliceDelta.Z);
            Assert.IsNull(aliceDelta.Yaw);
            Assert.IsNull(aliceDelta.Pitch);
            Assert.IsNull(aliceDelta.Flags, "Unchanged remote flags must stay delta-encoded.");
            Assert.IsTrue(aliceDelta.Vx.HasValue, "Velocity must travel as part of the remote delta.");

            Assert.IsTrue(bob.Session.PlayerStates.TryGetValue(aliceNetId, out var remoteAlice));
            Assert.AreEqual(BinarySyncStream.Quantise(alicePlayer.Position.X, 0.005f),
                remoteAlice!.X!.Value, 0.001f, "Bob's remote avatar must apply Alice's delta.");
            Assert.AreEqual(1.25f, remoteAlice.Vx!.Value, 0.02f);

            Assert.IsTrue(alice.Session.PlayerStates.TryGetValue(aliceNetId, out var ownAlice));
            Assert.AreEqual(BinarySyncStream.Quantise(alicePlayer.Position.X, 0.005f),
                ownAlice!.X!.Value, 0.001f, "Alice's owner snapshot must be applied.");
            Assert.AreEqual(1.25f, ownAlice.Vx!.Value, 0.02f);
        }
        finally
        {
            RestorePackageScripts(scriptsDir);
        }
    }

    [TestMethod]
    public void OwnerSnapshot_RecoversAfterDroppedSyncPacket()
    {
        string scriptsDir = WriteController("NoOp.lua", NoOpController);
        try
        {
            using var fixture = new Fixture(settings => settings with { PlayerScript = "Core/NoOp.lua" });
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsDir));

            using var client = fixture.Connect("DropOwner");
            fixture.Host.Tick(1f);
            client.Session.Pump();

            uint ownNetId = client.Session.LocalJoinInfo!.NetId;
            var player = fixture.Host.Players[client.PeerId].Node;
            player.Velocity = new Vector3(2.34f, -0.56f, 1.23f);
            player.IsSprinting = true;

            client.Transport.DropNextSyncPacket();
            fixture.Host.Tick(StepDt);
            client.Session.Pump();

            Assert.IsTrue(client.Session.PlayerStates.TryGetValue(ownNetId, out var stale));
            Assert.AreNotEqual(2.34f, stale!.Vx ?? 0f,
                "Dropping the owner's snapshot must not invent a newer mixed-step state.");

            fixture.Host.Tick(StepDt);
            client.Session.Pump();

            Assert.IsTrue(client.Session.PlayerStates.TryGetValue(ownNetId, out var recovered));
            Assert.AreEqual(2.34f, recovered!.Vx!.Value, 0.02f,
                "The next complete owner snapshot must restore the authoritative velocity.");
            Assert.AreEqual(-0.56f, recovered.Vy!.Value, 0.02f);
            Assert.AreEqual(1.23f, recovered.Vz!.Value, 0.02f);
            Assert.IsTrue((recovered.Flags!.Value & 8) != 0, "The owner snapshot must restore movement flags.");
        }
        finally
        {
            RestorePackageScripts(scriptsDir);
        }
    }

    [TestMethod]
    public void DelayedOlderOwnerSnapshot_DoesNotRewindNewerMovement()
    {
        string scriptsDir = WriteController("NoOp.lua", NoOpController);
        try
        {
            using var fixture = new Fixture(settings => settings with { PlayerScript = "Core/NoOp.lua" });
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsDir));

            using var client = fixture.Connect("DelayedOwner");
            fixture.Host.Tick(1f);
            client.Session.Pump();

            uint ownNetId = client.Session.LocalJoinInfo!.NetId;
            var player = fixture.Host.Players[client.PeerId].Node;
            float y = player.Position.Y;

            player.Position = new Vector3(24f, y, 24f);
            client.Transport.DelayNextSyncPacket();
            fixture.Host.Tick(StepDt * 2f);
            client.Session.Pump();

            player.Position = new Vector3(30f, y, 24f);
            fixture.Host.Tick(StepDt * 2f);
            client.Session.Pump();

            Assert.IsTrue(client.Session.PlayerStates.TryGetValue(ownNetId, out var newer));
            Assert.AreEqual(30f, newer!.X!.Value, 0.005f);
            uint newerStep = newer.ServerStep!.Value;

            // Deliver the delayed older snapshot now. The ServerStep guard must reject it.
            client.Transport.ReleaseDelayedSyncPacket();

            var after = client.Session.PlayerStates[ownNetId];
            Assert.AreEqual(30f, after.X!.Value, 0.005f,
                "A delayed older server step must not overwrite newer authoritative movement.");
            Assert.AreEqual(newerStep, after.ServerStep!.Value);
        }
        finally
        {
            RestorePackageScripts(scriptsDir);
        }
    }

    [TestMethod]
    public void LateJoinerEntityAnimation_KeepsFreshPhaseBeforeBindEntities()
    {
        string scriptsDir = WriteController("NoOp.lua", NoOpController);
        try
        {
            using var fixture = new Fixture(settings => settings with { PlayerScript = "Core/NoOp.lua" });
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsDir));

            using var alice = fixture.Connect("AliceFirst");

            var ent = fixture.Host.EntityManager.RestoreEntity(
                "late_anim_ent", "test_box", "Animated Box", Vector3.Zero, 0f, Vector3.One,
                Vector3.One, new Vector3(0f, 0.5f, 0f), true, true,
                new Color(180, 180, 180, 255), false, "box",
                Vector3.One, Vector3.Zero, null, null, null, null, null, null);
            ent.EnsureSkeletalAnimation().PlayClip("Idle_Loop", loop: true, speed: 1f, blend: 0f);

            // Populate the server's shared snapshot cache while Time is near 0.
            for (int i = 0; i < 2; i++)
            {
                fixture.Pump();
                alice.Session.Pump();
            }

            // Advance Time past 1.75s without changing public state so the shared cache stays at Time ~= 0.
            for (int i = 0; i < 7; i++)
                fixture.Host.Tick(0.25f);

            fixture.Sent.Clear();

            // Late-joining client receives snapshots before BindEntities is called.
            using var bob = fixture.Connect("BobLate");
            for (int i = 0; i < 4; i++)
            {
                fixture.Pump();
                bob.Session.Pump();
            }

            int bobEntitySnapshots = 0;
            foreach (var frame in fixture.Sent)
            {
                if (frame.Target != bob.PeerId
                    || !string.Equals(frame.Channel, SnapshotTransfer.Channel, StringComparison.Ordinal)
                    || !string.Equals(frame.EventName, "part", StringComparison.Ordinal))
                    continue;

                using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(frame.Payload));
                var root = doc.RootElement;
                if (root.TryGetProperty("Kind", out var kindEl)
                    && string.Equals(kindEl.GetString(), "entity", StringComparison.Ordinal)
                    && root.TryGetProperty("Index", out var idxEl)
                    && idxEl.GetInt32() == 0
                    && root.TryGetProperty("Bytes", out var bytesEl))
                {
                    string snapshotJson = Encoding.UTF8.GetString(bytesEl.GetBytesFromBase64());
                    if (snapshotJson.Contains("\"Id\":\"late_anim_ent\"", StringComparison.Ordinal))
                        bobEntitySnapshots++;
                }
            }

            Assert.AreEqual(1, bobEntitySnapshots,
                "Late joiner must receive a single fresh entity snapshot without a stale Time=0 resend on pass 2.");
            Assert.IsTrue(bob.Session.EntityStates.TryGetValue("late_anim_ent", out var bobState));
            Assert.IsNotNull(bobState.Animation);
            Assert.IsTrue(bobState.Animation!.Time > 1.5f,
                $"Expected fresh animation Time > 1.5s, got {bobState.Animation.Time}.");

            var clientEntities = new EntityManager(new WorldContentRegistry(), new AccessManager());
            bob.Session.BindEntities(clientEntities);
            var replica = clientEntities.Get("late_anim_ent");
            Assert.IsNotNull(replica?.SkeletalAnimation);
            Assert.IsTrue(replica!.SkeletalAnimation!.Time > 1.5f,
                $"Expected bound replica animation Time > 1.5s, got {replica.SkeletalAnimation.Time}.");
        }
        finally
        {
            RestorePackageScripts(scriptsDir);
        }
    }

    private static void AssertComplete(SyncEntityState state)
    {
        Assert.IsTrue(state.X.HasValue && state.Y.HasValue && state.Z.HasValue,
            "Owner snapshot must contain the complete position.");
        Assert.IsTrue(state.Yaw.HasValue && state.Pitch.HasValue,
            "Owner snapshot must contain the complete look.");
        Assert.IsTrue(state.Flags.HasValue, "Owner snapshot must contain movement flags.");
        Assert.IsTrue(state.Vx.HasValue && state.Vy.HasValue && state.Vz.HasValue,
            "Owner snapshot must contain the complete velocity.");
        Assert.IsTrue(state.Height.HasValue && state.EyeHeight.HasValue,
            "Owner snapshot must contain the authoritative collider dimensions.");
        Assert.IsTrue(state.AckSequence.HasValue && state.ServerStep.HasValue,
            "Owner snapshot must contain the acknowledgement timeline.");
    }
}
