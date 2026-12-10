using System.Numerics;
using LunarRay.Core.Mesher;

namespace LunarRay.Meshing.Tests;

[TestClass]
public sealed class ChunkFoliageBuilderTests
{
    private static readonly IFoliageContent Grass = new TestContent();

    [TestMethod]
    public void MergedRegionScatterScalesWithArea()
    {
        // A merged 16x16 square is 256 world units of surface. At density 1 the builder should
        // scatter ~512 tufts (area * density * 2), not the old per-triangle ceiling of 12.
        int tufts = CountTufts(ChunkFoliageBuilder.BuildFromRegions(
            [Region(16f, 1f)], Grass, worldSeed: 1234, chunkOrigin: Vector3.Zero, densityMultiplier: 1f));

        Assert.IsTrue(tufts > 400, $"Expected area-scaled scatter; got {tufts} tufts.");
        Assert.IsTrue(tufts < 640, $"Expected area-scaled scatter; got {tufts} tufts.");
    }

    [TestMethod]
    public void DensityMultiplierAffectsMergedRegionScatter()
    {
        int sparse = CountTufts(ChunkFoliageBuilder.BuildFromRegions(
            [Region(16f, 1f)], Grass, worldSeed: 1234, chunkOrigin: Vector3.Zero, densityMultiplier: 0.5f));
        int dense = CountTufts(ChunkFoliageBuilder.BuildFromRegions(
            [Region(16f, 1f)], Grass, worldSeed: 1234, chunkOrigin: Vector3.Zero, densityMultiplier: 2f));

        Assert.IsTrue(dense > sparse * 2, $"Expected multiplier scaling; sparse={sparse} dense={dense}.");
    }

    private static FoliageRegion Region(float size, float density) => new("grass", density,
        new IReadOnlyList<Vector3>[]
        {
            new Vector3[]
            {
                new(0f, 0f, 0f),
                new(0f, 0f, size),
                new(size, 0f, size),
                new(size, 0f, 0f),
            },
        });

    // One tuft is a crossed billboard: two quads, eight vertices.
    private static int CountTufts(Dictionary<string, FoliageMeshData> meshes)
        => meshes.Values.Sum(mesh => mesh.Vertices.Count / 8);

    private sealed class TestContent : IFoliageContent
    {
        private static readonly FoliageScatterSpec[] Entries = [new("foliage", 1f, 1f, 1f)];

        public bool TryGetScatter(string? coverId, out IReadOnlyList<FoliageScatterSpec> entries)
        {
            entries = Entries;
            return true;
        }
    }
}
