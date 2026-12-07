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

using System.Text;

namespace LunarRay.Core.Networking;

/// <summary>
/// Scoped channel/event bus layered over INetTransport (adapted from ValheimJS socket-style channels).
/// Scopes own listener registrations and pending request callbacks, cleaned up via Release(owner) or Dispose().
/// </summary>
public sealed class NetChannelBus : IDisposable
{
    private readonly INetTransport _transport;
    private readonly Action<string> _logError;
    private readonly Queue<Action> _posted = new();
    private readonly HashSet<NetScope> _scopes = [];
    private bool _disposed;

    public NetChannelBus(INetTransport transport, Action<string>? logError = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _logError = logError ?? (_ => { });
    }

    public bool IsAvailable => !_disposed && _transport.IsAvailable;
    public long EverybodyPeerId => _transport.EverybodyPeerId;
    public long ServerPeerId => _transport.ServerPeerId;

    public NetScope OpenScope()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var scope = new NetScope(_transport, Post, _logError, s => _scopes.Remove(s));
        _scopes.Add(scope);
        return scope;
    }

    public void Post(Action action)
    {
        lock (_posted)
        {
            if (!_disposed)
                _posted.Enqueue(action);
        }
    }

    public void Pump()
    {
        while (true)
        {
            Action action;
            lock (_posted)
            {
                if (_posted.Count == 0)
                    return;
                action = _posted.Dequeue();
            }
            try
            {
                action();
            }
            catch (Exception ex)
            {
                _logError($"NetChannelBus completion failed: {ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        lock (_posted)
        {
            _disposed = true;
            _posted.Clear();
        }
        foreach (var scope in new List<NetScope>(_scopes))
            scope.Dispose();
        _scopes.Clear();
    }
}

public sealed class NetScope : IDisposable
{
    private sealed class Subscription
    {
        public string Owner = string.Empty;
        public IDisposable Registration = null!;
    }

    private sealed class PendingCall
    {
        public string Owner = string.Empty;
        public readonly CancellationTokenSource Cancellation = new();
        public Action<string?, string?> Callback = null!;
    }

    private readonly INetTransport _transport;
    private readonly Action<Action> _post;
    private readonly Action<string> _log;
    private readonly Action<NetScope> _onDispose;
    private readonly object _gate = new();
    private readonly Dictionary<int, Subscription> _subscriptions = new();
    private readonly Dictionary<Guid, PendingCall> _requests = new();
    private int _nextId;
    private bool _disposed;

    internal NetScope(INetTransport transport, Action<Action> post, Action<string> log, Action<NetScope> onDispose)
    {
        _transport = transport;
        _post = post;
        _log = log;
        _onDispose = onDispose;
    }

    public NetChannel Channel(string channel, string owner = "service")
        => new(this, owner, channel);

    public int On(string owner, string channel, string eventName, bool response, Func<NetMessage, string, string?> handler)
    {
        int id;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            id = ++_nextId;
        }

        var reg = _transport.Subscribe(channel, eventName, response, (msg, bytes) =>
        {
            lock (_gate)
            {
                if (_disposed || !_subscriptions.ContainsKey(id))
                    return [];
            }
            string? result = handler(msg, Encoding.UTF8.GetString(bytes));
            return response ? Encoding.UTF8.GetBytes(result ?? "null") : [];
        });

        bool attached = false;
        lock (_gate)
        {
            if (!_disposed)
            {
                _subscriptions[id] = new Subscription { Owner = owner, Registration = reg };
                attached = true;
            }
        }
        if (!attached)
        {
            reg.Dispose();
            ObjectDisposedException.ThrowIf(true, this);
        }
        return id;
    }

    public void Off(string owner, int id)
    {
        Subscription? sub;
        lock (_gate)
        {
            if (!_subscriptions.TryGetValue(id, out sub) || !string.Equals(sub.Owner, owner, StringComparison.Ordinal))
                return;
            _subscriptions.Remove(id);
        }
        sub.Registration.Dispose();
    }

    public void Emit(long targetPeerId, string channel, string eventName, string json, NetDelivery delivery = NetDelivery.ReliableOrdered)
    {
        lock (_gate)
            ObjectDisposedException.ThrowIf(_disposed, this);
        _transport.Send(targetPeerId, channel, eventName, Encoding.UTF8.GetBytes(json), delivery);
    }

    public void Request(string owner, long targetPeerId, string channel, string eventName, string json, int timeoutMs, Action<string?, string?> callback)
    {
        if (timeoutMs < 1 || timeoutMs > 300_000)
            throw new ArgumentOutOfRangeException(nameof(timeoutMs), "timeoutMs must be between 1 and 300000.");

        var id = Guid.NewGuid();
        var pending = new PendingCall { Owner = owner, Callback = callback };
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _requests[id] = pending;
        }

        Task<byte[]> task;
        try
        {
            task = _transport.RequestAsync(
                targetPeerId,
                channel,
                eventName,
                Encoding.UTF8.GetBytes(json),
                TimeSpan.FromMilliseconds(timeoutMs),
                pending.Cancellation.Token);
        }
        catch
        {
            PendingCall? removed = null;
            lock (_gate)
            {
                if (_requests.Remove(id, out removed))
                {
                    // Cleanup outside lock below.
                }
            }
            removed?.Cancellation.Dispose();
            throw;
        }

        _ = ObserveAsync(id, task);
    }

    private async Task ObserveAsync(Guid id, Task<byte[]> task)
    {
        string? error = null;
        string? data = null;
        try
        {
            data = Encoding.UTF8.GetString(await task.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            error = "Request cancelled";
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
        }

        _post(() =>
        {
            PendingCall? pending;
            lock (_gate)
            {
                if (!_requests.Remove(id, out pending))
                    return;
            }
            pending.Cancellation.Dispose();
            try
            {
                pending.Callback(error, data);
            }
            catch (Exception ex)
            {
                _log($"[{pending.Owner}] request callback failed: {ex.GetType().Name}: {ex.Message}");
            }
        });
    }

    public void Release(string owner)
    {
        List<Subscription> subsToDispose = [];
        List<PendingCall> callsToCancel = [];
        lock (_gate)
        {
            foreach (int id in new List<int>(_subscriptions.Keys))
            {
                if (_subscriptions.TryGetValue(id, out var sub) && string.Equals(sub.Owner, owner, StringComparison.Ordinal))
                {
                    _subscriptions.Remove(id);
                    subsToDispose.Add(sub);
                }
            }

            foreach (var id in new List<Guid>(_requests.Keys))
            {
                if (_requests.TryGetValue(id, out var pending) && string.Equals(pending.Owner, owner, StringComparison.Ordinal))
                {
                    _requests.Remove(id);
                    callsToCancel.Add(pending);
                }
            }
        }

        foreach (var sub in subsToDispose)
            sub.Registration.Dispose();

        foreach (var pending in callsToCancel)
        {
            try { pending.Cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
            pending.Cancellation.Dispose();
        }
    }

    public void Dispose()
    {
        List<Subscription> subsToDispose;
        List<PendingCall> callsToCancel;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            subsToDispose = [.. _subscriptions.Values];
            callsToCancel = [.. _requests.Values];
            _subscriptions.Clear();
            _requests.Clear();
        }

        foreach (var sub in subsToDispose)
            sub.Registration.Dispose();

        foreach (var pending in callsToCancel)
        {
            try { pending.Cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
            pending.Cancellation.Dispose();
        }
        _onDispose(this);
    }
}

public sealed class NetChannel
{
    private readonly NetScope _scope;
    private readonly string _owner;
    public string Name { get; }

    internal NetChannel(NetScope scope, string owner, string name)
    {
        _scope = scope;
        _owner = owner;
        Name = name;
    }

    public int OnJson(string eventName, Action<NetMessage, string> handler)
        => _scope.On(_owner, Name, eventName, false, (msg, json) => { handler(msg, json); return null; });

    public int HandleJson(string eventName, Func<NetMessage, string, string?> handler)
        => _scope.On(_owner, Name, eventName, true, handler);

    public void Off(int id) => _scope.Off(_owner, id);

    public void EmitJson(long targetPeerId, string eventName, string json, NetDelivery delivery = NetDelivery.ReliableOrdered)
        => _scope.Emit(targetPeerId, Name, eventName, json, delivery);

    public void RequestJson(long targetPeerId, string eventName, string json, Action<string?, string?> completed, int timeoutMs = 30_000)
        => _scope.Request(_owner, targetPeerId, Name, eventName, json, timeoutMs, completed);
}
