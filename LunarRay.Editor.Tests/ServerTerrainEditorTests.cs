using System.Diagnostics;
using System.Numerics;
using LunarRay.Core;
using LunarRay.Core.Networking;
using LunarRay.Core.World;
using LunarRay.Core.World.Streaming;
using LunarRay.FileSystem;
using LunarRay.Lua;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class ServerTerrainEditorTests
{
    private sealed class Fixture : IDisposable
    {
        public readonly string Data = Path.Combine(Path.GetTempPath(), "lunarray_editor_" + Guid.NewGuid().ToString("N"));
        public readonly LoopbackNetwork Network = new();
        public readonly ServerWorldHost Host;

        public Fixture()
        {
            LuaMainThread.MarkMainThread();
            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", TestLua.AssetsRoot));
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", TestLua.ScriptsRoot));
            Host = ServerWorldHost.Create(
                Network.Server,
                EngineSettings.Default with { SaveOnExit = false, AutosaveIntervalSeconds = 0 },
                Data,
                worldId: "EditorTest",
                newWorld: true,
                enableScaffold: false);
        }

        public void Pump(MultiplayerClientSession client, Task? until = null, int timeoutMs = 5000)
        {
            var watch = Stopwatch.StartNew();
            do
            {
                Network.PumpAll();
                Host.Tick(0.01f);
                client.Pump();
                Thread.Sleep(1);
            }
            while (until is not null && !until.IsCompleted && watch.ElapsedMilliseconds < timeoutMs);
            if (until is not null)
                Assert.IsTrue(until.IsCompleted, "Network operation timed out.");
        }

        public void Dispose()
        {
            Host.Dispose();
            Network.Dispose();
            try { if (Directory.Exists(Data)) Directory.Delete(Data, true); } catch { }
        }
    }

    private static (Fixture Fixture, MultiplayerClientSession Client, long PeerId) Connect()
    {
        var fixture = new Fixture();
        var peer = fixture.Network.ConnectClient();
        var client = new MultiplayerClientSession(peer);
        var joining = client.JoinAsync("Editor");
        fixture.Pump(client, joining);
        client.SendClientReady();
        fixture.Pump(client);
        return (fixture, client, peer.LocalPeerId);
    }

    private static void AimAtSolidChunk(Fixture fixture, long peerId)
    {
        var streamer = fixture.Host.Streamer;
        Assert.IsNotNull(streamer);
        streamer.ConfigureStreamingWorld(
            new Dictionary<string, BiomeAssetDefinition> { { "plains", new() { Name = "Plains" } } },
            new TemplateCatalog(), 1, chunkDepth: 4);

        var player = fixture.Host.Players[peerId].Node;
        var chunk = new EditableOctreeWorld(OctreeCellState.Solid);
        chunk.Root.SetBlockId("stone");
        streamer.RegisterChunkWorldForStreaming(new OctreeChunkCoord(0, 0, 0), chunk);
        player.Position = new Vector3(8f, 17f, 8f);
        player.Pitch = -1.5f;
    }

    [TestMethod]
    public void EditorOperationsValidateAndRespectTheGenericGate()
    {
        var (fixture, client, peerId) = Connect();
        using var _ = fixture;
        using var __ = client;
        AimAtSolidChunk(fixture, peerId);

        Assert.IsFalse(fixture.Host.EditTerrain(peerId, new("push_corner", 4)).Ok);
        var badCorner = fixture.Host.EditTerrain(peerId,
            new("push_corner", 4, BlockId: "stone", DeltaX: 0.125f, Corner: "NotACorner"));
        Assert.IsFalse(badCorner.Ok);
        StringAssert.Contains(badCorner.Error!, "corner");

        var undo = fixture.Host.EditTerrain(peerId, new("undo", 4));
        Assert.IsFalse(undo.Ok);
        StringAssert.Contains(undo.Error!, "not available");

        // Editor-only operations pass through the generic permission gate.
        fixture.Host.Lua.Global.DoString("""
            Server.On('world.before_edit', function(e)
                e.cancel = true
                e.reason = 'editor disabled'
            end, 'editor_test')
            """);
        var denied = fixture.Host.EditTerrain(peerId, new("paint", 4, BlockId: "stone", SingleFace: true));
        Assert.IsFalse(denied.Ok);
        Assert.AreEqual("editor disabled", denied.Error);
        fixture.Host.Lua.Global.DoString("Server.ClearOwner('editor_test')");

        var painted = fixture.Host.EditTerrain(peerId, new("paint", 4, BlockId: "stone", SingleFace: true));
        Assert.IsTrue(painted.Ok, painted.Error);

        var covered = fixture.Host.EditTerrain(peerId, new("cover", 4));
        Assert.IsTrue(covered.Ok, covered.Error);

        // General place/break gameplay is not gated by the editor permission hook.
        fixture.Host.Lua.Global.DoString("""
            Server.On('world.before_edit', function(e)
                e.cancel = true
            end, 'editor_test')
            """);
        var broken = fixture.Host.EditTerrain(peerId, new("break", 4));
        Assert.IsTrue(broken.Ok, broken.Error);
        fixture.Host.Lua.Global.DoString("Server.ClearOwner('editor_test')");
    }

    [TestMethod]
    public void SculptOperationsReachTheAuthoritativeStreamer()
    {
        var (fixture, client, peerId) = Connect();
        using var _ = fixture;
        using var __ = client;
        AimAtSolidChunk(fixture, peerId);

        var face = fixture.Host.EditTerrain(peerId, new("push_face", 4, BlockId: "stone", Delta: -0.125f));
        Assert.IsTrue(face.Ok, face.Error);

        var corner = fixture.Host.EditTerrain(peerId, new("push_corner", 4,
            BlockId: "stone", DeltaX: 0.125f, Corner: "TopLeftFront"));
        Assert.IsTrue(corner.Ok, corner.Error);

        var effect = fixture.Host.EditTerrain(peerId, new("effect", 4));
        Assert.IsTrue(effect.Ok, effect.Error);
    }
}
