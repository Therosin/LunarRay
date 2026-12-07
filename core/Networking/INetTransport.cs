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

namespace LunarRay.Core.Networking;

/// <summary>
/// Wire delivery guarantees matching both LiteNetLib channels and CryEngine Net.Expose flags.
/// </summary>
public enum NetDelivery : byte
{
    ReliableOrdered = 0,
    ReliableUnordered = 1,
    Sequenced = 2,
    Unreliable = 3,
}

/// <summary>
/// Routed peer identity and channel/event address carried on every incoming message.
/// </summary>
public sealed record NetMessage(long SenderPeerId, string Channel, string EventName);

/// <summary>
/// Exception surfaced when a remote request/RPC handler fails.
/// </summary>
public sealed class NetRemoteException : Exception
{
    public NetRemoteException(string message) : base(message) { }
}

/// <summary>
/// Shared transport seam used by NetChannelBus, BinarySyncStream, and NetExposeRuntime.
/// Backed by LiteNetTransport for UDP multiplayer or LoopbackTransport for singleplayer/tests.
/// </summary>
public interface INetTransport : IDisposable
{
    bool IsAvailable { get; }
    bool IsServer { get; }
    bool IsClient { get; }
    long LocalPeerId { get; }
    long ServerPeerId { get; }
    long EverybodyPeerId { get; }

    IReadOnlyCollection<long> ConnectedPeers { get; }

    /// <summary>
    /// Optional server/host admission filter evaluated before routing incoming requests or notifications.
    /// Returning <c>false</c> rejects unauthenticated peers centrally across all channels, sync streams, and RPCs.
    /// </summary>
    Func<long, string, string, bool>? IncomingPeerFilter { get; set; }

    event Action<long>? OnPeerConnected;
    event Action<long>? OnPeerDisconnected;

    IDisposable Subscribe(
        string channel,
        string eventName,
        bool responds,
        Func<NetMessage, byte[], byte[]> handler);

    void Send(
        long targetPeerId,
        string channel,
        string eventName,
        byte[] payload,
        NetDelivery delivery = NetDelivery.ReliableOrdered);

    Task<byte[]> RequestAsync(
        long targetPeerId,
        string channel,
        string eventName,
        byte[] payload,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);

    void PollEvents();

    void DisconnectPeer(long peerId, string? reason = null) { }
}
