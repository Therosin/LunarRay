using System.Collections.Concurrent;
using System.Threading.Tasks;
using LunarRay.Core;
using LunarRay.Core.Mesher;
using LunarRay.Core.Persistence;
using LunarRay.Core.World;
using LunarRay.Core.World.Streaming;

namespace LunarRay.Meshing.Tests;

[TestClass]
public sealed class QuantizedSurfacePersistentTests
{
    private static readonly Content Materials = new();
    private static readonly MeshRegion Region = new(System.Numerics.Vector3.Zero, 4f);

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

    private sealed class MemoryStore : IQuantizedSurfaceProductStore
    {
        private readonly ConcurrentDictionary<string, byte[]> _entries = new();
        public bool TryGet(byte[] key, out Task<byte[]?> result)
        {
            _entries.TryGetValue(Convert.ToHexString(key), out var value);
            result = Task.FromResult(value);
            return true;
        }
        public bool TryPut(byte[] key, byte[] value, out Task<bool> result)
        {
            _entries[Convert.ToHexString(key)] = (byte[])value.Clone();
            result = Task.FromResult(true);
            return true;
        }
    }

    private sealed class GateStore : IQuantizedSurfaceProductStore
    {
        public readonly ManualResetEventSlim Entered = new();
        public readonly TaskCompletionSource<byte[]?> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Reads;
        public int Writes;
        public bool TryGet(byte[] key, out Task<byte[]?> result)
        {
            Interlocked.Increment(ref Reads);
            result = Completion.Task;
            Entered.Set();
            return true;
        }
        public bool TryPut(byte[] key, byte[] value, out Task<bool> result)
        {
            Interlocked.Increment(ref Writes);
            result = Task.FromResult(true);
            return true;
        }
    }

    [TestMethod]
    public void ColdThenWarmEquality()
    {
        var (source, _) = BuildSubdividedSolid();
        var store = new MemoryStore();
        var cache1 = new QuantizedSurfaceCache(Materials, persistentStore: store, contentFingerprint: "fp1");
        var a = cache1.Get(new OctreeChunkCoord(0, 0, 0), 1, Region, source, 1);
        Assert.AreEqual(1L, cache1.Quantizations);
        var cache2 = new QuantizedSurfaceCache(Materials, persistentStore: store, contentFingerprint: "fp1");
        var b = cache2.Get(new OctreeChunkCoord(0, 0, 0), 1, Region, source, 1);
        Assert.AreEqual(0L, cache2.Quantizations);
        Assert.AreEqual(TerrainPersistentIdentity.HashSnapshot(a), TerrainPersistentIdentity.HashSnapshot(b));
        var am = AdaptiveSurfaceMesher.Build(a, Materials);
        var bm = AdaptiveSurfaceMesher.Build(b, Materials);
        CollectionAssert.AreEqual(am.Sections.SelectMany(s => s.Vertices).Select(v => v.Position).ToArray(),
            bm.Sections.SelectMany(s => s.Vertices).Select(v => v.Position).ToArray());
        CollectionAssert.AreEqual(am.Sections.SelectMany(s => s.Indices).ToArray(),
            bm.Sections.SelectMany(s => s.Indices).ToArray());
    }

    [TestMethod]
    public void CorruptedProductFallsBack()
    {
        var (source, _) = BuildSubdividedSolid();
        var store = new MemoryStore();
        var cache = new QuantizedSurfaceCache(Materials, persistentStore: store, contentFingerprint: "fp1");
        cache.Get(new OctreeChunkCoord(0, 0, 0), 1, Region, source, 1);
        var field = store.GetType().GetField("_entries", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var dict = (ConcurrentDictionary<string, byte[]>)field.GetValue(store)!;
        foreach (var key in dict.Keys.ToArray())
            dict[key] = new byte[] { 0, 1, 2, 3 };
        var cache2 = new QuantizedSurfaceCache(Materials, persistentStore: store, contentFingerprint: "fp1");
        var result = cache2.Get(new OctreeChunkCoord(0, 0, 0), 1, Region, source, 1);
        Assert.IsNotNull(result);
        Assert.AreEqual(1L, cache2.Quantizations);
    }

    [TestMethod]
    public void InvalidationByFingerprint()
    {
        var (source, _) = BuildSubdividedSolid();
        var store = new MemoryStore();
        var cache1 = new QuantizedSurfaceCache(Materials, persistentStore: store, contentFingerprint: "fp1");
        cache1.Get(new OctreeChunkCoord(0, 0, 0), 1, Region, source, 1);
        var cache2 = new QuantizedSurfaceCache(Materials, persistentStore: store, contentFingerprint: "fp2");
        var r = cache2.Get(new OctreeChunkCoord(0, 0, 0), 1, Region, source, 1);
        Assert.IsNotNull(r);
        Assert.AreEqual(1L, cache2.Quantizations);
    }

    [TestMethod]
    public void SourceLevelAndPolicyInvalidate()
    {
        var (source, root) = BuildSubdividedSolid();
        var store = new MemoryStore();
        var coord = new OctreeChunkCoord(0, 0, 0);
        var cold = new QuantizedSurfaceCache(Materials, persistentStore: store, contentFingerprint: "fluid-a");
        cold.Get(coord, 1, Region, source, 1);
        root.GetChildOrThrow(0).SetLayeredState("water");
        var changed = new SurfaceOctree(root, Region, Materials);
        var sourceCache = new QuantizedSurfaceCache(Materials, persistentStore: store, contentFingerprint: "fluid-a");
        sourceCache.Get(coord, 2, Region, changed, 1);
        Assert.AreEqual(1L, sourceCache.Quantizations);
        var levelCache = new QuantizedSurfaceCache(Materials, persistentStore: store, contentFingerprint: "fluid-a");
        levelCache.Get(coord, 1, Region, source, 2);
        Assert.AreEqual(1L, levelCache.Quantizations);
        var policyCache = new QuantizedSurfaceCache(Materials, NullQuantizationContent.Instance,
            new OctreeQuantizationOptions { BaseErrorFraction = 0.01 }, persistentStore: store, contentFingerprint: "fluid-a");
        policyCache.Get(coord, 1, Region, source, 1);
        Assert.AreEqual(1L, policyCache.Quantizations);
    }

    [TestMethod]
    public void QuantizationProviderIdentityIsPartOfThePersistentKey()
    {
        var (source, _) = BuildSubdividedSolid();
        var options = new OctreeQuantizationOptions();
        var coord = new OctreeChunkCoord(0, 0, 0);

        string fluid = QuantizedSurfaceKey.Build(coord, Region, source, 1, options, "fp1", "test-fluid-v1");
        string solid = QuantizedSurfaceKey.Build(coord, Region, source, 1, options, "fp1", "test-solid-v1");

        // Identical source, region, options and content fingerprint, but different quantization
        // decisions must never share a persistent key.
        Assert.AreNotEqual(fluid, solid);
        Assert.AreEqual(fluid, QuantizedSurfaceKey.Build(coord, Region, source, 1, options, "fp1", "test-fluid-v1"));
        Assert.ThrowsExactly<ArgumentException>(
            () => QuantizedSurfaceKey.Build(coord, Region, source, 1, options, "fp1", " "));
    }

    [TestMethod]
    public void DifferentQuantizationProvidersDoNotReuseEachOthersProducts()
    {
        var (_, root) = BuildSubdividedSolid();
        root.GetChildOrThrow(0).SetLayeredState("water");
        var source = new SurfaceOctree(root, Region, Materials);
        var store = new MemoryStore();
        var coord = new OctreeChunkCoord(0, 0, 0);
        var options = new OctreeQuantizationOptions();
        var fluid = new FluidQuantizationContent("test-fluid-v1");
        var solid = new SolidQuantizationContent("test-solid-v1");

        var fluidCache = new QuantizedSurfaceCache(Materials, fluid, options,
            persistentStore: store, contentFingerprint: "fp1");
        fluidCache.Get(coord, 1, Region, source, 1);
        Assert.AreEqual(1L, fluidCache.Quantizations);

        // Same source, region, options and fingerprint: the solid policy must rebuild rather than
        // serve the product the fluid policy wrote.
        var solidCache = new QuantizedSurfaceCache(Materials, solid, options,
            persistentStore: store, contentFingerprint: "fp1");
        solidCache.Get(coord, 1, Region, source, 1);
        Assert.AreEqual(1L, solidCache.Quantizations);

        // Reopening with the original policy still reuses its own product.
        var fluidAgain = new QuantizedSurfaceCache(Materials, fluid, options,
            persistentStore: store, contentFingerprint: "fp1");
        fluidAgain.Get(coord, 1, Region, source, 1);
        Assert.AreEqual(0L, fluidAgain.Quantizations);
    }

    [TestMethod]
    public async Task ConcurrentCancellationDoesNotPoisonSharedBuild()
    {
        var (source, _) = BuildSubdividedSolid();
        var store = new GateStore();
        var cache = new QuantizedSurfaceCache(Materials, persistentStore: store, contentFingerprint: "fp1");
        using var cts = new CancellationTokenSource();
        var first = Task.Run(() => cache.Get(new OctreeChunkCoord(0, 0, 0), 1, Region, source, 1, cts.Token,
            new QuantizedSurfaceReadBudget(TimeSpan.FromSeconds(1))));
        Assert.IsTrue(store.Entered.Wait(TimeSpan.FromSeconds(5)));
        var second = Task.Run(() => cache.Get(new OctreeChunkCoord(0, 0, 0), 1, Region, source, 1));
        cts.Cancel();
        store.Completion.SetResult(null);
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await first);
        Assert.IsNotNull(await second);
        Assert.AreEqual(1, store.Reads);
        Assert.AreEqual(1, store.Writes);
        Assert.AreEqual(1L, cache.Quantizations);
    }

    private sealed class FluidQuantizationContent(string persistentContentId) : IQuantizationContent
    {
        public bool IsFluid(string? blockId) => blockId == "water";
        public string PersistentContentId { get; } = persistentContentId;
    }

    private sealed class SolidQuantizationContent(string persistentContentId) : IQuantizationContent
    {
        public bool IsFluid(string? blockId) => false;
        public string PersistentContentId { get; } = persistentContentId;
    }

    private sealed class Content : ISurfaceContent
    {
        public BlockSurface Block(string? id) => new(SurfaceOpacity.Opaque, false);
        public SurfaceFeather Feather(string? block, string? resource, string? cover) => SurfaceFeather.None;
        public bool AllowsBiomeBlend(string? block, string? resource, string? cover) => false;
        public float FoliageDensity(string? cover) => 0f;
    }

    [TestMethod]
    public void LargeSnapshotConservativeByteCount()
    {
        var (source, _) = BuildSubdividedSolid();
        var store = new MemoryStore();
        var root = new EditableOctreeNode(OctreeCellState.Solid);
        void Subdivide(EditableOctreeNode node, int depth)
        {
            if (depth == 0) { node.SetLayeredState("stone"); return; }
            node.Subdivide();
            for (byte i = 0; i < 8; i++) Subdivide(node.GetChildOrThrow(i), depth - 1);
        }
        Subdivide(root, 4);
        var large = new SurfaceOctree(root, Region, Materials);
        byte[] payload = QuantizedSurfaceCodec.Serialize(large);
        for (int i = 0; i < 2; i++)
        {
            byte[] key = QuantizedSurfaceKey.ToBytes(new OctreeChunkCoord(i, 0, 0), Region, source, 1,
                new OctreeQuantizationOptions(), "fp1", QuantizedSurfaceCache.SurfaceQuantizationContentId);
            Assert.IsTrue(store.TryPut(key, payload, out _));
        }
        var warm = new QuantizedSurfaceCache(Materials, persistentStore: store, contentFingerprint: "fp1", memoryBudgetBytes: 6_000_000);
        warm.Get(new OctreeChunkCoord(0, 0, 0), 1, Region, source, 1);
        Assert.AreEqual(0L, warm.Quantizations);
        Assert.IsTrue(warm.RetainedBytes > 4_000_000);
        Assert.IsTrue(warm.RetainedBytes > payload.Length * 10L);
        warm.Get(new OctreeChunkCoord(1, 0, 0), 1, Region, source, 1);
        Assert.AreEqual(0L, warm.Quantizations);
        Assert.AreEqual(1, warm.Count);
        Assert.IsTrue(warm.Evictions > 0);
    }

    [TestMethod]
    public void OverLimitProductThrowsOnSerializeInsteadOfPersisting()
    {
        // Octree node counts are always 8 * internal + 1, and the decoder rejects anything above
        // 100,000 nodes. 100,001 is therefore the first count that must never reach the store.
        var snapshot = new SurfaceOctree(BuildUniformTree(100_001), Region, Materials);
        Assert.ThrowsExactly<InvalidDataException>(() => QuantizedSurfaceCodec.Serialize(snapshot));
    }

    [TestMethod]
    public void AtLimitProductRoundTrips()
    {
        // The largest reachable count within the decoder's 100,000-node limit.
        var snapshot = new SurfaceOctree(BuildUniformTree(99_993), Region, Materials);
        byte[] payload = QuantizedSurfaceCodec.Serialize(snapshot);
        var decoded = QuantizedSurfaceCodec.Deserialize(payload, Materials);
        Assert.AreEqual(TerrainPersistentIdentity.HashSnapshot(snapshot),
            TerrainPersistentIdentity.HashSnapshot(decoded));
    }

    private static EditableOctreeNode BuildUniformTree(int targetNodes)
    {
        if (targetNodes < 1 || (targetNodes - 1) % 8 != 0)
            throw new ArgumentOutOfRangeException(nameof(targetNodes), "Octree node counts are 8 * internal + 1.");

        var root = new EditableOctreeNode(OctreeCellState.Solid);
        root.SetLayeredState("stone");
        int nodes = 1;
        var pending = new Queue<EditableOctreeNode>();
        pending.Enqueue(root);
        while (nodes < targetNodes)
        {
            var node = pending.Dequeue();
            node.Subdivide();
            nodes += 8;
            for (byte i = 0; i < 8; i++)
            {
                var child = node.GetChildOrThrow(i);
                child.SetLayeredState("stone");
                pending.Enqueue(child);
            }
        }
        return root;
    }

    [TestMethod]
    public void PendingReadDoesNotAccumulateAcrossNeighborLookups()
    {
        var (source, _) = BuildSubdividedSolid();
        var store = new GateStore();
        var cache = new QuantizedSurfaceCache(Materials, persistentStore: store, contentFingerprint: "fp1");
        var timer = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 27; i++)
            cache.Get(new OctreeChunkCoord(i, 0, 0), 1, Region, source, 1);
        timer.Stop();
        TestContext.WriteLine($"27 lookups with an unresolved read: {timer.Elapsed.TotalMilliseconds:F1} ms; submitted reads: {store.Reads}");
        Assert.AreEqual(1, store.Reads);
        store.Completion.SetResult(null);
    }

    public TestContext TestContext { get; set; } = null!;
}
