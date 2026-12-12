using System.Diagnostics;
using LunarRay.Core;
using LunarRay.Core.IO;
using LunarRay.Core.Networking;
using LunarRay.FileSystem;
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Editor.Tests;

/// <summary>
/// Regression coverage for PR #25 review findings: server player controllers must own a unique,
/// session-derived Lua namespace, release it when the session ends or a load fails, and initialize
/// only after the authoritative spawn transform has been applied.
/// </summary>
[TestClass]
public sealed class ServerControllerNamespaceTests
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
        public readonly string Data = Path.Combine(Path.GetTempPath(), "lunarray_namespace_" + Guid.NewGuid().ToString("N"));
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
                worldId: "controller_namespace_" + Guid.NewGuid().ToString("N"),
                seedOverride: 4242,
                newWorld: true,
                isDedicated: true);
        }

        public Client Connect(string name, PlayerIdentity? identity = null)
        {
            identity ??= PlayerIdentity.CreateEphemeral();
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

        public void Move(Client client, float forward)
        {
            client.Session.SendInput(forward, 0f, 0f, 0f, jump: false, sprint: false, crouch: false, dt: StepDt);
            Network.PumpAll();
            Host.Tick(StepDt);
            client.Session.Pump();
        }

        public void Disconnect(Client client)
        {
            client.Peer.DisconnectPeer(LoopbackNetwork.ServerId);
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

    private static int ParseStepLabel(PlayerNode player)
        => int.TryParse(player.ModeLabel, out int steps) ? steps : -1;

    private const string CounterController = """
        local steps = 0

        function on_init(player)
            steps = 0
            player.mode_label = "0"
            player.vy = 0.0
        end

        function on_update(player, input, dt)
            if input.forward > 0 then
                steps = steps + 1
            end
            player.mode_label = tostring(steps)
            player.vy = 0.0
            player:move_and_slide(dt, player.step_height)
        end
        """;

    private const string SpawnProbeController = """
        local spawn = { x = 0.0, y = 0.0, z = 0.0 }

        function on_init(player)
            spawn.x = player.x
            spawn.y = player.y
            spawn.z = player.z
        end

        function on_update(player, input, dt)
            player.vy = 0.0
            player:move_and_slide(dt, player.step_height)
        end

        function on_capture_state(player)
            return { x = spawn.x, y = spawn.y, z = spawn.z }
        end

        function on_restore_state(player, snapshot)
        end
        """;

    [TestMethod]
    [DataRow("Alice", "Alice")]
    [DataRow("a-b", "a_b")]
    public void DuplicateOrSanitizedDisplayNames_KeepControllerStateIsolated(string firstName, string secondName)
    {
        string scriptsDir = WriteController("Counter.lua", CounterController);
        try
        {
            using var fixture = new Fixture(settings => settings with { PlayerScript = "Core/Counter.lua" });
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsDir));

            using var alice = fixture.Connect(firstName);
            using var bob = fixture.Connect(secondName);

            var alicePlayer = fixture.Host.Players[alice.PeerId].Node;
            var bobPlayer = fixture.Host.Players[bob.PeerId].Node;

            // Only Alice supplies forward input. If the two sessions shared a controller namespace,
            // Bob's label would advance with Alice's shared counter.
            for (int i = 0; i < 30; i++)
                fixture.Move(alice, 1f);

            Assert.IsGreaterThan(0, ParseStepLabel(alicePlayer),
                "Alice's controller should advance from her own inputs.");
            Assert.AreEqual(0, ParseStepLabel(bobPlayer),
                "Bob's controller state must not be mutated by Alice's inputs.");
        }
        finally
        {
            RestorePackageScripts(scriptsDir);
        }
    }

    [TestMethod]
    public void JoinDisconnectChurn_ReleasesControllerNamespaces()
    {
        string scriptsDir = WriteController("Counter.lua", CounterController);
        try
        {
            using var fixture = new Fixture(settings => settings with { PlayerScript = "Core/Counter.lua" });
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsDir));

            int baseline = fixture.Host.Lua.NamespaceCount;

            for (int i = 0; i < 5; i++)
            {
                using var client = fixture.Connect("Churn");

                Assert.IsGreaterThan(baseline, fixture.Host.Lua.NamespaceCount,
                    "A live controller should own a namespace.");

                fixture.Disconnect(client);

                Assert.IsFalse(fixture.Host.Players.ContainsKey(client.PeerId),
                    "Disconnected session must be removed.");
                Assert.AreEqual(baseline, fixture.Host.Lua.NamespaceCount,
                    "Disconnect must release the controller namespace instead of retaining it.");
            }
        }
        finally
        {
            RestorePackageScripts(scriptsDir);
        }
    }

    [TestMethod]
    public void ControllerOnInit_RunsAfterAuthoritativeSpawnTransformIsApplied()
    {
        string scriptsDir = WriteController("SpawnProbe.lua", SpawnProbeController);
        try
        {
            using var fixture = new Fixture(settings => settings with { PlayerScript = "Core/SpawnProbe.lua" });
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsDir));

            var identity = PlayerIdentity.CreateEphemeral();
            try
            {
                // Pre-seed a saved transform so the server's spawn application is distinguishable
                // from PlayerNode's construction default (24, 12, 24).
                string actorId = $"player:{identity.PlayerId}";
                var transform = new Dictionary<IOTableKey, IOValue>
                {
                    [IOTableKey.FromString("x")] = IOValue.FromNumber(64.0),
                    [IOTableKey.FromString("y")] = IOValue.FromNumber(48.0),
                    [IOTableKey.FromString("z")] = IOValue.FromNumber(80.0),
                    [IOTableKey.FromString("yaw")] = IOValue.FromNumber(0.25),
                    [IOTableKey.FromString("pitch")] = IOValue.FromNumber(-0.10),
                };
                Assert.IsTrue(fixture.Host.PlayerDataStore.SetSection(actorId, "transform", IOValue.FromTable(transform)),
                    "The saved transform fixture should be stored.");

                using var client = fixture.Connect("SpawnProbe", identity);
                var player = fixture.Host.Players[client.PeerId].Node;

                Assert.AreEqual(64f, player.Position.X, 0.01f, "Server must apply the saved transform.");
                Assert.AreEqual(48f, player.Position.Y, 0.01f, "Server must apply the saved transform.");
                Assert.AreEqual(80f, player.Position.Z, 0.01f, "Server must apply the saved transform.");

                var snapshot = player.CaptureControllerState();
                Assert.IsNotNull(snapshot, "Spawn probe controller must expose its init snapshot.");
                Assert.AreEqual(player.Position.X, (float)snapshot.Get("x").Number, 0.001f,
                    "on_init must observe the applied spawn X, not the node default.");
                Assert.AreEqual(player.Position.Y, (float)snapshot.Get("y").Number, 0.001f,
                    "on_init must observe the applied spawn Y, not the node default.");
                Assert.AreEqual(player.Position.Z, (float)snapshot.Get("z").Number, 0.001f,
                    "on_init must observe the applied spawn Z, not the node default.");
            }
            finally
            {
                identity.Dispose();
            }
        }
        finally
        {
            RestorePackageScripts(scriptsDir);
        }
    }

    [TestMethod]
    public void ReloadedController_UsesFreshNamespaceAndFailedLoadReleasesIt()
    {
        LuaMainThread.MarkMainThread();
        using var lua = new LuaState();
        int baseline = lua.NamespaceCount;
        var player = new PlayerNode("ReloadProbe");

        const string withHooks = """
            function on_init(player) end
            function on_update(player, input, dt) end
            function on_capture_state(player) return {} end
            function on_restore_state(player, snapshot) end
            """;
        Assert.IsTrue(player.BindLuaSource(lua, withHooks, "with_hooks.lua"));
        Assert.IsTrue(player.SupportsStateSnapshot, "Controller with both hooks should support snapshots.");
        Assert.AreEqual(baseline + 1, lua.NamespaceCount);

        const string withoutHooks = """
            function on_init(player) end
            function on_update(player, input, dt) end
            """;
        Assert.IsTrue(player.BindLuaSource(lua, withoutHooks, "without_hooks.lua"));
        Assert.IsFalse(player.SupportsStateSnapshot,
            "A replacement without hooks must not inherit the previous controller's hooks.");
        Assert.AreEqual(baseline + 1, lua.NamespaceCount,
            "Replacing a controller should release its previous namespace.");

        Assert.IsNull(PlayerScriptHost.TryLoadFromSource(
            lua, "ReloadProbe", "this is not valid lua", "broken.lua", "broken#1"));
        Assert.AreEqual(baseline + 1, lua.NamespaceCount,
            "A failed load must not retain its partially-initialized namespace.");

        player.ReleaseScript();
        Assert.AreEqual(baseline, lua.NamespaceCount,
            "Releasing the controller must unregister its namespace.");
    }
}
