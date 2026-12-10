using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using LunarRay.Core;
using LunarRay.Core.Mesher;
using LunarRay.Core.Renderer;
using LunarRay.Core.World;
using LunarRay.Core.World.Streaming;

namespace LunarRay.Meshing.Tests;

[TestClass]
public sealed class LodPolicyTests
{
    private static readonly Content Materials = new();
    private static readonly MeshRegion Region = new(Vector3.Zero, 4f);

    [TestMethod]
    public void DisabledLodAppliesUniformConfiguredQuality()
    {
        var lod = new LodManager(false, Bands((0, 1, 1f), (10, 3, 0.5f)), 4f,
            minimumQuantizationLevel: 2, baseTessellationScale: 1.25f, profile: LodManager.NeutralProfile);

        var quality = lod.Resolve(new OctreeChunkCoord(0, 0, 0), Region);
        Assert.AreEqual(2, quality.QuantizationLevel, "Disabled LOD still honours the configured minimum.");
        Assert.AreEqual(1.25f, quality.TessellationScale, 1e-6f, "Disabled LOD still honours the base tessellation.");
    }

    [TestMethod]
    public void DisabledLodStillAppliesThePerformancePreset()
    {
        var low = new PerformanceProfile(PerformancePreset.Low, 0.5f, 0.5f, 1, 0.5f, 0.5f, 0.5f);
        var lod = new LodManager(false, Bands((0, 0, 1f)), 0f, 0, 1f, low);
        var quality = lod.Resolve(new OctreeChunkCoord(0, 0, 0), Region);
        Assert.AreEqual(1, quality.QuantizationLevel);
        Assert.AreEqual(0.5f, quality.TessellationScale, 1e-6f);
    }

    [TestMethod]
    public void NoDebugOverrideMatchesDisabledLod()
    {
        var lod = new LodManager(false, Bands((0, 0, 1f)), 0f, 0, 1f, LodManager.NeutralProfile);
        Assert.AreEqual(LodDebugMode.Normal, lod.DebugMode);
        Assert.AreEqual(RenderQuality.Default, lod.Resolve(new OctreeChunkCoord(1, 0, 0), Region));
    }

    [TestMethod]
    public void BandsAreSelectedByDistanceToBounds()
    {
        var lod = new LodManager(true, Bands((0, 0, 1f), (10, 2, 0.5f), (100, 4, 0.25f)), 0f, 0, 1f,
            LodManager.NeutralProfile);

        // Region is [0,4]. Distance is measured to the nearest bound, not the centre.
        lod.CameraPosition = new Vector3(8f, 0f, 0f);        // 4 units -> band 0
        Assert.AreEqual(0, lod.Resolve(new OctreeChunkCoord(0, 0, 0), Region).QuantizationLevel);

        lod.CameraPosition = new Vector3(14.5f, 0f, 0f);     // 10.5 units -> band 1
        var mid = lod.Resolve(new OctreeChunkCoord(1, 0, 0), Region);
        Assert.AreEqual(2, mid.QuantizationLevel);
        Assert.AreEqual(0.5f, mid.TessellationScale, 1e-6f);

        lod.CameraPosition = new Vector3(204f, 0f, 0f);      // 200 units -> band 2
        Assert.AreEqual(4, lod.Resolve(new OctreeChunkCoord(2, 0, 0), Region).QuantizationLevel);

        // Distance ignores camera rotation entirely: only position matters.
        Assert.AreEqual(4, lod.Resolve(new OctreeChunkCoord(2, 0, 0), Region).QuantizationLevel);
    }

    [TestMethod]
    public void HysteresisPreventsThresholdOscillation()
    {
        var lod = new LodManager(true, Bands((0, 0, 1f), (10, 2, 0.5f)), hysteresisWorldUnits: 5f,
            0, 1f, LodManager.NeutralProfile);
        var coord = new OctreeChunkCoord(0, 0, 0);

        lod.CameraPosition = new Vector3(14.5f, 0f, 0f);     // 10.5 -> selects band 1
        Assert.AreEqual(2, lod.Resolve(coord, Region).QuantizationLevel);

        lod.CameraPosition = new Vector3(14f, 0f, 0f);       // 10.0, inside hysteresis -> stays
        Assert.AreEqual(2, lod.Resolve(coord, Region).QuantizationLevel);

        lod.CameraPosition = new Vector3(13f, 0f, 0f);       // 9.0, still inside (>= 5) -> stays
        Assert.AreEqual(2, lod.Resolve(coord, Region).QuantizationLevel);

        lod.CameraPosition = new Vector3(8f, 0f, 0f);        // 4.0 (< 10-5) -> refines to band 0
        Assert.AreEqual(0, lod.Resolve(coord, Region).QuantizationLevel);

        lod.CameraPosition = new Vector3(18f, 0f, 0f);       // 14.0 (< 10+5) -> does not coarsen
        Assert.AreEqual(0, lod.Resolve(coord, Region).QuantizationLevel);

        lod.CameraPosition = new Vector3(20f, 0f, 0f);       // 16.0 (>= 10+5) -> coarsens
        Assert.AreEqual(2, lod.Resolve(coord, Region).QuantizationLevel);
    }

    [TestMethod]
    public void MediumProfileIsNeutral()
    {
        var lod = new LodManager(true, Bands((0, 2, 0.75f)), 0f, 0, 1f, LodManager.NeutralProfile);
        var quality = lod.Resolve(new OctreeChunkCoord(0, 0, 0), Region);
        Assert.AreEqual(2, quality.QuantizationLevel);
        Assert.AreEqual(0.75f, quality.TessellationScale, 1e-6f);
    }

    [TestMethod]
    public void ProfileIsAppliedExactlyOnce()
    {
        var high = new PerformanceProfile(PerformancePreset.High, 2f, 2f, -1, 2f, 2f, 2f);
        var lod = new LodManager(true, Bands((0, 2, 1f)), 0f, minimumQuantizationLevel: 0,
            baseTessellationScale: 1f, profile: high);
        var quality = lod.Resolve(new OctreeChunkCoord(0, 0, 0), Region);
        Assert.AreEqual(1, quality.QuantizationLevel, "High quality subtracts one level from the band.");
        Assert.AreEqual(2.0f, quality.TessellationScale, 1e-6f, "Tessellation is band * profile * base once.");

        var low = new PerformanceProfile(PerformancePreset.Low, 0.5f, 0.5f, 1, 0.5f, 0.5f, 0.5f);
        var lowLod = new LodManager(true, Bands((0, 2, 1f)), 0f, 0, 1f, low);
        var lowQuality = lowLod.Resolve(new OctreeChunkCoord(0, 0, 0), Region);
        Assert.AreEqual(3, lowQuality.QuantizationLevel);
        Assert.AreEqual(0.5f, lowQuality.TessellationScale, 1e-6f);
    }

    [TestMethod]
    public void MinimumQuantizationFloorIsRespected()
    {
        var high = new PerformanceProfile(PerformancePreset.High, 2f, 2f, -2, 2f, 2f, 2f);
        var lod = new LodManager(true, Bands((0, 1, 1f)), 0f, minimumQuantizationLevel: 3, 1f, high);
        Assert.AreEqual(3, lod.Resolve(new OctreeChunkCoord(0, 0, 0), Region).QuantizationLevel);
    }

    [TestMethod]
    public void FullDetailDistanceScaleMovesConfiguredThresholds()
    {
        var bands = Bands((0, 0, 1f), (100, 3, 0.5f));
        var neutral = new LodManager(true, bands, 0f, 0, 1f, LodManager.NeutralProfile);
        var high = new LodManager(true, bands, 0f, 0, 1f,
            new PerformanceProfile(PerformancePreset.High, 2f, 2f, -1, 2f, 2f, 2f));

        var coord = new OctreeChunkCoord(0, 0, 0);
        neutral.CameraPosition = high.CameraPosition = new Vector3(150f, 0f, 0f); // 146 units

        Assert.AreEqual(3, neutral.Resolve(coord, Region).QuantizationLevel,
            "Neutral detail distance switches to the second band at 100.");
        Assert.AreEqual(0, high.Resolve(coord, Region).QuantizationLevel,
            "High quality doubles the full-detail distance, so 146 is still band 0.");
    }

    [TestMethod]
    public void FixedOverrideCyclesAllComparisonModes()
    {
        var lod = new LodManager(false, Bands((0, 0, 1f)), 0f, 0, 1f, LodManager.NeutralProfile);
        var coord = new OctreeChunkCoord(0, 0, 0);

        Assert.AreEqual(LodDebugMode.Normal, lod.DebugMode);
        Assert.AreEqual(0, lod.Resolve(coord, Region).QuantizationLevel);

        Assert.AreEqual(LodDebugMode.Raw, lod.CycleDebugMode());
        Assert.AreEqual(new RenderQuality(0, 1f), lod.Resolve(coord, Region));

        Assert.AreEqual(LodDebugMode.Quantization1, lod.CycleDebugMode());
        Assert.AreEqual(new RenderQuality(1, 1f), lod.Resolve(coord, Region));

        Assert.AreEqual(LodDebugMode.Quantization2, lod.CycleDebugMode());
        Assert.AreEqual(new RenderQuality(2, 1f), lod.Resolve(coord, Region));

        Assert.AreEqual(LodDebugMode.Quantization4, lod.CycleDebugMode());
        Assert.AreEqual(new RenderQuality(4, 1f), lod.Resolve(coord, Region));

        Assert.AreEqual(LodDebugMode.TessellationCoarse, lod.CycleDebugMode());
        Assert.AreEqual(new RenderQuality(0, 0.5f), lod.Resolve(coord, Region));

        Assert.AreEqual(LodDebugMode.Combined, lod.CycleDebugMode());
        Assert.AreEqual(new RenderQuality(2, 0.5f), lod.Resolve(coord, Region));

        // The override is independent of whether distance LOD is enabled.
        Assert.AreEqual(LodDebugMode.Normal, lod.CycleDebugMode());
        Assert.AreEqual(new RenderQuality(0, 1f), lod.Resolve(coord, Region));
    }

    [TestMethod]
    public void CustomFixedQualityIsExact()
    {
        var lod = new LodManager(true, Bands((0, 0, 1f)), 0f, 0, 1f, LodManager.NeutralProfile);
        lod.SetFixedQuality(new RenderQuality(3, 0.35f));
        Assert.AreEqual(LodDebugMode.Custom, lod.DebugMode);
        var quality = lod.Resolve(new OctreeChunkCoord(0, 0, 0), Region);
        Assert.AreEqual(3, quality.QuantizationLevel);
        Assert.AreEqual(0.35f, quality.TessellationScale, 1e-6f);

        lod.ClearQualityOverride();
        Assert.AreEqual(LodDebugMode.Normal, lod.DebugMode);
    }

    [TestMethod]
    public void QuantizedCacheLevelZeroBypassesQuantization()
    {
        var (source, _) = BuildSubdividedSolid();
        var cache = new QuantizedSurfaceCache(Materials);
        var result = cache.Get(new OctreeChunkCoord(0, 0, 0), 1, Region, source, 0);
        Assert.AreSame(source, result, "Q0 must return the coherent snapshot without quantization.");
        Assert.AreEqual(1L, cache.BypassCount);
        Assert.AreEqual(0L, cache.Misses);
        Assert.AreEqual(0, cache.Count);
    }

    [TestMethod]
    public void QuantizedCacheReusesDerivedSnapshots()
    {
        var (source, _) = BuildSubdividedSolid();
        var cache = new QuantizedSurfaceCache(Materials);
        var coord = new OctreeChunkCoord(0, 0, 0);

        var first = cache.Get(coord, 7, Region, source, 1);
        var second = cache.Get(coord, 7, Region, source, 1);

        Assert.AreNotSame(source, first, "Level 1 must be a derived snapshot, not the source.");
        Assert.AreSame(first, second, "An identical (coord, revision, level) must be reused.");
        Assert.AreEqual(1L, cache.Misses);
        Assert.AreEqual(1L, cache.Hits);
        Assert.AreEqual(1, cache.Count);

        int sourceTriangles = AdaptiveSurfaceMesher.Build(source, Materials, RenderQuality.Default).Stats.Triangles;
        int derivedTriangles = AdaptiveSurfaceMesher.Build(first, Materials, RenderQuality.Default).Stats.Triangles;
        Assert.IsTrue(derivedTriangles <= sourceTriangles,
            "Quantization must not increase triangle count for a full-cube collapse.");
    }

    [TestMethod]
    public void QuantizedCacheIsBoundedAndPrunesNonResidentChunks()
    {
        var (source, _) = BuildSubdividedSolid();
        var cache = new QuantizedSurfaceCache(Materials, capacity: 8);
        for (int i = 0; i < 24; i++)
            cache.Get(new OctreeChunkCoord(i, 0, 0), 1, Region, source, 1);

        Assert.IsTrue(cache.Count <= 8, "The cache must stay within its capacity.");
        Assert.IsTrue(cache.Evictions > 0, "Inserting past capacity must evict derived snapshots.");

        var keep = new OctreeChunkCoord(5, 0, 0);
        cache.Get(keep, 1, Region, source, 1);
        cache.Prune(coord => coord == keep);
        Assert.AreEqual(1, cache.Count);
    }

    [TestMethod]
    public void QuantizedCacheDropsOlderRevisionsOfTheSameChunk()
    {
        var (source, _) = BuildSubdividedSolid();
        var cache = new QuantizedSurfaceCache(Materials);
        var coord = new OctreeChunkCoord(0, 0, 0);
        cache.Get(coord, 1, Region, source, 1);
        cache.Get(coord, 2, Region, source, 1);
        Assert.AreEqual(1, cache.Count, "Only the current revision should remain cached.");
    }

    [TestMethod]
    public void CacheBuildFailureIsRecoverable()
    {
        var (source, _) = BuildSubdividedSolid();
        var cache = new QuantizedSurfaceCache(new ThrowingOnceContent());
        var coord = new OctreeChunkCoord(0, 0, 0);

        Assert.ThrowsExactly<InvalidOperationException>(() => cache.Get(coord, 1, Region, source, 1));
        var result = cache.Get(coord, 1, Region, source, 1);

        Assert.IsNotNull(result);
        Assert.AreEqual(1, cache.Count);
    }

    [TestMethod]
    public void CancelledConsumerDoesNotPoisonTheSharedCache()
    {
        var (source, _) = BuildSubdividedSolid();
        var cache = new QuantizedSurfaceCache(Materials);
        var coord = new OctreeChunkCoord(0, 0, 0);
        var cancelled = new CancellationToken(canceled: true);

        Assert.ThrowsExactly<OperationCanceledException>(
            () => cache.Get(coord, 1, Region, source, 1, cancelled));
        var result = cache.Get(coord, 1, Region, source, 1);

        Assert.IsNotNull(result);
        Assert.AreEqual(1L, cache.Misses, "The cancelled caller must still complete one shared build.");
        Assert.IsTrue(cache.Hits >= 1, "The next consumer must reuse the shared build, not rebuild.");
    }

    [TestMethod]
    public void QuantizedCacheServesConcurrentJobsWithOneDerivedSnapshot()
    {
        var (source, _) = BuildSubdividedSolid();
        var cache = new QuantizedSurfaceCache(Materials);
        var coord = new OctreeChunkCoord(3, -1, 2);
        var results = new SurfaceOctree[24];
        Parallel.For(0, results.Length, i => results[i] = cache.Get(coord, 11, Region, source, 1));

        for (int i = 1; i < results.Length; i++)
            Assert.AreSame(results[0], results[i], "Concurrent jobs must share the same derived snapshot.");
    }

    [TestMethod]
    public void QuantizationDoesNotMutateTheSourceSnapshot()
    {
        var (source, root) = BuildSubdividedSolid();
        var child = root.GetChildOrThrow(3);
        child.SetLayeredState("stone", "copper", "grass", "wet");
        child.AddCornerDisplacement(OctreeCorner.TopRightFront, new Vector3(0f, -0.2f, 0f));
        var beforeDisplacement = child.GetCornerDisplacement(OctreeCorner.TopRightFront);

        var cache = new QuantizedSurfaceCache(Materials);
        cache.Get(new OctreeChunkCoord(0, 0, 0), 1, Region, source, 2);

        Assert.AreEqual("stone", child.BlockId);
        Assert.AreEqual("copper", child.ResourceId);
        Assert.AreEqual("grass", child.CoverId);
        Assert.AreEqual("wet", child.EffectId);
        Assert.AreEqual(beforeDisplacement, child.GetCornerDisplacement(OctreeCorner.TopRightFront));
    }

    [TestMethod]
    public void MixedLodChunksShareTheBoundarySeam()
    {
        var leftRoot = new EditableOctreeNode(OctreeCellState.Solid);
        leftRoot.SetLayeredState("stone");
        // Both chunks share the same height profile on their common plane; only the interior
        // tessellation/quantization differs.
        leftRoot.AddCornerDisplacement(OctreeCorner.TopRightFront, new Vector3(0f, -0.25f, 0f));
        var rightRoot = new EditableOctreeNode(OctreeCellState.Solid);
        rightRoot.SetLayeredState("stone");
        rightRoot.AddCornerDisplacement(OctreeCorner.TopLeftFront, new Vector3(0f, -0.25f, 0f));
        rightRoot.Subdivide();

        var leftRegion = new MeshRegion(Vector3.Zero, 1f);
        var rightRegion = new MeshRegion(Vector3.UnitX, 1f);
        var left = new SurfaceOctree(leftRoot, leftRegion, Materials);
        var rightRaw = new SurfaceOctree(rightRoot, rightRegion, Materials);
        var cache = new QuantizedSurfaceCache(Materials);
        var right = cache.Get(new OctreeChunkCoord(1, 0, 0), 1, rightRegion, rightRaw, 4);

        int rawTriangles = AdaptiveSurfaceMesher.Build(rightRaw, Materials).Stats.Triangles;
        int mixedTriangles = AdaptiveSurfaceMesher.Build(right, Materials).Stats.Triangles;
        Assert.IsTrue(mixedTriangles < rawTriangles,
            "The fixture must exercise a genuinely coarser representation for the mixed-LOD case.");

        var leftMesh = AdaptiveSurfaceMesher.Build(left, Materials,
            [new MeshNeighbor(rightRegion, right, TessellationScale: 1f)]);
        var rightMesh = AdaptiveSurfaceMesher.Build(right, Materials,
            [new MeshNeighbor(leftRegion, left, TessellationScale: 1f)]);

        CollectionAssert.AreEqual(Seam(leftMesh, 1f), Seam(rightMesh, 0f),
            "Raw and quantized neighbours must agree on their shared boundary vertices.");

        static float[] Seam(SurfaceMesh mesh, float x) => mesh.Sections
            .Where(s => s.Material.Face == OctreeFace.Top)
            .SelectMany(s => s.Vertices)
            .Where(v => MathF.Abs(v.Position.X - x) < 1e-5f)
            .Select(v => v.Position.Z)
            .Distinct()
            .Order()
            .ToArray();
    }

    [TestMethod]
    public void SameLevelDifferentTessellationSharesTheBoundarySeam()
    {
        var leftRoot = new EditableOctreeNode(OctreeCellState.Solid);
        leftRoot.SetLayeredState("stone");
        leftRoot.AddCornerDisplacement(OctreeCorner.TopRightFront, new Vector3(0f, -0.25f, 0f));
        var rightRoot = new EditableOctreeNode(OctreeCellState.Solid);
        rightRoot.SetLayeredState("stone");
        rightRoot.AddCornerDisplacement(OctreeCorner.TopLeftFront, new Vector3(0f, -0.25f, 0f));

        var leftRegion = new MeshRegion(Vector3.Zero, 1f);
        var rightRegion = new MeshRegion(Vector3.UnitX, 1f);
        var left = new SurfaceOctree(leftRoot, leftRegion, Materials);
        var right = new SurfaceOctree(rightRoot, rightRegion, Materials);

        // Same quantization level, deliberately different tessellation (1.0 vs 0.1).
        var leftMesh = AdaptiveSurfaceMesher.Build(left, Materials, new RenderQuality(0, 1.0f),
            [new MeshNeighbor(rightRegion, right, TessellationScale: 0.1f)]);
        var rightMesh = AdaptiveSurfaceMesher.Build(right, Materials, new RenderQuality(0, 0.1f),
            [new MeshNeighbor(leftRegion, left, TessellationScale: 1.0f)]);

        CollectionAssert.AreEqual(Seam(leftMesh, 1f), Seam(rightMesh, 0f),
            "Different tessellation scales must still share every boundary vertex.");

        static float[] Seam(SurfaceMesh mesh, float x) => mesh.Sections
            .Where(s => s.Material.Face == OctreeFace.Top)
            .SelectMany(s => s.Vertices)
            .Where(v => MathF.Abs(v.Position.X - x) < 1e-5f)
            .Select(v => v.Position.Z)
            .Distinct()
            .Order()
            .ToArray();
    }

    [TestMethod]
    public void ContinuousMovementNearABandBoundaryDoesNotFlap()
    {
        var lod = new LodManager(true, Bands((0, 0, 1f), (10, 2, 0.5f)), 4f, 0, 1f,
            LodManager.NeutralProfile);
        var coord = new OctreeChunkCoord(0, 0, 0);
        lod.CameraPosition = new Vector3(14.5f, 0f, 0f); // 10.5 -> band 1
        Assert.AreEqual(2, lod.Resolve(coord, Region).QuantizationLevel);

        // Sweep back and forth inside the hysteresis window. No rebuild should be requested.
        float[] distances = [14.1f, 14.9f, 14.2f, 14.8f, 14.4f, 14.6f];
        foreach (float cameraX in distances)
        {
            lod.CameraPosition = new Vector3(cameraX, 0f, 0f);
            Assert.AreEqual(2, lod.Resolve(coord, Region).QuantizationLevel,
                $"Distance {(cameraX - Region.Size):0.0} oscillated across the band edge.");
        }
    }

    private static LodBand[] Bands(params (float Distance, int Level, float Tessellation)[] bands)
        => bands.Select(b => new LodBand(b.Distance, b.Level, b.Tessellation)).ToArray();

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

    private sealed class Content : ISurfaceContent
    {
        public BlockSurface Block(string? id) => new(SurfaceOpacity.Opaque, false);
        public SurfaceFeather Feather(string? block, string? resource, string? cover) => SurfaceFeather.None;
        public bool AllowsBiomeBlend(string? block, string? resource, string? cover) => false;
        public float FoliageDensity(string? cover) => 0f;
    }

    private sealed class ThrowingOnceContent : ISurfaceContent
    {
        private int _remaining = 1;

        public BlockSurface Block(string? id)
        {
            if (System.Threading.Interlocked.Decrement(ref _remaining) >= 0)
                throw new InvalidOperationException("intentional first-build failure");
            return new BlockSurface(SurfaceOpacity.Opaque, false);
        }

        public SurfaceFeather Feather(string? block, string? resource, string? cover) => SurfaceFeather.None;
        public bool AllowsBiomeBlend(string? block, string? resource, string? cover) => false;
        public float FoliageDensity(string? cover) => 0f;
    }
}
