/**
 * Copyright (C) 2026 Theros <https://github.com/therosin>
 *
 * This file is part of LunarRay.
 *
 * LunarRay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 */

using LunarRay.Core;
using LunarRay.Core.Networking;
using LunarRay.FileSystem;
using LunarRay.Lua;
using LunarRay.Core.World.Content;
using System.Numerics;
using LunarRay.Core.Entities;
using LunarRay.Core.Access;
using LunarRay.Core.World;
using LunarRay.Core.World.Streaming;

namespace LunarRay.Tests;

[TestClass]
public sealed class ServerLuaControlTests
{
    [TestMethod]
    public void ServerTimers_RunOnMainThread_AndStopAfterDisposal_SaveEventsPersistKeys()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", TestPaths.FindAssetsPath()));
        string data = Path.Combine(Path.GetTempPath(), "lunarray_lifetime_" + Guid.NewGuid().ToString("N"));
        int callbacks = 0;
        using var network = new LoopbackNetwork();
        try
        {
            var host = ServerWorldHost.Create(network.Server,
                EngineSettings.Default with { AutosaveIntervalSeconds = 0, SaveOnExit = false },
                data, newWorld: true, enableScaffold: false);
            host.Lua.RegisterFunction("RecordTimer", new Action(() =>
            {
                Assert.IsTrue(LuaMainThread.IsMainThread);
                callbacks++;
            }));
            host.Lua.Global.DoString("""
                Tasks.set_interval(function() RecordTimer() end, 1)
                saves = 0
                Server.On('world.saving', function(e)
                    GameKeys.Create('server_test_state', 0):SetValue(42)
                end)
                Server.On('world.saved', function(e) saves = saves + 1 end)
                """);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (callbacks == 0 && clock.ElapsedMilliseconds < 2000)
            { host.Tick(0.01f); Thread.Sleep(5); }
            Assert.IsGreaterThan(0, callbacks);
            Assert.IsTrue(host.SaveWorld(out var error), error);
            Assert.AreEqual(1d, host.Lua.Global.Globals.Get("saves").Number);
            using (var secondNetwork = new LoopbackNetwork())
            using (var other = ServerWorldHost.Create(secondNetwork.Server,
                EngineSettings.Default with { AutosaveIntervalSeconds = 0, SaveOnExit = false },
                data, worldId: "other", newWorld: true, enableScaffold: false))
            {
                other.Lua.Global.DoString("assert(GameKeys.Get('server_test_state') == nil)");
                host.Lua.Global.DoString("assert(GameKeys.Get('server_test_state'):GetValue() == 42)");
            }
            host.Dispose();
            // Simulate an existing server save using the old data-root key path.
            File.Move(host.Persistence.GetGameKeysPath(), Path.Combine(data, "game_keys.json"));
            int countAtDispose = callbacks;
            Thread.Sleep(30);
            LuaMainThread.RunQueued();
            Assert.AreEqual(countAtDispose, callbacks);
            using var restored = ServerWorldHost.Create(network.Server,
                EngineSettings.Default with { AutosaveIntervalSeconds = 0, SaveOnExit = false },
                data, enableScaffold: false);
            restored.Lua.Global.DoString("assert(GameKeys.Get('server_test_state'):GetValue() == 42)");
            Assert.IsTrue(File.Exists(restored.Persistence.GetGameKeysPath()), "Legacy keys must migrate into the world directory.");
        }
        finally { if (Directory.Exists(data)) Directory.Delete(data, true); }
    }

    [TestMethod]
    public void AdmissionRejectsBeforeAllocation_ThenPlayerHandleCanSelectSpawn()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", TestPaths.FindAssetsPath()));
        string data = Path.Combine(Path.GetTempPath(), "lunarray_admission_" + Guid.NewGuid().ToString("N"));
        try
        {
            using var network = new LoopbackNetwork();
            using var host = ServerWorldHost.Create(network.Server,
                EngineSettings.Default with { AutosaveIntervalSeconds = 0, SaveOnExit = false },
                data, newWorld: true, enableScaffold: false);
            host.Lua.Global.DoString("""
                Server.On('player.connecting', function(e)
                    assert(e.playerId ~= nil and e.actorId ~= nil)
                    e.cancel = true; e.reason = 'invite required'
                end, 'gate')
                """);
            using var peer = network.ConnectClient();
            using var client = new MultiplayerClientSession(peer);
            void Pump(Task task)
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (!task.IsCompleted && clock.ElapsedMilliseconds < 5000)
                {
                    network.PumpAll(); host.Tick(0.016f); client.Pump(); Thread.Sleep(1);
                }
                Assert.IsTrue(task.IsCompleted);
            }
            var rejected = client.JoinAsync("Alice");
            Pump(rejected);
            Assert.IsTrue(rejected.IsFaulted);
            Assert.HasCount(0, host.Players);
            host.Lua.Global.DoString("""
                Server.ClearOwner('gate')
                Server.On('player.spawned', function(e)
                    savedPlayer = e.player
                    assert(e.player:IsValid())
                    e.player:Teleport(10, 100, 20)
                    e.player:ConfigureMovement(3, 1, 0, 24)
                end)
                """);
            var accepted = client.JoinAsync("Alice");
            Pump(accepted);
            var joined = accepted.GetAwaiter().GetResult();
            Assert.AreEqual(10f, joined.SpawnX);
            Assert.AreEqual(100f, joined.SpawnY);
            Assert.AreEqual(3f, host.Players.Values.Single().Node.WalkSpeed);
            host.Lua.Global.DoString("assert(#Server.GetPlayers() == 1 and savedPlayer:GetName() == 'Alice')");
            var registry = host.Streamer?.ContentRegistry ?? throw new AssertFailedException("Expected server content registry.");
            registry.RegisterPrefab(new PrefabDefinition
            {
                Id = "interaction_probe",
                Script = new ScriptSpec
                {
                    Source = "function use(ctx) ctx.state.actor = ctx.actor end",
                    Events = new Dictionary<string, string> { ["on_interact"] = "use" },
                },
            }, host.Lua);
            var target = host.EntityManager.Spawn("interaction_probe", new Vector3(10, 100, 20), ownerId: joined.ActorId);
            target.VisualLabel = new string('x', 120000); // Exercise multi-envelope snapshots.
            client.SendClientReady();
            network.PumpAll(); host.Tick(0.01f); client.Pump();
            host.Lua.Global.DoString("""
                Server.On('player.before_interact', function(e) error('reject on policy error') end, 'interaction_gate')
                """);
            var deniedAction = client.InteractAsync(target.EntityId);
            Pump(deniedAction);
            Assert.IsFalse(deniedAction.GetAwaiter().GetResult().Ok);
            Assert.IsTrue(target.StateTable!.Get("actor").IsNil());
            host.Lua.Global.DoString("Server.ClearOwner('interaction_gate')");
            var acceptedAction = client.InteractAsync(target.EntityId);
            Pump(acceptedAction);
            Assert.IsTrue(acceptedAction.GetAwaiter().GetResult().Ok);
            Assert.AreEqual(joined.ActorId, target.StateTable.Get("actor").String);
            network.PumpAll(); host.Tick(0.01f); client.Pump();
            Assert.IsTrue(client.EntityStates.ContainsKey(target.EntityId));
            Assert.AreEqual(120000, client.EntityStates[target.EntityId].Label!.Length);
            using var replicaLua = new LuaState();
            var replicas = new EntityManager(registry, new AccessManager(), new ObjectsNode(), replicaLua);
            client.BindEntities(replicas);
            Assert.AreEqual(target.Position, replicas.Get(target.EntityId)!.Position);
            Assert.IsNull(replicas.Get(target.EntityId)!.PrefabScript, "Remote replicas must not execute authoritative scripts.");
            network.Server.Send(peer.LocalPeerId, "LunarRay:Snapshots", "part", System.Text.Encoding.UTF8.GetBytes("not json"));
            network.PumpAll(); client.Pump(); // A malformed snapshot cannot terminate client polling.
            target.VisualLabel = new string('x', 25 * 1024 * 1024);
            host.Tick(0.01f); network.PumpAll(); client.Pump();
            long beforeOversizeRetries = GC.GetAllocatedBytesForCurrentThread();
            for (int retry = 0; retry < 3; retry++) host.Tick(0.01f);
            Assert.IsLessThan(2L * 1024 * 1024, GC.GetAllocatedBytesForCurrentThread() - beforeOversizeRetries,
                "Unchanged oversized snapshots must not be serialized/encoded on every tick.");
            Assert.AreEqual(120000, client.EntityStates[target.EntityId].Label!.Length,
                "An oversized snapshot leaves the last valid replica intact.");
            target.VisualLabel = new string('x', 120000);
            var savedScale = target.VisualScale;
            target.VisualLabel = "invalid snapshot must not replace last valid state";
            target.VisualScale = new Vector3(float.NaN, 1, 1);
            host.Tick(0.01f); network.PumpAll(); client.Pump();
            Assert.AreEqual(120000, client.EntityStates[target.EntityId].Label!.Length);
            Assert.AreEqual(savedScale.X, client.EntityStates[target.EntityId].VisualScale[0]);
            target.VisualScale = savedScale;
            target.VisualLabel = new string('x', 120000);
            using var latePeer = network.ConnectClient();
            using var lateClient = new MultiplayerClientSession(latePeer);
            var lateJoin = lateClient.JoinAsync("Bob");
            var lateClock = System.Diagnostics.Stopwatch.StartNew();
            while (!lateJoin.IsCompleted && lateClock.ElapsedMilliseconds < 5000)
            { network.PumpAll(); host.Tick(0.01f); client.Pump(); lateClient.Pump(); Thread.Sleep(1); }
            Assert.IsTrue(lateJoin.IsCompletedSuccessfully);
            network.PumpAll(); host.Tick(0.01f); client.Pump(); lateClient.Pump();
            Assert.IsTrue(lateClient.EntityStates.ContainsKey(target.EntityId), "Late join receives existing entities.");
            host.Lua.Global.DoString("""
                Server.On('entity.replicating', function(e)
                    if e.player:GetName() == 'Bob' then e.cancel = true end
                end, 'visibility')
                """);
            host.Tick(0.01f); network.PumpAll(); client.Pump(); lateClient.Pump();
            Assert.IsFalse(lateClient.EntityStates.ContainsKey(target.EntityId));
            Assert.IsTrue(client.EntityStates.ContainsKey(target.EntityId));
            host.Lua.Global.DoString("Server.ClearOwner('visibility')");
            host.Tick(0.01f); network.PumpAll(); client.Pump(); lateClient.Pump();
            Assert.IsTrue(lateClient.EntityStates.ContainsKey(target.EntityId));
            target.Position = new Vector3(11, 100, 20);
            var stableReplica = replicas.Get(target.EntityId);
            var stableHandle = replicas.GetHandle(stableReplica!);
            host.Tick(0.01f); network.PumpAll(); client.Pump(); lateClient.Pump();
            Assert.AreSame(stableReplica, replicas.Get(target.EntityId));
            Assert.IsTrue(stableHandle.IsValid());
            Assert.AreEqual(11f, client.EntityStates[target.EntityId].Position[0]);
            Assert.AreEqual(11f, replicas.Get(target.EntityId)!.Position.X);
            host.EntityManager.Destroy(target.EntityId);
            host.Tick(0.01f); network.PumpAll(); client.Pump(); lateClient.Pump();
            Assert.IsFalse(client.EntityStates.ContainsKey(target.EntityId));
            Assert.IsFalse(lateClient.EntityStates.ContainsKey(target.EntityId));
            Assert.IsNull(replicas.Get(target.EntityId));
            var terrainCoord = new OctreeChunkCoord(0, 0, 0);
            var terrain = host.Streamer!.EditableWorld;
            terrain.Root.ForceLeafState(OctreeCellState.Solid);
            host.Streamer.MarkMeshDirty();
            host.Tick(0.01f); network.PumpAll(); client.Pump(); lateClient.Pump();
            Assert.IsTrue(client.ChunkStates.ContainsKey(terrainCoord));
            Assert.AreEqual(terrain.ComputeDeterministicStateHash(),
                LunarRay.Core.Persistence.OctreeBinaryCodec.Deserialize(client.ChunkStates[terrainCoord]).ComputeDeterministicStateHash());
            var replicaTerrain = new OctreeChunkStreamer();
            client.BindTerrain(replicaTerrain);
            Assert.AreEqual(terrain.ComputeDeterministicStateHash(), replicaTerrain.EditableWorld.ComputeDeterministicStateHash());
            Assert.IsFalse(replicaTerrain.EnableFluidSimulation);
            var playerNode = host.Players[joined.PeerId].Node;
            playerNode.Position = new Vector3(8, 4, 24);
            playerNode.Yaw = -MathF.PI / 2;
            playerNode.Pitch = 0;
            host.Lua.Global.DoString("""
                Server.On('world.before_break', function(e)
                    assert(e.player:GetName() == 'Alice' and e.size > 0)
                    e.cancel = true; e.reason = 'protected'
                end, 'terrain_rules')
                """);
            string beforeEdit = terrain.ComputeDeterministicStateHash();
            var deniedEdit = client.EditTerrainAsync("break", 4);
            Pump(deniedEdit);
            Assert.IsFalse(deniedEdit.Result.Ok);
            Assert.AreEqual("protected", deniedEdit.Result.Error);
            Assert.AreEqual(beforeEdit, terrain.ComputeDeterministicStateHash());
            host.Lua.Global.DoString("Server.ClearOwner('terrain_rules')");
            var acceptedEdit = client.EditTerrainAsync("break", 4);
            Pump(acceptedEdit);
            Assert.IsTrue(acceptedEdit.Result.Ok, acceptedEdit.Result.Error);
            Assert.AreNotEqual(beforeEdit, terrain.ComputeDeterministicStateHash());
            network.PumpAll(); client.Pump(); lateClient.Pump();
            Assert.AreEqual(terrain.ComputeDeterministicStateHash(), replicaTerrain.EditableWorld.ComputeDeterministicStateHash());
            client.Lua.Global.DoString("Net.Interact('missing', function(ok, err) actionReply = not ok and err ~= nil end)");
            var callbackClock = System.Diagnostics.Stopwatch.StartNew();
            while (client.Lua.Global.Globals.Get("actionReply").IsNil() && callbackClock.ElapsedMilliseconds < 2000)
            { network.PumpAll(); host.Tick(0.01f); client.Pump(); Thread.Sleep(1); }
            Assert.IsTrue(client.Lua.Global.Globals.Get("actionReply").Boolean);
            terrain.Root.ForceLeafState(OctreeCellState.Empty);
            host.Streamer.MarkMeshDirty();
            host.Tick(0.01f); network.PumpAll(); client.Pump(); lateClient.Pump();
            Assert.AreEqual(terrain.ComputeDeterministicStateHash(),
                LunarRay.Core.Persistence.OctreeBinaryCodec.Deserialize(lateClient.ChunkStates[terrainCoord]).ComputeDeterministicStateHash());
            Assert.AreEqual(terrain.ComputeDeterministicStateHash(), replicaTerrain.EditableWorld.ComputeDeterministicStateHash());
            var grid = host.EntityManager.SpawnBuildableGrid("stone", new Vector3(10, 100, 20));
            host.Tick(0.01f); network.PumpAll(); client.Pump(); lateClient.Pump();
            var replicaGrid = replicas.Get(grid.EntityId)?.VoxelGrid;
            Assert.IsNotNull(replicaGrid);
            Assert.AreEqual(grid.VoxelGrid!.World.ComputeDeterministicStateHash(), replicaGrid.World.ComputeDeterministicStateHash());
            var childEntity = host.EntityManager.Spawn("interaction_probe", Vector3.Zero);
            Assert.IsTrue(host.EntityManager.AttachToGrid(childEntity, grid, grid.VoxelGrid.AnchorCell));
            host.Tick(0.01f); network.PumpAll(); client.Pump(); lateClient.Pump();
            Assert.AreEqual(grid.EntityId, replicas.Get(childEntity.EntityId)!.ParentGrid!.EntityId);
            var stableGrid = replicas.Get(grid.EntityId);
            grid.SetTransform(new Vector3(20, 100, 20));
            host.Tick(0.01f); network.PumpAll(); client.Pump(); lateClient.Pump();
            Assert.AreSame(stableGrid, replicas.Get(grid.EntityId));
            Assert.AreSame(replicaGrid, replicas.Get(grid.EntityId)!.VoxelGrid);
            Assert.AreEqual(childEntity.Position, replicas.Get(childEntity.EntityId)!.Position);
            host.Lua.Global.DoString("""
                Server.On('player.before_step', function(e) e.cancel = true end, 'movement')
                """);
            Vector3 frozenPosition = playerNode.Position;
            host.Tick(0.05f);
            Assert.AreEqual(frozenPosition, playerNode.Position);
            host.Lua.Global.DoString("""
                Server.ClearOwner('movement')
                Server.On('player.before_step', function(e)
                    e.overrideVelocity = true; e.vx = 2; e.vy = 0; e.vz = 0
                end, 'movement')
                """);
            host.Tick(0.05f);
            Assert.AreEqual(frozenPosition.X + 0.1f, playerNode.Position.X, 0.001f);
            Assert.AreEqual(frozenPosition.Y, playerNode.Position.Y, 0.001f);
            client.SendInput(0.5f, -0.25f, 0, 0);
            network.PumpAll(); host.Tick(0.01f);
            host.Lua.Global.DoString($"inputPlayer = Server.GetPlayerByPeer({joined.PeerId})");
            host.Lua.Global.DoString("assert(inputPlayer:GetInput().forward == 0.5 and inputPlayer:GetInput().right == -0.25)");
            for (int step = 0; step < 5; step++) host.Tick(0.1f);
            host.Lua.Global.DoString("assert(inputPlayer:GetInput().forward == 0)");
            host.Lua.Global.DoString($"expectedPeer = {joined.PeerId}");
            host.Lua.Global.DoString("""
                aliceHandle = Server.GetPlayerByPeer(expectedPeer)
                assert(aliceHandle and aliceHandle:IsValid())
                Server.On('player.disconnecting', function(e)
                    if e.peerId == expectedPeer then
                        assert(e.player:IsValid())
                        PlayerData.Set(e.actorId, 'departure', {seen=true})
                    end
                end)
                Server.On('player.left', function(e)
                    if e.peerId == expectedPeer then
                        assert(not e.player:IsValid() and not aliceHandle:IsValid())
                        assert(PlayerData.Get(e.actorId, 'departure').seen)
                        sawDeparture = true
                    end
                end)
                """);
            peer.Dispose();
            network.PumpAll(); host.Tick(0.01f);
            Assert.IsTrue(host.Lua.Global.Globals.Get("sawDeparture").Boolean);
        }
        finally { if (Directory.Exists(data)) Directory.Delete(data, true); }
    }

    [TestMethod]
    public void Events_RunInOrder_IsolateErrors_AndRemoveSubscriptions()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", TestPaths.FindAssetsPath()));
        string data = Path.Combine(Path.GetTempPath(), "lunarray_server_lua_" + Guid.NewGuid().ToString("N"));
        try
        {
            using var network = new LoopbackNetwork();
            using var host = ServerWorldHost.Create(network.Server,
                EngineSettings.Default with { AutosaveIntervalSeconds = 0, SaveOnExit = false },
                data, newWorld: true, enableScaffold: false);
            host.Lua.Global.DoString("""
                assert(type(FS) == 'table' and type(GameKeys.Create) == 'function')
                assert(ServerOnly(function() return 'server' end)() == 'server')
                assert(select('#', ClientOnly(function() error('client callback on server') end)()) == 0)
                trace = ''
                Server.On('tick', function(e) trace = trace .. 'a'; observedDt = e.dt end, 'keep')
                local id = Server.On('tick', function(e) trace = trace .. 'x' end)
                assert(Server.Off(id) and not Server.Off(id))
                Server.On('tick', function(e) error('isolated failure') end, 'remove')
                Server.On('tick', function(e) trace = trace .. 'b' end, 'keep')
                Server.On('tick', function(e) trace = trace .. 'x' end, 'remove')
                Server.ClearOwner('remove')
                Server.On('tick', function(e) error('still isolated') end)
                Server.On('tick', function(e) trace = trace .. 'c' end)
                assert(#Server.GetPlayers() == 0)
                assert(Server.GetPlayer('missing') == nil)
                """);
            host.Tick(0.1f);
            Assert.AreEqual("abc", host.Lua.Global.Globals.Get("trace").String);
            Assert.AreEqual(0.1d, host.Lua.Global.Globals.Get("observedDt").Number, 0.00001d);
            host.Lua.Global.DoString("""
                Server.RegisterCommand('round', function(e)
                    assert(e.command == 'round' and e.args[1] == 'start')
                    commandRan = true
                end, 'round_module')
                Server.RegisterCommand('bad', function(e) error('bad command') end)
                """);
            Assert.IsTrue(host.TryExecuteLuaCommand("round start", out var commandError));
            Assert.IsNull(commandError);
            Assert.IsTrue(host.Lua.Global.Globals.Get("commandRan").Boolean);
            Assert.IsTrue(host.TryExecuteLuaCommand("bad", out commandError));
            Assert.IsNotNull(commandError);
            host.Lua.Global.DoString("Server.ClearOwner('round_module')");
            Assert.IsFalse(host.TryExecuteLuaCommand("round start", out _));
            host.Lua.Global.DoString("""
                spawnCount = 0; destroyCount = 0
                Server.On('entity.spawned', function(e) spawnCount = spawnCount + 1 end)
                Server.On('entity.destroying', function(e)
                    destroyCount = destroyCount + 1
                    recursiveDestroy = e.entity:Destroy()
                end)
                """);
            var entity = host.EntityManager.SpawnBuildableGrid("stone", Vector3.Zero);
            Assert.IsTrue(host.EntityManager.Destroy(entity.EntityId));
            Assert.AreEqual(1d, host.Lua.Global.Globals.Get("spawnCount").Number);
            Assert.AreEqual(1d, host.Lua.Global.Globals.Get("destroyCount").Number);
            Assert.AreEqual(MoonSharp.Interpreter.DataType.Boolean, host.Lua.Global.Globals.Get("recursiveDestroy").Type);
            Assert.IsFalse(host.Lua.Global.Globals.Get("recursiveDestroy").Boolean);
        }
        finally
        {
            if (Directory.Exists(data)) Directory.Delete(data, true);
        }
    }
}
