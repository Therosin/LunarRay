using System.Collections.Concurrent;
using System.Diagnostics;
using LunarRay.Core.World;
using LunarRay.Core.World.Streaming;

namespace LunarRay.Core.Mesher;

/// <summary>
/// Bounded cache of derived (quantized) render snapshots.
///
/// <para>
/// The render pipeline consumes a coherent <see cref="SurfaceOctree"/> captured on the owner thread.
/// Quantization is a pure octree operation, so a derived snapshot depends only on that source, the
/// requested level and the quantization policy. Caching it by
/// <c>(coord, epoch, world incarnation, source revision, level)</c> lets every job for a chunk --
/// including neighbour lookups from adjacent jobs -- reuse the same derived tree instead of
/// re-quantizing it.
/// </para>
///
/// <para>
/// Level 0 is an exact representation, so it bypasses quantization entirely and returns the source
/// snapshot. Nothing here is authoritative, mutates the source, or publishes anything.
/// </para>
///
/// <para>
/// <b>Budget semantics.</b> Two independent bounds apply: <c>capacity</c> is a hard safety cap on the
/// number of retained entries, and <c>memoryBudgetBytes</c> (0 = disabled, capacity-only mode) is a
/// soft byte budget on the retained working set. Entries are evicted least-recently-used while either
/// bound is exceeded. Retained bytes are taken from <c>quantized.Stats.AllocatedBytes</c>, falling
/// back to a 32 KB estimate plus a small per-entry overhead when that is unavailable. An entry whose
/// <see cref="Lazy{T}"/> has not yet been created (in-flight build) is never evicted by an LRU scan.
/// A single entry larger than the budget is retained until the next insert, at which point it becomes
/// evictable. Capacity remains a hard safety cap regardless of the budget.
/// </para>
/// </summary>
public sealed class QuantizedSurfaceCache
{
    // Generation is the stream epoch and World is the incarnation of the world occupying that
    // coordinate: replacing a chunk's world preserves its revision, so (coord, revision, level)
    // alone would alias the previous world's derived tree onto the new one.
    private readonly record struct Key(OctreeChunkCoord Coord, long Generation, long World, long Revision,
        int Level);

    private sealed class Entry(SurfaceOctree source, SurfaceOctree result, long lastUse, long bytes)
    {
        public readonly SurfaceOctree Source = source;
        public readonly SurfaceOctree Result = result;
        public long LastUse = lastUse;
        public readonly long Bytes = bytes;
        public LinkedListNode<Key>? LruNode;
    }

    /// <summary>
    /// Persistent id of the quantization policy backed by <see cref="ISurfaceContent"/>. The block
    /// definitions consulted by that content are already covered by the cache's content
    /// fingerprint; this id identifies the policy itself.
    /// </summary>
    public const string SurfaceQuantizationContentId = "surface-content-v1";

    private sealed class SurfaceQuantizationContent(ISurfaceContent content) : IQuantizationContent
    {
        public bool IsFluid(string? blockId) => content.Block(blockId).IsFluid;
        public string PersistentContentId => SurfaceQuantizationContentId;
    }

    private const long FallbackEntryBytes = 32 * 1024;
    private const long EntryOverheadBytes = 256;

    private readonly ConcurrentDictionary<Key, Lazy<Entry>> _entries = new();
    private readonly ISurfaceContent _content;
    private readonly IQuantizationContent _quantizationContent;
    private readonly string _quantizationContentId;
    private readonly OctreeQuantizationOptions _options;
    private readonly IQuantizedSurfaceProductStore? _store;
    private readonly string? _fingerprint;
    private int _pendingRead;
    private int _capacity;
    private readonly int _baseCapacity;
    private long _memoryBudgetBytes;
    private readonly object _lock = new();

    private readonly LinkedList<Key> _lru = new();
    private readonly Dictionary<Key, LinkedListNode<Key>> _nodes = new();
    private readonly Dictionary<OctreeChunkCoord, HashSet<Key>> _byCoord = new();
    // Reused under _lock so a revision change does not allocate a snapshot of the coord's keys.
    private readonly List<Key> _registerVictims = new();

    private long _clock;
    private long _latestGeneration = long.MinValue;
    private long _hits;
    private long _misses;
    private long _bypass;
    private long _evictions;
    private long _revisionEvictions;
    private long _retainedBytes;
    private long _peakRetainedBytes;
    private long _lastQuantizationTicks;
    private long _lastQuantizationBytes;
    private long _totalQuantizationTicks;
    private long _quantizationCount;

    public QuantizedSurfaceCache(ISurfaceContent content, int capacity = 128, long memoryBudgetBytes = 0,
        IQuantizedSurfaceProductStore? persistentStore = null, string? contentFingerprint = null)
        : this(content, new SurfaceQuantizationContent(content), new OctreeQuantizationOptions(), capacity, memoryBudgetBytes, persistentStore, contentFingerprint)
    {
    }

    public QuantizedSurfaceCache(ISurfaceContent content, IQuantizationContent quantizationContent,
        OctreeQuantizationOptions options, int capacity = 128, long memoryBudgetBytes = 0,
        IQuantizedSurfaceProductStore? persistentStore = null, string? contentFingerprint = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(quantizationContent);
        ArgumentNullException.ThrowIfNull(options);
        _content = content;
        _quantizationContent = quantizationContent;
        _quantizationContentId = quantizationContent.PersistentContentId;
        ArgumentException.ThrowIfNullOrWhiteSpace(_quantizationContentId, nameof(quantizationContent));
        _options = options;
        _store = string.IsNullOrWhiteSpace(contentFingerprint) ? null : persistentStore;
        _fingerprint = contentFingerprint;
        _baseCapacity = Math.Max(8, capacity);
        _memoryBudgetBytes = memoryBudgetBytes < 0 ? 0 : memoryBudgetBytes;
        _capacity = EffectiveCapacity(_baseCapacity, _memoryBudgetBytes);
    }

    // The entry cap exists only as a hard safety net; when a byte budget is configured it must not
    // bind before the budget, otherwise a small default (128) reintroduces the redundant
    // quantization the budget is meant to bound. Keep it well above the budget/entry estimate.
    private const long SafetyEntryBytes = 16 * 1024;
    private static int EffectiveCapacity(int baseCapacity, long bytes)
        => bytes <= 0 ? baseCapacity
            : Math.Max(baseCapacity, (int)Math.Min(int.MaxValue, Math.Max(256, bytes / SafetyEntryBytes)));

    public SurfaceOctree Get(OctreeChunkCoord coord, long revision, MeshRegion region,
        SurfaceOctree source, int level, CancellationToken cancellation = default,
        QuantizedSurfaceReadBudget? readBudget = null)
        => Get(coord, 0, revision, region, source, level, 0, cancellation, readBudget);

    /// <summary>
    /// Same as the generation-less overload, but keyed additionally by <paramref name="generation"/>
    /// (stream epoch) and <paramref name="world"/> (incarnation of the world at that coordinate).
    /// Within one generation and world a revision uniquely identifies content, so an equivalent
    /// source hits; a replaced world or a restarted epoch can never alias an older derived tree.
    /// Generation and world IDs must increase for new epochs/incarnations; world IDs must be
    /// assigned by reference identity, not by a possibly colliding object hash.
    /// </summary>
    public SurfaceOctree Get(OctreeChunkCoord coord, long generation, long revision, MeshRegion region,
        SurfaceOctree source, int level, long world = 0, CancellationToken cancellation = default,
        QuantizedSurfaceReadBudget? readBudget = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        level = OctreeQuantizer.ClampLevel(level);
        if (level == 0)
        {
            Interlocked.Increment(ref _bypass);
            return source;
        }

        var key = new Key(coord, generation, world, revision, level);
        lock (_lock)
            _latestGeneration = Math.Max(_latestGeneration, generation);
        if (_entries.TryGetValue(key, out var existing))
        {
            Entry? entry = TryResolve(existing, key);
            if (entry is not null && entry.Source.Region.Equals(region))
            {
                cancellation.ThrowIfCancellationRequested();
                entry.LastUse = Interlocked.Increment(ref _clock);
                Touch(key);
                Interlocked.Increment(ref _hits);
                return entry.Result;
            }
            RemoveKey(key, countEviction: false);
        }

        Interlocked.Increment(ref _misses);
        var lazy = _entries.GetOrAdd(key, _ => new Lazy<Entry>(
            () => BuildPersistent(key, region, source, level, readBudget),
            LazyThreadSafetyMode.ExecutionAndPublication));
        var built = TryResolve(lazy, key);
        if (built is null || !built.Source.Region.Equals(region))
        {
            RemoveKey(key, countEviction: false);
            var replacement = Build(key, region, source, level, CancellationToken.None);
            cancellation.ThrowIfCancellationRequested();
            return replacement.Result;
        }
        built.LastUse = Interlocked.Increment(ref _clock);
        Register(key, lazy, built);
        cancellation.ThrowIfCancellationRequested();
        return built.Result;
    }

    // Get is synchronous: callers enabling persistence must invoke it only on mesh workers.
    // The optional deadline is shared by all lookups within the calling worker job.
    private Entry BuildPersistent(Key key, MeshRegion region, SurfaceOctree source, int level,
        QuantizedSurfaceReadBudget? readBudget)
    {
        byte[]? persistentKey = null;
        if (_store is not null)
        {
            try
            {
                persistentKey = QuantizedSurfaceKey.ToBytes(key.Coord, region, source, level, _options,
                    _fingerprint!, _quantizationContentId);
                if (Interlocked.CompareExchange(ref _pendingRead, 1, 0) == 0)
                {
                    Task<byte[]?>? task = null;
                    try
                    {
                        if (_store.TryGet(persistentKey, out task))
                        {
                            _ = task.ContinueWith(t =>
                            {
                                if (t.IsFaulted) _ = t.Exception;
                                Interlocked.Exchange(ref _pendingRead, 0);
                            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                            var wait = readBudget?.Remaining ?? TimeSpan.Zero;
                            if ((task.IsCompleted || (wait > TimeSpan.Zero && task.Wait(wait))) &&
                                task.GetAwaiter().GetResult() is { } bytes)
                            {
                                var decoded = QuantizedSurfaceCodec.Deserialize(bytes, _content);
                                if (decoded.Region.Equals(region))
                                    return new Entry(source, decoded, Interlocked.Increment(ref _clock),
                                        QuantizedSurfaceCodec.EstimateResidentBytes(decoded));
                            }
                        }
                        else
                            Interlocked.Exchange(ref _pendingRead, 0);
                    }
                    catch
                    {
                        if (task is null) Interlocked.Exchange(ref _pendingRead, 0);
                        throw;
                    }
                }
            }
            catch (Exception) { /* Cache errors are misses. */ }
        }

        var entry = Build(key, region, source, level, CancellationToken.None);
        if (_store is not null && persistentKey is not null)
        {
            try
            {
                var payload = QuantizedSurfaceCodec.Serialize(entry.Result);
                if (_store.TryPut(persistentKey, payload, out var task))
                    Observe(task);
            }
            catch (Exception) { /* Best-effort persistence. */ }
        }
        return entry;
    }

    private static void Observe(Task task)
    {
        _ = task.ContinueWith(static t => { _ = t.Exception; },
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void Register(Key key, Lazy<Entry> lazy, Entry entry)
    {
        lock (_lock)
        {
            // The entry may have been pruned (or replaced) while this build was resolving. Only
            // register it if it is still the live mapping for the key; otherwise the result is
            // already obsolete and must not add LRU/byte accounting for an absent entry.
            if (!_entries.TryGetValue(key, out var current) || !ReferenceEquals(current, lazy))
                return;

            if (key.Generation < _latestGeneration)
            {
                RemoveKeyLocked(key, countEviction: false, revision: false);
                return;
            }

            if (_nodes.ContainsKey(key))
            {
                TouchLocked(key);
                return;
            }

            if (_byCoord.TryGetValue(key.Coord, out var coordSet))
            {
                _registerVictims.Clear();
                foreach (var oldKey in coordSet)
                {
                    // World IDs are monotonic incarnation IDs assigned by the owner. A worker
                    // completing late must never displace a newer world's or revision's data.
                    if (oldKey.Generation > key.Generation
                        || (oldKey.Generation == key.Generation
                            && (oldKey.World > key.World
                                || (oldKey.World == key.World && oldKey.Revision > key.Revision))))
                    {
                        RemoveKeyLocked(key, countEviction: false, revision: false);
                        return;
                    }
                    // Drop a previous world's tree, a previous epoch's, or an older revision of this
                    // one. Never drop a newer revision that a faster worker already registered.
                    if (oldKey.World != key.World || oldKey.Generation != key.Generation
                        || oldKey.Revision < key.Revision)
                        _registerVictims.Add(oldKey);
                }
                for (int i = 0; i < _registerVictims.Count; i++)
                    RemoveKeyLocked(_registerVictims[i], countEviction: true, revision: true);
            }

            var node = _lru.AddLast(key);
            _nodes[key] = node;
            entry.LruNode = node;

            if (!_byCoord.TryGetValue(key.Coord, out var set))
            {
                set = new HashSet<Key>();
                _byCoord[key.Coord] = set;
            }
            set.Add(key);

            _retainedBytes += entry.Bytes;
            if (_retainedBytes > _peakRetainedBytes)
                _peakRetainedBytes = _retainedBytes;

            EvictLocked(key);
        }
    }

    private void Touch(Key key)
    {
        lock (_lock)
        {
            TouchLocked(key);
        }
    }

    private void TouchLocked(Key key)
    {
        if (_nodes.TryGetValue(key, out var node))
        {
            _lru.Remove(node);
            node = _lru.AddLast(key);
            _nodes[key] = node;
        }
    }

    private void EvictLocked(Key current)
    {
        while (ShouldEvict())
        {
            var node = _lru.First;
            LinkedListNode<Key>? victimNode = null;
            while (node != null)
            {
                var candidate = node.Value;
                if (candidate.Equals(current))
                {
                    node = node.Next;
                    continue;
                }
                if (_entries.TryGetValue(candidate, out var lazy) && lazy.IsValueCreated)
                {
                    victimNode = node;
                    break;
                }
                node = node.Next;
            }
            if (victimNode is null)
                break;
            RemoveKeyLocked(victimNode.Value, countEviction: true, revision: false);
        }
    }

    private bool ShouldEvict()
    {
        if (_nodes.Count > _capacity)
            return true;
        if (_memoryBudgetBytes > 0 && _retainedBytes > _memoryBudgetBytes)
            return true;
        return false;
    }

    private Entry? TryResolve(Lazy<Entry> lazy, Key key)
    {
        try
        {
            return lazy.Value;
        }
        catch
        {
            RemoveKey(key, countEviction: false);
            throw;
        }
    }

    private Entry Build(Key key, MeshRegion region, SurfaceOctree source, int level, CancellationToken cancellation)
    {
        long start = Stopwatch.GetTimestamp();
        var bounds = new QuantizationBounds(region.Origin, region.Size);
        var quantized = OctreeQuantizer.Quantize(
            source.ExportEditableRoot(), bounds, level, _options, _quantizationContent, cancellation);
        var result = SurfaceOctree.Adopt(quantized.Root, region, _content, cancellation);

        long ticks = Stopwatch.GetTimestamp() - start;
        Interlocked.Exchange(ref _lastQuantizationTicks, ticks);
        Interlocked.Exchange(ref _lastQuantizationBytes, quantized.Stats.AllocatedBytes);
        Interlocked.Add(ref _totalQuantizationTicks, ticks);
        Interlocked.Increment(ref _quantizationCount);

        long allocated = quantized.Stats.AllocatedBytes;
        long entryBytes = allocated > 0 ? allocated : FallbackEntryBytes;
        entryBytes += EntryOverheadBytes;

        return new Entry(source, result, Interlocked.Increment(ref _clock), entryBytes);
    }

    private void RemoveKey(Key key, bool countEviction)
    {
        lock (_lock)
        {
            RemoveKeyLocked(key, countEviction, revision: false);
        }
    }

    private void RemoveKeyLocked(Key key, bool countEviction, bool revision)
    {
        _entries.TryRemove(key, out var lazy);
        if (_nodes.TryGetValue(key, out var node))
        {
            _lru.Remove(node);
            _nodes.Remove(key);

            long bytes = 0;
            if (lazy is not null && lazy.IsValueCreated)
                bytes = lazy.Value.Bytes;

            _retainedBytes -= bytes;
            if (_retainedBytes < 0) _retainedBytes = 0;

            if (_byCoord.TryGetValue(key.Coord, out var set))
            {
                set.Remove(key);
                if (set.Count == 0)
                    _byCoord.Remove(key.Coord);
            }
        }
        if (countEviction)
        {
            Interlocked.Increment(ref _evictions);
            if (revision)
                Interlocked.Increment(ref _revisionEvictions);
        }
    }

    /// <summary>
    /// Drops every derived snapshot whose chunk is no longer resident. Iterates the per-coordinate
    /// index instead of all entries, so a chunk with several levels/revisions is removed as one
    /// unit and unaffected working sets are never touched.
    /// </summary>
    public void Prune(Func<OctreeChunkCoord, bool> keep)
    {
        ArgumentNullException.ThrowIfNull(keep);
        List<Key>? victims = null;
        lock (_lock)
        {
            // Entries whose Get() has inserted a lazy but not yet called Register() are not in
            // _byCoord. Drop those for departed coordinates here; Register() then observes the
            // missing mapping and skips registering the finished build.
            foreach (var key in _entries.Keys)
            {
                if (keep(key.Coord) || _nodes.ContainsKey(key))
                    continue;
                RemoveKeyLocked(key, countEviction: false, revision: false);
            }

            foreach (var (coord, keys) in _byCoord)
            {
                if (keep(coord))
                    continue;
                (victims ??= []).AddRange(keys);
            }
            if (victims is not null)
            {
                foreach (var key in victims)
                    RemoveKeyLocked(key, countEviction: false, revision: false);
            }
        }
    }

    /// <summary>
    /// Updates the soft retained-byte budget (0 = capacity-only) and trims existing entries,
    /// preserving the newest entry's documented oversized-entry exception.
    /// </summary>
    public void SetMemoryBudget(long memoryBudgetBytes)
    {
        lock (_lock)
        {
            _memoryBudgetBytes = memoryBudgetBytes < 0 ? 0 : memoryBudgetBytes;
            _capacity = EffectiveCapacity(_baseCapacity, _memoryBudgetBytes);
            TrimToBudget();
        }
    }

    /// <summary>
    /// Trims retained entries down to the current soft budget. Used by the owner/reload path so a
    /// lowered budget applies to an already-settled cache; insertion still trims as before.
    /// </summary>
    public void TrimToBudget()
    {
        lock (_lock)
        {
            if (_lru.Last is { } newest)
                EvictLocked(newest.Value);
        }
    }

    public int Count => _entries.Count;
    public long Hits => Interlocked.Read(ref _hits);
    public long Misses => Interlocked.Read(ref _misses);
    public long BypassCount => Interlocked.Read(ref _bypass);
    public long Evictions => Interlocked.Read(ref _evictions);
    public long RevisionEvictions => Interlocked.Read(ref _revisionEvictions);
    public long RetainedBytes => Interlocked.Read(ref _retainedBytes);
    public long PeakRetainedBytes => Interlocked.Read(ref _peakRetainedBytes);
    public long Quantizations => Interlocked.Read(ref _quantizationCount);

    public double LastQuantizationMs =>
        Interlocked.Read(ref _lastQuantizationTicks) * 1000.0 / Stopwatch.Frequency;

    public long LastQuantizationAllocatedBytes => Interlocked.Read(ref _lastQuantizationBytes);

    public double AverageQuantizationMs
    {
        get
        {
            long count = Interlocked.Read(ref _quantizationCount);
            return count == 0 ? 0
                : Interlocked.Read(ref _totalQuantizationTicks) * 1000.0 / Stopwatch.Frequency / count;
        }
    }
}
