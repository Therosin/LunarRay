using LunarRay.Core;
using LunarRay.Lua;
using Raylib_cs;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class InputBindingTests
{
    private sealed class NoInputBackend : IInputBackend
    {
        public bool IsKeyDown(KeyboardKey key) => false;
        public bool IsKeyPressed(KeyboardKey key) => false;
        public bool IsKeyReleased(KeyboardKey key) => false;
        public bool IsMouseButtonDown(MouseButton button) => false;
        public bool IsMouseButtonPressed(MouseButton button) => false;
        public bool IsMouseButtonReleased(MouseButton button) => false;
        public float GetMouseWheelMove() => 0f;
    }

    [TestMethod]
    public void ReportsConfiguredBindingTextForHints()
    {
        LuaMainThread.MarkMainThread();
        using var lua = new LuaState();
        var registry = new KeyBindingRegistry(new NoInputBackend());

        Assert.IsTrue(registry.RegisterBinding("edit_face_mode", "F"));
        Assert.IsTrue(registry.RegisterBinding("edit_undo", "Ctrl+Z"));
        registry.BindLua(lua);

        lua.Global.DoString("""
            assert(Input.GetBinding('edit_face_mode') == 'F')
            assert(KeyBindingManager.GetBinding('edit_undo') == 'Ctrl+Z')
            assert(Input.GetBinding('Ctrl+Y') == 'Ctrl+Y')
            assert(Input.GetBinding('missing_action') == nil)
            """);

        Assert.IsTrue(registry.RegisterBinding("edit_corner_mode", "MouseMiddle"));
        lua.Global.DoString("""
            assert(Input.GetBinding('edit_corner_mode') == 'MouseMiddle')
            """);
    }
}
