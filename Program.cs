using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using Raylib_cs;
using LunarRay.Lua;
using LunarRay.Core;
using LunarRay.Core.Access;
using LunarRay.Core.Audio;
using LunarRay.Core.Entities;
using LunarRay.Core.IO;
using LunarRay.Core.Persistence;
using LunarRay.Core.Sandbox;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.FileSystem;
using LunarRay.Assets;

namespace LunarRay;

internal static class Program
{
    internal static LuaState lua = null!;
    private static readonly Logger _logger = new("Program");

    private const int MinEditGridDepth = 2; // 4.0 units
    private const int MaxEditGridDepth = 7; // 0.125 units
    private const float SculptStep = 0.125f;

    [System.STAThread]
    public static void Main(string[] args)
    {
        var engineSettings = EngineSettings.Load();
        Logger.ConfigureGlobalDebug(engineSettings.Debug);
        Logger.ConfigureGlobalLogLevel(engineSettings.LogLevel);
        _logger.LogInfo($"Engine config: {(engineSettings.SourcePath ?? "<default>")} | debug={engineSettings.Debug}");

        if (TryHandleValidationCli(args, engineSettings))
            return;

        // --- Lua runtime, VFS & Game Boot (scripts/init.lua runs BEFORE window/world creation!) ---
        LuaMainThread.MarkMainThread();
        lua = new LuaState();
        Tokens.ClearAll();
        GameKeys.ClearAll();
        var conditionHost = new ConditionObserverHost(defaultIntervalMs: 250);
        var screenOverlay = new ScreenOverlay();

        LuaFSBinder.BindLua(lua);
        AssetLoader.BindLua(lua);
        string resolvedDataDir = engineSettings.ResolveDataDirectory(AppContext.BaseDirectory);
        LuaFSBinder.SetRoot(resolvedDataDir);
        TaskManager.BindLua(lua);
        Tokens.BindLua(lua);
        GameKeys.BindLua(lua);
        conditionHost.BindLua(lua);
        KeyBindingManager.ApplySettings(engineSettings);
        KeyBindingManager.BindLua(lua);
        screenOverlay.BindLua(lua);

        // Bind engine-owned tokens into Screen.Cursor and Input.Suppress gates
        var altCursorToken = Tokens.Create("cursor_alt_hold", "Hold Alt cursor unlock");
        var tabCursorToken = Tokens.Create("cursor_tab_latch", "Manual Tab cursor unlock latch");
        screenOverlay.CursorGate.BindToken(altCursorToken);
        screenOverlay.CursorGate.BindToken(tabCursorToken);
        KeyBindingManager.SuppressGate.BindToken(screenOverlay.TextInputToken);

        Container.ClearAll();
        Container.Register(engineSettings);
        Container.Register(lua);
        Container.Register(Tokens.Default);
        Container.Register(GameKeys.Default);
        Container.Register(conditionHost);
        Container.Register(conditionHost.Default);
        Container.Register(KeyBindingManager.Default);
        Container.Register(screenOverlay);

        var scriptsPath = ResolveScriptsPath();
        var assetsPath = ResolveAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsPath));
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));

        var loadedVfs = string.Join(", ", LuaFSBinder.ListMountedVFS());
        _logger.LogInfo("Mounted VFS: " + (string.IsNullOrWhiteSpace(loadedVfs) ? "<none>" : loadedVfs));

        // Execute scripts/init.lua (Minetest/Onset-style game boot returning world/game overrides)
        var bootConfig = GameBootConfig.LoadAndRun(lua, engineSettings);

        // Initialize portable world persistence & materialize Assets/InitialData/ once on first boot
        var persistence = new WorldPersistenceService(
            resolvedDataDir,
            bootConfig.WorldId,
            engineSettings.InitialDataPrefix);
        persistence.EnsureInitialDataOnFirstBoot();
        persistence.LoadGameKeys(GameKeys.Default);
        Container.Register(persistence);

        ConfigFlags configFlags = 0;
        if (engineSettings.WindowVSync) configFlags |= ConfigFlags.VSyncHint;
        if (engineSettings.WindowResizable) configFlags |= ConfigFlags.ResizableWindow;
        if (engineSettings.WindowHighDpi) configFlags |= ConfigFlags.HighDpiWindow;
        if (engineSettings.WindowMsaa4x) configFlags |= ConfigFlags.Msaa4xHint;
        if (engineSettings.WindowFullscreen) configFlags |= ConfigFlags.FullscreenMode;
        if (engineSettings.WindowBorderless) configFlags |= ConfigFlags.BorderlessWindowMode;
        Raylib.SetConfigFlags(configFlags);
        Raylib.InitWindow(engineSettings.WindowWidth, engineSettings.WindowHeight, bootConfig.WindowTitle);
        if (engineSettings.TargetFps > 0)
            Raylib.SetTargetFPS(engineSettings.TargetFps);

        // --- World runtime & scene tree ---
        bool enableScaffold = !string.Equals(
            Environment.GetEnvironmentVariable("LUNARRAY_PHASE2_GENERATE_SCAFFOLD"),
            "0",
            StringComparison.Ordinal);

        var worldOptions = persistence.ApplySavedWorldMetadata(
            bootConfig.ToWorldStartupOptions(engineSettings, enableScaffold));

        IWorldRuntimeFactory worldFactory = new DefaultWorldRuntimeFactory();
        var worldRuntime = worldFactory.Create(lua, worldOptions);

        var scenePreset = ResolveScenePreset(args, engineSettings);
        _logger.LogDebug($"Boot scene preset: {scenePreset}");
        var sceneTree = GameSceneTree.Create(worldRuntime, scenePreset);
        var root = sceneTree.Root;
        var streamerNode = root.GetNode($"{GameScenePaths.Terrain}/WorldRuntime") as OctreeChunkStreamer;
        streamerNode?.ApplyEngineSettings(engineSettings);

        // Bind C# Player01 entity to octree world & external Lua movement script (scripts/player.lua)
        var player = sceneTree.Player01 ?? new PlayerNode("Player01");
        float spawnX = bootConfig.SpawnX;
        float spawnZ = bootConfig.SpawnZ;
        player.Position = new Vector3(spawnX, streamerNode?.SampleTerrainHeightAt(spawnX, spawnZ) ?? (bootConfig.SeaLevel + 6f), spawnZ);
        player.Yaw = -0.65f;
        player.Pitch = -0.14f;
        player.BindWorld(streamerNode, lua, engineSettings, bootConfig.PlayerScript);
        player.SnapToGround();
        lua.RegisterType<PlayerScriptContext>();
        lua.Global.SetValue("Player", player.ScriptContext);

        if (streamerNode is not null)
        {
            Container.Register(streamerNode);
            if (streamerNode.ContentRegistry is not null)
                Container.Register(streamerNode.ContentRegistry);
        }
        Container.Register(player);

        var initialEye = player.GetVisualEyePosition();
        Camera3D camera = new()
        {
            Position = initialEye,
            Target = initialEye + player.GetLookDirection(),
            Up = Vector3.UnitY,
            FovY = engineSettings.FieldOfView,
            Projection = CameraProjection.Perspective
        };
        sceneTree.PlayerManager.SetRenderCameraProvider(() => camera);

        var contentRegistry = streamerNode?.ContentRegistry ?? new WorldContentRegistry();
        var brushRegistry = BrushRegistry.FromSettings(engineSettings, contentRegistry);
        brushRegistry.BindLua(lua);
        var accessManager = new AccessManager();
        var entityManager = new EntityManager(contentRegistry, accessManager, sceneTree.Objects, lua, brushRegistry, streamerNode);
        var atmosphere = new AtmosphereManager(engineSettings);
        var audioManager = new AudioManager(engineSettings);
        audioManager.TryInitializeDevice();
        var pointLights = new PointLightManager();
        var skyDome = new SkyDomeRenderer();
        var shadowMap = new ShadowMapRenderer();
        pointLights.AttachEntityManager(entityManager);
        var ioNetwork = new IONetworkManager(entityManager, accessManager, lua, engineSettings.LogicTickHz);
        var wireOverlay = new WireOverlayRenderer(ioNetwork, entityManager);
        var buildPreview = new BuildPreviewRenderer(entityManager);
        var biomeProps = new BiomePropManager(streamerNode, contentRegistry, brushRegistry, entityManager, engineSettings);
        var sandboxManager = new SandboxManager(entityManager, ioNetwork);
        var playerDataStore = new PlayerDataStore();
        player.BindEntityManager(entityManager);
        entityManager.BindLua(lua, streamerNode, () => camera);
        accessManager.BindLua(lua, entityManager);
        atmosphere.BindLua(lua);
        audioManager.BindLua(lua);
        pointLights.BindLua(lua);
        ioNetwork.BindLua(lua, wireOverlay);
        buildPreview.BindLua(lua);
        biomeProps.BindLua(lua);
        sandboxManager.BindLua(lua);
        playerDataStore.BindLua(lua);
        Container.Register(brushRegistry);
        Container.Register(accessManager);
        Container.Register(entityManager);
        Container.Register(atmosphere);
        Container.Register(audioManager);
        Container.Register(pointLights);
        Container.Register(ioNetwork);
        Container.Register(wireOverlay);
        Container.Register(buildPreview);
        Container.Register(biomeProps);
        Container.Register(sandboxManager);
        Container.Register(playerDataStore);

        persistence.BindRuntime(streamerNode, entityManager, ioNetwork, sandboxManager, player, GameKeys.Default, lua, wireOverlay, worldOptions, playerDataStore, atmosphere, pointLights, biomeProps);
        persistence.BindLua(lua);
        bool editMode = false; // B toggles Cube 2 / Sauerbraten edit mode
        lua.RegisterFunction("World.IsEditMode", new Func<bool>(() => editMode));
        bool startupLoadFailed = false;
        if (File.Exists(persistence.GetWorldMetadataPath()))
        {
            startupLoadFailed = !persistence.LoadWorld(persistence.WorldId, out var loadError, reloadChunks: false);
            if (startupLoadFailed)
            {
                _logger.LogError($"Startup world load failed: {loadError}");
                Environment.ExitCode = 1;
            }
            var restoredEye = player.GetVisualEyePosition();
            camera.Position = restoredEye;
            camera.Target = restoredEye + player.GetLookDirection();
        }

        // Invoke scripts/init.lua on_world_ready()
        if (!startupLoadFailed && bootConfig.LoadedFromInitLua)
            bootConfig.InvokeOnWorldReady();

        var playerInput = new PlayerInputSnapshot();
        IDisposable? altCursorClaim = null;
        IDisposable? tabCursorClaim = engineSettings.CaptureCursorOnStart ? null : tabCursorToken.Acquire("Engine", "StartUnlocked");
        bool cameraCaptured = !screenOverlay.CursorGate.IsActive;
        bool showHud = engineSettings.ShowDevHud;
        bool wireframeMode = false;
        int editGridDepth = Math.Clamp(engineSettings.DefaultEditGridDepth, MinEditGridDepth, MaxEditGridDepth);
        int selectedMaterialIndex = 2; // stone

        if (cameraCaptured) Raylib.DisableCursor();
        else Raylib.EnableCursor();

        TaskManager.Start(targetFps: engineSettings.TaskTargetFps, backgroundWorkers: engineSettings.TaskBackgroundWorkers);

        float autosaveTimer = 0f;
        double? lastAutosaveMs = null;
        while (!startupLoadFailed && !Raylib.WindowShouldClose())
        {
            float dt = Math.Clamp(Raylib.GetFrameTime(), 0.0001f, 0.1f);

            if (engineSettings.AutosaveIntervalSeconds > 0)
            {
                autosaveTimer += dt;
                if (autosaveTimer >= engineSettings.AutosaveIntervalSeconds)
                {
                    autosaveTimer = 0f;
                    long saveStart = Stopwatch.GetTimestamp();
                    persistence.SaveWorld(out _);
                    lastAutosaveMs = Stopwatch.GetElapsedTime(saveStart).TotalMilliseconds;
                    _logger.LogInfo($"Autosave took {lastAutosaveMs:F1} ms.");
                }
            }

            // --- Token-based Cursor & Input Suppression ---
            // Hold [Alt] strictly owns its own lease token (never reverses Console, Inventory, or Tab).
            bool altDown = KeyBindingManager.IsDown("cursor_unlock");
            if (altDown && altCursorClaim is null)
                altCursorClaim = altCursorToken.Acquire("Input", "AltHold");
            else if (!altDown && altCursorClaim is not null)
            {
                altCursorClaim.Dispose();
                altCursorClaim = null;
            }

            // [Tab] strictly toggles its own manual latch token when gameplay keys are not suppressed.
            if (!KeyBindingManager.SuppressGate.IsActive && KeyBindingManager.WasPressed("cursor_toggle"))
            {
                if (tabCursorClaim is null) tabCursorClaim = tabCursorToken.Acquire("Input", "TabLatch");
                else
                {
                    tabCursorClaim.Dispose();
                    tabCursorClaim = null;
                }
            }

            bool cursorUnlocked = screenOverlay.CursorGate.IsActive;
            bool nextCaptured = !cursorUnlocked;
            if (nextCaptured != cameraCaptured)
            {
                cameraCaptured = nextCaptured;
                if (cameraCaptured) Raylib.DisableCursor();
                else Raylib.EnableCursor();
            }

            bool suppressGameplayKeys = KeyBindingManager.SuppressGate.IsActive;

            // --- Action-based key/mouse bindings (C# & Lua Input.* / KeyBindingManager.*) ---
            if (!suppressGameplayKeys)
            {
                KeyBindingManager.Update();
            }
            else
            {
                if (KeyBindingManager.WasPressed("toggle_console"))
                {
                    // Allow the console toggle key (`) to close the console even while typing in its Input box
                    KeyBindingManager.TriggerActionPress("toggle_console");
                }
                else if (!screenOverlay.ConsumedTextInput && KeyBindingManager.WasPressed("toggle_inventory"))
                {
                    // Allow the inventory/catalog toggle key (I) to close the catalog while suppressed,
                    // without intercepting typing inside a focused text input (e.g. Console or CodeTerminal).
                    KeyBindingManager.TriggerActionPress("toggle_inventory");
                }
            }

            // --- Mode & diagnostic toggles (driven by [keybindings] in engine.toml) ---
            if (!suppressGameplayKeys)
            {
                if (KeyBindingManager.WasPressed("toggle_edit"))
                    editMode = !editMode;
                if (KeyBindingManager.WasPressed("toggle_hud"))
                    showHud = !showHud;
                if (KeyBindingManager.WasPressed("toggle_wireframe"))
                    wireframeMode = !wireframeMode;
                if (streamerNode is not null && KeyBindingManager.WasPressed("toggle_depth_view"))
                    streamerNode.DebugColorByLeafDepth = !streamerNode.DebugColorByLeafDepth;
                if (streamerNode is not null && KeyBindingManager.WasPressed("view_dist_down"))
                    streamerNode.LoadRadius = Math.Clamp(streamerNode.LoadRadius - 1, 2, 24);
                if (streamerNode is not null && KeyBindingManager.WasPressed("view_dist_up"))
                    streamerNode.LoadRadius = Math.Clamp(streamerNode.LoadRadius + 1, 2, 24);

                // Block/layer palette 1..8
                if (KeyBindingManager.WasPressed("palette_1")) selectedMaterialIndex = 0;
                if (KeyBindingManager.WasPressed("palette_2")) selectedMaterialIndex = 1;
                if (KeyBindingManager.WasPressed("palette_3")) selectedMaterialIndex = 2;
                if (KeyBindingManager.WasPressed("palette_4")) selectedMaterialIndex = 3;
                if (KeyBindingManager.WasPressed("palette_5")) selectedMaterialIndex = 4;
                if (KeyBindingManager.WasPressed("palette_6")) selectedMaterialIndex = 5;
                if (KeyBindingManager.WasPressed("palette_7")) selectedMaterialIndex = 6;
                if (KeyBindingManager.WasPressed("palette_8")) selectedMaterialIndex = 7;
            }

            // --- Lua-driven Player Controller (scripts/player.lua + C# OctreeCollider) ---
            PopulatePlayerInput(playerInput, cameraCaptured && !suppressGameplayKeys, editMode, engineSettings);
            player.Step(playerInput, dt);
            var eyePos = player.GetVisualEyePosition();
            camera.Position = eyePos;
            camera.Target = eyePos + player.GetLookDirection();

            // --- Drain Lua main-thread queue, tick scene, entities, IO logic & evaluate observed conditions ---
            LuaMainThread.RunQueued();
            root.Update(dt);
            entityManager.Tick(dt);
            ioNetwork.Advance(dt);
            sandboxManager.TickAll();
            conditionHost.Advance(dt * 1000.0);

            // --- Sauerbraten / Cube 2 octree editing ---
            OctreeRaycastHit? currentTargetHit = null;
            GridEditSelection? currentGridSel = null;
            bool ctrlDown = Raylib.IsKeyDown(KeyboardKey.LeftControl) || Raylib.IsKeyDown(KeyboardKey.RightControl);
            bool fDown = !suppressGameplayKeys && KeyBindingManager.IsDown("edit_face_mode");
            bool rDown = !suppressGameplayKeys && KeyBindingManager.IsDown("edit_corner_mode");

            if (streamerNode is not null)
            {
                if (editMode && !suppressGameplayKeys && !screenOverlay.ConsumedPointer)
                {
                    var forward = Vector3.Normalize(camera.Target - camera.Position);
                    if (streamerNode.TryRaycast(camera.Position, forward, maxDistance: engineSettings.EditReach, out var hit))
                    {
                        currentTargetHit = hit;
                        if (streamerNode.TryGetGridSelection(hit, editGridDepth, stepOutward: false, out var sel))
                            currentGridSel = sel;
                    }

                    // Undo / Redo
                    if (KeyBindingManager.WasPressed("edit_undo"))
                        streamerNode.UndoEdit();
                    else if (KeyBindingManager.WasPressed("edit_redo"))
                        streamerNode.RedoEdit();

                    // Scroll-wheel driven Sauerbraten editing
                    float wheel = Raylib.GetMouseWheelMove();
                    if (MathF.Abs(wheel) > 0.05f)
                    {
                        int scrollDir = wheel > 0f ? 1 : -1; // +1 = UP (away/carve/finer), -1 = DOWN (toward/place/coarser)

                        if (ctrlDown)
                        {
                            // Ctrl + Scroll changes grid size (detail)
                            editGridDepth = Math.Clamp(editGridDepth + scrollDir, MinEditGridDepth, MaxEditGridDepth);
                            if (currentTargetHit.HasValue && streamerNode.TryGetGridSelection(currentTargetHit.Value, editGridDepth, stepOutward: false, out var refreshed))
                                currentGridSel = refreshed;
                        }
                        else if (cameraCaptured && currentTargetHit.HasValue)
                        {
                            var activeHit = currentTargetHit.Value;
                            var activeItem = brushRegistry.GetByIndex(selectedMaterialIndex);

                            if (fDown)
                            {
                                // Scroll + F: Push/Pull face (Up = push away, Down = pull toward)
                                float faceDelta = scrollDir > 0 ? -SculptStep : SculptStep;
                                streamerNode.TryPushPullFaceAtGrid(activeHit, editGridDepth, faceDelta, activeItem.BlockId);
                            }
                            else if (rDown && currentGridSel.HasValue)
                            {
                                // Scroll + R: Push/Pull nearest corner of the faced face
                                var normal = OctreeRaycaster.GetFaceNormal(currentGridSel.Value.Face);
                                var cornerDelta = (scrollDir > 0 ? -normal : normal) * SculptStep;
                                streamerNode.TryPushPullCornerAtGrid(
                                    activeHit,
                                    editGridDepth,
                                    currentGridSel.Value.NearestCorner,
                                    cornerDelta,
                                    activeItem.BlockId);
                            }
                            else
                            {
                                // Plain Scroll: Up = carve (push away), Down = place (pull toward)
                                if (scrollDir > 0)
                                    streamerNode.TryCarveAtGrid(activeHit, editGridDepth);
                                else
                                    streamerNode.TryPlaceBlockAtGrid(activeHit, editGridDepth, activeItem.BlockId, activeItem.ResourceId, activeItem.CoverId);
                            }
                        }
                    }

                    // Clicks & dynamic layer toggles in Edit Mode
                    if (cameraCaptured && currentTargetHit.HasValue)
                    {
                        var activeItem = brushRegistry.GetByIndex(selectedMaterialIndex);
                        if (Raylib.IsMouseButtonPressed(MouseButton.Left))
                            streamerNode.TryPaintAtGrid(currentTargetHit.Value, editGridDepth, activeItem.BlockId, singleFaceOnly: true);
                        else if (Raylib.IsMouseButtonPressed(MouseButton.Right))
                            streamerNode.TryPaintAtGrid(currentTargetHit.Value, editGridDepth, activeItem.BlockId, singleFaceOnly: false, activeItem.ResourceId, activeItem.CoverId);
                        else if (KeyBindingManager.WasPressed("edit_paint"))
                            streamerNode.TryCycleCoverAtGrid(currentTargetHit.Value, editGridDepth);
                        else if (KeyBindingManager.WasPressed("edit_subdivide"))
                            streamerNode.TryCycleEffectAtGrid(currentTargetHit.Value, editGridDepth);
                    }
                }

                float aspect = Raylib.GetScreenHeight() > 0
                    ? (float)Raylib.GetScreenWidth() / Raylib.GetScreenHeight()
                    : 16f / 9f;
                streamerNode.UpdateFrustumVisibility(camera, aspect,
                    (float)Rlgl.GetCullDistanceNear(), (float)Rlgl.GetCullDistanceFar());
            }

            // --- Atmosphere & Directional Shadow Map Pass ---
            atmosphere.Update(dt);
            audioManager.Update(dt, camera.Position, camera.Target - camera.Position, camera.Up);
            var atmo = atmosphere.Evaluate();
            biomeProps.PrepareFrame(camera.Position);
            long shadowStart = showHud ? Stopwatch.GetTimestamp() : 0;
            shadowMap.RenderShadowPass(camera, atmo, streamerNode, entityManager, biomeProps);
            double shadowCpuMs = showHud ? Stopwatch.GetElapsedTime(shadowStart).TotalMilliseconds : 0;
            streamerNode?.UpdateAtmosphere(camera.Position, atmo, shadowMap, pointLights);

            // --- Render ---
            long colorStart = showHud ? Stopwatch.GetTimestamp() : 0;
            if (streamerNode is not null) streamerNode.VoxelEntityDrawCalls = 0;
            Raylib.BeginDrawing();
            Raylib.ClearBackground(AtmosphereManager.ToRaylibColor(atmo.SkyHorizonColor));

            Raylib.BeginMode3D(camera);

            skyDome.Draw3D(camera.Position, atmo);
            shadowMap.BindShadowTexture(ShadowMapRenderer.DefaultShadowTextureSlot);

            if (wireframeMode) Rlgl.EnableWireMode();
            root.Draw(dt);

            float propAspect = Raylib.GetScreenHeight() > 0
                ? (float)Raylib.GetScreenWidth() / Raylib.GetScreenHeight()
                : 16f / 9f;
            biomeProps.Draw3D(camera, propAspect);
            if (wireframeMode) Rlgl.DisableWireMode();

            if (engineSettings.ShowWater && streamerNode?.HasVoxelWaterEnabled != true)
                DrawWaterPlane(camera.Position, streamerNode);

            if (editMode && currentGridSel.HasValue)
            {
                DrawSauerbratenSelection(currentGridSel.Value, fDown, rDown);
            }

            wireOverlay.Draw3D((float)Raylib.GetTime());
            buildPreview.Draw3D();

            Raylib.EndMode3D();
            double colorCpuMs = showHud ? Stopwatch.GetElapsedTime(colorStart).TotalMilliseconds : 0;

            // Subtle underwater / submerged-fluid full-screen tint when eyes dip beneath a fluid surface
            if (player.IsHeadInFluid)
            {
                Color tint = string.Equals(player.FluidBlockId, "lava", StringComparison.OrdinalIgnoreCase)
                    ? new Color(215, 72, 22, 115)
                    : new Color(26, 86, 142, 92);
                Raylib.DrawRectangle(0, 0, Raylib.GetScreenWidth(), Raylib.GetScreenHeight(), tint);
            }

            // Crosshair when cursor captured
            if (cameraCaptured)
            {
                int cx = Raylib.GetScreenWidth() / 2;
                int cy = Raylib.GetScreenHeight() / 2;
                Color crossColor = editMode
                    ? (currentGridSel.HasValue ? new Color(90, 245, 255, 235) : new Color(255, 220, 100, 175))
                    : new Color(255, 255, 255, 110);
                Raylib.DrawLine(cx - 7, cy, cx + 7, cy, crossColor);
                Raylib.DrawLine(cx, cy - 7, cx, cy + 7, crossColor);
            }

            if (showHud)
            {
                DrawDevHud(
                    camera,
                    player,
                    streamerNode,
                    editMode,
                    editGridDepth,
                    currentTargetHit,
                    currentGridSel,
                    brushRegistry.GetByIndex(selectedMaterialIndex).Label,
                    fDown,
                    rDown,
                    wireframeMode,
                    cameraCaptured,
                    biomeProps.LastDrawCalls,
                    shadowMap.LastDrawCalls,
                    shadowMap.ReusedLastFrame,
                    shadowCpuMs,
                    colorCpuMs,
                    lastAutosaveMs);
            }

            // --- Topmost Lua Screen Overlay (raw Screen.Draw.* + retained lib.LunarUI tree) ---
            screenOverlay.RenderFrame(cursorUnlocked, camera);

            Raylib.EndDrawing();
        }

        // Clean shutdown
        TaskManager.Stop();
        if (!startupLoadFailed && engineSettings.SaveOnExit)
            persistence.SaveWorld(out _);
        altCursorClaim?.Dispose();
        tabCursorClaim?.Dispose();
        wireOverlay.Clear();
        buildPreview.Clear();
        pointLights.Clear();
        audioManager.Dispose();
        biomeProps.Dispose();
        shadowMap.Dispose();
        skyDome.Dispose();
        sandboxManager.Dispose();
        ioNetwork.Dispose();
        entityManager.ClearAll();
        playerDataStore.ClearAll();
        accessManager.ClearPolicy();
        screenOverlay.ClearAll();
        conditionHost.Dispose();
        KeyBindingManager.ClearAll();
        KeyBindingManager.SuppressGate.Clear();
        Tokens.ClearAll();
        GameKeys.ClearAll();
        Container.ClearAll();
        streamerNode?.UnloadAllGpuResources();
        lua.Dispose();
        Raylib.CloseWindow();
    }

    private static void PopulatePlayerInput(PlayerInputSnapshot input, bool captured, bool editMode, EngineSettings settings)
    {
        float forward = 0f;
        float strafe = 0f;
        if (captured)
        {
            if (KeyBindingManager.IsDown("move_forward")) forward += 1f;
            if (KeyBindingManager.IsDown("move_backward")) forward -= 1f;
            if (KeyBindingManager.IsDown("move_right")) strafe += 1f;
            if (KeyBindingManager.IsDown("move_left")) strafe -= 1f;
        }

        var mouseDelta = captured ? Raylib.GetMouseDelta() : Vector2.Zero;
        input.forward = forward;
        input.strafe = strafe;
        input.jump_down = captured && KeyBindingManager.IsDown("jump");
        input.jump_pressed = captured && KeyBindingManager.WasPressed("jump");
        input.crouch_down = captured && (KeyBindingManager.IsDown("crouch") || (!editMode && Raylib.IsKeyDown(KeyboardKey.LeftControl)));
        input.sprint_down = captured && KeyBindingManager.IsDown("sprint");
        input.fly_toggle_pressed = captured && KeyBindingManager.WasPressed("toggle_fly");
        input.mouse_dx = mouseDelta.X;
        input.mouse_dy = mouseDelta.Y;
        input.mouse_sensitivity = settings.MouseSensitivity;
        input.invert_y = settings.InvertY;
        input.captured = captured;
        input.edit_mode = editMode;
    }

    private static void DrawWaterPlane(Vector3 cameraPos, OctreeChunkStreamer? streamer)
    {
        float extent = streamer is not null
            ? MathF.Max(streamer.ChunkWorldSize * (streamer.LoadRadius * 2.2f), 160f)
            : 160f;
        var waterCenter = new Vector3(cameraPos.X, OctreeBiomeTerrainGenerator.SeaLevel, cameraPos.Z);
        Raylib.DrawPlane(waterCenter, new Vector2(extent, extent), new Color(36, 118, 174, 150));
    }

    private static void DrawSauerbratenSelection(GridEditSelection sel, bool faceMode, bool cornerMode)
    {
        var center = sel.CellMin + new Vector3(sel.CellSize * 0.5f);
        float pad = sel.CellSize + 0.012f;

        Color boxColor = cornerMode
            ? new Color(255, 110, 235, 240)
            : (faceMode ? new Color(255, 190, 50, 240) : new Color(64, 238, 255, 240));

        // 1. Grid-aligned octree selection box
        Raylib.DrawCubeWires(center, pad, pad, pad, boxColor);

        // 2. Highlighted targeted face ("the face you are facing") + normal indicator
        var normal = OctreeRaycaster.GetFaceNormal(sel.Face);
        var corners = OctreeRaycaster.GetFaceCorners(sel.Face);
        var p0 = OctreeRaycaster.GetCornerWorldPosition(sel.CellMin, sel.CellSize, corners[0]) + (normal * 0.018f);
        var p1 = OctreeRaycaster.GetCornerWorldPosition(sel.CellMin, sel.CellSize, corners[1]) + (normal * 0.018f);
        var p2 = OctreeRaycaster.GetCornerWorldPosition(sel.CellMin, sel.CellSize, corners[3]) + (normal * 0.018f);
        var p3 = OctreeRaycaster.GetCornerWorldPosition(sel.CellMin, sel.CellSize, corners[2]) + (normal * 0.018f);

        Color faceEdgeColor = faceMode ? Color.Orange : Color.Yellow;
        Raylib.DrawLine3D(p0, p1, faceEdgeColor);
        Raylib.DrawLine3D(p1, p2, faceEdgeColor);
        Raylib.DrawLine3D(p2, p3, faceEdgeColor);
        Raylib.DrawLine3D(p3, p0, faceEdgeColor);

        var faceCenter = (p0 + p1 + p2 + p3) * 0.25f;
        Raylib.DrawLine3D(faceCenter, faceCenter + (normal * MathF.Max(0.30f, sel.CellSize * 0.45f)), faceEdgeColor);

        // 3. Corner indicator when holding R (push/pull corner mode)
        if (cornerMode)
        {
            float markerSize = MathF.Max(0.08f, sel.CellSize * 0.16f);
            Raylib.DrawCube(sel.NearestCornerWorldPos + (normal * 0.02f), markerSize, markerSize, markerSize, Color.Magenta);
            Raylib.DrawCubeWires(sel.NearestCornerWorldPos + (normal * 0.02f), markerSize * 1.25f, markerSize * 1.25f, markerSize * 1.25f, Color.Yellow);
        }
    }

    private static void DrawDevHud(
        Camera3D camera,
        PlayerNode player,
        OctreeChunkStreamer? streamer,
        bool editMode,
        int editGridDepth,
        OctreeRaycastHit? targetHit,
        GridEditSelection? gridSel,
        string activeMaterial,
        bool fDown,
        bool rDown,
        bool wireframeMode,
        bool cursorCaptured,
        int propDraws,
        int shadowDraws,
        bool shadowReused,
        double shadowCpuMs,
        double colorCpuMs,
        double? lastAutosaveMs)
    {
        float gridSize = streamer is not null ? streamer.ChunkWorldSize / (1 << editGridDepth) : 1f;

        Raylib.DrawRectangle(10, 10, 540, 190, new Color(14, 20, 30, 180));
        Raylib.DrawRectangleLines(10, 10, 540, 190, editMode ? new Color(80, 225, 255, 220) : new Color(110, 150, 190, 180));

        int fps = Raylib.GetFPS();
        string biome = streamer?.CurrentBiome ?? "?";
        Raylib.DrawText($"LunarRay Engine | {fps} FPS | Biome: {biome}", 20, 18, 18, Color.RayWhite);
        Raylib.DrawText(
            $"Pos: ({player.Position.X:F1}, {player.Position.Y:F1}, {player.Position.Z:F1}) | State: {player.ModeLabel}{(player.HasLuaScript ? " [Lua]" : "")}",
            20, 40, 15, new Color(205, 222, 240, 255));

        if (streamer is not null)
        {
            int drawnTris = streamer.EnableFrustumCulling ? streamer.VisibleTriangleCount : streamer.LoadedTriangleCount;
            Raylib.DrawText(
                $"Chunks: {streamer.VisibleChunkCount}/{streamer.ActiveChunkCount} | Draws: {streamer.VisibleDrawCallCount} (Atlas:{streamer.AtlasTileCount}) | Dist[[/]]: {streamer.LoadRadius} | Tris: {drawnTris:N0}",
                20, 58, 15, new Color(180, 232, 195, 255));
        }

        string modeLabel = !editMode
            ? $"EXPLORE ({player.ModeLabel}) | V: Toggle Fly | B: Edit Mode"
            : (rDown ? "EDIT: Corner Push/Pull (R+Scroll)"
                : (fDown ? "EDIT: Face Push/Pull (F+Scroll)"
                    : "EDIT: Carve/Place (Scroll) | T: Cover | G: Effect"));
        Color modeColor = editMode ? new Color(100, 240, 255, 255) : new Color(210, 215, 225, 255);
        Raylib.DrawText(modeLabel, 20, 78, 15, modeColor);

        Raylib.DrawText(
            $"Grid: {gridSize:0.###} (d{editGridDepth}) | Brush: {activeMaterial} | Undo/Redo: {streamer?.UndoCount ?? 0}/{streamer?.RedoCount ?? 0}",
            20, 98, 15, new Color(250, 220, 140, 255));

        string targetText = "Edit overlay hidden (press B)";
        if (editMode && gridSel.HasValue)
        {
            string layerInfo = string.Empty;
            if (targetHit.HasValue && streamer is not null
                && streamer.TryInspectHitLeaf(targetHit.Value, out var bid, out var rid, out var cid, out var eid)
                && !string.IsNullOrWhiteSpace(bid))
            {
                layerInfo = $" | {bid}";
                if (!string.IsNullOrWhiteSpace(rid)) layerInfo += $"+{rid}";
                if (!string.IsNullOrWhiteSpace(cid)) layerInfo += $" [{cid}]";
                if (!string.IsNullOrWhiteSpace(eid)) layerInfo += $" ({eid})";
            }
            targetText = $"Face: {gridSel.Value.Face}{layerInfo}";
        }
        else if (editMode)
        {
            targetText = "Target: <aim at terrain>";
        }
        Raylib.DrawText(targetText, 20, 118, 14, new Color(160, 210, 255, 255));

        string flags = $"Cursor[Alt/Tab]: {(cursorCaptured ? "Locked" : "Free")} | Wire[F2]: {(wireframeMode ? "ON" : "OFF")} | Depth[F3]: {(streamer?.DebugColorByLeafDepth == true ? "ON" : "OFF")}";
        Raylib.DrawText(flags, 20, 138, 14, new Color(180, 190, 205, 255));
        Raylib.DrawText($"3D draws (terrain/props/grids/shadow)  {streamer?.VisibleDrawCallCount ?? 0}/{propDraws}/{streamer?.VoxelEntityDrawCalls ?? 0}/{shadowDraws}{(shadowReused ? " (cached)" : "")}",
            20, 158, 14, new Color(180, 232, 195, 255));
        string saveTime = lastAutosaveMs is { } ms ? $" | Last autosave {ms:F1} ms" : string.Empty;
        Raylib.DrawText($"CPU shadow {shadowCpuMs:F1} ms | 3D color {colorCpuMs:F1} ms{saveTime}",
            20, 178, 14, new Color(180, 190, 205, 255));

        int h = Raylib.GetScreenHeight();
        string footer = editMode
            ? "B: Exit | Scroll: Carve/Place | F+Scr: Face | R+Scr: Corner | Ctrl+Scr: Grid | T: Cover | G: Fx | 1-8: Brush | Ctrl+Z/Y"
            : "WASD: Move | Space: Jump/Swim | Shift: Sprint | C/Ctrl: Crouch | V: Fly | B: Edit | [/]: Dist | F1-F3 | Alt/Tab: Cursor | `: Console";
        int barW = Math.Min(Raylib.GetScreenWidth() - 20, 1080);
        Raylib.DrawRectangle(10, h - 34, barW, 24, new Color(14, 20, 30, 175));
        Raylib.DrawText(footer, 18, h - 29, 14, new Color(220, 230, 242, 255));
    }

    private static bool TryHandleValidationCli(string[] args, EngineSettings engineSettings)
    {
        if (TryHandlePreviewCli(args, engineSettings))
            return true;

        if (args.Contains("--phase1-validate", StringComparer.OrdinalIgnoreCase)
            || string.Equals(Environment.GetEnvironmentVariable("LUNARRAY_PHASE1_VALIDATE"), "1", StringComparison.Ordinal))
        {
            var report = OctreePhase1Validation.RunDeterminismRoundTripScenario();
            Console.WriteLine($"Phase1Validation.Success={report.Success}");
            Console.WriteLine($"Phase1Validation.InitialHash={report.InitialHash}");
            Console.WriteLine($"Phase1Validation.PostEditHash={report.PostEditHash}");
            Console.WriteLine($"Phase1Validation.RoundTripHash={report.RoundTripHash}");
            Console.WriteLine($"Phase1Validation.ReplayHash={report.ReplayHash}");
            if (!string.IsNullOrWhiteSpace(report.FailureReason))
                Console.WriteLine($"Phase1Validation.FailureReason={report.FailureReason}");
            Environment.ExitCode = report.Success ? 0 : 2;
            return true;
        }

        if (args.Contains("--phase2-validate", StringComparer.OrdinalIgnoreCase)
            || string.Equals(Environment.GetEnvironmentVariable("LUNARRAY_PHASE2_VALIDATE"), "1", StringComparison.Ordinal))
        {
            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", ResolveAssetsPath()));
            var biomeCatalog = BiomeAssetCatalog.LoadFromAssetsVfs();
            var report = OctreePhase2Validation.RunDeterministicGenerationScenario(biomeCatalog, seed: 1337, depth: 4);
            Console.WriteLine($"Phase2Validation.Success={report.Success}");
            Console.WriteLine($"Phase2Validation.HashA={report.HashA}");
            Console.WriteLine($"Phase2Validation.HashB={report.HashB}");
            Console.WriteLine($"Phase2Validation.CommandCountA={report.CommandCountA}");
            Console.WriteLine($"Phase2Validation.CommandCountB={report.CommandCountB}");
            if (!string.IsNullOrWhiteSpace(report.FailureReason))
                Console.WriteLine($"Phase2Validation.FailureReason={report.FailureReason}");
            Environment.ExitCode = report.Success ? 0 : 3;
            return true;
        }

        if (args.Contains("--phase3-validate", StringComparer.OrdinalIgnoreCase)
            || string.Equals(Environment.GetEnvironmentVariable("LUNARRAY_PHASE3_VALIDATE"), "1", StringComparison.Ordinal))
        {
            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", ResolveAssetsPath()));
            var biomeCatalog = BiomeAssetCatalog.LoadFromAssetsVfs();
            if (biomeCatalog == null || biomeCatalog.Count == 0)
            {
                Console.WriteLine("Phase3Validation.Success=False");
                Console.WriteLine("Phase3Validation.FailureReason=Biome catalog is empty. Ensure assets are mounted.");
                Environment.ExitCode = 4;
                return true;
            }

            var biomeNames = biomeCatalog.Keys.OrderBy(static n => n).ToArray();
            var provider = new RegionGridBiomeProvider(biomeNames, regionSize: 256, seed: 1337);
            var world = new EditableOctreeWorld(OctreeCellState.Empty);
            OctreeBiomeTerrainGenerator.GenerateIntoWorld(
                world,
                provider,
                biomeCatalog,
                new OctreeBiomeGenerationSettings { Seed = 1337, TargetDepth = 4 });

            var report = OctreePhase3Validation.RunPhase3Checks(world);
            Console.WriteLine($"Phase3Validation.Success={report.Success}");
            Console.WriteLine($"Phase3Validation.CrackCount={report.CrackCount}");
            Console.WriteLine($"Phase3Validation.MeshCount={report.MeshCount}");
            if (!string.IsNullOrWhiteSpace(report.FailureReason))
                Console.WriteLine($"Phase3Validation.FailureReason={report.FailureReason}");
            Environment.ExitCode = report.Success ? 0 : 4;
            return true;
        }

        if (args.Contains("--phase4-validate", StringComparer.OrdinalIgnoreCase)
            || string.Equals(Environment.GetEnvironmentVariable("LUNARRAY_PHASE4_VALIDATE"), "1", StringComparison.Ordinal))
        {
            var persistenceReport = OctreePhase4Validation.RunPersistenceReplayScenario();
            Console.WriteLine($"Phase4Validation.Persistence.Success={persistenceReport.Success}");
            Console.WriteLine($"Phase4Validation.Persistence.ReplayHash={persistenceReport.ReplayHash}");
            Console.WriteLine($"Phase4Validation.Persistence.TransitionCount={persistenceReport.TransitionCount}");
            if (!string.IsNullOrWhiteSpace(persistenceReport.FailureReason))
                Console.WriteLine($"Phase4Validation.Persistence.FailureReason={persistenceReport.FailureReason}");

            var streamingReport = OctreePhase4Validation.RunAsyncStreamingScenario();
            Console.WriteLine($"Phase4Validation.Streaming.Success={streamingReport.Success}");
            Console.WriteLine($"Phase4Validation.Streaming.TransitionCount={streamingReport.TransitionCount}");
            if (!string.IsNullOrWhiteSpace(streamingReport.FailureReason))
                Console.WriteLine($"Phase4Validation.Streaming.FailureReason={streamingReport.FailureReason}");

            Environment.ExitCode = persistenceReport.Success && streamingReport.Success ? 0 : 5;
            return true;
        }

        if (args.Contains("--phase5-validate", StringComparer.OrdinalIgnoreCase)
            || string.Equals(Environment.GetEnvironmentVariable("LUNARRAY_PHASE5_VALIDATE"), "1", StringComparison.Ordinal))
        {
            var report = OctreePhase5Validation.RunEditorWorkflowScenario();
            Console.WriteLine($"Phase5Validation.Success={report.Success}");
            Console.WriteLine($"Phase5Validation.InitialHash={report.InitialHash}");
            Console.WriteLine($"Phase5Validation.PostEditHash={report.PostEditHash}");
            Console.WriteLine($"Phase5Validation.PostUndoHash={report.PostUndoHash}");
            Console.WriteLine($"Phase5Validation.PostRedoHash={report.PostRedoHash}");
            Console.WriteLine($"Phase5Validation.PostMultiDepthHash={report.PostMultiDepthHash}");
            Console.WriteLine($"Phase5Validation.UndoCount={report.UndoCount}");
            Console.WriteLine($"Phase5Validation.RedoCount={report.RedoCount}");
            if (!string.IsNullOrWhiteSpace(report.FailureReason))
                Console.WriteLine($"Phase5Validation.FailureReason={report.FailureReason}");
            Environment.ExitCode = report.Success ? 0 : 6;
            return true;
        }

        return false;
    }

    private static bool TryHandlePreviewCli(string[] args, EngineSettings engineSettings)
    {
        string? mode = null;
        string targetName = string.Empty;
        int seed = engineSettings.WorldSeed;
        int spanBlocks = 512;
        int imgRes = 512;
        int? worldHeightArg = null;
        float? seaLevelArg = null;
        float? sliceZ = null;
        string outDir = Path.Combine(Environment.CurrentDirectory, "previews");

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (string.Equals(a, "--preview-world", StringComparison.OrdinalIgnoreCase))
            {
                mode = "world";
            }
            else if (string.Equals(a, "--preview-biome", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                mode = "biome";
                targetName = args[++i];
            }
            else if (string.Equals(a, "--preview-template", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                mode = "template";
                targetName = args[++i];
            }
            else if (string.Equals(a, "--preview-stamp", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                mode = "stamp";
                targetName = args[++i];
            }
            else if (string.Equals(a, "--seed", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && int.TryParse(args[i + 1], out int parsedSeed))
            {
                seed = parsedSeed; i++;
            }
            else if (string.Equals(a, "--size", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && int.TryParse(args[i + 1], out int parsedSize))
            {
                spanBlocks = parsedSize; i++;
            }
            else if (string.Equals(a, "--res", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && int.TryParse(args[i + 1], out int parsedRes))
            {
                imgRes = parsedRes; i++;
            }
            else if (string.Equals(a, "--world-height", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && int.TryParse(args[i + 1], out int parsedWh))
            {
                worldHeightArg = parsedWh; i++;
            }
            else if (string.Equals(a, "--sea-level", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && float.TryParse(args[i + 1], out float parsedSea))
            {
                seaLevelArg = parsedSea; i++;
            }
            else if (string.Equals(a, "--slice-z", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && float.TryParse(args[i + 1], out float parsedSlice))
            {
                sliceZ = parsedSlice; i++;
            }
            else if (string.Equals(a, "--out", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                outDir = args[++i];
            }
        }

        if (mode is null)
            return false;

        LuaMainThread.MarkMainThread();
        using var bootLua = new LuaState();
        LuaFSBinder.BindLua(bootLua);
        AssetLoader.BindLua(bootLua);
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", ResolveScriptsPath()));
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", ResolveAssetsPath()));

        var bootConfig = GameBootConfig.LoadAndRun(bootLua, engineSettings);
        int worldHeight = GameBootConfig.NormalizeWorldHeight(worldHeightArg ?? bootConfig.WorldHeight, bootConfig.ChunkResolution);
        float seaLevel = seaLevelArg ?? GameBootConfig.ComputeDefaultSeaLevel(worldHeight);

        var biomeCatalog = BiomeAssetCatalog.LoadFromAssetsVfs();
        var templateCatalog = TemplateAssetCatalog.LoadFromAssetsVfs();
        var stampCatalog = StampAssetCatalog.LoadFromAssetsVfs();
        BiomeMacroWorld.ActiveStampCatalog = stampCatalog;

        string[] activeBiomes = (bootConfig.Biomes is { Length: > 0 })
            ? bootConfig.Biomes
            : biomeCatalog.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray();

        var worldProvider = new OrganicBiomeProvider(activeBiomes, cellSize: bootConfig.BiomeRegionSize, seed: seed);
        var req = new TerrainPreviewRequest(mode, targetName, seed, spanBlocks, imgRes, worldHeight, seaLevel, sliceZ, outDir);
        var report = TerrainPreviewRenderer.Render(req, biomeCatalog, templateCatalog, stampCatalog, worldProvider);

        Console.WriteLine($"TerrainPreview.Success={report.Success}");
        if (!report.Success)
        {
            Console.WriteLine($"TerrainPreview.FailureReason={report.FailureReason}");
            Environment.ExitCode = 7;
            return true;
        }

        Console.WriteLine($"TerrainPreview.Mode={mode}");
        Console.WriteLine($"TerrainPreview.WorldHeight={report.WorldHeight}");
        Console.WriteLine($"TerrainPreview.SeaLevel={report.SeaLevel:F1}");
        Console.WriteLine($"TerrainPreview.Elevation=min:{report.MinY:F1} mean:{report.MeanY:F1} max:{report.MaxY:F1} maxSlope:{report.MaxSlope:F2} underwater:{report.PercentUnderwater:F1}%");
        Console.WriteLine($"TerrainPreview.Heightmap={report.HeightmapPath}");
        Console.WriteLine($"TerrainPreview.Slice={report.SlicePath}");
        Environment.ExitCode = 0;
        return true;
    }

    private static string ResolveAssetsPath() => ResolvePackageSubdir("Assets");
    private static string ResolveScriptsPath() => ResolvePackageSubdir("Scripts");

    private static string ResolvePackageSubdir(string subdir)
    {
        static string? FindUpward(string startDir, string target)
        {
            var current = new DirectoryInfo(startDir);
            while (current is not null)
            {
                var packagePath = Path.Combine(current.FullName, "package", target);
                if (Directory.Exists(packagePath))
                    return packagePath;

                var directPath = Path.Combine(current.FullName, target);
                if (Directory.Exists(directPath))
                    return directPath;

                current = current.Parent;
            }

            return null;
        }

        var fromBase = FindUpward(AppContext.BaseDirectory, subdir);
        if (!string.IsNullOrWhiteSpace(fromBase))
            return fromBase;

        var fromCwd = FindUpward(Environment.CurrentDirectory, subdir);
        if (!string.IsNullOrWhiteSpace(fromCwd))
            return fromCwd;

        return Path.Combine(AppContext.BaseDirectory, subdir);
    }

    private static GameScenePreset ResolveScenePreset(string[] args, EngineSettings settings)
    {
        var env = Environment.GetEnvironmentVariable("LUNARRAY_SCENE_PRESET");
        if (string.Equals(env, "headless", StringComparison.OrdinalIgnoreCase))
            return GameScenePreset.HeadlessServer;
        if (string.Equals(env, "singleplayer", StringComparison.OrdinalIgnoreCase))
            return GameScenePreset.SinglePlayerDefault;

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--headless", StringComparison.OrdinalIgnoreCase))
                return GameScenePreset.HeadlessServer;
            if (string.Equals(arg, "--singleplayer", StringComparison.OrdinalIgnoreCase))
                return GameScenePreset.SinglePlayerDefault;

            const string scenePrefix = "--scene-preset=";
            if (arg.StartsWith(scenePrefix, StringComparison.OrdinalIgnoreCase))
            {
                var value = arg[scenePrefix.Length..].Trim();
                if (string.Equals(value, "headless", StringComparison.OrdinalIgnoreCase))
                    return GameScenePreset.HeadlessServer;
                if (string.Equals(value, "singleplayer", StringComparison.OrdinalIgnoreCase))
                    return GameScenePreset.SinglePlayerDefault;
            }
        }

        if (string.Equals(settings.ScenePreset, "headless", StringComparison.OrdinalIgnoreCase))
            return GameScenePreset.HeadlessServer;
        if (string.Equals(settings.ScenePreset, "singleplayer", StringComparison.OrdinalIgnoreCase))
            return GameScenePreset.SinglePlayerDefault;

        return GameScenePreset.SinglePlayerDefault;
    }
}
