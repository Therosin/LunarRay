using LunarRay.Core.Materials;
using MoonSharp.Interpreter;

namespace LunarRay.Tests;

[TestClass]
public sealed class CompositeMaterialLuaTests
{
    [TestMethod]
    public void LuaCreatesCopiesAndClearsCompositeChannels()
    {
        var script = new Script();
        CompositeMaterialLuaBindings.Install(script.Globals,
#if HEADLESS_MESHER_TESTS
            LayeredMaterialKey.Compose
#else
            LunarRay.Core.Renderer.LayeredTextureCompositor.ComposeKey
#endif
        );
        script.DoString("""
            local base = Materials.Create {
                albedo = 'stone.png', normal = 'stone_n.png', specular = 'stone_s.png',
                tint = { r = 110 }, opacity = 'cutout'
            }
            local active = base:WithChannel('emissive', 'lamp.png'):WithTint(255, 225, 100):WithOpacity('translucent')
            local stripped = base:WithChannel('normal', nil)
            assert(base.Opacity == 'cutout' and base.Red == 110 and base.Emissive == nil)
            assert(active.Albedo == base.Albedo and active.Emissive == 'lamp.png')
            assert(active.Opacity == 'translucent' and active.Blue == 100 and active.Alpha == 255)
            assert(stripped.Normal == nil and stripped.Specular == 'stone_s.png' and base.Normal == 'stone_n.png')
            assert(not pcall(function() Materials.Create { normal = 'orphan.png' } end))
            assert(not pcall(function() base:WithChannel('albedo', nil) end))
            assert(not pcall(function() Materials.Create { albedo = 'a.png', tint = { a = 256 } } end))
            assert(Materials.LayeredKey({ block = 'stone', resource = 'copper', cover = 'grass' }, 'right')
                == 'layer:b=stone;r=copper;c=grass;e=;f=sides')
            """);
    }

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
