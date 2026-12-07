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

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;

namespace LunarRay.Core.Networking;

internal enum NetEnvelopeKind : byte
{
    Request = 1,
    Response = 2,
    Notification = 3,
    Error = 4,
}

internal readonly record struct NetEnvelope(
    NetEnvelopeKind Kind,
    string Channel,
    string EventName,
    string RequestId,
    byte[] Payload);

/// <summary>
/// Shared binary framing and dispatch hub for transports (LoopbackTransport / LiteNetTransport).
/// </summary>
internal static class NetEnvelopeCodec
{
    public const byte WireVersion = 1;
    public const int MaxPayloadBytes = 256 * 1024;
    public const int MaxPendingRequests = 1024;

    public static void ValidateName(string value, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 256 || value.IndexOf('\0') >= 0)
            throw new ArgumentException("Network channel/event names must be non-empty, <= 256 chars, and contain no NUL.", paramName);
    }

    public static byte[] Encode(NetEnvelopeKind kind, string channel, string eventName, string requestId, byte[] payload)
    {
        ValidateName(channel, nameof(channel));
        ValidateName(eventName, nameof(eventName));
        if (requestId.Length > 64)
            throw new ArgumentException("Request ID exceeds 64 characters.", nameof(requestId));
        if (payload.Length > MaxPayloadBytes)
            throw new InvalidOperationException($"Network payload exceeds {MaxPayloadBytes} bytes.");

        byte[] chBytes = Encoding.UTF8.GetBytes(channel);
        byte[] evBytes = Encoding.UTF8.GetBytes(eventName);
        byte[] idBytes = Encoding.UTF8.GetBytes(requestId);

        int total = 2 + 2 + chBytes.Length + 2 + evBytes.Length + 1 + idBytes.Length + 4 + payload.Length;
        byte[] buf = new byte[total];
        int offset = 0;

        buf[offset++] = WireVersion;
        buf[offset++] = (byte)kind;

        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(offset), (ushort)chBytes.Length);
        offset += 2;
        chBytes.CopyTo(buf, offset);
        offset += chBytes.Length;

        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(offset), (ushort)evBytes.Length);
        offset += 2;
        evBytes.CopyTo(buf, offset);
        offset += evBytes.Length;

        buf[offset++] = (byte)idBytes.Length;
        idBytes.CopyTo(buf, offset);
        offset += idBytes.Length;

        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(offset), payload.Length);
        offset += 4;
        payload.CopyTo(buf, offset);
        return buf;
    }

    public static NetEnvelope Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 11 || data[0] != WireVersion)
            throw new InvalidDataException("Invalid or unsupported network envelope header.");

        var kind = (NetEnvelopeKind)data[1];
        if (kind is < NetEnvelopeKind.Request or > NetEnvelopeKind.Error)
            throw new InvalidDataException($"Invalid network envelope kind {(byte)kind}.");

        int offset = 2;
        ushort chLen = ReadUInt16(data, ref offset);
        string channel = ReadString(data, ref offset, chLen);

        ushort evLen = ReadUInt16(data, ref offset);
        string eventName = ReadString(data, ref offset, evLen);

        if (offset >= data.Length)
            throw new InvalidDataException("Truncated request id.");
        byte idLen = data[offset++];
        if (idLen > 64)
            throw new InvalidDataException("Request id exceeds max length.");
        string reqId = ReadString(data, ref offset, idLen);

        if (offset + 4 > data.Length)
            throw new InvalidDataException("Truncated payload length.");
        int payLen = BinaryPrimitives.ReadInt32BigEndian(data.Slice(offset, 4));
        offset += 4;
        if (payLen < 0 || payLen > MaxPayloadBytes || offset + payLen != data.Length)
            throw new InvalidDataException("Invalid or truncated envelope payload.");

        ValidateName(channel, nameof(channel));
        ValidateName(eventName, nameof(eventName));
        byte[] payload = payLen == 0 ? [] : data.Slice(offset, payLen).ToArray();
        return new NetEnvelope(kind, channel, eventName, reqId, payload);
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> data, ref int offset)
    {
        if (offset + 2 > data.Length)
            throw new InvalidDataException("Truncated envelope string length.");
        ushort val = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));
        offset += 2;
        return val;
    }

    private static string ReadString(ReadOnlySpan<byte> data, ref int offset, int byteCount)
    {
        if (offset + byteCount > data.Length)
            throw new InvalidDataException("Truncated envelope string bytes.");
        string s = Encoding.UTF8.GetString(data.Slice(offset, byteCount));
        offset += byteCount;
        return s;
    }
}

/// <summary>
/// Shared subscription and request/response dispatcher used by transport implementations.
/// </summary>
internal sealed class TransportEndpointCore
{
    private sealed class HandlerEntry
    {
        public required bool Responds;
        public required Func<NetMessage, byte[], byte[]> Callback;
    }

    private sealed class PendingRequest
    {
        public required long PeerId;
        public required string Channel;
        public required string EventName;
        public readonly TaskCompletionSource<byte[]> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class SubscriptionHandle(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, List<HandlerEntry>> _handlers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingRequest> _pending = new(StringComparer.Ordinal);

    public Func<long, string, string, bool>? IncomingPeerFilter { get; set; }

    private static string Key(string channel, string eventName) => channel + "\0" + eventName;

    public IDisposable Subscribe(string channel, string eventName, bool responds, Func<NetMessage, byte[], byte[]> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        NetEnvelopeCodec.ValidateName(channel, nameof(channel));
        NetEnvelopeCodec.ValidateName(eventName, nameof(eventName));

        string key = Key(channel, eventName);
        var entry = new HandlerEntry { Responds = responds, Callback = handler };
        lock (_gate)
        {
            if (!_handlers.TryGetValue(key, out var list))
            {
                list = [];
                _handlers[key] = list;
            }
            if (responds && list.Exists(static h => h.Responds))
                throw new InvalidOperationException($"A responding handler is already registered for '{channel}/{eventName}'.");
            list.Add(entry);
        }

        return new SubscriptionHandle(() =>
        {
            lock (_gate)
            {
                if (_handlers.TryGetValue(key, out var list))
                {
                    list.Remove(entry);
                    if (list.Count == 0)
                        _handlers.Remove(key);
                }
            }
        });
    }

    public async Task<byte[]> SendRequestAsync(
        long targetPeerId,
        string channel,
        string eventName,
        byte[] payload,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        Action<byte[]> transmitFrame)
    {
        ArgumentNullException.ThrowIfNull(payload);
        NetEnvelopeCodec.ValidateName(channel, nameof(channel));
        NetEnvelopeCodec.ValidateName(eventName, nameof(eventName));
        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        cancellationToken.ThrowIfCancellationRequested();

        if (_pending.Count >= NetEnvelopeCodec.MaxPendingRequests)
            throw new InvalidOperationException("Too many pending network requests.");

        string requestId = Guid.NewGuid().ToString("N");
        var pending = new PendingRequest
        {
            PeerId = targetPeerId,
            Channel = channel,
            EventName = eventName,
        };
        if (!_pending.TryAdd(requestId, pending))
            throw new InvalidOperationException("Duplicate request ID collision.");

        try
        {
            byte[] frame = NetEnvelopeCodec.Encode(NetEnvelopeKind.Request, channel, eventName, requestId, payload);
            transmitFrame(frame);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var delay = Task.Delay(timeout, cts.Token);
            var completed = await Task.WhenAny(pending.Completion.Task, delay).ConfigureAwait(false);
            if (completed != pending.Completion.Task)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException($"Network request {channel}/{eventName} to peer {targetPeerId} timed out.");
            }
            cts.Cancel();
            return await pending.Completion.Task.ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(requestId, out _);
        }
    }

    public void DispatchEnvelope(long senderPeerId, NetEnvelope env, Action<byte[]> sendReplyFrame)
    {
        if (env.Kind is NetEnvelopeKind.Response or NetEnvelopeKind.Error)
        {
            if (_pending.TryGetValue(env.RequestId, out var pending)
                && pending.PeerId == senderPeerId
                && string.Equals(pending.Channel, env.Channel, StringComparison.Ordinal)
                && string.Equals(pending.EventName, env.EventName, StringComparison.Ordinal))
            {
                if (env.Kind == NetEnvelopeKind.Error)
                    pending.Completion.TrySetException(new NetRemoteException(Encoding.UTF8.GetString(env.Payload)));
                else
                    pending.Completion.TrySetResult(env.Payload);
            }
            return;
        }

        if (IncomingPeerFilter is { } filter && !filter(senderPeerId, env.Channel, env.EventName))
        {
            if (env.Kind == NetEnvelopeKind.Request && !string.IsNullOrEmpty(env.RequestId))
            {
                byte[] authErr = NetEnvelopeCodec.Encode(
                    NetEnvelopeKind.Error,
                    env.Channel,
                    env.EventName,
                    env.RequestId,
                    Encoding.UTF8.GetBytes("Peer is not authenticated."));
                sendReplyFrame(authErr);
            }
            return;
        }

        HandlerEntry[] snapshot;
        lock (_gate)
        {
            snapshot = _handlers.TryGetValue(Key(env.Channel, env.EventName), out var list)
                ? [.. list]
                : [];
        }

        var message = new NetMessage(senderPeerId, env.Channel, env.EventName);
        if (env.Kind == NetEnvelopeKind.Request)
        {
            if (string.IsNullOrEmpty(env.RequestId))
                return;

            var responder = Array.Find(snapshot, static h => h.Responds);
            if (responder is null)
            {
                byte[] err = NetEnvelopeCodec.Encode(
                    NetEnvelopeKind.Error,
                    env.Channel,
                    env.EventName,
                    env.RequestId,
                    Encoding.UTF8.GetBytes($"No responding handler registered for {env.Channel}/{env.EventName}."));
                sendReplyFrame(err);
                return;
            }

            try
            {
                byte[] result = responder.Callback(message, env.Payload);
                byte[] ok = NetEnvelopeCodec.Encode(NetEnvelopeKind.Response, env.Channel, env.EventName, env.RequestId, result);
                sendReplyFrame(ok);
            }
            catch (Exception ex)
            {
                byte[] err = NetEnvelopeCodec.Encode(
                    NetEnvelopeKind.Error,
                    env.Channel,
                    env.EventName,
                    env.RequestId,
                    Encoding.UTF8.GetBytes(ex.Message));
                sendReplyFrame(err);
            }
            return;
        }

        foreach (var entry in snapshot)
        {
            if (entry.Responds) continue;
            try
            {
                entry.Callback(message, env.Payload);
            }
            catch
            {
                // Individual notification listener errors do not abort sibling listeners.
            }
        }
    }

    public void FailAllPending(string reason)
    {
        foreach (var kv in _pending)
        {
            if (_pending.TryRemove(kv.Key, out var pending))
                pending.Completion.TrySetException(new InvalidOperationException(reason));
        }
    }

    public void Clear()
    {
        FailAllPending("Transport closed.");
        lock (_gate)
            _handlers.Clear();
    }
}
