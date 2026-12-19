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

    /// <summary>Backend whose key/mouse state is scripted directly by each test.</summary>
    internal sealed class ScriptedInputBackend : IInputBackend
    {
        public HashSet<KeyboardKey> Down { get; } = new();
        public HashSet<KeyboardKey> Pressed { get; } = new();
        public HashSet<KeyboardKey> Released { get; } = new();
        public HashSet<MouseButton> MouseDown { get; } = new();
        public HashSet<MouseButton> MousePressed { get; } = new();
        public HashSet<MouseButton> MouseReleased { get; } = new();

        public bool IsKeyDown(KeyboardKey key) => Down.Contains(key);
        public bool IsKeyPressed(KeyboardKey key) => Pressed.Contains(key);
        public bool IsKeyReleased(KeyboardKey key) => Released.Contains(key);
        public bool IsMouseButtonDown(MouseButton button) => MouseDown.Contains(button);
        public bool IsMouseButtonPressed(MouseButton button) => MousePressed.Contains(button);
        public bool IsMouseButtonReleased(MouseButton button) => MouseReleased.Contains(button);
        public float GetMouseWheelMove() => 0f;
    }

    /// <summary>Creates a real suppressed claim on a fresh Tokens lease bound to the registry's Input.Suppress gate.</summary>
    private static LeaseToken ActivateSuppression(KeyBindingRegistry registry)
    {
        var token = Tokens.Create("test_input_suppress_" + Guid.NewGuid().ToString("N"), "input binding test");
        registry.SuppressGate.BindToken(token);
        return token;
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

    [TestMethod]
    public void GateInactive_DefaultPressHandlerRunsAndClaims()
    {
        var backend = new ScriptedInputBackend();
        var registry = new KeyBindingRegistry(backend);
        int calls = 0;

        registry.RegisterBinding("test_press", KeyboardKey.F);
        registry.RegisterAction("test_press", () => { calls++; return true; });
        backend.Pressed.Add(KeyboardKey.F);

        registry.Update();

        Assert.AreEqual(1, calls);
        Assert.IsTrue(registry.HandledAny);
    }

    [TestMethod]
    public void GateActive_SkipsSuppressibleHandler_ButRunsUnsuppressibleAndClaims()
    {
        var backend = new ScriptedInputBackend();
        var registry = new KeyBindingRegistry(backend);
        var token = ActivateSuppression(registry);

        try
        {
            using var claim = token.Acquire("InputBindingTests", "suppression");
            int suppressedCalls = 0;
            int unsuppressedCalls = 0;

            registry.RegisterBinding("test_press", KeyboardKey.F);
            registry.RegisterAction("test_press", () => { suppressedCalls++; return true; });
            registry.RegisterAction("test_press", () => { unsuppressedCalls++; return true; }, suppressible: false);
            backend.Pressed.Add(KeyboardKey.F);

            registry.Update();

            Assert.AreEqual(0, suppressedCalls);
            Assert.AreEqual(1, unsuppressedCalls);
            Assert.IsTrue(registry.HandledAny);
        }
        finally
        {
            Tokens.Remove(token.Name);
        }
    }

    [TestMethod]
    public void GateActive_UnsuppressibleMouseChordStillFires()
    {
        var backend = new ScriptedInputBackend();
        var registry = new KeyBindingRegistry(backend);
        var token = ActivateSuppression(registry);

        try
        {
            using var claim = token.Acquire("InputBindingTests", "suppression");
            int suppressedCalls = 0;
            int unsuppressedCalls = 0;

            // A UI toggle bound to a mouse chord (e.g. the console) must keep working while another
            // window holds Input.Suppress; gameplay handlers stay suppressed.
            registry.RegisterBinding("console_toggle", MouseButton.Right);
            registry.RegisterAction("console_toggle", () => { suppressedCalls++; return true; });
            registry.RegisterAction("console_toggle", () => { unsuppressedCalls++; return true; }, suppressible: false);
            backend.MousePressed.Add(MouseButton.Right);

            registry.Update();

            Assert.AreEqual(0, suppressedCalls);
            Assert.AreEqual(1, unsuppressedCalls);
            Assert.IsTrue(registry.HandledAny);
        }
        finally
        {
            Tokens.Remove(token.Name);
        }
    }

    [TestMethod]
    public void ReleasingSuppressionClaim_ReenablesSuppressibleHandler()
    {
        var backend = new ScriptedInputBackend();
        var registry = new KeyBindingRegistry(backend);
        var token = ActivateSuppression(registry);

        try
        {
            var claim = token.Acquire("InputBindingTests", "suppression");
            int calls = 0;

            registry.RegisterBinding("test_press", KeyboardKey.F);
            registry.RegisterAction("test_press", () => { calls++; return true; });
            backend.Pressed.Add(KeyboardKey.F);

            registry.Update();
            Assert.AreEqual(0, calls);

            claim.Dispose();
            registry.Update();

            Assert.AreEqual(1, calls);
        }
        finally
        {
            Tokens.Remove(token.Name);
        }
    }

    [TestMethod]
    public void LuaRegistration_AcceptsOptionalSuppressibleOpts()
    {
        LuaMainThread.MarkMainThread();
        using var lua = new LuaState();
        var backend = new ScriptedInputBackend();
        var registry = new KeyBindingRegistry(backend);
        var token = ActivateSuppression(registry);

        try
        {
            var claim = token.Acquire("InputBindingTests", "suppression");
            registry.BindLua(lua);
            registry.RegisterBinding("lua_press", KeyboardKey.F);

            lua.Global.DoString("""
                game_calls = 0
                modal_calls = 0
                Input.RegisterPressAction('lua_press', function() game_calls = game_calls + 1; return true end, 0)
                Input.RegisterPressAction('lua_press', function() modal_calls = modal_calls + 1; return true end, 0, { suppressible = false })
                """);
            backend.Pressed.Add(KeyboardKey.F);

            registry.Update();

            Assert.AreEqual(0, lua.Global.GetValue("game_calls").Number);
            Assert.AreEqual(1, lua.Global.GetValue("modal_calls").Number);

            claim.Dispose();
            registry.Update();

            Assert.AreEqual(1, lua.Global.GetValue("game_calls").Number);
        }
        finally
        {
            Tokens.Remove(token.Name);
        }
    }

    [TestMethod]
    public void GateActive_SkipsSuppressibleHoldAndReleaseHandlers()
    {
        var backend = new ScriptedInputBackend();
        var registry = new KeyBindingRegistry(backend);
        var token = ActivateSuppression(registry);

        try
        {
            var claim = token.Acquire("InputBindingTests", "suppression");
            int holdCalls = 0;
            int releaseCalls = 0;

            registry.RegisterBinding("test_hold", KeyboardKey.H);
            registry.RegisterBinding("test_release", KeyboardKey.R);
            registry.RegisterHoldAction("test_hold", () => { holdCalls++; return true; });
            registry.RegisterReleaseAction("test_release", () => { releaseCalls++; return true; });
            backend.Down.Add(KeyboardKey.H);
            backend.Released.Add(KeyboardKey.R);

            registry.Update();

            Assert.AreEqual(0, holdCalls);
            Assert.AreEqual(0, releaseCalls);
            Assert.IsFalse(registry.HandledAny);

            claim.Dispose();
            registry.Update();

            Assert.AreEqual(1, holdCalls);
            Assert.AreEqual(1, releaseCalls);
        }
        finally
        {
            Tokens.Remove(token.Name);
        }
    }

    [TestMethod]
    public void GateActive_SuppressedChordNotClaimed_SoAnotherActionOnSameChordFires()
    {
        var backend = new ScriptedInputBackend();
        var registry = new KeyBindingRegistry(backend);
        var token = ActivateSuppression(registry);

        try
        {
            using var claim = token.Acquire("InputBindingTests", "suppression");
            int gameplayCalls = 0;
            int otherCalls = 0;

            // The only handler for 'gameplay' is suppressible. While the gate is active it is
            // skipped without claiming the chord, so an unsuppressible handler for another action
            // bound to the same key still runs (a claim would silence it).
            registry.RegisterBinding("gameplay", KeyboardKey.F);
            registry.RegisterBinding("other_action", KeyboardKey.F);
            registry.RegisterAction("gameplay", () => { gameplayCalls++; return true; });
            registry.RegisterAction("other_action", () => { otherCalls++; return true; }, suppressible: false);
            backend.Pressed.Add(KeyboardKey.F);

            registry.Update();

            Assert.AreEqual(0, gameplayCalls);
            Assert.AreEqual(1, otherCalls);
            Assert.IsTrue(registry.HandledAny);
        }
        finally
        {
            Tokens.Remove(token.Name);
        }
    }

    [TestMethod]
    public void LuaRegistration_AcceptsOptsTableInPrioritySlot()
    {
        LuaMainThread.MarkMainThread();
        using var lua = new LuaState();
        var backend = new ScriptedInputBackend();
        var registry = new KeyBindingRegistry(backend);
        var token = ActivateSuppression(registry);

        try
        {
            using var claim = token.Acquire("InputBindingTests", "suppression");
            registry.BindLua(lua);
            registry.RegisterBinding("lua_press", KeyboardKey.F);

            // A common mistake: opts passed as the third argument. It must register the handler
            // (and honour the opt-out) instead of silently doing nothing.
            lua.Global.DoString("""
                slot_calls = 0
                Input.RegisterPressAction('lua_press', function() slot_calls = slot_calls + 1; return true end,
                    { suppressible = false })
                """);
            backend.Pressed.Add(KeyboardKey.F);

            registry.Update();

            Assert.AreEqual(1, lua.Global.GetValue("slot_calls").Number);
        }
        finally
        {
            Tokens.Remove(token.Name);
        }
    }
}
