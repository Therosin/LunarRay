using System.Numerics;
using LunarRay.Core.Access;
using LunarRay.Core.Entities;
using LunarRay.Core.Materials;
using LunarRay.Core.World.Content;
using LunarRay.Lua;
using Raylib_cs;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class CompositeMaterialLuaTests
{
    [TestMethod]
    public void LuaCreatesCopiesAndClearsCompositeChannels()
    {
        LuaMainThread.MarkMainThread();
        using var lua = new LuaState();
        lua.Global.DoString("Materials = { custom = true }; original = Materials");
        CompositeMaterialLuaBindings.BindLua(lua);
        CompositeMaterialLuaBindings.BindLua(lua);
        lua.GetNamespace("material_consumer").DoString("""
            assert(Materials == original and Materials.custom)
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
    public void MaterialOptionsKeepDefaultsValidationAndFaceAliases()
    {
        LuaMainThread.MarkMainThread();
        using var lua = new LuaState();
        CompositeMaterialLuaBindings.BindLua(lua);
        lua.Global.DoString("""
            local mat = Materials.Create { albedo = ' a ', normal = ' ', tint = { b = 0 } }
            assert(mat.Albedo == 'a' and mat.Normal == nil and mat.Opacity == 'opaque')
            assert(mat.Red == 255 and mat.Green == 255 and mat.Blue == 0 and mat.Alpha == 255)
            assert(mat:WithOpacity(' CUTOUT ').Opacity == 'cutout')
            assert(not pcall(function() Materials.Create() end))
            assert(not pcall(function() Materials.Create { albedo = 'a', tint = {r = 1.5} } end))
            assert(not pcall(function() Materials.Create { albedo = 'a', normal = 1 } end))
            assert(not pcall(function() Materials.LayeredKey({}) end))
            assert(not pcall(function() Materials.LayeredKey({block='stone'}, 'invalid') end))
            local layers = {block=' stone ', effect='glow'}
            local prefix = 'layer:b=stone;r=;c=;e=glow;f='
            assert(Materials.LayeredKey(layers) == prefix .. 'top')
            assert(Materials.LayeredKey(layers, nil) == prefix .. 'top')
            assert(Materials.LayeredKey(layers, ' Bottom ') == prefix .. 'bottom')
            for _, face in ipairs({'side','sides','left','right','front','back'}) do
                assert(Materials.LayeredKey(layers, face) == prefix .. 'sides')
            end
            """);
    }

    [TestMethod]
    public void EntityManagerBindsMaterialsAndSupportsActiveOverrides()
    {
        LuaMainThread.MarkMainThread();
        using var lua = new LuaState();
        var entities = new EntityManager(new WorldContentRegistry(), new AccessManager(), lua: lua);
        entities.BindLua(lua);
        var box = entities.RestoreEntity("box", "test_box", "Box", Vector3.Zero, 0f, Vector3.One,
            Vector3.One, new Vector3(0f, 0.5f, 0f), true, true, new Color(100, 100, 100, 255),
            false, "box", Vector3.One, Vector3.Zero, ["test"], null, null, null, null, null);
        lua.Global.SetValue("box", entities.GetHandle(box));
        lua.GetNamespace("entity_material").DoString("""
            local base = Materials.Create { albedo = 'a.png' }
            box:SetVisualMaterial(base, base:WithChannel('emissive', 'lit.png'))
            assert(box:GetVisualMaterial().Albedo == 'a.png')
            assert(box:GetVisualMaterial(true).Emissive == 'lit.png')
            box:SetVisualMaterial(base)
            assert(box:GetVisualMaterial(true) == nil)
            box:SetVisualMaterial(nil)
            assert(box:GetVisualMaterial() == nil)
            """);
    }
}
