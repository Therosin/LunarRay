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

namespace LunarRay.Core.Networking;

/// <summary>
/// Compact quantized entity transform + state flags for high-rate binary replication.
/// </summary>
public sealed class SyncEntityState
{
    public uint NetId { get; set; }
    public float? X { get; set; }
    public float? Y { get; set; }
    public float? Z { get; set; }
    public float? Yaw { get; set; }
    public float? Pitch { get; set; }
    public byte? Flags { get; set; }
    public float? Vx { get; set; }
    public float? Vy { get; set; }
    public float? Vz { get; set; }
    /// <summary>Authoritative collider height (controller-defined; not a standing/crouch assumption).</summary>
    public float? Height { get; set; }
    /// <summary>Authoritative eye height relative to the feet.</summary>
    public float? EyeHeight { get; set; }
    /// <summary>Last authoritatively processed movement-input sequence (local player reconciliation).</summary>
    public uint? AckSequence { get; set; }
    /// <summary>Monotonic authoritative movement step the state was sampled at; advances even without input.</summary>
    public uint? ServerStep { get; set; }
}

/// <summary>
/// High-frequency binary entity state sync path (adapted from ValheimJS NetworkSync).
/// No JSON on the wire; delta bitmasks + quantization keep per-frame transform sync compact.
/// </summary>
public sealed class BinarySyncStream : IDisposable
{
    /// <summary>Shared wire protocol version for join negotiation and binary movement frames.</summary>
    public const int ProtocolVersion = 4;
    public const byte FrameVersion = ProtocolVersion;
    public const int MaxFrameBytes = 256 * 1024;
    private const ushort FullFieldMask = 0x03FF; // X|Y|Z|Yaw|Pitch|Flags|AckSequence|VelocityTriple|Height|EyeHeight

    private readonly INetTransport _transport;
    private readonly HashSet<BinarySyncScope> _scopes = [];
    private bool _disposed;

    public BinarySyncStream(INetTransport transport)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
    }

    public BinarySyncScope OpenScope()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var scope = new BinarySyncScope(_transport, s => _scopes.Remove(s));
        _scopes.Add(scope);
        return scope;
    }

    public static byte[] Encode(IReadOnlyList<SyncEntityState> entities)
    {
        ArgumentNullException.ThrowIfNull(entities);
        if (entities.Count > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(entities));

        int size = 3;
        var seen = new HashSet<uint>();
        foreach (var e in entities)
        {
            Validate(e);
            if (!seen.Add(e.NetId))
                throw new ArgumentException($"Duplicate sync entity NetId {e.NetId}.", nameof(entities));
            size += 6 // uint NetId (4) + ushort mask (2)
                + (e.X.HasValue ? 4 : 0)
                + (e.Y.HasValue ? 4 : 0)
                + (e.Z.HasValue ? 4 : 0)
                + (e.Yaw.HasValue ? 4 : 0)
                + (e.Pitch.HasValue ? 4 : 0)
                + (e.Flags.HasValue ? 1 : 0)
                + (e.AckSequence.HasValue && e.ServerStep.HasValue ? 8 : 0)
                + (HasVelocity(e) ? 12 : 0)
                + (e.Height.HasValue ? 4 : 0)
                + (e.EyeHeight.HasValue ? 4 : 0);
        }
        if (size > MaxFrameBytes)
            throw new InvalidOperationException($"Binary sync frame exceeds {MaxFrameBytes} bytes.");

        byte[] frame = new byte[size];
        frame[0] = FrameVersion;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(1), (ushort)entities.Count);

        int offset = 3;
        foreach (var e in entities)
        {
            BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(offset), e.NetId);
            offset += 4;
            ushort mask = (ushort)(
                (e.X.HasValue ? 1 : 0) |
                (e.Y.HasValue ? 2 : 0) |
                (e.Z.HasValue ? 4 : 0) |
                (e.Yaw.HasValue ? 8 : 0) |
                (e.Pitch.HasValue ? 16 : 0) |
                (e.Flags.HasValue ? 32 : 0) |
                (e.AckSequence.HasValue && e.ServerStep.HasValue ? 64 : 0) |
                (HasVelocity(e) ? 128 : 0) |
                (e.Height.HasValue ? 256 : 0) |
                (e.EyeHeight.HasValue ? 512 : 0));
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(offset), mask);
            offset += 2;
            WriteSingle(e.X);
            WriteSingle(e.Y);
            WriteSingle(e.Z);
            WriteSingle(e.Yaw);
            WriteSingle(e.Pitch);
            if (e.Flags.HasValue)
                frame[offset++] = e.Flags.Value;
            if (e.AckSequence.HasValue && e.ServerStep.HasValue)
            {
                BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(offset), e.AckSequence.Value);
                offset += 4;
                BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(offset), e.ServerStep.Value);
                offset += 4;
            }
            if (HasVelocity(e))
            {
                WriteSingle(e.Vx);
                WriteSingle(e.Vy);
                WriteSingle(e.Vz);
            }
            WriteSingle(e.Height);
            WriteSingle(e.EyeHeight);
        }
        return frame;

        void WriteSingle(float? v)
        {
            if (!v.HasValue) return;
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(offset), BitConverter.SingleToInt32Bits(v.Value));
            offset += 4;
        }
    }

    public static SyncEntityState[] Decode(ReadOnlySpan<byte> frame)
    {
        if (frame.Length < 3 || frame.Length > MaxFrameBytes || frame[0] != FrameVersion)
            throw new InvalidDataException("Unsupported or oversized binary sync frame.");

        ushort count = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(1, 2));
        if (count * 6 > frame.Length - 3)
            throw new InvalidDataException("Truncated binary sync frame.");

        var result = new SyncEntityState[count];
        var seen = new HashSet<uint>();
        int offset = 3;

        for (int i = 0; i < count; i++)
        {
            Need(6, frame.Length);
            uint netId = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(offset, 4));
            offset += 4;
            if (!seen.Add(netId))
                throw new InvalidDataException($"Duplicate sync entity NetId {netId}.");

            ushort mask = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(offset, 2));
            offset += 2;
            if ((mask & ~FullFieldMask) != 0)
                throw new InvalidDataException($"Invalid sync field mask 0x{mask:X4}.");

            var state = new SyncEntityState { NetId = netId };
            if ((mask & 1) != 0) state.X = ReadSingle(frame);
            if ((mask & 2) != 0) state.Y = ReadSingle(frame);
            if ((mask & 4) != 0) state.Z = ReadSingle(frame);
            if ((mask & 8) != 0) state.Yaw = ReadSingle(frame);
            if ((mask & 16) != 0) state.Pitch = ReadSingle(frame);
            if ((mask & 32) != 0)
            {
                Need(1, frame.Length);
                state.Flags = frame[offset++];
            }
            if ((mask & 64) != 0)
            {
                Need(4, frame.Length);
                state.AckSequence = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(offset, 4));
                offset += 4;
                Need(4, frame.Length);
                state.ServerStep = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(offset, 4));
                offset += 4;
            }
            if ((mask & 128) != 0)
            {
                state.Vx = ReadSingle(frame);
                state.Vy = ReadSingle(frame);
                state.Vz = ReadSingle(frame);
            }
            if ((mask & 256) != 0) state.Height = ReadSingle(frame);
            if ((mask & 512) != 0) state.EyeHeight = ReadSingle(frame);
            result[i] = state;
        }

        if (offset != frame.Length)
            throw new InvalidDataException("Trailing binary sync frame bytes.");

        return result;

        void Need(int bytes, int totalLength)
        {
            if (offset + bytes > totalLength)
                throw new InvalidDataException("Truncated binary sync frame.");
        }

        float ReadSingle(ReadOnlySpan<byte> span)
        {
            Need(4, span.Length);
            float value = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32BigEndian(span.Slice(offset, 4)));
            offset += 4;
            if (!float.IsFinite(value))
                throw new InvalidDataException("Non-finite float in binary sync frame.");
            return value;
        }
    }

    public static float Quantise(float value, float step = 0.01f)
    {
        if (!float.IsFinite(value))
            throw new ArgumentOutOfRangeException(nameof(value));
        if (!float.IsFinite(step) || step <= 0f)
            throw new ArgumentOutOfRangeException(nameof(step));
        return (float)(Math.Floor(((double)value / step) + 0.5) * step);
    }

    public static SyncEntityState? Diff(SyncEntityState previous, SyncEntityState next, float step = 0.01f)
    {
        Validate(previous);
        Validate(next);
        _ = Quantise(0f, step);
        if (previous.NetId != next.NetId)
            throw new ArgumentException("Sync delta requires matching entity NetId.");

        // Compare the values that will actually go on the wire, not the raw simulation values.
        // Otherwise a sequence of sub-quantum changes can be hidden forever by a baseline that
        // moved farther than the client ever received.
        float? vx = RawField(previous.Vx, next.Vx);
        float? vy = RawField(previous.Vy, next.Vy);
        float? vz = RawField(previous.Vz, next.Vz);
        bool velocityChanged = vx.HasValue || vy.HasValue || vz.HasValue;
        if (velocityChanged && next.Vx.HasValue && next.Vy.HasValue && next.Vz.HasValue)
        {
            // Velocity travels as a complete triple; decoding requires all three components.
            vx = next.Vx.Value;
            vy = next.Vy.Value;
            vz = next.Vz.Value;
        }
        else
        {
            vx = null;
            vy = null;
            vz = null;
        }

        var delta = new SyncEntityState
        {
            NetId = next.NetId,
            X = Field(previous.X, next.X),
            Y = Field(previous.Y, next.Y),
            Z = Field(previous.Z, next.Z),
            Yaw = Field(previous.Yaw, next.Yaw),
            Pitch = Field(previous.Pitch, next.Pitch),
            Flags = next.Flags != previous.Flags ? next.Flags : null,
            AckSequence = next.AckSequence != previous.AckSequence || next.ServerStep != previous.ServerStep ? next.AckSequence : null,
            ServerStep = next.AckSequence != previous.AckSequence || next.ServerStep != previous.ServerStep ? next.ServerStep : null,
            Vx = vx,
            Vy = vy,
            Vz = vz,
            Height = RawField(previous.Height, next.Height),
            EyeHeight = RawField(previous.EyeHeight, next.EyeHeight),
        };
        return (delta.X.HasValue || delta.Y.HasValue || delta.Z.HasValue || delta.Yaw.HasValue || delta.Pitch.HasValue
            || delta.Flags.HasValue || delta.AckSequence.HasValue || delta.ServerStep.HasValue
            || delta.Vx.HasValue || delta.Vy.HasValue || delta.Vz.HasValue
            || delta.Height.HasValue || delta.EyeHeight.HasValue)
            ? delta
            : null;

        float? Field(float? before, float? after)
        {
            if (!after.HasValue)
                return null;

            float wireAfter = Quantise(after.Value, step);
            if (!before.HasValue)
                return wireAfter;

            return wireAfter != Quantise(before.Value, step) ? wireAfter : null;
        }

        static float? RawField(float? before, float? after)
        {
            if (!after.HasValue)
                return null;

            float wireAfter = after.Value;
            if (!before.HasValue)
                return wireAfter;

            return wireAfter != before.Value ? wireAfter : null;
        }
    }

    /// <summary>
    /// Advances a replication baseline only for fields actually emitted in <paramref name="emitted"/>.
    /// Unsent fields keep their previously acknowledged wire value, so cumulative sub-quantum
    /// changes eventually cross the quantization boundary instead of being absorbed by the server.
    /// </summary>
    public static SyncEntityState MergeEmitted(SyncEntityState baseline, SyncEntityState emitted)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(emitted);
        if (baseline.NetId != emitted.NetId)
            throw new ArgumentException("Sync baseline requires matching entity NetId.");

        // Velocity is encoded as a complete triple; a partial triple is never on the wire.
        bool emittedVelocity = emitted.Vx.HasValue && emitted.Vy.HasValue && emitted.Vz.HasValue;

        return new SyncEntityState
        {
            NetId = emitted.NetId,
            X = emitted.X ?? baseline.X,
            Y = emitted.Y ?? baseline.Y,
            Z = emitted.Z ?? baseline.Z,
            Yaw = emitted.Yaw ?? baseline.Yaw,
            Pitch = emitted.Pitch ?? baseline.Pitch,
            Flags = emitted.Flags ?? baseline.Flags,
            Vx = emittedVelocity ? emitted.Vx : baseline.Vx,
            Vy = emittedVelocity ? emitted.Vy : baseline.Vy,
            Vz = emittedVelocity ? emitted.Vz : baseline.Vz,
            Height = emitted.Height ?? baseline.Height,
            EyeHeight = emitted.EyeHeight ?? baseline.EyeHeight,
            AckSequence = emitted.AckSequence ?? baseline.AckSequence,
            ServerStep = emitted.ServerStep ?? baseline.ServerStep,
        };
    }

    private static bool HasVelocity(SyncEntityState e) => e.Vx.HasValue && e.Vy.HasValue && e.Vz.HasValue;

    private static void Validate(SyncEntityState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        CheckFinite(state.X);
        CheckFinite(state.Y);
        CheckFinite(state.Z);
        CheckFinite(state.Yaw);
        CheckFinite(state.Pitch);
        CheckFinite(state.Vx);
        CheckFinite(state.Vy);
        CheckFinite(state.Vz);
        CheckFinite(state.Height);
        CheckFinite(state.EyeHeight);

        static void CheckFinite(float? v)
        {
            if (v.HasValue && !float.IsFinite(v.Value))
                throw new ArgumentException("Non-finite float in SyncEntityState.");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var s in new List<BinarySyncScope>(_scopes))
            s.Dispose();
        _scopes.Clear();
    }
}

public sealed class BinarySyncScope : IDisposable
{
    public const string ChannelName = "LunarRay:Sync";

    private readonly INetTransport _transport;
    private readonly Action<BinarySyncScope> _onDispose;
    private readonly Dictionary<int, (string Owner, IDisposable Reg)> _subscriptions = new();
    private int _nextId;
    private bool _disposed;

    internal BinarySyncScope(INetTransport transport, Action<BinarySyncScope> onDispose)
    {
        _transport = transport;
        _onDispose = onDispose;
    }

    public int On(string owner, string stream, Action<NetMessage, SyncEntityState[]> handler)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int id = ++_nextId;
        var reg = _transport.Subscribe(ChannelName, stream, false, (msg, bytes) =>
        {
            if (!_disposed && _subscriptions.ContainsKey(id))
                handler(msg, BinarySyncStream.Decode(bytes));
            return [];
        });
        _subscriptions[id] = (owner, reg);
        return id;
    }

    public void Off(string owner, int id)
    {
        if (!_subscriptions.TryGetValue(id, out var sub) || !string.Equals(sub.Owner, owner, StringComparison.Ordinal))
            return;
        _subscriptions.Remove(id);
        sub.Reg.Dispose();
    }

    public void Send(long targetPeerId, string stream, IReadOnlyList<SyncEntityState> entities, NetDelivery delivery = NetDelivery.Sequenced)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _transport.Send(targetPeerId, ChannelName, stream, BinarySyncStream.Encode(entities), delivery);
    }

    public void Release(string owner)
    {
        foreach (int id in new List<int>(_subscriptions.Keys))
            Off(owner, id);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var sub in _subscriptions.Values)
            sub.Reg.Dispose();
        _subscriptions.Clear();
        _onDispose(this);
    }
}
