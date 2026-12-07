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

/// <summary>Bounded reliable ordered fragmentation for snapshots larger than one envelope.</summary>
internal sealed class SnapshotTransfer
{
    private sealed record Part(string Id, string Kind, int Index, int Count, byte[] Bytes);
    private sealed record Pending(string Kind, int Count, DateTime Started, List<byte[]> Parts);
    private const int PartBytes = 48 * 1024;
    private const int MaxParts = 512;
    private readonly Dictionary<string, Pending> _pending = new();
    private readonly NetScope _scope;
    private readonly Action<string, string> _receive;
    public const string Channel = "LunarRay:Snapshots";
    public void Clear() => _pending.Clear();

    public SnapshotTransfer(NetScope scope, long serverPeerId, Action<string, string> receive)
    {
        _scope = scope; _receive = receive;
        scope.Channel(Channel, "snapshots").OnJson("part", (message, json) =>
        {
            if (message.SenderPeerId != serverPeerId) return;
            try { Receive(json); }
            catch (Exception ex) { new Logger("Network").LogError($"Rejected malformed snapshot: {ex.Message}"); }
        });
    }

    public void Send(long peer, string kind, string json)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        int count = Math.Max(1, (bytes.Length + PartBytes - 1) / PartBytes);
        if (count > MaxParts) throw new InvalidOperationException("Snapshot exceeds 24 MiB transfer limit.");
        string id = Guid.NewGuid().ToString("N");
        for (int index = 0; index < count; index++)
        {
            byte[] part = bytes.AsSpan(index * PartBytes, Math.Min(PartBytes, bytes.Length - index * PartBytes)).ToArray();
            _scope.Emit(peer, Channel, "part", JsonSerializer.Serialize(new Part(id, kind, index, count, part)));
        }
    }

    private void Receive(string json)
    {
        var part = JsonSerializer.Deserialize<Part>(json);
        if (part is null || part.Count is < 1 or > MaxParts || part.Index < 0 || part.Index >= part.Count
            || part.Bytes is null || part.Bytes.Length > PartBytes || part.Id is null || part.Id.Length > 64
            || string.IsNullOrWhiteSpace(part.Kind)) return;
        foreach (var key in _pending.Where(p => (DateTime.UtcNow - p.Value.Started).TotalSeconds > 30).Select(p => p.Key).ToArray())
            _pending.Remove(key);
        if (part.Index == 0)
        {
            if (_pending.Count >= 8) return;
            _pending[part.Id] = new(part.Kind, part.Count, DateTime.UtcNow, new());
        }
        if (!_pending.TryGetValue(part.Id, out var pending) || pending.Count != part.Count
            || pending.Kind != part.Kind || pending.Parts.Count != part.Index) return;
        pending.Parts.Add(part.Bytes);
        if (pending.Parts.Count != pending.Count) return;
        _pending.Remove(part.Id);
        _receive(part.Kind, Encoding.UTF8.GetString(pending.Parts.SelectMany(p => p).ToArray()));
    }
}
