using MoonSharp.Interpreter;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class WorldEditorLifecycleTests
{
    [TestMethod]
    public void ModuleLifecycleEnablesDisablesAndCleansUp()
    {
        var script = TestLua.CreateScript();
        script.DoString("""
            editMode = false
            frameRegistered = 0
            frameCancelled = 0
            togglePressed = false

            World = {
                Edit = {
                    IsAvailable = function() return true end,
                    IsLocalAuthority = function() return true end,
                    GetReach = function() return 64 end,
                    GetDefaultGridDepth = function() return 4 end,
                    GetSculptStep = function() return 0.125 end,
                    GetGridDepthRange = function() return { min = 2, max = 7 } end,
                    GetGridSize = function(d) return 16 / (2 ^ d) end,
                    GetHistory = function() return { undo = 0, redo = 0 } end,
                    Select = function() return nil end,
                    Inspect = function() return nil end,
                    Carve = function() return true end,
                },
                SetEditMode = function(v) editMode = v end,
                Preview = { Clear = function() end, SetSelection = function() return true end },
                RaycastFromCamera = function() return nil end,
            }
            Brushes = {
                GetQuickSlots = function() return { { label = 'stone', block = 'stone' } } end,
                GetRevision = function() return 1 end,
            }
            Tasks = {
                on_frame = function() frameRegistered = frameRegistered + 1; return 1 end,
                cancel = function() frameCancelled = frameCancelled + 1 end,
            }
            Input = {
                WasPressed = function(a) return a == 'toggle_edit' and togglePressed end,
                IsDown = function() return false end,
                GetMouseWheel = function() return 0 end,
                GetBinding = function() return nil end,
                Suppress = { IsActive = function() return false end },
            }
            Screen = {
                IsCursorUnlocked = function() return false end,
                IsPointerOverUI = function() return false end,
                IsTextInputActive = function() return false end,
                AddRoot = function() end,
                RemoveRoot = function() end,
            }
            Game = { IsPaused = function() return false end }
            Net = { IsClient = function() return false end }
            """);

        script.DoString("""
            local WE = require('Core.WorldEditor')
            assert(not WE.IsActive())

            WE.Init()
            WE.Init()
            assert(frameRegistered == 1, 'Init must be idempotent')

            togglePressed = true
            WE.Update()
            togglePressed = false
            assert(WE.IsActive() == true and editMode == true)

            WE.Update()
            assert(WE.GetState().brush.label == 'stone')

            WE.Disable()
            assert(WE.IsActive() == false and editMode == false)

            WE.Enable()
            assert(WE.IsActive() == true and editMode == true)
            WE.Shutdown()
            assert(WE.IsActive() == false and editMode == false)
            assert(frameCancelled == 1)

            WE.Init()
            assert(frameRegistered == 2)
            WE.Shutdown()
            WE.Shutdown()
            assert(frameCancelled == 2, 'Shutdown must be idempotent')
            """);
    }

    [TestMethod]
    public void ShutdownWithoutInitIsSafe()
    {
        var script = TestLua.CreateScript();
        script.DoString("""
            Tasks = { on_frame = function() return 1 end, cancel = function() end }
            Screen = { AddRoot = function() end, RemoveRoot = function() end }
            local WE = require('Core.WorldEditor')
            WE.Shutdown()
            WE.Shutdown()
            assert(not WE.IsActive())
            """);
    }
}
