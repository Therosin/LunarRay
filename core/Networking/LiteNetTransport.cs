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
using System.Net;
using LiteNetLib;

namespace LunarRay.Core.Networking;

/// <summary>
/// UDP multiplayer transport powered by LiteNetLib.
/// Uses the same INetTransport contract and NetEnvelopeCodec framing as LoopbackTransport.
/// </summary>
public sealed class LiteNetTransport : INetTransport
{
    public const long HostServerPeerId = 1;
    public const long BroadcastPeerId = -1;

    private readonly EventBasedNetListener _listener = new();
    private readonly NetManager _manager;
    private readonly TransportEndpointCore _core = new();
    private readonly ConcurrentDictionary<long, NetPeer> _peersByWireId = new();
    private NetPeer? _serverPeer;
    private bool _disposed;

    private LiteNetTransport(bool isServer)
    {
        IsServer = isServer;
        _manager = new NetManager(_listener)
        {
            AutoRecycle = true,
            ChannelsCount = 4,
            DisconnectTimeout = 10_000,
            PingInterval = 1_000,
        };
    }

    public bool IsAvailable => !_disposed && _manager.IsRunning;
    public bool IsServer { get; }
    public bool IsClient => !IsServer;
    public int LocalPort => _manager.LocalPort;
    public long LocalPeerId => IsServer ? HostServerPeerId : (_serverPeer is not null ? _serverPeer.RemoteId + 2 : 2);
    public long ServerPeerId => HostServerPeerId;
    public long EverybodyPeerId => BroadcastPeerId;

    public IReadOnlyCollection<long> ConnectedPeers
    {
        get
        {
            if (IsServer)
                return [.. _peersByWireId.Keys];
            return _serverPeer is { ConnectionState: ConnectionState.Connected } ? [HostServerPeerId] : [];
        }
    }

    public event Action<long>? OnPeerConnected;
    public event Action<long>? OnPeerDisconnected;

    public static LiteNetTransport StartServer(int port = 27015, string connectionKey = "LunarRay:v1", int maxPeers = 16)
    {
        var transport = new LiteNetTransport(isServer: true);
        transport.WireEvents(connectionKey, maxPeers);
        if (!transport._manager.Start(IPAddress.Any, IPAddress.IPv6Any, port))
        {
            transport.Dispose();
            throw new InvalidOperationException($"Failed to start UDP server on port {port}.");
        }
        return transport;
    }

    public static LiteNetTransport ConnectClient(string host, int port = 27015, string connectionKey = "LunarRay:v1")
    {
        if (string.IsNullOrWhiteSpace(host))
            throw new ArgumentException("Server host cannot be empty.", nameof(host));

        var transport = new LiteNetTransport(isServer: false);
        transport.WireEvents(connectionKey, maxPeers: 1);
        if (!transport._manager.Start())
        {
            transport.Dispose();
            throw new InvalidOperationException("Failed to start UDP client socket.");
        }
        transport._serverPeer = transport._manager.Connect(host.Trim(), port, connectionKey);
        return transport;
    }

    private void WireEvents(string connectionKey, int maxPeers)
    {
        _listener.ConnectionRequestEvent += request =>
        {
            if (!IsServer)
            {
                request.Reject();
                return;
            }
            if (_manager.ConnectedPeersCount < Math.Max(1, maxPeers))
                request.AcceptIfKey(connectionKey);
            else
                request.Reject();
        };

        _listener.PeerConnectedEvent += peer =>
        {
            long wireId = MapWirePeerId(peer);
            if (IsServer)
                _peersByWireId[wireId] = peer;
            else
                _serverPeer = peer;
            OnPeerConnected?.Invoke(wireId);
        };

        _listener.PeerDisconnectedEvent += (peer, disconnectInfo) =>
        {
            long wireId = MapWirePeerId(peer);
            if (IsServer)
                _peersByWireId.TryRemove(wireId, out _);
            else if (ReferenceEquals(peer, _serverPeer))
                _serverPeer = null;
            OnPeerDisconnected?.Invoke(wireId);
        };

        _listener.NetworkReceiveEvent += (peer, reader, _, _) =>
        {
            try
            {
                byte[] bytes = reader.GetRemainingBytes();
                var env = NetEnvelopeCodec.Decode(bytes);
                long senderId = MapWirePeerId(peer);
                _core.DispatchEnvelope(senderId, env, replyFrame => peer.Send(replyFrame, DeliveryMethod.ReliableOrdered));
            }
            catch
            {
                // Ignore malformed packets from external peers cleanly.
            }
        };
    }

    private long MapWirePeerId(NetPeer peer)
        => IsServer ? ((long)peer.Id + 2L) : HostServerPeerId;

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
        SendRawFrame(targetPeerId, frame, ToDeliveryMethod(delivery));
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
            frame => SendRawFrame(targetPeerId, frame, DeliveryMethod.ReliableOrdered));
    }

    public void PollEvents()
    {
        if (!_disposed && _manager.IsRunning)
            _manager.PollEvents();
    }

    private void SendRawFrame(long targetPeerId, byte[] frame, DeliveryMethod method)
    {
        if (targetPeerId == BroadcastPeerId)
        {
            _manager.SendToAll(frame, method);
            return;
        }

        if (IsServer)
        {
            if (_peersByWireId.TryGetValue(targetPeerId, out var clientPeer))
                clientPeer.Send(frame, method);
        }
        else if (targetPeerId == HostServerPeerId && _serverPeer is { ConnectionState: ConnectionState.Connected })
        {
            _serverPeer.Send(frame, method);
        }
    }

    private static DeliveryMethod ToDeliveryMethod(NetDelivery delivery) => delivery switch
    {
        NetDelivery.ReliableOrdered => DeliveryMethod.ReliableOrdered,
        NetDelivery.ReliableUnordered => DeliveryMethod.ReliableUnordered,
        NetDelivery.Sequenced => DeliveryMethod.Sequenced,
        NetDelivery.Unreliable => DeliveryMethod.Unreliable,
        _ => DeliveryMethod.ReliableOrdered,
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _core.Clear();
        _peersByWireId.Clear();
        _serverPeer = null;
        if (_manager.IsRunning)
            _manager.Stop();
    }
}
