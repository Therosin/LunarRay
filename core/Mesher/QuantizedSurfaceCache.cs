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
/// <c>(coord, source revision, level)</c> lets every job for a chunk -- including neighbour lookups
/// from adjacent jobs -- reuse the same derived tree instead of re-quantizing it.
/// </para>
///
/// <para>
/// Level 0 is an exact representation, so it bypasses quantization entirely and returns the source
/// snapshot. Nothing here is authoritative, mutates the source, or publishes anything.
/// </para>
/// </summary>
public sealed class QuantizedSurfaceCache
{
    private readonly record struct Key(OctreeChunkCoord Coord, long Revision, int Level);

    private sealed class Entry(SurfaceOctree source, SurfaceOctree result, long lastUse)
    {
        public readonly SurfaceOctree Source = source;
        public readonly SurfaceOctree Result = result;
        public long LastUse = lastUse;
    }

    private sealed class SurfaceQuantizationContent(ISurfaceContent content) : IQuantizationContent
    {
        public bool IsFluid(string? blockId) => content.Block(blockId).IsFluid;
    }

    private readonly ConcurrentDictionary<Key, Lazy<Entry>> _entries = new();
    private readonly ISurfaceContent _content;
    private readonly IQuantizationContent _quantizationContent;
    private readonly OctreeQuantizationOptions _options;
    private readonly int _capacity;
    private long _clock;
    private long _hits;
    private long _misses;
    private long _bypass;
    private long _evictions;
    private long _lastQuantizationTicks;
    private long _lastQuantizationBytes;
    private long _totalQuantizationTicks;
    private long _quantizationCount;

    public QuantizedSurfaceCache(ISurfaceContent content, int capacity = 128)
        : this(content, new SurfaceQuantizationContent(content), new OctreeQuantizationOptions(), capacity)
    {
    }

    public QuantizedSurfaceCache(ISurfaceContent content, IQuantizationContent quantizationContent,
        OctreeQuantizationOptions options, int capacity = 128)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(quantizationContent);
        ArgumentNullException.ThrowIfNull(options);
        _content = content;
        _quantizationContent = quantizationContent;
        _options = options;
        _capacity = Math.Max(8, capacity);
    }

    /// <summary>
    /// Returns the snapshot for <paramref name="level"/>. Level 0 returns <paramref name="source"/>
    /// unchanged (no quantization work). Higher levels return a cached derived snapshot or build it.
    /// </summary>
    /// <remarks>
    /// <paramref name="source"/> must be an immutable, owner-thread-captured snapshot. The method is
    /// safe to call concurrently from mesh workers; a single derived tree is shared read-only.
    /// </remarks>
    public SurfaceOctree Get(OctreeChunkCoord coord, long revision, MeshRegion region,
        SurfaceOctree source, int level, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        level = OctreeQuantizer.ClampLevel(level);
        if (level == 0)
        {
            Interlocked.Increment(ref _bypass);
            return source;
        }

        var key = new Key(coord, revision, level);
        if (_entries.TryGetValue(key, out var existing))
        {
            Entry? entry = TryResolve(existing, key);
            if (entry is not null && ReferenceEquals(entry.Source, source))
            {
                entry.LastUse = Interlocked.Increment(ref _clock);
                Interlocked.Increment(ref _hits);
                return entry.Result;
            }
            _entries.TryRemove(key, out _);
        }

        Interlocked.Increment(ref _misses);
        // The cached build deliberately ignores the caller's token: the derived tree is shared by
        // up to 27 jobs, and one job's cancellation must not poison every other waiter through the
        // cached Lazy. Cancellation is honoured after resolution instead.
        var lazy = _entries.GetOrAdd(key, _ => new Lazy<Entry>(
            () => Build(key, region, source, level, CancellationToken.None),
            LazyThreadSafetyMode.ExecutionAndPublication));
        var built = TryResolve(lazy, key);
        if (built is null || !ReferenceEquals(built.Source, source))
        {
            // A stale entry from a reused coordinate/revision pair (world replacement) lost the race.
            _entries.TryRemove(key, out _);
            var replacement = Build(key, region, source, level, CancellationToken.None);
            cancellation.ThrowIfCancellationRequested();
            return replacement.Result;
        }
        built.LastUse = Interlocked.Increment(ref _clock);
        Trim();
        RemoveOlderRevisions(key);
        cancellation.ThrowIfCancellationRequested();
        return built.Result;
    }

    private void RemoveOlderRevisions(Key current)
    {
        foreach (var key in _entries.Keys)
        {
            if (key.Coord == current.Coord && key.Revision != current.Revision)
                _entries.TryRemove(key, out _);
        }
    }

    private Entry? TryResolve(Lazy<Entry> lazy, Key key)
    {
        try
        {
            return lazy.Value;
        }
        catch
        {
            _entries.TryRemove(key, out _);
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
        return new Entry(source, result, Interlocked.Increment(ref _clock));
    }

    private void Trim()
    {
        while (_entries.Count > _capacity)
        {
            Key? oldest = null;
            long oldestUse = long.MaxValue;
            foreach (var (key, lazy) in _entries)
            {
                if (!lazy.IsValueCreated)
                    continue;
                long use = lazy.Value.LastUse;
                if (use < oldestUse)
                {
                    oldestUse = use;
                    oldest = key;
                }
            }
            if (oldest is not { } victim || !_entries.TryRemove(victim, out _))
                break;
            Interlocked.Increment(ref _evictions);
        }
    }

    /// <summary>Drops entries for chunks that are no longer resident. Call from the owner thread.</summary>
    public void Prune(Func<OctreeChunkCoord, bool> keep)
    {
        ArgumentNullException.ThrowIfNull(keep);
        if (_entries.IsEmpty)
            return;
        foreach (var key in _entries.Keys)
        {
            if (!keep(key.Coord))
                _entries.TryRemove(key, out _);
        }
    }

    public int Count => _entries.Count;
    public long Hits => Interlocked.Read(ref _hits);
    public long Misses => Interlocked.Read(ref _misses);
    public long BypassCount => Interlocked.Read(ref _bypass);
    public long Evictions => Interlocked.Read(ref _evictions);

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
