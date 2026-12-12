using System.Numerics;
using LunarRay.Core.Materials;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;

namespace LunarRay.Settings.Tests;

[TestClass]
[DoNotParallelize]
public sealed class SurfaceContentBiomeTests
{
    [TestMethod]
    public void OrganicBlendUsesCapturedLayersAndWorldScale()
    {
        int height = OctreeBiomeTerrainGenerator.WorldHeight;
        float sea = OctreeBiomeTerrainGenerator.SeaLevel;
        try
        {
            OctreeBiomeTerrainGenerator.ConfigureWorldScale(256, 20f);
            var catalog = new Dictionary<string, BiomeAssetDefinition>(StringComparer.OrdinalIgnoreCase)
            {
                ["A"] = new() { Name = "A", RelativeToSeaLevel = true,
                    SurfaceLayers = [new() { Block = "stone", MinHeight = 1, MaxHeight = 20 }] },
                ["B"] = new() { Name = "B", RelativeToSeaLevel = true,
                    SurfaceLayers = [new() { Block = "sand", MinHeight = 1, MaxHeight = 20 }] },
            };
            var provider = new OrganicBiomeProvider(["A", "B"], seed: 7);
            var context = SurfaceContentContext.Capture(null, provider, catalog, 123);
            Vector3 position = default;
            LunarRay.Core.Mesher.BiomeSurfaceBlend? captured = null;
            for (int x = -500; x <= 500 && captured is null; x += 10)
                for (int z = -500; z <= 500 && captured is null; z += 10)
                {
                    position = new Vector3(x, 25, z);
                    captured = context.Content.SampleBiome(position);
                }
            Assert.IsNotNull(captured, "The test must exercise a blended biome sample.");
            var original = OctreeBiomeTerrainGenerator.SampleSecondaryBiomeSurface(
                provider, catalog, position.X, position.Y, position.Z, 0, 123);
            Assert.AreEqual(original.BlendWeight, captured.Value.Weight);
            Assert.AreEqual(original.SecondaryTopMaterialKey, LayeredMaterialKey.Compose(captured.Value.Secondary));

            catalog["A"].SurfaceLayers[0] = new() { Block = "different" };
            catalog["B"].SurfaceLayers[0] = new() { Block = "different" };
            OctreeBiomeTerrainGenerator.ConfigureWorldScale(128, 70f);
            Assert.IsFalse(context.IsCurrent());
            Assert.AreEqual(captured, context.Content.SampleBiome(position));
        }
        finally
        {
            // Restore the exact captured scale. ConfigureWorldScale clamps to [128,512], which would
            // leave the default 64 changed; assign directly and drop macro caches built under the
            // temporary scale so global state is unchanged.
            OctreeBiomeTerrainGenerator.WorldHeight = height;
            OctreeBiomeTerrainGenerator.SeaLevel = sea;
            BiomeMacroWorld.ClearCache();
            CaveMacroWorld.ClearCache();
        }
    }
}
