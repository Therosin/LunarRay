using LunarRay.Core;
using LunarRay.Core.Persistence;
using LunarRay.Lua;
using Raylib_cs;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class HotbarPageInputTests
{
    private sealed class Backend : IInputBackend
    {
        public float Wheel;
        public HashSet<KeyboardKey> Down { get; } = [];
        public HashSet<KeyboardKey> Pressed { get; } = [];
        public bool IsKeyDown(KeyboardKey key) => Down.Contains(key);
        public bool IsKeyPressed(KeyboardKey key) => Pressed.Contains(key);
        public bool IsKeyReleased(KeyboardKey key) => false;
        public bool IsMouseButtonDown(MouseButton button) => false;
        public bool IsMouseButtonPressed(MouseButton button) => false;
        public bool IsMouseButtonReleased(MouseButton button) => false;
        public float GetMouseWheelMove() => Wheel;
    }

    private static LuaState CreateHost(Backend backend, out KeyBindingRegistry keys)
    {
        var lua = CoreGameplaySystemsTests.CreateHostLua();
        keys = new KeyBindingRegistry(backend);
        keys.BindLua(lua);
        new PlayerDataStore().BindLua(lua);
        for (int i = 1; i <= 9; i++)
            Assert.IsTrue(keys.RegisterBinding("palette_" + i, i.ToString()));
        lua.Global.DoString("""
            Screen = {
                IsCursorUnlocked = function() return free end,
                IsPointerOverUI = function() return over end,
            }
            World = { IsEditMode = function() return editing end }
            shared = require('Core.HotbarSystem')
            bar = require('Core.Hotbar')
            actor = 'player:One'
            function page() return bar.GetPage(actor) end
            function slot() return bar.GetActiveIndex(actor) end
            """);
        return lua;
    }

    [TestMethod]
    public void CtrlWheelAndNumbersClaimInputAndPreserveProfilePagesAndSlots()
    {
        var backend = new Backend();
        using var lua = CreateHost(backend, out var keys);
        lua.Global.DoString("""
            bar.Init({pageCount = 3})
            shared.Acquire('inventory', actor)
            shared.Acquire('build', actor)
            bar.Select(actor, 4)
            changes = 0
            bar.OnChanged(function() changes = changes + 1 end)
            """);
        backend.Down.Add(KeyboardKey.LeftControl);
        backend.Wheel = 2;
        keys.Update();
        Assert.IsTrue(keys.HandledAny);
        lua.Global.DoString("assert(page() == 3 and slot() == 1 and changes == 2); bar.Select(actor, 7)");
        backend.Wheel = 0;
        backend.Pressed.Add(KeyboardKey.One);
        keys.Update();
        Assert.IsTrue(keys.HandledAny);
        lua.Global.DoString("assert(page() == 1 and slot() == 4); before = changes");
        keys.Update(); // Selecting the current page must still claim Ctrl+1 from palette_1.
        Assert.IsTrue(keys.HandledAny);
        lua.Global.DoString("assert(page() == 1 and slot() == 4 and changes == before)");
        backend.Pressed.Clear();
        backend.Pressed.Add(KeyboardKey.Three);
        keys.Update();
        lua.Global.DoString("""
            assert(page() == 3 and slot() == 7)
            bar.SetProfile(actor, 'build')
            assert(page() == 1 and slot() == 1)
            """);
        backend.Pressed.Clear();
        backend.Wheel = -1;
        keys.Update();
        lua.Global.DoString("""
            assert(page() == 3 and slot() == 1)
            bar.Select(actor, 6)
            bar.SetProfile(actor, 'default')
            assert(page() == 3 and slot() == 7)
            bar.SetProfile(actor, 'build')
            assert(page() == 3 and slot() == 6)
            """);
        backend.Down.Clear();
        backend.Wheel = -1;
        keys.Update();
        lua.Global.DoString("assert(page() == 3 and slot() == 7)");
        backend.Wheel = 0;
        backend.Pressed.Add(KeyboardKey.Two);
        keys.Update();
        lua.Global.DoString("assert(page() == 3 and slot() == 2); shared.Release('build'); shared.Release('inventory')");
    }

    [TestMethod]
    public void CountChangesAddAndRemoveOnlyAvailableActions()
    {
        var backend = new Backend();
        using var lua = CreateHost(backend, out var keys);
        lua.Global.DoString("shared.Acquire('one', actor); shared.Acquire('two', actor)");
        Assert.IsFalse(keys.TryGetBinding("hotbar_page_next", out _));
        Assert.IsFalse(keys.TriggerActionPress("hotbar_page1"));
        backend.Wheel = -1;
        backend.Down.Add(KeyboardKey.LeftControl);
        keys.Update();
        lua.Global.DoString("assert(page() == 1 and slot() == 2); bar.Init({pageCount = 3})");
        Assert.IsTrue(keys.TryGetBinding("hotbar_page_next", out var next));
        Assert.AreEqual("Ctrl+MouseWheelUp", next.ToString());
        Assert.IsTrue(keys.TryGetBinding("hotbar_page_prev", out var prev));
        Assert.AreEqual("Ctrl+MouseWheelDown", prev.ToString());
        Assert.IsTrue(keys.TryGetBinding("hotbar_page3", out var third));
        Assert.IsTrue(KeyBindingRegistry.TryParseChord("Ctrl+3", out var expectedThird));
        Assert.AreEqual(expectedThird, third);
        Assert.IsFalse(keys.TryGetBinding("hotbar_page4", out _));
        backend.Wheel = 2;
        keys.Update();
        lua.Global.DoString("assert(page() == 3); bar.Init({pageCount = 2})");
        Assert.IsFalse(keys.TryGetBinding("hotbar_page3", out _));
        Assert.IsFalse(keys.TriggerActionPress("hotbar_page3"));
        Assert.IsTrue(keys.TryGetBinding("hotbar_page2", out _));
        lua.Global.DoString("assert(page() == 2); bar.Init({pageCount = 12})");
        Assert.IsTrue(keys.TryGetBinding("hotbar_page9", out _));
        Assert.IsFalse(keys.TryGetBinding("hotbar_page10", out _));
        lua.Global.DoString("assert(page() == 3); bar.Init({pageCount = 1})");
        Assert.IsFalse(keys.TryGetBinding("hotbar_page_next", out _));
        Assert.IsFalse(keys.TryGetBinding("hotbar_page1", out _));
        Assert.IsFalse(keys.TriggerActionPress("hotbar_page_next"));
        lua.Global.DoString("bar.Init({pageCount = 3}); shared.Release('one')");
        Assert.IsTrue(keys.TryGetBinding("hotbar_page3", out _));
        lua.Global.DoString("shared.Release('two')");
        Assert.IsFalse(keys.TryGetBinding("hotbar_page3", out _));
        Assert.IsFalse(keys.TriggerActionPress("hotbar_page_next"));
        lua.Global.DoString("bar.Init({pageCount = 4})");
        Assert.IsFalse(keys.TryGetBinding("hotbar_page4", out _));
    }

    [TestMethod]
    public void OverridesAndReplacedFallbackBindingsSurviveOwnerLifecycle()
    {
        var backend = new Backend();
        using var lua = CreateHost(backend, out var keys);
        Assert.IsTrue(keys.RegisterBinding("hotbar_page_prev", "J"));
        Assert.IsTrue(keys.RegisterBinding("hotbar_page3", "K"));
        for (int i = 0; i < 2; i++)
        {
            lua.Global.DoString("""
                bar.Init({pageCount = 3})
                shared.Acquire('one', actor); shared.Acquire('two', actor); shared.Acquire('one', actor)
                bar.SetPage(actor, 1)
                """);
            backend.Pressed.Add(KeyboardKey.J);
            keys.Update();
            lua.Global.DoString("assert(page() == 3); shared.Release('one')");
            backend.Pressed.Clear();
            backend.Pressed.Add(KeyboardKey.K);
            keys.Update();
            Assert.IsTrue(keys.HandledAny);
            lua.Global.DoString("assert(page() == 3); bar.Init({pageCount = 2})");
            Assert.IsTrue(keys.TryGetBinding("hotbar_page3", out var configuredPage));
            Assert.AreEqual("K", configuredPage.ToString());
            Assert.IsFalse(keys.TriggerActionPress("hotbar_page3"));
            lua.Global.DoString("bar.Init({pageCount = 3})");
            Assert.IsTrue(keys.RegisterBinding("hotbar_page_next", "L"));
            lua.Global.DoString("shared.Release('two')");
            Assert.IsFalse(keys.TryGetBinding("hotbar_page1", out _));
            Assert.IsFalse(keys.TriggerActionPress("hotbar_page_prev"));
            Assert.IsTrue(keys.TryGetBinding("hotbar_page_prev", out var previous));
            Assert.AreEqual("J", previous.ToString());
            Assert.IsTrue(keys.TryGetBinding("hotbar_page_next", out var replacement));
            Assert.AreEqual("L", replacement.ToString());
            backend.Pressed.Clear();
        }
    }

    [TestMethod]
    public void BlockingSuppressionAndReservationsPreventPageActions()
    {
        var backend = new Backend { Wheel = -1 };
        backend.Down.Add(KeyboardKey.LeftControl);
        using var lua = CreateHost(backend, out var keys);
        lua.Global.DoString("""
            bar.Init({pageCount = 3})
            shared.Acquire('one', actor, nil, false, function() return busy end)
            """);
        foreach (var flag in new[] { "busy", "editing", "free", "over" })
        {
            lua.Global.DoString($"{flag} = true");
            keys.Update();
            Assert.IsFalse(keys.HandledAny, flag);
            lua.Global.DoString($"assert(page() == 1 and slot() == 1); {flag} = false");
        }
        var token = Tokens.Create("page-input-" + Guid.NewGuid());
        keys.SuppressGate.BindToken(token);
        using (token.Acquire("test", "modal")) keys.Update();
        keys.BeginFrame();
        keys.ReserveWheel();
        keys.Update();
        lua.Global.DoString("assert(page() == 1 and slot() == 1)");
        backend.Wheel = 0;
        backend.Pressed.Add(KeyboardKey.Two);
        keys.ReservePressChord(InputChord.FromKey(KeyboardKey.Two));
        keys.Update();
        lua.Global.DoString("assert(page() == 1 and slot() == 1)");
        keys.Update();
        Assert.IsTrue(keys.HandledAny);
        lua.Global.DoString("assert(page() == 2 and slot() == 1); shared.Release('one')");
    }
}
