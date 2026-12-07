using LunarRay.Assets;
using LunarRay.Core.World;
using LunarRay.FileSystem;
using LunarRay.Lua;

namespace LunarRay.Tests;

[TestClass]
public sealed class TemplateAssetCatalogTests
{
    [TestMethod]
    public void BundledTemplates_LoadGridsAndSnakeCaseSettings()
    {
        var previous = LuaFSBinder.GetMountedVFS("assets");
        try
        {
            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", TestPaths.FindAssetsPath()));
            var files = AssetLoader.List("World/Templates")
                .Where(f => f.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            Assert.AreEqual(16, files.Length);
            var catalog = TemplateAssetCatalog.LoadFromAssetsVfs();
            Assert.AreEqual(files.Length, catalog.Templates.Count);
            Assert.IsTrue(catalog.Templates.All(t => t.Symbols.Length == t.Size * t.Size));
            Assert.IsTrue(catalog.ByName["Archipelago Chain"].ForceOceanGeneration);
            var density = catalog.ByName["Highland Strip"].Overrides.Single();
            Assert.AreEqual(0.1f, density.MinDensity!.Value, 0.001f);
            Assert.AreEqual(0.3f, density.MaxDensity!.Value, 0.001f);
            var alpine = catalog.ByName["Alpine Range"];
            Assert.AreEqual(1.35f, alpine.Caves.SeedWeight, 0.001f);
            Assert.IsTrue(alpine.Caves.PreferSurfaceOpening);
            var marsh = catalog.ByName["Marsh Islands"];
            Assert.IsFalse(marsh.Caves.AllowSeeds);
            Assert.IsTrue(marsh.Caves.SuppressCaves);
        }
        finally
        {
            if (previous is null) LuaFSBinder.UnmountVFS("assets");
            else LuaFSBinder.MountVFS(previous);
        }
    }
}
