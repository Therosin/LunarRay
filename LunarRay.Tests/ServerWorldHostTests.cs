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

using System.Diagnostics;
using LunarRay.Core;
using LunarRay.Core.Networking;
using LunarRay.FileSystem;
using LunarRay.Lua;

namespace LunarRay.Tests;

[TestClass]
public sealed class ServerWorldHostTests
{
    [TestMethod]
    public void ServerWorldHost_TwoClientsJoin_SendInput_SyncTransforms_AndPersistPositionOnReconnect()
    {
        LuaMainThread.MarkMainThread();
        string assetsPath = TestPaths.FindAssetsPath();
        string scriptsPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "package", "Scripts"));
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsPath));

        string tempData = Path.Combine(Path.GetTempPath(), $"lunarray_srv_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempData);
        try
        {
            var settings = EngineSettings.Default with
            {
                RenderDistance = 1,
                ChunkLoadsPerTick = 32,
                ChunkBackgroundSchedulesPerTick = 32,
                ChunkGpuUploadsPerTick = 24,
                AutosaveIntervalSeconds = 0,
            };

            using var net = new LoopbackNetwork();
            using var host = ServerWorldHost.Create(
                net.Server,
                settings,
                tempData,
                worldId: "mp_test",
                seedOverride: 4242,
                newWorld: true,
                isDedicated: true);

            using var alicePeer = net.ConnectClient();
            using var bobPeer = net.ConnectClient();
            using var alice = new MultiplayerClientSession(alicePeer);
            using var bob = new MultiplayerClientSession(bobPeer);

            var joinAliceTask = alice.JoinAsync("Alice");
            var joinBobTask = bob.JoinAsync("Bob");
            for (int i = 0; i < 20 && (!joinAliceTask.IsCompleted || !joinBobTask.IsCompleted); i++)
            {
                net.PumpAll();
                host.Tick(0.016f);
                alice.Pump();
                bob.Pump();
                Thread.Sleep(5);
            }

            var aliceJoin = joinAliceTask.GetAwaiter().GetResult();
            var bobJoin = joinBobTask.GetAwaiter().GetResult();

            Assert.AreEqual("mp_test", aliceJoin.WorldId);
            Assert.AreEqual(4242, aliceJoin.Seed);
            Assert.AreEqual("player:Alice", aliceJoin.ActorId);
            Assert.AreEqual("player:Bob", bobJoin.ActorId);
            Assert.AreNotEqual(aliceJoin.NetId, bobJoin.NetId);

            // Pump server ticks until Alice's spawn chunk loads so OctreeCollider steps her motion
            var loadSw = Stopwatch.StartNew();
            while (loadSw.ElapsedMilliseconds < 6000 && !host.IsPlayerChunkLoaded(alicePeer.LocalPeerId))
            {
                net.PumpAll();
                host.Tick(0.016f);
                alice.Pump();
                bob.Pump();
                Thread.Sleep(10);
            }
            var snap = host.Streamer?.GetStreamingSnapshot() ?? [];
            Assert.IsTrue(
                host.IsPlayerChunkLoaded(alicePeer.LocalPeerId),
                $"Expected Alice's spawn chunk to stream active within {loadSw.ElapsedMilliseconds}ms (pos=({aliceJoin.SpawnX:F1},{aliceJoin.SpawnY:F1},{aliceJoin.SpawnZ:F1}), multi={host.Streamer?.IsMultiChunkStreamingEnabled}, worlds={host.Streamer?.LoadedChunkWorldCount}, snap={snap.Count}, pendingLoads={host.Streamer?.PendingLoadCount}, pendingUploads={host.Streamer?.PendingUploadCount}, focus={host.Streamer?.FocusPosition}, taskRun={TaskManager.IsRunning}, states={string.Join(",", snap.Take(5).Select(s => $"{s.Coord}:{s.State}"))}).");

            float startX = aliceJoin.SpawnX;
            float startZ = aliceJoin.SpawnZ;

            // Send forward movement inputs along Yaw = 0 (+X direction) from Alice
            for (int step = 0; step < 10; step++)
            {
                alice.SendInput(moveForward: 1f, moveRight: 0f, yaw: 0f, pitch: 0f, dt: 0.05f);
                net.PumpAll();
                host.Tick(0.05f);
                alice.Pump();
                bob.Pump();
            }

            Assert.IsTrue(bob.PlayerStates.TryGetValue(aliceJoin.NetId, out var aliceOnBob));
            float movedX = aliceOnBob!.X!.Value;
            float movedZ = aliceOnBob.Z!.Value;
            Assert.IsGreaterThan(startX + 0.5f, movedX, $"Expected Alice to move +X from {startX:F2}, got {movedX:F2}.");

            // Alice disconnects -> host saves Alice's transform into PlayerDataStore & disk
            alicePeer.Dispose();
            net.PumpAll();
            host.Tick(0.016f);
            Assert.IsFalse(bob.PlayerStates.ContainsKey(aliceJoin.NetId), "Bob should remove Alice on player_left notification.");
            Assert.IsTrue(host.SaveWorld(out var saveErr), saveErr);

            // Alice reconnects in a fresh session -> server restores saved position
            using var alicePeer2 = net.ConnectClient();
            using var alice2 = new MultiplayerClientSession(alicePeer2);
            var rejoinTask = alice2.JoinAsync("Alice");
            for (int i = 0; i < 20 && !rejoinTask.IsCompleted; i++)
            {
                net.PumpAll();
                host.Tick(0.016f);
                alice2.Pump();
                Thread.Sleep(5);
            }
            var rejoin = rejoinTask.GetAwaiter().GetResult();
            Assert.AreEqual(movedX, rejoin.SpawnX, 0.25f, "Expected rejoining player to spawn near disconnected X coordinate.");
            Assert.AreEqual(movedZ, rejoin.SpawnZ, 0.25f, "Expected rejoining player to spawn near disconnected Z coordinate.");
        }
        finally
        {
            if (Directory.Exists(tempData))
                Directory.Delete(tempData, recursive: true);
        }
    }

    [TestMethod]
    public void ServerWorldHost_RealUdpClientJoinAndPlayerSync()
    {
        LuaMainThread.MarkMainThread();
        string assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));

        string tempData = Path.Combine(Path.GetTempPath(), $"lunarray_udp_srv_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempData);
        try
        {
            var settings = EngineSettings.Default with
            {
                RenderDistance = 1,
                AutosaveIntervalSeconds = 0,
            };

            using var udpServer = LiteNetTransport.StartServer(port: 0, connectionKey: "LunarRayUdpSrv", maxPeers: 8);
            using var host = ServerWorldHost.Create(udpServer, settings, tempData, worldId: "udp_world", seedOverride: 777, newWorld: true);

            using var udpClient = LiteNetTransport.ConnectClient("127.0.0.1", udpServer.LocalPort, connectionKey: "LunarRayUdpSrv");
            using var client = new MultiplayerClientSession(udpClient);

            var sw = Stopwatch.StartNew();
            while (udpServer.ConnectedPeers.Count == 0 && sw.ElapsedMilliseconds < 3000)
            {
                host.Tick(0.016f);
                client.Pump();
                Thread.Sleep(5);
            }
            Assert.IsGreaterThan(0, udpServer.ConnectedPeers.Count, "Expected UDP client connection.");

            var joinTask = client.JoinAsync("UdpTester");
            sw.Restart();
            while (!joinTask.IsCompleted && sw.ElapsedMilliseconds < 3000)
            {
                host.Tick(0.016f);
                client.Pump();
                Thread.Sleep(5);
            }

            var join = joinTask.GetAwaiter().GetResult();
            Assert.AreEqual("udp_world", join.WorldId);
            Assert.AreEqual(777, join.Seed);
            Assert.AreEqual("player:UdpTester", join.ActorId);

            sw.Restart();
            while (!client.PlayerStates.ContainsKey(join.NetId) && sw.ElapsedMilliseconds < 2000)
            {
                host.Tick(0.016f);
                client.Pump();
                Thread.Sleep(5);
            }
            Assert.IsTrue(client.PlayerStates.ContainsKey(join.NetId), "Expected initial player sync frame over UDP.");
        }
        finally
        {
            if (Directory.Exists(tempData))
                Directory.Delete(tempData, recursive: true);
        }
    }
}
