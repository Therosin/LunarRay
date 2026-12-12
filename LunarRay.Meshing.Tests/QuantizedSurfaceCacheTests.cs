using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using LunarRay.Core;
using LunarRay.Core.Mesher;
using LunarRay.Core.World;
using LunarRay.Core.World.Streaming;

namespace LunarRay.Meshing.Tests;

[TestClass]
public sealed class QuantizedSurfaceCacheTests
{
    private static readonly Content Materials = new();
    private static readonly MeshRegion Region = new(Vector3.Zero, 4f);

    private static (SurfaceOctree Snapshot, EditableOctreeNode Root) BuildSubdividedSolid()
    {
        var root = new EditableOctreeNode(OctreeCellState.Solid);
        root.Subdivide();
        for (byte i = 0; i < 8; i++)
        {
            var child = root.GetChildOrThrow(i);
            child.SetLayeredState("stone");
        }
        var snapshot = new SurfaceOctree(root, Region, Materials);
        return (snapshot, root);
    }

    [TestMethod]
    public void CapacityOnlyCtorStaysBounded()
    {
        var (source, _) = BuildSubdividedSolid();
        var cache = new QuantizedSurfaceCache(Materials, capacity: 8);
        for (int i = 0; i < 24; i++)
            cache.Get(new OctreeChunkCoord(i, 0, 0), 1, Region, source, 1);

        Assert.IsTrue(cache.Count <= 8);
    }

    [TestMethod]
    public void ByteBudgetEvictsByRecency()
    {
        var (source, _) = BuildSubdividedSolid();
        // tiny budget: a single entry's bytes (~allocated + overhead) exceeds? Use 1 so eviction happens.
        var cache = new QuantizedSurfaceCache(Materials, capacity: 1000, memoryBudgetBytes: 1);
        int inserted = 5;
        for (int i = 0; i < inserted; i++)
            cache.Get(new OctreeChunkCoord(i, 0, 0), 1, Region, source, 1);

        Assert.IsTrue(cache.Count < inserted, $"Count {cache.Count} should be < {inserted}");
        Assert.IsTrue(cache.RetainedBytes <= 1 || cache.Count == 1, "RetainedBytes should respect budget except possibly one oversized entry.");
        Assert.IsTrue(cache.Evictions > 0);
    }

    [TestMethod]
    public void RepeatedSweepConverges()
    {
        var (source, _) = BuildSubdividedSolid();
        var cache = new QuantizedSurfaceCache(Materials, capacity: 1000, memoryBudgetBytes: 100_000_000);
        int n = 20;
        var coords = Enumerable.Range(0, n).Select(i => new OctreeChunkCoord(i, 0, 0)).ToArray();

        long qBefore = cache.Quantizations;
        foreach (var c in coords)
            cache.Get(c, 1, Region, source, 1);
        foreach (var c in coords)
            cache.Get(c, 1, Region, source, 1);

        Assert.IsTrue(cache.Hits > 0);
        Assert.AreEqual(qBefore + n, cache.Quantizations);
    }

    [TestMethod]
    public void RevisionPruningTargeted()
    {
        var (source, _) = BuildSubdividedSolid();
        var cache = new QuantizedSurfaceCache(Materials);
        var a = new OctreeChunkCoord(0, 0, 0);
        var b = new OctreeChunkCoord(1, 0, 0);
        cache.Get(a, 1, Region, source, 1);
        cache.Get(b, 1, Region, source, 1);
        cache.Get(a, 2, Region, source, 1);

        Assert.AreEqual(2, cache.Count);
    }

    [TestMethod]
    public void RetainedBytesAccounting()
    {
        var (source, _) = BuildSubdividedSolid();
        var cache = new QuantizedSurfaceCache(Materials, capacity: 100, memoryBudgetBytes: 100_000_000);
        cache.Get(new OctreeChunkCoord(0, 0, 0), 1, Region, source, 1);
        Assert.IsTrue(cache.RetainedBytes > 0);
        Assert.IsTrue(cache.PeakRetainedBytes >= cache.RetainedBytes);
        cache.Prune(_ => false);
        Assert.AreEqual(0, cache.RetainedBytes);
    }

    [TestMethod]
    public void LoweredBudgetTrimsExistingEntriesOnDemand()
    {
        var (source, _) = BuildSubdividedSolid();
        var cache = new QuantizedSurfaceCache(Materials, capacity: 1000, memoryBudgetBytes: 100_000_000);
        for (int i = 0; i < 8; i++)
            cache.Get(new OctreeChunkCoord(i, 0, 0), 1, Region, source, 1);

        long retained = cache.RetainedBytes;
        int before = cache.Count;
        Assert.IsTrue(retained > 0);
        cache.SetMemoryBudget(retained / 2);
        Assert.IsTrue(cache.Count < before, "SetMemoryBudget must trim a settled cache without another miss.");
        Assert.IsTrue(cache.RetainedBytes <= retained / 2 || cache.Count == 1,
            "TrimToBudget must respect the budget except possibly one oversized entry.");
    }

    [TestMethod]
    public void ConcurrentGetAndPruneStress()
    {
        var (source, _) = BuildSubdividedSolid();
        var cache = new QuantizedSurfaceCache(Materials, capacity: 4, memoryBudgetBytes: 1);
        var coords = Enumerable.Range(0, 40).Select(i => new OctreeChunkCoord(i, 0, 0)).ToArray();

        var exceptions = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        Parallel.For(0, 8, t =>
        {
            try
            {
                for (int i = 0; i < 50; i++)
                {
                    var c = coords[((t * 50) + i) % coords.Length];
                    var r = cache.Get(c, 1, Region, source, 1);
                    Assert.IsNotNull(r);
                }
                if (t == 0)
                    cache.Prune(coord => coord.X % 2 == 0);
            }
            catch (Exception e)
            {
                exceptions.Add(e);
            }
        });

        Assert.IsTrue(exceptions.IsEmpty, string.Join("\n", exceptions.Select(e => e.ToString())));
    }

    [TestMethod]
    public void ContentIdentityHitAcrossEquivalentSources()
    {
        var (source1, _) = BuildSubdividedSolid();
        var (source2, _) = BuildSubdividedSolid();
        var cache = new QuantizedSurfaceCache(Materials);
        var coord = new OctreeChunkCoord(0, 0, 0);

        var first = cache.Get(coord, 7, Region, source1, 1);
        var second = cache.Get(coord, 7, Region, source2, 1);

        Assert.AreSame(first, second);
        Assert.IsTrue(cache.Hits >= 1);
        Assert.AreEqual(1L, cache.Quantizations);

        // different region triggers rebuild
        var otherRegion = new MeshRegion(Vector3.UnitX, 4f);
        long missesBefore = cache.Misses;
        long qBefore = cache.Quantizations;
        cache.Get(coord, 7, otherRegion, source1, 1);
        Assert.IsTrue(cache.Misses > missesBefore);
        Assert.IsTrue(cache.Quantizations > qBefore);
    }

    [TestMethod]
    public void NewGenerationDoesNotAliasRestartedRevisions()
    {
        var (source1, _) = BuildSubdividedSolid();
        var (source2, _) = BuildSubdividedSolid();
        var cache = new QuantizedSurfaceCache(Materials);
        var coord = new OctreeChunkCoord(0, 0, 0);

        var first = cache.Get(coord, 1L, 0L, Region, source1, 1);
        long qBefore = cache.Quantizations;
        // A new world restarts revisions at 0 for the same coord; the generation discriminator must
        // prevent the previous world's tree from being served.
        var second = cache.Get(coord, 2L, 0L, Region, source2, 1);

        Assert.AreNotSame(first, second);
        Assert.AreEqual(qBefore + 1, cache.Quantizations);
    }

    [TestMethod]
    public void WorldIncarnationsDoNotAliasButEquivalentSnapshotsReuse()
    {
        var (source, _) = BuildSubdividedSolid();
        var (equivalent, _) = BuildSubdividedSolid();
        var cache = new QuantizedSurfaceCache(Materials);
        var coord = new OctreeChunkCoord(0, 0, 0);
        var old = cache.Get(coord, 1L, 0L, Region, source, 1, world: 10);
        var current = cache.Get(coord, 1L, 0L, Region, equivalent, 1, world: 11);
        Assert.AreNotSame(old, current);
        Assert.AreSame(current, cache.Get(coord, 1L, 0L, Region, source, 1, world: 11));
        Assert.AreEqual(2L, cache.Quantizations);
    }

    [TestMethod]
    public void RemovedLazyCannotRegisterPhantomBytesOrReplaceLiveAccounting()
    {
        var (source, _) = BuildSubdividedSolid();
        var cache = new QuantizedSurfaceCache(Materials);
        var coord = new OctreeChunkCoord(0, 0, 0);
        cache.Get(coord, 1, Region, source, 1);
        // Replay the exact late-registration interleaving, without scheduler-dependent sleeps.
        const System.Reflection.BindingFlags flags =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var entries = (System.Collections.IDictionary)typeof(QuantizedSurfaceCache)
            .GetField("_entries", flags)!.GetValue(cache)!;
        object key = entries.Keys.Cast<object>().Single();
        object lazy = entries[key]!;
        object entry = lazy.GetType().GetProperty("Value")!.GetValue(lazy)!;
        var register = typeof(QuantizedSurfaceCache).GetMethod("Register", flags)!;
        cache.Prune(_ => false);
        register.Invoke(cache, [key, lazy, entry]);
        Assert.AreEqual(0, cache.Count);
        Assert.AreEqual(0L, cache.RetainedBytes);
        cache.Get(coord, 1, Region, source, 1);
        long bytes = cache.RetainedBytes;
        register.Invoke(cache, [key, lazy, entry]);
        Assert.AreEqual(bytes, cache.RetainedBytes);
        cache.Prune(_ => false);
        Assert.AreEqual(0L, cache.RetainedBytes);
    }

    [TestMethod]
    public async Task LateOldEpochCannotEvictCurrentEpochData()
    {
        var (source, _) = BuildSubdividedSolid();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var content = new BlockingQuantizationContent(entered, release);
        var cache = new QuantizedSurfaceCache(Materials, content, new OctreeQuantizationOptions());
        var coord = new OctreeChunkCoord(0, 0, 0);
        var old = Task.Run(() => cache.Get(coord, 1L, 0L, Region, source, 1));
        try
        {
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(10)), "Old build did not enter quantization.");
            var current = cache.Get(coord, 2L, 0L, Region, source, 1);
            release.Set();
            await old;
            long count = cache.Quantizations;
            Assert.AreSame(current, cache.Get(coord, 2L, 0L, Region, source, 1));
            Assert.AreEqual(count, cache.Quantizations);
            Assert.AreEqual(1, cache.Count);
        }
        finally
        {
            release.Set();
            await old;
        }
    }

    [TestMethod]
    public void LateOlderRevisionAndEpochCannotDisplaceNewerData()
    {
        var (source, _) = BuildSubdividedSolid();
        var cache = new QuantizedSurfaceCache(Materials);
        var coord = new OctreeChunkCoord(0, 0, 0);
        var current = cache.Get(coord, 2L, 5L, Region, source, 1, world: 4);
        cache.Get(coord, 1L, 100L, Region, source, 1, world: 4);
        cache.Get(coord, 2L, 4L, Region, source, 1, world: 4);
        cache.Get(coord, 2L, 100L, Region, source, 1, world: 3);
        Assert.AreSame(current, cache.Get(coord, 2L, 5L, Region, source, 1, world: 4));
        Assert.AreEqual(1, cache.Count);
    }

    [TestMethod]
    public void LoweredBudgetPreservesNewestOversizedEntry()
    {
        var (source, _) = BuildSubdividedSolid();
        var cache = new QuantizedSurfaceCache(Materials);
        cache.Get(new OctreeChunkCoord(0, 0, 0), 1, Region, source, 1);
        var coord = new OctreeChunkCoord(1, 0, 0);
        var newest = cache.Get(coord, 1, Region, source, 1);
        cache.SetMemoryBudget(1);
        Assert.AreEqual(1, cache.Count);
        Assert.AreSame(newest, cache.Get(coord, 1, Region, source, 1));
    }

    private sealed class BlockingQuantizationContent(ManualResetEventSlim entered, ManualResetEventSlim release)
        : IQuantizationContent
    {
        private int _first;
        public string PersistentContentId => "blocking-test-v1";
        public bool IsFluid(string? id)
        {
            if (Interlocked.Exchange(ref _first, 1) == 0)
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(20)))
                    throw new TimeoutException("Blocked quantization was not released.");
            }
            return false;
        }
    }

    private sealed class Content : ISurfaceContent
    {
        public BlockSurface Block(string? id) => new(SurfaceOpacity.Opaque, false);
        public SurfaceFeather Feather(string? block, string? resource, string? cover) => SurfaceFeather.None;
        public bool AllowsBiomeBlend(string? block, string? resource, string? cover) => false;
        public float FoliageDensity(string? cover) => 0f;
    }
}
