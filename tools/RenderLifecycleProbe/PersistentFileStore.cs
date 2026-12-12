using System.Collections.Concurrent;
using LunarRay.Persistence;

namespace LunarRay.Core.Renderer;

/// <summary>
/// Probe adapter over the production <see cref="BinaryProductStore"/>, so the cold-vs-warm
/// benchmark exercises real disk commits, compression and reopen instead of an in-memory map.
/// Keys are recorded for diagnostics only (lane-tagged prefix, e.g. "T:", "F:", "Q:").
/// </summary>
internal sealed class PersistentFileStore : LunarRay.Core.Renderer.IPersistentTerrainProductStore, IAsyncDisposable
{
    private readonly BinaryProductStore _store;

    internal readonly ConcurrentDictionary<string, byte> PutKeys = new();
    internal readonly ConcurrentDictionary<string, byte> GetKeys = new();
    internal readonly ConcurrentDictionary<string, byte> HitKeys = new();

    public PersistentFileStore(string path)
    {
        _store = new BinaryProductStore(path, 512L * 1024 * 1024);
    }

    public (long Hits, long Misses, long Writes) Metrics
    {
        get
        {
            var m = _store.Metrics;
            return (m.Hits, m.Misses, m.Writes);
        }
    }

    public bool TryGet(byte[] key, out Task<byte[]?> result)
    {
        string id = Convert.ToHexString(key);
        GetKeys.TryAdd(id, 0);
        bool ok = _store.TryGet(key, out var inner);
        result = Observe(inner, id);
        return ok;
    }

    public bool TryPut(byte[] key, byte[] value, out Task<bool> result)
    {
        PutKeys.TryAdd(Convert.ToHexString(key), 0);
        return _store.TryPut(key, value, out result);
    }

    private async Task<byte[]?> Observe(Task<byte[]?> inner, string id)
    {
        byte[]? value = await inner.ConfigureAwait(false);
        if (value is not null) HitKeys.TryAdd(id, 0);
        return value;
    }

    public ValueTask DisposeAsync() => _store.DisposeAsync();
}
