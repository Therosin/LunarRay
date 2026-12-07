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
using System.Text.Json;
using LunarRay.Core;
using LunarRay.Core.Access;
using LunarRay.Core.Entities;
using LunarRay.Core.Networking;
using LunarRay.Core.World.Content;
using LunarRay.Lua;

namespace LunarRay.Tests;

[TestClass]
public sealed class ReplicationReviewTests
{
    [TestMethod]
    public void ReplacementPreservesChildren_DecodesNewGrid_AndCacheRejectsInvalidSnapshots()
    {
        LuaMainThread.MarkMainThread();
        using var network = new LoopbackNetwork();
        using var peer = network.ConnectClient();
        using var client = new MultiplayerClientSession(peer);
        using var serverBus = new NetChannelBus(network.Server);
        using var scope = serverBus.OpenScope();
        var sender = new SnapshotTransfer(scope, network.Server.ServerPeerId, (_, _) => { }, sender:true);
        using var sourceLua = new LuaState();
        var registry = new WorldContentRegistry();
        var source = new EntityManager(registry, new AccessManager(), new ObjectsNode(), sourceLua);
        var parent = source.SpawnBuildableGrid("stone", Vector3.Zero, customId:"Gate");
        var child = source.SpawnBuildableGrid("stone", Vector3.One, customId:"child");
        Assert.IsTrue(source.AttachToGrid(child, parent, parent.VoxelGrid!.AnchorCell));
        var snapshot = ReplicatedEntity.Capture(parent);
        void Send(ReplicatedEntity state)
        {
            sender.Send(peer.LocalPeerId, "entity", JsonSerializer.Serialize(state), state.Id);
            network.PumpAll(); network.PumpAll(); client.Pump();
        }
        Send(snapshot); Send(ReplicatedEntity.Capture(child));
        Send(snapshot with {Position=[1,2]});
        Assert.HasCount(3, client.EntityStates["Gate"].Position);
        var replicas = new EntityManager(registry, new AccessManager(), new ObjectsNode(), client.Lua);
        client.BindEntities(replicas);
        var oldParent = replicas.Get("Gate")!;
        var oldGrid = oldParent.VoxelGrid;
        var oldChild = replicas.Get("child")!;
        Send(snapshot with {Prefab="replacement"});
        Assert.AreNotSame(oldParent, replicas.Get("Gate"));
        Assert.AreNotSame(oldGrid, replicas.Get("Gate")!.VoxelGrid);
        Assert.AreSame(oldChild, replicas.Get("child"));
        Assert.AreSame(replicas.Get("Gate"), oldChild.ParentGrid);
        Send(snapshot with {Id="gate", Prefab="replacement", Name="new spelling"});
        Assert.AreEqual("new spelling", client.EntityStates["GATE"].Name);
        Assert.AreEqual("new spelling", replicas.Get("gate")!.DisplayName);
        replicas.ClearAll(); source.ClearAll();
    }
}
