using System.Numerics;
using LunarRay.Core;
using LunarRay.Core.Access;
using LunarRay.Core.Entities;
using LunarRay.Core.World.Content;
using LunarRay.Core.Networking;
using LunarRay.Core.Persistence;
using LunarRay.Lua;
using LunarRay.FileSystem;
using MoonSharp.Interpreter;
using Raylib_cs;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class CoreGameplaySystemsTests
{
    private sealed class NoopScreenBackend : IScreenDrawBackend
    {
        public List<string> Textures { get; } = [];
        public void DrawTexture(string textureSpec, float x, float y, float width, float height, Color tint)
        {
            if (width > 0 && height > 0) Textures.Add(textureSpec);
        }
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

    internal static LuaState CreateHostLua()
    {
        LuaMainThread.MarkMainThread();
        var lua = new LuaState();
        var cache = new Dictionary<string, DynValue>(StringComparer.Ordinal);
        lua.RegisterFunction("require", new Func<string, DynValue>(name =>
        {
            if (cache.TryGetValue(name, out var cached))
                return cached;

            string relative = name.Replace('.', '/');
            string path = Path.Combine(TestLua.ScriptsRoot, relative + ".lua");
            if (!File.Exists(path))
                path = Path.Combine(TestLua.ScriptsRoot, relative, "init.lua");
            if (!File.Exists(path))
                throw new ScriptRuntimeException($"module '{name}' not found.");

            var module = lua.Global.DoString(File.ReadAllText(path), "require:" + name);
            if (module.IsNil()) module = DynValue.True;
            cache[name] = module;
            return module;
        }));
        return lua;
    }

    private static EntityManager BindEntities(LuaState lua)
    {
        var registry = new WorldContentRegistry();
        registry.RegisterPrefab(new PrefabDefinition { Id = "bench", Kind = "entity" });
        var access = new AccessManager();
        var entities = new EntityManager(registry, access, lua: lua);
        entities.BindLua(lua);
        access.BindLua(lua, entities);
        return entities;
    }

    private static LuaState LoadGameplay(KeyBindingRegistry keys, out ScreenOverlay screen)
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", TestLua.ScriptsRoot));
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", TestLua.AssetsRoot));
        var lua = new LuaState();
        var tokens = new TokenRegistry();
        tokens.BindLua(lua);
        screen = new ScreenOverlay(new NoopScreenBackend(), tokens);
        screen.BindLua(lua);
        keys.BindLua(lua, tokens);
        TaskManager.BindLua(lua);
        new PlayerDataStore().BindLua(lua);
        BindEntities(lua);
        lua.Global.DoString(TestLua.ReadScript("init.lua"));
        lua.Global.DoString(TestLua.ReadScript("main.lua"));
        return lua;
    }

    [TestMethod]
    public void ShippedEntryPointBindsAndReleasesGameplayWindowsAcrossWorlds()
    {
        var keys = new KeyBindingRegistry();
        using var lua = LoadGameplay(keys, out var screen);
        for (int world = 0; world < 2; world++)
        {
            lua.Global.DoString("OnInitAllLoaded()");
            foreach (var action in new[] { "toggle_inventory", "toggle_crafting", "toggle_progression" })
            {
                Assert.IsTrue(keys.TriggerActionPress(action), action);
                Assert.IsTrue(keys.SuppressGate.IsActive, action);
                Assert.IsTrue(screen.CursorGate.IsActive, action);
                screen.RenderFrame();
                Assert.IsTrue(keys.TriggerActionPress(action), action);
                Assert.IsFalse(keys.SuppressGate.IsActive, action);
                Assert.IsFalse(screen.CursorGate.IsActive, action);
            }
            lua.Global.DoString("OnWorldUnloading()");
            Assert.AreEqual(0, screen.RootCount);
            Assert.IsFalse(keys.TriggerActionPress("toggle_progression"));
        }
    }

    [TestMethod]
    public void ShippedHotbarPagingInitializesAndCleansUpAcrossWorlds()
    {
        var keys = new KeyBindingRegistry();
        using var lua = LoadGameplay(keys, out var screen);
        for (int world = 0; world < 2; world++)
        {
            lua.Global.DoString("""
                OnInitAllLoaded()
                local bar = require('Core.Hotbar')
                local actor = require('Core.Session').GetLocalActorId()
                local root = require('GUI.Hotbar').GetRoot()
                assert(bar.GetPageCount(actor) == 3)
                assert(root and root:Find('hotbar_page_label').visible)
                priorPage = bar.GetPage(actor)
                assert(root:Find('hotbar_page_label').text == tostring(priorPage) .. ' / 3')
                """);
            lua.Global.DoString($"assert(priorPage == {world + 1})");
            Assert.IsTrue(keys.TryGetBinding("hotbar_page_next", out _));
            Assert.IsTrue(keys.TriggerActionPress("hotbar_page_next"));
            lua.Global.DoString("""
                local root = require('GUI.Hotbar').GetRoot()
                assert(root:Find('hotbar_page_label').text == tostring(priorPage % 3 + 1) .. ' / 3')
                OnWorldUnloading()
                assert(root.destroyed and require('GUI.Hotbar').GetRoot() == nil)
                assert(require('Core.Hotbar').GetPageCount() == 1)
                """);
            Assert.AreEqual(0, screen.RootCount);
            Assert.IsFalse(keys.TryGetBinding("hotbar_page_next", out _));
            Assert.IsFalse(keys.TriggerActionPress("hotbar_page_next"));
        }
    }

    [TestMethod]
    public void ModalHotbarShortcutsNavigateAndAssignWithoutReleasingInputGates()
    {
        var backend = new InputBindingTests.ScriptedInputBackend();
        var keys = new KeyBindingRegistry(backend);
        using var lua = LoadGameplay(keys, out var screen);
        for (int i = 1; i <= 9; i++)
            Assert.IsTrue(keys.RegisterBinding("palette_" + i, i.ToString()));
        Assert.IsTrue(keys.RegisterBinding("test_world", "F"));
        lua.Global.DoString("""
            OnInitAllLoaded()
            actor = require('Core.Session').GetLocalActorId()
            bar = require('Core.Hotbar')
            inventory = require('GUI.Inventory')
            catalog = require('GUI.BuildCatalog')
            inventoryCore = require('Core.Inventory')
            bar.SetProfile(actor, 'play')
            assert(inventoryCore.Add(actor, 'stone', 1))
            inventory.Open(actor)
            worldActions = 0
            stopWorld = Input.RegisterPressAction('test_world', function() worldActions = worldActions + 1; return true end)
            """);
        Assert.IsTrue(keys.SuppressGate.IsActive);
        Assert.IsTrue(screen.CursorGate.IsActive);
        void Press(KeyboardKey key, bool ctrl = false)
        {
            if (ctrl) backend.Down.Add(KeyboardKey.LeftControl);
            backend.Pressed.Add(key);
            keys.Update();
            backend.Pressed.Clear();
            backend.Down.Clear();
        }
        Press(KeyboardKey.Two, ctrl: true);
        Assert.IsTrue(keys.HandledAny);
        Press(KeyboardKey.Four);
        Press(KeyboardKey.Two, ctrl: true); // Re-selecting the page must not also select slot 2.
        Assert.IsTrue(keys.HandledAny);
        lua.Global.DoString("""
            assert(bar.GetPage(actor) == 2 and bar.GetActiveIndex(actor) == 4)
            local inv = inventory.GetRoot()
            local grid = inv:Find('inventory_slot_grid')
            local slots = inventoryCore.GetSlots(actor)
            local index
            for i, item in ipairs(slots) do if item and item.id == 'stone' then index = i; break end end
            assert(index)
            grid:GetSlot(index):Emit('Click', {})
            inv:Find('btn_assign_hotbar'):Emit('Click', {})
            assert(bar.GetSlot(actor, 4) == 'stone')
            """);
        Press(KeyboardKey.F);
        lua.Global.DoString("assert(worldActions == 0)");
        Assert.IsTrue(keys.RegisterBinding("palette_3", "J"));
        Press(KeyboardKey.J);
        lua.Global.DoString("assert(bar.GetActiveIndex(actor) == 3)");
        Assert.IsTrue(keys.RegisterBinding("palette_3", "3"));
        Assert.IsTrue(keys.RegisterBinding("palette_4", "MouseLeft"));
        backend.MousePressed.Add(MouseButton.Left);
        keys.Update();
        backend.MousePressed.Clear();
        lua.Global.DoString("assert(bar.GetActiveIndex(actor) == 3)");
        Assert.IsTrue(keys.RegisterBinding("palette_4", "4"));
        Press(KeyboardKey.Four);
        Assert.IsTrue(keys.SuppressGate.IsActive);
        keys.ReservePressChord(InputChord.FromKey(KeyboardKey.Three));
        Press(KeyboardKey.Three);
        lua.Global.DoString("assert(bar.GetActiveIndex(actor) == 4)");
        lua.Global.DoString("""
            Screen.Focus(inventory.GetRoot():Find('btn_assign_hotbar'))
            assert(Screen.IsKeyboardCaptured())
            """);
        Press(KeyboardKey.Three);
        lua.Global.DoString("assert(bar.GetActiveIndex(actor) == 4); Screen.ClearFocus()");
        lua.Global.DoString("""
            extra = Tokens.Create('test_other_modal')
            Input.Suppress.BindToken(extra)
            releaseExtra = extra:Acquire()
            """);
        Press(KeyboardKey.Three);
        lua.Global.DoString("""
            assert(bar.GetActiveIndex(actor) == 4)
            releaseExtra()
            inventory.GetRoot():Close()
            assert(not inventory.IsOpen() and inventory._hotbarShortcuts == nil)
            inventory.Open(actor)
            """);
        Press(KeyboardKey.Three);
        lua.Global.DoString("assert(bar.GetActiveIndex(actor) == 3); inventory.Close(); assert(inventory._hotbarShortcuts == nil)");
        Assert.IsFalse(keys.SuppressGate.IsActive);
        lua.Global.DoString("""
            bar.SetProfile(actor, 'build')
            require('Core.Build.Catalog').Register({id = 'modal_test', name = 'Modal Test'})
            catalog.Open(actor)
            """);
        Assert.IsTrue(keys.SuppressGate.IsActive);
        Press(KeyboardKey.Three, ctrl: true);
        Press(KeyboardKey.Five);
        lua.Global.DoString("""
            assert(bar.GetPage(actor) == 3 and bar.GetActiveIndex(actor) == 5)
            local card = catalog._window:Find('catalog_card_modal_test')
            assert(card)
            card:Emit('Click', {})
            assert(bar.GetSlot(actor, 5) == 'modal_test')
            Screen.Focus(catalog._window:Find('search_input'))
            assert(Screen.IsTextInputActive())
            """);
        Press(KeyboardKey.One);
        Press(KeyboardKey.One, ctrl: true);
        lua.Global.DoString("""
            assert(bar.GetPage(actor) == 3 and bar.GetActiveIndex(actor) == 5)
            Screen.ClearFocus()
            """);
        Assert.IsFalse(keys.TriggerActionPress("hotbar_slot_next"));
        Assert.IsFalse(keys.TriggerActionPress("hotbar_page_next"));
        lua.Global.DoString("""
            catalog.Close()
            assert(bar.GetPage(actor) == 3 and bar.GetActiveIndex(actor) == 5)
            bar.SetProfile(actor, 'play')
            assert(bar.GetPage(actor) == 2 and bar.GetActiveIndex(actor) == 3 and bar.GetSlot(actor, 4) == 'stone')
            stopWorld()
            catalog.Destroy()
            OnWorldUnloading()
            """);
        Assert.IsFalse(keys.SuppressGate.IsActive);
        Assert.AreEqual(0, screen.RootCount);
    }

    [TestMethod]
    public void BuildCatalogToggleFollowsTheSelectedHotbarProfileAcrossWorlds()
    {
        var backend = new InputBindingTests.ScriptedInputBackend();
        var keys = new KeyBindingRegistry(backend);
        using var lua = LoadGameplay(keys, out var screen);
        Assert.IsTrue(keys.RegisterBinding("toggle_build", "B"));
        void Press(KeyboardKey key)
        {
            backend.Pressed.Add(key);
            keys.Update();
            backend.Pressed.Clear();
        }
        for (int world = 0; world < 2; world++)
        {
            lua.Global.DoString("""
                OnInitAllLoaded()
                actor = require('Core.Session').GetLocalActorId()
                bar = require('Core.Hotbar')
                context = require('Core.InteractionContext')
                catalog = require('GUI.BuildCatalog')
                root = require('GUI.Hotbar').GetRoot()
                assert(bar.GetProfile(actor) == 'play' and root:Find('hotbar_mode_label').text == 'PLAY')
                """);
            Press(KeyboardKey.B);
            Assert.IsFalse(keys.HandledAny);
            lua.Global.DoString("assert(not catalog.IsOpen())");
            Press(KeyboardKey.Tab);
            lua.Global.DoString("assert(bar.GetProfile(actor) == 'build' and root:Find('hotbar_mode_label').text == 'BUILD')");
            Press(KeyboardKey.B);
            Assert.IsTrue(keys.HandledAny);
            lua.Global.DoString("assert(catalog.IsOpen())");
            Press(KeyboardKey.B);
            Assert.IsTrue(keys.HandledAny);
            lua.Global.DoString("assert(not catalog.IsOpen())");
            Press(KeyboardKey.B);
            lua.Global.DoString("""
                assert(catalog.IsOpen())
                Screen.Focus(catalog._window:Find('search_input'))
                """);
            Press(KeyboardKey.B);
            lua.Global.DoString("""
                assert(catalog.IsOpen())
                Screen.ClearFocus()
                bar.SetProfile('player:Other', 'play')
                assert(catalog.IsOpen())
                bar.SetProfile(actor, 'play')
                assert(not catalog.IsOpen() and root:Find('hotbar_mode_label').text == 'BUILD')
                """);
            Press(KeyboardKey.B);
            Assert.IsFalse(keys.HandledAny);
            lua.Global.DoString("""
                assert(not catalog.IsOpen())
                context.Switch('play')
                assert(root:Find('hotbar_mode_label').text == 'PLAY')
                bar.SetProfile(actor, 'build')
                assert(root:Find('hotbar_mode_label').text == 'PLAY')
                """);
            Press(KeyboardKey.B);
            Assert.IsFalse(keys.HandledAny);
            lua.Global.DoString("""
                assert(not catalog.IsOpen())
                context.Switch('build')
                assert(root:Find('hotbar_mode_label').text == 'BUILD')
                """);
            Press(KeyboardKey.B);
            lua.Global.DoString("""
                assert(catalog.IsOpen())
                context.Switch('play')
                assert(not catalog.IsOpen() and root:Find('hotbar_mode_label').text == 'PLAY')
                catalog.Destroy()
                OnWorldUnloading()
                """);
            Assert.AreEqual(0, screen.RootCount);
            Assert.IsFalse(keys.TriggerActionPress("toggle_build"));
        }
    }

    [TestMethod]
    public void ShippedContextBindingsAcrossWorlds()
    {
        var backend = new InputBindingTests.ScriptedInputBackend();
        var keys = new KeyBindingRegistry(backend);
        using var lua = LoadGameplay(keys, out var screen);
        lua.RegisterFunction("PressKey", new Action<string>(name =>
        {
            var key = Enum.Parse<KeyboardKey>(name);
            backend.Pressed.Add(key);
            keys.Update();
            backend.Pressed.Clear();
        }));
        const string action = "toggle_context";
        var exercise = TestLua.ReadScript("../../tests/host/context_hotbar_integration.lua");
        void World(string expected, string? replacement = null)
        {
            lua.Global.DoString("OnInitAllLoaded()");
            Assert.IsTrue(keys.TryGetBinding(action, out var chord));
            Assert.AreEqual(expected, chord.ToString());
            lua.Global.DoString(exercise);
            if (replacement != null)
                Assert.IsTrue(keys.RegisterBinding(action, replacement));
            lua.Global.DoString("OnWorldUnloading()");
            Assert.AreEqual(0, screen.RootCount);
            lua.Global.DoString("""
                local context = require('Core.InteractionContext')
                assert(not pcall(context.GetActive))
                assert(require('Core.Hotbar').GetProfile() == 'default')
                -- A stale handler must not hide behind a caught "not initialized" error.
                context.Init()
                assert(#context.List() == 0)
                """);
            Assert.IsFalse(keys.TriggerActionPress(action));
            lua.Global.DoString("require('Core.InteractionContext').Shutdown()");
        }

        World("Tab");
        Assert.IsFalse(keys.TryGetBinding(action, out _));
        World("Tab", "Tab"); // Another owner can even replace the default with the same chord.
        Assert.IsTrue(keys.TryGetBinding(action, out var tab));
        Assert.AreEqual(KeyboardKey.Tab, tab.Key);
        World("Tab"); // Already configured to Tab before this world started.
        Assert.IsTrue(keys.UnregisterBinding(action));
        World("Tab", "F8");
        Assert.IsTrue(keys.TryGetBinding(action, out var replacement));
        Assert.AreEqual(KeyboardKey.F8, replacement.Key);
        keys.ApplySettings(EngineSettings.Default with { KeyBindings = new Dictionary<string, string> { [action] = "F9" } });
        World("F9");
        Assert.IsTrue(keys.TryGetBinding(action, out var configured));
        Assert.AreEqual(KeyboardKey.F9, configured.Key);
    }

    [TestMethod]
    public void HotbarCanonicalProfilesSurviveWorldSaveAndFreshLoad()
    {
        var directory = Directory.CreateTempSubdirectory("LunarRay_Hotbar_");
        WorldPersistenceService BindStore(LuaState lua)
        {
            var store = new PlayerDataStore();
            store.BindLua(lua);
            var world = new WorldPersistenceService(directory.FullName, "profiles");
            world.BindRuntime(null, null, null, null, null, null, lua, playerData: store);
            return world;
        }
        try
        {
            using (var lua = CreateHostLua())
            {
                var world = BindStore(lua);
                lua.Global.DoString("""
                    local h = require('Core.Hotbar')
                    local id = 'player:Player01'
                    PlayerData.Set(id, 'hotbar', { active = 3, slots = { [3] = 'legacy' } })
                    PlayerData.Set(id, 'hotbar:Build', { active = 7, slots = { [7] = 'existing' } })
                    local notices = {}
                    local off = h.OnChanged(function(actor, state, name)
                        table.insert(notices, actor .. '/' .. name)
                    end)
                    assert(h.SetProfile(nil, ' BuILD '))
                    assert(h.GetProfile(' PLAYER:player01 ') == 'build')
                    assert(h.GetActiveItemId('  ') == 'existing')
                    assert(h.SetProfile(id, 'BUILD') and #notices == 1)
                    h.SetSlot(id, 9, 'tool')
                    h.Select(nil, 9)
                    h.EnsureDefaults(nil, {'potion'}, ' PlAy ')
                    assert(#notices == 4)
                    for i = 1, 3 do assert(notices[i] == 'PLAYER:PLAYER01/build') end
                    assert(notices[4] == 'PLAYER:PLAYER01/play')
                    assert(h.SetProfile(id, ' DeFaUlT '))
                    assert(notices[5] == 'PLAYER:PLAYER01/default')
                    off()
                    h.EnsureDefaults(id, {'replacement'}, 'DEFAULT')
                    assert(h.GetActiveItemId() == 'legacy')
                    assert(not PlayerData.Has(id, 'hotbar:default'))
                    local sections = {}
                    for _, name in ipairs(PlayerData.ListSections(id)) do sections[name] = true end
                    assert(sections['hotbar:play'])
                    h.SetProfile('player:Other', 'BUILD')
                    h.SetSlot('PLAYER:OTHER', 9, 'other')
                    assert(h.GetProfile() == 'default')
                    """);
                Assert.IsTrue(world.SaveWorld(out var error), error);
            }
            using var fresh = CreateHostLua();
            var restored = BindStore(fresh);
            Assert.IsTrue(restored.LoadWorld("profiles", out var loadError, reloadChunks: false), loadError);
            fresh.Global.DoString("""
                local h = require('Core.Hotbar')
                assert(h.GetActiveItemId() == 'legacy')
                h.SetProfile('player:player01', 'BUILD')
                assert(h.GetActiveIndex() == 9 and h.GetActiveItemId() == 'tool')
                assert(h.GetSlot(nil, 7) == 'existing')
                h.SetProfile(nil, 'play')
                assert(h.GetActiveItemId() == 'potion')
                h.SetProfile('player:other', 'Build')
                assert(h.GetSlot('PLAYER:OTHER', 9) == 'other')
                assert(h.GetProfile() == 'play')
                """);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void BundledWindowsRenderAndReleaseTheirRoots()
    {
        string originalDirectory = Directory.GetCurrentDirectory();
        bool gpu = Environment.GetEnvironmentVariable("LUNARRAY_TEST_NATIVE_GPU") == "1";
        if (gpu)
        {
            Raylib.SetConfigFlags(ConfigFlags.HiddenWindow);
            Raylib.InitWindow(1000, 680, "LunarUI smoke test");
        }
        try
        {
            using var lua = CreateHostLua();
            var tokens = new TokenRegistry();
            tokens.BindLua(lua);
            if (gpu) Directory.SetCurrentDirectory(Path.GetDirectoryName(TestLua.AssetsRoot)!);
            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", TestLua.AssetsRoot));
            var content = WorldContentRegistry.LoadFromAssetsVfs(lua);
            BrushRegistry.FromSettings(EngineSettings.Default, content).BindLua(lua);
            var backend = new NoopScreenBackend();
            var screen = new ScreenOverlay(gpu ? null : backend, tokens);
            screen.BindLua(lua);
            new KeyBindingRegistry().BindLua(lua, tokens);
            new PlayerDataStore().BindLua(lua);
            lua.Global.DoString("""
                require('Core.Inventory').Init({showHotbar = false, bindInputs = false})
                require('Core.Crafting').Init()
                require('Core.Engineering').Init()
                require('Core.Fieldwork').Init()
                require('Core.Containers').Open('storage', {capacity = 18})
                local actor = require('Core.Session').GetLocalActorId()
                require('Core.Inventory').Add(actor, 'copper_ore', 32)
                require('Core.Inventory').Add(actor, 'copper_ingot', 4)
                local catalog = require('Core.Build.Catalog')
                catalog.RegisterDefaultPack()
                assert(catalog.Get('grid_stone').icon)
                for index, id in ipairs({'grid_stone', 'grid_wood', 'lamp', 'logic_and', 'treasure_chest', 'tool_deconstruct'}) do
                    require('Core.Hotbar').SetSlot(actor, index, id)
                end
                """);
            int initial = screen.RootCount;
            foreach (var (name, open) in new[] {
                ("MainMenu", "Show()"), ("LoadingScreen", "Show()"),
                ("Progression", "Open()"), ("Crafting", "Open()"),
                ("Inventory", "Open()"), ("Container", "Open('storage')"),
                ("BuildCatalog", "Open()"),
                ("Hotbar", "Init(require('Core.Session').GetLocalActorId(), require('Core.Build.Catalog').Get)") })
            {
                lua.Global.DoString($"view = require('GUI.{name}'); view.{open}");
                Assert.IsGreaterThan(initial, screen.RootCount, name);
                if (gpu)
                {
                    Raylib.BeginDrawing();
                    Raylib.ClearBackground(new Color(42, 60, 71, 255));
                }
                screen.RenderFrame();
                if (gpu)
                {
                    Raylib.EndDrawing();
                    // Both buffers must contain this view before reading the back buffer.
                    Raylib.BeginDrawing();
                    Raylib.ClearBackground(new Color(42, 60, 71, 255));
                    screen.RenderFrame();
                    Raylib.EndDrawing();
                    var dir = Environment.GetEnvironmentVariable("LUNARRAY_TEST_SCREENSHOTS");
                    if (!string.IsNullOrEmpty(dir))
                    {
                        var image = Raylib.LoadImageFromScreen();
                        try { Assert.IsTrue(Raylib.ExportImage(image, Path.Combine(dir, name + ".png"))); }
                        finally { Raylib.UnloadImage(image); }
                    }
                }
                if (!gpu)
                {
                    if (name is "Inventory" or "Container")
                        CollectionAssert.Contains(backend.Textures, "Textures/Resources/default_mineral_copper.png", name);
                    if (name is "BuildCatalog" or "Hotbar")
                        CollectionAssert.Contains(backend.Textures, "Textures/Atlas/LunarRay/earth.png#0,1@2x2", name);
                    if (name == "BuildCatalog")
                    {
                        CollectionAssert.Contains(backend.Textures, "Textures/Atlas/LunarRay/meadow.png#0,0@2x2");
                        CollectionAssert.Contains(backend.Textures, "Textures/Atlas/LunarRay/ore.png#1,0@2x3");
                    }
                    if (name == "Hotbar")
                    {
                        CollectionAssert.Contains(backend.Textures, "Textures/Atlas/LunarRay/indicator-lamps.png#1,0@2x4");
                        CollectionAssert.Contains(backend.Textures, "Textures/UI/treasure_chest.png");
                    }
                    backend.Textures.Clear();
                }
                lua.Global.DoString("view.Destroy()");
                Assert.AreEqual(initial, screen.RootCount, name);
                Assert.IsFalse(screen.CursorGate.IsActive, name);
            }
        }
        finally
        {
            if (gpu)
            {
                Directory.SetCurrentDirectory(originalDirectory);
                Raylib.CloseWindow();
            }
        }
    }

    private sealed class TestPlayerHandle
    {
        public string ActorId { get; set; } = string.Empty;
        public long PeerId { get; set; }
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        public int TeleportCount { get; set; }
        public string GetActorId() => ActorId;
        public long GetPeerId() => PeerId;
        public Table GetPosition()
        {
            var t = new Table(null);
            t["x"] = X;
            t["y"] = Y;
            t["z"] = Z;
            return t;
        }
        public void Teleport(float x, float y, float z)
        {
            X = x; Y = y; Z = z;
            TeleportCount++;
        }
    }

    private static void BindMockServer(LuaState serverLua, params TestPlayerHandle[] players)
    {
        UserData.RegisterType<TestPlayerHandle>();
        var handlers = new List<(int Id, string Event, string Owner, DynValue Fn)>();
        int nextId = 0;

        var tbl = new Table(serverLua.Global.Script);
        tbl["On"] = (Func<string, DynValue, string?, int>)((ev, fn, owner) =>
        {
            int id = ++nextId;
            handlers.Add((id, ev, owner ?? "", fn));
            return id;
        });
        tbl["Off"] = (Func<int, bool>)(id =>
        {
            int idx = handlers.FindIndex(h => h.Id == id);
            if (idx < 0) return false;
            handlers.RemoveAt(idx);
            return true;
        });
        tbl["ClearOwner"] = (Action<string>)(owner => handlers.RemoveAll(h => h.Owner == owner));
        tbl["GetPlayerByPeer"] = (Func<long, TestPlayerHandle?>)(peer =>
            players.FirstOrDefault(p => p.PeerId == peer));
        tbl["GetPlayer"] = (Func<string, TestPlayerHandle?>)(actorId =>
        {
            string norm = (actorId ?? string.Empty).Trim();
            return players.FirstOrDefault(p => string.Equals(p.ActorId, norm, StringComparison.OrdinalIgnoreCase));
        });
        tbl["GetPlayers"] = (Func<Table>)(() =>
        {
            var res = new Table(serverLua.Global.Script);
            foreach (var p in players)
                res.Append(UserData.Create(p));
            return res;
        });
        tbl["Dispatch"] = (Func<string, Table, bool?, bool>)((name, ctx, decision) =>
        {
            bool isDecision = decision ?? false;
            foreach (var entry in handlers.Where(h => h.Event == name).ToArray())
            {
                serverLua.Global.Script.Call(entry.Fn, DynValue.NewTable(ctx));
                if (isDecision && ctx.Get("cancel").CastToBool())
                    return false;
            }
            return true;
        });
        serverLua.Global.SetValue("Server", DynValue.NewTable(tbl));
    }

    [TestMethod]
    public void StatsStatusEffectsAndVitalsComposeCleanly()
    {
        var script = TestLua.CreateScript();
        script.DoString("""
            local Session = require('Core.Session')
            local Stats = require('Core.Stats')
            local StatusEffects = require('Core.StatusEffects')
            local Vitals = require('Core.Vitals')

            Stats.Init()
            StatusEffects.Init()
            Vitals.Init()

            local actor = 'player:TestHero'
            Stats.EnsureDefaults(actor, { max_hp = 100, armor = 100 })
            assert(Stats.Get(actor, 'max_hp') == 100)
            Stats.SetModifier(actor, 'gear', 'max_hp', 20)
            Stats.SetMultiplier(actor, 'buff', 'max_hp', 1.5)
            assert(Stats.Get(actor, 'max_hp') == 180)
            Stats.RemoveSource(actor, 'buff')
            Stats.RemoveSource(actor, 'gear')
            assert(Stats.Get(actor, 'max_hp') == 100)

            local ticks = 0
            StatusEffects.Register({
                id = 'burn',
                name = 'Burning',
                tone = 'danger',
                duration = 2.0,
                maxStacks = 3,
                stackPolicy = 'stack',
                tickInterval = 0.5,
                modifiers = { armor = -25 },
                onTick = function(a, inst)
                    ticks = ticks + inst.stacks
                    Vitals.Damage(a, 5 * inst.stacks, { type = 'true', source = 'burn', bypassInvuln = true })
                end,
            })

            local ok = StatusEffects.Apply(actor, 'burn')
            assert(ok and StatusEffects.GetStacks(actor, 'burn') == 1)
            assert(Stats.Get(actor, 'armor') == 75)
            StatusEffects.Apply(actor, 'burn')
            assert(StatusEffects.GetStacks(actor, 'burn') == 2)
            assert(Stats.Get(actor, 'armor') == 50)

            StatusEffects.Tick(1.0)
            assert(ticks == 4, 'expected 4 stacked ticks, got ' .. tostring(ticks))
            assert(Vitals.Get(actor, 'health') == 80, 'expected 80 hp, got ' .. tostring(Vitals.Get(actor, 'health')))

            StatusEffects.Tick(1.1)
            assert(not StatusEffects.Has(actor, 'burn'))
            assert(Stats.Get(actor, 'armor') == 100)

            local before = Vitals.Get(actor, 'health')
            local dmgOk, dmgCtx = Vitals.Damage(actor, 20, { type = 'physical', source = 'slime' })
            assert(dmgOk and math.abs(dmgCtx.amount - 10) < 0.01)
            assert(math.abs(Vitals.Get(actor, 'health') - (before - 10)) < 0.01)

            local shieldSub = Session.On('game.vitals.before_damage', function(ctx)
                if ctx.source == 'blocked' then ctx.cancel = true end
            end, 'test_shield')
            assert(not Vitals.Damage(actor, 50, { type = 'true', source = 'blocked' }))
            Session.Off(shieldSub)

            -- Alive actor cannot respawn
            assert(not Vitals.Respawn(actor))

            -- Lethal damage -> death -> respawn restores health and teleports
            Vitals.SetSpawnPoint(actor, { x = 10, y = 20, z = 30 })
            local diedFired = false
            local diedSub = Session.On('game.vitals.died', function() diedFired = true end, 'test_death')
            Vitals.Damage(actor, 500, { type = 'true', source = 'lava' })
            assert(Vitals.IsDead(actor) and diedFired)
            assert(Vitals.Respawn(actor))
            assert(not Vitals.IsDead(actor) and Vitals.Get(actor, 'health') == 100)
            Session.Off(diedSub)
            """);
    }

    [TestMethod]
    public void ContainersInventoryLootHarvestingAndCraftingWorkAcrossPlayerAndMachines()
    {
        using var lua = CreateHostLua();
        BindEntities(lua).Spawn("bench", Vector3.One, customId: "chest_1");
        lua.Global.DoString("""
            Player = { x = 0, y = 0, z = 0 }
            local Containers = require('Core.Containers')
            local Inventory = require('Core.Inventory')
            local Stats = require('Core.Stats')
            local Interaction = require('Core.Interaction')
            local Harvesting = require('Core.Harvesting')
            local Crafting = require('Core.Crafting')

            Stats.Init()
            Containers.Init()
            Inventory.Init({ starterGear = false })
            Interaction.Init()
            Harvesting.RegisterDefaults()
            Crafting.Init()

            local actor = 'player:Crafter'
            local invId = Inventory.GetContainerId(actor)

            Inventory.Add(actor, 'tool_plasma_wrench', 1)
            assert(Inventory.Equip(actor, 'mainhand', 'tool_plasma_wrench'))
            assert(Stats.Get(actor, 'build_speed') == 15)

            local hOk, drops = Harvesting.Harvest(actor, 'copper', { rng = function() return 0.5 end })
            assert(hOk and #drops == 1 and drops[1].id == 'copper_ore' and drops[1].count >= 1)

            local machineIn = 'machine:smelter_1:in'
            local machineOut = 'machine:smelter_1:out'
            Containers.Open(machineIn, { capacity = 4 })
            Containers.Open(machineOut, { capacity = 4 })
            Inventory.Add(actor, 'copper_ore', 4)
            assert(Containers.Transfer(invId, machineIn, 'copper_ore', 4, actor))
            assert(Containers.Count(machineIn, 'copper_ore') == 4)

            Crafting.RegisterRecipe({
                id = 'machine_smelt',
                name = 'Smelt Copper (Timed)',
                stationTag = 'smelter',
                craftTime = 1.0,
                inputs = { { tag = 'ore', count = 2 } },
                outputs = { { id = 'copper_ingot', count = 1 } },
            })
            assert(not Crafting.CanCraft('machine_smelt', machineIn, {}))
            local cOk = Crafting.Craft('machine_smelt', machineIn, machineOut, {
                stationTag = 'smelter',
                queueId = 'smelter_1',
            })
            assert(cOk)
            assert(Containers.Count(machineIn, 'copper_ore') == 2)
            assert(Containers.Count(machineOut, 'copper_ingot') == 0)

            Crafting.Tick(1.1)
            assert(Containers.Count(machineOut, 'copper_ingot') == 1)

            assert(Containers.MoveSlot(machineOut, 1, invId, 5, 1, actor))
            assert(Containers.GetSlot(invId, 5).id == 'copper_ingot')

            local opened = false
            Interaction.Register('chest_1', {
                label = 'Open Chest',
                onInteract = function(a, target) opened = (a == actor and target == 'chest_1') end,
            })
            assert(Interaction.TryInteract(actor, 'chest_1') and opened)
            """);
    }

    [TestMethod]
    public void MissingRemovalRequirementsReturnReasonsWithoutChangingItems()
    {
        using var lua = CreateHostLua();
        new PlayerDataStore().BindLua(lua);
        lua.Global.DoString("""
            local Containers = require('Core.Containers')
            local Crafting = require('Core.Crafting')
            local Items = require('Core.Items')
            Containers.Init()
            Crafting.Init({registerDefaults = false})
            Items.Register({id = 'test_stone', name = 'Test Stone', tags = {'stone'}, maxStack = 64})
            local id = 'test:missing_requirements'
            Containers.Open(id, {capacity = 3})
            assert(Containers.Add(id, 'test_stone', 1))

            local ok, reason = Containers.PlanRemoval(id, {{id = ' TEST_STONE ', count = 2}})
            assert(not ok and reason == 'missing test_stone')
            ok, reason = Containers.PlanRemoval(id, {{tag = 'ORE', count = 1}})
            assert(not ok and reason == 'missing tag:ore')
            ok, reason = Containers.PlanRemoval(id, {{id = 'test_stone', tag = 'ore', count = 2}})
            assert(not ok and reason == 'missing test_stone')
            ok, reason = Containers.PlanRemoval(id, {{count = 1}})
            assert(not ok and reason == 'invalid requirement')
            assert(Containers.Count(id, 'test_stone') == 1)

            Crafting.RegisterRecipe({id = 'missing_stone_recipe', inputs = {{id = 'test_stone', count = 2}},
                outputs = {{id = 'test_stone', count = 1}}})
            ok, reason = Crafting.CanCraft('missing_stone_recipe', id)
            assert(not ok and reason == 'missing test_stone')
            ok, reason = Crafting.Craft('missing_stone_recipe', id)
            assert(not ok and reason == 'missing test_stone')
            assert(Containers.Count(id, 'test_stone') == 1)
            """);
    }

    [TestMethod]
    public void ConservationRollbackOwnershipMigrationAndUiBugsAreFixed()
    {
        using var lua = CreateHostLua();
        var tokens = new TokenRegistry();
        tokens.BindLua(lua);
        var overlay = new ScreenOverlay(new NoopScreenBackend());
        overlay.BindLua(lua);
        var store = new PlayerDataStore();
        store.BindLua(lua);

        // Seed legacy inventory before Inventory.Init runs
        lua.Global.DoString("""
            PlayerData.Set('player:LegacyUser', 'inventory', { copper_ore = 5, stone = 3 })
            """);

        lua.Global.DoString("""
            local Session = require('Core.Session')
            local Items = require('Core.Items')
            local Containers = require('Core.Containers')
            local Inventory = require('Core.Inventory')
            local Stats = require('Core.Stats')
            local Crafting = require('Core.Crafting')
            local Hotbar = require('Core.Hotbar')
            local Catalog = require('Core.Build.Catalog')
            local UI = require('lib.LunarUI')
            local SearchList = require('GUI.Components.SearchList')
            local InventoryUI = require('GUI.Inventory')
            local ContainerUI = require('GUI.Container')

            Session.SetLocalActorId('player:LegacyUser')
            Session.Init()
            Stats.Init()
            Containers.Init()
            Inventory.Init({ actorId = 'player:LegacyUser', starterGear = true })
            Crafting.Init()

            -- 1. Legacy save migration imported items and did NOT grant duplicate starter gear
            local actor = 'player:LegacyUser'
            assert(Inventory.Count(actor, 'copper_ore') == 5, 'legacy copper_ore count=' .. tostring(Inventory.Count(actor, 'copper_ore')))
            assert(Inventory.Count(actor, 'stone') == 3, 'legacy stone count=' .. tostring(Inventory.Count(actor, 'stone')))
            assert(Inventory.Count(actor, 'suit_lunar') == 0, 'legacy save must not re-grant starter gear')

            local full = 'player:Full'
            PlayerData.Set(full, 'inventory', { stone = 70 })
            Inventory.EnsureActor(full, 1)
            assert(Inventory.Count(full, 'stone') == 64)
            assert(PlayerData.Get(full, 'inventory_migrated').overflow.stone == 6)
            assert(Inventory.Remove(full, 'stone', 2))
            assert(Inventory.Count(full, 'stone') == 64)
            assert(PlayerData.Get(full, 'inventory_migrated').overflow.stone == 4)
            assert(Inventory.Remove(full, 'stone', 64))
            assert(Inventory.Count(full, 'stone') == 4)
            assert(PlayerData.Get(full, 'inventory_migrated').overflow == nil)
            assert(Inventory.Remove(full, 'stone', 4))
            assert(Inventory.Count(full, 'stone') == 0)

            local patient = 'player:Patient'
            local Vitals = require('Core.Vitals')
            Vitals.Init()
            Inventory.Add(patient, 'medkit', 2)
            assert(not Inventory.UseItem(patient, 'medkit'))
            Vitals.Set(patient, 'health', 50)
            local veto = Session.On('game.vitals.before_heal', function(ctx) ctx.cancel = true end)
            assert(not Inventory.UseItem(patient, 'medkit'))
            Session.Off(veto)
            assert(Inventory.Count(patient, 'medkit') == 2 and Vitals.Get(patient, 'health') == 50)
            assert(Inventory.UseItem(patient, 'medkit'))
            assert(Inventory.Count(patient, 'medkit') == 1 and Vitals.Get(patient, 'health') == 85)
            local stale = Session.On('game.vitals.before_heal', function() Inventory.Remove(patient, 'medkit', 1) end)
            assert(not Inventory.UseItem(patient, 'medkit'))
            Session.Off(stale)
            assert(Inventory.Count(patient, 'medkit') == 0 and Vitals.Get(patient, 'health') == 85)
            Vitals.Shutdown()

            -- 2. HasAll / ConsumeAll atomic survival build helpers
            assert(Inventory.HasAll(actor, { copper_ore = 2, stone = 2 }), 'HasAll should be true')
            assert(not Inventory.HasAll(actor, { copper_ore = 10 }), 'HasAll 10 should be false')
            assert(Inventory.ConsumeAll(actor, { copper_ore = 2, stone = 1 }), 'ConsumeAll should succeed')
            assert(Inventory.Count(actor, 'copper_ore') == 3 and Inventory.Count(actor, 'stone') == 2, 'post-consume counts mismatch')

            -- 3. Overlapping tags conservation: 2 logs carrying both 'wood' and 'fuel' must NOT satisfy 2 wood + 1 fuel
            Items.Register({ id = 'oak_log', name = 'Oak Log', tags = { 'wood', 'fuel' }, maxStack = 16 })
            -- A decision hook may replace a later ingredient after planning.
            local testId = 'test:stale'
            Containers.Open(testId, { capacity = 3 })
            Containers.Add(testId, 'stone', 2)
            Containers.Add(testId, 'oak_log', 1, { meta = { origin = { zone = 1 } } })
            local planned, plan = Containers.PlanRemoval(testId, { { id = 'stone' }, { id = 'oak_log' } })
            assert(planned and #plan == 2)
            Containers.GetSlot(testId, 2).meta.origin.zone = 2
            assert(not Containers.CommitPlan(testId, plan))
            assert(Containers.Count(testId, 'stone') == 2)
            assert(not Containers.MoveSlot(testId, 1, testId, 2.5))
            local valid, repeated = Containers.PlanRemoval(testId, { { id = 'stone' }, { id = 'stone' } })
            assert(valid and Containers.Remove(testId, 'stone', 1))
            assert(not Containers.CommitPlan(testId, repeated))
            assert(Containers.Count(testId, 'stone') == 1)

            Containers.Open('test:craft_in', { capacity = 2 })
            Containers.Open('test:craft_out', { capacity = 1 })
            Containers.Add('test:craft_in', 'oak_log', 2)
            Crafting.RegisterRecipe({
                id = 'campfire_overlap',
                name = 'Campfire',
                craftTime = 0,
                inputs = { { tag = 'wood', count = 2 }, { tag = 'fuel', count = 1 } },
                outputs = { { id = 'stone', count = 1 } },
            })
            assert(not Crafting.CanCraft('campfire_overlap', 'test:craft_in'), 'CanCraft overlapping tags must be false')
            assert(not Crafting.Craft('campfire_overlap', 'test:craft_in', 'test:craft_out'), 'Craft overlapping tags must fail')
            assert(Containers.Count('test:craft_in', 'oak_log') == 2, 'failed craft must not consume logs')

            -- 4. Full output rollback restores exact input slots with durability & metadata
            Items.Register({ id = 'custom_tool', name = 'Custom Tool', tags = { 'salvage' }, maxStack = 1, maxDurability = 100 })
            Containers.Open('test:full_in', { capacity = 2 })
            Containers.Open('test:full_out', { capacity = 1 })
            Containers.Add('test:full_out', 'stone', 64)
            Containers.Add('test:full_in', 'custom_tool', 1, { durability = 42, meta = { maker = 'alice' } })
            Crafting.RegisterRecipe({
                id = 'salvage_tool',
                name = 'Salvage',
                craftTime = 0,
                inputs = { { tag = 'salvage', count = 1 } },
                outputs = { { id = 'copper_ingot', count = 1 } },
            })
            local okCraft, errCraft = Crafting.Craft('salvage_tool', 'test:full_in', 'test:full_out')
            assert(not okCraft and errCraft == 'container full', 'full output expected, got ' .. tostring(errCraft))
            local restoredSlot = Containers.GetSlot('test:full_in', 1)
            assert(restoredSlot and restoredSlot.durability == 42 and restoredSlot.meta and restoredSlot.meta.maker == 'alice',
                'rollback must restore exact durability and metadata')

            -- 5. Transfer preserves item durability & metadata and rolls back cleanly on full destination
            Containers.Open('test:xfer_dst', { capacity = 1 })
            Containers.Add('test:xfer_dst', 'custom_tool', 1, { durability = 99, meta = { maker = 'bob' } })
            assert(not Containers.Transfer('test:full_in', 'test:xfer_dst', 'custom_tool', 1), 'Transfer to full dst must fail')
            local untouchedDst = Containers.GetSlot('test:xfer_dst', 1)
            assert(untouchedDst.durability == 99 and untouchedDst.meta.maker == 'bob', 'untouched dst mutated')
            Containers.Open('test:xfer_clean', { capacity = 2 })
            assert(Containers.Transfer('test:full_in', 'test:xfer_clean', 'custom_tool', 1), 'Transfer to clean dst must succeed')
            local moved = Containers.GetSlot('test:xfer_clean', 1)
            assert(moved and moved.durability == 42 and moved.meta and moved.meta.maker == 'alice', 'moved metadata lost')

            -- 6. Timed craft persists across Shutdown/Init and CancelJob refunds exact inputs
            Containers.Open('test:timed_in', { capacity = 2 })
            Containers.Open('test:timed_out', { capacity = 2 })
            Containers.Add('test:timed_in', 'custom_tool', 1, { durability = 37, meta = { tag = 'keep' } })
            Crafting.RegisterRecipe({
                id = 'upgrade_tool',
                name = 'Upgrade',
                craftTime = 5.0,
                inputs = { { id = 'custom_tool', count = 1 } },
                outputs = { { id = 'copper_ingot', count = 1 } },
            })
            assert(Crafting.Craft('upgrade_tool', 'test:timed_in', 'test:timed_out', { queueId = 'bench_1' }), 'timed craft enqueue failed')
            assert(Containers.Count('test:timed_in', 'custom_tool') == 0, 'timed craft did not consume input')
            Crafting.Shutdown()
            Crafting.Init({ registerDefaults = false })
            assert(#Crafting.GetQueue('bench_1') == 1, 'timed queue must persist across Shutdown/Init')
            local sawRefund = false
            local sub = Session.On('game.container.changed', function(ctx)
                if ctx.id == 'test:timed_in' then
                    sawRefund = #Crafting.GetQueue('bench_1') == 0
                end
            end)
            assert(Crafting.CancelJob('bench_1', 1), 'CancelJob failed')
            Session.Off(sub)
            assert(sawRefund, 'observers must not see a refundable job after its inputs are returned')
            local refunded = Containers.GetSlot('test:timed_in', 1)
            assert(refunded and refunded.durability == 37 and refunded.meta and refunded.meta.tag == 'keep', 'CancelJob did not restore metadata')

            -- 7. Equipment ownership invariant: removing the only equipped wrench unequips and removes stats
            Inventory.Add(actor, 'tool_plasma_wrench', 1)
            assert(Inventory.Equip(actor, 'mainhand', 'tool_plasma_wrench'), 'Equip wrench failed')
            assert(Stats.Get(actor, 'build_speed') == 115, 'build_speed=' .. tostring(Stats.Get(actor, 'build_speed')))
            Containers.Open('test:chest', { capacity = 6 })
            assert(Containers.Transfer(Inventory.GetContainerId(actor), 'test:chest', 'tool_plasma_wrench', 1), 'Transfer wrench failed')
            assert(Inventory.GetEquipped(actor, 'mainhand') == nil, 'unowned item must be unequipped')
            assert(Stats.Get(actor, 'build_speed') == 100, 'unowned item stat modifiers must be removed')

            -- 8. Catalog.Clear works on non-empty catalog
            Catalog.Register({ id = 'clear_test_block', name = 'Clear Test', kind = 'grid_block' })
            Catalog.Clear()
            assert(Catalog.Get('clear_test_block') == nil, 'Catalog.Clear failed')

            -- 9. GUI fixes: real TokenRegistry modal gates, Hotbar.GetActiveIndex, Container 27 slots, Hover 4 args, SearchList UI.Input
            Hotbar.Select(actor, 3)
            assert(InventoryUI.AssignToActiveSlot(actor, 'stone'), 'AssignToActiveSlot failed')
            assert(Hotbar.GetSlot(actor, 3) == 'stone', 'Hotbar slot 3 expected stone')

            InventoryUI.Open(actor)
            assert(InventoryUI.IsOpen(), 'InventoryUI not open')
            -- Trigger hover on occupied slot to verify 4-arg onSlotHover works without indexing a boolean
            local slot1 = InventoryUI._grid:GetSlot(1)
            slot1:Emit('PointerEnter')
            assert(InventoryUI._tooltip.visible == true, 'tooltip must open on hover')
            slot1:Emit('PointerLeave')
            assert(InventoryUI._tooltip.visible == false, 'tooltip must hide on leave')
            InventoryUI.Close()

            ContainerUI.Open('test:chest', { title = 'Chest' })
            assert(ContainerUI._playerPane.grid:GetSlotCount() == 27, 'ContainerUI player pane must display all 27 slots')
            ContainerUI.Close()

            -- SearchList uses editable UI.Input
            local sl = SearchList({ items = { { id = 'alpha', name = 'Alpha' }, { id = 'beta', name = 'Beta' } } })
            assert(sl._searchBox:IsA(UI.Input), 'SearchList search box must be an editable UI.Input')
            sl._searchBox:SetText('bet')
            assert(sl:GetQuery() == 'bet', 'SearchList query=' .. tostring(sl:GetQuery()))

            InventoryUI.Destroy()
            ContainerUI.Destroy()
            Crafting.Shutdown()
            Inventory.Shutdown()
            Containers.Shutdown()
            Stats.Shutdown()
            Session.Shutdown()
            """);
    }

    [TestMethod]
    public void ProgressionSurvivesLuaRestartWithoutStackingLevelBonuses()
    {
        var store = new PlayerDataStore();
        using (var first = CreateHostLua())
        {
            store.BindLua(first);
            first.Global.DoString("""
                require('Core.Engineering').Init()
                assert(require('Core.Progression').Award('player:Miner', 'engineering', 51))
                require('Core.Engineering').Shutdown()
                """);
        }

        using var second = CreateHostLua();
        store.BindLua(second);
        second.Global.DoString("""
            require('Core.Engineering').Init()
            local p = require('Core.Progression')
            local actor = 'PLAYER:MINER'
            local level, xp, threshold = p.Get(actor, 'engineering')
            assert(level == 2 and xp == 51 and threshold == 100)
            assert(p.Requires('engineering', 2)(actor))
            local stats = require('Core.Stats')
            assert(stats.Get(actor, 'build_speed') == 10)
            assert(p.Award(actor, 'engineering', 49))
            assert(stats.Get(actor, 'build_speed') == 15)
            """);
    }

    [TestMethod]
    public void DedicatedWorldLoadsBundledGameplayAndValidatesEntityReach()
    {
        using var fixture = new GameplayHostFixture();
        using var identity = PlayerIdentity.CreateEphemeral();
        using var alice = fixture.Connect("Alice", identity);
        using var bob = fixture.Connect("Bob");
        var host = fixture.Host;
        var a = host.Players[alice.PeerId];
        var clientLua = alice.Session.Lua;
        new PlayerDataStore().BindLua(clientLua);
        clientLua.Global.DoString("""
            local session = require("Core.Session")
            session.Init()
            require("Core.Stats").Init()
            require("Core.Containers").Init()
            require("Core.Inventory").Init({showHotbar = false, bindInputs = false})
            session.RequestInitialSync(function(ok) synced = ok end)
            """);
        Assert.AreEqual(a.ActorId.ToUpperInvariant(), clientLua.Global.DoString("return require('Core.Session').GetLocalActorId():upper()").String);
        void PumpClients()
        {
            for (int i = 0; i < 16; i++)
            {
                fixture.Pump();
                alice.Session.Pump();
                bob.Session.Pump();
                Thread.Sleep(2);
            }
        }
        PumpClients();
        Assert.IsTrue(clientLua.Global.GetValue("synced").Boolean);
        clientLua.Global.DoString("""
            local actor = require("Core.Session").GetLocalActorId()
            assert(require("Core.Inventory").Count(actor, "field_kit") == 1, "missing owner inventory")
            """);
        var b = host.Players[bob.PeerId];
        host.EntityManager.Spawn("treasure_chest", a.Node.Position + Vector3.UnitX, customId: "supply");
        b.Node.Position = a.Node.Position + (Vector3.UnitX * 40);
        host.Lua.Global.SetValue("alice", DynValue.NewString(a.ActorId));
        host.Lua.Global.SetValue("bob", DynValue.NewString(b.ActorId));
        host.Lua.Global.DoString("""
            local session = require("Core.Session")
            assert(session.IsDedicated() and session._initialized, "server entry point did not initialize")
            assert(require("Core.Crafting").GetRecipe("craft_plasma_wrench"), "engineering rules missing")
            assert(require("Core.Stats").GetBase(alice, "build_speed") == 100)
            assert(session.IsWithinReach(alice, "supply", 5))
            assert(not session.IsWithinReach(bob, "supply", 5))
            assert(not session.IsWithinReach("unknown", "supply", 5))
            assert(not session.IsWithinReach(alice, "missing", 5))
            local interaction = require("Core.Interaction")
            local inventory = require("Core.Inventory")
            local containers = require("Core.Containers")
            assert(not interaction.TryInteract(bob, "supply"))
            assert(interaction.TryInteract(alice, "supply"))
            assert(containers.GetCapacity("chest:supply") == 18)
            assert(inventory.Count(alice, "field_kit") == 1)
            assert(inventory.UseItem(alice, "field_kit"))
            assert(inventory.Count(alice, "field_kit") == 0)
            assert(not inventory.UseItem(alice, "field_kit"))
            assert(inventory.Equip(alice, "mainhand", "tool_plasma_wrench"))
            local seam = Entities.FindByPrefab("copper_seam")[1]
            local bench = Entities.FindByPrefab("field_bench")[1]
            assert(require("Core.Crafting").ResolveStationTag(alice, bench:GetId()) == "workbench")
            local inv = inventory.GetContainerId(alice)
            assert(interaction.TryInteract(alice, seam:GetId()))
            assert(not interaction.TryInteract(alice, seam:GetId()))
            assert(inventory.Count(alice, "stone") == 1)
            assert(inventory.Count(alice, "copper_ore") >= 1)
            assert(containers.GetSlot(inv, 2).durability == 199)
            assert(containers.MoveSlot(inv, 3, "chest:supply", 1, 1, alice))
            assert(containers.Count("chest:supply", "copper_ore") == 1, "wrong deposit")
            assert(not containers.MoveSlot("chest:supply", 1, inventory.GetContainerId(bob), 4, 1, bob))
            assert(require("Core.Stats").GetBase(alice, "xp:engineering") == 5)
            """);

        clientLua.Global.DoString("""
            require("Core.Containers").Watch("chest:supply", function(ok) watching = ok end)
            """);
        PumpClients();
        Assert.IsTrue(clientLua.Global.GetValue("watching").Boolean);
        var savedPosition = a.Node.Position;
        a.Node.Position += Vector3.UnitX * 50;
        host.Lua.Global.DoString("require('Core.Containers').Add('chest:supply', 'stone', 1)");
        a.Node.Position = savedPosition;
        PumpClients();
        Assert.IsTrue(clientLua.Global.DoString("return require('Core.Containers').Get('chest:supply') == nil").Boolean);
        fixture.Disconnect(bob);
        fixture.Disconnect(alice);
        fixture.Restart();
        using var returning = fixture.Connect("Alice", identity);
        var restored = fixture.Host;
        Assert.AreEqual(a.ActorId, restored.Players[returning.PeerId].ActorId);
        restored.Lua.Global.SetValue("alice", DynValue.NewString(a.ActorId));
        restored.Lua.Global.DoString("""
            local inventory = require("Core.Inventory")
            local containers = require("Core.Containers")
            assert(inventory.Count(alice, "field_kit") == 0, "kit duplicated")
            assert(inventory.GetEquipped(alice, "mainhand") == "tool_plasma_wrench", "equipment lost")
            assert(containers.GetSlot(inventory.GetContainerId(alice), 2).durability == 199, "tool wear lost")
            assert(require("Core.Stats").GetBase(alice, "xp:engineering") == 5, "XP lost")
            assert(require("Core.Interaction").TryInteract(alice, "supply"))
            assert(containers.Count("chest:supply", "copper_ore") == 1, "chest inventory lost")
            """);
    }

    [TestMethod]
    public void MultiplayerChannelsSyncSecurityAndTeardownWorkOverRealNetExpose()
    {
        var network = new LoopbackNetwork();
        using var serverPeer = network.Server;
        using var alicePeer = network.ConnectClient();
        using var bobPeer = network.ConnectClient();

        var netErrors = new List<string>();
        using var serverNet = new NetExposeRuntime(serverPeer, isDedicated: true, logError: msg => netErrors.Add("server:" + msg));
        using var aliceNet = new NetExposeRuntime(alicePeer, isDedicated: false, logError: msg => netErrors.Add("alice:" + msg));
        using var bobNet = new NetExposeRuntime(bobPeer, isDedicated: false, logError: msg => netErrors.Add("bob:" + msg));

        using var serverLua = CreateHostLua();
        using var aliceLua = CreateHostLua();
        using var bobLua = CreateHostLua();

        var serverStore = new PlayerDataStore();
        serverStore.BindLua(serverLua);
        serverNet.BindLua(serverLua);
        aliceNet.BindLua(aliceLua);
        bobNet.BindLua(bobLua);

        var aliceTokens = new TokenRegistry();
        aliceTokens.BindLua(aliceLua);
        var aliceOverlay = new ScreenOverlay(new NoopScreenBackend());
        aliceOverlay.BindLua(aliceLua);

        var aliceServerHandle = new TestPlayerHandle
        {
            ActorId = "player:uid_alice",
            PeerId = alicePeer.LocalPeerId,
            X = 0, Y = 0, Z = 0,
        };
        var bobServerHandle = new TestPlayerHandle
        {
            ActorId = "player:uid_bob",
            PeerId = bobPeer.LocalPeerId,
            X = 50, Y = 0, Z = 50,
        };
        BindMockServer(serverLua, aliceServerHandle, bobServerHandle);
        var entities = BindEntities(serverLua);
        entities.Spawn("bench", Vector3.One, customId: "station_near");
        entities.Spawn("bench", new Vector3(100, 0, 100), customId: "station_far");

        void PumpAll(int rounds = 12, Func<bool>? until = null)
        {
            if (until is not null)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (!until() && sw.ElapsedMilliseconds < 2000)
                {
                    network.PumpAll();
                    serverNet.Pump();
                    aliceNet.Pump();
                    bobNet.Pump();
                    Thread.Sleep(2);
                }
            }
            for (int i = 0; i < rounds; i++)
            {
                network.PumpAll();
                serverNet.Pump();
                aliceNet.Pump();
                bobNet.Pump();
                Thread.Sleep(2);
            }
        }

        // Initialize server subsystems & seed Alice's inventory + spawn point + stations
        serverLua.Global.DoString("""
            local Session = require('Core.Session')
            local Stats = require('Core.Stats')
            local StatusEffects = require('Core.StatusEffects')
            local Vitals = require('Core.Vitals')
            local Containers = require('Core.Containers')
            local Inventory = require('Core.Inventory')
            local Interaction = require('Core.Interaction')
            local Crafting = require('Core.Crafting')

            Session.Init()
            Stats.Init()
            StatusEffects.Init()
            Vitals.Init()
            Containers.Init()
            Inventory.Init({ starterGear = false })
            Interaction.Init()
            Crafting.Init()

            local alice = 'player:uid_alice'
            local bob = 'player:uid_bob'
            Inventory.EnsureActor(alice)
            Inventory.EnsureActor(bob)
            require('Core.Engineering').Init()
            assert(require('Core.Progression').Award(alice, 'engineering', 10))
            Stats.EnsureDefaults(alice, { hp = 100, max_hp = 100, armor = 0 })
            Vitals.SetSpawnPoint(alice, { x = 10, y = 20, z = 30 })

            Inventory.Add(alice, 'suit_lunar', 1)
            Inventory.Add(alice, 'copper_ore', 4)

            Containers.Open('world:crate_1', { capacity = 6, public = true })
            Containers.Add('world:crate_1', 'stone', 3)

            Crafting.RegisterRecipe({
                id = 'anvil_sword',
                name = 'Anvil Sword',
                stationTag = 'anvil',
                craftTime = 0,
                inputs = { { id = 'copper_ore', count = 2 } },
                outputs = { { id = 'copper_ingot', count = 1 } },
            })
            Crafting.RegisterStation('bench', 'anvil', { isPrefab = true, range = 6.0 })
            assert(Crafting.ResolveStationTag(alice, 'station_near') == 'anvil')
            assert(not Crafting.ResolveStationTag(alice, 'station_far'))
            """);

        // Initialize Alice & Bob clients and run initial handshake
        const string clientInitScript = """
            local Session = require('Core.Session')
            local Stats = require('Core.Stats')
            local StatusEffects = require('Core.StatusEffects')
            local Vitals = require('Core.Vitals')
            local Containers = require('Core.Containers')
            local Inventory = require('Core.Inventory')
            local Interaction = require('Core.Interaction')
            local Crafting = require('Core.Crafting')
            local RespawnModal = require('GUI.RespawnModal')

            Session.Init()
            Stats.Init()
            StatusEffects.Init()
            Vitals.Init()
            Containers.Init()
            Inventory.Init({ showHotbar = false, bindInputs = false })
            Interaction.Init()
            Crafting.Init()
            require('Core.Engineering').Init()
            RespawnModal.Init()

            syncDone = false
            syncErr = nil
            reqRet = Session.RequestInitialSync(function(ok, actorIdOrErr)
                syncDone = ok == true
                if ok then
                    syncedActor = actorIdOrErr
                else
                    syncErr = tostring(actorIdOrErr)
                end
            end)
            """;
        aliceLua.Global.DoString(clientInitScript);
        bobLua.Global.DoString(clientInitScript);
        PumpAll(12, () => aliceLua.Global.GetValue("syncDone").Boolean && bobLua.Global.GetValue("syncDone").Boolean);

        var aliceIsClient = aliceLua.Global.DoString("return Net ~= nil and Net.IsClient()").Boolean;
        var serverHelloCalls = serverLua.Global.GetValue("helloCalls").Number;
        var aliceReqRet = aliceLua.Global.GetValue("reqRet").CastToString();
        Assert.IsTrue(aliceLua.Global.GetValue("syncDone").Boolean,
            $"Alice initial sync should succeed (aliceIsClient={aliceIsClient}, reqRet={aliceReqRet}, serverHelloCalls={serverHelloCalls}, syncErr={aliceLua.Global.GetValue("syncErr").CastToString()}, bobDone={bobLua.Global.GetValue("syncDone").Boolean}, bobErr={bobLua.Global.GetValue("syncErr").CastToString()}) | netErrors=" + string.Join("; ", netErrors));
        Assert.AreEqual("PLAYER:UID_ALICE", aliceLua.Global.GetValue("syncedActor").String);

        // Initial inventory & stats & vitals synced to Alice
        aliceLua.Global.DoString("""
            local Session = require('Core.Session')
            local Inventory = require('Core.Inventory')
            local Vitals = require('Core.Vitals')
            local Stats = require('Core.Stats')
            local actor = Session.GetLocalActorId()
            assert(Inventory.Count(actor, 'suit_lunar') == 1, 'initial inventory sync failed')
            assert(Vitals.Get(actor, 'health') == 100, 'initial vitals sync failed')
            assert(Stats.Get(actor, 'max_hp') == 100, 'initial stats sync failed')
            """);

        // 1. Alice equips suit_lunar over real Net.Channel
        aliceLua.Global.DoString("""
            local Session = require('Core.Session')
            local Inventory = require('Core.Inventory')
            assert(Inventory.Equip(Session.GetLocalActorId(), 'armor', 'suit_lunar'))
            """);
        PumpAll();

        aliceLua.Global.DoString("""
            local Session = require('Core.Session')
            local Inventory = require('Core.Inventory')
            local Stats = require('Core.Stats')
            local actor = Session.GetLocalActorId()
            assert(Inventory.GetEquipped(actor, 'armor') == 'suit_lunar', 'equip sync failed')
            assert(Stats.Get(actor, 'armor') == 20, 'equip stat sync failed')
            """);

        // 2. Bob tries to steal from Alice's inventory -> server MUST reject!
        bobLua.Global.DoString("""
            local Containers = require('Core.Containers')
            local Session = require('Core.Session')
            stealOk = nil
            stealErr = nil
            local ch = Containers._channel
            ch.RequestServer('move_slot', {
                fromId = 'inv:PLAYER:UID_ALICE',
                fromIndex = 1,
                toId = 'inv:' .. Session.GetLocalActorId(),
                toIndex = 1,
            }, function(err, res)
                stealOk = res and res.ok == true
                stealErr = res and res.error
            end)
            """);
        PumpAll(12, () => bobLua.Global.GetValue("stealErr").Type == DataType.String);
        Assert.IsFalse(bobLua.Global.GetValue("stealOk").Boolean, "Cross-actor move_slot must be rejected");
        Assert.AreEqual("access denied", bobLua.Global.GetValue("stealErr").String);

        // 3. Alice watches crate_1 and moves stone from crate_1 into her inventory
        aliceLua.Global.DoString("""
            local Containers = require('Core.Containers')
            watchOk = false
            Containers.Watch('world:crate_1', function(ok)
                watchOk = ok == true
            end)
            """);
        PumpAll(12, () => aliceLua.Global.GetValue("watchOk").Boolean);
        Assert.IsTrue(aliceLua.Global.GetValue("watchOk").Boolean);

        aliceLua.Global.DoString("""
            local Containers = require('Core.Containers')
            local Session = require('Core.Session')
            local Inventory = require('Core.Inventory')
            assert(Containers.Count('world:crate_1', 'stone') == 3, 'crate_1 pre-move count=' .. tostring(Containers.Count('world:crate_1', 'stone')))
            Containers.MoveSlot('world:crate_1', 1, Inventory.GetContainerId(Session.GetLocalActorId()), 5, 2)
            """);
        PumpAll(12, () => aliceLua.Global.DoString("""
            local Containers = require('Core.Containers')
            local Session = require('Core.Session')
            local Inventory = require('Core.Inventory')
            return Containers.Count('world:crate_1', 'stone') == 1 and Inventory.Count(Session.GetLocalActorId(), 'stone') == 2
            """).Boolean);
        aliceLua.Global.DoString("""
            local Containers = require('Core.Containers')
            local Session = require('Core.Session')
            local Inventory = require('Core.Inventory')
            assert(Containers.Count('world:crate_1', 'stone') == 1, 'crate_1 post-move count=' .. tostring(Containers.Count('world:crate_1', 'stone')))
            assert(Inventory.Count(Session.GetLocalActorId(), 'stone') == 2, 'alice stone count=' .. tostring(Inventory.Count(Session.GetLocalActorId(), 'stone')))
            """);

        // 4. Crafting station spoofing rejected; valid in-reach station entity accepted
        aliceLua.Global.DoString("""
            local Crafting = require('Core.Crafting')
            local actor = require('Core.Session').GetLocalActorId()
            local inv = require('Core.Inventory').GetContainerId(actor)
            assert(Crafting.CanCraft('smelt_copper', inv, { actorId = actor }))
            spoofOk = nil
            farOk = nil
            nearOk = nil
            -- Client attempts to claim stationTag without valid stationEntityId
            Crafting.RequestCraft('anvil_sword', { stationTag = 'anvil' }, function(ok) spoofOk = ok end)
            Crafting.RequestCraft('anvil_sword', { stationEntityId = 'station_far' }, function(ok) farOk = ok end)
            Crafting.RequestCraft('anvil_sword', { stationEntityId = 'station_near' }, function(ok, err) nearOk = ok nearError = err end)
            """);
        PumpAll(12, () => aliceLua.Global.GetValue("nearOk").Type == DataType.Boolean && aliceLua.Global.GetValue("spoofOk").Type == DataType.Boolean && aliceLua.Global.GetValue("farOk").Type == DataType.Boolean);
        Assert.IsFalse(aliceLua.Global.GetValue("spoofOk").Boolean, "Client-claimed stationTag without entity must be rejected");
        Assert.IsFalse(aliceLua.Global.GetValue("farOk").Boolean, "Out-of-reach station must be rejected");
        Assert.IsTrue(aliceLua.Global.GetValue("nearOk").Boolean, "In-reach server-registered station must succeed");

        Assert.AreEqual(DataType.Nil, aliceLua.Global.GetValue("nearError").Type);

        // XP uses the owner-only Stats snapshot. Even a client that skips the
        // recipe preview must satisfy the server's gate before spending inputs.
        aliceLua.Global.DoString("""
            local actor = require('Core.Session').GetLocalActorId()
            local P = require('Core.Progression')
            local level, xp = P.Get(actor:lower(), 'engineering')
            assert(level == 0 and xp == 10)
            assert(not P.Award(actor, 'engineering', 100))
            local progress = require('GUI.Progression')
            progress.Init()
            progress.Open()
            assert(progress.IsOpen())
            progress.Close()
            assert(not progress.IsOpen())
            progress.Destroy()
            local ui = require('GUI.Crafting')
            ui.Open()
            assert(ui.IsOpen())
            require('Core.Crafting').RequestCraft('craft_plasma_wrench', {}, function(ok, err)
                lockedReason = err
            end)
            """);
        PumpAll(12, () => aliceLua.Global.GetValue("lockedReason").Type == DataType.String);
        Assert.AreEqual("Requires Engineering 1 (10/20 XP)", aliceLua.Global.GetValue("lockedReason").String);
        aliceLua.Global.DoString("""
            require('Core.Crafting').RequestCraft('smelt_copper', {}, function(ok, err)
                smelted = ok and not err
            end)
            """);
        PumpAll(12, () => aliceLua.Global.GetValue("smelted").Boolean);
        Assert.IsTrue(aliceLua.Global.GetValue("smelted").Boolean);
        aliceLua.Global.DoString("""
            local actor = require('Core.Session').GetLocalActorId()
            local inv = require('Core.Inventory').GetContainerId(actor)
            assert(require('Core.Progression').Get(actor, 'engineering') == 1)
            assert(require('Core.Stats').Get(actor, 'build_speed') == 105,
                'the registry seeds the 100% work-speed baseline, plus 5 per Engineering level')
            local Crafting = require('Core.Crafting')
            assert(Crafting.CanCraft('craft_plasma_wrench', inv, {actorId = actor}))
            Crafting.RequestCraft('craft_plasma_wrench', {}, function(ok) crafted = ok end)
            """);
        PumpAll(12, () => aliceLua.Global.GetValue("crafted").Boolean);
        Assert.IsTrue(aliceLua.Global.GetValue("crafted").Boolean);
        aliceLua.Global.DoString("""
            local actor = require('Core.Session').GetLocalActorId()
            local inventory = require('Core.Inventory')
            assert(inventory.Count(actor, 'tool_plasma_wrench') == 1)
            assert(inventory.Count(actor, 'copper_ingot') == 0)
            require('GUI.Crafting').Destroy()
            """);
        bobLua.Global.DoString("""
            local Stats = require('Core.Stats')
            assert(Stats.GetBase('player:uid_alice', 'xp:engineering') == 0)
            assert(Stats.GetBase('player:uid_bob', 'xp:engineering') == 0)
            """);
        serverLua.Global.DoString("""
            local actor = 'PLAYER:UID_ALICE'
            assert(PlayerData.Get(actor, 'stats')['xp:engineering'] == 20)
            assert(require('Core.Inventory').Count(actor, 'tool_plasma_wrench') == 1)
            """);

        // 5. Respawn rejected while alive, accepted when dead -> opens/closes RespawnModal + calls Teleport
        aliceLua.Global.DoString("""
            local Vitals = require('Core.Vitals')
            local Session = require('Core.Session')
            aliveRespawnOk = nil
            Vitals.Respawn(Session.GetLocalActorId(), function(ok) aliveRespawnOk = ok end)
            """);
        PumpAll(12, () => aliceLua.Global.GetValue("aliveRespawnOk").Type == DataType.Boolean);
        Assert.IsFalse(aliceLua.Global.GetValue("aliveRespawnOk").Boolean, "Respawn while alive must be rejected");

        serverLua.Global.DoString("""
            local Vitals = require('Core.Vitals')
            Vitals.Damage('player:uid_alice', 999, { type = 'true', source = 'meteor' })
            """);
        PumpAll(12, () => aliceLua.Global.DoString("""
            local Vitals = require('Core.Vitals')
            local Session = require('Core.Session')
            return Vitals.IsDead(Session.GetLocalActorId())
            """).Boolean);

        aliceLua.Global.DoString("""
            local Vitals = require('Core.Vitals')
            local Session = require('Core.Session')
            local RespawnModal = require('GUI.RespawnModal')
            assert(Vitals.IsDead(Session.GetLocalActorId()))
            assert(RespawnModal.IsOpen(), 'RespawnModal must open automatically from replicated death state')
            deadRespawnOk = false
            Vitals.Respawn(Session.GetLocalActorId(), function(ok) deadRespawnOk = ok end)
            """);
        PumpAll(12, () => aliceLua.Global.GetValue("deadRespawnOk").Boolean);
        Assert.IsTrue(aliceLua.Global.GetValue("deadRespawnOk").Boolean);
        Assert.AreEqual(1, aliceServerHandle.TeleportCount);
        Assert.AreEqual(10f, aliceServerHandle.X);
        Assert.AreEqual(20f, aliceServerHandle.Y);
        Assert.AreEqual(30f, aliceServerHandle.Z);

        aliceLua.Global.DoString("""
            local Vitals = require('Core.Vitals')
            local Session = require('Core.Session')
            local RespawnModal = require('GUI.RespawnModal')
            assert(not Vitals.IsDead(Session.GetLocalActorId()))
            assert(not RespawnModal.IsOpen(), 'RespawnModal must close after respawn sync')
            """);

        // 6. Channel teardown: Shutdown() must unsubscribe every subId cleanly and allow re-init
        aliceLua.Global.DoString("""
            local Session = require('Core.Session')
            local Stats = require('Core.Stats')
            local StatusEffects = require('Core.StatusEffects')
            local Vitals = require('Core.Vitals')
            local Containers = require('Core.Containers')
            local Inventory = require('Core.Inventory')
            local Interaction = require('Core.Interaction')
            local Crafting = require('Core.Crafting')
            local RespawnModal = require('GUI.RespawnModal')

            RespawnModal.Destroy()
            require('Core.Engineering').Shutdown()
            Crafting.Shutdown()
            Interaction.Shutdown()
            Inventory.Shutdown()
            Containers.Shutdown()
            Vitals.Shutdown()
            StatusEffects.Shutdown()
            Stats.Shutdown()
            Session.Shutdown()

            assert(not Crafting._initialized and not Inventory._initialized and not Session._initialized)

            -- Re-initialize cleanly
            Session.Init()
            Stats.Init()
            StatusEffects.Init()
            Vitals.Init()
            Containers.Init()
            Inventory.Init({ showHotbar = false, bindInputs = false })
            Interaction.Init()
            Crafting.Init()
            require('Core.Engineering').Init()
            assert(Crafting._initialized and Inventory._initialized and Session._initialized)
            """);
    }
}
