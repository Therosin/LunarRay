using System.Diagnostics;
using System.Text;
using System.Text.Json;
using LunarRay.Core;
using LunarRay.Core.Networking;
using LunarRay.FileSystem;
using LunarRay.Lua;

namespace LunarRay.Editor.Tests;

/// <summary>
/// Regression coverage for PR #25 finding 4900144113: engine.toml/init.lua controller precedence
/// must match on both peers, and the client must verify the authoritative controller hash before
/// prediction is enabled.
/// </summary>
[TestClass]
public sealed class PlayerControllerResolutionTests
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class FakeServerTransport : INetTransport
    {
        private readonly string _authChallengeJson;
        private readonly string _joinResponseJson;

        public FakeServerTransport(string authChallengeJson, string joinResponseJson)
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
        public readonly string Data = Path.Combine(Path.GetTempPath(), "lunarray_controller_" + Guid.NewGuid().ToString("N"));
        public readonly LoopbackNetwork Network = new();
        public readonly ServerWorldHost Host;

        public Fixture(string scriptsRoot, Func<EngineSettings, EngineSettings>? customize = null)
        {
            LuaMainThread.MarkMainThread();
            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", TestLua.AssetsRoot));
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsRoot));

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
                worldId: "controller_" + Guid.NewGuid().ToString("N"),
                seedOverride: 4242,
                newWorld: true,
                isDedicated: true);
        }

        public Client Connect(string name)
        {
            var peer = Network.ConnectClient();
            var session = new MultiplayerClientSession(peer);
            var joinTask = session.JoinAsync(name);
            var watch = Stopwatch.StartNew();
            while (!joinTask.IsCompleted && watch.ElapsedMilliseconds < 10000)
            {
                Network.PumpAll();
                Host.Tick(0.016f);
                session.Pump();
                Thread.Sleep(1);
            }
            Assert.IsTrue(joinTask.IsCompleted, "Join handshake timed out.");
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

    private static string WriteScripts(string initSource, string controllerName, string controllerSource)
    {
        string root = Path.Combine(Path.GetTempPath(), "lunarray_scripts_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "Core"));
        File.WriteAllText(Path.Combine(root, "init.lua"), initSource);
        File.WriteAllText(Path.Combine(root, "Core", controllerName), controllerSource);
        return root;
    }

    private static void RestorePackageScripts()
    {
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", TestLua.ScriptsRoot));
    }

    [TestMethod]
    public void BundledInit_InheritsEnginePlayerScript()
    {
        LuaMainThread.MarkMainThread();
        using var lua = new LuaState();
        var settings = EngineSettings.Default with { PlayerScript = "Core/EngineCustom.lua" };

        var boot = GameBootConfig.LoadFromSource(
            lua,
            settings,
            TestLua.ReadScript("init.lua"),
            "Scripts/init.lua");

        Assert.AreEqual("Core/EngineCustom.lua", boot.PlayerScript,
            "The bundled manifest must not mask [controls].player_script.");
    }

    [TestMethod]
    public void ExplicitInitOverride_WinsOverEnginePlayerScript()
    {
        LuaMainThread.MarkMainThread();
        using var lua = new LuaState();
        var settings = EngineSettings.Default with { PlayerScript = "Core/EngineCustom.lua" };

        const string init = """
            return {
                game = {
                    player_script = "Core/Explicit.lua",
                },
            }
            """;
        var boot = GameBootConfig.LoadFromSource(lua, settings, init, "custom_init.lua");

        Assert.AreEqual("Core/Explicit.lua", boot.PlayerScript,
            "An explicit init.lua controller override must retain established precedence.");
    }

    [TestMethod]
    public void HashScriptSource_IgnoresLineEndingAndBomDifferences()
    {
        const string lf = "function on_update(player, input, dt)\n    return true\nend\n";
        const string crlf = "function on_update(player, input, dt)\r\n    return true\r\nend\r\n";
        const string cr = "function on_update(player, input, dt)\r    return true\rend\r";
        const string withBom = "\uFEFF" + crlf;
        const string different = "function on_update(player, input, dt)\n    return false\nend\n";

        string expected = GameBootConfig.HashScriptSource(lf);
        Assert.IsNotEmpty(expected);
        Assert.AreEqual(expected, GameBootConfig.HashScriptSource(crlf), "CRLF and LF should produce the same hash.");
        Assert.AreEqual(expected, GameBootConfig.HashScriptSource(cr), "CR and LF should produce the same hash.");
        Assert.AreEqual(expected, GameBootConfig.HashScriptSource(withBom), "Leading UTF-8 BOM should not change the hash.");
        Assert.AreNotEqual(expected, GameBootConfig.HashScriptSource(different), "Actual source changes must still change the hash.");
    }

    [TestMethod]
    public void MatchingControllerHash_IsAdvertisedAndAccepted()
    {
        using var fixture = new Fixture(TestLua.ScriptsRoot);
        using var client = fixture.Connect("HashMatch");

        var join = client.Session.LocalJoinInfo;
        Assert.IsNotNull(join);
        Assert.AreEqual("Core/Player.lua", join!.ControllerPath);
        Assert.AreEqual(GameBootConfig.ComputeScriptHash("Core/Player.lua"), join.ControllerHash);
        Assert.IsNotEmpty(join.ControllerHash!);
        Assert.AreEqual(1, fixture.Host.Players.Count);
    }

    [TestMethod]
    public void MissingController_NegotiatesNativeFallback()
    {
        using var fixture = new Fixture(TestLua.ScriptsRoot,
            settings => settings with { PlayerScript = "Core/DoesNotExist.lua" });
        using var client = fixture.Connect("Fallback");
        var join = client.Session.LocalJoinInfo!;
        Assert.IsTrue(join.NativeFallback);
        Assert.IsTrue(string.IsNullOrEmpty(join.ControllerHash));
        Assert.IsNull(client.Session.VerifiedControllerSource);
        Assert.IsFalse(fixture.Host.Players.Values.Single().Node.HasScriptedMovement);
    }

    [TestMethod]
    public void Join_UsesCapturedSourceAndPreInitTransform()
    {
        const string controller = """
            local initial = 0
            function on_init(player)
                initial = player.x
                player.x = player.x + 1
            end
            function on_update(player, input, dt) player.mode_label = tostring(initial) end
            """;
        string root = WriteScripts("return { game = { player_script = 'Core/Custom.lua' } }", "Custom.lua", controller);
        try
        {
            using var fixture = new Fixture(root);
            using var client = fixture.Connect("PreInit");
            var join = client.Session.LocalJoinInfo!;
            Assert.AreEqual(join.InitX!.Value + 1f, join.SpawnX);
            Assert.AreEqual(controller, client.Session.VerifiedControllerSource);
            File.WriteAllText(Path.Combine(root, "Core", "Custom.lua"), "error('replacement')");
            LuaMainThread.MarkMainThread();
            using var lua = new LuaState();
            var player = new PlayerNode("client") { Position = new(join.InitX.Value, join.InitY!.Value, join.InitZ!.Value) };
            player.BindWorld(null, lua, controllerSource: client.Session.VerifiedControllerSource);
            Assert.AreEqual(join.SpawnX, player.Position.X);
            player.Step(new PlayerInputSnapshot(), 1f / 60f);
            Assert.AreEqual(fixture.Host.Players.Values.Single().Node.Position.X, player.Position.X);
            Assert.IsTrue(player.HasScriptedMovement);
        }
        finally
        {
            RestorePackageScripts();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [TestMethod]
    public void ClientRejectsControllerContentMismatch()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", TestLua.ScriptsRoot));
        try
        {
            string authChallenge = JsonSerializer.Serialize(
                new AuthChallengeResponse(Convert.ToBase64String(new byte[32])),
                JsonOpts);

            var response = new WorldJoinResponse(
                PeerId: 2,
                NetId: 100,
                ActorId: "player:test",
                WorldId: "world",
                Seed: 1,
                WorldHeight: 128,
                SeaLevel: 64f,
                ChunkDepth: 4,
                BiomeRegionSize: 1,
                OrganicBiomeBlending: false,
                SpawnX: 1f,
                SpawnY: 2f,
                SpawnZ: 3f,
                Yaw: 0f,
                Pitch: 0f,
                MovementTickHz: 60,
                AllowClientFlight: false,
                Biomes: null,
                ProtocolVersion: BinarySyncStream.ProtocolVersion,
                ControllerPath: "Core/Player.lua",
                ControllerHash: "deadbeef",
                MovementTuning: MovementTuning.FromSettings(EngineSettings.Default));

            string joinJson = JsonSerializer.Serialize(response, JsonOpts);
            using var transport = new FakeServerTransport(authChallenge, joinJson);
            using var session = new MultiplayerClientSession(transport);

            var joinTask = session.JoinAsync("MismatchClient");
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
                Assert.Fail("A controller content mismatch must reject the join.");
            }
            catch (InvalidOperationException ex)
            {
                StringAssert.Contains(ex.Message, "content mismatch");
                StringAssert.Contains(ex.Message, "Refusing to enable prediction");
            }

            Assert.IsTrue(transport.Disconnected,
                "The client should disconnect from a server with mismatched controller content.");
            Assert.IsNull(session.LocalJoinInfo);
        }
        finally
        {
            RestorePackageScripts();
        }
    }

    [TestMethod]
    public void ServerUsesExplicitInitControllerOverride()
    {
        const string init = """
            return {
                game = {
                    player_script = "Core/Explicit.lua",
                },
            }
            """;
        const string controller = """
            function on_init(player)
                player.walk_speed = 3.0
                player.mode_label = "explicit"
            end

            function on_update(player, input, dt)
                player.vy = 0.0
                player:move_and_slide(dt, player.step_height)
            end

            function on_capture_state(player)
                return {}
            end

            function on_restore_state(player, snapshot)
            end
            """;

        string scriptsRoot = WriteScripts(init, "Explicit.lua", controller);
        try
        {
            using var fixture = new Fixture(scriptsRoot, settings => settings with
            {
                PlayerScript = "Core/EngineChoice.lua",
            });
            using var client = fixture.Connect("InitOverride");

            var join = client.Session.LocalJoinInfo;
            Assert.IsNotNull(join);
            Assert.AreEqual("Core/Explicit.lua", join!.ControllerPath);

            var session = fixture.Host.Players.Values.Single();
            Assert.IsTrue(session.Node.HasScriptedMovement,
                "The server must bind the controller selected by init.lua, not the engine.toml path.");
            Assert.AreEqual("explicit", session.Node.ModeLabel);
        }
        finally
        {
            RestorePackageScripts();
            try { Directory.Delete(scriptsRoot, true); } catch { }
        }
    }
}
