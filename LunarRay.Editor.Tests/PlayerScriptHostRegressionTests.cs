using LunarRay.Core;
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class PlayerScriptHostRegressionTests
{
    private const float StepDt = 1f / 60f;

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
        player.Step(new PlayerInputSnapshot(), StepDt);
        Assert.IsFalse(player.HasScriptedMovement);
    }
}
