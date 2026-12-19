using System.Numerics;
using LunarRay.Core;
using LunarRay.Lua;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MoonSharp.Interpreter;
using Raylib_cs;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class UiDismissTests
{
    private sealed class NoopScreenBackend : IScreenDrawBackend
    {
        public int GetWidth() => 1280;
        public int GetHeight() => 720;
        public void DrawRect(float x, float y, float width, float height, Color color) { }
        public void DrawRectLines(float x, float y, float width, float height, float thickness, Color color) { }
        public void DrawLine(float x1, float y1, float x2, float y2, float thickness, Color color) { }
        public void DrawCircle(float cx, float cy, float radius, Color color) { }
        public void DrawCircleLines(float cx, float cy, float radius, Color color) { }
        public void DrawText(string text, int x, int y, int fontSize, Color color) { }
        public int MeasureText(string text, int fontSize) => text.Length * fontSize / 2;
        public void BeginScissor(int x, int y, int width, int height) { }
        public void EndScissor() { }
        public (float X, float Y, bool Visible) WorldToScreen(Vector3 worldPos, Camera3D camera) => (0, 0, false);
        public ScreenUiInputSnapshot PollUiInput(bool pointerEnabled, bool keyboardEnabled)
            => new(0, 0, false, false, false, 0, Array.Empty<string>(), string.Empty);
    }

    private static Script NewLua() => TestLua.CreateScript();

    private sealed class ScriptedKeyBackend : IInputBackend
    {
        public HashSet<KeyboardKey> Down { get; } = new();
        public HashSet<KeyboardKey> Pressed { get; } = new();
        public HashSet<KeyboardKey> Released { get; } = new();
        public bool IsKeyDown(KeyboardKey key) => Down.Contains(key);
        public bool IsKeyPressed(KeyboardKey key) => Pressed.Contains(key);
        public bool IsKeyReleased(KeyboardKey key) => Released.Contains(key);
        public bool IsMouseButtonDown(MouseButton button) => false;
        public bool IsMouseButtonPressed(MouseButton button) => false;
        public bool IsMouseButtonReleased(MouseButton button) => false;
        public float Wheel;
        public int WheelCalls;
        public float GetMouseWheelMove() { WheelCalls++; return Wheel; }
    }

    private sealed class ScriptedScreenBackend : IScreenDrawBackend
    {
        private readonly NoopScreenBackend _inner = new();
        public List<string> Keys { get; } = new();
        public string Text { get; set; } = string.Empty;
        public int Width { get; set; } = 1280;
        public int Height { get; set; } = 720;
        public float MouseX { get; set; }
        public float MouseY { get; set; }
        public bool Down { get; set; }
        public bool Pressed { get; set; }
        public bool Released { get; set; }
        public int GetWidth() => Width;
        public int GetHeight() => Height;
        public void DrawRect(float x, float y, float width, float height, Color color) { }
        public void DrawRectLines(float x, float y, float width, float height, float thickness, Color color) { }
        public void DrawLine(float x1, float y1, float x2, float y2, float thickness, Color color) { }
        public void DrawCircle(float cx, float cy, float radius, Color color) { }
        public void DrawCircleLines(float cx, float cy, float radius, Color color) { }
        public void DrawText(string text, int x, int y, int fontSize, Color color) { }
        public int MeasureText(string text, int fontSize) => _inner.MeasureText(text, fontSize);
        public void BeginScissor(int x, int y, int width, int height) { }
        public void EndScissor() { }
        public (float X, float Y, bool Visible) WorldToScreen(Vector3 worldPos, Camera3D camera) => (0, 0, false);
        public ScreenUiInputSnapshot PollUiInput(bool pointerEnabled, bool keyboardEnabled)
            => new(pointerEnabled ? MouseX : -99999f, pointerEnabled ? MouseY : -99999f,
                pointerEnabled && Down, pointerEnabled && Pressed, pointerEnabled && Released, 0,
                keyboardEnabled ? Keys.ToArray() : Array.Empty<string>(),
                keyboardEnabled ? Text : string.Empty);
    }

    /// <summary>Real ScreenOverlay + LuaState with a filesystem require for bundled modules.</summary>
    private static LuaState NewHostLua(out ScreenOverlay overlay, IScreenDrawBackend? backend = null)
    {
        LuaMainThread.MarkMainThread();
        var lua = new LuaState();
        var cache = new Dictionary<string, DynValue>(StringComparer.Ordinal);
        lua.RegisterFunction("require", new Func<string, DynValue>(name =>
        {
            if (cache.TryGetValue(name, out var cached))
                return cached;
            string path = name.Replace('.', '/');
            string relative = File.Exists(Path.Combine(TestLua.ScriptsRoot, path + ".lua"))
                ? path + ".lua" : path + "/init.lua";
            var module = lua.Global.DoString(TestLua.ReadScript(relative), "require:" + name);
            cache[name] = module;
            return module;
        }));
        overlay = new ScreenOverlay(backend ?? new NoopScreenBackend());
        overlay.BindLua(lua);
        return lua;
    }

    [TestMethod]
    public void WheelRoutesCachedSampleThroughLuaAndScrollViewBeforeDispatch()
    {
        var pointer = new ScriptedScreenBackend { MouseX = 10, MouseY = 10 };
        using var lua = NewHostLua(out var overlay, pointer);
        var backend = new ScriptedKeyBackend { Wheel = -1.5f };
        var registry = new KeyBindingRegistry(backend);
        registry.BindLua(lua);
        lua.Global.DoString("""
            local UI = require('lib.LunarUI')
            view = UI.ScrollView({ style = { width = 200, height = 100 }, scrollSpeed = 20 })
            local child = view:Add(UI.Panel({ style = { width = 150, height = 500 } }))
            child:On('Wheel', function(_, e) routed = e.delta end)
            Screen.AddRoot(view)
            calls = 0
            Input.RegisterBinding('scroll', 'MouseWheelDown')
            Input.RegisterPressAction('scroll', function() calls = calls + 1; return true end)
            """);
        var down = InputChord.FromWheel(MouseWheelDirection.Down);
        registry.BeginFrame();
        backend.Wheel = -9;
        lua.Global.DoString("assert(Input.WasPressed('scroll') and Input.GetMouseWheel() == -1.5)");
        var result = overlay.ProcessInput(true, registry.WasPressed("scroll"), down, input: registry);
        Assert.IsTrue(result.ConsumedWheel);
        Assert.IsTrue(result.DismissReserved);
        Assert.IsFalse(result.DismissHandled);
        registry.Update();
        lua.Global.DoString("""
            assert(routed == -1.5 and view.scrollY == 30)
            assert(Input.GetMouseWheel() == -1.5 and not Input.WasPressed('scroll') and calls == 0)
            """);
        Assert.AreEqual(1, backend.WheelCalls);

        // UI-only frames (menus and paused worlds) still scroll without dispatch.
        backend.Wheel = -.75f;
        for (int i = 0; i < 2; i++)
        {
            registry.BeginFrame();
            Assert.IsTrue(overlay.ProcessInput(true, false, null, input: registry).ConsumedWheel);
        }
        lua.Global.DoString("assert(view.scrollY == 60 and calls == 0)");
        backend.Wheel = -2.25f;
        registry.BeginFrame();
        Assert.IsFalse(overlay.ProcessInput(false, false, null, input: registry).ConsumedWheel);
        registry.Update();
        lua.Global.DoString("assert(view.scrollY == 60 and calls == 2 and Input.GetMouseWheel() == -2.25)");
        Assert.AreEqual(4, backend.WheelCalls);
    }

    [TestMethod]
    public void WheelAlreadyRoutedBeforeUiFailureCannotDispatchAgain()
    {
        var pointer = new ScriptedScreenBackend { MouseX = 10, MouseY = 10 };
        using var lua = NewHostLua(out var overlay, pointer);
        lua.Global.DoString("""
            local UI = require('lib.LunarUI')
            local panel = UI.Panel({ style = { width = 120, height = 80 } })
            panel:On('Wheel', function() routed = true; error('failed after routing') end)
            Screen.AddRoot(panel)
            """);
        var backend = new ScriptedKeyBackend { Wheel = 1.75f };
        var registry = new KeyBindingRegistry(backend);
        registry.RegisterBinding("up", "MouseWheelUp");
        int calls = 0;
        registry.RegisterPressAction("up", () => { calls++; return true; });
        registry.BeginFrame();
        Assert.IsTrue(overlay.ProcessInput(true, false, null, input: registry).ConsumedWheel);
        Assert.IsTrue(lua.Global.GetValue("routed").Boolean);
        registry.Update();
        backend.Wheel = .5f;
        registry.Update();
        Assert.AreEqual(0, calls);
    }

    [TestMethod]
    public void WheelOwnershipFollowsHitTargetEvenWhenStationaryOrDragging()
    {
        var pointer = new ScriptedScreenBackend { MouseX = 500, MouseY = 10 };
        using var lua = NewHostLua(out var overlay, pointer);
        lua.Global.DoString("""
            local UI = require('lib.LunarUI')
            Screen.AddRoot(UI.Panel({ style = { width = 120, height = 80 } }))
            """);
        var backend = new ScriptedKeyBackend { Wheel = .75f };
        var registry = new KeyBindingRegistry(backend);
        registry.RegisterBinding("up", "MouseWheelUp");
        int calls = 0;
        registry.RegisterPressAction("up", () => { calls++; return true; });
        registry.Update();
        pointer.MouseX = 10;
        pointer.Pressed = pointer.Down = true;
        backend.Wheel = 0;
        registry.BeginFrame();
        Assert.IsTrue(overlay.ProcessInput(true, false, null, input: registry).PointerPressConsumed);
        registry.Update();
        pointer.Pressed = false;
        pointer.MouseX = 500;
        backend.Wheel = .75f;
        registry.BeginFrame();
        var drag = overlay.ProcessInput(true, false, null, input: registry);
        Assert.IsTrue(drag.ConsumedPointer);
        Assert.IsFalse(drag.ConsumedWheel);
        registry.Update();
        Assert.AreEqual(0, calls);
        backend.Wheel = .25f;
        registry.BeginFrame();
        overlay.ProcessInput(true, false, null, input: registry);
        registry.Update();
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public void RootlessCapturesCanMutateAndFailWithoutLosingTheNextCapture()
    {
        using var lua = NewHostLua(out var overlay);
        lua.Global.DoString("""
            calls = ''
            local lower = Screen.PushDismissCapture(function() calls = calls .. 'lower'; return true end)
            local upper
            upper = Screen.PushDismissCapture(function()
                upper()
                calls = calls .. 'upper '
                error('capture failed after unsubscribing')
            end)
            release = lower
            """);

        var escape = InputChord.FromKey(KeyboardKey.Escape);
        Assert.IsTrue(Input(overlay, true, escape).DismissHandled);
        Assert.AreEqual("upper lower", lua.Global.GetValue("calls").String);
        lua.Global.DoString("release()");
        Assert.AreEqual(UiDismissOutcome.Pause, Decide(true, Input(overlay, true, escape)));
    }

    [TestMethod]
    public void HiddenAndRestoredAncestorDoesNotReviveCapture()
    {
        using var lua = NewHostLua(out var overlay);
        lua.Global.DoString("""
            local UI = require('lib.LunarUI')
            local root = UI.Panel({})
            local window = root:Add(UI.Window({}))
            Screen.AddRoot(root)
            calls = 0
            Screen.PushDismissCapture(function() calls = calls + 1; return true end, window)
            root:SetVisible(false)
            root:SetVisible(true)
            window:On('Closed', function() closed = true end)
            """);

        Assert.IsTrue(Input(overlay, true, InputChord.FromKey(KeyboardKey.Escape)).DismissHandled);
        Assert.AreEqual(0d, lua.Global.GetValue("calls").Number);
        Assert.IsTrue(lua.Global.GetValue("closed").Boolean);
    }

    [TestMethod]
    public void DismissalErrorAfterClosingDoesNotFallBackToPause()
    {
        using var lua = NewHostLua(out var overlay);
        lua.Global.DoString("""
            local UI = require('lib.LunarUI')
            window = UI.Window({})
            Screen.AddRoot(window)
            window:On('Closed', function() error('failed after hiding window') end)
            """);

        Assert.AreEqual(UiDismissOutcome.UiConsumed,
            Decide(true, Input(overlay, true, InputChord.FromKey(KeyboardKey.Escape))));
        Assert.IsFalse(lua.Global.GetValue("window").Table.Get("visible").Boolean);
    }

    [TestMethod]
    public void FocusSuppressesOnlyTheRequestingFramesText()
    {
        var backend = new ScriptedScreenBackend();
        using var lua = NewHostLua(out var overlay, backend);
        lua.Global.DoString("""
            local UI = require('lib.LunarUI')
            local window = UI.Window({})
            field = window:Input({})
            Screen.AddRoot(window)
            """);
        overlay.BeginFrame();
        lua.Global.DoString("Screen.Focus(field)");
        backend.Text = "`";
        overlay.ProcessInput(true, false, null);
        Assert.AreEqual("", lua.Global.GetValue("field").Table.Get("text").String);

        // The action dispatch phase runs after the UI pass.
        lua.Global.DoString("Screen.Focus(field)");
        overlay.BeginFrame();
        backend.Text = "a";
        overlay.ProcessInput(true, false, null);
        Assert.AreEqual("a", lua.Global.GetValue("field").Table.Get("text").String);
    }

    [TestMethod]
    public void ConsoleClosingGraveIsFilteredWithoutDiscardingOtherText()
    {
        var backend = new ScriptedScreenBackend();
        using var lua = NewHostLua(out var overlay, backend);
        lua.Global.DoString("""
            Input = { RegisterPressAction = function() return function() end end }
            local Console = require('GUI.Console')
            Console.Init({ visible = true })
            field = Console._input
            Screen.Focus(field)
            """);

        overlay.BeginFrame();
        backend.Text = "a`b";
        overlay.ProcessInput(true, false, null, consoleToggleGrave: true);
        Assert.AreEqual("ab", lua.Global.GetValue("field").Table.Get("text").String);

        overlay.BeginFrame();
        backend.Text = "`";
        var result = overlay.ProcessInput(true, true, InputChord.FromKey(KeyboardKey.Grave), consoleToggleGrave: true);
        Assert.IsTrue(result.DismissReserved, "the text editor reserves a shared printable dismiss chord");
        Assert.AreEqual("ab`", lua.Global.GetValue("field").Table.Get("text").String);
    }

    [TestMethod]
    public void ConsumedDismissSuppressesCommandAliasForTheSamePrimaryKey()
    {
        var backend = new ScriptedScreenBackend();
        using var lua = NewHostLua(out var overlay, backend);
        lua.Global.DoString("""
            local UI = require('lib.LunarUI')
            local window = UI.Window({})
            local field = window:Input({})
            Screen.AddRoot(window)
            Screen.Focus(field)
            Screen.PushDismissCapture(function() return true end)
            calls = ''
            field:On('KeyDown', function(_, e) calls = calls .. e.key end)
            """);
        backend.Keys.AddRange(["Ctrl+V", "Left"]);

        Assert.IsTrue(Input(overlay, true, InputChord.FromKey(KeyboardKey.V, ctrl: true)).DismissHandled);
        Assert.AreEqual("Left", lua.Global.GetValue("calls").String);
    }

    [TestMethod]
    public void DismissClosesExactlyOneTopmostDismissibleLayer()
    {
        var script = NewLua();
        script.DoString("""
            local UI = require('lib.LunarUI')
            closed = {}
            local function track(name, win)
                win:On('Closed', function() closed[#closed + 1] = name end)
                return win
            end

            main = UI.Panel({ name = 'main_menu', visible = true })
            outside = track('outside', UI.Window({
                name = 'outside', visible = true,
                style = { width = 100, height = 100, zIndex = 5 },
            }))
            stack = track('stack', UI.Window({
                name = 'stack', visible = true,
                style = { width = 100, height = 100, zIndex = 10 },
            }))
            nested = track('nested', UI.Window({
                name = 'nested', visible = true,
                style = { width = 60, height = 60 },
            }))
            stack:Add(nested)

            local draw = {
                fill = function() end, border = function() end, text = function() end,
                measure = function(s, size) return #tostring(s) * (size or 12) * 0.5, size or 12 end,
                clip = function() return true end, unclip = function() end, clipStack = true,
            }
            ctx = UI.Context({ renderer = draw })
            roots = { main, outside, stack }
            function dismiss() return ctx:DismissTop(roots) end
            function lastClosed() return closed[#closed] or '' end
            """);

        Assert.IsTrue(Dismiss(script));
        Assert.AreEqual("nested", LastClosed(script), "nested dialog is drawn above its parent window");
        Assert.IsTrue(Dismiss(script));
        Assert.AreEqual("stack", LastClosed(script));
        Assert.IsTrue(Dismiss(script));
        Assert.AreEqual("outside", LastClosed(script));
        Assert.IsFalse(Dismiss(script), "non-dismissible screens never consume the intent");
        Assert.AreEqual("outside", LastClosed(script));
        Assert.IsTrue(script.Globals.Get("main").Table.Get("visible").Boolean);
    }

    [TestMethod]
    public void DismissHonoursPreventDefaultAndSkipsHiddenLayers()
    {
        var script = NewLua();
        script.DoString("""
            local UI = require('lib.LunarUI')
            blocked = UI.Window({ name = 'blocked', visible = true, style = { width = 100, height = 100 } })
            hidden = UI.Window({ name = 'hidden', visible = false, style = { width = 100, height = 100 } })
            blocked:On('Closing', function(_, e) e:PreventDefault() end)
            local draw = { fill = function() end, border = function() end, text = function() end,
                measure = function(s, size) return #tostring(s) * (size or 12) * 0.5, size or 12 end,
                clip = function() return true end, unclip = function() end, clipStack = true }
            ctx = UI.Context({ renderer = draw })
            roots = { blocked, hidden }
            function dismiss() return ctx:DismissTop(roots) end
            """);

        Assert.IsTrue(Dismiss(script), "a window that vetoes Closing still consumed the intent");
        Assert.IsTrue(script.Globals.Get("blocked").Table.Get("visible").Boolean,
            "Closing.preventDefault keeps the window open");
    }

    [TestMethod]
    public void ConsumedDismissIsNotAlsoDeliveredAsAKeyDown()
    {
        var backend = new ScriptedScreenBackend();
        using var lua = NewHostLua(out var overlay, backend);
        lua.Global.DoString("""
            local UI = require('lib.LunarUI')
            window = UI.Window({ name = 'focus_window', visible = true })
            field = window:Input({ name = 'field' })
            Screen.AddRoot(window)
            Screen.Focus(field)
            Screen.PushDismissCapture(function() return true end, window)
            """);

        backend.Keys.Add("Escape");
        var consumed = Input(overlay, true, InputChord.FromKey(KeyboardKey.Escape));
        Assert.IsTrue(consumed.DismissHandled);
        Assert.IsTrue(overlay.ConsumedTextInput,
            "a consumed dismiss must not also blur the focused field via KeyDown");

        var ordinary = Input(overlay, false, null);
        Assert.IsFalse(ordinary.DismissHandled);
        Assert.IsFalse(overlay.ConsumedTextInput,
            "without a dismiss press, the ordinary focused Escape path still blurs");
    }

    [TestMethod]
    public void PrintableDismissChordDoesNotStealTypingButEscapeStillDismisses()
    {
        var backend = new ScriptedScreenBackend();
        using var lua = NewHostLua(out var overlay, backend);
        lua.Global.DoString("""
            local UI = require('lib.LunarUI')
            window = UI.Window({ name = 'typing', visible = true })
            field = window:Input({ name = 'field' })
            Screen.AddRoot(window)
            Screen.Focus(field)
            """);
        Assert.IsTrue(overlay.ConsumedTextInput);
        // Focus suppresses the toggle character on the focus frame; clear that first.
        Input(overlay, false, null);

        backend.Text = "j";
        var printable = Input(overlay, true, InputChord.FromKey(KeyboardKey.J));
        Assert.IsFalse(printable.DismissHandled,
            "a printable dismiss chord must not close the layer while editing");
        Assert.IsTrue(printable.DismissReserved, "the text field owns the chord for this frame");
        Assert.IsTrue(lua.Global.GetValue("window").Table.Get("visible").Boolean);
        Assert.AreEqual("j", lua.Global.GetValue("field").Table.Get("text").String,
            "the typed character still reaches the focused input");

        var escaped = Input(overlay, true, InputChord.FromKey(KeyboardKey.Escape));
        Assert.IsTrue(escaped.DismissHandled,
            "non-text Escape still uses contextual dismissal while a text field is focused");
        Assert.IsFalse(lua.Global.GetValue("window").Table.Get("visible").Boolean);
    }

    [TestMethod]
    public void TextEditingKeysStayWithEditorWhileEscapeDismisses()
    {
        var backend = new ScriptedScreenBackend();
        using var lua = NewHostLua(out var overlay, backend);
        lua.Global.DoString("""
            local UI = require('lib.LunarUI')
            window = UI.Window({ name = 'editor_window', visible = true })
            area = window:TextArea({ name = 'editor', text = 'ab' })
            Screen.AddRoot(window)
            Screen.Focus(area)
            """);
        Input(overlay, false, null); // clear focus-frame character suppression

        var editingKeys = new (KeyboardKey Key, string Name)[]
        {
            (KeyboardKey.Enter, "Enter"),
            (KeyboardKey.Tab, "Tab"),
            (KeyboardKey.Backspace, "Backspace"),
            (KeyboardKey.Delete, "Delete"),
            (KeyboardKey.Left, "Left"),
        };
        foreach (var (key, name) in editingKeys)
        {
            backend.Keys.Clear();
            backend.Keys.Add(name);
            var result = Input(overlay, true, InputChord.FromKey(key));
            Assert.IsFalse(result.DismissHandled, $"{name} must not dismiss while editing");
            Assert.IsTrue(result.DismissReserved, $"{name} must be reserved to the text field");
            Assert.AreEqual(UiDismissOutcome.UiConsumed, Decide(true, result),
                "a text-reserved chord must not fall back to pause/resume");
            Assert.IsTrue(lua.Global.GetValue("window").Table.Get("visible").Boolean);
            Assert.IsTrue(overlay.ConsumedTextInput);
        }

        lua.Global.DoString("editorText = area:GetText()");
        StringAssert.Contains(lua.Global.GetValue("editorText").String, "\n",
            "protected edit keys must still reach the TextArea");

        backend.Keys.Clear();
        var escape = Input(overlay, true, InputChord.FromKey(KeyboardKey.Escape));
        Assert.IsTrue(escape.DismissHandled, "Escape still dismisses the contextual layer while editing");
        Assert.IsFalse(lua.Global.GetValue("window").Table.Get("visible").Boolean);
    }

    [TestMethod]
    public void MouseDismissDoesNotClickThroughOrLeavePointerCaptured()
    {
        var backend = new ScriptedScreenBackend
        {
            MouseX = 10,
            MouseY = 10,
            Down = true,
            Pressed = true,
        };
        using var lua = NewHostLua(out var overlay, backend);
        lua.Global.DoString("""
            local UI = require('lib.LunarUI')
            clicks = 0
            lower = UI.Window({ name = 'lower', visible = true, style = { width = 200, height = 200 } })
            lower:On('PointerDown', function() clicks = clicks + 1 end)
            top = UI.Window({ name = 'top', visible = true, style = { width = 100, height = 100 } })
            Screen.AddRoot(lower)
            Screen.AddRoot(top)
            """);

        var mouse = InputChord.FromMouse(MouseButton.Left);
        var dismissed = Input(overlay, true, mouse);
        Assert.IsTrue(dismissed.DismissHandled);
        Assert.IsFalse(lua.Global.GetValue("top").Table.Get("visible").Boolean);
        Assert.AreEqual(0d, lua.Global.GetValue("clicks").Number,
            "the closing click must not reach the window beneath it");
        Assert.IsFalse(overlay.ConsumedPointer, "suppressed pointer state must not stay captured");

        backend.Down = false;
        backend.Pressed = false;
        backend.Released = true;
        Input(overlay, false, null);
        Assert.AreEqual(0d, lua.Global.GetValue("clicks").Number, "release must not synthesize a click");

        backend.Down = true;
        backend.Pressed = true;
        backend.Released = false;
        Input(overlay, false, null);
        Assert.AreEqual(1d, lua.Global.GetValue("clicks").Number,
            "a later fresh click still reaches the lower window");
    }

    [TestMethod]
    public void PointerPressConsumptionDistinguishesLeftPressFromRightHover()
    {
        var backend = new ScriptedScreenBackend { MouseX = 10, MouseY = 10 };
        using var lua = NewHostLua(out var overlay, backend);
        lua.Global.DoString("""
            local UI = require('lib.LunarUI')
            hud = UI.Panel({ name = 'hud', visible = true, style = { width = 200, height = 200 } })
            Screen.AddRoot(hud)
            """);

        var rightChord = InputChord.FromMouse(MouseButton.Right);
        var rightHover = Input(overlay, true, rightChord);
        Assert.IsTrue(rightHover.ConsumedPointer, "the pointer is over non-dismissible UI");
        Assert.IsFalse(rightHover.PointerPressConsumed,
            "hovering UI is not a right-button press because LunarUI only handles left");
        Assert.AreEqual(UiDismissOutcome.Pause, DecidePointer(true, rightChord, rightHover, paused: false));

        backend.Down = true;
        backend.Pressed = true;
        var leftChord = InputChord.FromMouse(MouseButton.Left);
        var leftPress = Input(overlay, true, leftChord);
        Assert.IsTrue(leftPress.PointerPressConsumed, "the left press was handled by UI");
        Assert.AreEqual(UiDismissOutcome.UiConsumed, DecidePointer(true, leftChord, leftPress, paused: true),
            "a left click that resumed the pause menu must not immediately re-pause");
    }

    [TestMethod]
    public void DismissSkipsNoOpLayersAndUsesWindowCloseOverride()
    {
        var script = NewLua();
        script.DoString("""
            local UI = require('lib.LunarUI')
            closed, closeReasons = {}, {}
            real = UI.Window({ name = 'real', visible = true })
            real:On('Closed', function() closed[#closed + 1] = 'real' end)
            noop = UI.Panel({ name = 'noop', dismissible = true, visible = true, style = { zIndex = 50 } })
            custom = UI.Window({ name = 'custom', visible = true, style = { zIndex = 60 } })
            function custom:Close(reason)
                closeReasons[#closeReasons + 1] = reason or 'close'
                self:SetVisible(false)
            end
            local draw = { fill = function() end, border = function() end, text = function() end,
                measure = function(s, size) return #tostring(s) * (size or 12) * 0.5, size or 12 end,
                clip = function() return true end, unclip = function() end, clipStack = true }
            ctx = UI.Context({ renderer = draw })
            roots = { real, noop, custom }
            function dismiss() return ctx:DismissTop(roots) end
            function lastClosed() return closed[#closed] or '' end
            function firstReason() return closeReasons[1] or '' end
            """);

        Assert.IsTrue(Dismiss(script), "a Window consumes even through a Close override");
        Assert.AreEqual("dismiss", script.Globals.Get("firstReason").Function.Call().String);
        Assert.IsFalse(script.Globals.Get("custom").Table.Get("visible").Boolean);

        Assert.IsTrue(Dismiss(script), "a dismissible no-op must fall through");
        Assert.AreEqual("real", LastClosed(script), "the real window below the no-op closes");
        Assert.IsFalse(Dismiss(script));
    }

    [TestMethod]
    public void DismissCaptureLapsesWithOwnerAndOnClearRoots()
    {
        using var lua = NewHostLua(out var overlay);
        lua.Global.DoString("""
            local UI = require('lib.LunarUI')
            owner = UI.Window({ name = 'owner', visible = true, style = { zIndex = 10 } })
            target = UI.Window({ name = 'target', visible = true, style = { zIndex = 5 } })
            Screen.AddRoot(owner)
            Screen.AddRoot(target)
            Screen.PushDismissCapture(function() return true end, owner)
            """);

        Assert.IsTrue(Input(overlay, true, InputChord.FromKey(KeyboardKey.Escape)).DismissHandled);
        Assert.IsTrue(lua.Global.GetValue("target").Table.Get("visible").Boolean,
            "an owner-scoped capture consumes before lower windows");

        lua.Global.DoString("owner:SetVisible(false)");
        Assert.IsTrue(Input(overlay, true, InputChord.FromKey(KeyboardKey.Escape)).DismissHandled);
        Assert.IsFalse(lua.Global.GetValue("target").Table.Get("visible").Boolean,
            "hiding the owner releases its capture");

        lua.Global.DoString("""
            local UI = require('lib.LunarUI')
            other = UI.Window({ name = 'other', visible = true })
            Screen.AddRoot(other)
            Screen.PushDismissCapture(function() return true end)
            Screen.ClearRoots()
            Screen.AddRoot(other)
            other:SetVisible(true)
            """);
        Assert.IsTrue(Input(overlay, true, InputChord.FromKey(KeyboardKey.Escape)).DismissHandled);
        Assert.IsFalse(lua.Global.GetValue("other").Table.Get("visible").Boolean,
            "Screen.ClearRoots drops orphaned captures");

        lua.Global.DoString("""
            local UI = require('lib.LunarUI')
            target2 = UI.Window({ name = 'target2', visible = true })
            hiddenParent = UI.Panel({ name = 'hidden_parent', visible = false })
            hiddenOwner = UI.Window({ name = 'hidden_owner', visible = true, style = { width = 50, height = 50 } })
            hiddenParent:Add(hiddenOwner)
            Screen.AddRoot(hiddenParent)
            Screen.AddRoot(target2)
            Screen.PushDismissCapture(function() return true end, hiddenOwner)
            Screen.PushDismissCapture(function() return true end, 'not-an-element')
            Screen.PushDismissCapture(function() return true end, {})
            """);
        Assert.IsTrue(Input(overlay, true, InputChord.FromKey(KeyboardKey.Escape)).DismissHandled);
        Assert.IsFalse(lua.Global.GetValue("target2").Table.Get("visible").Boolean,
            "hidden ancestors and non-element owners must not keep a capture active");

        lua.Global.DoString("""
            local UI = require('lib.LunarUI')
            target3 = UI.Window({ name = 'target3', visible = true })
            Screen.AddRoot(target3)
            unscopedUnsub = Screen.PushDismissCapture(function() return true end)
            """);
        Assert.IsTrue(Input(overlay, true, InputChord.FromKey(KeyboardKey.Escape)).DismissHandled);
        Assert.IsTrue(lua.Global.GetValue("target3").Table.Get("visible").Boolean,
            "an explicitly unscoped capture stays active until unsubscribed");
        lua.Global.DoString("unscopedUnsub()");
        Assert.IsTrue(Input(overlay, true, InputChord.FromKey(KeyboardKey.Escape)).DismissHandled);
        Assert.IsFalse(lua.Global.GetValue("target3").Table.Get("visible").Boolean);
    }

    [TestMethod]
    public void PausedSettingsCaptureConsumesDismissAndUnconsumedPressFallsBack()
    {
        using var lua = NewHostLua(out var overlay);
        lua.Global.DoString("""
            Settings = {
                Get = function() return nil end,
                Set = function() return true end,
                Save = function() return true end,
                Reset = function() return true end,
                GetKeyBindings = function() return { move_forward = 'W' } end,
                PollPressedChord = function() return nextChord end,
            }
            nextChord = nil
            settingsMenu = require('GUI.SettingsMenu')
            settingsMenu.Open()
            local function findText(el, text)
                if el.text == text then return el end
                for _, child in ipairs(el.children) do
                    local found = findText(child, text)
                    if found then return found end
                end
            end
            findText(settingsMenu._window, 'Controls'):Emit('Click')
            local bind = findText(settingsMenu._window, 'W')
            assert(bind, 'controls tab must expose the move_forward binding')
            bind:Emit('Click')
            assert(settingsMenu._listeningAction == 'move_forward')
            """);

        var captured = Input(overlay, true, InputChord.FromKey(KeyboardKey.J));
        Assert.IsTrue(captured.DismissHandled,
            "a printable chord still feeds captures/rebinds when no text field is typing");
        Assert.AreEqual(UiDismissOutcome.UiConsumed, Decide(true, captured, paused: true, gameplaySuppressed: true));
        Assert.IsTrue(lua.Global.GetValue("settingsMenu").Table.Get("_window").Table.Get("visible").Boolean,
            "the settings window stays open while capturing a rebind");

        // The Settings rebind poller still runs in the render hook pass and consumes the
        // captured chord, releasing the dismiss capture without closing the window.
        lua.Global.DoString("nextChord = 'J'");
        overlay.RenderFrame();
        Assert.IsTrue(lua.Global.GetValue("settingsMenu").Table.Get("_listeningAction").IsNil());
        Assert.IsTrue(lua.Global.GetValue("settingsMenu").Table.Get("_window").Table.Get("visible").Boolean);

        lua.Global.DoString("settingsMenu.Destroy()");

        Assert.AreEqual(UiDismissOutcome.Resume,
            Decide(true, Input(overlay, true, InputChord.FromKey(KeyboardKey.Escape)),
                paused: true, gameplaySuppressed: true));
        Assert.AreEqual(UiDismissOutcome.Pause,
            Decide(true, Input(overlay, true, InputChord.FromKey(KeyboardKey.Escape)),
                paused: false, gameplaySuppressed: false));
        Assert.AreEqual(UiDismissOutcome.Ignored, Decide(false, ScreenUiInputResult.None),
            "UI must not be consulted when the dismiss action was not pressed");
    }

    [TestMethod]
    public void RenderAllocationDiagnosticsSeparateHooksLayoutAndDrawing()
    {
        using var lua = NewHostLua(out var overlay);
        lua.Global.DoString("""
            local UI = require('lib.LunarUI')
            Screen.OnDraw(function() before = (before or 0) + 1 end)
            Screen.OnDraw(function() after = (after or 0) + 1 end, true)
            Screen.AddRoot(UI.Panel({ style = { width = 120, height = 80 } }))
            """);
        overlay.RenderFrame();
        Assert.AreEqual(0, overlay.RenderAllocationSamples.Count);
        overlay.ProfileRenderAllocations = true;
        overlay.RenderFrame();
        var samples = overlay.RenderAllocationSamples;
        CollectionAssert.AreEqual(new[] { "hook.before", "ui.layout", "ui.render", "hook.after" },
            samples.Select(s => s.Phase).ToArray());
        Assert.AreNotEqual(samples[0].HookId, samples[3].HookId);
        Assert.IsTrue(samples.All(s => s.Bytes >= 0));
        Assert.AreEqual(2d, lua.Global.GetValue("before").Number);
        Assert.AreEqual(2d, lua.Global.GetValue("after").Number);
        overlay.ProfileRenderAllocations = false;
        overlay.RenderFrame();
        Assert.AreEqual(0, overlay.RenderAllocationSamples.Count);
    }

    [TestMethod]
    public void RenderFrameCatchesLuaDrawErrors()
    {
        var backend = new ScriptedScreenBackend();
        using var lua = NewHostLua(out var overlay, backend);
        lua.Global.DoString("""
            local UI = require('lib.LunarUI')
            window = UI.Window({ name = 'throwing_draw', visible = true })
            function window:Draw(ctx) error('draw boom') end
            window:On('ViewportResize', function() error('resize boom') end)
            Screen.AddRoot(window)
            """);
        overlay.RenderFrame();
        backend.Width = 1000; // force a ViewportResize event, which also throws
        overlay.RenderFrame();
    }

    [TestMethod]
    public void DismissCapturePrecedesWindowsAndCanBeReleased()
    {
        using var lua = NewHostLua(out var overlay);

        lua.Global.DoString("""
            local UI = require('lib.LunarUI')
            window = UI.Window({ name = 'capture_target', visible = true, style = { width = 120, height = 80 } })
            Screen.AddRoot(window)
            captureCalls = 0
            captureUnsub = Screen.PushDismissCapture(function()
                captureCalls = captureCalls + 1
                return true
            end)
            """);

        Assert.IsTrue(Input(overlay, true, InputChord.FromKey(KeyboardKey.Escape)).DismissHandled);
        Assert.AreEqual(1d, lua.Global.GetValue("captureCalls").Number);
        Assert.IsTrue(lua.Global.GetValue("window").Table.Get("visible").Boolean,
            "a capture must defer window dismissal (e.g. Settings rebind listening)");

        lua.Global.DoString("captureUnsub()");
        Assert.IsTrue(Input(overlay, true, InputChord.FromKey(KeyboardKey.Escape)).DismissHandled);
        Assert.IsFalse(lua.Global.GetValue("window").Table.Get("visible").Boolean,
            "released captures no longer consume the intent");
    }

    [TestMethod]
    public void DismissedWindowRunsClosedLifecycleAndClearsFocus()
    {
        using var lua = NewHostLua(out var overlay);

        lua.Global.DoString("""
            local UI = require('lib.LunarUI')
            closedCount = 0
            window = UI.Window({ name = 'lifecycle', visible = true, style = { width = 120, height = 80 } })
            field = window:Input({ name = 'field' })
            window:On('Closed', function()
                closedCount = closedCount + 1
                Screen.ClearFocus()
            end)
            Screen.AddRoot(window)
            Screen.Focus(field)
            """);

        Assert.IsTrue(overlay.ConsumedTextInput, "focusing a text input claims the text input token");
        Assert.IsTrue(Input(overlay, true, InputChord.FromKey(KeyboardKey.Escape)).DismissHandled);

        Assert.AreEqual(1d, lua.Global.GetValue("closedCount").Number, "dismiss must emit Closed exactly once");
        Assert.IsFalse(lua.Global.GetValue("window").Table.Get("visible").Boolean);
        Assert.IsFalse(overlay.ConsumedTextInput, "Closed lifecycle must release focused text input state");
    }

    [TestMethod]
    public void SettingsRebindCaptureConsumesDismissUntilCancelled()
    {
        var script = NewLua();
        script.DoString("""
            capturedDismiss = {}
            onDrawHooks = {}
            nextChord = nil
            Settings = {
                Get = function() return nil end,
                Set = function() return true end,
                Save = function() return true end,
                Reset = function() return true end,
                GetKeyBindings = function() return { move_forward = 'W' } end,
                PollPressedChord = function() return nextChord end,
            }
            Screen = {
                AddRoot = function() end,
                RemoveRoot = function() end,
                OnDraw = function(fn)
                    onDrawHooks[#onDrawHooks + 1] = fn
                    return function() end
                end,
                PushDismissCapture = function(fn)
                    capturedDismiss[#capturedDismiss + 1] = fn
                    return function()
                        for i, v in ipairs(capturedDismiss) do
                            if v == fn then table.remove(capturedDismiss, i); break end
                        end
                    end
                end,
            }

            local SettingsMenu = require('GUI.SettingsMenu')
            SettingsMenu.Open()

            local function findText(el, text)
                if el.text == text then return el end
                for _, child in ipairs(el.children) do
                    local found = findText(child, text)
                    if found then return found end
                end
            end

            findText(SettingsMenu._window, 'Controls'):Emit('Click')
            local bindButton = findText(SettingsMenu._window, 'W')
            assert(bindButton, 'controls tab must expose the move_forward binding')
            bindButton:Emit('Click')

            assert(SettingsMenu._listeningAction == 'move_forward')
            assert(#capturedDismiss == 1)
            -- A dismiss press while listening must not close Settings.
            assert(capturedDismiss[1]() == true)
            assert(SettingsMenu.IsOpen())

            -- The existing rebind poller consumes Escape to cancel and releases the capture.
            nextChord = 'Escape'
            for _, hook in ipairs(onDrawHooks) do hook() end
            assert(SettingsMenu._listeningAction == nil)
            assert(#capturedDismiss == 0)
            assert(SettingsMenu.IsOpen())
            SettingsMenu.Close()
            """);
    }

    [TestMethod]
    public void ConsoleClosesWithoutFocusAndReleasesItsLease()
    {
        var script = NewLua();
        script.DoString("""
            local UI = require('lib.LunarUI')
            local roots, leases, focused = {}, 0, nil
            Screen = {
                GetWidth = function() return 1280 end,
                GetHeight = function() return 720 end,
                AddRoot = function(root) roots[#roots + 1] = root end,
                RemoveRoot = function() end,
                Focus = function(el) focused = el end,
                ClearFocus = function() focused = nil end,
                Cursor = { BindToken = function() end },
            }
            Tokens = {
                Create = function()
                    return { Acquire = function()
                        leases = leases + 1
                        return function() leases = leases - 1 end
                    end }
                end,
            }
            Input = {
                RegisterPressAction = function() return function() end end,
                Suppress = { BindToken = function() end, IsActive = function() return false end },
            }
            local Console = require('GUI.Console')
            Console.Init({ visible = true })
            assert(Console.IsOpen() and #roots == 1 and leases == 1)

            Screen.ClearFocus()
            assert(focused == nil, 'dismissal must not depend on the command input owning focus')
            local draw = { fill = function() end, border = function() end, text = function() end,
                measure = function(s, size) return #tostring(s) * (size or 12) * 0.5, size or 12 end,
                clip = function() return true end, unclip = function() end, clipStack = true }
            local ctx = UI.Context({ renderer = draw })
            assert(ctx:DismissTop(roots))
            assert(not Console.IsOpen())
            assert(leases == 0, 'Closed lifecycle must release the console lease')
            Console.Destroy()
            """);
    }

    [TestMethod]
    public void ReservedDismissChordIsOneActionPerChordAndBlocksRawQueries()
    {
        var backend = new ScriptedKeyBackend();
        var registry = new KeyBindingRegistry(backend);
        registry.RegisterBinding("ui_dismiss", KeyboardKey.J);
        registry.RegisterBinding("toggle_console", KeyboardKey.J);
        registry.RegisterBinding("cursor_toggle", KeyboardKey.J);
        int toggles = 0;
        registry.RegisterPressAction("toggle_console", () => { toggles++; return true; },
            priority: 100, suppressible: false);
        backend.Pressed.Add(KeyboardKey.J);

        registry.BeginFrame();
        registry.ReservePressChord(InputChord.FromKey(KeyboardKey.J));
        registry.Update();

        Assert.AreEqual(0, toggles, "a UI-reserved chord must not dispatch same-chord actions");
        Assert.IsFalse(registry.WasPressed("toggle_console"));
        Assert.IsFalse(registry.WasPressed("cursor_toggle"));
        Assert.IsFalse(registry.WasPressed("ui_dismiss"));

        registry.BeginFrame();
        registry.Update();
        Assert.AreEqual(1, toggles, "without a reservation the action still runs");
        Assert.IsTrue(registry.WasPressed("cursor_toggle"),
            "normal press-handler claims remain scoped to Update and do not hide raw queries");
    }

    [TestMethod]
    public void PressHandlerClaimsUsePrimaryKeyModifierSpecificity()
    {
        var backend = new ScriptedKeyBackend();
        var registry = new KeyBindingRegistry(backend);
        registry.RegisterBinding("ctrl_action", "Ctrl+Z");
        registry.RegisterBinding("plain_action", "Z");
        int ctrlCalls = 0, plainCalls = 0;
        registry.RegisterPressAction("ctrl_action", () => { ctrlCalls++; return true; }, priority: 10);
        registry.RegisterPressAction("plain_action", () => { plainCalls++; return true; }, priority: 0);
        backend.Down.Add(KeyboardKey.LeftControl);
        backend.Pressed.Add(KeyboardKey.Z);

        registry.Update();

        Assert.AreEqual(1, ctrlCalls);
        Assert.AreEqual(0, plainCalls,
            "a Ctrl+Z press claim still claims the primary Z key for this Update, as before");
    }

    [TestMethod]
    public void FrameReservationUsesPrimaryKeyButNormalClaimsDoNotBlockHoldOrRelease()
    {
        var backend = new ScriptedKeyBackend();
        var registry = new KeyBindingRegistry(backend);
        registry.RegisterBinding("ctrl_action", "Ctrl+Z");
        registry.RegisterBinding("z_press", "Z");
        registry.RegisterBinding("z_hold", "Z");
        registry.RegisterBinding("z_release", "Z");
        int ctrlCalls = 0, holdCalls = 0, releaseCalls = 0;
        registry.RegisterPressAction("ctrl_action", () => { ctrlCalls++; return true; });
        registry.RegisterPressAction("z_press", () => true);
        registry.RegisterHoldAction("z_hold", () => { holdCalls++; return true; });
        registry.RegisterReleaseAction("z_release", () => { releaseCalls++; return true; });
        backend.Down.Add(KeyboardKey.LeftControl);
        backend.Down.Add(KeyboardKey.Z);
        backend.Pressed.Add(KeyboardKey.Z);
        backend.Released.Add(KeyboardKey.Z);

        registry.BeginFrame();
        registry.ReservePressChord(InputChord.FromKey(KeyboardKey.Z));
        registry.Update();
        Assert.AreEqual(0, ctrlCalls, "a reserved primary key blocks modifier variants in Update");
        Assert.AreEqual(0, holdCalls, "reservation blocks hold handlers for that primary key");
        Assert.AreEqual(0, releaseCalls, "reservation blocks release handlers for that primary key");
        Assert.IsFalse(registry.WasPressed("ctrl_action"),
            "reservation blocks raw queries for modifier variants of the primary key");

        registry.BeginFrame();
        registry.Update();
        Assert.AreEqual(1, ctrlCalls);
        Assert.AreEqual(1, holdCalls,
            "normal press-handler claims must not suppress unrelated hold handlers");
        Assert.AreEqual(1, releaseCalls,
            "normal press-handler claims must not suppress unrelated release handlers");
    }

    [TestMethod]
    public void UnconsumedDismissFallsBackToPauseAndResumeOnly()
    {
        Assert.AreEqual(UiDismissOutcome.Ignored, UiDismiss.Resolve(false, false, false, false));
        Assert.AreEqual(UiDismissOutcome.UiConsumed, UiDismiss.Resolve(true, true, false, false));
        Assert.AreEqual(UiDismissOutcome.UiConsumed, UiDismiss.Resolve(true, true, true, true));
        Assert.AreEqual(UiDismissOutcome.Pause, UiDismiss.Resolve(true, false, false, false));
        Assert.AreEqual(UiDismissOutcome.Ignored, UiDismiss.Resolve(true, false, false, true));
        Assert.AreEqual(UiDismissOutcome.Resume, UiDismiss.Resolve(true, false, true, true),
            "resuming must still work while pause suppression is active");

        Assert.IsTrue(UiDismiss.IsTextProducing(InputChord.FromKey(KeyboardKey.J)));
        Assert.IsTrue(UiDismiss.IsTextProducing(InputChord.FromKey(KeyboardKey.J, shift: true)));
        Assert.IsFalse(UiDismiss.IsTextProducing(InputChord.FromKey(KeyboardKey.J, ctrl: true)));
        Assert.IsTrue(UiDismiss.HasPrintableKey(InputChord.FromKey(KeyboardKey.J, ctrl: true)));
        Assert.IsFalse(UiDismiss.IsTextProducing(InputChord.FromKey(KeyboardKey.Escape)));
        Assert.IsFalse(UiDismiss.IsTextProducing(InputChord.FromMouse(MouseButton.Left)));

        Assert.IsFalse(UiDismiss.ShouldStayInTextEditing(InputChord.FromKey(KeyboardKey.Escape)));
        Assert.IsTrue(UiDismiss.ShouldStayInTextEditing(InputChord.FromKey(KeyboardKey.J)));
        Assert.IsTrue(UiDismiss.ShouldStayInTextEditing(InputChord.FromKey(KeyboardKey.Enter)));
        Assert.IsTrue(UiDismiss.ShouldStayInTextEditing(InputChord.FromKey(KeyboardKey.Tab)));
        Assert.IsTrue(UiDismiss.ShouldStayInTextEditing(InputChord.FromKey(KeyboardKey.Backspace)));
        Assert.IsTrue(UiDismiss.ShouldStayInTextEditing(InputChord.FromKey(KeyboardKey.Delete)));
        Assert.IsTrue(UiDismiss.ShouldStayInTextEditing(InputChord.FromKey(KeyboardKey.Left)));
        Assert.IsFalse(UiDismiss.ShouldStayInTextEditing(InputChord.FromKey(KeyboardKey.F5)));
        Assert.IsFalse(UiDismiss.ShouldStayInTextEditing(InputChord.FromKey(KeyboardKey.J, ctrl: true)));
        Assert.IsFalse(UiDismiss.ShouldStayInTextEditing(InputChord.FromMouse(MouseButton.Left)));
    }

    private static ScreenUiInputResult Input(ScreenOverlay overlay, bool pressed, InputChord? chord,
        bool cursorUnlocked = true)
    {
        var result = overlay.ProcessInput(cursorUnlocked, pressed, chord);
        overlay.BeginFrame();
        return result;
    }

    private static UiDismissOutcome Decide(bool pressed, ScreenUiInputResult result,
        bool paused = false, bool gameplaySuppressed = false)
        => UiDismiss.Resolve(pressed, result.DismissHandled || result.DismissReserved, paused, gameplaySuppressed);

    private static UiDismissOutcome DecidePointer(bool pressed, InputChord? chord, ScreenUiInputResult result,
        bool paused = false)
    {
        bool pointerDismiss = pressed && chord?.Mouse.HasValue == true;
        bool consumed = result.DismissHandled || result.DismissReserved
            || (pointerDismiss && result.PointerPressConsumed);
        return UiDismiss.Resolve(pressed, consumed, paused, gameplaySuppressed: false);
    }

    private static bool Dismiss(Script script)
        => script.Globals.Get("dismiss").Function.Call().Boolean;

    private static string LastClosed(Script script)
        => script.Globals.Get("lastClosed").Function.Call().String;
}
