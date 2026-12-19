using LunarRay.Core;
using LunarRay.Lua;
using Raylib_cs;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class TextureModeInputTests
{
    private readonly InputWheelBindingTests.WheelBackend _backend = new();

    private LuaState CreateHost(out KeyBindingRegistry keys)
    {
        var lua = CoreGameplaySystemsTests.CreateHostLua();
        keys = new KeyBindingRegistry(_backend);
        keys.BindLua(lua);
        lua.Global.DoString(TestLua.ReadScript("common.lua"));
        lua.Global.DoString("""
            Screen = {
                IsCursorUnlocked = function() return free end,
                IsPointerOverUI = function() return over end,
            }
            Assets = { List = function() return {
                'Textures/A/1.png', 'Textures/B/1.png', 'Textures/B/2.png',
                'Textures/B/3.png', 'Textures/C/1.png'
            } end }
            stamps = {}
            rays = 0
            World = {
                IsEditMode = function() return editing end,
                RaycastFromCamera = function()
                    rays = rays + 1
                    local id = rays
                    return { kind = 'entity', entity = {
                        IsValid = function() return true end,
                        ResolveLocalFace = function() return 'top' end,
                        GetName = function() return 'target' end,
                        SetSurfaceOverride = function(self, slot, path)
                            table.insert(stamps, id .. ':' .. slot .. ':' .. path)
                        end,
                    } }
                end,
            }
            build = require('Core.BuildSystem')
            mode = build.TextureMode
            function start()
                build.Init({registerDefaults=false, showHotbar=false})
                assert(mode.SelectTextureInLibrary('Textures/B/2.png'))
            end
            function slot() return build.Hotbar.GetActiveIndex() end
            """);
        return lua;
    }

    [TestMethod]
    public void BuildOwnerArbitratesTextureFolderAndHotbarSteps()
    {
        using var lua = CreateHost(out var keys);
        lua.Global.DoString("start()");
        void Scroll(float delta)
        {
            _backend.Wheel = delta;
            keys.Update();
        }
        Scroll(-1);
        lua.Global.DoString("assert(slot() == 2 and #stamps == 0); mode.SetActive(true)");
        Scroll(.5f);
        Scroll(1.5f);
        Scroll(-1);
        lua.Global.DoString("""
            assert(stamps[1] == '1:top:Textures/B/1.png')
            assert(stamps[2] == '2:top:Textures/B/3.png')
            assert(stamps[3] == '3:top:Textures/B/1.png')
            mode.Update()
            assert(#stamps == 3 and slot() == 2)
            """);
        _backend.Down.Add(KeyboardKey.RightShift);
        Scroll(1);
        lua.Global.DoString("assert(mode.GetCurrentTexture() == 'Textures/A/1.png')");
        Scroll(-2);
        lua.Global.DoString("assert(mode.GetCurrentTexture() == 'Textures/C/1.png' and #stamps == 3 and slot() == 2)");
        _backend.Down.Clear();
        foreach (string gate in new[] { "free", "over", "editing" })
        {
            lua.Global.DoString($"{gate} = true");
            Scroll(-1);
            Assert.IsFalse(keys.HandledAny, gate);
            lua.Global.DoString($"{gate} = false");
        }
        var token = Tokens.Create("texture-" + Guid.NewGuid());
        keys.SuppressGate.BindToken(token);
        using (token.Acquire("test", "modal")) Scroll(1);
        keys.BeginFrame();
        keys.ReserveWheel();
        keys.Update();
        lua.Global.DoString("""
            assert(slot() == 2 and #stamps == 3)
            editing = true
            mode.Update()
            assert(not mode.IsActive())
            editing = false
            """);
        Scroll(1);
        lua.Global.DoString("assert(slot() == 1 and #stamps == 3); build.Shutdown()");
    }

    [TestMethod]
    public void ConfiguredActionSurvivesBuildShutdownWithoutLeakingHandlers()
    {
        using var lua = CreateHost(out var keys);
        const string action = "texture_mode_texture_next";
        keys.RegisterBinding(action, KeyboardKey.J);
        for (int i = 1; i <= 2; i++)
        {
            int probes = 0;
            using var probe = keys.RegisterPressAction(action, () => { probes++; return false; });
            lua.Global.DoString("start(); mode.Init(); mode.SetActive(true)");
            _backend.Wheel = -1;
            keys.Update();
            Assert.IsFalse(keys.HandledAny);
            _backend.Wheel = 0;
            _backend.Pressed = true;
            keys.Update();
            _backend.Pressed = false;
            Assert.AreEqual(1, probes);
            lua.Global.DoString($"assert(#stamps == {i} and mode.GetCurrentTexture() == 'Textures/B/3.png'); build.Shutdown()");
            Assert.IsTrue(keys.TryGetBinding(action, out var chord));
            Assert.AreEqual(KeyboardKey.J, chord.Key);
            foreach (var fallback in new[] { "texture_mode_texture_prev", "texture_mode_folder_prev", "texture_mode_folder_next" })
                Assert.IsFalse(keys.TryGetBinding(fallback, out _));
        }
    }
}
