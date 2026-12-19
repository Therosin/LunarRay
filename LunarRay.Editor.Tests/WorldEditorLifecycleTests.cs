using LunarRay.Core;
using Raylib_cs;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class WorldEditorLifecycleTests
{
    [TestMethod]
    public void WheelActionsResolveEachStepAndRespectEditorGates()
    {
        using var lua = CoreGameplaySystemsTests.CreateHostLua();
        var backend = new InputWheelBindingTests.WheelBackend();
        var keys = new KeyBindingRegistry(backend);
        keys.BindLua(lua);
        keys.RegisterBinding("edit_face_mode", KeyboardKey.F);
        lua.Global.DoString("""
            rays, edits = 0, {}
            World = {
                Edit = {
                    IsAvailable = function() return not unavailable end,
                    Select = function(hit, depth)
                        if not miss then return { nearestCorner = hit.id, depth = depth } end
                    end,
                    Carve = function(hit, depth) table.insert(edits, 'carve' .. hit.id) return true end,
                    Place = function(hit, depth) table.insert(edits, 'place' .. hit.id) return true end,
                },
                RaycastFromCamera = function() rays = rays + 1 return { id = rays } end,
                SetEditMode = function() end,
            }
            Net = {
                IsClient = function() return remote end,
                EditTerrainOp = function(op, done) table.insert(edits, op) done(true) end,
            }
            Screen = {
                IsCursorUnlocked = function() return free end,
                IsPointerOverUI = function() return over end,
                IsTextInputActive = function() return typing end,
            }
            Game = { IsPaused = function() return paused end }
            WE = require('Core.WorldEditor')
            WE.Init({showUI=false, depth=4})
            """);
        void Scroll(float delta)
        {
            backend.Wheel = delta;
            keys.Update();
        }
        Scroll(1);
        Assert.IsFalse(keys.HandledAny);
        lua.Global.DoString("assert(WE.Enable())");
        Scroll(.5f);
        Scroll(2.5f);
        Scroll(-1);
        lua.Global.DoString("assert(table.concat(edits, ',') == 'carve1,carve2,carve3,place4')");
        backend.Down.Add(KeyboardKey.RightControl);
        Scroll(4);
        Assert.IsTrue(keys.HandledAny);
        lua.Global.DoString("assert(#edits == 4 and WE.GetState().depth == 7 and WE._selection.depth == 7); free=true");
        Scroll(-2);
        lua.Global.DoString("assert(WE.GetState().depth == 5)");
        backend.Down.Clear();
        Scroll(1);
        foreach (var gate in new[] { "over", "typing", "paused", "unavailable", "miss" })
        {
            lua.Global.DoString($"free=false; {gate}=true");
            Scroll(-1);
            lua.Global.DoString($"{gate}=false; assert(#edits == 4)");
        }
        backend.Wheel = 1;
        keys.BeginFrame();
        keys.ReserveWheel();
        keys.Update();
        var token = Tokens.Create("editor-" + Guid.NewGuid());
        keys.SuppressGate.BindToken(token);
        using (token.Acquire("test", "modal")) Scroll(1);
        lua.Global.DoString("""
            assert(#edits == 4)
            remote=true
            WE.SelectTool(require('Core.WorldEditor.Tools').CORNER)
            """);
        Scroll(-2);
        lua.Global.DoString("""
            assert(edits[5].action == 'push_corner' and edits[5].depth == 5)
            assert(edits[6].corner == edits[5].corner + 1)
            """);
        backend.Down.Add(KeyboardKey.F);
        Scroll(1);
        lua.Global.DoString("assert(edits[7].action == 'push_face'); WE.Update(); assert(#edits == 7); WE.Disable()");
        Scroll(1);
        Assert.IsFalse(keys.HandledAny);
        lua.Global.DoString("WE.Shutdown()");
    }

    [TestMethod]
    public void EditorReleasesOnlyOwnedBindingsAndHandlers()
    {
        using var lua = CoreGameplaySystemsTests.CreateHostLua();
        var backend = new InputWheelBindingTests.WheelBackend();
        var keys = new KeyBindingRegistry(backend);
        keys.BindLua(lua);
        keys.RegisterBinding("editor_carve", KeyboardKey.J);
        lua.Global.DoString("""
            count = 0
            World = { Edit = {
                IsAvailable = function() return true end,
                Select = function() return {} end,
                Carve = function() count = count + 1 return true end
            }, RaycastFromCamera = function() return {} end, SetEditMode = function() end }
            WE = require('Core.WorldEditor')
            """);
        for (int i = 1; i <= 2; i++)
        {
            // A leaked handler from the previous world would claim J before this probe.
            int probes = 0;
            using var probe = keys.RegisterPressAction("editor_carve", () => { probes++; return false; });
            lua.Global.DoString("WE.Init({showUI=false}); WE.Init(); assert(WE.Enable())");
            backend.Wheel = 1;
            backend.Pressed = false;
            keys.Update();
            Assert.IsFalse(keys.HandledAny);
            backend.Pressed = true;
            backend.Wheel = 0;
            keys.Update();
            Assert.AreEqual(1, probes);
            lua.Global.DoString($"assert(count == {i}); WE.Shutdown(); WE.Shutdown()");
            Assert.IsTrue(keys.TryGetBinding("editor_carve", out var chord));
            Assert.AreEqual(KeyboardKey.J, chord.Key);
            foreach (string action in new[] { "editor_place", "editor_depth_up", "editor_depth_down" })
                Assert.IsFalse(keys.TryGetBinding(action, out _));
            keys.Update();
            Assert.IsFalse(keys.HandledAny);
        }
    }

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
