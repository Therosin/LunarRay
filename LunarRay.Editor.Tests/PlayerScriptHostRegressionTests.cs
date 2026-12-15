using LunarRay.Core;
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class PlayerScriptHostRegressionTests
{
    private const float StepDt = 1f / 60f;

    [TestMethod]
    public void DuplicatePlayerLabels_KeepIndependentControllerNamespaces()
    {
        LuaMainThread.MarkMainThread();
        using var lua = new LuaState();
        var first = new PlayerNode("same");
        var second = new PlayerNode("same");
        const string controller = """
            local count = 0
            function on_update(player, input, dt)
                count = count + 1
                player.x = count
            end
            """;
        Assert.IsTrue(first.BindLuaSource(lua, controller, controllerNamespaceKey: "same"));
        Assert.IsTrue(second.BindLuaSource(lua, controller, controllerNamespaceKey: "same"));
        first.Step(new PlayerInputSnapshot(), StepDt);
        first.Step(new PlayerInputSnapshot(), StepDt);
        second.Step(new PlayerInputSnapshot(), StepDt);
        Assert.AreEqual(2f, first.Position.X);
        Assert.AreEqual(1f, second.Position.X);
        first.ReleaseScript();
        second.Step(new PlayerInputSnapshot(), StepDt);
        Assert.AreEqual(2f, second.Position.X);
    }

    [TestMethod]
    public void ControllerListeners_AreReleasedWithoutRemovingVmListeners()
    {
        LuaMainThread.MarkMainThread();
        using var lua = new LuaState();
        int global = 0, controller = 0, failed = 0;
        lua.RegisterFunction("GlobalHit", new Action(() => global++));
        lua.RegisterFunction("ControllerHit", new Action(() => controller++));
        lua.RegisterFunction("FailedHit", new Action(() => failed++));
        lua.Execute("Log.OnMessage(function() GlobalHit() end)");
        var player = new PlayerNode("listener");
        Assert.IsTrue(player.BindLuaSource(lua, "function on_init(p) Log.OnMessage(function() ControllerHit() end) end"));
        Assert.IsNull(PlayerScriptHost.TryLoadFromSource(lua, "broken", "Log.OnMessage(function() FailedHit() end); error('bad')"));
        var logger = new Logger("listener-test");
        int beforeGlobal = global, beforeController = controller, beforeFailed = failed;
        logger.LogInfo("first");
        Assert.AreEqual(beforeGlobal + 1, global);
        Assert.AreEqual(beforeController + 1, controller);
        Assert.AreEqual(beforeFailed, failed);
        player.ReleaseScript();
        beforeGlobal = global; beforeController = controller;
        logger.LogInfo("second");
        Assert.AreEqual(beforeGlobal + 1, global);
        Assert.AreEqual(beforeController, controller);
    }

    [TestMethod]
    public void InitOnlyController_IsNotOperationalMovementController()
    {
        LuaMainThread.MarkMainThread();
        using var lua = new LuaState();
        var player = new PlayerNode("InitOnly");
        Assert.IsTrue(player.BindLuaSource(lua, "function on_init(player) end", "init_only.lua"));
        Assert.IsTrue(player.HasLuaScript);
        Assert.IsFalse(player.HasScriptedMovement);
    }

    [TestMethod]
    public void OperationalController_IsScriptedMovementController()
    {
        LuaMainThread.MarkMainThread();
        using var lua = new LuaState();
        var player = new PlayerNode("Operational");
        const string controller = """
            function on_init(player) end
            function on_update(player, input, dt)
                player.vx = 1.0
            end
            """;
        Assert.IsTrue(player.BindLuaSource(lua, controller, "operational.lua"));
        Assert.IsTrue(player.HasScriptedMovement);
    }

    [TestMethod]
    public void FailedUpdate_DisablesOperationalControllerWithoutSameStepFallback()
    {
        LuaMainThread.MarkMainThread();
        using var lua = new LuaState();
        var player = new PlayerNode("Failing");
        const string controller = """
            function on_init(player) end
            function on_update(player, input, dt)
                error("boom")
            end
            """;
        Assert.IsTrue(player.BindLuaSource(lua, controller, "failing.lua"));
        Assert.IsTrue(player.HasScriptedMovement);

        // The failing update must disable the controller for later steps.
        var input = new PlayerInputSnapshot { forward = 1f };
        var start = player.Position;
        player.Step(input, StepDt);
        Assert.IsFalse(player.HasScriptedMovement);
        Assert.AreEqual(start, player.Position);
        player.Step(input, StepDt);
        Assert.AreNotEqual(start, player.Position);
    }
}
