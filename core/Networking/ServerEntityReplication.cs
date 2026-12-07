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

using System.Text.Json;
using LunarRay.Core.World;
using LunarRay.Core.World.Streaming;
using LunarRay.Core.Persistence;

namespace LunarRay.Core.Networking;

public sealed partial class ServerWorldHost
{
    private SnapshotTransfer? _snapshotTransfer;
    private readonly Dictionary<long, Dictionary<string, string>> _sentEntities = new();
    private readonly Dictionary<OctreeChunkCoord, (EditableOctreeWorld World, long Revision, string Json)> _chunkSnapshots = new();
    private readonly Dictionary<long, Dictionary<OctreeChunkCoord, string>> _sentChunks = new();
    private readonly Dictionary<string, DateTime> _snapshotWarnings = new();

    private bool TrySendSnapshot(long peer, string kind, string json)
    {
        try { _snapshotTransfer!.Send(peer, kind, json); return true; }
        catch (Exception ex)
        {
            string key = $"{peer}:{kind}";
            if (!_snapshotWarnings.TryGetValue(key, out var last) || (DateTime.UtcNow - last).TotalSeconds >= 10)
            {
                _logger.LogError($"Could not replicate {kind} snapshot to peer {peer}: {ex.Message}");
                _snapshotWarnings[key] = DateTime.UtcNow;
            }
            return false;
        }
    }

    public sealed record ReplicatedChunk(int X, int Y, int Z, byte[] Octree);

    private void ReplicateTerrain()
    {
        if (_players.Count == 0 || Streamer is null || _snapshotTransfer is null) return;
        var chunks = Streamer.GetReplicationChunks();
        var loaded = chunks.Select(c => c.Coord).ToHashSet();
        foreach (var coord in _chunkSnapshots.Keys.Where(c => !loaded.Contains(c)).ToArray()) _chunkSnapshots.Remove(coord);
        foreach (var chunk in chunks)
        {
            if (!_chunkSnapshots.TryGetValue(chunk.Coord, out var previous)
                || !ReferenceEquals(chunk.World, previous.World) || chunk.Revision != previous.Revision)
            {
                string json = JsonSerializer.Serialize(new ReplicatedChunk(chunk.Coord.X, chunk.Coord.Y, chunk.Coord.Z,
                    OctreeBinaryCodec.Serialize(chunk.World)));
                _chunkSnapshots[chunk.Coord] = (chunk.World, chunk.Revision, json);
            }
        }
        foreach (var player in _players.Values)
        {
            if (!_sentChunks.TryGetValue(player.PeerId, out var sent)) _sentChunks[player.PeerId] = sent = new();
            var focus = OctreeChunkCoord.FromWorldPosition(player.Node.Position, Streamer.ChunkWorldSize);
            var interest = new HashSet<OctreeChunkCoord>();
            foreach (var chunk in chunks)
            {
                if (Math.Abs((long)chunk.Coord.X - focus.X) > _settings.RenderDistance + 1
                    || Math.Abs((long)chunk.Coord.Z - focus.Z) > _settings.RenderDistance + 1) continue;
                interest.Add(chunk.Coord);
                string json = _chunkSnapshots[chunk.Coord].Json;
                if (sent.GetValueOrDefault(chunk.Coord) == json) continue;
                if (TrySendSnapshot(player.PeerId, "chunk", json)) sent[chunk.Coord] = json;
            }
            foreach (var coord in sent.Keys.Where(c => !interest.Contains(c)).ToArray())
            {
                if (TrySendSnapshot(player.PeerId, "chunk_forget", JsonSerializer.Serialize(new[] { coord.X, coord.Y, coord.Z })))
                    sent.Remove(coord);
            }
        }
    }

    private void ReplicateEntities()
    {
        if (_players.Count == 0) return;
        _snapshotTransfer ??= new SnapshotTransfer(_sessionScope, _transport.ServerPeerId, (_, _) => { });
        var entities = EntityManager.GetAll();
        var snapshots = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entity in entities)
        {
            try { snapshots[entity.EntityId] = JsonSerializer.Serialize(ReplicatedEntity.Capture(entity)); }
            catch (Exception ex)
            {
                string key = $"capture:{entity.EntityId}";
                if (!_snapshotWarnings.TryGetValue(key, out var last) || (DateTime.UtcNow - last).TotalSeconds >= 10)
                {
                    _logger.LogError($"Entity '{entity.EntityId}' could not be captured for replication: {ex.Message}");
                    _snapshotWarnings[key] = DateTime.UtcNow;
                }
            }
        }
        foreach (var player in _players.Values.ToArray())
        {
            if (!_sentEntities.TryGetValue(player.PeerId, out var sent))
                _sentEntities[player.PeerId] = sent = new(StringComparer.Ordinal);
            var visible = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entity in entities)
            {
                var context = PlayerEvent(player);
                context.Set("entityId", MoonSharp.Interpreter.DynValue.NewString(entity.EntityId));
                if (!EmitServerEvent("entity.replicating", context, decision: true)) continue;
                visible.Add(entity.EntityId);
                if (!snapshots.TryGetValue(entity.EntityId, out string? json)) continue;
                if (sent.GetValueOrDefault(entity.EntityId) == json) continue;
                if (TrySendSnapshot(player.PeerId, "entity", json)) sent[entity.EntityId] = json;
            }
            foreach (string id in sent.Keys.Where(id => !visible.Contains(id)).ToArray())
            {
                if (TrySendSnapshot(player.PeerId, "entity_removed", JsonSerializer.Serialize(id))) sent.Remove(id);
            }
        }
    }
}
