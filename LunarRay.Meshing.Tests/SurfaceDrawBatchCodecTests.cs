using System.Numerics;
using System.Security.Cryptography;
using LunarRay.Core.Mesher;
using LunarRay.Core.Renderer;
using LunarRay.Core.World;

namespace LunarRay.Meshing.Tests;

[TestClass]
public sealed class SurfaceDrawBatchCodecTests
{
    private static readonly SurfaceMaterial Material = new("雪", "", null, "glow", OctreeFace.Back,
        SurfaceOpacity.Cutout, SurfaceFeather.Medium, true);
    private static readonly SurfaceVertex[] Vertices =
    [
        new(new Vector3(1, 2, 3), Vector3.UnitY, new Vector2(.25f, .5f)),
        new(new Vector3(-2, 4, 7), -Vector3.UnitY, Vector2.One),
        new(Vector3.Zero, Vector3.UnitX, Vector2.Zero),
    ];

    [TestMethod]
    public void RoundTripsBatchesAndPublicationMetadata()
    {
        var second = Material with { BaseId = "secondary", Face = OctreeFace.Top };
        var input = new SurfaceBatchProduct(
        [
            new SurfaceDrawBatch(Material, Vertices, [2, 0, 1], MaterialKey: "key",
                BlendMaterials: [null, second, Material], BlendWeights: [0f, .3f, .7f]),
            new SurfaceDrawBatch(second, [], [], MaterialKey: null),
        ],
        [
            new FoliageRegion("grass", .75f,
                [new[] { Vector3.Zero, Vector3.One, Vector3.UnitX }, new[] { Vector3.UnitZ }]),
        ], new SurfaceBuildStats(42, 13, 8, 123456));

        var decoded = SurfaceDrawBatchCodec.DeserializeProduct(SurfaceDrawBatchCodec.SerializeProduct(input));
        Assert.AreEqual(input.Stats, decoded.Stats);
        Assert.HasCount(2, decoded.Batches);
        for (int i = 0; i < input.Batches.Length; i++)
        {
            var expected = input.Batches[i];
            var actual = decoded.Batches[i];
            Assert.AreEqual(expected.Material, actual.Material);
            Assert.AreEqual(expected.MaterialKey, actual.MaterialKey);
            CollectionAssert.AreEqual(expected.Vertices, actual.Vertices);
            CollectionAssert.AreEqual(expected.Indices, actual.Indices);
            if (expected.BlendMaterials is not null) CollectionAssert.AreEqual(expected.BlendMaterials, actual.BlendMaterials!);
            else Assert.IsNull(actual.BlendMaterials);
            if (expected.BlendWeights is not null) CollectionAssert.AreEqual(expected.BlendWeights, actual.BlendWeights!);
            else Assert.IsNull(actual.BlendWeights);
            Assert.AreEqual(-1, actual.AtlasPage);
            Assert.IsNull(actual.AtlasMetadata);
            Assert.IsNull(actual.VertexColors);
        }
        Assert.HasCount(1, decoded.Foliage);
        Assert.AreEqual(input.Foliage[0].CoverId, decoded.Foliage[0].CoverId);
        Assert.AreEqual(input.Foliage[0].Density, decoded.Foliage[0].Density);
        Assert.AreEqual(2, decoded.Foliage[0].WorldContours.Count);
        for (int i = 0; i < 2; i++)
            CollectionAssert.AreEqual(input.Foliage[0].WorldContours[i].ToArray(), decoded.Foliage[0].WorldContours[i].ToArray());
    }

    [TestMethod]
    public void RejectsCorruptionTruncationAndForgedCounts()
    {
        byte[] bytes = SurfaceDrawBatchCodec.Serialize([new SurfaceDrawBatch(Material, Vertices, [0, 1, 2])]);
        byte[] corrupt = (byte[])bytes.Clone();
        corrupt[15] ^= 1;
        Assert.ThrowsExactly<InvalidDataException>(() => SurfaceDrawBatchCodec.Deserialize(corrupt));
        Assert.ThrowsExactly<InvalidDataException>(() => SurfaceDrawBatchCodec.Deserialize(bytes.AsSpan(0, bytes.Length - 1)));
        // Rewrite the batch count and recompute the checksum, simulating a malicious producer.
        byte[] forged = (byte[])bytes.Clone();
        BitConverter.GetBytes(int.MaxValue).CopyTo(forged, 8);
        SHA256.HashData(forged.AsSpan(0, forged.Length - 32), forged.AsSpan(forged.Length - 32));
        Assert.ThrowsExactly<InvalidDataException>(() => SurfaceDrawBatchCodec.Deserialize(forged));
        byte[] version = (byte[])bytes.Clone();
        version[4] = 2;
        SHA256.HashData(version.AsSpan(0, version.Length - 32), version.AsSpan(version.Length - 32));
        Assert.ThrowsExactly<InvalidDataException>(() => SurfaceDrawBatchCodec.Deserialize(version));
        var truncatedPayload = new byte[12 + 32];
        bytes.AsSpan(0, 12).CopyTo(truncatedPayload);
        SHA256.HashData(truncatedPayload.AsSpan(0, 12), truncatedPayload.AsSpan(12));
        Assert.ThrowsExactly<InvalidDataException>(() => SurfaceDrawBatchCodec.Deserialize(truncatedPayload));
        Assert.ThrowsExactly<InvalidDataException>(() => SurfaceDrawBatchCodec.Deserialize(new byte[64 * 1024 * 1024 + 1]));
    }

    [TestMethod]
    public void RejectsInvalidGeometryAndAtlasProducts()
    {
        Assert.ThrowsExactly<InvalidDataException>(() => SurfaceDrawBatchCodec.Serialize(
            [new SurfaceDrawBatch(Material, Vertices, [0, 1, 3])]));
        Assert.ThrowsExactly<InvalidDataException>(() => SurfaceDrawBatchCodec.Serialize(
            [new SurfaceDrawBatch(Material, Vertices, [0, 1])]));
        Assert.ThrowsExactly<InvalidDataException>(() => SurfaceDrawBatchCodec.Serialize(
            [new SurfaceDrawBatch(Material, Vertices, [0, 1, 2], AtlasPage: 0)]));
        Assert.ThrowsExactly<InvalidDataException>(() => SurfaceDrawBatchCodec.Serialize(
            [new SurfaceDrawBatch(Material, Vertices, [0, 1, 2], BlendWeights: [1f])]));
    }
}
