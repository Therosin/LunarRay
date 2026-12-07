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

namespace LunarRay.Core.Networking;

/// <summary>
/// Zero-socket in-process transport hub connecting a loopback Server peer (ID 1) and one or more Client peers.
/// Enables identical authoritative network code for singleplayer and fast headless integration tests.
/// </summary>
public sealed class LoopbackNetwork : IDisposable
{
    public const long ServerId = 1;
    public const long BroadcastPeerId = -1;

    private readonly object _gate = new();
    private readonly Dictionary<long, LoopbackPeer> _peers = new();
    private long _nextClientId = 2;
    private bool _disposed;

    public LoopbackPeer Server { get; }

    public LoopbackNetwork()
    {
        Server = new LoopbackPeer(this, ServerId, isServer: true);
        _peers[ServerId] = Server;
    }

    public LoopbackPeer ConnectClient()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        LoopbackPeer client;
        long id;
        lock (_gate)
        {
            id = _nextClientId++;
            client = new LoopbackPeer(this, id, isServer: false);
            _peers[id] = client;
            Server.NotifyPeerConnected(id);
            client.NotifyPeerConnected(ServerId);
        }
        return client;
    }

    public void PumpAll()
    {
        LoopbackPeer[] snapshot;
        lock (_gate)
            snapshot = [.. _peers.Values];
        foreach (var p in snapshot)
            p.PollEvents();
    }

    internal void RouteFrame(long senderPeerId, long targetPeerId, byte[] frame)
    {
        if (_disposed) return;

        if (targetPeerId == BroadcastPeerId)
        {
            LoopbackPeer[] targets;
            lock (_gate)
                targets = _peers.Values.Where(p => p.LocalPeerId != senderPeerId).ToArray();
            foreach (var p in targets)
                p.EnqueueIncoming(senderPeerId, frame);
            return;
        }

        LoopbackPeer? target;
        lock (_gate)
            _peers.TryGetValue(targetPeerId, out target);
        target?.EnqueueIncoming(senderPeerId, frame);
    }

    internal IReadOnlyCollection<long> GetConnectedPeersFor(long localPeerId, bool isServer)
    {
        lock (_gate)
        {
            if (isServer)
                return _peers.Keys.Where(id => id != ServerId).ToArray();
            return _peers.ContainsKey(localPeerId) && _peers.ContainsKey(ServerId) ? [ServerId] : [];
        }
    }

    internal void DisconnectPeer(long peerId)
    {
        LoopbackPeer? removed;
        lock (_gate)
        {
            if (!_peers.Remove(peerId, out removed))
                return;
        }
        if (peerId != ServerId)
        {
            Server.NotifyPeerDisconnected(peerId);
            removed.NotifyPeerDisconnected(ServerId);
        }
        else
        {
            LoopbackPeer[] clients;
            lock (_gate)
                clients = [.. _peers.Values];
            foreach (var c in clients)
                c.NotifyPeerDisconnected(ServerId);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        LoopbackPeer[] all;
        lock (_gate)
        {
            all = [.. _peers.Values];
            _peers.Clear();
        }
        foreach (var p in all)
            p.Dispose();
    }
}

public sealed class LoopbackPeer : INetTransport
{
    private readonly LoopbackNetwork _hub;
    private readonly TransportEndpointCore _core = new();
    private readonly ConcurrentQueue<(long Sender, byte[] Frame)> _inbox = new();
    private bool _disposed;

    internal LoopbackPeer(LoopbackNetwork hub, long peerId, bool isServer)
    {
        _hub = hub;
        LocalPeerId = peerId;
        IsServer = isServer;
    }

    public bool IsAvailable => !_disposed;
    public bool IsServer { get; }
    public bool IsClient => !IsServer;
    public long LocalPeerId { get; }
    public long ServerPeerId => LoopbackNetwork.ServerId;
    public long EverybodyPeerId => LoopbackNetwork.BroadcastPeerId;

    public IReadOnlyCollection<long> ConnectedPeers => _hub.GetConnectedPeersFor(LocalPeerId, IsServer);

    public Func<long, string, string, bool>? IncomingPeerFilter
    {
        get => _core.IncomingPeerFilter;
        set => _core.IncomingPeerFilter = value;
    }

    public event Action<long>? OnPeerConnected;
    public event Action<long>? OnPeerDisconnected;

    public IDisposable Subscribe(string channel, string eventName, bool responds, Func<NetMessage, byte[], byte[]> handler)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _core.Subscribe(channel, eventName, responds, handler);
    }

    public void Send(long targetPeerId, string channel, string eventName, byte[] payload, NetDelivery delivery = NetDelivery.ReliableOrdered)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(payload);
        byte[] frame = NetEnvelopeCodec.Encode(NetEnvelopeKind.Notification, channel, eventName, string.Empty, payload);
        _hub.RouteFrame(LocalPeerId, targetPeerId, frame);
    }

    public Task<byte[]> RequestAsync(
        long targetPeerId,
        string channel,
        string eventName,
        byte[] payload,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (targetPeerId <= 0 || targetPeerId == EverybodyPeerId)
            throw new ArgumentOutOfRangeException(nameof(targetPeerId), "Requests require a single target peer.");

        return _core.SendRequestAsync(
            targetPeerId,
            channel,
            eventName,
            payload,
            timeout,
            cancellationToken,
            frame => _hub.RouteFrame(LocalPeerId, targetPeerId, frame));
    }

    public void PollEvents()
    {
        if (_disposed) return;
        while (_inbox.TryDequeue(out var pkt))
        {
            var env = NetEnvelopeCodec.Decode(pkt.Frame);
            _core.DispatchEnvelope(pkt.Sender, env, replyFrame => _hub.RouteFrame(LocalPeerId, pkt.Sender, replyFrame));
        }
    }

    public void DisconnectPeer(long peerId, string? reason = null)
    {
        if (_disposed)
            return;
        if (!IsServer)
        {
            if (peerId == ServerPeerId)
                _hub.DisconnectPeer(LocalPeerId);
            return;
        }
        _hub.DisconnectPeer(peerId);
    }

    internal void EnqueueIncoming(long sender, byte[] frame)
    {
        if (!_disposed)
            _inbox.Enqueue((sender, frame));
    }

    internal void NotifyPeerConnected(long peerId) => OnPeerConnected?.Invoke(peerId);
    internal void NotifyPeerDisconnected(long peerId) => OnPeerDisconnected?.Invoke(peerId);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _core.Clear();
        _hub.DisconnectPeer(LocalPeerId);
    }
}
