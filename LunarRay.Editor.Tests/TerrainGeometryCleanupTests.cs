using System.Reflection;
using LunarRay.Core.World;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class TerrainGeometryCleanupTests
{
    [TestMethod]
    public void CleanupMatchesLargerWindowAcrossSharedEdgesAndFourChunkCorners()
    {
        foreach (float quantum in new[] { 0.5f, 1f, 2f, 2.5f, 3.3f, 4f })
        {
            var reference = Column(-16, -16, 32, Height, quantum);
            foreach (int oz in new[] { -8, 0, 8 })
            foreach (int ox in new[] { -8, 0, 8 })
            {
                var tile = Column(ox, oz, 8, Height, quantum);
                for (int z = 0; z <= 8; z++)
                for (int x = 0; x <= 8; x++)
                    Assert.AreEqual(reference[((oz + z + 16) * 33) + ox + x + 16], tile[(z * 9) + x],
                        $"Q{quantum}: ({ox + x}, {oz + z}) in tile ({ox}, {oz})");
            }
        }

        static float Height(float x, float z)
        {
            unchecked
            {
                uint hash = (uint)((int)x * 374761393) ^ (uint)((int)z * 668265263);
                hash = (hash ^ (hash >> 13)) * 1274126177u;
                return 20 + ((hash >> 16) & 3);
            }
        }
    }

    [TestMethod]
    public void PlanarFitCannotAccumulateMoreThanCleanupTolerance()
    {
        static float Height(float x, float z) => x == 12 ? 9.5f : x == 13 ? 11 : 10;
        var heights = Column(0, 0, 16, Height, 0.5f);
        const float tolerance = 0.35f + (0.65f * 0.5f);
        for (int z = 0; z <= 16; z++)
        for (int x = 0; x <= 16; x++)
            Assert.IsTrue(MathF.Abs(heights[(z * 17) + x] - Height(x, z)) <= tolerance,
                $"Cleanup exceeded total tolerance at ({x}, {z}).");
        Assert.AreEqual(9.5f, heights[(8 * 17) + 12],
            "An out-of-tolerance planar candidate must preserve the original, not an earlier cleanup result.");
    }

    [TestMethod]
    public void CleanupPreservesExactCoarseSlopes()
    {
        static float Height(float x, float z) => 20 + x + z;
        var heights = Column(-8, -8, 16, Height, 2);
        for (int z = 0; z <= 16; z++)
        for (int x = 0; x <= 16; x++)
            Assert.AreEqual(Height(x - 8, z - 8), heights[(z * 17) + x],
                $"An exact coarse-grid plane must not be stepped at ({x - 8}, {z - 8}).");
    }

    [TestMethod]
    public void DisabledAndZeroStrengthCleanupPreserveSampledHeights()
    {
        static float Height(float x, float z) => x == 4 && z == 4 ? 21 : 20;
        var disabled = Column(0, 0, 8, Height, 1, enabled: false);
        var zero = Column(0, 0, 8, Height, 1, strength: 0);
        for (int z = 0; z <= 8; z++)
        for (int x = 0; x <= 8; x++)
        {
            Assert.AreEqual(Height(x, z), disabled[(z * 9) + x]);
            Assert.AreEqual(disabled[(z * 9) + x], zero[(z * 9) + x]);
        }
    }

    // The generator's test sampler and column cache are internal to the application. Reflection
    // keeps this focused regression independent of rendering and avoids widening production APIs.
    private static float[] Column(int x, int z, int size, Func<float, float, float> sampler,
        float quantum, bool enabled = true, float strength = 1)
    {
        var type = typeof(OctreeBiomeTerrainGenerator).GetNestedType("ColumnSampleCache", BindingFlags.NonPublic)!;
        var column = Activator.CreateInstance(type,
            [x, z, size, 42, NoOpBiomeProvider.Instance,
                new Dictionary<string, BiomeAssetDefinition> { ["Plains"] = new() },
                new TemplateCatalog(), null, sampler, quantum, enabled, strength])!;
        return (float[])type.GetField("CornerHeights")!.GetValue(column)!;
    }
}
