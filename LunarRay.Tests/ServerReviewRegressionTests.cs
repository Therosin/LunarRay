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


using System.Numerics;
using LunarRay.Core;
using LunarRay.Core.Networking;
using LunarRay.Core.Persistence;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.Core.World.Streaming;
using LunarRay.FileSystem;
using LunarRay.Lua;

namespace LunarRay.Tests;

[TestClass]
public sealed class ServerReviewRegressionTests
{
    private sealed class Cleanup(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    [TestMethod]
    public void LuaDisposalAttemptsAllResources_AndFinalizesAfterFailure()
    {
        LuaMainThread.MarkMainThread();
        var lua = new LuaState();
        var order = new List<int>();
        lua.OwnResource(new Cleanup(() => order.Add(1)));
        lua.OwnResource(new Cleanup(() => { order.Add(2); throw new InvalidOperationException("cleanup"); }));
        lua.OwnResource(new Cleanup(() => order.Add(3)));
        Assert.ThrowsExactly<AggregateException>(() => lua.Dispose());
        CollectionAssert.AreEqual(new[] { 3, 2, 1 }, order);
        lua.Dispose();
        Assert.AreEqual(3, order.Count);
        Assert.ThrowsExactly<ObjectDisposedException>(() => lua.CreateTable());
    }

    [TestMethod]
    public void CustomDispatchRejectsMissingContext_AndTerrainRejectsUnsupportedDepth()
    {
        using var fixture = new Fixture();
        fixture.Host.Lua.Global.DoString("""
            assert(not pcall(function() Server.Dispatch('game.invalid',nil) end))
            assert(not pcall(function() Server.Dispatch(nil,{}) end))
            assert(Server.Dispatch('game.valid',{}))
            """);
        using var peer = fixture.Network.ConnectClient();
        using var client = new MultiplayerClientSession(peer);
        var joining = client.JoinAsync("Depth"); fixture.Pump(client, joining);
        client.SendClientReady(); fixture.Pump(client);
        foreach (int depth in new[] { 0, 8 })
        {
            var result = fixture.Host.EditTerrain(peer.LocalPeerId, new("break", depth));
            Assert.IsFalse(result.Ok);
            StringAssert.Contains(result.Error!, "depth 1..7");
        }
    }

    private sealed class Fixture : IDisposable
    {
        public readonly string Data = Path.Combine(Path.GetTempPath(), "lunarray_review_" + Guid.NewGuid().ToString("N"));
        public readonly LoopbackNetwork Network = new();
        public readonly ServerWorldHost Host;
        public Fixture(bool saveOnExit=false)
        {
            LuaMainThread.MarkMainThread();
            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", TestPaths.FindAssetsPath()));
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", TestPaths.FindScriptsPath()));
            Host = ServerWorldHost.Create(Network.Server, EngineSettings.Default with {SaveOnExit=saveOnExit, AutosaveIntervalSeconds=0},
                Data, worldId:"A", newWorld:true, enableScaffold:false);
        }
        public void Pump(MultiplayerClientSession client, Task? until=null)
        {
            var watch=System.Diagnostics.Stopwatch.StartNew();
            do { Network.PumpAll(); Host.Tick(0.01f); client.Pump(); Thread.Sleep(1); }
            while (until is not null && !until.IsCompleted && watch.ElapsedMilliseconds<5000);
            if (until is not null) Assert.IsTrue(until.IsCompleted);
        }
        public void Dispose() { Host.Dispose(); Network.Dispose(); if(Directory.Exists(Data)) Directory.Delete(Data,true); }
    }

    [TestMethod]
    public void SaveCallbacksCannotSwitchWorlds_AndScopedKeysClearWithoutTargetFile()
    {
        using var fixture=new Fixture();
        new WorldPersistenceService(fixture.Data,"B").SaveWorld(out _);
        var host=fixture.Host;
        host.Lua.Global.DoString("""
            GameKeys.Create('only_a',1)
            Server.On('world.saving',function()
                loadAllowed=Save.LoadWorld('B')
                newAllowed=Save.NewGame('B')
                GameKeys.Get('only_a'):SetValue(2)
            end,'save_test')
            """);
        Assert.IsTrue(host.SaveWorld(out var error),error);
        Assert.AreEqual("A",host.Persistence.WorldId);
        Assert.IsFalse(host.Lua.Global.Globals.Get("loadAllowed").Boolean);
        Assert.IsFalse(host.Lua.Global.Globals.Get("newAllowed").Boolean);
        host.Lua.Global.DoString("Server.ClearOwner('save_test')");
        Assert.IsTrue(host.Persistence.LoadWorld("B",out error),error);
        host.Lua.Global.DoString("assert(GameKeys.Get('only_a')==nil)");
    }

    [TestMethod]
    public void SwitchingToExistingWorldImportsLegacyKeysOnlyWhenScopedFileIsMissing()
    {
        using var fixture = new Fixture();
        var legacy = new WorldPersistenceService(fixture.Data, "B");
        Assert.IsTrue(legacy.SaveWorld(out var error), error);
        var keys = new GameKeyRegistry();
        keys.GetOrCreate("legacy", 42, "test");
        legacy.SaveGameKeys(keys);
        Assert.IsTrue(fixture.Host.Persistence.LoadWorld("B", out error), error);
        Assert.AreEqual(42d, fixture.Host.Lua.Global.DoString("return GameKeys.Get('legacy'):GetValue()").Number);
        fixture.Host.Lua.Global.DoString("GameKeys.Get('legacy'):SetValue(99)");
        Assert.IsTrue(fixture.Host.SaveWorld(out error), error);
        Assert.IsTrue(fixture.Host.Persistence.LoadWorld("B", out error), error);
        Assert.AreEqual(99d, fixture.Host.Lua.Global.DoString("return GameKeys.Get('legacy'):GetValue()").Number);
    }

    [TestMethod]
    public void FailedLegacyKeyImportKeepsActiveWorldId()
    {
        using var fixture = new Fixture();
        Assert.IsTrue(new WorldPersistenceService(fixture.Data, "B").SaveWorld(out var error), error);
        string legacy = Path.Combine(fixture.Data, "game_keys.json");
        File.WriteAllBytes(legacy, []);
        using var locked = new FileStream(legacy, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.IsFalse(fixture.Host.Persistence.LoadWorld("B", out error));
        StringAssert.Contains(error!, "game_keys");
        Assert.AreEqual("A", fixture.Host.Persistence.WorldId);
    }

    [TestMethod]
    public void ShutdownPrecedesOneSave_AndZeroDelayLuaTimersRun()
    {
        using var fixture=new Fixture(saveOnExit:true);
        var host=fixture.Host;
        int saves=0;
        host.Persistence.BeforeSave+=()=>saves++;
        host.Lua.Global.DoString("""
            ticks=0
            Tasks.set_timeout(function() ticks=ticks+1 end,0)
            Tasks.set_timeout(function() ticks=ticks+1 end,-1)
            Server.On('shutdown',function() GameKeys.Create('shutdown_flag',true) end)
            """);
        var clock=System.Diagnostics.Stopwatch.StartNew();
        while(host.Lua.Global.Globals.Get("ticks").Number<2 && clock.ElapsedMilliseconds<2000)
        { host.Tick(0.01f); Thread.Sleep(5); }
        Assert.AreEqual(2d,host.Lua.Global.Globals.Get("ticks").Number);
        host.Dispose();
        Assert.AreEqual(1,saves);
        StringAssert.Contains(File.ReadAllText(host.Persistence.GetGameKeysPath()),"shutdown_flag");
    }

    [TestMethod]
    public void InteractionPoliciesReceiveCanonicalId_AndCannotMoveTargetOutOfReach()
    {
        using var fixture=new Fixture();
        using var peer=fixture.Network.ConnectClient();
        using var client=new MultiplayerClientSession(peer);
        var joining=client.JoinAsync("Policy"); fixture.Pump(client,joining);
        var info=joining.GetAwaiter().GetResult();
        var host=fixture.Host;
        var player=host.Players[peer.LocalPeerId].Node;
        var entity=host.EntityManager.SpawnBuildableGrid("stone",player.Position,ownerId:info.ActorId,customId:"Gate");
        client.SendClientReady(); fixture.Pump(client);
        host.Lua.Global.DoString("Server.On('player.before_interact',function(e) seenId=e.entityId; e.cancel=e.entityId=='Gate' end,'gate')");
        var denied=client.InteractAsync(" gate "); fixture.Pump(client,denied);
        Assert.IsFalse(denied.Result.Ok); Assert.AreEqual("Gate",host.Lua.Global.Globals.Get("seenId").String);
        host.Lua.RegisterFunction("MoveTarget",new Action(()=>entity.SetPosition(player.Position+new Vector3(1000,0,0))));
        host.Lua.Global.DoString("Server.ClearOwner('gate'); Server.On('player.before_interact',function(e) MoveTarget() end)");
        var moved=client.InteractAsync("Gate"); fixture.Pump(client,moved);
        Assert.IsFalse(moved.Result.Ok); StringAssert.Contains(moved.Result.Error!,"out of reach");
        var waiting=client.InteractAsync("Gate");
        client.Dispose();
        Assert.IsTrue(SpinWait.SpinUntil(()=>waiting.IsCompleted,1000),"Disposal must settle in-flight action tasks.");
        Assert.IsTrue(waiting.IsCanceled);
    }

    [TestMethod]
    public void MovementCallbackTeleport_RechecksNeighborCollisionChunks()
    {
        using var fixture=new Fixture();
        using var peer=fixture.Network.ConnectClient();
        using var client=new MultiplayerClientSession(peer);
        var joining=client.JoinAsync("Movement"); fixture.Pump(client,joining);
        var host=fixture.Host; var streamer=host.Streamer!; var player=host.Players[peer.LocalPeerId].Node;
        streamer.ConfigureStreamingWorld(new Dictionary<string,BiomeAssetDefinition>{{"plains",new(){Name="Plains"}}},new TemplateCatalog(),1,chunkDepth:4);
        player.Position=new Vector3(8,2,8);
        streamer.RegisterChunkWorldForStreaming(new(0,0,0),new EditableOctreeWorld(OctreeCellState.Empty));
        host.Lua.RegisterFunction("TeleportToUnloadedEdge",new Action(()=>
        {
            streamer.ReloadAllChunksFromPersistence();
            streamer.RegisterChunkWorldForStreaming(new(0,0,0),new EditableOctreeWorld(OctreeCellState.Empty));
            player.Position=new Vector3(15.9f,2,8);
        }));
        host.Lua.Global.DoString("Server.On('player.before_step',function(e) TeleportToUnloadedEdge(); e.overrideVelocity=true; e.vx=3; e.vy=0; e.vz=0 end)");
        client.SendClientReady(); fixture.Pump(client);
        Assert.AreEqual(15.9f,player.Position.X,0.001f);
        Assert.AreEqual(Vector3.Zero,player.Velocity);
    }

    [TestMethod]
    public void TerrainPolicyMovingPlayerOutOfReach_RejectsEdit_AndRestoredEntitiesFireEntitySpawned()
    {
        using var fixture = new Fixture();
        using var peer = fixture.Network.ConnectClient();
        using var client = new MultiplayerClientSession(peer);
        var joining = client.JoinAsync("Reach"); fixture.Pump(client, joining);
        var host = fixture.Host;
        var streamer = host.Streamer!;
        streamer.ConfigureStreamingWorld(new Dictionary<string, BiomeAssetDefinition> { { "plains", new() { Name = "Plains" } } }, new TemplateCatalog(), 1, chunkDepth: 4);
        var player = host.Players[peer.LocalPeerId].Node;
        var chunk = new EditableOctreeWorld(OctreeCellState.Solid);
        chunk.Root.SetBlockId("stone");
        streamer.RegisterChunkWorldForStreaming(new(0, 0, 0), chunk);
        player.Position = new Vector3(8f, 17f, 8f);
        player.Pitch = -1.5f;
        client.SendClientReady(); fixture.Pump(client);

        host.Lua.RegisterFunction("MovePlayerFar", new Action(() => player.Position = new Vector3(500f, 17f, 500f)));
        host.Lua.Global.DoString("Server.On('world.before_break', function(e) MovePlayerFar() end, 'reach_test')");
        var rejected = host.EditTerrain(peer.LocalPeerId, new("break", 4));
        Assert.IsFalse(rejected.Ok);
        StringAssert.Contains(rejected.Error!, "out of reach");

        // Verify persisted entities restored during startup trigger entity.spawned after Server/main.lua subscribes
        var spawned = host.EntityManager.SpawnBuildableGrid("stone", new Vector3(1, 2, 3), customId: "RestoredBox");
        Assert.IsNotNull(spawned);
        Assert.IsTrue(host.SaveWorld(out string? err), err);

        string tempScripts = Path.Combine(Path.GetTempPath(), "lunarray_startup_evt_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(tempScripts, "Server"));
        try
        {
            File.WriteAllText(Path.Combine(tempScripts, "Server", "main.lua"), """
                startupSpawnedIds = {}
                Server.On('entity.spawned', function(e)
                    table.insert(startupSpawnedIds, e.entity:GetId())
                end)
                Save.LoadWorld('A')
                """);
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", tempScripts));
            using var net2 = new LoopbackNetwork();
            using var host2 = ServerWorldHost.Create(
                net2.Server,
                EngineSettings.Default with { SaveOnExit = false, AutosaveIntervalSeconds = 0 },
                fixture.Data,
                worldId: "A",
                newWorld: false,
                enableScaffold: false);
            var count = host2.Lua.Global.DoString("local n=0; for _,id in ipairs(startupSpawnedIds) do if id=='RestoredBox' then n=n+1 end end return n").Number;
            Assert.AreEqual(1d, count, "A replacement restored during startup must only be announced once.");
        }
        finally
        {
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", TestPaths.FindScriptsPath()));
            if (Directory.Exists(tempScripts)) Directory.Delete(tempScripts, recursive: true);
        }
    }

    [TestMethod]
    public void NewGame_WithScopedGameKeys_PreservesAuthoredInitialGameKeys()
    {
        LuaMainThread.MarkMainThread();
        string tempAssets = Path.Combine(Path.GetTempPath(), "lunarray_initkeys_assets_" + Guid.NewGuid().ToString("N"));
        string tempData = Path.Combine(Path.GetTempPath(), "lunarray_initkeys_data_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(tempAssets, "InitialData"));
        Directory.CreateDirectory(tempData);
        try
        {
            var seedReg = new GameKeyRegistry();
            seedReg.GetOrCreate("starter_quest", 42, "initial");
            var seedPersistence = new WorldPersistenceService(tempAssets, "seed");
            seedPersistence.SaveGameKeys(seedReg);
            File.Move(Path.Combine(tempAssets, "game_keys.json"), Path.Combine(tempAssets, "InitialData", "game_keys.json"));

            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", tempAssets));
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", TestPaths.FindScriptsPath()));

            using var net = new LoopbackNetwork();
            using var host = ServerWorldHost.Create(
                net.Server,
                EngineSettings.Default with { SaveOnExit = false, AutosaveIntervalSeconds = 0 },
                tempData,
                worldId: "fresh_scoped_world",
                newWorld: true,
                enableScaffold: false);

            Assert.AreEqual(42d, host.Lua.Global.DoString("return GameKeys.Get('starter_quest'):GetValue()").Number);
        }
        finally
        {
            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", TestPaths.FindAssetsPath()));
            if (Directory.Exists(tempAssets)) Directory.Delete(tempAssets, recursive: true);
            if (Directory.Exists(tempData)) Directory.Delete(tempData, recursive: true);
        }
    }
}
