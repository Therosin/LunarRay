using LunarRay.Core.Renderer;
using LunarRay.Lua;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class PreviewSelectionTests
{
    [TestInitialize]
    public void MarkMainThread() => LuaMainThread.MarkMainThread();

    [TestMethod]
    public void SelectionUsesTheSharedPreviewChannel()
    {
        using var lua = new LuaState();
        var preview = new BuildPreviewRenderer();
        preview.BindLua(lua);

        lua.Global.DoString("""
            local sel = {
                cellX = 1, cellY = 2, cellZ = 3, cellSize = 1,
                face = 'Top', nearestCorner = 'TopLeftFront',
            }
            assert(World.Preview.SetSelection(sel, { mode = 'corner' }) == true)
            assert(World.Preview.IsVisible() == true)
            local state = World.Preview.GetState()
            assert(state and state.selection)
            assert(state.selection.cellX == 1 and state.selection.cellY == 2 and state.selection.cellZ == 3)
            assert(state.selection.cellSize == 1)
            assert(state.selection.face == 'Top')
            assert(state.selection.nearestCorner == 'TopLeftFront')

            World.Preview.Clear()
            assert(World.Preview.IsVisible() == false)
            assert(World.Preview.GetState() == nil)

            assert(World.Preview.SetSelection({}, {}) == false)
            """);
    }
}
