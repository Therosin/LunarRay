using System.Numerics;
using LunarRay.Core.World.Streaming;

namespace LunarRay.Tests;

[TestClass]
public sealed class StreamingTypesTests
{
    [TestMethod]
    public void FromWorldPosition_UsesFloorForNegativeCoordinates()
    {
        var coord = OctreeChunkCoord.FromWorldPosition(new Vector3(-0.01f, -8.1f, 7.99f), chunkWorldSize: 8f);

        Assert.AreEqual(-1, coord.X);
        Assert.AreEqual(-2, coord.Y);
        Assert.AreEqual(0, coord.Z);
    }

    [TestMethod]
    public void ToWorldOrigin_ConvertsBackToChunkStart()
    {
        var coord = new OctreeChunkCoord(2, -1, 3);
        var origin = coord.ToWorldOrigin(16f);

        Assert.AreEqual(new Vector3(32f, -16f, 48f), origin);
    }

    [TestMethod]
    public void FromWorldPosition_InvalidSize_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => OctreeChunkCoord.FromWorldPosition(Vector3.Zero, 0f));
    }
}
