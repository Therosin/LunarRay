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
    private readonly ConcurrentDictionary<uint, SyncEntityState> _playerStates = new();
    private readonly ConcurrentDictionary<uint, string> _playerNames = new();
    private readonly ConcurrentDictionary<CancellationTokenSource, byte> _pendingJoinCancels = new();
    private uint _inputSeq;
    private int _joinInFlight;
    private bool _disposed;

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

    public void SendInput(float moveForward, float moveRight, float yaw, float pitch, bool jump = false, bool sprint = false, bool crouch = false, float dt = 0.016f)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var cmd = new PlayerInputCommand(++_inputSeq, moveForward, moveRight, yaw, pitch, jump, sprint, crouch, dt);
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
            NetRuntime.Pump();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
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
    }
}
