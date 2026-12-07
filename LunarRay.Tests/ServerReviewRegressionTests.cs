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
}
