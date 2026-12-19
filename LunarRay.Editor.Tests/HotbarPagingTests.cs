using LunarRay.Core.Persistence;
using LunarRay.Lua;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class HotbarPagingTests
{
    [TestMethod]
    public void PagesAndLegacyRecordsSurviveRealWorldSaveAndReload()
    {
        var directory = Directory.CreateTempSubdirectory("LunarRay_HotbarPages_");
        WorldPersistenceService BindStore(LuaState lua)
        {
            var store = new PlayerDataStore();
            store.BindLua(lua);
            var world = new WorldPersistenceService(directory.FullName, "pages");
            world.BindRuntime(null, null, null, null, null, null, lua, playerData: store);
            return world;
        }

        try
        {
            using (var lua = CoreGameplaySystemsTests.CreateHostLua())
            {
                var world = BindStore(lua);
                lua.Global.DoString("""
                    local h = require('Core.Hotbar')
                    local id = 'player:One'
                    PlayerData.Set(id, 'hotbar', {active = 3, slots = {[3] = 'legacy'}})
                    PlayerData.Set(id, 'hotbar:empty', {active = 7, slots = {}})
                    h.Init({pageCount = 3})
                    assert(h.GetPage(id) == 1 and h.GetActiveIndex(id) == 3 and h.GetActiveItemId(id) == 'legacy')
                    h.EnsureDefaults(id, {'wrong'})
                    h.SetPage(id, 3)
                    assert(h.GetActiveItemId(id) == nil)
                    h.SetSlot(id, 8, 'saved')
                    h.Select(id, 8)
                    h.SetProfile(id, 'empty')
                    h.EnsureDefaults(id, {'wrong'}, 'empty')
                    assert(h.GetActiveIndex(id) == 7 and h.GetActiveItemId(id) == nil)
                    h.SetPage(id, 2)
                    h.SetProfile(id, 'build')
                    h.EnsureDefaults(id, {'tool'}, 'build')
                    h.SetPage(id, 2)
                    h.SetSlot(id, 2, 'build2')
                    h.Select(id, 2)
                    h.SetProfile('player:Two', 'build')
                    h.SetPage('player:Two', 3)
                    h.SetSlot('player:Two', 1, 'other')
                    local sections = PlayerData.ListSections(id)
                    assert(#sections == 3 and not PlayerData.Has(id, 'hotbar:default'))
                    """);
                Assert.IsTrue(world.SaveWorld(out var error), error);
            }

            using (var lua = CoreGameplaySystemsTests.CreateHostLua())
            {
                var world = BindStore(lua);
                Assert.IsTrue(world.LoadWorld("pages", out var error, reloadChunks: false), error);
                lua.Global.DoString("""
                    local h = require('Core.Hotbar')
                    local id = 'player:One'
                    -- Default count clamps without losing any persisted page.
                    assert(h.GetPage(id) == 1 and h.GetActiveItemId(id) == 'legacy')
                    h.SetSlot(id, 4, 'clamped')
                    """);
                Assert.IsTrue(world.SaveWorld(out var saveError), saveError);
                lua.Global.DoString("""
                    local h = require('Core.Hotbar')
                    local id = 'player:One'
                    h.Init({pageCount = 3})
                    assert(h.GetPage(id) == 3 and h.GetActiveIndex(id) == 8 and h.GetActiveItemId(id) == 'saved')
                    h.SetPage(id, 1)
                    assert(h.GetActiveIndex(id) == 3 and h.GetSlot(id, 3) == 'legacy' and h.GetSlot(id, 4) == 'clamped')
                    h.SetProfile(id, 'empty')
                    assert(h.GetPage(id) == 2 and h.GetActiveItemId(id) == nil)
                    h.EnsureDefaults(id, {'wrong'})
                    h.SetPage(id, 1)
                    assert(h.GetActiveIndex(id) == 7 and h.GetActiveItemId(id) == nil)
                    h.SetProfile(id, 'build')
                    assert(h.GetPage(id) == 2 and h.GetActiveItemId(id) == 'build2')
                    h.SetPage(id, 1)
                    assert(h.GetActiveItemId(id) == 'tool')
                    h.SetProfile('player:Two', 'build')
                    assert(h.GetPage('player:Two') == 3 and h.GetActiveItemId('player:Two') == 'other')
                    """);
            }

            using (var lua = CoreGameplaySystemsTests.CreateHostLua())
            {
                var world = BindStore(lua);
                Assert.IsTrue(world.LoadWorld("pages", out var error, reloadChunks: false), error);
                lua.Global.DoString("""
                    local h = require('Core.Hotbar')
                    h.Init({pageCount = 3})
                    assert(h.GetPage('player:One') == 3)
                    assert(h.GetActiveIndex('player:One') == 8 and h.GetActiveItemId('player:One') == 'saved')
                    h.SetPage('player:One', 1)
                    assert(h.GetSlot('player:One', 4) == 'clamped')
                    """);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
