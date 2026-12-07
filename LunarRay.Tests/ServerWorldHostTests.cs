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
using System.Numerics;
using System.Text.Json;
using LunarRay.Core;
using LunarRay.Core.Networking;
using LunarRay.Core.Persistence;
using LunarRay.Core.Rendering;
using LunarRay.FileSystem;
using LunarRay.Lua;

namespace LunarRay.Tests;

[TestClass]
public sealed class ServerWorldHostTests
{
    private static WorldJoinResponse PumpAndCompleteJoin(
        Task<WorldJoinResponse> task,
        ServerWorldHost host,
        LoopbackNetwork? loopback,
        params MultiplayerClientSession[] clients)
    {
        var sw = Stopwatch.StartNew();
        while (!task.IsCompleted && sw.ElapsedMilliseconds < 5000)
        {
            loopback?.PumpAll();
            host.Tick(0.016f);
            foreach (var c in clients)
                c.Pump();
            Thread.Sleep(5);
        }
        Assert.IsTrue(task.IsCompleted, $"Expected join handshake to complete within {sw.ElapsedMilliseconds}ms.");
        return task.GetAwaiter().GetResult();
    }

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
                ChunkLoadsPerTick = 64,
                ChunkBackgroundSchedulesPerTick = 64,
                ChunkGpuUploadsPerTick = 64,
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

            using var aliceIdentity = PlayerIdentity.CreateEphemeral();
            using var bobIdentity = PlayerIdentity.CreateEphemeral();
            using var alicePeer = net.ConnectClient();
            using var bobPeer = net.ConnectClient();
            using var alice = new MultiplayerClientSession(alicePeer, identity: aliceIdentity);
            using var bob = new MultiplayerClientSession(bobPeer, identity: bobIdentity);

            var joinAliceTask = alice.JoinAsync("Alice");
            var joinBobTask = bob.JoinAsync("Bob");
            var aliceJoin = PumpAndCompleteJoin(joinAliceTask, host, net, alice, bob);
            var bobJoin = PumpAndCompleteJoin(joinBobTask, host, net, alice, bob);

            Assert.AreEqual("mp_test", aliceJoin.WorldId);
            Assert.AreEqual(4242, aliceJoin.Seed);
            Assert.AreEqual($"player:{aliceIdentity.PlayerId}", aliceJoin.ActorId);
            Assert.AreEqual($"player:{bobIdentity.PlayerId}", bobJoin.ActorId);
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

            alice.SendClientReady();
            net.PumpAll();
            host.Tick(0.016f);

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

            // Alice reconnects in a fresh session using her same identity key -> server restores saved position
            using var alicePeer2 = net.ConnectClient();
            using var alice2 = new MultiplayerClientSession(alicePeer2, identity: aliceIdentity);
            var rejoinTask = alice2.JoinAsync("Alice");
            var rejoin = PumpAndCompleteJoin(rejoinTask, host, net, alice2);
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
            var join = PumpAndCompleteJoin(joinTask, host, null, client);
            Assert.AreEqual("udp_world", join.WorldId);
            Assert.AreEqual(777, join.Seed);
            Assert.AreEqual($"player:{client.Identity.PlayerId}", join.ActorId);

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

    [TestMethod]
    public void ServerWorldHost_RosterSync_UpdatesPlayerNamesOnJoinBackfillAndDisconnect()
    {
        LuaMainThread.MarkMainThread();
        string assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));

        string tempData = Path.Combine(Path.GetTempPath(), $"lunarray_roster_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempData);
        try
        {
            var settings = EngineSettings.Default with { RenderDistance = 1, AutosaveIntervalSeconds = 0 };
            using var net = new LoopbackNetwork();
            using var host = ServerWorldHost.Create(net.Server, settings, tempData, worldId: "roster_test", seedOverride: 99, newWorld: true);

            using var alicePeer = net.ConnectClient();
            using var alice = new MultiplayerClientSession(alicePeer);
            var joinAlice = alice.JoinAsync("Alice");
            var aliceInfo = PumpAndCompleteJoin(joinAlice, host, net, alice);

            // Bob joins later -> should receive Alice via backfill, and Alice should receive Bob live.
            using var bobPeer = net.ConnectClient();
            using var bob = new MultiplayerClientSession(bobPeer);
            var joinBob = bob.JoinAsync("Bob");
            var bobInfo = PumpAndCompleteJoin(joinBob, host, net, alice, bob);
            var rosterSw = Stopwatch.StartNew();
            while (!bob.PlayerNames.ContainsKey(aliceInfo.NetId) && rosterSw.ElapsedMilliseconds < 2000)
            {
                net.PumpAll();
                host.Tick(0.016f);
                alice.Pump();
                bob.Pump();
                Thread.Sleep(5);
            }

            Assert.AreEqual("Alice", alice.PlayerNames[aliceInfo.NetId]);
            Assert.AreEqual("Bob", alice.PlayerNames[bobInfo.NetId]);
            Assert.AreEqual("Alice", bob.PlayerNames[aliceInfo.NetId]);
            Assert.AreEqual("Bob", bob.PlayerNames[bobInfo.NetId]);

            // When Alice disconnects, Bob should prune Alice from PlayerNames and PlayerStates.
            alicePeer.Dispose();
            for (int i = 0; i < 10 && bob.PlayerNames.ContainsKey(aliceInfo.NetId); i++)
            {
                net.PumpAll();
                host.Tick(0.016f);
                bob.Pump();
                Thread.Sleep(5);
            }

            Assert.IsFalse(bob.PlayerNames.ContainsKey(aliceInfo.NetId), "Expected departed player name to be removed.");
            Assert.IsFalse(bob.PlayerStates.ContainsKey(aliceInfo.NetId), "Expected departed player state to be removed.");
        }
        finally
        {
            if (Directory.Exists(tempData))
                Directory.Delete(tempData, recursive: true);
        }
    }

    [TestMethod]
    public void RemotePlayerRenderer_SyncFromSession_InterpolatesWalksSnapsAndPrunes()
    {
        LuaMainThread.MarkMainThread();
        string assetsPath = TestPaths.FindAssetsPath();
        string scriptsPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "package", "Scripts"));
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsPath));

        string tempData = Path.Combine(Path.GetTempPath(), $"lunarray_avatar_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempData);
        try
        {
            var settings = EngineSettings.Default with
            {
                RenderDistance = 1,
                ChunkLoadsPerTick = 64,
                ChunkBackgroundSchedulesPerTick = 64,
                ChunkGpuUploadsPerTick = 64,
                AutosaveIntervalSeconds = 0,
            };

            using var net = new LoopbackNetwork();
            using var host = ServerWorldHost.Create(net.Server, settings, tempData, worldId: "avatar_test", seedOverride: 101, newWorld: true, isDedicated: true);

            using var alicePeer = net.ConnectClient();
            using var bobPeer = net.ConnectClient();
            using var alice = new MultiplayerClientSession(alicePeer);
            using var bob = new MultiplayerClientSession(bobPeer);

            var joinAlice = alice.JoinAsync("Alice");
            var joinBob = bob.JoinAsync("Bob");
            var aliceInfo = PumpAndCompleteJoin(joinAlice, host, net, alice, bob);
            var bobInfo = PumpAndCompleteJoin(joinBob, host, net, alice, bob);

            var loadSw = Stopwatch.StartNew();
            while (loadSw.ElapsedMilliseconds < 12000 && !host.IsPlayerChunkLoaded(alicePeer.LocalPeerId))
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
                $"Expected Alice's spawn chunk to stream active within {loadSw.ElapsedMilliseconds}ms (pos=({aliceInfo.SpawnX:F1},{aliceInfo.SpawnY:F1},{aliceInfo.SpawnZ:F1}), multi={host.Streamer?.IsMultiChunkStreamingEnabled}, worlds={host.Streamer?.LoadedChunkWorldCount}, snap={snap.Count}, pendingLoads={host.Streamer?.PendingLoadCount}, pendingUploads={host.Streamer?.PendingUploadCount}, focus={host.Streamer?.FocusPosition}, taskRun={TaskManager.IsRunning}, states={string.Join(",", snap.Take(5).Select(s => $"{s.Coord}:{s.State}"))}).");

            var renderer = new RemotePlayerRenderer();
            renderer.SyncFromSession(bob, 0.016f);

            Assert.IsFalse(renderer.Avatars.ContainsKey(bobInfo.NetId), "Local player must not spawn a remote avatar.");
            Assert.IsTrue(renderer.Avatars.TryGetValue(aliceInfo.NetId, out var avatar));
            Assert.AreEqual("Alice", avatar!.DisplayName);
            float initialX = avatar.Position.X;

            alice.SendClientReady();
            bob.SendClientReady();
            net.PumpAll();
            host.Tick(0.016f);

            // Small movement steps should smoothly interpolate and advance WalkPhase
            for (int step = 0; step < 6; step++)
            {
                alice.SendInput(moveForward: 1f, moveRight: 0f, yaw: 0f, pitch: 0f, sprint: true, dt: 0.05f);
                net.PumpAll();
                host.Tick(0.05f);
                alice.Pump();
                bob.Pump();
                renderer.SyncFromSession(bob, 0.05f);
            }

            Assert.IsGreaterThan(initialX + 0.1f, avatar.Position.X, "Expected avatar position to advance toward remote target.");
            Assert.IsGreaterThan(0f, avatar.WalkPhase, "Expected avatar walk cycle phase to advance while moving.");

            // Teleport Alice +12 units vertically on server -> next SyncFromSession must snap (>8 unit distance threshold)
            var aliceSession = host.Players[alicePeer.LocalPeerId];
            aliceSession.Node.Position += new Vector3(0f, 12f, 0f);
            net.PumpAll();
            host.Tick(0.005f);
            alice.Pump();
            bob.Pump();

            Assert.IsGreaterThan(8f, Vector3.Distance(avatar.Position, new Vector3(
                bob.PlayerStates[aliceInfo.NetId].X!.Value,
                bob.PlayerStates[aliceInfo.NetId].Y!.Value,
                bob.PlayerStates[aliceInfo.NetId].Z!.Value)));

            renderer.SyncFromSession(bob, 0.016f);
            Assert.AreEqual(0f, Vector3.Distance(avatar.Position, avatar.TargetPosition), 1e-4f, "Expected distant teleport to snap immediately.");

            // Departing player avatar is pruned on next sync
            alicePeer.Dispose();
            net.PumpAll();
            host.Tick(0.016f);
            bob.Pump();
            renderer.SyncFromSession(bob, 0.016f);
            Assert.IsFalse(renderer.Avatars.ContainsKey(aliceInfo.NetId), "Expected disconnected player avatar to be pruned.");
        }
        finally
        {
            if (Directory.Exists(tempData))
                Directory.Delete(tempData, recursive: true);
        }
    }

    [TestMethod]
    public void MainMenuLua_RendersMultiplayerControlsAndInvokesConnectServer()
    {
        LuaMainThread.MarkMainThread();
        string scriptsDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "package", "Scripts"));
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsDir));

        using var lua = new LuaState();
        var res = lua.Global.DoString("""
            local addedRoots = {}
            local connectCall = nil
            Screen = {
                AddRoot = function(r) table.insert(addedRoots, r); return r end,
                RemoveRoot = function() end,
                OnDraw = function() return function() end end,
                GetWidth = function() return 1280 end,
                GetHeight = function() return 720 end,
            }
            Game = {
                ListWorlds = function() return { "default" } end,
                GetState = function() return "menu" end,
                ConnectServer = function(opts) connectCall = opts end,
            }

            local UI = require("lib.LunarUI")
            local noopRenderer = {
                fill = function() end,
                border = function() end,
                text = function() end,
                measure = function(s, sz) return #(s or "") * ((sz or 14) * 0.5) end,
                clip = function() return true end,
                unclip = function() end,
            }
            local ctx = UI.Context({ renderer = noopRenderer })
            local vp = { x = 0, y = 0, width = 1280, height = 720 }

            local MainMenu = require("GUI.MainMenu")
            MainMenu.Show()
            assert(MainMenu._serverAddrInput ~= nil, "Expected _serverAddrInput widget")
            assert(MainMenu._playerNameInput ~= nil, "Expected _playerNameInput widget")
            assert(MainMenu._serverAddrInput.text == "127.0.0.1:27015", "Unexpected addr text: " .. tostring(MainMenu._serverAddrInput.text))
            assert(MainMenu._playerNameInput.text == "Player", "Unexpected name text: " .. tostring(MainMenu._playerNameInput.text))

            -- Render layout so bounds are resolved for widgets including Join Server button
            ctx:Frame(addedRoots, vp, { x = 640, y = 360, down = false, wheel = 0, keys = {}, text = "" })

            local function findButton(node, label)
                if node.text == label then return node end
                for _, child in ipairs(node.children or {}) do
                    local found = findButton(child, label)
                    if found then return found end
                end
                return nil
            end

            local joinBtn = findButton(MainMenu._root, "Join Server")
            assert(joinBtn ~= nil and joinBtn.bounds ~= nil, "Expected Join Server button with computed bounds")

            MainMenu._serverAddrInput:SetText("play.example.com:28000", true)
            MainMenu._playerNameInput:SetText("Alice", true)

            local cx = joinBtn.bounds.x + (joinBtn.bounds.width * 0.5)
            local cy = joinBtn.bounds.y + (joinBtn.bounds.height * 0.5)
            ctx:Frame(addedRoots, vp, { x = cx, y = cy, down = true, wheel = 0, keys = {}, text = "" })
            ctx:Frame(addedRoots, vp, { x = cx, y = cy, down = false, wheel = 0, keys = {}, text = "" })

            assert(connectCall ~= nil, "Expected Game.ConnectServer to be called on Join Server click")
            assert(connectCall.host == "play.example.com", "Unexpected host: " .. tostring(connectCall.host))
            assert(connectCall.port == 28000, "Unexpected port: " .. tostring(connectCall.port))
            assert(connectCall.player_name == "Alice", "Unexpected player_name: " .. tostring(connectCall.player_name))
            return true
            """, "test_main_menu_multiplayer.lua");

        Assert.IsTrue(res.Boolean);
    }

    [TestMethod]
    public void ServerWorldHost_SimulationTime_BoundedByServerClock()
    {
        LuaMainThread.MarkMainThread();
        string assetsPath = TestPaths.FindAssetsPath();
        string scriptsPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "package", "Scripts"));
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsPath));

        string tempData = Path.Combine(Path.GetTempPath(), $"lunarray_clock_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempData);
        try
        {
            var settings = EngineSettings.Default with
            {
                RenderDistance = 1,
                ChunkLoadsPerTick = 64,
                ChunkBackgroundSchedulesPerTick = 64,
                ChunkGpuUploadsPerTick = 64,
                AutosaveIntervalSeconds = 0,
            };

            using var net = new LoopbackNetwork();
            using var host = ServerWorldHost.Create(net.Server, settings, tempData, worldId: "clock_test", seedOverride: 303, newWorld: true, isDedicated: true);
            using var alicePeer = net.ConnectClient();
            using var alice = new MultiplayerClientSession(alicePeer);

            var joinTask = alice.JoinAsync("Alice");
            var aliceInfo = PumpAndCompleteJoin(joinTask, host, net, alice);

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 12000 && !host.IsPlayerChunkLoaded(alicePeer.LocalPeerId))
            {
                net.PumpAll();
                host.Tick(0.016f);
                alice.Pump();
                Thread.Sleep(10);
            }
            Assert.IsTrue(host.IsPlayerChunkLoaded(alicePeer.LocalPeerId));

            float startX = host.Players[alicePeer.LocalPeerId].Node.Position.X;

            alice.SendClientReady();
            net.PumpAll();
            host.Tick(0.016f);

            // Flood 30 input packets claiming dt=0.1f before a single 0.05f server tick
            for (int i = 0; i < 30; i++)
                alice.SendInput(moveForward: 1f, moveRight: 0f, yaw: 0f, pitch: 0f, sprint: true, dt: 0.1f);

            net.PumpAll();
            host.Tick(0.05f);
            alice.Pump();

            float movedDist = host.Players[alicePeer.LocalPeerId].Node.Position.X - startX;
            Assert.IsLessThan(1.0f, movedDist, $"Expected server-clock-bounded movement for one 0.05s tick (<1.0u), got {movedDist:F2}u (netId={aliceInfo.NetId}).");
            Assert.IsGreaterThan(0.05f, movedDist, "Expected Alice to advance on latest valid input.");
        }
        finally
        {
            if (Directory.Exists(tempData))
                Directory.Delete(tempData, recursive: true);
        }
    }

    [TestMethod]
    public void ServerWorldHost_PeriodicFullSnapshot_EmitsCompleteStateAfterInterval()
    {
        LuaMainThread.MarkMainThread();
        string assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));

        string tempData = Path.Combine(Path.GetTempPath(), $"lunarray_fullsync_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempData);
        try
        {
            var settings = EngineSettings.Default with { RenderDistance = 1, AutosaveIntervalSeconds = 0 };
            using var net = new LoopbackNetwork();
            using var host = ServerWorldHost.Create(net.Server, settings, tempData, worldId: "fullsync_test", seedOverride: 404, newWorld: true, isDedicated: true);

            using var alicePeer = net.ConnectClient();
            using var bobPeer = net.ConnectClient();
            using var alice = new MultiplayerClientSession(alicePeer);
            using var bob = new MultiplayerClientSession(bobPeer);

            var joinAlice = alice.JoinAsync("Alice");
            var joinBob = bob.JoinAsync("Bob");
            var aliceInfo = PumpAndCompleteJoin(joinAlice, host, net, alice, bob);
            _ = PumpAndCompleteJoin(joinBob, host, net, alice, bob);

            // Settle initial join broadcast so any prior LastSyncedState exists
            for (int i = 0; i < 3; i++)
            {
                host.Tick(0.05f);
                net.PumpAll();
                alice.Pump();
                bob.Pump();
            }

            SyncEntityState? observedFull = null;
            using var inspectScope = bob.NetRuntime.SyncStream.OpenScope();
            inspectScope.On("full_sync_probe", ServerWorldHost.PlayerSyncStreamName, (_, states) =>
            {
                foreach (var st in states)
                {
                    if (st.NetId == aliceInfo.NetId
                        && st.X.HasValue && st.Y.HasValue && st.Z.HasValue
                        && st.Yaw.HasValue && st.Pitch.HasValue && st.Flags.HasValue)
                    {
                        observedFull = st;
                    }
                }
            });

            // Advance past FullSyncIntervalSec with zero player input/movement
            for (int i = 0; i < 25 && observedFull is null; i++)
            {
                host.Tick(0.05f);
                net.PumpAll();
                bob.Pump();
            }

            Assert.IsNotNull(observedFull, "Expected periodic full SyncEntityState snapshot containing all fields.");
        }
        finally
        {
            if (Directory.Exists(tempData))
                Directory.Delete(tempData, recursive: true);
        }
    }

    [TestMethod]
    public void ServerWorldHost_MultiPlayerChunkInterest_RetainsDistantPlayerChunks()
    {
        LuaMainThread.MarkMainThread();
        string assetsPath = TestPaths.FindAssetsPath();
        string scriptsPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "package", "Scripts"));
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsPath));

        string tempData = Path.Combine(Path.GetTempPath(), $"lunarray_multifocus_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempData);
        try
        {
            var settings = EngineSettings.Default with
            {
                RenderDistance = 1,
                ChunkLoadsPerTick = 64,
                ChunkBackgroundSchedulesPerTick = 64,
                ChunkGpuUploadsPerTick = 64,
                AutosaveIntervalSeconds = 0,
            };

            using var net = new LoopbackNetwork();
            using var host = ServerWorldHost.Create(net.Server, settings, tempData, worldId: "multifocus_test", seedOverride: 505, newWorld: true, isDedicated: true);

            using var alicePeer = net.ConnectClient();
            using var bobPeer = net.ConnectClient();
            using var alice = new MultiplayerClientSession(alicePeer);
            using var bob = new MultiplayerClientSession(bobPeer);

            var joinAlice = alice.JoinAsync("Alice");
            var joinBob = bob.JoinAsync("Bob");
            _ = PumpAndCompleteJoin(joinAlice, host, net, alice, bob);
            _ = PumpAndCompleteJoin(joinBob, host, net, alice, bob);

            // Place Bob far outside Alice's load + unload radius (> 20 chunks away)
            alice.SendClientReady();
            bob.SendClientReady();
            net.PumpAll();
            host.Tick(0.016f);
            var bobSession = host.Players[bobPeer.LocalPeerId];
            float bobY = (host.Streamer?.SampleTerrainHeightAt(400f, 400f) ?? bobSession.Node.Position.Y) + 2f;
            bobSession.Node.Position = new Vector3(400f, bobY, 400f);

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 20000
                && (!host.IsPlayerChunkLoaded(alicePeer.LocalPeerId) || !host.IsPlayerChunkLoaded(bobPeer.LocalPeerId)))
            {
                net.PumpAll();
                host.Tick(0.05f);
                alice.Pump();
                bob.Pump();
                Thread.Sleep(10);
            }

            var snap = host.Streamer?.GetStreamingSnapshot() ?? [];
            Assert.IsTrue(
                host.IsPlayerChunkLoaded(alicePeer.LocalPeerId),
                $"Expected Alice's chunk to load (pos={host.Players[alicePeer.LocalPeerId].Node.Position}, snap={snap.Count}, pendingLoads={host.Streamer?.PendingLoadCount}, states={string.Join(",", snap.Take(8).Select(s => $"{s.Coord}:{s.State}"))}).");
            Assert.IsTrue(
                host.IsPlayerChunkLoaded(bobPeer.LocalPeerId),
                $"Expected distant Bob's chunk to load simultaneously (pos={host.Players[bobPeer.LocalPeerId].Node.Position}, aliceLoaded={host.IsPlayerChunkLoaded(alicePeer.LocalPeerId)}, snap={snap.Count}, pendingLoads={host.Streamer?.PendingLoadCount}, focus={host.Streamer?.FocusPosition}, states={string.Join(",", snap.Skip(Math.Max(0, snap.Count - 8)).Take(8).Select(s => $"{s.Coord}:{s.State}"))}).");

            // Tick past multiple rescan cooldowns to confirm neither player's ring evicts the other
            for (int i = 0; i < 20; i++)
            {
                host.Tick(0.1f);
                net.PumpAll();
            }

            Assert.IsTrue(host.IsPlayerChunkLoaded(alicePeer.LocalPeerId), "Alice's chunk must remain loaded while Bob is far away.");
            Assert.IsTrue(host.IsPlayerChunkLoaded(bobPeer.LocalPeerId), "Bob's distant chunk must remain loaded while Alice is far away.");
        }
        finally
        {
            if (Directory.Exists(tempData))
                Directory.Delete(tempData, recursive: true);
        }
    }

    [TestMethod]
    public void WorldPersistence_BindLuaDisallowMutations_BlocksLocalSaveLoadNewGameFromLua()
    {
        LuaMainThread.MarkMainThread();
        string tempData = Path.Combine(Path.GetTempPath(), $"lunarray_remguard_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempData);
        try
        {
            using var lua = new LuaState();
            var persistence = new WorldPersistenceService(tempData, "remote_world");
            persistence.BindLua(lua, allowMutations: false);

            var res = lua.Global.DoString("""
                local okSave, errSave = Save.SaveWorld()
                local okLoad, errLoad = Save.LoadWorld("other")
                local okNew, errNew = Save.NewGame("other")
                assert(okSave == false and type(errSave) == "string")
                assert(okLoad == false and type(errLoad) == "string")
                assert(okNew == false and type(errNew) == "string")
                assert(Save.GetWorldId() == "remote_world")
                return true
                """, "test_remote_save_guard.lua");

            Assert.IsTrue(res.Boolean);
            Assert.IsFalse(Directory.Exists(Path.Combine(tempData, "worlds", "remote_world")));
        }
        finally
        {
            if (Directory.Exists(tempData))
                Directory.Delete(tempData, recursive: true);
        }
    }

    [TestMethod]
    public void ServerWorldHost_LuaSaveWorld_CapturesMovedPlayerTransformViaBeforeSave()
    {
        LuaMainThread.MarkMainThread();
        string assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));

        string tempData = Path.Combine(Path.GetTempPath(), $"lunarray_luasave_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempData);
        try
        {
            var settings = EngineSettings.Default with { RenderDistance = 1, AutosaveIntervalSeconds = 0 };
            using var net = new LoopbackNetwork();
            using var host = ServerWorldHost.Create(net.Server, settings, tempData, worldId: "luasave_test", seedOverride: 606, newWorld: true, isDedicated: true);

            using var aliceIdentity = PlayerIdentity.CreateEphemeral();
            using var alicePeer = net.ConnectClient();
            using var alice = new MultiplayerClientSession(alicePeer, identity: aliceIdentity);
            var aliceInfo = PumpAndCompleteJoin(alice.JoinAsync("Alice"), host, net, alice);

            // Move Alice server-side and save exclusively via Lua Save.SaveWorld()
            var targetPos = new Vector3(aliceInfo.SpawnX + 18.5f, aliceInfo.SpawnY + 2f, aliceInfo.SpawnZ - 9.25f);
            host.Players[alicePeer.LocalPeerId].Node.Position = targetPos;
            var luaRes = host.Lua.Global.DoString("local ok, err = Save.SaveWorld(); assert(ok, tostring(err)); return true");
            Assert.IsTrue(luaRes.Boolean);

            alicePeer.Dispose();
            net.PumpAll();
            host.Tick(0.016f);

            // Rejoin with the same keypair -> saved transform restores reliably
            using var alicePeer2 = net.ConnectClient();
            using var alice2 = new MultiplayerClientSession(alicePeer2, identity: aliceIdentity);
            var rejoin = PumpAndCompleteJoin(alice2.JoinAsync("Alice"), host, net, alice2);
            Assert.AreEqual(targetPos.X, rejoin.SpawnX, 0.05f);
            Assert.AreEqual(targetPos.Z, rejoin.SpawnZ, 0.05f);
        }
        finally
        {
            if (Directory.Exists(tempData))
                Directory.Delete(tempData, recursive: true);
        }
    }

    [TestMethod]
    public void ServerWorldHost_DuplicateNamesDisambiguated_AndBiomesPropagatedInJoinResponse()
    {
        LuaMainThread.MarkMainThread();
        string assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));

        string tempData = Path.Combine(Path.GetTempPath(), $"lunarray_dupname_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempData);
        try
        {
            var settings = EngineSettings.Default with { RenderDistance = 1, AutosaveIntervalSeconds = 0 };
            using var net = new LoopbackNetwork();
            using var host = ServerWorldHost.Create(net.Server, settings, tempData, worldId: "dupname_test", seedOverride: 707, newWorld: true, isDedicated: true);

            using var peer1 = net.ConnectClient();
            using var peer2 = net.ConnectClient();
            using var cli1 = new MultiplayerClientSession(peer1);
            using var cli2 = new MultiplayerClientSession(peer2);

            var join1 = PumpAndCompleteJoin(cli1.JoinAsync("Alice"), host, net, cli1, cli2);
            var join2 = PumpAndCompleteJoin(cli2.JoinAsync("Alice"), host, net, cli1, cli2);

            Assert.AreNotEqual(join1.ActorId, join2.ActorId, "Simultaneous players sharing a display name must persist under distinct actor IDs.");
            Assert.IsNotNull(join1.Biomes, "Expected active world biomes list on WorldJoinResponse.");
            Assert.HasCount(host.WorldOptions.Biomes.Length, join1.Biomes!.ToArray());
        }
        finally
        {
            if (Directory.Exists(tempData))
                Directory.Delete(tempData, recursive: true);
        }
    }

    [TestMethod]
    public void MultiplayerClientSession_DisposeWhileJoining_CancelsPendingJoinTask()
    {
        LuaMainThread.MarkMainThread();
        using var net = new LoopbackNetwork();
        using var clientPeer = net.ConnectClient();
        var client = new MultiplayerClientSession(clientPeer);

        // No server handler attached -> join request remains pending until disposed
        var joinTask = client.JoinAsync("Alice", timeoutMs: 30_000);
        Assert.IsFalse(joinTask.IsCompleted);

        client.Dispose();
        Assert.IsTrue(SpinWait.SpinUntil(() => joinTask.IsCompleted, 1000), "Disposing MultiplayerClientSession must complete the pending JoinAsync task promptly.");
        Assert.IsTrue(joinTask.IsCanceled, $"Expected Canceled status on Dispose(), got {joinTask.Status}.");
    }

    [TestMethod]
    public void PlayerIdentity_LoadOrCreate_PersistsAcrossRestartsAndVerifiesChallenge()
    {
        string tempData = Path.Combine(Path.GetTempPath(), $"lunarray_idkey_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempData);
        try
        {
            using var first = PlayerIdentity.LoadOrCreate(tempData);
            StringAssert.StartsWith(first.PlayerId, "uid_");
            Assert.AreEqual(68, first.PlayerId.Length, "Canonical PlayerId must retain full 256-bit SHA-256 hex digest ('uid_' + 64 hex chars).");
            Assert.AreEqual(16, first.ShortPlayerId.Length);
            Assert.StartsWith(first.ShortPlayerId, first.PlayerId);
            Assert.IsNotNull(first.FilePath);
            Assert.IsTrue(File.Exists(first.FilePath!));

            using var reloaded = PlayerIdentity.LoadOrCreate(tempData);
            Assert.AreEqual(first.PlayerId, reloaded.PlayerId);
            Assert.AreEqual(first.PublicKeyBase64, reloaded.PublicKeyBase64);

            byte[] nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            string sig = reloaded.SignChallenge(nonce);
            Assert.IsTrue(PlayerIdentity.VerifyChallenge(first.PublicKeyBase64, nonce, sig, out string verifiedId, out string? err), err);
            Assert.AreEqual(first.PlayerId, verifiedId);

            // Tampering with nonce or signature fails verification
            nonce[0] ^= 0xFF;
            Assert.IsFalse(PlayerIdentity.VerifyChallenge(first.PublicKeyBase64, nonce, sig, out _, out _));
        }
        finally
        {
            if (Directory.Exists(tempData))
                Directory.Delete(tempData, recursive: true);
        }
    }

    [TestMethod]
    public void ServerWorldHost_AuthChallenge_RejectsForgedSignatureAndMissingChallenge()
    {
        LuaMainThread.MarkMainThread();
        string assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));

        string tempData = Path.Combine(Path.GetTempPath(), $"lunarray_authrej_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempData);
        try
        {
            var settings = EngineSettings.Default with { RenderDistance = 1, AutosaveIntervalSeconds = 0 };
            using var net = new LoopbackNetwork();
            using var host = ServerWorldHost.Create(net.Server, settings, tempData, worldId: "authrej_test", seedOverride: 808, newWorld: true, isDedicated: true);

            using var claimedKey = PlayerIdentity.CreateEphemeral();
            using var attackerKey = PlayerIdentity.CreateEphemeral();
            using var roguePeer = net.ConnectClient();
            using var bus = new NetChannelBus(roguePeer);
            using var scope = bus.OpenScope();
            var ch = scope.Channel(ServerWorldHost.SessionChannelName, "rogue");

            var camelOpts = new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase };

            // 1. Direct join without requesting auth_challenge is rejected
            string? unchallengedErr = null;
            ch.RequestJson(roguePeer.ServerPeerId, "join",
                System.Text.Json.JsonSerializer.Serialize(new WorldJoinRequest("Eve", claimedKey.PublicKeyBase64, "AAAA"), camelOpts),
                (err, _) => unchallengedErr = err ?? string.Empty);

            var sw = Stopwatch.StartNew();
            while (unchallengedErr is null && sw.ElapsedMilliseconds < 2000)
            {
                net.PumpAll();
                host.Tick(0.016f);
                bus.Pump();
                Thread.Sleep(5);
            }
            Assert.IsNotNull(unchallengedErr);
            Assert.IsNotEmpty(unchallengedErr);

            // 2. Fetch real challenge claiming claimedKey, sign with attackerKey -> rejected
            string? challengeErr = null;
            string? challengeJson = null;
            ch.RequestJson(roguePeer.ServerPeerId, "auth_challenge",
                System.Text.Json.JsonSerializer.Serialize(new AuthChallengeRequest(claimedKey.PublicKeyBase64), camelOpts),
                (err, json) =>
                {
                    challengeErr = err;
                    challengeJson = json;
                });

            sw.Restart();
            while (challengeJson is null && challengeErr is null && sw.ElapsedMilliseconds < 2000)
            {
                net.PumpAll();
                host.Tick(0.016f);
                bus.Pump();
                Thread.Sleep(5);
            }
            Assert.IsNull(challengeErr, $"Unexpected challenge error: {challengeErr}");
            Assert.IsNotNull(challengeJson);
            var challenge = System.Text.Json.JsonSerializer.Deserialize<AuthChallengeResponse>(challengeJson!, camelOpts);
            byte[] nonce = Convert.FromBase64String(challenge!.NonceBase64);
            string forgedSig = attackerKey.SignChallenge(nonce);

            string? forgedErr = null;
            ch.RequestJson(roguePeer.ServerPeerId, "join",
                System.Text.Json.JsonSerializer.Serialize(new WorldJoinRequest("Eve", claimedKey.PublicKeyBase64, forgedSig), camelOpts),
                (err, _) => forgedErr = err ?? string.Empty);

            sw.Restart();
            while (forgedErr is null && sw.ElapsedMilliseconds < 2000)
            {
                net.PumpAll();
                host.Tick(0.016f);
                bus.Pump();
                Thread.Sleep(5);
            }
            Assert.IsNotNull(forgedErr);
            Assert.IsNotEmpty(forgedErr);
            Assert.IsEmpty(host.Players, "Forged signature must not create a player session.");
        }
        finally
        {
            if (Directory.Exists(tempData))
                Directory.Delete(tempData, recursive: true);
        }
    }

    [TestMethod]
    public void ServerWorldHost_SameDisplayNameDifferentKeys_SeparateSaves_AndRenameKeepsSave()
    {
        LuaMainThread.MarkMainThread();
        string assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));

        string tempData = Path.Combine(Path.GetTempPath(), $"lunarray_rename_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempData);
        try
        {
            var settings = EngineSettings.Default with { RenderDistance = 1, AutosaveIntervalSeconds = 0 };
            using var net = new LoopbackNetwork();
            using var host = ServerWorldHost.Create(net.Server, settings, tempData, worldId: "rename_test", seedOverride: 909, newWorld: true, isDedicated: true);

            using var idA = PlayerIdentity.CreateEphemeral();
            using var idB = PlayerIdentity.CreateEphemeral();

            using var pA = net.ConnectClient();
            using var cA = new MultiplayerClientSession(pA, identity: idA);
            var joinA = PumpAndCompleteJoin(cA.JoinAsync("Alice"), host, net, cA);
            var posA = new Vector3(joinA.SpawnX + 12f, joinA.SpawnY + 1f, joinA.SpawnZ - 6f);
            host.Players[pA.LocalPeerId].Node.Position = posA;
            pA.Dispose();
            net.PumpAll();
            host.Tick(0.016f);

            // Different key using same display name "Alice" does NOT load idA's saved coordinates
            using var pB = net.ConnectClient();
            using var cB = new MultiplayerClientSession(pB, identity: idB);
            var joinB = PumpAndCompleteJoin(cB.JoinAsync("Alice"), host, net, cB);
            Assert.AreNotEqual(joinA.ActorId, joinB.ActorId);
            Assert.IsGreaterThan(5f, Vector3.Distance(posA, new Vector3(joinB.SpawnX, joinB.SpawnY, joinB.SpawnZ)));
            pB.Dispose();
            net.PumpAll();
            host.Tick(0.016f);

            // Original keypair reconnecting under a new display name retains idA's save
            using var pA2 = net.ConnectClient();
            using var cA2 = new MultiplayerClientSession(pA2, identity: idA);
            var joinA2 = PumpAndCompleteJoin(cA2.JoinAsync("AliceRenamed"), host, net, cA2);
            Assert.AreEqual(joinA.ActorId, joinA2.ActorId);
            Assert.AreEqual(posA.X, joinA2.SpawnX, 0.05f);
            Assert.AreEqual(posA.Z, joinA2.SpawnZ, 0.05f);
        }
        finally
        {
            if (Directory.Exists(tempData))
                Directory.Delete(tempData, recursive: true);
        }
    }

    [TestMethod]
    public void ServerWorldHost_UnauthenticatedPeer_BlockedFromRpcChannelAndSyncUntilJoined()
    {
        LuaMainThread.MarkMainThread();
        string assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));

        string tempData = Path.Combine(Path.GetTempPath(), $"lunarray_authgate_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempData);
        try
        {
            var settings = EngineSettings.Default with { RenderDistance = 1, AutosaveIntervalSeconds = 0 };
            using var net = new LoopbackNetwork();
            using var host = ServerWorldHost.Create(net.Server, settings, tempData, worldId: "authgate_test", seedOverride: 959, newWorld: true, isDedicated: true);

            const string luaSetup = """
                GotChannelEvent = nil
                GotRpcTag = nil
                GateChannel = Net.Channel("gate_test", "gate_owner")
                GateChannel:On("ping_evt", function(_, json) GotChannelEvent = json end)
                GateChannel:Handle("req_evt", function(_, json) return "ok:" .. tostring(json) end)

                GateObj = {
                    ServerMethods = { SvAction = { RELIABLE_ORDERED, POST_ATTACH, STRING } },
                }
                Net.Expose({ Class = GateObj, ServerMethods = GateObj.ServerMethods })
                function GateObj.ServerMethods:SvAction(tag) GotRpcTag = tag end
                GateInst = Net.BindEntity("gate_ent", setmetatable({}, { __index = GateObj }), GateObj)
                """;
            host.Lua.Global.DoString(luaSetup);

            using var peer = net.ConnectClient();
            using var client = new MultiplayerClientSession(peer);
            client.Lua.Global.DoString(luaSetup);

            // 1. Before JoinAsync, arbitrary channel events, channel requests, and Net.Expose RPCs are blocked centrally.
            client.Lua.Global.DoString("""
                ClientReqErr = nil
                ClientReqResp = nil
                GateChannel:Request(Net.GetServerPeerId(), "req_evt", "before", function(err, data)
                    ClientReqErr = err or ""
                    ClientReqResp = data
                end, 2000)
                GateChannel:Emit(Net.GetServerPeerId(), "ping_evt", "blocked_evt")
                GateInst.server:SvAction("blocked_rpc")
                """);

            var sw = Stopwatch.StartNew();
            while (client.Lua.Global.Globals.Get("ClientReqErr").IsNil() && sw.ElapsedMilliseconds < 2000)
            {
                net.PumpAll();
                host.Tick(0.016f);
                client.Pump();
                Thread.Sleep(5);
            }
            string unauthReqErr = client.Lua.Global.Globals.Get("ClientReqErr").String ?? string.Empty;
            Assert.IsFalse(client.Lua.Global.Globals.Get("ClientReqErr").IsNil(), "Expected error reply on unauthenticated channel request.");
            StringAssert.Contains(unauthReqErr, "not authenticated");
            Assert.IsTrue(host.Lua.Global.Globals.Get("GotChannelEvent").IsNil(), "Unauthenticated channel notification must be dropped.");
            Assert.IsTrue(host.Lua.Global.Globals.Get("GotRpcTag").IsNil(), "Unauthenticated Net.Expose RPC must be dropped.");

            // 2. Once joined/authenticated, the exact same channel and RPC calls are admitted.
            _ = PumpAndCompleteJoin(client.JoinAsync("GateTester"), host, net, client);

            client.Lua.Global.DoString("""
                ClientReqErr = nil
                ClientReqResp = nil
                GateChannel:Request(Net.GetServerPeerId(), "req_evt", "after", function(err, data)
                    ClientReqErr = err
                    ClientReqResp = data
                end, 2000)
                GateChannel:Emit(Net.GetServerPeerId(), "ping_evt", "allowed_evt")
                GateInst.server:SvAction("allowed_rpc")
                """);

            sw.Restart();
            while (client.Lua.Global.Globals.Get("ClientReqResp").IsNil() && sw.ElapsedMilliseconds < 2000)
            {
                net.PumpAll();
                host.Tick(0.016f);
                client.Pump();
                Thread.Sleep(5);
            }
            Assert.IsTrue(client.Lua.Global.Globals.Get("ClientReqErr").IsNil());
            Assert.AreEqual("ok:after", client.Lua.Global.Globals.Get("ClientReqResp").String);
            Assert.AreEqual("allowed_evt", host.Lua.Global.Globals.Get("GotChannelEvent").String);
            Assert.AreEqual("allowed_rpc", host.Lua.Global.Globals.Get("GotRpcTag").String);
        }
        finally
        {
            if (Directory.Exists(tempData))
                Directory.Delete(tempData, recursive: true);
        }
    }

    [TestMethod]
    public void MultiplayerClientSession_ConcurrentJoinAsync_ThrowsInvalidOperationException()
    {
        LuaMainThread.MarkMainThread();
        using var net = new LoopbackNetwork();
        using var peer = net.ConnectClient();
        using var client = new MultiplayerClientSession(peer);

        var firstJoin = client.JoinAsync("Alice", timeoutMs: 30_000);
        Assert.IsFalse(firstJoin.IsCompleted);

        var ex = Assert.Throws<InvalidOperationException>(() =>
        {
            _ = client.JoinAsync("Alice", timeoutMs: 30_000).GetAwaiter().GetResult();
        });
        StringAssert.Contains(ex.Message, "already in progress");
    }

    [TestMethod]
    public void PlayerIdentity_IsValidPublicKey_RejectsNonNistP256Curves()
    {
        using var p384 = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP384);
        string p384Spki = Convert.ToBase64String(p384.ExportSubjectPublicKeyInfo());
        Assert.IsFalse(PlayerIdentity.IsValidPublicKey(p384Spki, out _, out string? err384));
        StringAssert.Contains(err384 ?? string.Empty, "NIST P-256");

        try
        {
            var secp256k1 = System.Security.Cryptography.ECCurve.CreateFromOid(new System.Security.Cryptography.Oid("1.3.132.0.10"));
            using var k1 = System.Security.Cryptography.ECDsa.Create(secp256k1);
            string k1Spki = Convert.ToBase64String(k1.ExportSubjectPublicKeyInfo());
            Assert.IsFalse(PlayerIdentity.IsValidPublicKey(k1Spki, out _, out string? errK1));
            StringAssert.Contains(errK1 ?? string.Empty, "NIST P-256");
        }
        catch (PlatformNotSupportedException) { }
        catch (System.Security.Cryptography.CryptographicException) { }
    }

    [TestMethod]
    public void ServerWorldHost_ChunkAnchors_KeepAnchoredChunksLoadedWithZeroPlayers_AndFireCallbacks()
    {
        LuaMainThread.MarkMainThread();
        string assetsPath = TestPaths.FindAssetsPath();
        string scriptsPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "package", "Scripts"));
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsPath));

        string tempData = Path.Combine(Path.GetTempPath(), $"lunarray_anchors_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempData);
        try
        {
            var settings = EngineSettings.Default with
            {
                RenderDistance = 1,
                ChunkLoadsPerTick = 64,
                ChunkUnloadsPerTick = 64,
                ChunkBackgroundSchedulesPerTick = 64,
                ChunkGpuUploadsPerTick = 64,
                ChunkGpuUnloadsPerTick = 64,
                AutosaveIntervalSeconds = 0,
            };

            using var net = new LoopbackNetwork();
            using var host = ServerWorldHost.Create(net.Server, settings, tempData, worldId: "anchor_test", seedOverride: 1111, newWorld: true, isDedicated: true);

            // With 0 players and 0 anchors on a dedicated server, no chunks should be streamed.
            for (int i = 0; i < 8; i++)
                host.Tick(0.1f);
            Assert.AreEqual(0, host.Streamer!.LoadedChunkWorldCount, "Empty dedicated server without anchors should keep zero chunks loaded.");

            host.Lua.Global.DoString("""
                LoadedEvents = 0
                UnloadedEvents = 0
                World.OnChunkLoaded(function(cx, cy, cz) LoadedEvents = LoadedEvents + 1 end)
                World.OnChunkUnloaded(function(cx, cy, cz) UnloadedEvents = UnloadedEvents + 1 end)
                local a = World.Anchors.Set("village_loader", 24, 90, 24, 0, { owner = "villagers", persist = true })
                assert(a.id == "village_loader" and a.radius == 0 and a.owner == "villagers" and a.persist == true)
                assert(World.Anchors.Has("village_loader") == true)
                assert(#World.Anchors.List() == 1)
                """);

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 20000
                && (!host.Streamer.IsChunkActiveAt(new Vector3(24f, 90f, 24f))
                    || (int)host.Lua.Global.Globals.Get("LoadedEvents").Number == 0))
            {
                host.Tick(0.1f);
                Thread.Sleep(10);
            }

            var snap = host.Streamer.GetStreamingSnapshot();
            Assert.IsTrue(
                host.Lua.Global.DoString("return World.IsChunkLoaded(24, 90, 24)").Boolean,
                $"Expected anchored chunk to load with zero connected players (active={host.Streamer.ActiveChunkCount}, loaded={host.Streamer.LoadedChunkWorldCount}, snap={snap.Count}, pendingLoads={host.Streamer.PendingLoadCount}, pendingUploads={host.Streamer.PendingUploadCount}, states={string.Join(",", snap.Take(8).Select(s => $"{s.Coord}:{s.State}"))}).");
            Assert.IsGreaterThan(0.0, host.Lua.Global.DoString("return World.GetWorldTime()").Number, "Expected persistent world clock to advance on empty dedicated server.");
            Assert.IsGreaterThan(0, (int)host.Lua.Global.Globals.Get("LoadedEvents").Number, "Expected World.OnChunkLoaded callback to fire.");

            // Removing the anchor allows the empty dedicated server to unload chunks again and fire OnChunkUnloaded.
            host.Lua.Global.DoString("""
                assert(World.Anchors.Remove("village_loader") == true)
                assert(World.Anchors.Has("village_loader") == false)
                """);

            sw.Restart();
            while (sw.ElapsedMilliseconds < 20000
                && (host.Streamer.LoadedChunkWorldCount > 0
                    || (int)host.Lua.Global.Globals.Get("UnloadedEvents").Number == 0))
            {
                host.Tick(0.1f);
                Thread.Sleep(10);
            }

            Assert.AreEqual(0, host.Streamer.LoadedChunkWorldCount, "Removing last anchor with 0 players should unload all chunks.");
            Assert.IsGreaterThan(0, (int)host.Lua.Global.Globals.Get("UnloadedEvents").Number, "Expected World.OnChunkUnloaded callback to fire.");
        }
        finally
        {
            if (Directory.Exists(tempData))
                Directory.Delete(tempData, recursive: true);
        }
    }

    [TestMethod]
    public void WorldPersistence_SavesAndRestoresWorldTimeAndPersistentAnchors()
    {
        LuaMainThread.MarkMainThread();
        string assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));

        string tempData = Path.Combine(Path.GetTempPath(), $"lunarray_wtime_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempData);
        try
        {
            var settings = EngineSettings.Default with { RenderDistance = 1, AutosaveIntervalSeconds = 0 };
            using (var net1 = new LoopbackNetwork())
            using (var host1 = ServerWorldHost.Create(net1.Server, settings, tempData, worldId: "time_anchor_world", seedOverride: 1212, newWorld: true, isDedicated: true))
            {
                host1.Lua.Global.DoString("""
                    World.SetWorldTime(1234.5)
                    World.Anchors.Set("perm", 120, 90, -48, 1, { owner = "villagers", persist = true })
                    World.Anchors.Set("temp", 200, 90, 200, 0, { owner = "temp_sys", persist = false })
                    """);
                Assert.IsTrue(host1.SaveWorld(out string? err), err);
            }

            using (var net2 = new LoopbackNetwork())
            using (var host2 = ServerWorldHost.Create(net2.Server, settings, tempData, worldId: "time_anchor_world", seedOverride: null, newWorld: false, isDedicated: true))
            {
                double restoredTime = host2.Lua.Global.DoString("return World.GetWorldTime()").Number;
                Assert.IsGreaterThanOrEqualTo(1234.5, restoredTime);
                Assert.IsTrue(host2.Lua.Global.DoString("return World.Anchors.Has('perm')").Boolean, "Persistent anchor should restore on world load.");
                Assert.IsFalse(host2.Lua.Global.DoString("return World.Anchors.Has('temp')").Boolean, "Transient anchor should not be persisted.");
                var res = host2.Lua.Global.DoString("""
                    local a = World.Anchors.Get("perm")
                    assert(a ~= nil and a.x == 120 and a.y == 90 and a.z == -48 and a.radius == 1 and a.owner == "villagers" and a.persist == true)
                    return true
                    """);
                Assert.IsTrue(res.Boolean);
            }
        }
        finally
        {
            if (Directory.Exists(tempData))
                Directory.Delete(tempData, recursive: true);
        }
    }

    [TestMethod]
    public void ServerWorldHost_IdleTickInterval_PreservesFullIoLogicTicks()
    {
        LuaMainThread.MarkMainThread();
        string assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));

        string tempData = Path.Combine(Path.GetTempPath(), $"lunarray_idleio_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempData);
        try
        {
            var settings = EngineSettings.Default with { RenderDistance = 1, AutosaveIntervalSeconds = 0 };
            using var net = new LoopbackNetwork();
            using var host = ServerWorldHost.Create(net.Server, settings, tempData, worldId: "idle_io_world", seedOverride: 3434, newWorld: true, isDedicated: true, enableScaffold: false);

            long ticksBefore = host.IoNetwork.TickCount;
            // Simulate two 2 Hz idle server ticks (1.0s total) at default 20 Hz IO logic rate.
            // Without catch-up expansion (cap 4/frame), at most 8 ticks would execute; with preservation 19-20 run.
            host.Tick(0.5f);
            host.Tick(0.5f);
            long elapsedTicks = host.IoNetwork.TickCount - ticksBefore;

            Assert.IsGreaterThanOrEqualTo(19L, elapsedTicks, "Idle world ticks (2 x 0.5s) at 20Hz IO logic rate should preserve accumulator without discarding ticks.");
            Assert.IsLessThanOrEqualTo(20L, elapsedTicks, "Elapsed IO ticks across 1.0s at 20Hz should not exceed 20.");
        }
        finally
        {
            if (Directory.Exists(tempData))
                Directory.Delete(tempData, recursive: true);
        }
    }

    [TestMethod]
    public void WorldPersistence_AppliesOfflineCatchupAndExposesRawOfflineSeconds()
    {
        LuaMainThread.MarkMainThread();
        string assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));

        string tempData = Path.Combine(Path.GetTempPath(), $"lunarray_offline_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempData);
        try
        {
            var jsonOpts = new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                PropertyNameCaseInsensitive = true,
            };

            string metaPath;
            var baseSettings = EngineSettings.Default with { RenderDistance = 1, AutosaveIntervalSeconds = 0 };
            using (var net1 = new LoopbackNetwork())
            using (var host1 = ServerWorldHost.Create(net1.Server, baseSettings, tempData, worldId: "offline_world", seedOverride: 4545, newWorld: true, isDedicated: true, enableScaffold: false))
            {
                metaPath = host1.Persistence.GetWorldMetadataPath();
                Assert.IsTrue(host1.SaveWorld(out string? err), err);
            }

            void SetSavedMeta(double worldTimeSeconds, double ageHours)
            {
                var meta = JsonSerializer.Deserialize<SavedWorldMetadata>(File.ReadAllText(metaPath), jsonOpts)!;
                meta.WorldTimeSeconds = worldTimeSeconds;
                meta.SavedUtc = DateTime.UtcNow.AddHours(-ageHours);
                File.WriteAllText(metaPath, JsonSerializer.Serialize(meta, jsonOpts));
            }

            // 1. 1 hour offline with default 24h cap: both raw and applied catch-up ~3600s.
            SetSavedMeta(worldTimeSeconds: 500.0, ageHours: 1.0);
            using (var net2 = new LoopbackNetwork())
            using (var host2 = ServerWorldHost.Create(net2.Server, baseSettings, tempData, worldId: "offline_world", seedOverride: null, newWorld: false, isDedicated: true, enableScaffold: false))
            {
                double rawOffline = host2.Lua.Global.DoString("return World.GetOfflineElapsedSeconds()").Number;
                double applied = host2.Lua.Global.DoString("return World.GetAppliedOfflineCatchupSeconds()").Number;
                double worldTime = host2.Lua.Global.DoString("return World.GetWorldTime()").Number;

                Assert.IsGreaterThan(3590.0, rawOffline);
                Assert.IsLessThan(3620.0, rawOffline);
                Assert.AreEqual(rawOffline, applied, 1.0);
                Assert.AreEqual(500.0 + applied, worldTime, 1.0);
            }

            // 2. 48 hours offline with default 24h cap: raw ~172800s, applied capped at 86400s.
            SetSavedMeta(worldTimeSeconds: 500.0, ageHours: 48.0);
            using (var net3 = new LoopbackNetwork())
            using (var host3 = ServerWorldHost.Create(net3.Server, baseSettings, tempData, worldId: "offline_world", seedOverride: null, newWorld: false, isDedicated: true, enableScaffold: false))
            {
                double rawOffline = host3.Lua.Global.DoString("return World.GetOfflineElapsedSeconds()").Number;
                double applied = host3.Lua.Global.DoString("return World.GetAppliedOfflineCatchupSeconds()").Number;
                double worldTime = host3.Lua.Global.DoString("return World.GetWorldTime()").Number;

                Assert.IsGreaterThan(172700.0, rawOffline);
                Assert.AreEqual(86400.0, applied, 0.01);
                Assert.AreEqual(86900.0, worldTime, 1.0);
            }

            // 3. Catch-up disabled (OfflineCatchupMaxSeconds = 0): raw still exposed, applied = 0, worldTime stays ~500s.
            SetSavedMeta(worldTimeSeconds: 500.0, ageHours: 2.0);
            var pausedSettings = baseSettings with { OfflineCatchupMaxSeconds = 0.0 };
            using (var net4 = new LoopbackNetwork())
            using (var host4 = ServerWorldHost.Create(net4.Server, pausedSettings, tempData, worldId: "offline_world", seedOverride: null, newWorld: false, isDedicated: true, enableScaffold: false))
            {
                double rawOffline = host4.Lua.Global.DoString("return World.GetOfflineElapsedSeconds()").Number;
                double applied = host4.Lua.Global.DoString("return World.GetAppliedOfflineCatchupSeconds()").Number;
                double worldTime = host4.Lua.Global.DoString("return World.GetWorldTime()").Number;

                Assert.IsGreaterThan(7190.0, rawOffline);
                Assert.AreEqual(0.0, applied, 1e-6);
                Assert.AreEqual(500.0, worldTime, 1.0);
            }

            // 4. EngineSettings parses [simulation] offline_catchup_max_seconds including unlimited (-1).
            var unlimited = EngineSettings.LoadFromToml("""
                [simulation]
                offline_catchup_max_seconds = -1
                """);
            Assert.AreEqual(-1.0, unlimited.OfflineCatchupMaxSeconds, 1e-6);
        }
        finally
        {
            if (Directory.Exists(tempData))
                Directory.Delete(tempData, recursive: true);
        }
    }

    [TestMethod]
    public void ServerWorldHost_FreezesPlayerUntilClientReadyAndCollisionChunksLoaded_AndDisconnectsOnTimeout()
    {
        LuaMainThread.MarkMainThread();
        string assetsPath = TestPaths.FindAssetsPath();
        string scriptsPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "package", "Scripts"));
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsPath));

        string tempData = Path.Combine(Path.GetTempPath(), $"lunarray_ready_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempData);
        try
        {
            var settings = EngineSettings.Default with
            {
                RenderDistance = 2,
                ChunkLoadsPerTick = 64,
                ChunkBackgroundSchedulesPerTick = 64,
                ChunkGpuUploadsPerTick = 64,
                AutosaveIntervalSeconds = 0,
            };

            using var net = new LoopbackNetwork();
            using var host = ServerWorldHost.Create(net.Server, settings, tempData, worldId: "ready_test", seedOverride: 5151, newWorld: true, isDedicated: true);
            host.ClientReadyTimeoutSec = 10f;

            using var alicePeer = net.ConnectClient();
            using var alice = new MultiplayerClientSession(alicePeer);
            var aliceJoin = PumpAndCompleteJoin(alice.JoinAsync("Alice"), host, net, alice);
            var aliceSession = host.Players[alicePeer.LocalPeerId];

            // 1. Before client_ready, player stays at spawn while chunks load AND even after collision chunks are loaded.
            for (int i = 0; i < 3; i++)
            {
                net.PumpAll();
                host.Tick(0.05f);
                alice.Pump();
            }
            Assert.IsFalse(aliceSession.IsClientReady);
            Assert.AreEqual(aliceJoin.SpawnY, aliceSession.Node.Position.Y, 1e-4f);

            // Wait for server chunks around spawn to finish loading while STILL not client_ready.
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 15000 && !host.IsPlayerChunkLoaded(alicePeer.LocalPeerId))
            {
                net.PumpAll();
                host.Tick(0.016f);
                alice.Pump();
                Thread.Sleep(10);
            }
            Assert.IsTrue(host.IsPlayerChunkLoaded(alicePeer.LocalPeerId));

            // With collision chunks loaded, pre-ready input must still be ignored by IsClientReady gate.
            for (int i = 0; i < 6; i++)
            {
                alice.SendInput(moveForward: 1f, moveRight: 0f, yaw: 0f, pitch: 0f, dt: 0.05f);
                net.PumpAll();
                host.Tick(0.05f);
                alice.Pump();
            }
            Assert.IsFalse(aliceSession.IsClientReady);
            Assert.AreEqual(aliceJoin.SpawnX, aliceSession.Node.Position.X, 1e-4f);
            Assert.AreEqual(aliceJoin.SpawnY, aliceSession.Node.Position.Y, 1e-4f);
            Assert.AreEqual(Vector3.Zero, aliceSession.Node.Velocity);

            // 2. After client_ready and loaded collision chunks, normal movement works.
            alice.SendClientReady();
            net.PumpAll();
            host.Tick(0.016f);
            Assert.IsTrue(aliceSession.IsClientReady);

            for (int i = 0; i < 6; i++)
            {
                alice.SendInput(moveForward: 1f, moveRight: 0f, yaw: 0f, pitch: 0f, dt: 0.05f);
                net.PumpAll();
                host.Tick(0.05f);
                alice.Pump();
            }
            Assert.IsGreaterThan(aliceJoin.SpawnX + 0.3f, aliceSession.Node.Position.X);

            // 3. Runtime teleportation into an unloaded chunk freezes gravity/motion until collision chunks load.
            aliceSession.Node.Position = new Vector3(4000f, 120f, 4000f);
            Assert.IsFalse(host.IsPlayerChunkLoaded(alicePeer.LocalPeerId));
            host.Tick(0.05f);
            if (!host.IsPlayerChunkLoaded(alicePeer.LocalPeerId))
            {
                Assert.AreEqual(120f, aliceSession.Node.Position.Y, 1e-4f, "Teleported player must not fall through unloaded chunks.");
                Assert.AreEqual(Vector3.Zero, aliceSession.Node.Velocity);
            }

            // 4. An unready peer exceeding ClientReadyTimeoutSec is disconnected rather than unfrozen.
            host.ClientReadyTimeoutSec = 0.25f;
            using var bobPeer = net.ConnectClient();
            using var bob = new MultiplayerClientSession(bobPeer);
            _ = PumpAndCompleteJoin(bob.JoinAsync("Bob"), host, net, alice, bob);
            Assert.IsTrue(host.Players.ContainsKey(bobPeer.LocalPeerId));

            for (int i = 0; i < 4; i++)
            {
                net.PumpAll();
                host.Tick(0.1f);
            }

            Assert.IsFalse(host.Players.ContainsKey(bobPeer.LocalPeerId), "Unready peer should disconnect after ClientReadyTimeoutSec.");
            Assert.IsEmpty(bobPeer.ConnectedPeers, "Client transport should reflect server-initiated timeout disconnect.");
        }
        finally
        {
            if (Directory.Exists(tempData))
                Directory.Delete(tempData, recursive: true);
        }
    }

    [TestMethod]
    public void ServerWorldHost_RecoversSavedVoidPlayerPositionToSurface()
    {
        LuaMainThread.MarkMainThread();
        string assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));

        string tempData = Path.Combine(Path.GetTempPath(), $"lunarray_void_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempData);
        try
        {
            var settings = EngineSettings.Default with { RenderDistance = 1, AutosaveIntervalSeconds = 0 };
            using var id = PlayerIdentity.LoadOrCreate(tempData);

            using (var net1 = new LoopbackNetwork())
            using (var host1 = ServerWorldHost.Create(net1.Server, settings, tempData, worldId: "void_world", seedOverride: 6262, newWorld: true, isDedicated: true, enableScaffold: false))
            {
                using var alicePeer1 = net1.ConnectClient();
                using var alice1 = new MultiplayerClientSession(alicePeer1, identity: id);
                _ = PumpAndCompleteJoin(alice1.JoinAsync("Alice"), host1, net1, alice1);
                host1.Players[alicePeer1.LocalPeerId].Node.Position = new Vector3(12f, -50f, 18f);
                Assert.IsTrue(host1.SaveWorld(out string? err), err);
            }

            using (var net2 = new LoopbackNetwork())
            using (var host2 = ServerWorldHost.Create(net2.Server, settings, tempData, worldId: "void_world", seedOverride: null, newWorld: false, isDedicated: true, enableScaffold: false))
            {
                float seaLevel = host2.WorldOptions.SeaLevel ?? 85f;
                float sampledSurface = host2.Streamer?.SampleTerrainHeightAt(12f, 18f) ?? (seaLevel + 2f);
                float expectedSurfaceY = MathF.Max(sampledSurface + 0.1f, seaLevel + 0.2f);

                using var alicePeer2 = net2.ConnectClient();
                using var alice2 = new MultiplayerClientSession(alicePeer2, identity: id);
                var rejoin = PumpAndCompleteJoin(alice2.JoinAsync("Alice"), host2, net2, alice2);
                Assert.AreEqual(expectedSurfaceY, rejoin.SpawnY, 0.25f, "Out-of-bounds underground saved position should recover to sampled surface height.");
                Assert.AreEqual(12f, rejoin.SpawnX, 1e-4f);
                Assert.AreEqual(18f, rejoin.SpawnZ, 1e-4f);

                // Also verify saved position just above the streamed ceiling (Y = 270 >= 256) recovers to surface.
                host2.Players[alicePeer2.LocalPeerId].Node.Position = new Vector3(12f, 270f, 18f);
                Assert.IsTrue(host2.SaveWorld(out string? err2), err2);
            }

            using (var net3 = new LoopbackNetwork())
            using (var host3 = ServerWorldHost.Create(net3.Server, settings, tempData, worldId: "void_world", seedOverride: null, newWorld: false, isDedicated: true, enableScaffold: false))
            {
                float seaLevel = host3.WorldOptions.SeaLevel ?? 85f;
                float sampledSurface = host3.Streamer?.SampleTerrainHeightAt(12f, 18f) ?? (seaLevel + 2f);
                float expectedSurfaceY = MathF.Max(sampledSurface + 0.1f, seaLevel + 0.2f);

                using var alicePeer3 = net3.ConnectClient();
                using var alice3 = new MultiplayerClientSession(alicePeer3, identity: id);
                var rejoinHigh = PumpAndCompleteJoin(alice3.JoinAsync("Alice"), host3, net3, alice3);
                Assert.AreEqual(expectedSurfaceY, rejoinHigh.SpawnY, 0.25f, "Above-max streaming height saved position should recover to sampled surface height.");
            }
        }
        finally
        {
            if (Directory.Exists(tempData))
                Directory.Delete(tempData, recursive: true);
        }
    }
}
