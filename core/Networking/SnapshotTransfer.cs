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
using System.Text.Json;

namespace LunarRay.Core.Networking;

/// <summary>Reliable ordered snapshots with application receipts, idle retry and bounded assembly.</summary>
public sealed class SnapshotTransfer
{
    private sealed record Part(string Id, string Kind, int Index, int Count, byte[] Bytes);
    private sealed record Receipt(string Id, int NextIndex, bool Applied);
    private sealed class Pending(string kind, int count, DateTime now)
    {
        public string Kind = kind;
        public int Count = count;
        public DateTime LastProgress = now;
        public readonly List<byte[]> Parts = new();
    }
    private sealed class Outgoing(long peer, string key, string kind, byte[] bytes, DateTime now)
    {
        public string Id = Guid.NewGuid().ToString("N");
        public long Peer = peer;
        public string Key = key;
        public string Kind = kind;
        public byte[] Bytes = bytes;
        public DateTime LastProgress = now;
    }
    private const int PartBytes = 48 * 1024;
    public const int MaxSnapshotBytes = PartBytes * 512;
    private readonly Dictionary<string, Pending> _pending = new();
    private readonly Dictionary<string, DateTime> _completed = new();
    private readonly Dictionary<string, Outgoing> _outgoing = new();
    private readonly NetScope _scope;
    private readonly long _serverPeer;
    private readonly bool _sender;
    private readonly Action<string, string> _receive;
    private readonly Func<DateTime> _clock;
    public const string Channel = "LunarRay:Snapshots";
    public int PendingSendCount => _outgoing.Count;
    public int PendingReceiveCount => _pending.Count;

    public SnapshotTransfer(NetScope scope, long serverPeerId, Action<string, string> receive,
        bool sender = false, Func<DateTime>? clock = null)
    {
        _scope = scope; _serverPeer = serverPeerId; _receive = receive; _sender = sender;
        _clock = clock ?? (() => DateTime.UtcNow);
        scope.Channel(Channel, "snapshots").OnJson("part", (message, json) =>
        {
            if (_sender || message.SenderPeerId != _serverPeer) return;
            try { Receive(json); }
            catch (Exception ex) { new Logger("Network").LogError($"Rejected malformed snapshot: {ex.Message}"); }
        });
        scope.Channel(Channel, "snapshots").OnJson("receipt", (message, json) =>
        {
            if (!_sender) return;
            Receipt? receipt;
            try { receipt = JsonSerializer.Deserialize<Receipt>(json); }
            catch (JsonException) { return; }
            if (string.IsNullOrEmpty(receipt?.Id)) return;
            if (receipt is null || !_outgoing.TryGetValue(receipt.Id, out var sent) || sent.Peer != message.SenderPeerId) return;
            if (receipt.Applied) _outgoing.Remove(receipt.Id);
            else sent.LastProgress = receipt.NextIndex == 0 ? DateTime.MinValue : _clock();
        });
    }

    public void Clear() { _pending.Clear(); _completed.Clear(); _outgoing.Clear(); }
    public void ForgetPeer(long peer)
    {
        foreach (var id in _outgoing.Where(p => p.Value.Peer == peer).Select(p => p.Key).ToArray()) _outgoing.Remove(id);
    }

    public void Send(long peer, string kind, string json, string? key = null)
    {
        if (!_sender) throw new InvalidOperationException("Only the authoritative snapshot sender can send snapshots.");
        int size = Encoding.UTF8.GetByteCount(json);
        if (size > MaxSnapshotBytes) throw new InvalidOperationException("Snapshot exceeds 24 MiB transfer limit.");
        key ??= Guid.NewGuid().ToString("N");
        var previous = _outgoing.Values.FirstOrDefault(p => p.Peer == peer && p.Key == key);
        long queued = _outgoing.Values.Where(p => p.Peer == peer && !ReferenceEquals(p, previous)).Sum(p => (long)p.Bytes.Length);
        if (queued + size > 64L * 1024 * 1024) throw new InvalidOperationException("Snapshot peer queue is full; retry after receipts.");
        var outgoing = new Outgoing(peer, key, kind, Encoding.UTF8.GetBytes(json), _clock());
        if (previous is not null) _outgoing.Remove(previous.Id); // New state supersedes old unacknowledged state.
        _outgoing[outgoing.Id] = outgoing;
        Publish(outgoing);
    }

    private void Publish(Outgoing snapshot)
    {
        int count = Math.Max(1, (snapshot.Bytes.Length + PartBytes - 1) / PartBytes);
        for (int index = 0; index < count; index++)
        {
            byte[] bytes = snapshot.Bytes.AsSpan(index * PartBytes, Math.Min(PartBytes, snapshot.Bytes.Length - index * PartBytes)).ToArray();
            _scope.Emit(snapshot.Peer, Channel, "part", JsonSerializer.Serialize(new Part(snapshot.Id, snapshot.Kind, index, count, bytes)));
        }
    }

    public void Pump()
    {
        DateTime now = _clock();
        foreach (var id in _completed.Where(p => (now - p.Value).TotalMinutes > 2).Select(p => p.Key).ToArray()) _completed.Remove(id);
        foreach (var id in _pending.Where(p => (now - p.Value.LastProgress).TotalSeconds > 30).Select(p => p.Key).ToArray())
        {
            _pending.Remove(id);
            Acknowledge(id, 0, false);
        }
        foreach (var snapshot in _outgoing.Values.ToArray())
        {
            if ((now - snapshot.LastProgress).TotalSeconds <= 30) continue;
            snapshot.LastProgress = now;
            Publish(snapshot);
        }
    }

    private void Acknowledge(string id, int next, bool applied)
        => _scope.Emit(_serverPeer, Channel, "receipt", JsonSerializer.Serialize(new Receipt(id, next, applied)));

    private void Receive(string json)
    {
        var part = JsonSerializer.Deserialize<Part>(json);
        if (part is null || part.Count is < 1 or > 512 || part.Index < 0 || part.Index >= part.Count
            || part.Bytes is null || part.Bytes.Length > PartBytes || string.IsNullOrEmpty(part.Id) || part.Id.Length > 64
            || string.IsNullOrWhiteSpace(part.Kind)) return;
        if (_completed.ContainsKey(part.Id)) { Acknowledge(part.Id, part.Count, true); return; }
        if (part.Index == 0)
        {
            if (!_pending.ContainsKey(part.Id) && _pending.Count >= 8) { Acknowledge(part.Id, 0, false); return; }
            _pending[part.Id] = new(part.Kind, part.Count, _clock());
        }
        if (!_pending.TryGetValue(part.Id, out var pending)) { Acknowledge(part.Id, 0, false); return; }
        if (pending.Count != part.Count || pending.Kind != part.Kind || pending.Parts.Count != part.Index)
        { _pending.Remove(part.Id); Acknowledge(part.Id, 0, false); return; }
        pending.Parts.Add(part.Bytes);
        pending.LastProgress = _clock();
        if (pending.Parts.Count != pending.Count) { Acknowledge(part.Id, pending.Parts.Count, false); return; }
        _pending.Remove(part.Id);
        _receive(part.Kind, Encoding.UTF8.GetString(pending.Parts.SelectMany(p => p).ToArray()));
        if (_completed.Count >= 4096) _completed.Remove(_completed.MinBy(p => p.Value).Key);
        _completed[part.Id] = _clock();
        Acknowledge(part.Id, part.Count, true);
    }
}
