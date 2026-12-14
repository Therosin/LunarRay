using System.Numerics;
using LunarRay.Core;
using LunarRay.Core.Access;
using LunarRay.Core.Entities;
using LunarRay.Core.Materials;
using LunarRay.Core.Renderer;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.FileSystem;
using LunarRay.Lua;

namespace LunarRay.Editor.Tests;

[TestClass, DoNotParallelize]
public sealed class AtlasArtTests
{
    [TestMethod]
    public void AtlasOverridePreservesCornersAndRepeatSpan()
    {
        var ov = new SurfaceTextureOverride("outpost.png#0,1@2x2");
        var (u, v, right, bottom) = TextureAtlasRef.Parse(ov.Texture).ComputeUvRect(1024, 1024);
        Vector2 Map(float x, float y) => EntityNode.TransformFaceUv(x, y, ov, u, v, right, bottom, true);
        Assert.AreEqual(new Vector2(u, v), Map(0, 0));
        Assert.AreEqual(new Vector2(right, v), Map(1, 0));
        Assert.AreEqual(new Vector2(u, bottom), Map(0, 1));
        Assert.AreEqual(new Vector2(right, bottom), Map(1, 1));
        ov = ov with { ScaleU = 2 };
        Assert.AreEqual(2 * (right - u), Map(1, 0).X - Map(0, 0).X, 0.00001f);
    }

    private static WorldContentRegistry Load(LuaState? lua = null)
    {
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", TestLua.AssetsRoot));
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", TestLua.ScriptsRoot));
        return WorldContentRegistry.LoadFromAssetsVfs(lua);
    }

    [TestMethod]
    public void RestoreUpdatesOnlyDefaultFaces()
    {
        LuaMainThread.MarkMainThread();
        using var lua = new LuaState();
        var manager = new EntityManager(Load(lua), new AccessManager(), lua: lua);
        manager.BindLua(lua);
        var chest = manager.Spawn("treasure_chest", Vector3.Zero);
        Assert.AreEqual("Textures/Atlas/LunarRay/outpost.png#0,1@2x2", chest.SurfaceOverrides!["front"].Texture);
        chest.StateTable!["opened"] = true;
        chest.SetSurfaceOverride("front", new("Textures/Objects/default_chest_front.png"));
        var painted = new SurfaceTextureOverride("Textures/Objects/default_chest_top.png", ScaleU: 2);
        chest.SetSurfaceOverride("top", painted);
        manager.InvokeOnLoad(chest);
        Assert.AreEqual("Textures/Atlas/LunarRay/outpost.png#0,1@2x2", chest.SurfaceOverrides["front"].Texture);
        Assert.AreEqual(painted, chest.SurfaceOverrides["top"]);
        Assert.AreEqual(true, chest.StateTable["opened"]);
        var scout = manager.Spawn("scout_npc", Vector3.Zero);
        scout.ClearSurfaceOverride();
        scout.SetSurfaceOverride("left", new("custom.png"));
        manager.InvokeOnLoad(scout);
        Assert.AreEqual("custom.png", scout.SurfaceOverrides!["left"].Texture);
        Assert.AreEqual("Textures/Atlas/LunarRay/scout.png#1,0@2x2", scout.SurfaceOverrides["back"].Texture);
    }

    [TestMethod]
    public void TerrainChannelsStayBoundedAndLeavesKeepCutouts()
    {
        var registry = Load();
        using var c = new LayeredTextureCompositor();
        foreach (var id in registry.Blocks.Keys)
        foreach (var face in new[] { OctreeFace.Top, OctreeFace.Front })
        {
            var key = LayeredTextureCompositor.ComposeKey(id, null, null, null, face);
            int size = TerrainTextureAtlas.TileSize;
            Assert.IsTrue(c.TryComposeTileRgba32(key, registry, size, out var rgba), key);
            Assert.IsTrue(c.TryComposeTileChannelRgba32(key, registry, MaterialTextureChannel.Normal, size, out var normal), key);
            Assert.AreEqual(rgba.Length, normal.Length);
            if (id is "leaves" or "pine_leaves" or "acacia_leaves")
            {
                double gap = Enumerable.Range(0, size * size).Count(i => rgba[4*i+3] < 115) / (double)(size * size);
                Assert.IsTrue(gap is > 0.18 and < 0.5, $"{id} gaps {gap:P1}");
            }
            Assert.IsTrue(c.SourceBytes <= LayeredTextureCompositor.SourceBudget);
        }
    }
}
