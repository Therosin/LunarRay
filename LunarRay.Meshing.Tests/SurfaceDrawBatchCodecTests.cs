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
        Assert.ThrowsExactly<InvalidDataException>(() => SurfaceDrawBatchCodec.Deserialize(new byte[(64 * 1024 * 1024) + 1]));
    }

    [TestMethod]
    public void RoundTripsFiniteGeometryThroughPublicSerializer()
    {
        var input = new SurfaceDrawBatch(Material, Vertices, [0, 1, 2],
            BlendMaterials: [null, Material, Material with { ResourceId = null, EffectId = null }],
            BlendWeights: [0f, .5f, 1f]);
        byte[] bytes = SurfaceDrawBatchCodec.Serialize([input]);
        var decodedAll = SurfaceDrawBatchCodec.Deserialize(bytes);
        Assert.HasCount(1, decodedAll);
        var decoded = decodedAll[0];
        Assert.AreEqual(input.Material, decoded.Material);
        CollectionAssert.AreEqual(input.Vertices, decoded.Vertices);
        CollectionAssert.AreEqual(input.BlendWeights!, decoded.BlendWeights!);
        CollectionAssert.AreEqual(input.BlendMaterials!, decoded.BlendMaterials!);
    }

    [TestMethod]
    public void RejectsNonFiniteGeometryEvenWithValidChecksum()
    {
        var vertices = new[]
        {
            new SurfaceVertex(new Vector3(1234.5f, -678.25f, 9.75f), Vector3.UnitY, new Vector2(.1234f, .5678f)),
        };
        byte[] bytes = SurfaceDrawBatchCodec.Serialize([new SurfaceDrawBatch(Material, vertices, [])]);
        Assert.ThrowsExactly<InvalidDataException>(() =>
            SurfaceDrawBatchCodec.Deserialize(ReplaceFloat(bytes, 1234.5f, float.NaN)));
        Assert.ThrowsExactly<InvalidDataException>(() =>
            SurfaceDrawBatchCodec.Deserialize(ReplaceFloat(bytes, .5678f, float.PositiveInfinity)));
    }

    [TestMethod]
    public void RejectsNonFiniteAndNegativeGeometryOnWrite()
    {
        Assert.ThrowsExactly<InvalidDataException>(() => SurfaceDrawBatchCodec.Serialize(
            [new SurfaceDrawBatch(Material,
                [new SurfaceVertex(new Vector3(float.NaN, 0, 0), Vector3.UnitY, Vector2.Zero)], [])]));
        Assert.ThrowsExactly<InvalidDataException>(() => SurfaceDrawBatchCodec.Serialize(
            [new SurfaceDrawBatch(Material, [new SurfaceVertex(Vector3.Zero, Vector3.UnitY, new Vector2(0, float.PositiveInfinity))], [])]));
        Assert.ThrowsExactly<InvalidDataException>(() => SurfaceDrawBatchCodec.Serialize(
            [new SurfaceDrawBatch(Material, Vertices, [0, 1, 2], BlendWeights: [0f, float.NegativeInfinity, 0f])]));
        Assert.ThrowsExactly<InvalidDataException>(() => SurfaceDrawBatchCodec.SerializeProduct(
            new SurfaceBatchProduct([], [new FoliageRegion("grass", -1f, [])], default)));
    }

    [TestMethod]
    public void RejectsMaterialsWithoutPrimaryBaseIdentifier()
    {
        foreach (string? baseId in new[] { null, "", "  " })
            Assert.ThrowsExactly<InvalidDataException>(() => SurfaceDrawBatchCodec.Serialize(
                [new SurfaceDrawBatch(Material with { BaseId = baseId! }, Vertices, [0, 1, 2])]));
        Assert.ThrowsExactly<InvalidDataException>(() => SurfaceDrawBatchCodec.Serialize(
            [new SurfaceDrawBatch(Material, Vertices, [0, 1, 2],
                BlendMaterials: [null, Material with { BaseId = "" }, Material], BlendWeights: [0f, 0f, 0f])]));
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

    /// <summary>Rewrites one float inside a valid payload and refreshes the trailing checksum.</summary>
    private static byte[] ReplaceFloat(byte[] bytes, float original, float replacement)
    {
        int payloadLength = bytes.Length - 32;
        byte[] pattern = BitConverter.GetBytes(original);
        int index = bytes.AsSpan(0, payloadLength).IndexOf(pattern);
        Assert.IsTrue(index >= 0, "Expected the original geometry value in the payload.");
        Assert.AreEqual(-1, bytes.AsSpan(index + 1, payloadLength - index - 1).IndexOf(pattern),
            "The test value must occur exactly once so the corrupted byte offset is deterministic.");
        byte[] result = (byte[])bytes.Clone();
        BitConverter.GetBytes(replacement).CopyTo(result, index);
        SHA256.HashData(result.AsSpan(0, payloadLength), result.AsSpan(payloadLength));
        return result;
    }
}
