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
using System.Text;

namespace LunarRay.Core.Networking;

public sealed partial class ServerWorldHost
{
    private SnapshotTransfer? _snapshotTransfer;
    private readonly Dictionary<long, Dictionary<string, string>> _sentEntities = new();
    private readonly Dictionary<OctreeChunkCoord, (EditableOctreeWorld World, long Revision, string Json)> _chunkSnapshots = new();
    private readonly Dictionary<long, Dictionary<OctreeChunkCoord, string>> _sentChunks = new();
    private readonly Dictionary<string, DateTime> _snapshotWarnings = new();
    private readonly Dictionary<string, (ReplicatedEntity State, string? Json)> _entityCaptures = new(StringComparer.OrdinalIgnoreCase);

    private bool TrySendSnapshot(long peer, string kind, string json, string key)
    {
        try { _snapshotTransfer!.Send(peer, kind, json, key.ToUpperInvariant()); return true; }
        catch (Exception ex)
        {
            string warningKey = $"{peer}:{kind}";
            if (!_snapshotWarnings.TryGetValue(warningKey, out var last) || (DateTime.UtcNow - last).TotalSeconds >= 10)
            {
                _logger.LogError($"Could not replicate {kind} snapshot to peer {peer}: {ex.Message}");
                _snapshotWarnings[warningKey] = DateTime.UtcNow;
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
                if (TrySendSnapshot(player.PeerId, "chunk", json, "chunk:" + chunk.Coord)) sent[chunk.Coord] = json;
            }
            foreach (var coord in sent.Keys.Where(c => !interest.Contains(c)).ToArray())
            {
                if (TrySendSnapshot(player.PeerId, "chunk_forget", JsonSerializer.Serialize(new[] { coord.X, coord.Y, coord.Z }), "chunk:" + coord))
                    sent.Remove(coord);
            }
        }
    }

    private void ReplicateEntities()
    {
        if (_players.Count == 0) return;
        _snapshotTransfer ??= new SnapshotTransfer(_sessionScope, _transport.ServerPeerId, (_, _) => { }, sender: true);
        var entities = EntityManager.GetAll();
        var alive = entities.Select(e => e.EntityId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string id in _entityCaptures.Keys.Where(id => !alive.Contains(id)).ToArray()) _entityCaptures.Remove(id);
        var snapshots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var currentStates = new Dictionary<string, ReplicatedEntity>(StringComparer.OrdinalIgnoreCase);
        foreach (var entity in entities)
        {
            try
            {
                var captured = ReplicatedEntity.Capture(entity);
                if (!_entityCaptures.TryGetValue(entity.EntityId, out var previous) || !captured.SamePublicState(previous.State))
                {
                    string json = JsonSerializer.Serialize(captured);
                    bool oversized = Encoding.UTF8.GetByteCount(json) > SnapshotTransfer.MaxSnapshotBytes;
                    previous = (captured, oversized ? null : json);
                    _entityCaptures[entity.EntityId] = previous;
                    if (oversized) _logger.LogError($"Entity '{entity.EntityId}' snapshot exceeds the 24 MiB transfer cap; suppressed until its public state changes.");
                }
                if (previous.Json is not null) snapshots[entity.EntityId] = previous.Json;
                currentStates[entity.EntityId] = captured;
            }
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
                _sentEntities[player.PeerId] = sent = new(StringComparer.OrdinalIgnoreCase);
            var visible = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entity in entities)
            {
                var context = PlayerEvent(player);
                context.Set("entityId", MoonSharp.Interpreter.DynValue.NewString(entity.EntityId));
                if (!EmitServerEvent("entity.replicating", context, decision: true)) continue;
                if (!ReferenceEquals(EntityManager.Get(entity.EntityId), entity)) continue;
                visible.Add(entity.EntityId);
                if (!snapshots.TryGetValue(entity.EntityId, out string? json)) continue;
                string jsonToSend = json;
                if (!sent.ContainsKey(entity.EntityId)
                    && currentStates.TryGetValue(entity.EntityId, out var current))
                {
                    // Time-only changes are suppressed from the shared snapshot cache so
                    // existing peers are not spammed, but a peer seeing this entity for the
                    // first time must get the current Time, not the stale cached one.
                    try
                    {
                        string freshJson = JsonSerializer.Serialize(current);
                        if (Encoding.UTF8.GetByteCount(freshJson) <= SnapshotTransfer.MaxSnapshotBytes)
                            jsonToSend = freshJson;
                    }
                    catch
                    {
                        // Fall back to the shared cached snapshot.
                    }
                }
                if (sent.GetValueOrDefault(entity.EntityId) == jsonToSend) continue;
                if (TrySendSnapshot(player.PeerId, "entity", jsonToSend, "entity:" + entity.EntityId)) sent[entity.EntityId] = jsonToSend;
            }
            foreach (string id in sent.Keys.Where(id => !visible.Contains(id)).ToArray())
            {
                if (TrySendSnapshot(player.PeerId, "entity_removed", JsonSerializer.Serialize(id), "entity:" + id)) sent.Remove(id);
            }
        }
    }
}
