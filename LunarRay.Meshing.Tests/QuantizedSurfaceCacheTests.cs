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
        // Lowering the budget alone is intentionally soft: eviction waits for an insertion...
        cache.SetMemoryBudget(retained / 2);
        Assert.AreEqual(before, cache.Count, "SetMemoryBudget must not destroy entries eagerly.");
        // ...but the owner path can apply it to the settled cache immediately.
        cache.TrimToBudget();
        Assert.IsTrue(cache.Count < before, "TrimToBudget must evict down to the lowered budget.");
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

    private sealed class Content : ISurfaceContent
    {
        public BlockSurface Block(string? id) => new(SurfaceOpacity.Opaque, false);
        public SurfaceFeather Feather(string? block, string? resource, string? cover) => SurfaceFeather.None;
        public bool AllowsBiomeBlend(string? block, string? resource, string? cover) => false;
        public float FoliageDensity(string? cover) => 0f;
    }
}
