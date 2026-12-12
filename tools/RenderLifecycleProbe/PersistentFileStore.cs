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
        // The probe ticks synchronously and much faster than the durable writer (one fsync per
        // batch), so the production default queue (32) rejects fire-and-forget product puts during
        // a seed burst and silently leaves the file incomplete. A deeper lane lets seeding finish
        // every product; the mixed read/write benchmark keeps the production default on purpose.
        _store = new BinaryProductStore(path, 512L * 1024 * 1024, queueCapacity: 256);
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
        string id = Convert.ToHexString(key);
        bool admitted = _store.TryPut(key, value, out var inner);
        // Record the key once the store reports a durable commit, not on admission: a rejected
        // admission or a failed write never becomes a cache entry, so counting it would overstate
        // what the next run can read back. ExecuteSynchronously keeps the bookkeeping complete by
        // the time DisposeAsync (which drains the write lane) returns.
        result = admitted
            ? inner.ContinueWith(task =>
            {
                bool committed = task.Result;
                if (committed) PutKeys.TryAdd(id, 0);
                return committed;
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default)
            : inner;
        return admitted;
    }

    private async Task<byte[]?> Observe(Task<byte[]?> inner, string id)
    {
        byte[]? value = await inner.ConfigureAwait(false);
        if (value is not null) HitKeys.TryAdd(id, 0);
        return value;
    }

    public ValueTask DisposeAsync() => _store.DisposeAsync();
}
