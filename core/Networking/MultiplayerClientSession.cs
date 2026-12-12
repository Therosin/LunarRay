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

using System.Collections.Concurrent;
using System.Text.Json;
using LunarRay.Lua;
using LunarRay.Core.Entities;
using LunarRay.Core.World;
using LunarRay.Core.World.Streaming;
using LunarRay.Core.Persistence;
using LunarRay.Core.Renderer;

namespace LunarRay.Core.Networking;

/// <summary>
/// Client-side multiplayer session wrapper managing join handshake, input emission,
/// and incoming replicated player/entity binary sync states.
/// </summary>
public sealed partial class MultiplayerClientSession : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly INetTransport _transport;
    private readonly NetScope _sessionScope;
    private readonly BinarySyncScope _syncScope;
    private readonly PlayerIdentity _identity;
    private readonly bool _ownsIdentity;
    private readonly bool _ownsLua;
    private readonly ConcurrentDictionary<uint, SyncEntityState> _playerStates = new();
    private readonly ConcurrentDictionary<uint, string> _playerNames = new();
    private readonly ConcurrentDictionary<CancellationTokenSource, byte> _pendingJoinCancels = new();
    private uint _inputSeq;
    private int _joinInFlight;
    private bool _disposed;
    private readonly SnapshotTransfer _snapshots;
    private readonly Dictionary<string, ReplicatedEntity> _entities = new(StringComparer.OrdinalIgnoreCase);
    private EntityManager? _entityManager;
    private OctreeChunkStreamer? _terrain;
    private readonly Dictionary<OctreeChunkCoord, byte[]> _chunks = new();
    public IReadOnlyDictionary<OctreeChunkCoord, byte[]> ChunkStates => _chunks;

    public void BindTerrain(OctreeChunkStreamer terrain)
    {
        if (_terrain is not null) _terrain.OnChunkLoaded -= ApplyChunkWhenLoaded;
        _terrain = terrain;
        terrain.BindRemoteAuthority();
        terrain.OnChunkLoaded += ApplyChunkWhenLoaded;
        foreach (var coord in _chunks.Keys) ApplyChunkWhenLoaded(coord);
    }

    private void ApplyChunkWhenLoaded(OctreeChunkCoord coord)
    {
        if (_chunks.TryGetValue(coord, out var bytes))
            _terrain?.ApplyReplicatedChunk(coord, OctreeBinaryCodec.Deserialize(bytes));
    }
    public IReadOnlyDictionary<string, ReplicatedEntity> EntityStates => _entities;

    public void BindEntities(EntityManager manager)
    {
        _entityManager = manager;
        foreach (var snapshot in _entities.Values) snapshot.Apply(manager);
        ReconcileAttachments();
    }

    private static void DetachReplica(EntityNode entity)
    {
        entity.ParentGrid?.AttachedChildren.Remove(entity);
        entity.ParentGrid = null;
        entity.AttachedSupportCell = null;
    }

    private void ReconcileAttachments()
    {
        if (_entityManager is null) return;
        foreach (var state in _entities.Values)
        {
            var child = _entityManager.Get(state.Id);
            if (child is null) continue;
            var parent = _entityManager.Get(state.ParentId);
            DetachReplica(child);
            if (parent is not null && state.SupportCell is { Length: 3 } cell && state.AttachedOffset is { Length: 3 } offset)
                _entityManager.AttachToGrid(child, parent, new(cell[0], cell[1], cell[2]),
                    ReplicatedEntity.Vector(offset), state.AttachedYaw);
        }
    }

    private void ReceiveSnapshot(string kind, string json)
    {
        if (kind == "chunk_forget")
        {
            var coord = JsonSerializer.Deserialize<int[]>(json);
            if (coord is { Length: 3 }) _chunks.Remove(new(coord[0], coord[1], coord[2]));
        }
        else if (kind == "chunk")
        {
            var chunk = JsonSerializer.Deserialize<ServerWorldHost.ReplicatedChunk>(json);
            if (chunk is null) return;
            var decoded = OctreeBinaryCodec.Deserialize(chunk.Octree);
            var coord = new OctreeChunkCoord(chunk.X, chunk.Y, chunk.Z);
            _terrain?.ApplyReplicatedChunk(coord, decoded);
            _chunks[coord] = chunk.Octree;
        }
        else if (kind == "entity")
        {
            var snapshot = JsonSerializer.Deserialize<ReplicatedEntity>(json);
            if (snapshot is null) return;
            var previous = _entities.GetValueOrDefault(snapshot.Id);
            var prevalidatedGrid = snapshot.Validate(previous);
            if (_entityManager is not null) snapshot.Apply(_entityManager, previous, prevalidatedGrid);
            else prevalidatedGrid?.Dispose();
            _entities[snapshot.Id] = snapshot;
            ReconcileAttachments();
        }
        else if (kind == "entity_removed")
        {
            string? id = JsonSerializer.Deserialize<string>(json);
            if (id is null) return;
            _entities.Remove(id);
            if (_entityManager?.Get(id) is { } removed)
                foreach (var child in removed.AttachedChildren.ToArray()) DetachReplica(child);
            _entityManager?.Destroy(id);
            ReconcileAttachments();
        }
    }

    public LuaState Lua { get; }
    public NetExposeRuntime NetRuntime { get; }
    public PlayerIdentity Identity => _identity;
    public WorldJoinResponse? LocalJoinInfo { get; private set; }
    public IReadOnlyDictionary<uint, SyncEntityState> PlayerStates => _playerStates;
    public IReadOnlyDictionary<uint, string> PlayerNames => _playerNames;

    public event Action<PlayerLeftNotice>? OnPlayerLeft;

    public MultiplayerClientSession(INetTransport transport, LuaState? existingLua = null, PlayerIdentity? identity = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        if (identity is null)
        {
            _identity = PlayerIdentity.CreateEphemeral();
            _ownsIdentity = true;
        }
        else
        {
            _identity = identity;
            _ownsIdentity = false;
        }
        _ownsLua = existingLua is null;
        Lua = existingLua ?? new LuaState();
        NetRuntime = new NetExposeRuntime(_transport, isDedicated: false);
        NetRuntime.BindLua(Lua);

        _sessionScope = NetRuntime.ChannelBus.OpenScope();
        _syncScope = NetRuntime.SyncStream.OpenScope();
        _snapshots = new SnapshotTransfer(_sessionScope, _transport.ServerPeerId, ReceiveSnapshot);
        BindActionLua();

        var sessionCh = _sessionScope.Channel(ServerWorldHost.SessionChannelName, "client_session");
        sessionCh.OnJson("player_joined", (msg, json) =>
        {
            try
            {
                var joined = JsonSerializer.Deserialize<PlayerJoinedNotice>(json, JsonOpts);
                if (joined is not null && !string.IsNullOrWhiteSpace(joined.DisplayName))
                    _playerNames[joined.NetId] = joined.DisplayName;
            }
            catch
            {
                // Ignore malformed join notification.
            }
        });

        sessionCh.OnJson("player_left", (msg, json) =>
        {
            try
            {
                var left = JsonSerializer.Deserialize<PlayerLeftNotice>(json, JsonOpts);
                if (left is not null)
                {
                    _playerStates.TryRemove(left.NetId, out _);
                    _playerNames.TryRemove(left.NetId, out _);
                    OnPlayerLeft?.Invoke(left);
                }
            }
            catch
            {
                // Ignore malformed leave notification.
            }
        });

        _syncScope.On("client_sync", ServerWorldHost.PlayerSyncStreamName, (_, states) =>
        {
            foreach (var delta in states)
            {
                _playerStates.AddOrUpdate(
                    delta.NetId,
                    _ => delta,
                    (_, prev) => new SyncEntityState
                    {
                        NetId = delta.NetId,
                        X = delta.X ?? prev.X,
                        Y = delta.Y ?? prev.Y,
                        Z = delta.Z ?? prev.Z,
                        Yaw = delta.Yaw ?? prev.Yaw,
                        Pitch = delta.Pitch ?? prev.Pitch,
                        Flags = delta.Flags ?? prev.Flags,
                        Vx = delta.Vx ?? prev.Vx,
                        Vy = delta.Vy ?? prev.Vy,
                        Vz = delta.Vz ?? prev.Vz,
                        AckSequence = delta.AckSequence ?? prev.AckSequence,
                        ServerStep = delta.ServerStep ?? prev.ServerStep,
                    });
            }
        });
    }

    public Task<ServerWorldHost.ActionResponse> InteractAsync(string entityId, int timeoutMs = 5000, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return RequestSessionJsonAsync<ServerWorldHost.InteractRequest, ServerWorldHost.ActionResponse>(
            "interact", new ServerWorldHost.InteractRequest(entityId), timeoutMs, "interact", ct);
    }

    public Task<ServerWorldHost.ActionResponse> EditTerrainAsync(string action, int depth, string? blockId = null,
        int timeoutMs = 5000, CancellationToken ct = default, string? resourceId = null, string? coverId = null)
        => EditTerrainRequestAsync(new(action, depth, blockId, resourceId, coverId), timeoutMs, ct);

    /// <summary>Sends a full authoritative terrain edit request (place/break/paint/sculpt/cover/effect).</summary>
    public Task<ServerWorldHost.ActionResponse> EditTerrainRequestAsync(ServerWorldHost.TerrainEditRequest request,
        int timeoutMs = 5000, CancellationToken ct = default)
        => RequestSessionJsonAsync<ServerWorldHost.TerrainEditRequest, ServerWorldHost.ActionResponse>(
            "terrain_edit", request, timeoutMs, "terrain_edit", ct);

    public async Task<WorldJoinResponse> JoinAsync(
        string? playerName = null,
        int timeoutMs = 10_000,
        CancellationToken ct = default,
        PlayerIdentity? identityOverride = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Interlocked.CompareExchange(ref _joinInFlight, 1, 0) != 0)
            throw new InvalidOperationException("A join handshake is already in progress for this session.");

        var activeIdentity = identityOverride ?? _identity;

        using var linkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _pendingJoinCancels[linkCts] = 0;

        try
        {
            var challenge = await RequestSessionJsonAsync<AuthChallengeRequest, AuthChallengeResponse>(
                "auth_challenge",
                new AuthChallengeRequest(activeIdentity.PublicKeyBase64),
                timeoutMs,
                "Auth challenge",
                linkCts.Token).ConfigureAwait(false);

            if (_disposed || linkCts.IsCancellationRequested)
                throw new OperationCanceledException(linkCts.Token);

            if (string.IsNullOrWhiteSpace(challenge.NonceBase64))
                throw new InvalidDataException("Server returned an empty auth challenge nonce.");

            byte[] nonce = Convert.FromBase64String(challenge.NonceBase64);
            string signature = activeIdentity.SignChallenge(nonce);

            var parsed = await RequestSessionJsonAsync<WorldJoinRequest, WorldJoinResponse>(
                "join",
                new WorldJoinRequest(playerName, activeIdentity.PublicKeyBase64, signature),
                timeoutMs,
                "World join",
                linkCts.Token).ConfigureAwait(false);

            if (_disposed || linkCts.IsCancellationRequested)
                throw new OperationCanceledException(linkCts.Token);

            LocalJoinInfo = parsed;
            return parsed;
        }
        finally
        {
            _pendingJoinCancels.TryRemove(linkCts, out _);
            Volatile.Write(ref _joinInFlight, 0);
        }
    }

    private async Task<TResp> RequestSessionJsonAsync<TReq, TResp>(
        string eventName,
        TReq payload,
        int timeoutMs,
        string operationName,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string reqJson = JsonSerializer.Serialize(payload, JsonOpts);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _pendingJoinCancels[operation] = 0;
        ct = operation.Token;
        try
        {
            var tcs = new TaskCompletionSource<TResp>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));

            if (_disposed || ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(ct);
                return await tcs.Task.ConfigureAwait(false);
            }

            var sessionCh = _sessionScope.Channel(ServerWorldHost.SessionChannelName, "client_session");
            sessionCh.RequestJson(
                _transport.ServerPeerId,
                eventName,
                reqJson,
                (err, respJson) =>
                {
                    if (!string.IsNullOrEmpty(err))
                    {
                        tcs.TrySetException(new InvalidOperationException($"{operationName} failed: {err}"));
                        return;
                    }
                    try
                    {
                        var parsed = JsonSerializer.Deserialize<TResp>(respJson ?? string.Empty, JsonOpts)
                            ?? throw new InvalidDataException($"Empty {operationName} response.");
                        tcs.TrySetResult(parsed);
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetException(ex);
                    }
                },
                timeoutMs);

            return await tcs.Task.ConfigureAwait(false);
        }
        finally { _pendingJoinCancels.TryRemove(operation, out _); }
    }

    public void SendInput(float moveForward, float moveRight, float yaw, float pitch, bool jump = false, bool sprint = false, bool crouch = false, float dt = 0.016f, bool jumpPressed = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var cmd = new PlayerInputCommand(++_inputSeq, moveForward, moveRight, yaw, pitch, jump, sprint, crouch, dt, jumpPressed);
        SendCommand(cmd);
    }

    /// <summary>Sends a pre-built input command (used by fixed-step prediction and replay).</summary>
    public void SendCommand(PlayerInputCommand cmd)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string json = JsonSerializer.Serialize(cmd, JsonOpts);
        _sessionScope.Emit(_transport.ServerPeerId, ServerWorldHost.SessionChannelName, "input", json, NetDelivery.Sequenced);
    }

    public void SendClientReady()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _sessionScope.Emit(_transport.ServerPeerId, ServerWorldHost.SessionChannelName, "client_ready", "{}", NetDelivery.ReliableOrdered);
    }

    public void Pump()
    {
        if (!_disposed)
        {
            NetRuntime.Pump();
            _snapshots.Pump();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_terrain is not null) _terrain.OnChunkLoaded -= ApplyChunkWhenLoaded;
        _terrain = null;
        _entityManager = null;
        _chunks.Clear();
        _entities.Clear();
        _snapshots.Clear();
        foreach (var cts in _pendingJoinCancels.Keys)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        _pendingJoinCancels.Clear();
        _syncScope.Dispose();
        _sessionScope.Dispose();
        NetRuntime.Dispose();
        if (_ownsIdentity)
            _identity.Dispose();
        if (_ownsLua) Lua.Dispose();
    }
}
