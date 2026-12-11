using MoonSharp.Interpreter;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class WorldEditorSelectionTests
{
    [TestMethod]
    public void FormatsGridSizesFacesAndHitLayers()
    {
        var script = TestLua.LoadModule("Core/WorldEditor/Selection.lua", "Selection");
        script.DoString("""
            World = { Edit = {
                Select = function(hit) return hit end,
                Inspect = function() return { block = 'stone', resource = 'copper', cover = 'grass', effect = 'wet' } end,
            } }

            assert(Selection.GridSizeLabel(1) == '1')
            assert(Selection.GridSizeLabel(2) == '2')
            assert(Selection.GridSizeLabel(0.5) == '0.5')
            assert(Selection.GridSizeLabel(0.125) == '0.125')
            assert(Selection.GridSizeLabel(0) == '?')

            local sel = { face = 'Top', cellX = 0, cellY = 2, cellZ = -1, cellSize = 1 }
            assert(Selection.FaceLabel(sel) == 'top')
            assert(Selection.Describe(sel) == 'stone+copper [grass] (wet)  |  face top')
            local center = Selection.Center(sel)
            assert(center.x == 0.5 and center.y == 2.5 and center.z == -0.5)

            assert(Selection.Resolve(sel, 4) == sel)
            World.Edit.Select = nil
            assert(Selection.Resolve(sel, 4) == nil)
            assert(Selection.Describe(nil) == nil)
            """);
    }
}
