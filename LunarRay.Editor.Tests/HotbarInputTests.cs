using LunarRay.Core;
using LunarRay.Core.Persistence;
using LunarRay.Lua;
using Raylib_cs;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class HotbarInputTests
{
    private readonly InputWheelBindingTests.WheelBackend _backend = new();

    private LuaState CreateHost(out KeyBindingRegistry keys)
    {
        var lua = CoreGameplaySystemsTests.CreateHostLua();
        keys = new KeyBindingRegistry(_backend);
        keys.BindLua(lua);
        new PlayerDataStore().BindLua(lua);
        lua.Global.DoString("""
            Screen = {
                IsCursorUnlocked = function() return free end,
                IsPointerOverUI = function() return over end,
            }
            World = { IsEditMode = function() return editing end }
            Tasks = {
                on_frame = function(fn) frame = fn; return 1 end,
                cancel = function() frame = nil end,
            }
            shared = require('Core.HotbarSystem')
            bar = require('Core.Hotbar')
            actor = 'player:One'
            function slot() return bar.GetActiveIndex(actor) end
            """);
        return lua;
    }

    [TestMethod]
    public void CompletedStepsWrapAndCycleOnlyTheSelectedProfile()
    {
        using var lua = CreateHost(out var keys);
        lua.Global.DoString("""
            shared.Acquire('inventory', actor)
            bar.SetProfile(actor, 'play')
            changes = {}
            bar.OnChanged(function(_, state) table.insert(changes, state.active) end)
            """);
        _backend.Wheel = .5f;
        keys.Update();
        Assert.IsFalse(keys.HandledAny);
        _backend.Wheel = 2.5f;
        keys.Update();
        Assert.IsTrue(keys.HandledAny);
        lua.Global.DoString("frame(); assert(table.concat(changes, ',') == '9,8,7')");
        _backend.Wheel = -3;
        keys.Update();
        lua.Global.DoString("""
            assert(table.concat(changes, ',') == '9,8,7,8,9,1')
            bar.SetProfile(actor, 'build')
            """);
        keys.Update();
        lua.Global.DoString("""
            assert(slot() == 4)
            bar.SetProfile(actor, 'play')
            assert(slot() == 1)
            shared.Release('inventory')
            """);
    }

    [TestMethod]
    public void OwnerAndEditorBlockingControlVisibilityWhileUiAndSuppressionGateInput()
    {
        using var lua = CreateHost(out var keys);
        lua.Global.DoString("""
            shared.Acquire('inventory', actor, nil, true)
            shared.Acquire('builder', actor, nil, false, function() return busy end)
            root = require('GUI.Hotbar').GetRoot()
            """);
        _backend.Wheel = -1;
        foreach (var flag in new[] { "busy", "editing", "free", "over" })
        {
            lua.Global.DoString($"{flag} = true; frame(); assert(root.visible == (not shared.IsBlocked()))");
            keys.Update();
            Assert.IsFalse(keys.HandledAny, flag);
            lua.Global.DoString($"{flag} = false; assert(slot() == 1)");
        }
        var token = Tokens.Create("hotbar-" + Guid.NewGuid());
        keys.SuppressGate.BindToken(token);
        using (token.Acquire("test", "modal")) keys.Update();
        keys.BeginFrame();
        keys.ReserveWheel();
        keys.Update();
        lua.Global.DoString("assert(slot() == 1); busy = true; shared.Release('builder'); frame(); assert(root.visible)");
        keys.Update();
        lua.Global.DoString("assert(slot() == 2); shared.Release('inventory'); assert(frame == nil and root.destroyed)");
    }

    [TestMethod]
    public void FirstAndLastOwnerManageHandlersAndPreserveOverrides()
    {
        using var lua = CreateHost(out var keys);
        keys.RegisterBinding("hotbar_slot_prev", KeyboardKey.J);
        for (int i = 0; i < 2; i++)
        {
            lua.Global.DoString("""
                shared.Acquire('one', actor)
                shared.Acquire('two', actor)
                shared.Acquire('one', actor)
                bar.Select(actor, 1)
                """);
            _backend.Wheel = 1;
            keys.Update();
            Assert.IsFalse(keys.HandledAny);
            lua.Global.DoString("shared.Release('one'); assert(slot() == 1)");
            _backend.Wheel = 0;
            _backend.Pressed = true;
            keys.Update();
            _backend.Pressed = false;
            lua.Global.DoString("assert(slot() == 9)");
            _backend.Wheel = -1;
            keys.Update();
            lua.Global.DoString("assert(slot() == 1); shared.Release('two')");
            Assert.IsFalse(keys.TryGetBinding("hotbar_slot_next", out _));
            Assert.IsTrue(keys.TryGetBinding("hotbar_slot_prev", out var configured));
            Assert.AreEqual(KeyboardKey.J, configured.Key);
            Assert.IsFalse(keys.TriggerActionPress("hotbar_slot_next"));
            Assert.IsFalse(keys.TriggerActionPress("hotbar_slot_prev"));
        }
    }
}
