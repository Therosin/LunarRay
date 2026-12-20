using MoonSharp.Interpreter;

namespace LunarRay.Tests;

[TestClass]
public sealed class CompositeMaterialLuaTests
{
    [TestMethod]
    public void BuildCatalogUsesLiveBrushesAndPreservesAuthoredItems()
    {
        var script = new Script();
        script.DoString("""
            palette = {
                { label = 'stone', block = 'stone', name = 'Stone', icon = 'stone.png' },
                { label = 'stone+copper', block = 'stone', resource = 'copper' }
            }
            revision = 1
            Brushes = { GetAll = function() return palette end, GetRevision = function() return revision end }
            """);
        string catalogPath = Path.Combine(AppContext.BaseDirectory, "Catalog.lua");
        if (!File.Exists(catalogPath))
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "package", "Scripts")))
                directory = directory.Parent;
            Assert.IsNotNull(directory);
            catalogPath = Path.Combine(directory.FullName, "package", "Scripts", "Core", "Build", "Catalog.lua");
        }
        script.Globals.Set("Catalog", script.DoString(File.ReadAllText(catalogPath)));
        script.DoString("""
            Catalog.RegisterDefaultPack()
            assert(Catalog.Get('grid_stone').icon == 'stone.png')
            assert(Catalog.Get('grid_micro_stone').brush == 'stone')
            assert(Catalog.Get('grid_copper').brush == 'stone+copper')
            assert(Catalog.Get('grid_wood') == nil)
            Catalog.Register { id = 'grid_stone', name = 'Authored stone', kind = 'grid_block', brush = 'stone' }
            palette = { { label = 'glass', block = 'glass' }, { label = 'stone+iron', block = 'stone' } }
            revision = 2
            assert(Catalog.Get('grid_glass').brush == 'glass')
            assert(Catalog.Get('grid_stone').name == 'Authored stone')
            assert(Catalog.Get('grid_iron') == nil)
            assert(Catalog.Get('grid_stone~2biron').brush == 'stone+iron')
            assert(Catalog.Get('grid_copper') == nil)
            assert(Catalog.Get('grid_micro_stone') == nil)
            """);
    }
}
