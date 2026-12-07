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


using LunarRay.Core.Networking;

namespace LunarRay.Tests;

[TestClass]
public sealed class SnapshotTransferTests
{
    [TestMethod]
    public void ProgressReceiptsAndIdleRetry_ProtectSlowSnapshotsAndRecoverLostParts()
    {
        using var network = new LoopbackNetwork();
        using var peer = network.ConnectClient();
        using var serverBus = new NetChannelBus(network.Server);
        using var clientBus = new NetChannelBus(peer);
        using var serverScope = serverBus.OpenScope();
        using var clientScope = clientBus.OpenScope();
        DateTime now = DateTime.UtcNow;
        var applied = new List<string>();
        var sender = new SnapshotTransfer(serverScope, network.Server.ServerPeerId, (_, _) => { }, sender: true, clock: () => now);
        var receiver = new SnapshotTransfer(clientScope, network.Server.ServerPeerId, (_, json) => applied.Add(json), clock: () => now);
        void Pump() { network.PumpAll(); network.PumpAll(); }
        peer.IncomingPeerFilter = (_, channel, name) =>
        {
            if (channel == SnapshotTransfer.Channel && name == "part") { now = now.AddSeconds(20); receiver.Pump(); }
            return true;
        };
        string payload = new('x', 120000);
        sender.Send(peer.LocalPeerId, "test", payload, "state"); Pump();
        Assert.HasCount(1, applied); Assert.AreEqual(payload, applied[0]);
        Assert.AreEqual(0, sender.PendingSendCount);
        peer.IncomingPeerFilter = null;
        network.Server.IncomingPeerFilter = (_, _, name) => name != "receipt";
        sender.Send(peer.LocalPeerId, "test", "receipt lost", "state"); Pump();
        Assert.HasCount(2, applied); Assert.AreEqual(1, sender.PendingSendCount);
        network.Server.IncomingPeerFilter = null;
        now = now.AddSeconds(31); sender.Pump(); Pump();
        Assert.HasCount(2, applied); Assert.AreEqual(0, sender.PendingSendCount);
        int parts = 0;
        peer.IncomingPeerFilter = (_, _, name) => name != "part" || ++parts != 1;
        sender.Send(peer.LocalPeerId, "test", payload, "state"); Pump();
        Assert.HasCount(2, applied);
        peer.IncomingPeerFilter = null;
        sender.Pump(); Pump();
        Assert.HasCount(3, applied); Assert.AreEqual(0, sender.PendingSendCount);
        Assert.AreEqual(0, receiver.PendingReceiveCount);
    }
}
