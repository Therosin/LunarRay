using System.Numerics;
using LunarRay.Core;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.Core.World.Streaming;
using LunarRay.FileSystem;
using LunarRay.Lua;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LunarRay.Tests;

[TestClass]
public class BootLifecycleAndUserSettingsTests
{
    [TestMethod]
    public void UserSettings_UserTomlOverridesOnlySpecifiedKeys_AndPreservesEngineDefaults()
    {
        const string engineToml = """
            [graphics]
            render_distance = 10
            fov = 65.0
            fog_enabled = true

            [audio]
            master_volume = 0.85
            music_volume = 0.60

            [simulation]
            enabled = true
            radius = 64.0
            """;

        const string userToml = """
            [graphics]
            render_distance = 16

            [audio]
            master_volume = 0.40
            """;

        var merged = EngineSettings.LoadFromTomlWithOverlay(engineToml, userToml);

        Assert.AreEqual(16, merged.RenderDistance, "user.toml should override render_distance.");
        Assert.AreEqual(0.40f, merged.MasterVolume, 1e-4f, "user.toml should override master_volume.");
        Assert.AreEqual(65.0f, merged.FieldOfView, 1e-4f, "Unspecified fov must inherit engine.toml.");
        Assert.IsTrue(merged.FogEnabled, "Unspecified fog_enabled must inherit engine.toml.");
        Assert.AreEqual(0.60f, merged.MusicVolume, 1e-4f, "Unspecified music_volume must inherit engine.toml.");
        Assert.AreEqual(64.0f, merged.SimulationRadius, 1e-4f, "Unspecified simulation.radius must inherit engine.toml.");
    }

    [TestMethod]
    public void UserSettings_LuaSettingsApi_SetsAppliesSavesAndResetsUserToml()
    {
        LuaMainThread.MarkMainThread();
        var tempDir = Path.Combine(Path.GetTempPath(), $"lunarray_user_settings_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string userTomlPath = Path.Combine(tempDir, "user.toml");
            const string baseToml = """
                [graphics]
                render_distance = 10
                fov = 65.0

                [controls]
                invert_y = false
                """;

            var baseSettings = EngineSettings.LoadFromToml(baseToml);
            var service = new UserSettingsService(baseSettings, userTomlPath, baseToml);
            int changeCount = 0;
            service.OnSettingsChanged += _ => changeCount++;

            var lua = new LuaState();
            service.BindLua(lua);

            lua.Global.DoString("""
                assert(Settings.Get("graphics", "render_distance") == 10)
                assert(Settings.Set("graphics", "render_distance", 14) == true)
                assert(Settings.Set("controls", "invert_y", true) == true)
                assert(Settings.Get("graphics", "render_distance") == 14)
                assert(Settings.Get("controls", "invert_y") == true)
                assert(Settings.Save() == true)
                """, "test_settings.lua");

            Assert.IsGreaterThanOrEqualTo(2, changeCount);
            Assert.IsTrue(File.Exists(userTomlPath), "Settings.Save() must create user.toml.");
            string savedText = File.ReadAllText(userTomlPath);
            Assert.Contains("render_distance = 14", savedText);
            Assert.Contains("invert_y = true", savedText);
            Assert.DoesNotContain("fov", savedText, "Unmodified engine.toml keys must not be dumped into user.toml.");

            // Reload fresh service from disk to verify persistence
            var reloaded = new UserSettingsService(baseSettings, userTomlPath, baseToml);
            Assert.AreEqual(14, reloaded.Current.RenderDistance);
            Assert.IsTrue(reloaded.Current.InvertY);
            Assert.AreEqual(65.0f, reloaded.Current.FieldOfView, 1e-4f);

            // Reset restores base defaults
            lua.Global.DoString("""
                Settings.Reset()
                assert(Settings.Get("graphics", "render_distance") == 10)
                assert(Settings.Get("controls", "invert_y") == false)
                """, "test_settings_reset.lua");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void GameBootConfig_InitAndMainShareLuaEnvironment_AndFirePreloadedThenAllLoaded()
    {
        LuaMainThread.MarkMainThread();
        var tempScripts = Path.Combine(Path.GetTempPath(), $"lunarray_boot_scripts_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempScripts);
        try
        {
            File.WriteAllText(Path.Combine(tempScripts, "init.lua"), """
                SharedBootState = { fromInit = "hello_from_init", events = {} }

                function OnInitPreloaded()
                    table.insert(SharedBootState.events, "preloaded")
                end

                return {
                    game = {
                        title = "Test Boot",
                        main_script = "main.lua",
                        defer_world_load = true,
                    },
                    world = {
                        seed = 4242,
                    },
                }
                """);

            File.WriteAllText(Path.Combine(tempScripts, "main.lua"), """
                assert(SharedBootState ~= nil and SharedBootState.fromInit == "hello_from_init")
                SharedBootState.fromMain = "hello_from_main"

                function OnInitAllLoaded()
                    table.insert(SharedBootState.events, "all_loaded")
                end

                function OnWorldUnloading()
                    table.insert(SharedBootState.events, "unloading")
                end
                """);

            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", tempScripts));
            var lua = new LuaState();
            var boot = GameBootConfig.LoadAndRun(lua, EngineSettings.Default, "init.lua");

            Assert.IsTrue(boot.LoadedFromInitLua);
            Assert.IsTrue(boot.DeferWorldLoad);
            Assert.AreEqual("main.lua", boot.MainScript);
            Assert.AreEqual(4242, boot.WorldSeed);

            boot.InvokeOnInitPreloaded();
            Assert.IsTrue(boot.RunMainScriptAndInvokeAllLoaded(lua));
            GameBootConfig.InvokeOnWorldUnloading(lua);

            var check = lua.Global.DoString("""
                return SharedBootState.fromMain .. ":" .. table.concat(SharedBootState.events, ",")
                """);
            Assert.AreEqual("hello_from_main:preloaded,all_loaded,unloading", check.String);
        }
        finally
        {
            if (Directory.Exists(tempScripts))
                Directory.Delete(tempScripts, recursive: true);
        }
    }

    [TestMethod]
    public void LunarUI_ScrollView_And_SettingsMenuControlsTab_LayoutAndScrollCleanly()
    {
        LuaMainThread.MarkMainThread();
        var assetsPath = TestPaths.FindAssetsPath();
        var scriptsPath = Path.GetFullPath(Path.Combine(assetsPath, "..", "Scripts"));
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsPath));

        var tempDir = Path.Combine(Path.GetTempPath(), $"lunarray_ui_scroll_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var lua = new LuaState();
            var settingsService = new UserSettingsService(EngineSettings.Default, Path.Combine(tempDir, "user.toml"), string.Empty);
            settingsService.BindLua(lua);

            var result = lua.Global.DoString("""
                local UI = require("lib.LunarUI")
                local noopRenderer = {
                    fill = function() end,
                    border = function() end,
                    text = function() end,
                    measure = function(s, sz) return #(s or "") * ((sz or 14) * 0.5) end,
                    clip = function() return true end,
                    unclip = function() end,
                }
                local ctx = UI.Context({ renderer = noopRenderer })
                local vp = { x = 0, y = 0, width = 1280, height = 720 }

                local win = UI.Panel({ style = { position = "absolute", alignX = "center", alignY = "center", width = 400, height = 200, direction = "column" } })
                local sv = win:ScrollView({ style = { width = "100%", flexGrow = 1 } })
                local rows = {}
                for i = 1, 15 do
                    rows[i] = sv:Button({ text = "Row " .. i, style = { width = "100%", height = 30 } })
                end

                ctx:Frame({ win }, vp, { x = 640, y = 360, down = false, wheel = 0, keys = {}, text = "" })
                assert(sv.maxScrollY > 0, "Expected ScrollView maxScrollY > 0, got " .. tostring(sv.maxScrollY))
                local yBefore = rows[1].bounds.y

                -- Scroll down via mouse wheel
                ctx:Frame({ win }, vp, { x = 640, y = 360, down = false, wheel = -2, keys = {}, text = "" })
                assert(sv.scrollY > 0, "Expected wheel to advance scrollY")
                assert(rows[1].bounds.y < yBefore, "Expected scrolled child Y to move upward")

                -- Verify SettingsMenu Controls tab populates real keybinding rows inside ScrollView
                local addedRoots = {}
                Screen = {
                    AddRoot = function(r) table.insert(addedRoots, r) end,
                    RemoveRoot = function() end,
                    OnDraw = function() return function() end end,
                    GetWidth = function() return 1280 end,
                    GetHeight = function() return 720 end,
                }
                local SettingsMenu = require("GUI.SettingsMenu")
                SettingsMenu._activeTab = "controls"
                SettingsMenu.Open()
                ctx:Frame(addedRoots, vp, { x = 640, y = 360, down = false, wheel = 0, keys = {}, text = "" })
                local body = SettingsMenu._body
                assert(body ~= nil and #body.children >= 4, "Expected Controls tab to contain sensitivity, invert, header, and ScrollView")
                local kbScroll = body.children[#body.children]
                assert(kbScroll._isScrollView == true, "Expected last child in Controls tab to be ScrollView")
                assert(#kbScroll.children >= 20, "Expected keybinding rows populated, got " .. tostring(#kbScroll.children))
                assert(kbScroll.bounds.height > 150, "Expected ScrollView height > 150, got " .. tostring(kbScroll.bounds.height))

                -- Verify zero vertical overlap among window children and footer strictly inside window bounds
                local swin = SettingsMenu._window
                for i = 1, #swin.children - 1 do
                    local a, b = swin.children[i].bounds, swin.children[i + 1].bounds
                    assert(a.y + a.height <= b.y + 0.5, string.format("Window child %d overlaps %d: %.1f > %.1f", i, i + 1, a.y + a.height, b.y))
                end
                local footer = swin.children[#swin.children].bounds
                assert(footer.y + footer.height <= swin.bounds.y + swin.bounds.height + 0.5, "Footer overflows Settings window bottom")

                -- Verify Controls body children (sensitivity, invert, header, ScrollView) do not overlap
                for i = 1, #body.children - 1 do
                    local a, b = body.children[i].bounds, body.children[i + 1].bounds
                    assert(a.y + a.height <= b.y + 0.5, string.format("Body child %d overlaps %d: %.1f > %.1f", i, i + 1, a.y + a.height, b.y))
                end

                -- Verify keybinding buttons are right-aligned in one straight vertical column
                local firstBtnX = kbScroll.children[1].children[2].bounds.x
                for i = 2, 10 do
                    local bx = kbScroll.children[i].children[2].bounds.x
                    assert(math.abs(bx - firstBtnX) < 0.5, string.format("Keybind button %d X=%.1f misaligned vs %.1f", i, bx, firstBtnX))
                end
                return #kbScroll.children
                """, "test_scrollview_and_settings.lua");

            Assert.IsGreaterThanOrEqualTo(20, (int)result.Number);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void TextureAtlasRef_ParsesGridSpecs_AndResolvesFaceAndPrefabTiles()
    {
        var plain = LunarRay.Core.World.Content.TextureAtlasRef.Parse("Textures/Blocks/stone.png");
        Assert.IsFalse(plain.IsAtlasTile);
        Assert.AreEqual("Textures/Blocks/stone.png", plain.FilePath);
        Assert.AreEqual((0f, 0f, 1f, 1f), plain.ComputeUvRect(64, 64));

        var defaultGrid = LunarRay.Core.World.Content.TextureAtlasRef.Parse("Textures/Blocks/DirtySpaceRedux/64/t001.png#5,11");
        Assert.IsTrue(defaultGrid.IsAtlasTile);
        Assert.AreEqual("Textures/Blocks/DirtySpaceRedux/64/t001.png", defaultGrid.FilePath);
        Assert.AreEqual(5, defaultGrid.Col);
        Assert.AreEqual(11, defaultGrid.Row);
        Assert.AreEqual(16, defaultGrid.Cols);
        Assert.AreEqual(16, defaultGrid.Rows);

        var (u0, v0, u1, v1) = defaultGrid.ComputeUvRect(1024, 1024);
        Assert.IsGreaterThan(5f / 16f, u0);
        Assert.IsLessThan(6f / 16f, u1);
        Assert.IsGreaterThan(11f / 16f, v0);
        Assert.IsLessThan(12f / 16f, v1);

        var faceSet = new LunarRay.Core.World.Content.FaceTextureSet
        {
            All = "Textures/Blocks/SM0201/t000.png",
            AtlasCols = 16,
            AtlasRows = 16,
            Tile = [2, 3],
            TopTile = [4, 0],
        };
        Assert.AreEqual("Textures/Blocks/SM0201/t000.png#4,0@16x16", faceSet.ResolveForFace(LunarRay.Core.World.OctreeFace.Top));
        Assert.AreEqual("Textures/Blocks/SM0201/t000.png#2,3@16x16", faceSet.ResolveForFace(LunarRay.Core.World.OctreeFace.Front));

        var prefabVis = new LunarRay.Core.World.Content.PrefabVisualSpec
        {
            Texture = "Textures/Blocks/DirtySpaceRedux/64/t001.png",
            AtlasCols = 16,
            AtlasRows = 16,
            Tile = [5, 11],
            ActiveTile = [6, 11],
        };
        Assert.AreEqual("Textures/Blocks/DirtySpaceRedux/64/t001.png#5,11@16x16", prefabVis.ResolveTextureSpec());
        Assert.AreEqual("Textures/Blocks/DirtySpaceRedux/64/t001.png#6,11@16x16", prefabVis.ResolveActiveTextureSpec());
    }

    [TestMethod]
    public void HotbarAndBuildCatalog_RenderAtlasTileIcons_WithoutErrors()
    {
        LuaMainThread.MarkMainThread();
        string scriptsDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "package", "Scripts"));
        Assert.IsTrue(Directory.Exists(scriptsDir), $"Expected scripts dir at {scriptsDir}");

        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsDir));
        using var lua = new LuaState();
        var result = lua.Global.DoString("""
            local UI = require("lib.LunarUI")
            local Catalog = require("Core.Build.Catalog")
            local HotbarData = require("Core.Hotbar")
            local HotbarUI = require("GUI.Hotbar")
            local BuildCatalog = require("GUI.BuildCatalog")

            Catalog.RegisterDefaultPack()

            local drawnTextures = {}
            local renderer = {
                fill = function() end,
                border = function() end,
                text = function() end,
                measure = function(s, sz) return #(tostring(s or "")) * math.floor((sz or 14) * 0.6) end,
                image = function(spec, r, c)
                    assert(r.width > 0 and r.height > 0, "Expected positive icon bounds for " .. tostring(spec))
                    table.insert(drawnTextures, spec)
                end,
                clip = function() return true end,
                unclip = function() end,
            }
            local addedRoots = {}
            Screen = {
                AddRoot = function(r) table.insert(addedRoots, r); return r end,
                RemoveRoot = function() end,
                ClearFocus = function() end,
                Cursor = { BindToken = function() end },
            }

            local actor = "player:Test"
            HotbarData.SetSlot(actor, 1, "grid_stone")
            HotbarData.SetSlot(actor, 2, "switch")
            HotbarData.SetSlot(actor, 3, "logic_and")
            HotbarData.SetSlot(actor, 4, "programmable_block")

            HotbarUI.Init(actor)
            BuildCatalog.Open(actor)

            local ctx = UI.Context({ renderer = renderer })
            local vp = { x = 0, y = 0, width = 1280, height = 720 }
            ctx:Frame(addedRoots, vp, { x = 640, y = 360, down = false, wheel = 0, keys = {}, text = "" })

            local atlasCount = 0
            for _, spec in ipairs(drawnTextures) do
                if spec:find("Textures/Atlas/", 1, true) and spec:find("#", 1, true) then
                    atlasCount = atlasCount + 1
                end
            end
            assert(atlasCount >= 10, "Expected atlas icons drawn in Hotbar + BuildCatalog, got " .. tostring(atlasCount))
            return #drawnTextures
            """, "test_hotbar_catalog_icons.lua");

        Assert.IsGreaterThanOrEqualTo(15, (int)result.Number);
    }

    [TestMethod]
    public void ResizableWindows_CodeTerminalAndBuildCatalog_FlexGrowInnerContentOnResize()
    {
        LuaMainThread.MarkMainThread();
        string scriptsDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "package", "Scripts"));
        LuaFSBinder.MountVFS(new LunarRay.FileSystem.VirtualFileSystem("scripts", scriptsDir));

        using var lua = new LuaState();
        var res = lua.Global.DoString("""
            local UI = require("lib.LunarUI")
            local CodeTerminal = require("GUI.DeviceEditor.CodeTerminal")
            local BuildCatalog = require("GUI.BuildCatalog")
            local PortPicker = require("GUI.DeviceEditor.PortPicker")
            local Catalog = require("Core.Build.Catalog")
            Catalog.RegisterDefaultPack()

            local addedRoots = {}
            Screen = {
                AddRoot = function(r) table.insert(addedRoots, r); return r end,
                RemoveRoot = function() end,
                ClearFocus = function() end,
                Focus = function() end,
                Cursor = { BindToken = function() end },
                GetWidth = function() return 1280 end,
                GetHeight = function() return 720 end,
            }
            Input = { Suppress = { BindToken = function() end } }

            local mockVm = {
                GetSource = function() return "function main()\n  print('hi')\nend" end,
                GetLogs = function() return { "ready" } end,
                GetStatus = function() return "ready" end,
                GetMemoryKeys = function() return {} end,
                GetMemoryValue = function() return nil end,
                IsHalted = function() return false end,
                GetInstructionCount = function() return 42 end,
                GetLastError = function() return "" end,
            }
            Sandbox = {
                Get = function() return mockVm end,
                Create = function() return mockVm end,
            }
            local mockEnt = {
                IsValid = function() return true end,
                GetState = function() return { vmId = "pb_1" } end,
                GetId = function() return "pb_1" end,
                GetName = function() return "CPU #1" end,
                GetInputPortNames = function() return { "in1" } end,
                GetOutputPortNames = function() return { "out1" } end,
            }

            CodeTerminal.Open(mockEnt)
            BuildCatalog.Open("player:Test")

            local renderer = {
                fill = function() end,
                border = function() end,
                text = function() end,
                measure = function(s, sz) return #(tostring(s or "")) * math.floor((sz or 14) * 0.6) end,
                image = function() end,
                clip = function() return true end,
                unclip = function() end,
            }
            local ctx = UI.Context({ renderer = renderer })
            local vp = { x = 0, y = 0, width = 1600, height = 1000 }
            ctx:Frame(addedRoots, vp, { x = 0, y = 0, down = false, wheel = 0, keys = {}, text = "" })

            local edBeforeW = CodeTerminal._editor.bounds.width
            local edBeforeH = CodeTerminal._editor.bounds.height
            local catBeforeH = BuildCatalog._body.bounds.height

            -- Resize both windows larger
            CodeTerminal._window:SetSize(1180, 760)
            BuildCatalog._window:SetSize(920, 700)
            ctx:Frame(addedRoots, vp, { x = 0, y = 0, down = false, wheel = 0, keys = {}, text = "" })

            local edAfterW = CodeTerminal._editor.bounds.width
            local edAfterH = CodeTerminal._editor.bounds.height
            local catAfterH = BuildCatalog._body.bounds.height

            assert(edAfterW - edBeforeW > 200, string.format("Expected CodeTerminal._editor width to grow (>200px), delta=%.1f", edAfterW - edBeforeW))
            assert(edAfterH - edBeforeH > 200, string.format("Expected CodeTerminal._editor height to grow (>200px), delta=%.1f", edAfterH - edBeforeH))
            assert(catAfterH - catBeforeH > 180, string.format("Expected BuildCatalog._body height to grow (>180px), delta=%.1f", catAfterH - catBeforeH))

            -- Ensure zero vertical overlap and bottom containment in CodeTerminal
            local cwin = CodeTerminal._window
            for i = 1, #cwin.children - 1 do
                local a, b = cwin.children[i].bounds, cwin.children[i + 1].bounds
                assert(a.y + a.height <= b.y + 0.5, string.format("CodeTerminal child %d overlaps %d", i, i + 1))
            end
            local lastChild = cwin.children[#cwin.children].bounds
            assert(lastChild.y + lastChild.height <= cwin.bounds.y + cwin.bounds.height + 0.5, "CodeTerminal overflows window bottom")

            return PortPicker ~= nil
            """, "test_window_resize_flexgrow.lua");

        Assert.IsTrue(res.Boolean);
    }

    [TestMethod]
    public void CodeTerminal_MemoryInspector_ListsKeysAndInspectsNestedTables()
    {
        LuaMainThread.MarkMainThread();
        string scriptsDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "package", "Scripts"));
        LuaFSBinder.MountVFS(new LunarRay.FileSystem.VirtualFileSystem("scripts", scriptsDir));

        using var lua = new LuaState();
        using var sandboxes = new LunarRay.Core.Sandbox.SandboxManager();
        sandboxes.BindLua(lua);

        var vm = sandboxes.Create("pb_mem_test");
        Assert.IsTrue(vm.Load("""
            memory.set("count", 42)
            memory.set("config", { mode = "auto", targets = { "a", "b" } })
            """).Ok);

        var res = lua.Global.DoString("""
            local UI = require("lib.LunarUI")
            local CodeTerminal = require("GUI.DeviceEditor.CodeTerminal")
            CodeTerminal._window = nil
            CodeTerminal._selectedMemKey = nil

            local addedRoots = {}
            Screen = {
                AddRoot = function(r) table.insert(addedRoots, r); return r end,
                RemoveRoot = function() end,
                ClearFocus = function() end,
                Focus = function() end,
                Cursor = { BindToken = function() end },
                GetWidth = function() return 1280 end,
                GetHeight = function() return 720 end,
            }
            Input = { Suppress = { BindToken = function() end } }

            local mockEnt = {
                IsValid = function() return true end,
                GetState = function() return { vmId = "pb_mem_test" } end,
                GetId = function() return "pb_mem_test" end,
                GetName = function() return "Memory CPU" end,
                GetInputPortNames = function() return {} end,
                GetOutputPortNames = function() return {} end,
            }

            local vmHandle = Sandbox.Get("pb_mem_test")
            local rawKeys = vmHandle:GetMemoryKeys()
            assert(#rawKeys == 2 and rawKeys[1] == "config" and rawKeys[2] == "count",
                "Expected sorted memory keys config, count")

            CodeTerminal.Open(mockEnt)
            assert(#CodeTerminal._memKeysScroll.children == 2,
                "Expected 2 key buttons in memory list, got " .. tostring(#CodeTerminal._memKeysScroll.children))
            assert(CodeTerminal._memHeader.text == "Memory (2)")

            -- Click the second key ("count") and verify its value displays
            local btnCount = CodeTerminal._memKeysScroll.children[2]
            btnCount:Emit("Click", {})
            assert(CodeTerminal._selectedMemKey == "count")
            assert(table.concat(CodeTerminal._memValueBox.lines, "\n") == "42")

            -- Click "config" and verify nested table is pretty-printed via lib.Inspect
            local btnConfig = CodeTerminal._memKeysScroll.children[1]
            btnConfig:Emit("Click", {})
            local joinedConfig = table.concat(CodeTerminal._memValueBox.lines, "\n")
            assert(joinedConfig:find('mode = "auto"', 1, true) ~= nil, "Expected mode = auto in " .. joinedConfig)
            assert(joinedConfig:find('"a"', 1, true) ~= nil and joinedConfig:find('"b"', 1, true) ~= nil)

            -- Render LunarUI frame cleanly with populated memory list
            local renderer = {
                fill = function() end,
                border = function() end,
                text = function() end,
                measure = function(s, sz) return #(tostring(s or "")) * math.floor((sz or 14) * 0.6) end,
                image = function() end,
                clip = function() return true end,
                unclip = function() end,
            }
            local ctx = UI.Context({ renderer = renderer })
            ctx:Frame(addedRoots, { x = 0, y = 0, width = 1280, height = 720 }, { x = 0, y = 0, down = false, wheel = 0, keys = {}, text = "" })

            -- Clear memory -> inspector empties cleanly
            vmHandle:ClearMemory()
            CodeTerminal.RefreshState()
            assert(CodeTerminal._memHeader.text == "Memory (0)")
            assert(#CodeTerminal._memKeysScroll.children == 1) -- "(no memory set)" placeholder
            assert(table.concat(CodeTerminal._memValueBox.lines, "\n") == "")
            CodeTerminal._window = nil
            return true
            """, "test_codeterminal_memory_inspector.lua");

        Assert.IsTrue(res.Boolean);
    }

    [TestMethod]
    public void OctreeCollider_MoveAndSlide_UnloadedChunkHoldsCavePositionInPlace()
    {
        var assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));

        var catalog = BiomeAssetCatalog.LoadFromAssetsVfs();
        var templates = TemplateAssetCatalog.LoadFromAssetsVfs();
        var provider = new RegionGridBiomeProvider(["Plains", "Highlands", "Islands"], regionSize: 256, seed: 1337);

        var streamer = new OctreeChunkStreamer
        {
            BiomeProvider = provider,
            LoadRadius = 2,
            MinStreamChunkY = 0,
            MaxStreamChunkY = 4,
        };
        streamer.ConfigureStreamingWorld(catalog, templates, worldSeed: 1337, chunkDepth: 4);

        float surfaceY = streamer.SampleTerrainHeightAt(73.8f, 177.3f);
        var cavePos = new Vector3(73.8f, MathF.Max(1.0f, surfaceY - 3.0f), 177.3f);
        Assert.IsGreaterThan(cavePos.Y + 1.0f, surfaceY, "Test expects surface height above cave depth.");
        Assert.IsFalse(streamer.IsChunkLoadedAt(cavePos), "Chunk must be unloaded before streaming.");

        var result = OctreeCollider.MoveAndSlide(
            streamer,
            cavePos,
            new Vector3(0f, -9.8f, 0f),
            radius: 0.35f,
            height: 1.8f,
            stepHeight: 0.55f,
            wasGrounded: true,
            dt: 0.016f);

        Assert.AreEqual(cavePos, result.Position, "Unloaded chunk safety must hold player in place instead of clamping up to surface height.");
        Assert.AreEqual(Vector3.Zero, result.Velocity);
    }

    [TestMethod]
    public void OctreeChunkStreamer_GetWarmupProgress_TracksLoadingUntilActive()
    {
        var assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));

        var catalog = BiomeAssetCatalog.LoadFromAssetsVfs();
        var templates = TemplateAssetCatalog.LoadFromAssetsVfs();
        var provider = new RegionGridBiomeProvider(["Plains", "Highlands", "Islands"], regionSize: 256, seed: 1337);

        TaskManager.Start(targetFps: 120, backgroundWorkers: 2);

        var focus = new Vector3(8f, 12f, 8f);
        var streamer = new OctreeChunkStreamer
        {
            BiomeProvider = provider,
            LoadRadius = 1,
            MinStreamChunkY = 0,
            MaxStreamChunkY = 1,
            FocusPosition = focus,
            MaxChunkLoadsPerTick = 32,
            MaxBackgroundLoadSchedulesPerTick = 32,
            MaxGpuUploadsPerTick = 32,
        };
        streamer.ConfigureStreamingWorld(catalog, templates, worldSeed: 1337, chunkDepth: 4);

        var before = streamer.GetWarmupProgress(focus, maxRadius: 8);
        Assert.IsFalse(before.IsReady);
        Assert.IsFalse(before.PlayerChunkLoaded);
        Assert.IsGreaterThan(0, before.TargetChunks);
        Assert.AreEqual(0, before.LoadedChunks);

        OctreeChunkStreamer.WorldWarmupProgress after = before;
        for (int i = 0; i < 120; i++)
        {
            streamer.Update(0.016f);
            after = streamer.GetWarmupProgress(focus, maxRadius: 8);
            if (after.IsReady)
                break;
            Thread.Sleep(10);
        }

        Assert.IsTrue(after.PlayerChunkLoaded, "Expected player's chunk to load during warmup.");
        Assert.IsTrue(after.IsReady, $"Expected warmup to reach IsReady (loaded {after.LoadedChunks}/{after.TargetChunks}).");
        Assert.AreEqual(after.TargetChunks, after.LoadedChunks);
        Assert.AreEqual(1f, after.Progress01, 1e-4f);
    }

    [TestMethod]
    public void LoadingScreenLua_SetProgress_UpdatesBarWidthPercentageAndStatus()
    {
        LuaMainThread.MarkMainThread();
        string scriptsDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "package", "Scripts"));
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsDir));

        using var lua = new LuaState();
        var res = lua.Global.DoString("""
            Screen = {
                AddRoot = function(r) return r end,
                RemoveRoot = function() end,
            }
            local LoadingScreen = require("GUI.LoadingScreen")
            LoadingScreen.Show("Preparing world...", "Loading World...")
            assert(LoadingScreen._percentLabel.text == "0%", "Expected initial 0% label")

            LoadingScreen.SetProgress("streaming", 0.5, "Streaming terrain (12/24 chunks)...")
            assert(LoadingScreen._percentLabel.text == "50%", "Expected 50% label, got " .. tostring(LoadingScreen._percentLabel.text))
            assert(LoadingScreen._barFill.style.width > 0, "Expected bar fill width > 0 at 50%")
            assert(LoadingScreen._statusLabel.text == "Streaming terrain (12/24 chunks)...")

            LoadingScreen.SetProgress("ready", 1.0, "World ready")
            assert(LoadingScreen._percentLabel.text == "100%", "Expected 100% label")
            LoadingScreen.Destroy()
            return true
            """, "test_loading_screen_progress.lua");

        Assert.IsTrue(res.Boolean);
    }
}
