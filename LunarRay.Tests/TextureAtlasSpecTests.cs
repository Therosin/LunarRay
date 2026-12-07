using LunarRay.Assets;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.FileSystem;

namespace LunarRay.Tests;

[TestClass]
public sealed class TextureAtlasSpecTests
{
    [TestMethod]
    public void YamlDefinitions_SupportAtlasSpecsOnAllFacesAndLayers()
    {
        string tempAssets = Path.Combine(Path.GetTempPath(), $"lunarray_atlas_yaml_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempAssets, "Blocks"));
        Directory.CreateDirectory(Path.Combine(tempAssets, "Resources"));
        Directory.CreateDirectory(Path.Combine(tempAssets, "Covers"));
        Directory.CreateDirectory(Path.Combine(tempAssets, "Effects"));
        Directory.CreateDirectory(Path.Combine(tempAssets, "Prefabs"));

        try
        {
            File.WriteAllText(Path.Combine(tempAssets, "Blocks", "acacia_wood.yml"), """
                id: acacia_wood
                name: Acacia Timber
                baseMaterial: wood
                opacity: opaque
                collision: solid
                textures:
                  top:
                    texture: Textures/Blocks/SM0201/t000.png
                    atlasCols: 16
                    atlasRows: 16
                    tile: [1, 4]
                  bottom:
                    atlas: Textures/Blocks/SM0201/t000.png
                    tile: [0, 4]
                  sides: Textures/Blocks/default_acacia_tree.png
                """);

            File.WriteAllText(Path.Combine(tempAssets, "Resources", "gold_ore.yml"), """
                id: gold_ore
                name: Gold Vein
                overlay:
                  all:
                    texture: Textures/Blocks/DirtySpaceRedux/64/t001.png
                    atlasCols: 16
                    atlasRows: 16
                    tile: [5, 11]
                """);

            File.WriteAllText(Path.Combine(tempAssets, "Covers", "meadow_turf.yml"), """
                id: meadow_turf
                name: Meadow Turf
                overlay:
                  top:
                    texture: Textures/Blocks/SM0201/t000.png
                    atlasCols: 8
                    atlasRows: 8
                    tile: [2, 3]
                  sides: Textures/Covers/meadow_side.png
                foliage:
                  - texture:
                      texture: Textures/Foliage/plants_sheet.png
                      atlasCols: 4
                      atlasRows: 2
                      tile: [3, 1]
                    weight: 2.0
                  - texture: Textures/Foliage/tall_grass.png
                    atlasCols: 4
                    atlasRows: 4
                    tile: [1, 2]
                    weight: 1.0
                """);

            File.WriteAllText(Path.Combine(tempAssets, "Effects", "scorched.yml"), """
                id: scorched
                name: Scorched
                overlay:
                  all: Textures/Effects/decals.png#3,7@16x16
                """);

            File.WriteAllText(Path.Combine(tempAssets, "Prefabs", "nested_lamp.yml"), """
                id: nested_lamp
                name: Nested Lamp
                kind: entity
                visual:
                  shape: box
                  emissiveTexture: Textures/Atlases/glow.png
                  texture:
                    texture: Textures/Blocks/SM0201/t000.png
                    atlasCols: 16
                    atlasRows: 16
                    tile: [1, 4]
                  activeTexture:
                    texture: Textures/Blocks/SM0201/t000.png
                    atlasCols: 16
                    atlasRows: 16
                    tile: [0, 4]
                """);

            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", tempAssets));
            var registry = WorldContentRegistry.LoadFromAssetsVfs();

            Assert.IsTrue(registry.TryGetBlock("acacia_wood", out var block));
            Assert.AreEqual("Textures/Blocks/SM0201/t000.png#1,4@16x16", block.ResolveBaseTexture(OctreeFace.Top));
            Assert.AreEqual("Textures/Blocks/SM0201/t000.png#0,4@16x16", block.ResolveBaseTexture(OctreeFace.Bottom));
            Assert.AreEqual("Textures/Blocks/default_acacia_tree.png", block.ResolveBaseTexture(OctreeFace.Front));

            Assert.IsTrue(registry.TryGetResource("gold_ore", out var resource));
            Assert.AreEqual("Textures/Blocks/DirtySpaceRedux/64/t001.png#5,11@16x16", resource.ResolveOverlayTexture(OctreeFace.Front));

            Assert.IsTrue(registry.TryGetCover("meadow_turf", out var cover));
            Assert.AreEqual("Textures/Blocks/SM0201/t000.png#2,3@8x8", cover.ResolveOverlayTexture(OctreeFace.Top));
            Assert.AreEqual("Textures/Covers/meadow_side.png", cover.ResolveOverlayTexture(OctreeFace.Right));
            Assert.AreEqual(2, cover.Foliage.Count);
            Assert.AreEqual("Textures/Foliage/plants_sheet.png#3,1@4x2", cover.Foliage[0].ResolveTexture());
            Assert.AreEqual("Textures/Foliage/tall_grass.png#1,2@4x4", cover.Foliage[1].ResolveTexture());

            Assert.IsTrue(registry.TryGetEffect("scorched", out var effect));
            Assert.AreEqual("Textures/Effects/decals.png#3,7@16x16", effect.ResolveOverlayTexture(OctreeFace.Top));

            Assert.IsTrue(registry.TryGetPrefab("nested_lamp", out var prefab));
            Assert.IsNotNull(prefab.Visual);
            Assert.AreEqual("Textures/Atlases/glow.png", prefab.Visual.EmissiveTexture);
            Assert.AreEqual("Textures/Blocks/SM0201/t000.png#1,4@16x16", prefab.Visual.ResolveTextureSpec());
            Assert.AreEqual("Textures/Blocks/SM0201/t000.png#0,4@16x16", prefab.Visual.ResolveActiveTextureSpec());
        }
        finally
        {
            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", TestPaths.FindAssetsPath()));
            if (Directory.Exists(tempAssets))
                Directory.Delete(tempAssets, recursive: true);
        }
    }
}
