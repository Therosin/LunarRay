using System.Diagnostics;
using System.Text;
using System.Text.Json;
using LunarRay.Core;
using LunarRay.Core.Networking;
using LunarRay.FileSystem;
using LunarRay.Lua;

namespace LunarRay.Editor.Tests;

/// <summary>
/// Regression coverage for PR #25 finding 4900144080: the join handshake and binary movement
/// codec share an explicit protocol version, old peers are rejected before a session is created,
/// and the new client rejects an incompatible server response.
/// </summary>
[TestClass]
public sealed class NetworkProtocolCompatibilityTests
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private sealed class Client : IDisposable
    {
        public required MultiplayerClientSession Session { get; init; }
        public required LoopbackPeer Peer { get; init; }

        public void Dispose()
        {
            Session.Dispose();
            Peer.Dispose();
        }
    }

    private sealed class Fixture : IDisposable
    {
        public readonly string Data = Path.Combine(Path.GetTempPath(), "lunarray_protocol_" + Guid.NewGuid().ToString("N"));
        public readonly LoopbackNetwork Network = new();
        public readonly ServerWorldHost Host;

        public Fixture()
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

            Host = ServerWorldHost.Create(
                Network.Server,
                settings,
                Data,
                worldId: "protocol_" + Guid.NewGuid().ToString("N"),
                seedOverride: 4242,
                newWorld: true,
                isDedicated: true);
        }

        public void Pump(MultiplayerClientSession? client = null)
        {
            Network.PumpAll();
            Host.Tick(0.016f);
            client?.Pump();
        }

        public Client Connect(string name)
        {
            var peer = Network.ConnectClient();
            var session = new MultiplayerClientSession(peer);
            var joinTask = session.JoinAsync(name);
            PumpUntil(Network, Host, joinTask, session);
            _ = joinTask.GetAwaiter().GetResult();
            return new Client { Session = session, Peer = peer };
        }

        public void Dispose()
        {
            Host.Dispose();
            Network.Dispose();
            try { if (Directory.Exists(Data)) Directory.Delete(Data, true); } catch { }
        }
    }

    private static void PumpUntil(LoopbackNetwork network, ServerWorldHost host, Task task,
        MultiplayerClientSession? client = null, int timeoutMs = 10000)
    {
        var watch = Stopwatch.StartNew();
        while (!task.IsCompleted && watch.ElapsedMilliseconds < timeoutMs)
        {
            network.PumpAll();
            host.Tick(0.016f);
            client?.Pump();
            Thread.Sleep(1);
        }
        Assert.IsTrue(task.IsCompleted, "Network operation timed out.");
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { }
    }

    /// <summary>Minimal transport that answers like a previous-build server (no protocolVersion).</summary>
    private sealed class LegacyServerTransport : INetTransport
    {
        private readonly string _authChallengeJson;
        private readonly string _joinResponseJson;

        public LegacyServerTransport(string authChallengeJson, string joinResponseJson)
        {
            _authChallengeJson = authChallengeJson;
            _joinResponseJson = joinResponseJson;
        }

        public bool Disconnected { get; private set; }
        public bool IsAvailable => true;
        public bool IsServer => false;
        public bool IsClient => true;
        public long LocalPeerId => 2;
        public long ServerPeerId => 1;
        public long EverybodyPeerId => -1;
        public IReadOnlyCollection<long> ConnectedPeers => [1];
        public Func<long, string, string, bool>? IncomingPeerFilter { get; set; }

        public event Action<long>? OnPeerConnected { add { } remove { } }
        public event Action<long>? OnPeerDisconnected { add { } remove { } }

        public IDisposable Subscribe(string channel, string eventName, bool responds,
            Func<NetMessage, byte[], byte[]> handler) => new NoopDisposable();

        public void Send(long targetPeerId, string channel, string eventName, byte[] payload,
            NetDelivery delivery = NetDelivery.ReliableOrdered)
        { }

        public Task<byte[]> RequestAsync(long targetPeerId, string channel, string eventName, byte[] payload,
            TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            string response = eventName switch
            {
                "auth_challenge" => _authChallengeJson,
                "join" => _joinResponseJson,
                _ => throw new InvalidOperationException($"Unexpected request '{eventName}'."),
            };
            return Task.FromResult(Encoding.UTF8.GetBytes(response));
        }

        public void PollEvents() { }

        public void DisconnectPeer(long peerId, string? reason = null) => Disconnected = true;

        public void Dispose() { }
    }

    [TestMethod]
    public void MatchingProtocolVersion_JoinsSuccessfully()
    {
        using var fixture = new Fixture();
        using var client = fixture.Connect("MatchingClient");

        Assert.IsNotNull(client.Session.LocalJoinInfo);
        Assert.AreEqual(BinarySyncStream.ProtocolVersion, client.Session.LocalJoinInfo!.ProtocolVersion);
        Assert.AreEqual(1, fixture.Host.Players.Count);
    }

    [TestMethod]
    public void LegacyClientJoin_IsRejectedBeforeSessionCreation()
    {
        using var fixture = new Fixture();
        using var peer = fixture.Network.ConnectClient();

        string legacyJoin = JsonSerializer.Serialize(
            new WorldJoinRequest("LegacyClient", ProtocolVersion: 1),
            JsonOpts);

        var joinTask = peer.RequestAsync(
            LoopbackNetwork.ServerId,
            ServerWorldHost.SessionChannelName,
            "join",
            Encoding.UTF8.GetBytes(legacyJoin),
            TimeSpan.FromSeconds(5));

        PumpUntil(fixture.Network, fixture.Host, joinTask);

        try
        {
            _ = joinTask.GetAwaiter().GetResult();
            Assert.Fail("A legacy client must not complete the join handshake.");
        }
        catch (NetRemoteException ex)
        {
            StringAssert.Contains(ex.Message, "Incompatible client protocol v1");
            StringAssert.Contains(ex.Message, $"requires v{BinarySyncStream.ProtocolVersion}");
        }

        Assert.AreEqual(0, fixture.Host.Players.Count,
            "Protocol rejection must happen before a server session is created.");
    }

    [TestMethod]
    public void LegacyServerResponse_IsRejectedByNewClient()
    {
        LuaMainThread.MarkMainThread();

        string authChallenge = JsonSerializer.Serialize(
            new AuthChallengeResponse(Convert.ToBase64String(new byte[32])),
            JsonOpts);

        // Previous-build response: all old fields, no protocolVersion property.
        var legacyResponse = new Dictionary<string, object?>
        {
            ["peerId"] = 2L,
            ["netId"] = 100u,
            ["actorId"] = "player:legacy",
            ["worldId"] = "legacy",
            ["seed"] = 1,
            ["worldHeight"] = 128,
            ["seaLevel"] = 64f,
            ["chunkDepth"] = 4,
            ["biomeRegionSize"] = 1,
            ["organicBiomeBlending"] = false,
            ["spawnX"] = 1f,
            ["spawnY"] = 2f,
            ["spawnZ"] = 3f,
            ["yaw"] = 0f,
            ["pitch"] = 0f,
            ["movementTickHz"] = 60,
            ["allowClientFlight"] = false,
        };
        string legacyJoin = JsonSerializer.Serialize(legacyResponse, JsonOpts);

        using var transport = new LegacyServerTransport(authChallenge, legacyJoin);
        using var session = new MultiplayerClientSession(transport);

        var joinTask = session.JoinAsync("LegacyServer");
        var watch = Stopwatch.StartNew();
        while (!joinTask.IsCompleted && watch.ElapsedMilliseconds < 5000)
        {
            session.Pump();
            Thread.Sleep(1);
        }
        Assert.IsTrue(joinTask.IsCompleted, "Client join did not complete.");

        try
        {
            _ = joinTask.GetAwaiter().GetResult();
            Assert.Fail("A new client must reject an incompatible server response.");
        }
        catch (InvalidOperationException ex)
        {
            StringAssert.Contains(ex.Message, "Incompatible server protocol v1");
            StringAssert.Contains(ex.Message, $"client requires v{BinarySyncStream.ProtocolVersion}");
        }

        Assert.IsTrue(transport.Disconnected,
            "The client should disconnect from an incompatible server.");
        Assert.IsNull(session.LocalJoinInfo);
    }

    [TestMethod]
    public void MissingProtocolVersion_DeserializesAsLegacyVersion()
    {
        const string legacyRequestJson = """
            {
              "playerName": "Legacy",
              "publicKey": "key",
              "signature": "sig"
            }
            """;
        var request = JsonSerializer.Deserialize<WorldJoinRequest>(legacyRequestJson, JsonOpts);
        Assert.IsNotNull(request);
        Assert.AreEqual(1, request!.ProtocolVersion,
            "A missing join-request version must deserialize as the legacy version.");

        const string legacyResponseJson = """
            {
              "peerId": 2,
              "netId": 100,
              "actorId": "player:legacy",
              "worldId": "legacy",
              "seed": 1,
              "worldHeight": 128,
              "seaLevel": 64,
              "chunkDepth": 4,
              "biomeRegionSize": 1,
              "organicBiomeBlending": false,
              "spawnX": 1,
              "spawnY": 2,
              "spawnZ": 3,
              "yaw": 0,
              "pitch": 0,
              "movementTickHz": 60,
              "allowClientFlight": false
            }
            """;
        var response = JsonSerializer.Deserialize<WorldJoinResponse>(legacyResponseJson, JsonOpts);
        Assert.IsNotNull(response);
        Assert.AreEqual(1, response!.ProtocolVersion,
            "A missing join-response version must deserialize as the legacy version.");
    }

    [TestMethod]
    public void BinaryFrameVersion_IsBumpedAndLegacyFramesAreRejected()
    {
        Assert.AreEqual(2, BinarySyncStream.ProtocolVersion);

        var state = new SyncEntityState
        {
            NetId = 7,
            X = 1f,
            Y = 2f,
            Z = 3f,
            Yaw = 0.5f,
            Pitch = -0.25f,
            Flags = 1,
            Vx = 1.25f,
            Vy = -0.5f,
            Vz = 0.75f,
            AckSequence = 12u,
            ServerStep = 34u,
        };

        byte[] frame = BinarySyncStream.Encode([state]);
        Assert.AreEqual((byte)2, frame[0]);
        var decoded = BinarySyncStream.Decode(frame);
        Assert.HasCount(1, decoded);
        Assert.AreEqual(12u, decoded[0].AckSequence!.Value);
        Assert.AreEqual(34u, decoded[0].ServerStep!.Value);

        frame[0] = 1;
        Assert.ThrowsExactly<InvalidDataException>(() => BinarySyncStream.Decode(frame));
    }
}
