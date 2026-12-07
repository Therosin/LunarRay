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
using LunarRay.Core;
using LunarRay.Core.Networking;
using LunarRay.Core.World;
using LunarRay.Core.World.Streaming;
using LunarRay.FileSystem;
using LunarRay.Lua;

namespace LunarRay.Tests;

[TestClass]
public sealed class TerrainReplicationTests
{
    [TestMethod]
    public void StreamedTerrain_AppliesAuthoritativeSnapshot_AfterLocalGenerationAndReload()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", TestPaths.FindAssetsPath()));
        string data = Path.Combine(Path.GetTempPath(), "lunarray_stream_replica_" + Guid.NewGuid().ToString("N"));
        try
        {
            using var network = new LoopbackNetwork();
            var settings = EngineSettings.Default with
            {
                RenderDistance = 1, AutosaveIntervalSeconds = 0, SaveOnExit = false,
                ChunkLoadsPerTick = 64, ChunkBackgroundSchedulesPerTick = 64,
                ChunkGpuUploadsPerTick = 64,
            };
            using var host = ServerWorldHost.Create(network.Server, settings, data, newWorld: true);
            using var peer = network.ConnectClient();
            using var client = new MultiplayerClientSession(peer);
            var join = client.JoinAsync("Streaming");
            void Until(Func<bool> condition, Action? extra = null)
            {
                var clock = Stopwatch.StartNew();
                while (!condition() && clock.ElapsedMilliseconds < 15000)
                { network.PumpAll(); host.Tick(0.02f); client.Pump(); extra?.Invoke(); Thread.Sleep(1); }
                Assert.IsTrue(condition(), "Streaming condition did not complete.");
            }
            Until(() => join.IsCompleted);
            var joined = join.GetAwaiter().GetResult();
            client.SendClientReady();
            Until(() => client.ChunkStates.Count > 0);
            var coord = client.ChunkStates.Keys.First();
            var authored = new EditableOctreeWorld(OctreeCellState.Solid);
            authored.Root.SetBlockId("stone");
            host.Streamer!.RegisterChunkWorldForStreaming(coord, authored);
            host.Streamer.MarkChunkDirty(coord);
            string hash = authored.ComputeDeterministicStateHash();
            Until(() => client.ChunkStates.TryGetValue(coord, out var bytes)
                && LunarRay.Core.Persistence.OctreeBinaryCodec.Deserialize(bytes).ComputeDeterministicStateHash() == hash);
            Vector3 edit = coord.ToWorldOrigin(host.Streamer.ChunkWorldSize) + Vector3.One;
            Assert.IsTrue(host.Streamer.TrySetSolidBlockAt((int)edit.X, (int)edit.Y, (int)edit.Z, "wood"));
            Assert.AreSame(authored, host.Streamer.GetReplicationChunks().Single(c=>c.Coord==coord).World);
            hash = authored.ComputeDeterministicStateHash();
            Until(() => client.ChunkStates.TryGetValue(coord, out var bytes)
                && LunarRay.Core.Persistence.OctreeBinaryCodec.Deserialize(bytes).ComputeDeterministicStateHash()==hash);
            using var localLua = new LuaState();
            var runtime = new DefaultWorldRuntimeFactory().Create(localLua, host.WorldOptions);
            var remote = (OctreeChunkStreamer)runtime.RootNode;
            remote.ApplyEngineSettings(settings);
            var scene = GameSceneTree.Create(runtime, GameScenePreset.HeadlessServer);
            scene.WorldManager.FallbackFocusPosition = new Vector3(joined.SpawnX, joined.SpawnY, joined.SpawnZ);
            client.BindTerrain(remote);
            remote.ApplyEngineSettings(settings with {SimulationEnabled=true});
            Assert.IsFalse(remote.EnableFluidSimulation,"Settings must not re-enable remote voxel simulation.");
            bool Matches() => remote.GetReplicationChunks().Any(c => c.Coord == coord
                && c.World.ComputeDeterministicStateHash() == hash);
            Until(Matches, () => scene.Root.Update(0.02f));
            remote.ReloadAllChunksFromPersistence();
            Assert.IsFalse(Matches());
            Until(Matches, () => scene.Root.Update(0.02f));
            remote.StopStreaming();
            remote.UnloadAllGpuResources();
        }
        finally { if (Directory.Exists(data)) Directory.Delete(data, true); }
    }

    [TestMethod]
    public void StaleRemeshCompletion_ReleasesOwnReservation_WithoutClearingNewerJob()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", TestPaths.FindAssetsPath()));
        using var lua = new LuaState();
        var runtime = new DefaultWorldRuntimeFactory().Create(lua, new WorldStartupOptions
        {
            EnableBiomeGenerationScaffold = true,
            EnableMultiChunkStreaming = true,
            LoadRadius = 1,
        });
        var streamer = (OctreeChunkStreamer)runtime.RootNode;
        var coord = new OctreeChunkCoord(0, 0, 0);
        var oldWorld = new EditableOctreeWorld(OctreeCellState.Empty);
        var replacementWorld = new EditableOctreeWorld(OctreeCellState.Solid);

        streamer.RegisterChunkWorldForStreaming(coord, oldWorld);
        long oldJobId = streamer.ReserveRemeshJobForTest(coord);
        Assert.AreEqual(1, streamer.PendingRemeshInFlightCount);

        // Replace chunk world while oldJobId is still pending: old completion must release its own reservation.
        streamer.RegisterChunkWorldForStreaming(coord, replacementWorld);
        bool appliedStale = streamer.TryApplyMeshPayload(new ChunkMeshPayload(
            coord,
            "stale",
            0,
            IsDirtyRemesh: true,
            RemeshSource: oldWorld,
            RemeshJobId: oldJobId), hasGpu: false);
        Assert.IsFalse(appliedStale);
        Assert.AreEqual(0, streamer.PendingRemeshInFlightCount, "Rejected stale remesh must still release its own in-flight reservation.");

        // If ApplyReplicatedChunk clears & a newer job is scheduled for replacementWorld, late stale job must NOT clear newer job.
        long olderJobId = streamer.ReserveRemeshJobForTest(coord);
        streamer.ApplyReplicatedChunk(coord, replacementWorld);
        Assert.AreEqual(0, streamer.PendingRemeshInFlightCount);
        long newerJobId = streamer.ReserveRemeshJobForTest(coord);
        Assert.AreEqual(1, streamer.PendingRemeshInFlightCount);

        bool appliedLateStale = streamer.TryApplyMeshPayload(new ChunkMeshPayload(
            coord,
            "stale_late",
            0,
            IsDirtyRemesh: true,
            RemeshSource: oldWorld,
            RemeshJobId: olderJobId), hasGpu: false);
        Assert.IsFalse(appliedLateStale);
        Assert.AreEqual(1, streamer.PendingRemeshInFlightCount, "Late stale completion must not clear a newer job's reservation.");

        bool appliedNewer = streamer.TryApplyMeshPayload(new ChunkMeshPayload(
            coord,
            "fresh",
            0,
            Revision: streamer.GetChunkRevision(coord),
            IsDirtyRemesh: true,
            RemeshSource: replacementWorld,
            RemeshJobId: newerJobId), hasGpu: false);
        Assert.IsTrue(appliedNewer);
        Assert.AreEqual(0, streamer.PendingRemeshInFlightCount);

        // Exercise real dispatch after replacing a world with an older job in flight.
        long supersededJobId = streamer.ReserveRemeshJobForTest(coord);
        streamer.ApplyReplicatedChunk(coord, new EditableOctreeWorld(OctreeCellState.Empty));
        Assert.IsGreaterThan(0, streamer.DirtyChunkCount, "A replicated replacement must remain dirty for dispatch.");
        streamer.DispatchDirtyRemeshesForTest();
        Assert.AreEqual(0, streamer.DirtyChunkCount);
        Assert.AreEqual(1, streamer.PendingRemeshInFlightCount, "The replacement must dispatch a fresh remesh.");
        Assert.IsFalse(streamer.TryApplyMeshPayload(new ChunkMeshPayload(
            coord, "superseded", 0, IsDirtyRemesh: true,
            RemeshSource: replacementWorld, RemeshJobId: supersededJobId), hasGpu: false));
        Assert.AreEqual(1, streamer.PendingRemeshInFlightCount, "The stale completion must not cancel the dispatched replacement.");

        streamer.StopStreaming();
        streamer.UnloadAllGpuResources();
    }
}
