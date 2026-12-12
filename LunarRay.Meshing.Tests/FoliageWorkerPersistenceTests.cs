using System.Collections.Concurrent;
using System.Numerics;
using LunarRay.Core.Mesher;
using LunarRay.Core.Renderer;
using LunarRay.Core.World;
using LunarRay.Core.World.Streaming;

namespace LunarRay.Meshing.Tests;

[TestClass]
public sealed class FoliageWorkerPersistenceTests
{
    private sealed class Store : IPersistentTerrainProductStore
    {
        internal readonly ConcurrentDictionary<string, byte[]> Items = new();
        internal int Hits;
        public bool TryGet(byte[] key, out Task<byte[]?> result)
        {
            Items.TryGetValue(Convert.ToHexString(key), out var value);
            if (value is not null) Interlocked.Increment(ref Hits);
            result = Task.FromResult(value);
            return true;
        }
        public bool TryPut(byte[] key, byte[] value, out Task<bool> result)
        {
            Items[Convert.ToHexString(key)] = value;
            result = Task.FromResult(true);
            return true;
        }
    }

    private sealed class Resource : IDisposable { public void Dispose() { } }
    private sealed class Content : ISurfaceContent
    {
        public BlockSurface Block(string? id) => new(SurfaceOpacity.Opaque, false);
        public SurfaceFeather Feather(string? block, string? resource, string? cover) => SurfaceFeather.None;
        public bool AllowsBiomeBlend(string? block, string? resource, string? cover) => false;
        public float FoliageDensity(string? cover) => 0.5f;
    }

    private static TerrainReadChunk Chunk(float origin = 0)
    {
        var world = new EditableOctreeWorld(OctreeCellState.Solid);
        world.Root.Subdivide();
        for (byte i = 0; i < 8; i++) world.Root.GetChildOrThrow(i).SetLayeredState("stone", coverId: "grass");
        return new TerrainReadChunk(new OctreeChunkCoord(0, 0, 0), new MeshRegion(new Vector3(origin, 0, 0), 1), world, 0);
    }

    private static Dictionary<string, FoliageMeshData> Mesh()
    {
        var mesh = new FoliageMeshData();
        mesh.Vertices.Add(Vector3.One);
        mesh.Normals.Add(Vector3.UnitY);
        mesh.UVs.Add(Vector2.Zero);
        mesh.Indices.AddRange([0, 0, 0]);
        return new() { ["grass"] = mesh };
    }

    private static TerrainRenderWork<Resource> Work(Store store, int seed, string fingerprint,
        Func<IReadOnlyList<FoliageRegion>, Vector3, float, IReadOnlyDictionary<string, FoliageMeshData>?> builder,
        Action<IReadOnlyDictionary<string, FoliageMeshData>> apply)
        => new(new Content(), (_, _, _) => new Resource(), ex => throw new AssertFailedException(ex.ToString()),
            foliageBuilder: builder, applyFoliage: (_, data) => { apply(data); return true; },
            persistentStore: store, worldSeed: seed, foliageContentFingerprint: fingerprint);

    private static async Task Settle(TerrainRenderWork<Resource> work, TerrainReadChunk chunk, float density = 1)
    {
        work.SetFoliagePolicy(true, density, Vector3.Zero, 0);
        for (int i = 0; i < 12; i++)
        {
            work.Tick(1, [chunk], _ => 0f, 2, 2, 2);
            await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [TestMethod]
    public async Task WarmHitAvoidsBuilderAndInvalidationsAndCorruptionRebuild()
    {
        var store = new Store();
        int builds = 0;
        byte[]? applied = null;
        async Task Run(int seed = 1, float density = 1, string scatter = "a", float origin = 0)
        {
            using var work = Work(store, seed, scatter, (_, _, _) =>
            {
                Interlocked.Increment(ref builds);
                return Mesh();
            }, data => applied = FoliageMeshDataCodec.Serialize(data));
            await Settle(work, Chunk(origin), density);
            Assert.IsNotNull(applied, "Foliage was not published.");
        }
        await Run();
        Assert.AreEqual(1, builds);
        var cold = applied!;
        applied = null;
        await Run();
        Assert.AreEqual(1, builds, "Warm foliage must not call the builder.");
        CollectionAssert.AreEqual(cold, applied!);
        Assert.IsTrue(store.Hits > 0);
        await Run(seed: 2);
        await Run(density: 1.1f);
        await Run(scatter: "b");
        await Run(origin: 2);
        Assert.AreEqual(5, builds);
        foreach (var key in store.Items.Keys)
            store.Items[key] = [1, 2, 3];
        await Run();
        Assert.AreEqual(6, builds, "A corrupt cached foliage product must rebuild.");
    }

    [TestMethod]
    public async Task EpochResetWhileFoliageRunsDoesNotPublishStaleResult()
    {
        var store = new Store();
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var finished = new ManualResetEventSlim();
        int applications = 0;
        using var work = Work(store, 1, "a", (_, _, _) =>
        {
            started.Set();
            release.Wait(TimeSpan.FromSeconds(5));
            finished.Set();
            return Mesh();
        }, _ => applications++);
        var chunk = Chunk();
        work.SetFoliagePolicy(true, 1, Vector3.Zero, 0);
        for (int i = 0; i < 8 && !started.IsSet; i++)
        {
            work.Tick(1, [chunk], _ => 0f, 2, 2, 2);
            if (work.PendingFoliageCount == 0)
                await work.WaitForBuildsAsync().WaitAsync(TimeSpan.FromSeconds(5));
            else
                Assert.IsTrue(started.Wait(TimeSpan.FromSeconds(5)));
        }
        Assert.IsTrue(started.IsSet);
        work.SetFoliagePolicy(false, 0, Vector3.Zero, 0);
        work.Tick(2, [], _ => 0f, 2, 2, 2);
        release.Set();
        Assert.IsTrue(finished.Wait(TimeSpan.FromSeconds(5)));
        for (int i = 0; i < 3; i++) work.Tick(2, [], _ => 0f, 2, 2, 2);
        Assert.AreEqual(0, applications);
    }
}
