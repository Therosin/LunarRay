using System.Diagnostics;
using LunarRay.Core;
using LunarRay.Core.IO;
using LunarRay.Core.Networking;
using LunarRay.FileSystem;
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Editor.Tests;

internal sealed class GameplayHostFixture : IDisposable
{
    private const float StepDt = 1f / 60f;

    internal sealed class Client : IDisposable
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

    public readonly string Data = Path.Combine(Path.GetTempPath(), "lunarray_host_" + Guid.NewGuid().ToString("N"));
    public LoopbackNetwork Network { get; private set; } = new();
    public ServerWorldHost Host { get; private set; }
    public readonly EngineSettings Settings;
    private readonly string _worldId = "gameplay_" + Guid.NewGuid().ToString("N");

    public GameplayHostFixture(Func<EngineSettings, EngineSettings>? customize = null)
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

        Host = Start(true);
    }

    private ServerWorldHost Start(bool newWorld) => ServerWorldHost.Create(
            Network.Server,
            Settings,
            Data,
            worldId: _worldId,
            seedOverride: 4242,
            newWorld: newWorld,
            isDedicated: true);

    public void Restart()
    {
        Assert.IsTrue(Host.SaveWorld(out var error), error);
        Host.Dispose();
        Network.Dispose();
        Network = new LoopbackNetwork();
        Host = Start(false);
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
