using LunarRay.Core.World.Editor;
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class WorldEditBindingsTests
{
    [TestInitialize]
    public void MarkMainThread() => LuaMainThread.MarkMainThread();

    private static WorldEditLuaBindings Bind(LuaState lua, FakeWorldEditHost host, bool remote = false)
    {
        var bindings = new WorldEditLuaBindings(() => host, () => remote, () => 64f, () => 4);
        bindings.BindLua(lua);
        return bindings;
    }

    [TestMethod]
    public void SelectEncodesHitSelectionAndGridSizes()
    {
        using var lua = new LuaState();
        var host = new FakeWorldEditHost();
        Bind(lua, host);

        lua.Global.DoString(TestLua.HitTable + """
            local sel = World.Edit.Select(hit, 4)
            assert(sel, 'selection expected')
            assert(sel.kind == 'terrain')
            assert(sel.face == 'Top')
            assert(sel.cellSize == 1)
            assert(sel.selectionDepth == 4)
            assert(sel.nearestCorner == 'TopLeftFront')
            assert(sel.cellX == 1 and sel.cellY == 2 and sel.cellZ == 3)
            assert(sel.faceNormalY == 1)
            assert(sel.path[1] == 1 and sel.path[4] == 4)

            assert(World.Edit.IsAvailable() == true)
            assert(World.Edit.IsLocalAuthority() == true)
            assert(World.Edit.GetGridSize(4) == 1)
            assert(World.Edit.GetGridSize(5) == 0.5)
            assert(World.Edit.GetGridSize(7) == 0.125)
            assert(World.Edit.GetGridDepthRange().min == 2)
            assert(World.Edit.GetGridDepthRange().max == 7)
            assert(World.Edit.GetSculptStep() == 0.125)
            assert(World.Edit.GetReach() == 64)
            assert(World.Edit.GetDefaultGridDepth() == 4)
            assert(World.Edit.GetChunkWorldSize() == 16)

            local layers = World.Edit.Inspect(sel)
            assert(layers.block == 'stone' and layers.resource == 'copper' and layers.cover == 'grass')
            assert(layers.effect == nil)
            """);
    }

    [TestMethod]
    public void MutationsForwardParsedArgumentsToTheHost()
    {
        using var lua = new LuaState();
        var host = new FakeWorldEditHost();
        Bind(lua, host);

        lua.Global.DoString(TestLua.HitTable + """
            assert(World.Edit.Carve(hit, 4))
            assert(World.Edit.Place(hit, 4, 'stone', 'copper', 'grass', nil))
            assert(World.Edit.Paint(hit, 4, 'wood', true))
            assert(World.Edit.Paint(hit, 4, 'wood', false, 'iron', 'snow'))
            assert(World.Edit.CycleCover(hit, 4))
            assert(World.Edit.CycleEffect(hit, 4))
            assert(World.Edit.PushFace(hit, 4, -0.125, 'stone'))
            assert(World.Edit.PushCorner(hit, 4, 'TopLeftFront', 0.1, 0.2, 0.3, 'stone'))
            assert(World.Edit.Undo())
            assert(World.Edit.Redo())
            """);

        CollectionAssert.AreEqual(new[]
        {
            "carve",
            "place:stone:copper:grass:",
            "paint:wood:True::",
            "paint:wood:False:iron:snow",
            "cover",
            "effect",
        }, host.Calls.Take(6).ToArray());
        Assert.IsTrue(host.Calls[6].StartsWith("face:-0.125:stone"), host.Calls[6]);
        Assert.IsTrue(host.Calls[7].StartsWith("corner:TopLeftFront:"), host.Calls[7]);
        Assert.IsTrue(host.Calls[7].EndsWith(":stone"), host.Calls[7]);
        Assert.AreEqual("undo", host.Calls[8]);
        Assert.AreEqual("redo", host.Calls[9]);
    }

    [TestMethod]
    public void RemoteClientsAreReadOnlyAndCannotUseHistory()
    {
        using var lua = new LuaState();
        var host = new FakeWorldEditHost();
        Bind(lua, host, remote: true);

        lua.Global.DoString(TestLua.HitTable + """
            assert(World.Edit.IsAvailable() == true)
            assert(World.Edit.IsLocalAuthority() == false)
            assert(World.Edit.Select(hit, 4) ~= nil)
            assert(World.Edit.GetHistory().undo == 0)
            assert(World.Edit.Carve(hit, 4) == false)
            assert(World.Edit.Place(hit, 4, 'stone') == false)
            assert(World.Edit.Paint(hit, 4, 'stone', true) == false)
            assert(World.Edit.PushFace(hit, 4, 0.125) == false)
            assert(World.Edit.Undo() == false)
            assert(World.Edit.Redo() == false)
            """);

        Assert.AreEqual(0, host.Calls.Count);
    }

    [TestMethod]
    public void DisableDetachesTheDisposedWorld()
    {
        using var lua = new LuaState();
        var host = new FakeWorldEditHost();
        var bindings = Bind(lua, host);

        lua.Global.DoString(TestLua.HitTable + """
            assert(World.Edit.Carve(hit, 4))
            """);
        Assert.AreEqual(1, host.Calls.Count);

        bindings.Disable();

        lua.Global.DoString(TestLua.HitTable + """
            assert(World.Edit.IsAvailable() == false)
            assert(World.Edit.IsLocalAuthority() == false)
            assert(World.Edit.Select(hit, 4) == nil)
            assert(World.Edit.Carve(hit, 4) == false)
            assert(World.Edit.Undo() == false)
            """);
        Assert.AreEqual(1, host.Calls.Count);
    }

    [TestMethod]
    public void MalformedInputsFailClosed()
    {
        using var lua = new LuaState();
        var host = new FakeWorldEditHost();
        Bind(lua, host);

        lua.Global.DoString(TestLua.HitTable + """
            assert(World.Edit.Select(nil, 4) == nil)
            assert(World.Edit.Select({}, 4) == nil)
            assert(World.Edit.Carve({}, 4) == false)
            assert(World.Edit.Carve({ kind = 'entity' }, 4) == false)
            assert(World.Edit.PushCorner(hit, 4, 'NotACorner', 0.1, 0, 0) == false)
            assert(World.Edit.PushCorner(hit, 4, 'TopLeftFront', 0, 0, 0) == true)
            """);

        Assert.AreEqual(1, host.Calls.Count);
    }
}
