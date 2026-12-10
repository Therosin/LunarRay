using System.Numerics;
using LunarRay.Core.Mesher;

namespace LunarRay.Meshing.Tests;

[TestClass]
public sealed class FoliageBuilderTests
{
    [TestMethod]
    public void BuildsDeterministicLocalBillboardGeometry()
    {
        var region = new FoliageRegion("grass", 1.0f,
        [
            [
                new Vector3(0f, 10f, 0f),
                new Vector3(4f, 10f, 0f),
                new Vector3(4f, 10f, 4f),
                new Vector3(0f, 10f, 4f),
            ],
        ]);
        var content = new FoliageContent();

        var first = ChunkFoliageBuilder.BuildFromRegions([region], content, 1337, Vector3.Zero);
        var second = ChunkFoliageBuilder.BuildFromRegions([region], content, 1337, Vector3.Zero);

        Assert.IsTrue(first.ContainsKey("tex/grass"));
        var mesh = first["tex/grass"];
        Assert.IsGreaterThan(0, mesh.TriangleCount);
        Assert.AreEqual(0, mesh.Vertices.Count % 4);
        Assert.AreEqual(mesh.Indices.Count, mesh.TriangleCount * 3);

        CollectionAssert.AreEqual(
            mesh.Vertices.Select(v => v.ToString()).ToArray(),
            second["tex/grass"].Vertices.Select(v => v.ToString()).ToArray(),
            "Scatter must be deterministic for the same seed and region.");

        foreach (var vertex in mesh.Vertices)
        {
            Assert.IsTrue(vertex.X is >= -2f and <= 6f);
            Assert.IsTrue(vertex.Z is >= -2f and <= 6f);
            Assert.IsTrue(vertex.Y is >= 9.9f and <= 11.2f);
        }
    }

    [TestMethod]
    public void EmitsChunkLocalCoordinates()
    {
        var region = new FoliageRegion("grass", 1.0f,
        [
            [
                new Vector3(100f, 20f, 100f),
                new Vector3(104f, 20f, 100f),
                new Vector3(104f, 20f, 104f),
                new Vector3(100f, 20f, 104f),
            ],
        ]);

        var data = ChunkFoliageBuilder.BuildFromRegions(
            [region], new FoliageContent(), 1337, new Vector3(100f, 0f, 100f));
        var mesh = data["tex/grass"];

        foreach (var vertex in mesh.Vertices)
        {
            Assert.IsTrue(vertex.X is >= -2f and <= 6f);
            Assert.IsTrue(vertex.Z is >= -2f and <= 6f);
            Assert.IsTrue(vertex.Y is >= 19.9f and <= 21.2f);
        }
    }

    [TestMethod]
    public void ZeroDensityOrMissingCoverProducesNoGeometry()
    {
        var region = new FoliageRegion("grass", 0f, [Square()]);
        Assert.IsEmpty(ChunkFoliageBuilder.BuildFromRegions(
            [region], new FoliageContent(), 1337, Vector3.Zero));

        var missing = new FoliageRegion("unknown", 1f, [Square()]);
        Assert.IsEmpty(ChunkFoliageBuilder.BuildFromRegions(
            [missing], new FoliageContent(), 1337, Vector3.Zero));
    }

    [TestMethod]
    public void DensityMultiplierScalesScatter()
    {
        var region = new FoliageRegion("grass", 1f, [Square()]);
        var normal = ChunkFoliageBuilder.BuildFromRegions(
            [region], new FoliageContent(), 1337, Vector3.Zero, densityMultiplier: 1f);
        var dense = ChunkFoliageBuilder.BuildFromRegions(
            [region], new FoliageContent(), 1337, Vector3.Zero, densityMultiplier: 2f);

        Assert.IsTrue(dense["tex/grass"].TriangleCount >= normal["tex/grass"].TriangleCount,
            "Higher density must not reduce the scattered billboard count.");
    }

    private static Vector3[] Square() =>
    [
        new Vector3(0f, 1f, 0f),
        new Vector3(4f, 1f, 0f),
        new Vector3(4f, 1f, 4f),
        new Vector3(0f, 1f, 4f),
    ];

    private sealed class FoliageContent : IFoliageContent
    {
        private static readonly IReadOnlyList<FoliageScatterSpec> Grass =
            [new FoliageScatterSpec("tex/grass", 1f, 0.8f, 1.4f)];

        public bool TryGetScatter(string? coverId, out IReadOnlyList<FoliageScatterSpec> entries)
        {
            entries = string.Equals(coverId, "grass", StringComparison.OrdinalIgnoreCase) ? Grass : [];
            return entries.Count > 0;
        }
    }
}
