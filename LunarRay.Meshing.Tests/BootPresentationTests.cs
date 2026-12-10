using MoonSharp.Interpreter;

namespace LunarRay.Meshing.Tests;

[TestClass]
public sealed class BootPresentationTests
{
    [TestMethod]
    public void BootStateOwnsTheMenuAndLoadingOverlayWithoutAButtonClick()
    {
        var lua = new Script();
        lua.DoString("""
            menu = { visible = false }
            function menu.Show() menu.visible = true end
            function menu.Hide() menu.visible = false end
            loading = { visible = false }
            function loading.Show() loading.visible = true end
            function loading.Hide() loading.visible = false end
            function loading.SetProgress(stage, progress, detail)
                assert(loading.visible)
                loading.detail = detail
            end
            function require(module)
                if module == 'GUI.MainMenu' then return menu end
                if module == 'GUI.LoadingScreen' then return loading end
                assert(module == 'common', module)
                return {}
            end
            """);
        lua.DoString(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "BootInit.lua")));
        lua.DoString("""
            OnInitPreloaded()
            assert(menu.visible and not loading.visible)
            OnGameStateChanged('loading')
            assert(loading.visible and not menu.visible)
            OnLoadProgress('preparing_view', 0.9, 'Preparing terrain')
            assert(loading.detail == 'Preparing terrain')
            OnGameStateChanged('playing')
            assert(not loading.visible and not menu.visible)
            OnGameStateChanged('paused')
            assert(not loading.visible and not menu.visible)
            OnGameStateChanged('loading')
            OnReturnToMenu()
            assert(menu.visible and not loading.visible)
            """);
    }
}
