using System.Numerics;
using LunarRay.Core.Mesher;
using LunarRay.Core.Persistence;
using LunarRay.Core.Renderer;

namespace LunarRay.Meshing.Tests;

[TestClass]
public sealed class FoliagePersistenceTests
{
    [TestMethod]
    public void KeyTracksSeedDensityScatterAndContours()
    {
        var region = new FoliageRegion("grass", 0.5f, [new Vector3[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitZ }]);
        string Key(FoliageRegion r, int seed = 1, int density = 20, string scatter = "a")
            => FoliagePersistentIdentity.BuildKey([r], Vector3.Zero, density, seed, scatter);
        string baseline = Key(region);
        Assert.AreNotEqual(baseline, Key(region, seed: 2));
        Assert.AreNotEqual(baseline, Key(region, density: 21));
        Assert.AreNotEqual(baseline, Key(region, scatter: "b"));
        Assert.AreNotEqual(baseline, Key(region with { Density = 0.6f }));
        Assert.AreNotEqual(baseline, Key(region with { WorldContours = [new Vector3[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY }] }));
    }

    [TestMethod]
    public void CodecRoundTripsAndRejectsCorruptionAndNonFiniteGeometry()
    {
        var mesh = new FoliageMeshData();
        mesh.Vertices.Add(Vector3.One);
        mesh.Normals.Add(Vector3.UnitY);
        mesh.UVs.Add(Vector2.Zero);
        mesh.Indices.AddRange([0, 0, 0]);
        var bytes = FoliageMeshDataCodec.Serialize(new Dictionary<string, FoliageMeshData> { ["grass"] = mesh });
        var copy = FoliageMeshDataCodec.Deserialize(bytes)["grass"];
        CollectionAssert.AreEqual(mesh.Vertices, copy.Vertices);
        CollectionAssert.AreEqual(mesh.Normals, copy.Normals);
        CollectionAssert.AreEqual(mesh.UVs, copy.UVs);
        CollectionAssert.AreEqual(mesh.Indices, copy.Indices);
        bytes[0] ^= 1;
        Assert.ThrowsExactly<InvalidDataException>(() => FoliageMeshDataCodec.Deserialize(bytes));
        mesh.Vertices[0] = new Vector3(float.NaN, 0, 0);
        Assert.ThrowsExactly<InvalidDataException>(() => FoliageMeshDataCodec.Serialize(new Dictionary<string, FoliageMeshData> { ["grass"] = mesh }));
    }
}
