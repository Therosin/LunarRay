using LunarRay.Core.World;

namespace LunarRay.Tests;

[TestClass]
public sealed class BiomeProviderTests
{
    [TestMethod]
    public void RegionGridBiomeProvider_IsDeterministic()
    {
        var provider = new RegionGridBiomeProvider(
            ["Plains", "Highlands", "Islands"],
            regionSize: 128,
            seed: 1337);

        string a = provider.GetBiomeAt(123.45f, -56.78f);
        string b = provider.GetBiomeAt(123.45f, -56.78f);

        Assert.AreEqual(a, b);
    }

    [TestMethod]
    public void RegionGridBiomeProvider_UsesHardRegionBoundaries()
    {
        var provider = new RegionGridBiomeProvider(
            ["Plains", "Highlands", "Islands"],
            regionSize: 64,
            seed: 42);

        string leftEdge = provider.GetBiomeAt(63f, 10f);
        string leftInterior = provider.GetBiomeAt(1f, 10f);
        string rightEdge = provider.GetBiomeAt(64f, 10f);

        Assert.AreEqual(leftInterior, leftEdge, "Points inside the same biome region should match.");
        Assert.AreNotEqual(string.Empty, rightEdge);
    }
}
