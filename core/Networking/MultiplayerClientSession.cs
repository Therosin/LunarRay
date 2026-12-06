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

namespace LunarRay.Core.Networking;

/// <summary>
/// Client-side multiplayer session wrapper managing join handshake, input emission,
/// and incoming replicated player/entity binary sync states.
/// </summary>
public sealed class MultiplayerClientSession : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly INetTransport _transport;
    private readonly NetScope _sessionScope;
    private readonly BinarySyncScope _syncScope;
    private readonly ConcurrentDictionary<uint, SyncEntityState> _playerStates = new();
    private readonly ConcurrentDictionary<uint, string> _playerNames = new();
    private readonly ConcurrentDictionary<TaskCompletionSource<WorldJoinResponse>, byte> _pendingJoins = new();
    private uint _inputSeq;
    private bool _disposed;

    public LuaState Lua { get; }
    public NetExposeRuntime NetRuntime { get; }
    public WorldJoinResponse? LocalJoinInfo { get; private set; }
    public IReadOnlyDictionary<uint, SyncEntityState> PlayerStates => _playerStates;
    public IReadOnlyDictionary<uint, string> PlayerNames => _playerNames;

    public event Action<PlayerLeftNotice>? OnPlayerLeft;

    public MultiplayerClientSession(INetTransport transport, LuaState? existingLua = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        Lua = existingLua ?? new LuaState();
        NetRuntime = new NetExposeRuntime(_transport, isDedicated: false);
        NetRuntime.BindLua(Lua);

        _sessionScope = NetRuntime.ChannelBus.OpenScope();
        _syncScope = NetRuntime.SyncStream.OpenScope();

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
                    });
            }
        });
    }

    public async Task<WorldJoinResponse> JoinAsync(
        string? playerName = null,
        int timeoutMs = 10_000,
        CancellationToken ct = default,
        string? playerId = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var reqJson = JsonSerializer.Serialize(new WorldJoinRequest(playerName, playerId), JsonOpts);

        var tcs = new TaskCompletionSource<WorldJoinResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingJoins[tcs] = 0;
        using var reg = ct.Register(() => tcs.TrySetCanceled(ct));

        try
        {
            if (_disposed)
            {
                tcs.TrySetCanceled(ct);
                return await tcs.Task.ConfigureAwait(false);
            }

            var sessionCh = _sessionScope.Channel(ServerWorldHost.SessionChannelName, "client_session");
            sessionCh.RequestJson(
                _transport.ServerPeerId,
                "join",
                reqJson,
                (err, respJson) =>
                {
                    if (!string.IsNullOrEmpty(err))
                    {
                        tcs.TrySetException(new InvalidOperationException($"World join failed: {err}"));
                        return;
                    }
                    try
                    {
                        var parsed = JsonSerializer.Deserialize<WorldJoinResponse>(respJson ?? "", JsonOpts)
                            ?? throw new InvalidDataException("Empty join response.");
                        LocalJoinInfo = parsed;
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
        finally
        {
            _pendingJoins.TryRemove(tcs, out _);
        }
    }

    public void SendInput(float moveForward, float moveRight, float yaw, float pitch, bool jump = false, bool sprint = false, bool crouch = false, float dt = 0.016f)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var cmd = new PlayerInputCommand(++_inputSeq, moveForward, moveRight, yaw, pitch, jump, sprint, crouch, dt);
        string json = JsonSerializer.Serialize(cmd, JsonOpts);
        _sessionScope.Emit(_transport.ServerPeerId, ServerWorldHost.SessionChannelName, "input", json, NetDelivery.Sequenced);
    }

    public void Pump()
    {
        if (!_disposed)
            NetRuntime.Pump();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var tcs in _pendingJoins.Keys)
            tcs.TrySetCanceled();
        _pendingJoins.Clear();
        _syncScope.Dispose();
        _sessionScope.Dispose();
        NetRuntime.Dispose();
    }
}
