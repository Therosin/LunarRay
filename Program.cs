using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using Raylib_cs;
using LunarRay.Lua;
using LunarRay.Core;
using LunarRay.Core.Access;
using LunarRay.Core.Audio;
using LunarRay.Core.Entities;
using LunarRay.Core.IO;
using LunarRay.Core.Networking;
using LunarRay.Core.Persistence;
using LunarRay.Core.Rendering;
using LunarRay.Core.Sandbox;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.Core.World.Editor;
using LunarRay.FileSystem;
using MoonSharp.Interpreter;
using LunarRay.Assets;
using LunarRay.Core.Renderer;

namespace LunarRay;

internal static class Program
{
    internal static LuaState lua = null!;
    private static readonly Logger _logger = new("Program");

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")]
    private static extern bool GetThreadTimes(IntPtr hThread, out long creationTime, out long exitTime, out long kernelTime, out long userTime);

    private static double CurrentThreadCpuMs()
    {
        if (!OperatingSystem.IsWindows())
            return 0;
        return GetThreadTimes(GetCurrentThread(), out _, out _, out long kernel, out long user)
            ? (kernel + user) / 10000.0
            : 0;
    }

    [System.STAThread]
    [LuaBindingGroup("Game lifecycle")]
    [LuaBinding("Game.GetState", "", "string", "get state.")]
    [LuaBinding("Game.GetLoadProgress", "", "table", "get load progress.")]
    [LuaBinding("Game.IsWorldLoaded", "", "boolean", "is world loaded.")]
    [LuaBinding("Game.IsRemoteClient", "", "boolean", "Whether the active world is hosted on a remote server.")]
    [LuaBinding("Game.IsPaused", "", "boolean", "is paused.")]
    [LuaBinding("Game.IsEditMode", "", "boolean", "is edit mode.")]
    [LuaBinding("World.IsEditMode", "", "boolean", "is edit mode.")]
    [LuaBinding("World.SetEditMode", "active:boolean", "void", "Set the engine terrain interaction mode; UI and tool ownership stay in Lua.")]
    [LuaBinding("Game.SetPaused", "arg1:boolean", "void", "set paused.")]
    [LuaBinding("Game.TogglePause", "", "void", "toggle pause.")]
    [LuaBinding("Game.SaveWorld", "", "boolean", "save world.")]
    [LuaBinding("Game.LoadWorld", "opts:any", "void", "load world.")]
    [LuaBinding("Game.ConnectServer", "opts:any", "void", "connect server.")]
    [LuaBinding("Game.ListWorlds", "", "table", "list worlds.")]
    [LuaBinding("Game.ReturnToMenu", "saveArg:any", "void", "return to menu.")]
    [LuaBinding("Game.Quit", "saveArg:any", "void", "quit.")]
    public static void Main(string[] args)
    {
        // Ensure uncaught exceptions are written to the log file, not just the console.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            try { _logger.LogError($"Unhandled exception: {e.ExceptionObject}"); } catch { }
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            try { _logger.LogError($"Unobserved task exception: {e.Exception}"); e.SetObserved(); } catch { }
        };

        if (Bindings.TryHandleCli(args))
            return;

        string? logLevelArg = null;
        string? logFileOverride = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--log-level", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                logLevelArg = args[++i];
            else if (string.Equals(args[i], "--log-file", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                logFileOverride = args[++i];
        }

        var engineSettings = EngineSettings.Load();
        string? storageBaseDir = ContentPathResolver.ResolveStorageBaseDir(engineSettings.DataDir);
        string resolvedDataDir = engineSettings.ResolveDataDirectory(storageBaseDir);
        string userTomlPath = EngineSettings.ResolveUserSettingsPath(engineSettings, storageBaseDir);
        var userSettings = new UserSettingsService(engineSettings, userTomlPath);
        engineSettings = userSettings.Current;
        string effectiveStorageBaseDir = ContentPathResolver.ResolveStorageBaseDir(engineSettings.DataDir) ?? AppContext.BaseDirectory;
        resolvedDataDir = engineSettings.ResolveDataDirectory(effectiveStorageBaseDir);

        LogLevel effectiveLogLevel = engineSettings.LogLevel;
        bool invalidLogLevel = false;
        if (!string.IsNullOrWhiteSpace(logLevelArg))
        {
            if (Logger.TryParseLogLevel(logLevelArg, out var cliLevel))
                effectiveLogLevel = cliLevel;
            else
                invalidLogLevel = true;
        }

        bool debugEnabled = engineSettings.Debug || effectiveLogLevel == LogLevel.Debug;
        Logger.ConfigureGlobalDebug(debugEnabled);
        Logger.ConfigureGlobalLogLevel(effectiveLogLevel);
        string? activeLogFile = Logger.ConfigureGlobalLogFile(
            string.IsNullOrWhiteSpace(logFileOverride)
                ? Path.Combine(resolvedDataDir, "logs", "client.log")
                : logFileOverride);

        var engineLogger = new Logger("Engine");
        var configLogger = new Logger("Config");
        var vfsLogger = new Logger("VFS");
        string version = typeof(Program).Assembly.GetName().Version?.ToString() ?? "1.0.0";
        engineLogger.LogInfo($"LunarRay starting (Client, version={version}, pid={Environment.ProcessId})");
        if (engineSettings.SourcePath is not null)
            configLogger.LogInfo($"Loaded engine config: {engineSettings.SourcePath}");
        else
            configLogger.LogWarning("engine.toml not found; using built-in defaults");
        if (invalidLogLevel)
            configLogger.LogWarning($"Unrecognized --log-level '{logLevelArg}'; keeping '{effectiveLogLevel}'.");
        if (activeLogFile is not null)
            engineLogger.LogInfo($"Log file: {activeLogFile} (level={effectiveLogLevel}, debug={debugEnabled})");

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
        userSettings.BindLua(lua);

        LuaFSBinder.SetRoot(resolvedDataDir);
        using var localPlayerIdentity = PlayerIdentity.LoadOrCreate(resolvedDataDir);
        _logger.LogInfo($"Player identity: {localPlayerIdentity.ShortPlayerId} (id={localPlayerIdentity.PlayerId}, file={localPlayerIdentity.FilePath})");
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
        var menuCursorToken = Tokens.Create("cursor_main_menu", "Main Menu / Loading cursor unlock");
        var pauseCursorToken = Tokens.Create("cursor_pause_menu", "Pause Menu cursor unlock");
        var pauseSuppressToken = Tokens.Create("suppress_pause_menu", "Pause Menu gameplay input suppression");
        screenOverlay.CursorGate.BindToken(altCursorToken);
        screenOverlay.CursorGate.BindToken(tabCursorToken);
        screenOverlay.CursorGate.BindToken(menuCursorToken);
        screenOverlay.CursorGate.BindToken(pauseCursorToken);
        KeyBindingManager.SuppressGate.BindToken(screenOverlay.TextInputToken);
        KeyBindingManager.SuppressGate.BindToken(pauseSuppressToken);

        Container.ClearAll();
        Container.Register(engineSettings);
        Container.Register(userSettings);
        Container.Register(lua);
        Container.Register(Tokens.Default);
        Container.Register(GameKeys.Default);
        Container.Register(conditionHost);
        Container.Register(conditionHost.Default);
        Container.Register(KeyBindingManager.Default);
        Container.Register(screenOverlay);

        ContentPathResolver.MountDefaultContent(vfsLogger);

        // Execute scripts/init.lua (boot & pre-world setup in shared Lua environment)
        var bootConfig = GameBootConfig.LoadAndRun(lua, engineSettings);

        ConfigFlags configFlags = 0;
        if (engineSettings.WindowVSync) configFlags |= ConfigFlags.VSyncHint;
        if (engineSettings.WindowResizable) configFlags |= ConfigFlags.ResizableWindow;
        if (engineSettings.WindowHighDpi) configFlags |= ConfigFlags.HighDpiWindow;
        if (engineSettings.WindowMsaa4x) configFlags |= ConfigFlags.Msaa4xHint;
        if (engineSettings.WindowFullscreen) configFlags |= ConfigFlags.FullscreenMode;
        if (engineSettings.WindowBorderless) configFlags |= ConfigFlags.BorderlessWindowMode;
        Raylib.SetTraceLogLevel(engineSettings.Debug || engineSettings.LogLevel == LogLevel.Debug
            ? TraceLogLevel.Info
            : TraceLogLevel.Warning);
        Raylib.SetConfigFlags(configFlags);
        Raylib.InitWindow(engineSettings.WindowWidth, engineSettings.WindowHeight, bootConfig.WindowTitle);
        Raylib.SetExitKey(KeyboardKey.Null); // Esc opens Pause Menu instead of killing the window
        if (engineSettings.TargetFps > 0)
            Raylib.SetTargetFPS(engineSettings.TargetFps);

        var audioManager = new AudioManager(engineSettings);
        audioManager.TryInitializeDevice();
        audioManager.BindLua(lua);
        Container.Register(audioManager);

        TaskManager.Start(targetFps: engineSettings.TaskTargetFps, backgroundWorkers: engineSettings.TaskBackgroundWorkers);

        // --- Game Lifecycle State Machine (Menu -> Loading -> Playing <-> Paused) ---
        bool enableScaffold = !string.Equals(
            Environment.GetEnvironmentVariable("LUNARRAY_PHASE2_GENERATE_SCAFFOLD"),
            "0",
            StringComparison.Ordinal);
        var scenePreset = ResolveScenePreset(args, engineSettings);
        _logger.LogDebug($"Boot scene preset: {scenePreset}");

        const float WarmupTimeoutSeconds = 20f;

        GameLifecycleState gameState = GameLifecycleState.Menu;
        WorldSession? session = null;
        LocalPlayerPrediction? predictor = null;
        Vector3 predictionVisualOffset = Vector3.Zero;
        WorldSession? pendingPersistentCacheSession = null;
        bool pendingPersistentCacheReopen = false;
        WorldLoadRequest? pendingLoad = null;
        RemoteConnectRequest? pendingConnect = null;
        LiteNetTransport? connectingTransport = null;
        MultiplayerClientSession? connectingClient = null;
        Task<WorldJoinResponse>? joiningTask = null;
        string connectingPlayerName = "Player";
        float connectElapsedSec = 0f;
        int loadingFramesRendered = 0;
        string loadStage = "idle";
        float loadProgress = 0f;
        string loadDetail = string.Empty;
        OctreeChunkStreamer.WorldWarmupProgress lastWarmupProgress = default;
        float warmupElapsedSec = 0f;
        float lastWarmupAdvanceSec = 0f;
        int warmupHighWater = 0;
        int warmupTargetChunks = 0;
        Stopwatch warmupStopwatch = new();
        const float MaxTerrainWarmupSeconds = 120f;
        bool quitRequested = false;
        bool saveOnQuit = engineSettings.SaveOnExit;
        bool editMode = false;
        bool showHud = engineSettings.ShowDevHud;
        bool wireframeMode = false;
        float autosaveTimer = 0f;
        double? lastAutosaveMs = null;

        IDisposable? altCursorClaim = null;
        IDisposable? tabCursorClaim = null;
        IDisposable? menuCursorClaim = menuCursorToken.Acquire("Engine", "Menu");
        IDisposable? pauseCursorClaim = null;
        IDisposable? pauseSuppressClaim = null;

        void InvokeLuaGlobal(string name, params object[] callArgs)
        {
            var fn = lua.Global.Globals.Get(name);
            if (fn.Type != DataType.Function)
                return;
            try
            {
                fn.Function.Call(callArgs);
            }
            catch (Exception ex)
            {
                _logger.LogError($"Lua callback '{name}' failed: {ex.Message}");
            }
        }

        void EmitLoadProgress(string stage, float progress, string detail)
        {
            loadStage = stage;
            loadProgress = Math.Clamp(progress, 0f, 1f);
            loadDetail = detail;
            InvokeLuaGlobal("OnLoadProgress", loadStage, loadProgress, loadDetail);
        }

        void RestoreWarmupBudgets()
        {
            if (session?.Streamer is { } streamer)
                streamer.WarmingTerrain = false;
        }

        void CleanupPendingConnect()
        {
            joiningTask = null;
            connectingClient?.Dispose();
            connectingClient = null;
            connectingTransport?.Dispose();
            connectingTransport = null;
            pendingConnect = null;
            connectElapsedSec = 0f;
        }

        void FailLoadingToMenu(string errorLog)
        {
            _logger.LogError(errorLog);
            RestoreWarmupBudgets();
            CleanupPendingConnect();
            session?.Dispose();
            session = null;
            gameState = GameLifecycleState.Menu;
            menuCursorClaim ??= menuCursorToken.Acquire("Engine", "Menu");
            InvokeLuaGlobal("OnGameStateChanged", "menu");
            InvokeLuaGlobal("OnReturnToMenu");
        }

        void StartWarmupOrFinish()
        {
            if (session is null)
                return;

            EmitLoadProgress("scripts", 0.25f, "Running world scripts...");
            bootConfig.RunMainScriptAndInvokeAllLoaded(lua);

            if (session.Streamer is { } warmupStreamer)
            {
                warmupStreamer.WarmingTerrain = warmupStreamer.IsMultiChunkStreamingEnabled;
                warmupHighWater = 0;
                warmupTargetChunks = 0;
                lastWarmupAdvanceSec = 0f;
                warmupStreamer.FocusPosition = session.Player.Position;
                warmupElapsedSec = 0f;
                warmupStopwatch.Restart();
                lastWarmupProgress = warmupStreamer.GetWarmupProgress(session.Player.Position, warmupStreamer.LoadRadius);
                if (lastWarmupProgress.IsReady && !warmupStreamer.IsMultiChunkStreamingEnabled)
                    FinishWorldLoadingIntoPlaying();
                else
                    EmitLoadProgress("streaming", 0.25f, "Finding terrain around spawn...");
            }
            else
            {
                FinishWorldLoadingIntoPlaying();
            }
        }

        void FinishWorldLoadingIntoPlaying()
        {
            if (session is null)
                return;

            session.ClientSession?.SendClientReady();
            RestoreWarmupBudgets();
            EmitLoadProgress("ready", 1f, "World ready");
            InvokeLuaGlobal("OnWorldReady", session.Persistence.WorldId);
            menuCursorClaim?.Dispose();
            menuCursorClaim = null;
            if (!engineSettings.CaptureCursorOnStart)
                tabCursorClaim ??= tabCursorToken.Acquire("Engine", "StartUnlocked");
            gameState = GameLifecycleState.Playing;
            InvokeLuaGlobal("OnGameStateChanged", "playing");
            _logger.LogInfo($"Entered play for '{session.Persistence.WorldId}' with {session.Streamer?.VisibleChunkCount ?? 0} visible terrain chunks.");
        }

        void SetPaused(bool paused)
        {
            if (session is null || (gameState != GameLifecycleState.Playing && gameState != GameLifecycleState.Paused))
                return;
            bool currentlyPaused = gameState == GameLifecycleState.Paused;
            if (paused == currentlyPaused)
                return;

            gameState = paused ? GameLifecycleState.Paused : GameLifecycleState.Playing;
            if (paused)
            {
                pauseCursorClaim ??= pauseCursorToken.Acquire("Engine", "PauseMenu");
                pauseSuppressClaim ??= pauseSuppressToken.Acquire("Engine", "PauseMenu");
            }
            else
            {
                pauseCursorClaim?.Dispose();
                pauseCursorClaim = null;
                pauseSuppressClaim?.Dispose();
                pauseSuppressClaim = null;
            }
            InvokeLuaGlobal("OnPauseChanged", paused);
            InvokeLuaGlobal("OnGameStateChanged", gameState.ToString().ToLowerInvariant());
        }

        InputChord? ResolveDismissChord()
            => KeyBindingManager.TryGetBinding("ui_dismiss", out var chord) ? chord : null;

        static bool SharesPrimary(InputChord a, InputChord b)
            => (a.Key.HasValue && a.Key == b.Key) || (a.Mouse.HasValue && a.Mouse == b.Mouse);

        bool DismissShares(bool pressed, InputChord? chord, string action)
            => pressed && chord is { } dismiss
                && KeyBindingManager.TryGetBinding(action, out var other)
                && SharesPrimary(dismiss, other);

        void UnloadActiveWorld(bool saveFirst)
        {
            CleanupPendingConnect();
            if (session is null)
                return;

            RestoreWarmupBudgets();
            if (saveFirst && !session.IsRemoteClient)
                session.Persistence.SaveWorld(out _);

            GameBootConfig.InvokeOnWorldUnloading(lua);

            pauseCursorClaim?.Dispose();
            pauseCursorClaim = null;
            pauseSuppressClaim?.Dispose();
            pauseSuppressClaim = null;
            altCursorClaim?.Dispose();
            altCursorClaim = null;
            tabCursorClaim?.Dispose();
            tabCursorClaim = null;
            editMode = false;

            session.Dispose();
            session = null;
            predictor = null;
            predictionVisualOffset = Vector3.Zero;
            pendingPersistentCacheSession = null;
            pendingPersistentCacheReopen = false;
            autosaveTimer = 0f;
            lastAutosaveMs = null;
        }

        void BeginLoadingState(string initialDetail)
        {
            loadingFramesRendered = 0;
            warmupElapsedSec = 0f;
            lastWarmupProgress = default;
            gameState = GameLifecycleState.Loading;
            menuCursorClaim ??= menuCursorToken.Acquire("Engine", "Loading");
            InvokeLuaGlobal("OnGameStateChanged", "loading");
            EmitLoadProgress("initializing", 0.05f, initialDetail);
        }

        void RequestLoadWorld(string? worldId, int? seed, bool newWorld)
        {
            string resolvedId = string.IsNullOrWhiteSpace(worldId) ? bootConfig.WorldId : worldId.Trim();
            if (session is not null)
                UnloadActiveWorld(saveFirst: engineSettings.SaveOnExit);
            else
                CleanupPendingConnect();

            pendingLoad = new WorldLoadRequest(resolvedId, seed ?? bootConfig.WorldSeed, newWorld);
            BeginLoadingState("Preparing world...");
        }

        void RequestConnectServer(string host, int port, string playerName, string key)
        {
            if (session is not null)
                UnloadActiveWorld(saveFirst: engineSettings.SaveOnExit);
            else
                CleanupPendingConnect();

            pendingLoad = null;
            pendingConnect = new RemoteConnectRequest(
                string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim(),
                Math.Clamp(port, 1, 65535),
                string.IsNullOrWhiteSpace(playerName) ? "Player" : playerName.Trim(),
                string.IsNullOrWhiteSpace(key) ? LiteNetTransport.DefaultConnectionKey : key.Trim());
            BeginLoadingState($"Connecting to {pendingConnect.Host}:{pendingConnect.Port}...");
        }

        // Bind Game.* lifecycle API (available in init.lua, main.lua, and all GUI scripts)
        lua.RegisterFunction("Game.GetState", new Func<string>(() => gameState.ToString().ToLowerInvariant()));
        lua.RegisterFunction("Game.GetLoadProgress", new Func<DynValue>(() =>
        {
            var tbl = new Table(lua.Global.Globals.OwnerScript)
            {
                ["stage"] = loadStage,
                ["progress"] = loadProgress,
                ["detail"] = loadDetail,
                ["loadedChunks"] = lastWarmupProgress.LoadedChunks,
                ["targetChunks"] = lastWarmupProgress.TargetChunks,
                ["playerChunkLoaded"] = lastWarmupProgress.PlayerChunkLoaded,
                ["isReady"] = lastWarmupProgress.IsReady,
            };
            return DynValue.NewTable(tbl);
        }));
        lua.RegisterFunction("Game.IsWorldLoaded", new Func<bool>(() => session is not null));
        lua.RegisterFunction("Game.IsRemoteClient", new Func<bool>(() => session?.IsRemoteClient == true));
        lua.RegisterFunction("Game.IsPaused", new Func<bool>(() => gameState == GameLifecycleState.Paused));
        lua.RegisterFunction("Game.IsEditMode", new Func<bool>(() => editMode));
        lua.RegisterFunction("World.IsEditMode", new Func<bool>(() => editMode));
        lua.RegisterFunction("World.SetEditMode", new Action<bool>(active => editMode = active));
        lua.RegisterFunction("Game.SetPaused", new Action<bool>(SetPaused));
        lua.RegisterFunction("Game.TogglePause", new Action(() => SetPaused(gameState != GameLifecycleState.Paused)));
        lua.RegisterFunction("Game.SaveWorld", new Func<bool>(() =>
        {
            if (session is null || session.IsRemoteClient) return false;
            long saveStart = Stopwatch.GetTimestamp();
            bool ok = session.Persistence.SaveWorld(out _);
            lastAutosaveMs = Stopwatch.GetElapsedTime(saveStart).TotalMilliseconds;
            return ok;
        }));
        lua.RegisterFunction("Game.LoadWorld", new Action<DynValue>(opts =>
        {
            string? wid = null;
            int? seed = null;
            bool isNew = false;
            if (opts.Type == DataType.Table && opts.Table is Table t)
            {
                var wv = t.Get("world_id");
                if (wv.Type == DataType.String && !string.IsNullOrWhiteSpace(wv.String))
                    wid = wv.String.Trim();
                var sv = t.Get("seed");
                if (sv.Type == DataType.Number && double.IsFinite(sv.Number))
                    seed = (int)Math.Round(sv.Number);
                var nv = t.Get("new_world");
                if (nv.Type == DataType.Boolean)
                    isNew = nv.Boolean;
            }
            else if (opts.Type == DataType.String && !string.IsNullOrWhiteSpace(opts.String))
            {
                wid = opts.String.Trim();
            }
            RequestLoadWorld(wid, seed, isNew);
        }));
        lua.RegisterFunction("Game.ConnectServer", new Action<DynValue>(opts =>
        {
            string host = "127.0.0.1";
            int port = 27015;
            string playerName = "Player";
            string key = LiteNetTransport.DefaultConnectionKey;
            if (opts.Type == DataType.Table && opts.Table is Table t)
            {
                var hv = t.Get("host");
                if (hv.Type == DataType.String && !string.IsNullOrWhiteSpace(hv.String))
                    host = hv.String.Trim();
                var pv = t.Get("port");
                if (pv.Type == DataType.Number && double.IsFinite(pv.Number))
                    port = (int)Math.Round(pv.Number);
                var nv = t.Get("player_name");
                if (nv.Type == DataType.String && !string.IsNullOrWhiteSpace(nv.String))
                    playerName = nv.String.Trim();
                var kv = t.Get("key");
                if (kv.Type == DataType.String && !string.IsNullOrWhiteSpace(kv.String))
                    key = kv.String.Trim();
            }
            RequestConnectServer(host, port, playerName, key);
        }));
        lua.RegisterFunction("Game.ListWorlds", new Func<DynValue>(() =>
        {
            var tbl = new Table(lua.Global.Globals.OwnerScript);
            string worldsDir = Path.Combine(resolvedDataDir, "worlds");
            if (Directory.Exists(worldsDir))
            {
                int idx = 1;
                foreach (var dir in Directory.GetDirectories(worldsDir).OrderBy(static d => d, StringComparer.OrdinalIgnoreCase))
                {
                    string name = Path.GetFileName(dir);
                    if (!string.IsNullOrWhiteSpace(name))
                        tbl[idx++] = name;
                }
            }
            return DynValue.NewTable(tbl);
        }));
        lua.RegisterFunction("Game.ReturnToMenu", new Action<DynValue>(saveArg =>
        {
            bool save = saveArg.Type == DataType.Boolean ? saveArg.Boolean : engineSettings.SaveOnExit;
            UnloadActiveWorld(saveFirst: save);
            gameState = GameLifecycleState.Menu;
            menuCursorClaim ??= menuCursorToken.Acquire("Engine", "Menu");
            InvokeLuaGlobal("OnGameStateChanged", "menu");
            InvokeLuaGlobal("OnReturnToMenu");
        }));
        lua.RegisterFunction("Game.Quit", new Action<DynValue>(saveArg =>
        {
            saveOnQuit = saveArg.Type == DataType.Boolean ? saveArg.Boolean : engineSettings.SaveOnExit;
            quitRequested = true;
        }));

        // Live-apply user settings changes immediately to running engine & world session
        userSettings.OnSettingsChanged += updated =>
        {
            int previousPersistentCacheMb = engineSettings.TerrainPersistentCacheMegabytes;
            engineSettings = updated;
            Container.Register(engineSettings);
            KeyBindingManager.ApplySettings(updated);
            showHud = updated.ShowDevHud;
            saveOnQuit = updated.SaveOnExit;
            audioManager.ApplySettings(updated);
            if (updated.TargetFps >= 0)
                Raylib.SetTargetFPS(updated.TargetFps);
            session?.ApplySettings(updated);

            // Reopen the world-scoped persistent cache when its budget/enabled state changes,
            // without reloading or discarding authoritative world state.
            if (session is not null && !session.IsRemoteClient
                && previousPersistentCacheMb != updated.TerrainPersistentCacheMegabytes)
            {
                session.Persistence.PersistentCacheEnabled = updated.TerrainPersistentCacheMegabytes > 0;
                session.Persistence.PersistentCacheBudgetBytes = (long)updated.TerrainPersistentCacheMegabytes * 1024 * 1024;
                // Defer the storage reopen to the owner thread at a safe frame boundary.
                pendingPersistentCacheSession = session;
                pendingPersistentCacheReopen = true;
            }
        };

        // Stage 1: fire OnInitPreloaded() (init.lua boot / main menu / settings / loading screen setup)
        bootConfig.InvokeOnInitPreloaded();

        bool autoPlayForDiagnostics = Environment.GetEnvironmentVariable("LUNARRAY_AUTOPLAY") == "1";
        if (!bootConfig.DeferWorldLoad || autoPlayForDiagnostics)
        {
            RequestLoadWorld(bootConfig.WorldId, bootConfig.WorldSeed, newWorld: false);
        }

        bool cameraCaptured = !screenOverlay.CursorGate.IsActive;
        if (cameraCaptured) Raylib.DisableCursor();
        else Raylib.EnableCursor();

        var playerInput = new PlayerInputSnapshot();
        var frameProf = new FrameProfilerState();
        screenOverlay.ProfileRenderAllocations = Environment.GetEnvironmentVariable("LUNARRAY_UI_ALLOC_DIAG") == "1";
        long nextUiAllocDiagAt = 0;
        bool streamDiagEnabled = Environment.GetEnvironmentVariable("LUNARRAY_STREAM_DIAG") == "1";
        long nextStreamDiagAt = 0;
        bool frameDiagEnabled = Environment.GetEnvironmentVariable("LUNARRAY_FRAME_DIAG") == "1";
        long frameDiagWindowStart = Stopwatch.GetTimestamp();
        int frameDiagFrames = 0, frameDiagGc0 = 0, frameDiagGc1 = 0, frameDiagGc2 = 0;
        long frameDiagMainAllocStart = GC.GetAllocatedBytesForCurrentThread();
        long frameDiagTotalAllocStart = GC.GetTotalAllocatedBytes(precise: false);
        double frameDiagWallSum = 0, frameDiagCpuSum = 0, frameDiagPauseSum = 0;
        double frameDiagPhys = 0, frameDiagLuaQ = 0, frameDiagWorld = 0, frameDiagFrust = 0;
        double frameDiagShadow = 0, frameDiagColor = 0, frameDiagUi = 0, frameDiagEnd = 0;
        double frameDiagPrep = 0, frameDiagUp = 0, frameDiagRelight = 0, frameDiagMaxWall = 0;
        double frameDiagSlowFrames = 0;
        double frameDiagSched = 0, frameDiagAtlas = 0, frameDiagVis = 0, frameDiagWorkDemand = 0, frameDiagUnload = 0;
        double frameDiagLight = 0, frameDiagDemand = 0, frameDiagApply = 0, frameDiagDispatch = 0, frameDiagEvict = 0;
        double frameDiagRead = 0;
        double frameDiagAllocWorld = 0, frameDiagAllocFrust = 0, frameDiagAllocShadow = 0, frameDiagAllocColor = 0, frameDiagAllocUi = 0;
        double frameDiagAllocLight = 0;
        long frameDiagPrevPauseTicks = 0;
        string? captureDirectory = Environment.GetEnvironmentVariable("LUNARRAY_CAPTURE_FRAMES");
        bool capturedLoading = false;
        int capturedWorldFrames = 0;
        long nextCaptureAt = 0;

        void CaptureDiagnosticFrame(string fileName)
        {
            if (string.IsNullOrWhiteSpace(captureDirectory))
                return;
            Directory.CreateDirectory(captureDirectory);
            Rlgl.DrawRenderBatchActive();
            var image = Raylib.LoadImageFromScreen();
            try { Raylib.ExportImage(image, Path.Combine(captureDirectory, fileName)); }
            finally { Raylib.UnloadImage(image); }
        }

        while (!quitRequested && !Raylib.WindowShouldClose())
        {
            long frameStart = Stopwatch.GetTimestamp();
            double frameDiagCpuStart = frameDiagEnabled ? CurrentThreadCpuMs() : 0;
            int frameDiagGc0Start = frameDiagEnabled ? GC.CollectionCount(0) : 0;
            int frameDiagGc1Start = frameDiagEnabled ? GC.CollectionCount(1) : 0;
            int frameDiagGc2Start = frameDiagEnabled ? GC.CollectionCount(2) : 0;
            long frameDiagMainAllocFrameStart = frameDiagEnabled ? GC.GetAllocatedBytesForCurrentThread() : 0;
            long frameDiagTotalAllocFrameStart = frameDiagEnabled ? GC.GetTotalAllocatedBytes(precise: false) : 0;
            float dt = Math.Clamp(Raylib.GetFrameTime(), 0.0001f, 0.1f);
            KeyBindingManager.BeginFrame();
            screenOverlay.BeginFrame();

            // Owner-thread reopen of persistent cache after a settings budget change.
            if (pendingPersistentCacheReopen && pendingPersistentCacheSession is not null)
            {
                var reopenSession = pendingPersistentCacheSession;
                pendingPersistentCacheReopen = false;
                pendingPersistentCacheSession = null;
                if (ReferenceEquals(reopenSession, session) && !reopenSession.IsRemoteClient)
                {
                    reopenSession.Streamer?.ClosePersistentProductStore();
                    if (reopenSession.Persistence.PersistentCacheEnabled)
                    {
                        reopenSession.Streamer?.OpenPersistentProductStore(
                            Path.Combine(reopenSession.Persistence.ActiveWorldDirectory, "cache.bin"),
                            reopenSession.Persistence.PersistentCacheBudgetBytes,
                            true);
                    }
                }
            }

            // Handle pending deferred world load or server connect after rendering at least 1 LoadingScreen frame
            if (gameState == GameLifecycleState.Loading && pendingLoad is not null && loadingFramesRendered >= 1)
            {
                var req = pendingLoad;
                pendingLoad = null;
                try
                {
                    EmitLoadProgress("loading_world", 0.10f, "Loading world state and entities...");
                    session = WorldSession.Create(
                        req,
                        resolvedDataDir,
                        engineSettings,
                        bootConfig,
                        scenePreset,
                        enableScaffold,
                        lua,
                        audioManager,
                        () => engineSettings.EditReach,
                        () => engineSettings.DefaultEditGridDepth,
                        out bool loadOk,
                        out string? loadErr);

                    if (!loadOk || session is null)
                    {
                        FailLoadingToMenu($"World load failed: {loadErr}");
                    }
                    else
                    {
                        StartWarmupOrFinish();
                    }
                }
                catch (Exception ex)
                {
                    FailLoadingToMenu($"World load exception: {ex.Message}");
                }
            }
            else if (gameState == GameLifecycleState.Loading && pendingConnect is not null && loadingFramesRendered >= 1)
            {
                var req = pendingConnect;
                pendingConnect = null;
                try
                {
                    connectingPlayerName = req.PlayerName;
                    connectElapsedSec = 0f;
                    connectingTransport = LiteNetTransport.ConnectClient(req.Host, req.Port, req.Key);
                    connectingClient = new MultiplayerClientSession(connectingTransport, lua, localPlayerIdentity);
                    EmitLoadProgress("connecting", 0.08f, $"Connecting to {req.Host}:{req.Port}...");
                }
                catch (Exception ex)
                {
                    FailLoadingToMenu($"Server connect failed: {ex.Message}");
                }
            }

            // --- Menu / Loading Frame (including remote handshake + Stage 3 chunk-burst warmup before entering Playing) ---
            if (session is null || gameState is GameLifecycleState.Menu or GameLifecycleState.Loading)
            {
                if (gameState == GameLifecycleState.Loading && session is null && pendingLoad is null && pendingConnect is null && connectingTransport is not null && connectingClient is not null)
                {
                    connectElapsedSec += dt;
                    connectingClient.Pump();

                    if (joiningTask is null)
                    {
                        if (connectingTransport.ConnectedPeers.Count > 0)
                        {
                            joiningTask = connectingClient.JoinAsync(connectingPlayerName, timeoutMs: 10_000);
                            EmitLoadProgress("joining", 0.14f, $"Joining world as {connectingPlayerName}...");
                        }
                        else if (connectElapsedSec >= 10f)
                        {
                            FailLoadingToMenu($"Timed out connecting to server after {connectElapsedSec:F1}s.");
                        }
                    }
                    else if (joiningTask.IsFaulted)
                    {
                        FailLoadingToMenu($"World join failed: {joiningTask.Exception?.GetBaseException().Message}");
                    }
                    else if (joiningTask.IsCanceled)
                    {
                        FailLoadingToMenu("World join canceled.");
                    }
                    else if (joiningTask.IsCompletedSuccessfully)
                    {
                        var joinResp = joiningTask.Result;
                        joiningTask = null;
                        var transport = connectingTransport;
                        var client = connectingClient;
                        connectingTransport = null;
                        connectingClient = null;
                        try
                        {
                            EmitLoadProgress("loading_world", 0.18f, $"Building remote world '{joinResp.WorldId}'...");
                            var remoteReq = new WorldLoadRequest(joinResp.WorldId, joinResp.Seed, false);
                            session = WorldSession.Create(
                                remoteReq,
                                resolvedDataDir,
                                engineSettings,
                                bootConfig,
                                scenePreset,
                                enableScaffold,
                                lua,
                                audioManager,
                                () => engineSettings.EditReach,
                                () => engineSettings.DefaultEditGridDepth,
                                out bool loadOk,
                                out string? loadErr,
                                remoteJoin: joinResp,
                                remoteTransport: transport,
                                remoteClient: client);

                            if (!loadOk || session is null)
                            {
                                client.Dispose();
                                transport.Dispose();
                                FailLoadingToMenu($"Remote world init failed: {loadErr}");
                            }
                            else
                            {
                                StartWarmupOrFinish();
                            }
                        }
                        catch (Exception ex)
                        {
                            client.Dispose();
                            transport.Dispose();
                            FailLoadingToMenu($"Remote world init exception: {ex.Message}");
                        }
                    }
                }
                else if (gameState == GameLifecycleState.Loading && session is not null && pendingLoad is null)
                {
                    session.ClientSession?.Pump();
                    if (session.IsRemoteClient && session.ClientTransport is { ConnectedPeers.Count: 0 })
                    {
                        FailLoadingToMenu("Disconnected from server while streaming spawn terrain.");
                        continue;
                    }
                    if (session.ClientSession is { } loadingClient
                        && loadingClient.LocalJoinInfo is { } loadingJoin
                        && loadingClient.PlayerStates.TryGetValue(loadingJoin.NetId, out var initAuthState)
                        && initAuthState.X is { } iax && float.IsFinite(iax)
                        && initAuthState.Y is { } iay && float.IsFinite(iay)
                        && initAuthState.Z is { } iaz && float.IsFinite(iaz))
                    {
                        session.Player.Position = new Vector3(iax, iay, iaz);
                    }
                    if (session.Streamer is { } warmupStreamer)
                    {
                        var loadingSession = session;
                        warmupElapsedSec = (float)warmupStopwatch.Elapsed.TotalSeconds;
                        warmupStreamer.FocusPosition = session.Player.Position;
                        float warmAspect = Raylib.GetScreenHeight() > 0
                            ? (float)Raylib.GetScreenWidth() / Raylib.GetScreenHeight()
                            : 16f / 9f;
                        warmupStreamer.SetDemandView(
                            session.Player.GetVisualEyePosition(),
                            session.Player.GetLookDirection(),
                            engineSettings.FieldOfView,
                            warmAspect,
                            warmupStreamer.ChunkWorldSize * (warmupStreamer.LoadRadius + 4));
                        warmupStreamer.Update(dt);

                        var warmCamera = session.Camera;
                        warmCamera.Position = session.Player.GetVisualEyePosition();
                        warmCamera.Target = warmCamera.Position + session.Player.GetLookDirection();
                        if (warmupStreamer.IsMultiChunkStreamingEnabled)
                            warmupStreamer.UpdateFrustumVisibility(warmCamera, warmAspect);
                        var wp = warmupStreamer.GetWarmupProgress(session.Player.Position, warmupStreamer.LoadRadius);
                        bool presentationReady = !warmupStreamer.IsMultiChunkStreamingEnabled
                            || (wp.PlayerChunkLoaded && warmupStreamer.IsSpawnTerrainPresented(warmCamera.Position));
                        lastWarmupProgress = wp with { IsReady = wp.IsReady && presentationReady };
                        EmitLoadProgress("streaming", 0.25f + (0.70f * wp.Progress01),
                            warmupStreamer.DemandDiscoveryPending ? "Finding terrain around spawn..." :
                            $"Terrain loaded {wp.LoadedChunks}/{wp.TargetChunks}   Prepared {wp.PublishedChunks}/{wp.TargetChunks}");

                        // OnLoadProgress is user script code: it can return to the menu and dispose
                        // the session. Do not touch the session again or finish loading in that case.
                        if (!ReferenceEquals(session, loadingSession) || gameState != GameLifecycleState.Loading)
                            continue;

                        // Keep warming a productive cold cache. A missing spawn, a stalled job or a
                        // continually changing world still has a bounded escape from the loading UI.
                        if (wp.TargetChunks != warmupTargetChunks)
                        {
                            warmupTargetChunks = wp.TargetChunks;
                            warmupHighWater = wp.LoadedChunks + wp.PublishedChunks;
                            lastWarmupAdvanceSec = warmupElapsedSec;
                        }
                        else if (wp.LoadedChunks + wp.PublishedChunks > warmupHighWater)
                        {
                            warmupHighWater = wp.LoadedChunks + wp.PublishedChunks;
                            lastWarmupAdvanceSec = warmupElapsedSec;
                        }
                        bool timedOut = !wp.PlayerChunkLoaded
                            ? warmupElapsedSec >= WarmupTimeoutSeconds + 5f
                            : warmupElapsedSec - lastWarmupAdvanceSec >= WarmupTimeoutSeconds
                                || warmupElapsedSec >= (session.IsRemoteClient ? 30f : MaxTerrainWarmupSeconds);
                        if (timedOut && !wp.PlayerChunkLoaded && session.IsRemoteClient)
                        {
                            FailLoadingToMenu($"Timed out loading spawn terrain after {warmupElapsedSec:F1}s.");
                            continue;
                        }
                        if (lastWarmupProgress.IsReady || timedOut)
                        {
                            if (timedOut && !lastWarmupProgress.IsReady)
                            {
                                _logger.LogWarning(
                                    $"World load warmup timed out after {warmupElapsedSec:F1}s " +
                                    $"(loaded={wp.LoadedChunks}/{wp.TargetChunks}, published={wp.PublishedChunks}, playerChunkLoaded={wp.PlayerChunkLoaded}, firstViewReady={presentationReady}).");
                            }
                            FinishWorldLoadingIntoPlaying();
                            continue;
                        }
                    }
                    else
                    {
                        FinishWorldLoadingIntoPlaying();
                        continue;
                    }
                }

                LuaMainThread.RunQueued();
                audioManager.Update(dt, Vector3.Zero, Vector3.UnitZ, Vector3.UnitY);

                // No KeyBindingManager.Update runs outside an active world, so a UI-consumed
                // chord is already suppressed by the LunarUI input pass; no frame reservation
                // is needed for subsequent action dispatch here.
                bool menuUnlocked = screenOverlay.CursorGate.IsActive;
                screenOverlay.ProcessInput(menuUnlocked,
                    KeyBindingManager.WasPressed("ui_dismiss"), ResolveDismissChord());
                menuUnlocked = screenOverlay.CursorGate.IsActive;
                if (!menuUnlocked != cameraCaptured)
                {
                    cameraCaptured = !menuUnlocked;
                    if (cameraCaptured) Raylib.DisableCursor();
                    else Raylib.EnableCursor();
                }

                ModelAssetCache.Shared.BeginFrame();
                Raylib.BeginDrawing();
                Raylib.ClearBackground(new Color(14, 18, 26, 255));
                screenOverlay.RenderFrame();
                if (captureDirectory is not null && gameState == GameLifecycleState.Loading && !capturedLoading)
                {
                    capturedLoading = true;
                    CaptureDiagnosticFrame("loading.png");
                }
                Raylib.EndDrawing();

                if (gameState == GameLifecycleState.Loading)
                {
                    if (session is not null)
                    {
                        ModelAssetCache.Shared.WarmupEntityModelsStep(session.EntityManager, litShader: null, maxUploads: 2);
                    }
                    loadingFramesRendered++;
                }
                continue;
            }

            // --- Active World Frame (Playing or Paused) ---
            // Gameplay allocates hundreds of MB/s across streaming workers; keep collections short
            // and out of the frame instead of letting interactive latency mode run blocking gen2s.
            if (System.Runtime.GCSettings.LatencyMode != System.Runtime.GCLatencyMode.SustainedLowLatency)
                System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;
            var streamerNode = session.Streamer;
            var player = session.Player;
            var persistence = session.Persistence;
            var entityManager = session.EntityManager;
            var atmosphere = session.Atmosphere;
            var pointLights = session.PointLights;
            var skyDome = session.SkyDome;
            var shadowMap = session.ShadowMap;
            var ioNetwork = session.IoNetwork;
            var wireOverlay = session.WireOverlay;
            var buildPreview = session.BuildPreview;
            var biomeProps = session.BiomeProps;
            var sandboxManager = session.SandboxManager;
            var entityEffects = session.EntityEffects;
            var root = session.SceneRoot;
            var camera = session.Camera;

            // The UI input pass runs here, at the frame's normal input point and before
            // gameplay action dispatch. Dismissal is resolved inside it using same-frame
            // focus/text state; the engine only applies pause/resume when UI did not.
            bool isPaused = gameState == GameLifecycleState.Paused;
            bool dismissPressed = KeyBindingManager.WasPressed("ui_dismiss");
            var dismissChord = ResolveDismissChord();

            // Cursor gates are resolved before the UI input pass so Alt/Tab unlocking is
            // visible to this frame's pointer. A chord that is itself the dismiss intent
            // must not also toggle a cursor gate.
            bool altDown = !isPaused && !DismissShares(dismissPressed, dismissChord, "cursor_unlock")
                && KeyBindingManager.IsDown("cursor_unlock");
            if (altDown && altCursorClaim is null)
                altCursorClaim = altCursorToken.Acquire("Input", "AltHold");
            else if (!altDown && altCursorClaim is not null)
            {
                altCursorClaim.Dispose();
                altCursorClaim = null;
            }

            bool tabDismiss = DismissShares(dismissPressed, dismissChord, "cursor_toggle");
            if (!isPaused && !tabDismiss && !KeyBindingManager.SuppressGate.IsActive
                && KeyBindingManager.WasPressed("cursor_toggle"))
            {
                if (tabCursorClaim is null) tabCursorClaim = tabCursorToken.Acquire("Input", "TabLatch");
                else
                {
                    tabCursorClaim.Dispose();
                    tabCursorClaim = null;
                }
            }

            bool consoleToggleGrave = !isPaused && KeyBindingManager.TryGetBinding("toggle_console", out var consoleChord)
                && consoleChord.Key == KeyboardKey.Grave && KeyBindingManager.WasPressed("toggle_console");
            var inputSession = session;
            var uiInput = screenOverlay.ProcessInput(screenOverlay.CursorGate.IsActive, dismissPressed, dismissChord,
                consoleToggleGrave);
            // UI click callbacks may unload the world (PauseMenu → Return to Menu/Quit).
            // Do not continue this frame with disposed session locals.
            if (quitRequested || !ReferenceEquals(session, inputSession)
                || gameState is not (GameLifecycleState.Playing or GameLifecycleState.Paused))
            {
                continue;
            }
            // UI click callbacks may have changed play/pause; use the post-input state.
            isPaused = gameState == GameLifecycleState.Paused;
            bool pointerDismiss = dismissChord?.Mouse.HasValue == true;
            bool dismissConsumed = uiInput.DismissHandled || uiInput.DismissReserved
                || (dismissPressed && pointerDismiss && uiInput.PointerPressConsumed);
            var dismissOutcome = UiDismiss.Resolve(dismissPressed, dismissConsumed, isPaused,
                KeyBindingManager.SuppressGate.IsActive);
            switch (dismissOutcome)
            {
                case UiDismissOutcome.Pause:
                    SetPaused(true);
                    break;
                case UiDismissOutcome.Resume:
                    SetPaused(false);
                    break;
            }
            if (dismissPressed && dismissChord is { } reservedDismissChord
                && (dismissConsumed || dismissOutcome is UiDismissOutcome.Pause or UiDismissOutcome.Resume))
            {
                KeyBindingManager.ReservePressChord(reservedDismissChord);
            }
            isPaused = gameState == GameLifecycleState.Paused;
            if (isPaused && altCursorClaim is not null)
            {
                altCursorClaim.Dispose();
                altCursorClaim = null;
            }

            if (!isPaused && !session.IsRemoteClient && engineSettings.AutosaveIntervalSeconds > 0)
            {
                autosaveTimer += dt;
                if (autosaveTimer >= engineSettings.AutosaveIntervalSeconds)
                {
                    autosaveTimer = 0f;
                    long saveStart = Stopwatch.GetTimestamp();
                    persistence.SaveWorld(out _);
                    lastAutosaveMs = Stopwatch.GetElapsedTime(saveStart).TotalMilliseconds;
                    _logger.LogInfo($"Autosave took {lastAutosaveMs:F1} ms.");
                    // Periodic space reclaim for the disposable product cache; queued off-thread.
                    session.Streamer?.RequestPersistentCheckpoint();
                }
            }

            // --- Token-based Cursor & Input Suppression ---
            bool cursorUnlocked = screenOverlay.CursorGate.IsActive;
            bool nextCaptured = !cursorUnlocked;
            if (nextCaptured != cameraCaptured)
            {
                cameraCaptured = nextCaptured;
                if (cameraCaptured) Raylib.DisableCursor();
                else Raylib.EnableCursor();
            }

            bool suppressGameplayKeys = isPaused || KeyBindingManager.SuppressGate.IsActive;

            // --- Action-based key/mouse bindings (C# & Lua Input.* / KeyBindingManager.*) ---
            // Suppression is now per-handler (Input.Suppress marks individual handlers); pause is a hard stop.
            if (!isPaused)
            {
                KeyBindingManager.Update();
            }

            // --- Mode & diagnostic toggles ---
            if (!suppressGameplayKeys)
            {
                if (KeyBindingManager.WasPressed("toggle_hud"))
                    showHud = !showHud;
                if (streamerNode is not null && KeyBindingManager.WasPressed("toggle_debug_renderer"))
                    streamerNode.CycleDebugRenderer();
                if (streamerNode is not null && KeyBindingManager.WasPressed("lod_override"))
                    streamerNode.CycleTerrainLodOverride();
                if (streamerNode is not null && KeyBindingManager.WasPressed("lod_toggle"))
                    streamerNode.ToggleTerrainLod();
                if (streamerNode is not null && KeyBindingManager.WasPressed("view_dist_down"))
                    streamerNode.LoadRadius = Math.Clamp(streamerNode.LoadRadius - 1, 2, 24);
                if (streamerNode is not null && KeyBindingManager.WasPressed("view_dist_up"))
                    streamerNode.LoadRadius = Math.Clamp(streamerNode.LoadRadius + 1, 2, 24);
            }

            if (session.ClientSession is { } activeNetClient)
            {
                activeNetClient.Pump();
                if (session.IsRemoteClient && session.ClientTransport is { ConnectedPeers.Count: 0 })
                {
                    _logger.LogWarning("Lost connection to multiplayer server; returning to main menu.");
                    UnloadActiveWorld(saveFirst: false);
                    gameState = GameLifecycleState.Menu;
                    menuCursorClaim ??= menuCursorToken.Acquire("Engine", "Menu");
                    InvokeLuaGlobal("OnGameStateChanged", "menu");
                    InvokeLuaGlobal("OnReturnToMenu");
                    continue;
                }
                session.RemotePlayers?.SyncFromSession(activeNetClient, dt);
            }

            // --- Lua-driven Player Controller & World Simulation (frozen while Paused) ---
            double physMs = 0, luaQMs = 0, worldMs = 0, entIoMs = 0;
            if (!isPaused)
            {
                long tPhysStart = Stopwatch.GetTimestamp();
                bool allowRemoteFlight = session.ClientSession?.LocalJoinInfo?.AllowClientFlight == true;
                PopulatePlayerInput(playerInput, cameraCaptured && !suppressGameplayKeys, editMode,
                    editMode && !session.IsRemoteClient, !session.IsRemoteClient || allowRemoteFlight, engineSettings);

                int joinedMovementHz = session.ClientSession?.LocalJoinInfo?.MovementTickHz ?? 0;
                int movementHz = joinedMovementHz > 0 ? joinedMovementHz : engineSettings.MovementTickHz;
                float movementStepDt = 1f / Math.Clamp(movementHz, 20, 240);
                if (predictor is null
                    || !ReferenceEquals(predictor.Player, player)
                    || MathF.Abs(predictor.StepDt - movementStepDt) > 1e-6f)
                {
                    predictor = new LocalPlayerPrediction(player, movementStepDt);
                }

                void AdvanceBounded(float frameDt, PlayerInputSnapshot live, Action<PlayerInputCommand>? send)
                {
                    if (predictor is null)
                        return;

                    var edgelessInput = new PlayerInputSnapshot
                    {
                        forward = live.forward,
                        strafe = live.strafe,
                        jump_down = live.jump_down,
                        jump_pressed = false,
                        crouch_down = live.crouch_down,
                        sprint_down = live.sprint_down,
                        fly_toggle_pressed = false,
                        mouse_dx = 0f,
                        mouse_dy = 0f,
                        mouse_sensitivity = live.mouse_sensitivity,
                        invert_y = live.invert_y,
                        captured = live.captured,
                        edit_mode = live.edit_mode,
                    };

                    float remaining = Math.Clamp(frameDt, 0f, 0.25f);
                    bool firstChunk = true;
                    int guard = 0;
                    while (remaining > 1e-6f && guard < 8)
                    {
                        float chunk = Math.Min(remaining, predictor.StepDt * 5f);
                        predictor.Advance(chunk, firstChunk ? live : edgelessInput, send);
                        remaining -= chunk;
                        firstChunk = false;
                        guard++;
                        if (chunk < predictor.StepDt)
                            break;
                    }
                }
                predictionVisualOffset *= MathF.Exp(-14f * dt);
                if (predictionVisualOffset.LengthSquared() < 1e-6f)
                    predictionVisualOffset = Vector3.Zero;
                if (session.ClientSession is { } netClient)
                {
                    AdvanceBounded(dt, playerInput, cmd => netClient.SendCommand(cmd));

                    if (netClient.LocalJoinInfo is { } joinInfo
                        && netClient.PlayerStates.TryGetValue(joinInfo.NetId, out var authState)
                        && authState.X is { } ax
                        && authState.Y is { } ay
                        && authState.Z is { } az
                        && authState.AckSequence is { } ack)
                    {
                        var presentedFeetBefore = Vector3.Lerp(predictor.PreviousPosition, player.Position, predictor.StepAlpha);
                        var predictedEye = player.GetVisualEyePosition(presentedFeetBefore);
                        bool reconciled = predictor.Reconcile(
                            ack,
                            authState.ServerStep ?? 0,
                            new Vector3(ax, ay, az),
                            new Vector3(authState.Vx ?? 0f, authState.Vy ?? 0f, authState.Vz ?? 0f),
                            authState.Yaw ?? player.Yaw,
                            authState.Pitch ?? player.Pitch,
                            authState.Flags ?? 0,
                            authState.Height,
                            authState.EyeHeight);
                        // Only a real correction may rewrite the visual offset; duplicate/outdated
                        // server steps must not reset the smoothing already in flight.
                        if (reconciled)
                        {
                            var presentedFeetAfter = Vector3.Lerp(predictor.PreviousPosition, player.Position, predictor.StepAlpha);
                            var correctedEye = player.GetVisualEyePosition(presentedFeetAfter);
                            predictionVisualOffset = Vector3.Clamp(
                                predictionVisualOffset + (predictedEye - correctedEye),
                                new Vector3(-2f), new Vector3(2f));
                        }
                    }
                }
                else
                {
                    AdvanceBounded(dt, playerInput, send: null);
                }

                var presentedFeet = Vector3.Lerp(predictor.PreviousPosition, player.Position, predictor.StepAlpha);
                var eyePos = player.GetVisualEyePosition(presentedFeet) + predictionVisualOffset;
                camera.Position = eyePos;
                camera.Target = eyePos + player.GetLookDirection();
                session.Camera = camera;
                long tLuaQStart = Stopwatch.GetTimestamp();
                physMs = Stopwatch.GetElapsedTime(tPhysStart, tLuaQStart).TotalMilliseconds;

                LuaMainThread.RunQueued();
                long tWorldStart = Stopwatch.GetTimestamp();
                luaQMs = Stopwatch.GetElapsedTime(tLuaQStart, tWorldStart).TotalMilliseconds;

                root.Update(dt);
                if (streamDiagEnabled && session.Streamer is { } diagStreamer && Environment.TickCount64 >= nextStreamDiagAt)
                {
                    nextStreamDiagAt = Environment.TickCount64 + 2000;
                    _logger.LogInfo($"STREAMDIAG resident={diagStreamer.LoadedChunkWorldCount} " +
                        $"genQueued={diagStreamer.PendingGenerationDemandCount} genActive={diagStreamer.ActiveGenerationTaskCount} " +
                        $"genAvgMs={diagStreamer.AverageGenerationExecutionMs:F1} gpuChunks={diagStreamer.ActiveChunkCount} " +
                        $"renderPending={diagStreamer.PendingUploadCount} uploads={diagStreamer.LastGpuUploadCount} " +
                        $"visible={diagStreamer.VisibleChunkCount} triangles={diagStreamer.VisibleTriangleCount} draws={diagStreamer.VisibleDrawCallCount} " +
                        $"fps={Raylib.GetFPS()} frameMs={frameProf.TotalFrameMs:F1} worldMs={frameProf.WorldMs:F1} " +
                        $"lightMs={frameProf.LightMs:F2} lightDirty={diagStreamer.LightEngine.DirtyCount} " +
                        $"demandMs={frameProf.DemandMs:F2} applyMs={frameProf.ApplyMs:F2} " +
                        $"dispatchMs={frameProf.DispatchMs:F2} evictMs={frameProf.EvictMs:F2} " +
                        $"allocMbSec={_devHudAllocTotalMbPerSec:F1} mtAllocMbSec={_devHudAllocMainMbPerSec:F1} " +
                        $"prepareMs={frameProf.PrepareMs:F1} shadowMs={frameProf.ShadowMs:F1} colorMs={frameProf.ColorMs:F1}");
                    float diagnosticAspect = (float)Raylib.GetScreenWidth() / Math.Max(1, Raylib.GetScreenHeight());
                    _logger.LogInfo($"STREAMCOVERAGE wanted/resident/published {diagStreamer.DescribeTerrainCoverage(camera, diagnosticAspect)}");
                    var buildSummary = diagStreamer.BuildSummary;
                    if (!string.IsNullOrEmpty(buildSummary))
                        _logger.LogInfo($"STREAMBUILD {buildSummary}");
                }
                long tEntStart = Stopwatch.GetTimestamp();
                worldMs = Stopwatch.GetElapsedTime(tWorldStart, tEntStart).TotalMilliseconds;

                entityManager.Tick(dt);
                ioNetwork.Advance(dt);
                sandboxManager.TickAll();
                conditionHost.Advance(dt * 1000.0);
                entIoMs = Stopwatch.GetElapsedTime(tEntStart).TotalMilliseconds;
            }
            else
            {
                long tLuaQStart = Stopwatch.GetTimestamp();
                LuaMainThread.RunQueued();
                luaQMs = Stopwatch.GetElapsedTime(tLuaQStart).TotalMilliseconds;
            }

            // --- Frustum visibility (terrain interaction lives in the optional Lua editor) ---
            double frustMs = 0;
            double frustAllocKb = 0;
            if (streamerNode is not null)
            {
                long tFrustStart = Stopwatch.GetTimestamp();
                long aFrustStart = GC.GetAllocatedBytesForCurrentThread();
                float aspect = Raylib.GetScreenHeight() > 0
                    ? (float)Raylib.GetScreenWidth() / Raylib.GetScreenHeight()
                    : 16f / 9f;
                streamerNode.UpdateFrustumVisibility(camera, aspect,
                    (float)Rlgl.GetCullDistanceNear(), (float)Rlgl.GetCullDistanceFar());
                frustAllocKb = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - aFrustStart) / 1024.0;
                frustMs = Stopwatch.GetElapsedTime(tFrustStart).TotalMilliseconds;
                frameProf.SampleFrustum(frustMs, frustAllocKb);
            }

            // --- Atmosphere & Directional Shadow Map Pass ---
            if (!isPaused)
                atmosphere.Update(dt);
            audioManager.Update(dt, camera.Position, camera.Target - camera.Position, camera.Up);
            var atmo = atmosphere.Evaluate();
            long tPropsPrepStart = Stopwatch.GetTimestamp();
            biomeProps.PrepareFrame(camera.Position);
            double propsPrepMs = Stopwatch.GetElapsedTime(tPropsPrepStart).TotalMilliseconds;
            long shadowStart = Stopwatch.GetTimestamp();
            long aShadowStart = GC.GetAllocatedBytesForCurrentThread();
            shadowMap.RenderShadowPass(camera, atmo, streamerNode, entityManager, biomeProps);
            double shadowAllocKb = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - aShadowStart) / 1024.0;
            double shadowCpuMs = Stopwatch.GetElapsedTime(shadowStart).TotalMilliseconds;
            streamerNode?.UpdateAtmosphere(camera.Position, atmo, shadowMap, pointLights);

            // --- Render ---
            long colorStart = Stopwatch.GetTimestamp();
            long aColorStart = GC.GetAllocatedBytesForCurrentThread();
            if (streamerNode is not null) streamerNode.VoxelEntityDrawCalls = 0;
            ModelAssetCache.Shared.BeginFrame();
            Raylib.BeginDrawing();
            Raylib.ClearBackground(AtmosphereManager.ToRaylibColor(atmo.SkyHorizonColor));

            Raylib.BeginMode3D(camera);

            skyDome.Draw3D(camera.Position, atmo);
            shadowMap.BindShadowTexture(ShadowMapRenderer.DefaultShadowTextureSlot);

            wireframeMode = streamerNode?.DebugRenderer is DebugRendererMode.Wireframe or DebugRendererMode.All;
            if (wireframeMode) Rlgl.EnableWireMode();
            streamerNode?.DrawTerrainOpaque();
            root.Draw(dt);

            long tPropsDrawStart = Stopwatch.GetTimestamp();
            float propAspect = Raylib.GetScreenHeight() > 0
                ? (float)Raylib.GetScreenWidth() / Raylib.GetScreenHeight()
                : 16f / 9f;
            biomeProps.Draw3D(camera, propAspect);
            streamerNode?.DrawTerrainTranslucent();
            double propsDrawMs = Stopwatch.GetElapsedTime(tPropsDrawStart).TotalMilliseconds;
            if (wireframeMode) Rlgl.DisableWireMode();

            if (engineSettings.ShowWater && streamerNode?.HasVoxelWaterEnabled != true)
                DrawWaterPlane(camera.Position, streamerNode);

            wireOverlay.Draw3D((float)Raylib.GetTime());
            buildPreview.Draw3D();
            session.RemotePlayers?.Draw3D();
            entityEffects.Draw3D(entityManager, (float)Raylib.GetTime());

            Raylib.EndMode3D();
            double colorCpuMs = Stopwatch.GetElapsedTime(colorStart).TotalMilliseconds;
            double colorAllocKb = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - aColorStart) / 1024.0;

            frameProf.SampleUpdate(physMs, luaQMs, worldMs, entIoMs, propsPrepMs + propsDrawMs, shadowCpuMs, colorCpuMs, colorAllocKb, streamerNode);
            if (!isPaused)
                session.RemotePlayers?.DrawNametags2D(camera);

            if (player.IsHeadInFluid)
            {
                Color tint = string.Equals(player.FluidBlockId, "lava", StringComparison.OrdinalIgnoreCase)
                    ? new Color(215, 72, 22, 115)
                    : new Color(26, 86, 142, 92);
                Raylib.DrawRectangle(0, 0, Raylib.GetScreenWidth(), Raylib.GetScreenHeight(), tint);
            }

            if (cameraCaptured && !isPaused)
            {
                int cx = Raylib.GetScreenWidth() / 2;
                int cy = Raylib.GetScreenHeight() / 2;
                Color crossColor = editMode
                    ? new Color(90, 245, 255, 235)
                    : new Color(255, 255, 255, 110);
                Raylib.DrawLine(cx - 7, cy, cx + 7, cy, crossColor);
                Raylib.DrawLine(cx, cy - 7, cx, cy + 7, crossColor);
            }

            if (showHud && !isPaused)
            {
                DrawDevHud(
                    camera,
                    player,
                    streamerNode,
                    cameraCaptured,
                    biomeProps.LastDrawCalls,
                    shadowMap.LastDrawCalls,
                    shadowMap.ReusedLastFrame,
                    shadowCpuMs,
                    colorCpuMs,
                    lastAutosaveMs,
                    frameProf,
                    shadowMap);
            }

            // Drawn independently of the main HUD so it works even with the HUD hidden.
            if (streamerNode is not null)
            {
                DrawChunkLifecycleOverlay(streamerNode, camera);
                streamerNode.LogCrosshairDiagnostics(camera);
            }

            if (isPaused)
                Raylib.DrawRectangle(0, 0, Raylib.GetScreenWidth(), Raylib.GetScreenHeight(), new Color(8, 12, 18, 130));

            // --- Topmost Lua Screen Overlay (raw Screen.Draw.* + retained lib.LunarUI tree) ---
            long tUiStart = Stopwatch.GetTimestamp();
            long aUiStart = GC.GetAllocatedBytesForCurrentThread();
            screenOverlay.RenderFrame(camera);
            long tEndDrawStart = Stopwatch.GetTimestamp();
            double uiMs = Stopwatch.GetElapsedTime(tUiStart, tEndDrawStart).TotalMilliseconds;
            double uiAllocKb = Math.Max(0L, GC.GetAllocatedBytesForCurrentThread() - aUiStart) / 1024.0;
            if (screenOverlay.ProfileRenderAllocations && Environment.TickCount64 >= nextUiAllocDiagAt)
            {
                nextUiAllocDiagAt = Environment.TickCount64 + 1000;
                Console.WriteLine($"[ui-alloc] total={uiAllocKb:F1} KiB (diagnostic frame; inclusive current-thread allocations)");
                foreach (var sample in screenOverlay.RenderAllocationSamples)
                    Console.WriteLine($"[ui-alloc] {sample.Phase} hook={sample.HookId} bytes={sample.Bytes}");
            }

            if (captureDirectory is not null && capturedWorldFrames < 5 && Environment.TickCount64 >= nextCaptureAt)
            {
                CaptureDiagnosticFrame($"world-{capturedWorldFrames++}.png");
                nextCaptureAt = Environment.TickCount64 + 4500;
            }
            Raylib.EndDrawing();
            long frameEnd = Stopwatch.GetTimestamp();
            double endDrawMs = Stopwatch.GetElapsedTime(tEndDrawStart, frameEnd).TotalMilliseconds;
            double totalFrameMs = Stopwatch.GetElapsedTime(frameStart, frameEnd).TotalMilliseconds;
            frameProf.SamplePresent(uiMs, uiAllocKb, endDrawMs, totalFrameMs);
            SampleGcPauseTelemetry(streamerNode);
            if (frameDiagEnabled)
            {
                double frameDiagCpuMs = CurrentThreadCpuMs() - frameDiagCpuStart;
                double frameDiagPauseMs = _devHudGcLastPauseMs;
                double frameDiagMainAllocKb = (GC.GetAllocatedBytesForCurrentThread() - frameDiagMainAllocFrameStart) / 1024.0;
                double frameDiagTotalAllocKb = (GC.GetTotalAllocatedBytes(precise: false) - frameDiagTotalAllocFrameStart) / 1024.0;
                int fg0 = GC.CollectionCount(0) - frameDiagGc0Start;
                int fg1 = GC.CollectionCount(1) - frameDiagGc1Start;
                int fg2 = GC.CollectionCount(2) - frameDiagGc2Start;
                frameDiagFrames++;
                frameDiagWallSum += totalFrameMs;
                frameDiagCpuSum += frameDiagCpuMs;
                frameDiagPauseSum += frameDiagPauseMs;
                frameDiagPhys += physMs; frameDiagLuaQ += luaQMs; frameDiagWorld += worldMs;
                frameDiagFrust += frustMs; frameDiagShadow += shadowCpuMs; frameDiagColor += colorCpuMs;
                frameDiagUi += uiMs; frameDiagEnd += endDrawMs;
                frameDiagPrep += streamerNode?.LastPrepareMs ?? 0;
                frameDiagUp += streamerNode?.LastGpuUploadMs ?? 0;
                frameDiagRelight += streamerNode?.LastRelightMs ?? 0;
                frameDiagSched += streamerNode?.LastSchedulerMs ?? 0;
                frameDiagAtlas += streamerNode?.LastAtlasMs ?? 0;
                frameDiagVis += streamerNode?.LastVisibilityMs ?? 0;
                frameDiagUnload += streamerNode?.LastGpuUnloadMs ?? 0;
                frameDiagWorkDemand += streamerNode?.LastPrepareMs > 0 ? streamerNode.LastPrepareMs - (streamerNode.LastSchedulerMs + streamerNode.LastAtlasMs + streamerNode.LastVisibilityMs) : 0;
                frameDiagRead += streamerNode?.LastReadChunksMs ?? 0;
                frameDiagLight += streamerNode?.LastLightProcessMs ?? 0;
                frameDiagDemand += streamerNode?.LastDemandRefreshMs ?? 0;
                frameDiagApply += streamerNode?.LastApplyCompletionsMs ?? 0;
                frameDiagDispatch += streamerNode?.LastDispatchMs ?? 0;
                frameDiagEvict += streamerNode?.LastEvictMs ?? 0;
                frameDiagAllocWorld += (streamerNode?.LastWorldUpdateAllocBytes ?? 0) / 1024.0;
                frameDiagAllocFrust += frustAllocKb;
                frameDiagAllocShadow += shadowAllocKb;
                frameDiagAllocColor += colorAllocKb;
                frameDiagAllocUi += uiAllocKb;
                frameDiagAllocLight += (streamerNode?.LastLightAllocBytes ?? 0) / 1024.0;
                frameDiagGc0 += fg0; frameDiagGc1 += fg1; frameDiagGc2 += fg2;
                if (totalFrameMs > frameDiagMaxWall) frameDiagMaxWall = totalFrameMs;
                if (totalFrameMs >= 22) frameDiagSlowFrames++;
                if (totalFrameMs >= 22)
                {
                    _logger.LogInfo($"FRAMESLOW wall={totalFrameMs:F1} cpu={frameDiagCpuMs:F1} gcPause={frameDiagPauseMs:F2} gc={fg0}/{fg1}/{fg2} " +
                        $"mainAllocKB={frameDiagMainAllocKb:F0} totalAllocKB={frameDiagTotalAllocKb:F0} " +
                        $"phys={physMs:F2} luaQ={luaQMs:F2} world={worldMs:F2} entIo={entIoMs:F2} frust={frustMs:F2} " +
                        $"prep={streamerNode?.LastPrepareMs ?? 0:F2} sched={streamerNode?.LastSchedulerMs ?? 0:F2} up={streamerNode?.LastGpuUploadMs ?? 0:F2} relight={streamerNode?.LastRelightMs ?? 0:F2} atlas={streamerNode?.LastAtlasMs ?? 0:F2} vis={streamerNode?.LastVisibilityMs ?? 0:F2} unload={streamerNode?.LastGpuUnloadMs ?? 0:F2} read={streamerNode?.LastReadChunksMs ?? 0:F2} lodDem={streamerNode?.LastWorkDemandMs ?? 0:F2} disp={streamerNode?.LastWorkDisposalMs ?? 0:F2} sel={streamerNode?.LastWorkSelectionCount ?? 0} " +
                        $"wlight={streamerNode?.LastLightProcessMs ?? 0:F2} wdem={streamerNode?.LastDemandRefreshMs ?? 0:F2} wapp={streamerNode?.LastApplyCompletionsMs ?? 0:F2} wdisp={streamerNode?.LastDispatchMs ?? 0:F2} wevict={streamerNode?.LastEvictMs ?? 0:F2} " +
                        $"allocW/F/S/3D/UI={((streamerNode?.LastWorldUpdateAllocBytes ?? 0) / 1024.0):F0}/{frustAllocKb:F0}/{shadowAllocKb:F0}/{colorAllocKb:F0}/{uiAllocKb:F0} " +
                        $"shadow={shadowCpuMs:F2} color={colorCpuMs:F2} ui={uiMs:F2} end={endDrawMs:F1} draws={streamerNode?.VisibleDrawCallCount ?? 0} " +
                        $"pos={camera.Position.X:F1},{camera.Position.Y:F1},{camera.Position.Z:F1}");
                }
                long diagNow = Stopwatch.GetTimestamp();
                double diagElapsed = Stopwatch.GetElapsedTime(frameDiagWindowStart, diagNow).TotalSeconds;
                if (diagElapsed >= 1.0)
                {
                    double n = Math.Max(1, frameDiagFrames);
                    _logger.LogInfo($"FRAMEAVG sec={diagElapsed:F2} fps={n / diagElapsed:F1} frames={frameDiagFrames} " +
                        $"wall={frameDiagWallSum / n:F1} maxWall={frameDiagMaxWall:F1} slow22={frameDiagSlowFrames:F0} cpu={frameDiagCpuSum / n:F1} gcPause={frameDiagPauseSum / n:F2} " +
                        $"gc={frameDiagGc0}/{frameDiagGc1}/{frameDiagGc2} " +
                        $"mainAllocKB={(GC.GetAllocatedBytesForCurrentThread() - frameDiagMainAllocStart) / 1024.0 / diagElapsed:F0}/s " +
                        $"totalAllocKB={(GC.GetTotalAllocatedBytes(precise: false) - frameDiagTotalAllocStart) / 1024.0 / diagElapsed:F0}/s " +
                        $"bg=G{_devHudAllocGenMbPerSec:F0}/M{_devHudAllocMeshMbPerSec:F0}/C{_devHudAllocColMbPerSec:F0}/F{_devHudAllocFolMbPerSec:F0} " +
                        $"phys={frameDiagPhys / n:F2} luaQ={frameDiagLuaQ / n:F2} world={frameDiagWorld / n:F2} frust={frameDiagFrust / n:F2} read={frameDiagRead / n:F2} " +
                        $"wlight={frameDiagLight / n:F2} wdem={frameDiagDemand / n:F2} wapp={frameDiagApply / n:F2} wdisp={frameDiagDispatch / n:F2} wevict={frameDiagEvict / n:F2} " +
                        $"prep={frameDiagPrep / n:F2} sched={frameDiagSched / n:F2} up={frameDiagUp / n:F2} relight={frameDiagRelight / n:F2} atlas={frameDiagAtlas / n:F2} vis={frameDiagVis / n:F2} unload={frameDiagUnload / n:F2} wdem2={frameDiagWorkDemand / n:F2} " +
                        $"aWorld={frameDiagAllocWorld / n:F0} aLight={frameDiagAllocLight / n:F0} aFrust={frameDiagAllocFrust / n:F0} aShadow={frameDiagAllocShadow / n:F0} a3D={frameDiagAllocColor / n:F0} aUI={frameDiagAllocUi / n:F0} " +
                        $"shadow={frameDiagShadow / n:F2} color={frameDiagColor / n:F2} ui={frameDiagUi / n:F2} end={frameDiagEnd / n:F2} " +
                        $"pos={camera.Position.X:F1},{camera.Position.Y:F1},{camera.Position.Z:F1} draws={streamerNode?.VisibleDrawCallCount ?? 0}");
                    frameDiagWindowStart = diagNow;
                    frameDiagFrames = 0; frameDiagGc0 = frameDiagGc1 = frameDiagGc2 = 0;
                    frameDiagMainAllocStart = GC.GetAllocatedBytesForCurrentThread();
                    frameDiagTotalAllocStart = GC.GetTotalAllocatedBytes(precise: false);
                    frameDiagWallSum = frameDiagCpuSum = frameDiagPauseSum = 0;
                    frameDiagPhys = frameDiagLuaQ = frameDiagWorld = frameDiagFrust = 0;
                    frameDiagShadow = frameDiagColor = frameDiagUi = frameDiagEnd = 0;
                    frameDiagPrep = frameDiagUp = frameDiagRelight = frameDiagMaxWall = frameDiagSlowFrames = 0;
                    frameDiagSched = frameDiagAtlas = frameDiagVis = frameDiagWorkDemand = frameDiagUnload = 0;
                    frameDiagLight = frameDiagDemand = frameDiagApply = frameDiagDispatch = frameDiagEvict = frameDiagRead = 0;
                    frameDiagAllocWorld = frameDiagAllocFrust = frameDiagAllocShadow = frameDiagAllocColor = frameDiagAllocUi = frameDiagAllocLight = 0;
                }
            }
        }

        // Clean shutdown
        System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.Interactive;
        TaskManager.Stop();
        if (session is not null)
            UnloadActiveWorld(saveFirst: saveOnQuit);
        menuCursorClaim?.Dispose();
        pauseCursorClaim?.Dispose();
        pauseSuppressClaim?.Dispose();
        altCursorClaim?.Dispose();
        tabCursorClaim?.Dispose();
        audioManager.Dispose();
        screenOverlay.ClearAll();
        conditionHost.Dispose();
        KeyBindingManager.ClearAll();
        KeyBindingManager.SuppressGate.Clear();
        Tokens.ClearAll();
        GameKeys.ClearAll();
        Container.ClearAll();
        lua.Dispose();
        Raylib.CloseWindow();
    }

    private static void PopulatePlayerInput(PlayerInputSnapshot input, bool captured, bool editMode, bool editFlight, bool allowFly, EngineSettings settings)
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
        input.fly_toggle_pressed = captured && allowFly && KeyBindingManager.WasPressed("toggle_fly");
        input.mouse_dx = mouseDelta.X;
        input.mouse_dy = mouseDelta.Y;
        input.mouse_sensitivity = settings.MouseSensitivity;
        input.invert_y = settings.InvertY;
        input.captured = captured;
        input.edit_mode = editFlight;
    }

    private static void DrawWaterPlane(Vector3 cameraPos, OctreeChunkStreamer? streamer)
    {
        float extent = streamer is not null
            ? MathF.Max(streamer.ChunkWorldSize * (streamer.LoadRadius * 2.2f), 160f)
            : 160f;
        var waterCenter = new Vector3(cameraPos.X, OctreeBiomeTerrainGenerator.SeaLevel, cameraPos.Z);
        Raylib.DrawPlane(waterCenter, new Vector2(extent, extent), new Color(36, 118, 174, 150));
    }

    private const double DevHudSummaryRefreshSeconds = 0.125;
    private static long _devHudSummaryLastRefresh;
    private static WeakReference<OctreeChunkStreamer>? _devHudSummaryStreamer;
    private static string _devHudLodSummary = "LOD n/a";
    private static string _devHudPipelineSummary = "Pipeline n/a";
    private static string _devHudCacheSummary = "Cache n/a";
    private static string _devHudPersistentCacheSummary = "persistent cache n/a";
    private static string _devHudPersistentCacheDetail = string.Empty;
    private static string _devHudPersistentLatencySummary = string.Empty;
    private static string _devHudPersistentProductSummary = string.Empty;
    private static long _devHudHeapMb;
    private static int _devHudGc0;
    private static int _devHudGc1;
    private static int _devHudGc2;
    private static TimeSpan _lastTotalGcPause = GC.GetTotalPauseDuration();
    private static double _devHudGcLastPauseMs;
    private static double _devHudGcPeakPauseMs;
    private static long _devHudGcPeakResetTicks = Stopwatch.GetTimestamp();
    private static long _lastAllocSampleTicks = Stopwatch.GetTimestamp();
    private static long _lastTotalAllocBytes = GC.GetTotalAllocatedBytes(precise: false);
    private static long _lastMainAllocBytes = GC.GetAllocatedBytesForCurrentThread();
    private static double _devHudAllocTotalMbPerSec;
    private static double _devHudAllocMainMbPerSec;
    private static OctreeChunkStreamer? _lastAllocStreamer;
    private static long _lastGenAllocBytes;
    private static long _lastColAllocBytes;
    private static long _lastMeshAllocBytes;
    private static long _lastFolAllocBytes;
    private static double _devHudAllocGenMbPerSec;
    private static double _devHudAllocColMbPerSec;
    private static double _devHudAllocMeshMbPerSec;
    private static double _devHudAllocFolMbPerSec;

    private static void SampleGcPauseTelemetry(OctreeChunkStreamer? streamer)
    {
        if (!ReferenceEquals(streamer, _lastAllocStreamer))
        {
            _lastAllocStreamer = streamer;
            _lastGenAllocBytes = streamer?.TotalGenerationAllocBytes ?? 0;
            _lastColAllocBytes = streamer?.TotalColumnScanAllocBytes ?? 0;
            _lastMeshAllocBytes = streamer?.TotalMeshAllocBytes ?? 0;
            _lastFolAllocBytes = streamer?.TotalFoliageAllocBytes ?? 0;
        }

        TimeSpan totalPause = GC.GetTotalPauseDuration();
        double pauseDeltaMs = Math.Max(0.0, (totalPause - _lastTotalGcPause).TotalMilliseconds);
        _lastTotalGcPause = totalPause;
        _devHudGcLastPauseMs = pauseDeltaMs;
        long nowTicks = Stopwatch.GetTimestamp();
        if (pauseDeltaMs > _devHudGcPeakPauseMs || Stopwatch.GetElapsedTime(_devHudGcPeakResetTicks, nowTicks).TotalSeconds >= 2.0)
        {
            _devHudGcPeakPauseMs = pauseDeltaMs;
            _devHudGcPeakResetTicks = nowTicks;
        }

        double allocElapsed = Stopwatch.GetElapsedTime(_lastAllocSampleTicks, nowTicks).TotalSeconds;
        if (allocElapsed >= 1.0)
        {
            long totalAlloc = GC.GetTotalAllocatedBytes(precise: false);
            long mainAlloc = GC.GetAllocatedBytesForCurrentThread();
            double scale = 1.0 / (1024.0 * 1024.0) / allocElapsed;
            _devHudAllocTotalMbPerSec = Math.Max(0L, totalAlloc - _lastTotalAllocBytes) * scale;
            _devHudAllocMainMbPerSec = Math.Max(0L, mainAlloc - _lastMainAllocBytes) * scale;

            long genAlloc = streamer?.TotalGenerationAllocBytes ?? 0;
            long colAlloc = streamer?.TotalColumnScanAllocBytes ?? 0;
            long meshAlloc = streamer?.TotalMeshAllocBytes ?? 0;
            long folAlloc = streamer?.TotalFoliageAllocBytes ?? 0;
            _devHudAllocGenMbPerSec = Math.Max(0L, genAlloc - _lastGenAllocBytes) * scale;
            _devHudAllocColMbPerSec = Math.Max(0L, colAlloc - _lastColAllocBytes) * scale;
            _devHudAllocMeshMbPerSec = Math.Max(0L, meshAlloc - _lastMeshAllocBytes) * scale;
            _devHudAllocFolMbPerSec = Math.Max(0L, folAlloc - _lastFolAllocBytes) * scale;

            _lastAllocSampleTicks = nowTicks;
            _lastTotalAllocBytes = totalAlloc;
            _lastMainAllocBytes = mainAlloc;
            _lastGenAllocBytes = genAlloc;
            _lastColAllocBytes = colAlloc;
            _lastMeshAllocBytes = meshAlloc;
            _lastFolAllocBytes = folAlloc;
        }
    }

    private static void RefreshDevHudSummaryCache(OctreeChunkStreamer? streamer)
    {
        long now = Stopwatch.GetTimestamp();
        bool sameSource;
        if (streamer is null)
        {
            sameSource = _devHudSummaryStreamer is null;
        }
        else
        {
            sameSource = _devHudSummaryStreamer is not null
                && _devHudSummaryStreamer.TryGetTarget(out var cached)
                && ReferenceEquals(cached, streamer);
        }

        if (sameSource && _devHudSummaryLastRefresh != 0
            && (now - _devHudSummaryLastRefresh) / (double)Stopwatch.Frequency < DevHudSummaryRefreshSeconds)
            return;

        _devHudSummaryLastRefresh = now;
        if (!sameSource)
            _devHudSummaryStreamer = streamer is null ? null : new WeakReference<OctreeChunkStreamer>(streamer);

        _devHudLodSummary = streamer?.LodSummary ?? "LOD n/a";
        _devHudPipelineSummary = streamer?.PipelineSummary ?? "Pipeline n/a";
        _devHudCacheSummary = streamer?.CacheSummary ?? "Cache n/a";
        _devHudPersistentCacheSummary = streamer?.PersistentCacheSummary ?? "persistent cache n/a";
        _devHudPersistentCacheDetail = streamer?.PersistentCacheDetail ?? string.Empty;
        _devHudPersistentLatencySummary = streamer?.PersistentLatencySummary ?? string.Empty;
        _devHudPersistentProductSummary = streamer?.PersistentProductSummary ?? string.Empty;
        _devHudHeapMb = GC.GetTotalMemory(false) / (1024 * 1024);
        _devHudGc0 = GC.CollectionCount(0);
        _devHudGc1 = GC.CollectionCount(1);
        _devHudGc2 = GC.CollectionCount(2);
    }

    private static void DrawDevHud(
        Camera3D camera,
        PlayerNode player,
        OctreeChunkStreamer? streamer,
        bool cursorCaptured,
        int propDraws,
        int shadowDraws,
        bool shadowReused,
        double shadowCpuMs,
        double colorCpuMs,
        double? lastAutosaveMs,
        FrameProfilerState prof,
        ShadowMapRenderer? shadowMap = null)
    {
        RefreshDevHudSummaryCache(streamer);

        // Full-width, compact multi-column debug band (adapts to resolution; no overflow/overlap).
        int screenW = Raylib.GetScreenWidth();
        int px = 8, py = 8, pw = screenW - 16;
        int colW = Math.Max(200, pw / 4);
        int tx0 = px + 10, tx1 = tx0 + colW, tx2 = tx0 + (2 * colW), tx3 = tx0 + (3 * colW);
        const int lineH = 15, small = 13;
        bool showSurface = streamer is not null && streamer.DebugRenderer != DebugRendererMode.Off;
        int ph = DevHudPanelHeight(showSurface);
        Raylib.DrawRectangle(px, py, pw, ph, new Color(14, 20, 30, 185));
        Raylib.DrawRectangleLines(px, py, pw, ph, new Color(110, 150, 190, 180));

        var cText = new Color(205, 222, 240, 255);
        var cGreen = new Color(180, 232, 195, 255);
        var cBlue = new Color(185, 220, 255, 255);
        var cPurple = new Color(210, 200, 245, 255);
        var cGrey = new Color(180, 190, 205, 255);
        var cLime = new Color(255, 232, 160, 255);

        int y = py + 8;
        int fps = Raylib.GetFPS();
        string biome = streamer?.CurrentBiome ?? "?";
        Raylib.DrawText($"LunarRay Engine | {fps} FPS | Biome: {biome}", tx0, y, 17, Color.RayWhite);
        y += 22;

        int drawnTris = streamer is not null && streamer.EnableFrustumCulling
            ? streamer.VisibleTriangleCount
            : streamer?.LoadedTriangleCount ?? 0;
        string tris = drawnTris >= 1_000_000 ? $"{drawnTris / 1_000_000.0:F2}M"
            : drawnTris >= 1_000 ? $"{drawnTris / 1_000.0:F1}k"
            : drawnTris.ToString();

        Raylib.DrawText($"Pos ({player.Position.X:F1}, {player.Position.Y:F1}, {player.Position.Z:F1})", tx0, y, small, cText);
        Raylib.DrawText($"State: {player.ModeLabel}{(player.HasLuaScript ? " [Lua]" : "")}", tx1, y, small, cText);
        Raylib.DrawText($"Cursor: {(cursorCaptured ? "Locked" : "Free")} | Debug: {(streamer?.DebugRenderer.ToString() ?? "Off")}", tx2, y, small, cGrey);
        Raylib.DrawText($"3D {streamer?.VisibleDrawCallCount ?? 0}/{propDraws}/{streamer?.VoxelEntityDrawCalls ?? 0}/{shadowDraws}{(shadowReused ? " cached" : "")}", tx3, y, small, cGreen);
        y += lineH;

        Raylib.DrawText($"Chunks {streamer?.VisibleChunkCount ?? 0} / {streamer?.ActiveChunkCount ?? 0} pub", tx0, y, small, cGreen);
        Raylib.DrawText($"Draws {streamer?.VisibleDrawCallCount ?? 0} (Atlas {streamer?.AtlasTileCount ?? 0})", tx1, y, small, cGreen);
        Raylib.DrawText($"Dist {streamer?.LoadRadius ?? 0}", tx2, y, small, cGreen);
        Raylib.DrawText($"Tris {tris}", tx3, y, small, cGreen);
        y += lineH;

        Raylib.DrawText($"Frame {prof.TotalFrameMs:F1} ms", tx0, y, small, cLime);
        Raylib.DrawText($"Phys {prof.PhysMs:F2} | LuaQ {prof.LuaQMs:F2}", tx1, y, small, cLime);
        Raylib.DrawText($"World {prof.WorldMs:F2} | Ent/IO {prof.EntIoMs:F2}", tx2, y, small, cLime);
        Raylib.DrawText($"Frust {prof.FrustumMs:F2} | Read {prof.ReadMs:F2}", tx3, y, small, cLime);
        y += lineH;

        Raylib.DrawText($"Sim {prof.SimMs:F2} | Remesh {prof.RemeshMs:F2} | Stream {prof.StreamMs:F2}", tx0, y, small, cBlue);
        Raylib.DrawText($"Prep {prof.PrepareMs:F2} | GpuUp {prof.GpuUpMs:F2} | GpuUn {prof.GpuUnMs:F2}", tx1, y, small, cBlue);
        Raylib.DrawText($"Props {prof.PropsMs:F2} | Shadow {prof.ShadowMs:F2}", tx2, y, small, cGreen);
        Raylib.DrawText($"3D {prof.ColorMs:F2} | UI/Lua {prof.UiMs:F2} | End {prof.EndDrawMs:F1}", tx3, y, small, cGreen);
        y += lineH;

        Raylib.DrawText(
            $"WorldDet Light {prof.LightMs:F2}(q{streamer?.LightEngine.DirtyCount ?? 0} lk{prof.LightLockMs:F2}) | Dem {prof.DemandMs:F2} | App {prof.ApplyMs:F2} | Disp {prof.DispatchMs:F2}(lk{prof.DispatchLockMs:F2}) | Ev {prof.EvictMs:F2} | Alloc {_devHudAllocTotalMbPerSec:F0}MB/s (mt {_devHudAllocMainMbPerSec:F0} W{prof.WorldAllocKb:F0}/F{prof.FrustAllocKb:F0}/3D{prof.ColorAllocKb:F0}/UI{prof.UiAllocKb:F0}KB | bg G{_devHudAllocGenMbPerSec:F0}/M{_devHudAllocMeshMbPerSec:F0}/C{_devHudAllocColMbPerSec:F0}/F{_devHudAllocFolMbPerSec:F0})",
            tx0, y, small, cBlue);
        y += lineH;

        var sim = streamer?.VoxelSim;
        long heapMb = _devHudHeapMb;
        int g0 = _devHudGc0, g1 = _devHudGc1, g2 = _devHudGc2;
        Raylib.DrawText($"SimQ {sim?.PendingCount ?? 0} pend / {sim?.SuspendedCount ?? 0} susp", tx0, y, small, cPurple);
        Raylib.DrawText($"Gen {streamer?.ActiveGenerationTaskCount ?? 0}/{streamer?.PendingGenerationDemandCount ?? 0}", tx1, y, small, cPurple);
        Raylib.DrawText($"Render pending {streamer?.PendingUploadCount ?? 0}", tx2, y, small, cPurple);
        Raylib.DrawText($"GC {heapMb} MB | {g0}/{g1}/{g2} | pause {_devHudGcLastPauseMs:F1}/{_devHudGcPeakPauseMs:F1}ms", tx3, y, small, cGrey);
        y += lineH;

        Raylib.DrawText(_devHudLodSummary, tx0, y, small, cPurple);
        y += lineH;
        Raylib.DrawText(_devHudPipelineSummary, tx0, y, small, cGrey);
        y += lineH;
        Raylib.DrawText(_devHudCacheSummary, tx0, y, small, cGrey);
        y += lineH;
        Raylib.DrawText(_devHudPersistentCacheSummary, tx0, y, small, cGrey);
        y += lineH;
        Raylib.DrawText(_devHudPersistentCacheDetail, tx0, y, small, cGrey);
        y += lineH;
        Raylib.DrawText(_devHudPersistentLatencySummary, tx0, y, small, cGrey);
        y += lineH;
        Raylib.DrawText(_devHudPersistentProductSummary, tx0, y, small, cGrey);
        y += lineH;

        string saveTime = lastAutosaveMs is { } ms ? $" | Autosave {ms:F1} ms" : string.Empty;
        Raylib.DrawText($"Shadow rb={shadowMap?.RebuildCount ?? 0} reuse={shadowMap?.ReuseCount ?? 0} why={shadowMap?.LastInvalidationReason ?? "-"}{saveTime}", tx0, y, small, cGreen);
        y += lineH;
        if (streamer is not null)
        {
            Raylib.DrawText(streamer.LightEngine.Probe(streamer.FocusPosition - new System.Numerics.Vector3(0f, 1f, 0f)),
                tx0, y, small, cLime);
            y += lineH;
        }

        if (showSurface)
        {
            Raylib.DrawText($"Surface {streamer!.DebugExtractionBranches} branches | {streamer.DebugExtractionClips} clips | {streamer.DebugAllocatedBytes / 1048576.0:F1} MB", tx0, y, small, new Color(255, 210, 140, 255));
        }

        int h = Raylib.GetScreenHeight();
        string footer = "WASD: Move | Space: Jump/Swim | Shift: Sprint | C/Ctrl: Crouch | V: Fly | [/]: Dist | F7/F8: LOD | F1, F10 | Alt/Tab: Cursor | `: Console";
        int barW = Math.Min(Raylib.GetScreenWidth() - 20, 1080);
        Raylib.DrawRectangle(10, h - 34, barW, 24, new Color(14, 20, 30, 175));
        Raylib.DrawText(footer, 18, h - 29, 14, new Color(220, 230, 242, 255));
    }

    /// <summary>
    /// Computed pixel height of the debug HUD panel: outer padding, header band and one line per
    /// content row (the surface row only exists while a debug renderer is active). Overlays that
    /// must sit below the panel reuse this instead of guessing a fixed offset.
    /// </summary>
    private static int DevHudPanelHeight(bool showSurface)
    {
        const int lineH = 15;
        int contentRows = 15 + (showSurface ? 1 : 0);
        return 8 + 20 + (contentRows * lineH) + 8;
    }

    // Per-chunk lifecycle diagnostic: walks chunk cells along the camera ray (including cells with
    // no resident world) so a missing chunk can be inspected without an octree hit. F4 toggles,
    // F5 cycles the focus cell, F6 locks/unlocks the focused cell for monitoring while moving.
    private static void DrawChunkLifecycleOverlay(OctreeChunkStreamer streamer, Camera3D camera)
    {
        if (Raylib.IsKeyPressed(KeyboardKey.F4))
            streamer.ChunkDiagnosticsEnabled = !streamer.ChunkDiagnosticsEnabled;
        if (!streamer.ChunkDiagnosticsEnabled)
            return;

        var chunks = streamer.ChunksAlongCameraRay(camera, 6);
        if (chunks.Count > 0)
        {
            if (Raylib.IsKeyPressed(KeyboardKey.F5))
                streamer.DiagnosticFocusIndex = (streamer.DiagnosticFocusIndex + 1) % chunks.Count;
            if (Raylib.IsKeyPressed(KeyboardKey.F6))
            {
                int focus = Math.Clamp(streamer.DiagnosticFocusIndex, 0, chunks.Count - 1);
                streamer.LockedDiagnosticChunk = streamer.LockedDiagnosticChunk == chunks[focus] ? null : chunks[focus];
            }
        }

        // Narrow strip pinned to the left edge, below the HUD, so it never covers the crosshair.
        // Each chunk is its own block, word-wrapped to the measured INNER pixel width (so nothing
        // runs past the border) with a vertical gap between blocks.
        const int x = 8;
        // Derived from the HUD's own panel height (and its 8px panel origin) so the strip starts
        // below the panel for both the 13-row and the 14-row (surface) layouts.
        const int hudPanelY = 8;
        const int hudBottomMargin = 8;
        int startY = hudPanelY
            + DevHudPanelHeight(streamer.DebugRenderer != DebugRendererMode.Off)
            + hudBottomMargin;
        const int width = 300;
        const int padding = 8;
        const int rightPad = 8;
        const int lineH = 13;
        const int fontSize = 12;
        const int blockGap = 6;
        int contentWidth = width - padding - rightPad;
        int indent = Raylib.MeasureText("  ", fontSize);
        int detailWidth = contentWidth - indent;

        var cHeader = new Color(150, 250, 190, 255);
        var cText = new Color(200, 224, 214, 255);
        var cFocus = new Color(255, 240, 150, 255);
        var cWarn = new Color(255, 180, 160, 255);

        var lines = new List<(string Text, Color Color, int GapAfter)>
        {
            ("CHUNK DIAG  F5 focus  F6 lock  F4 off", cHeader, blockGap)
        };

        if (streamer.LockedDiagnosticChunk is { } locked)
        {
            lines.Add(($"LOCKED {locked.X},{locked.Y},{locked.Z}", cFocus, 0));
            int before = lines.Count;
            foreach (var raw in streamer.DescribeChunkLifecycle(locked, camera.Position).Split('\n'))
                foreach (var w in WrapToPixels(raw.Trim(), detailWidth, fontSize))
                    lines.Add(("  " + w, cText, 0));
            if (lines.Count > before)
                lines[^1] = (lines[^1].Text, lines[^1].Color, blockGap);
        }
        else if (chunks.Count == 0)
        {
            lines.Add(("no chunk cells along ray", cWarn, 0));
        }
        else
        {
            int focus = Math.Clamp(streamer.DiagnosticFocusIndex, 0, chunks.Count - 1);
            for (int i = 0; i < chunks.Count; i++)
            {
                var c = chunks[i];
                bool f = i == focus;
                lines.Add(($"{(f ? ">" : " ")} {c.X},{c.Y},{c.Z}", f ? cFocus : cText, 0));
                var wrapped = WrapToPixels(streamer.DescribeChunkStateCompact(c).Trim(), detailWidth, fontSize).ToList();
                foreach (var w in wrapped)
                    lines.Add(("  " + w, cText, 0));
                lines[^1] = (lines[^1].Text, lines[^1].Color, blockGap);
            }
        }

        int height = (padding * 2) + lines.Sum(l => lineH + l.GapAfter);
        Raylib.DrawRectangle(x, startY, width, height, new Color(10, 26, 20, 210));
        Raylib.DrawRectangleLines(x, startY, width, height, new Color(90, 220, 160, 210));
        int ty = startY + padding;
        foreach (var (text, color, gap) in lines)
        {
            if (text.Length != 0)
                Raylib.DrawText(text, x + padding, ty, fontSize, color);
            ty += lineH + gap;
        }
    }

    /// <summary>Word-wraps to a measured pixel width so a narrow panel never overflows its border.</summary>
    private static IEnumerable<string> WrapToPixels(string text, int maxPixels, int fontSize)
    {
        if (string.IsNullOrEmpty(text))
        {
            yield return string.Empty;
            yield break;
        }
        var sb = new System.Text.StringBuilder();
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (sb.Length == 0)
            {
                sb.Append(word);
                continue;
            }
            sb.Append(' ').Append(word);
            if (Raylib.MeasureText(sb.ToString(), fontSize) > maxPixels)
            {
                sb.Length -= word.Length + 1;
                yield return sb.ToString();
                sb.Clear();
                sb.Append(word);
            }
        }
        if (sb.Length > 0)
            yield return sb.ToString();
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
            ContentPathResolver.MountVfsRoot("assets", "Assets");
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
            ContentPathResolver.MountVfsRoot("assets", "Assets");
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
        ContentPathResolver.MountDefaultContent(new Logger("VFS"));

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

    private sealed class FrameProfilerState
    {
        private const double Alpha = 0.12;
        private bool _initialized;

        public double TotalFrameMs { get; private set; }
        public double PhysMs { get; private set; }
        public double LuaQMs { get; private set; }
        public double WorldMs { get; private set; }
        public double EntIoMs { get; private set; }
        public double FrustumMs { get; private set; }
        public double PropsMs { get; private set; }
        public double ShadowMs { get; private set; }
        public double ColorMs { get; private set; }
        public double UiMs { get; private set; }
        public double EndDrawMs { get; private set; }
        public double SimMs { get; private set; }
        public double RemeshMs { get; private set; }
        public double StreamMs { get; private set; }
        public double LightMs { get; private set; }
        public double LightLockMs { get; private set; }
        public double DemandMs { get; private set; }
        public double ApplyMs { get; private set; }
        public double DispatchMs { get; private set; }
        public double DispatchLockMs { get; private set; }
        public double EvictMs { get; private set; }
        public double LightAllocKb { get; private set; }
        public double WorldAllocKb { get; private set; }
        public double FrustAllocKb { get; private set; }
        public double ColorAllocKb { get; private set; }
        public double UiAllocKb { get; private set; }
        public double PrepareMs { get; private set; }
        public double ReadMs { get; private set; }
        public double GpuUpMs { get; private set; }
        public double GpuUnMs { get; private set; }

        private static double Smooth(double prev, double sample, bool init)
            => init ? (prev + ((sample - prev) * Alpha)) : sample;

        public void SampleFrustum(double frustumMs, double frustAllocKb)
        {
            FrustumMs = Smooth(FrustumMs, frustumMs, _initialized);
            FrustAllocKb = Smooth(FrustAllocKb, frustAllocKb, _initialized);
        }

        public void SampleUpdate(
            double physMs,
            double luaQMs,
            double worldMs,
            double entIoMs,
            double propsMs,
            double shadowMs,
            double colorMs,
            double colorAllocKb,
            OctreeChunkStreamer? streamer)
        {
            PhysMs = Smooth(PhysMs, physMs, _initialized);
            LuaQMs = Smooth(LuaQMs, luaQMs, _initialized);
            WorldMs = Smooth(WorldMs, worldMs, _initialized);
            EntIoMs = Smooth(EntIoMs, entIoMs, _initialized);
            PropsMs = Smooth(PropsMs, propsMs, _initialized);
            ShadowMs = Smooth(ShadowMs, shadowMs, _initialized);
            ColorMs = Smooth(ColorMs, colorMs, _initialized);
            ColorAllocKb = Smooth(ColorAllocKb, colorAllocKb, _initialized);
            if (streamer is not null)
            {
                SimMs = Smooth(SimMs, streamer.LastSimTickMs, _initialized);
                RemeshMs = Smooth(RemeshMs, streamer.LastRemeshDispatchMs, _initialized);
                StreamMs = Smooth(StreamMs, streamer.LastStreamEnqueueMs, _initialized);
                LightMs = Smooth(LightMs, streamer.LastLightProcessMs, _initialized);
                LightLockMs = Smooth(LightLockMs, streamer.LastLightLockWaitMs, _initialized);
                DemandMs = Smooth(DemandMs, streamer.LastDemandRefreshMs, _initialized);
                ApplyMs = Smooth(ApplyMs, streamer.LastApplyCompletionsMs, _initialized);
                DispatchMs = Smooth(DispatchMs, streamer.LastDispatchMs, _initialized);
                DispatchLockMs = Smooth(DispatchLockMs, streamer.LastDispatchLockWaitMs, _initialized);
                EvictMs = Smooth(EvictMs, streamer.LastEvictMs, _initialized);
                LightAllocKb = Smooth(LightAllocKb, streamer.LastLightAllocBytes / 1024.0, _initialized);
                WorldAllocKb = Smooth(WorldAllocKb, streamer.LastWorldUpdateAllocBytes / 1024.0, _initialized);
                PrepareMs = Smooth(PrepareMs, streamer.LastPrepareMs, _initialized);
                ReadMs = Smooth(ReadMs, streamer.LastReadChunksMs, _initialized);
                GpuUpMs = Smooth(GpuUpMs, streamer.LastGpuUploadMs, _initialized);
                GpuUnMs = Smooth(GpuUnMs, streamer.LastGpuUnloadMs, _initialized);
            }
        }

        public void SamplePresent(double uiMs, double uiAllocKb, double endDrawMs, double totalFrameMs)
        {
            UiMs = Smooth(UiMs, uiMs, _initialized);
            UiAllocKb = Smooth(UiAllocKb, uiAllocKb, _initialized);
            EndDrawMs = Smooth(EndDrawMs, endDrawMs, _initialized);
            TotalFrameMs = Smooth(TotalFrameMs, totalFrameMs, _initialized);
            _initialized = true;
        }
    }

    private enum GameLifecycleState
    {
        Menu = 0,
        Loading = 1,
        Playing = 2,
        Paused = 3,
    }

    private sealed record WorldLoadRequest(string WorldId, int Seed, bool NewWorld);

    private sealed record RemoteConnectRequest(string Host, int Port, string PlayerName, string Key);

    private sealed class WorldSession : IDisposable
    {
        public WorldPersistenceService Persistence { get; }
        public Node SceneRoot { get; }
        public OctreeChunkStreamer? Streamer { get; }
        public PlayerNode Player { get; }
        public Camera3D Camera { get; set; }
        public BrushRegistry BrushRegistry { get; }
        public AccessManager AccessManager { get; }
        public EntityManager EntityManager { get; }
        public AtmosphereManager Atmosphere { get; }
        public PointLightManager PointLights { get; }
        public SkyDomeRenderer SkyDome { get; }
        public ShadowMapRenderer ShadowMap { get; }
        public IONetworkManager IoNetwork { get; }
        public WireOverlayRenderer WireOverlay { get; }
        public BuildPreviewRenderer BuildPreview { get; }
        public EntityEffectRenderer EntityEffects { get; }
        public WorldEditLuaBindings? EditBindings { get; set; }
        public BiomePropManager BiomeProps { get; }
        public SandboxManager SandboxManager { get; }
        public PlayerDataStore PlayerDataStore { get; }
        public LiteNetTransport? ClientTransport { get; }
        public MultiplayerClientSession? ClientSession { get; }
        public RemotePlayerRenderer? RemotePlayers { get; }
        public bool IsRemoteClient => ClientSession is not null;

        private WorldSession(
            WorldPersistenceService persistence,
            Node sceneRoot,
            OctreeChunkStreamer? streamer,
            PlayerNode player,
            Camera3D camera,
            BrushRegistry brushRegistry,
            AccessManager accessManager,
            EntityManager entityManager,
            AtmosphereManager atmosphere,
            PointLightManager pointLights,
            SkyDomeRenderer skyDome,
            ShadowMapRenderer shadowMap,
            IONetworkManager ioNetwork,
            WireOverlayRenderer wireOverlay,
            BuildPreviewRenderer buildPreview,
            EntityEffectRenderer entityEffects,
            BiomePropManager biomeProps,
            SandboxManager sandboxManager,
            PlayerDataStore playerDataStore,
            LiteNetTransport? clientTransport,
            MultiplayerClientSession? clientSession,
            RemotePlayerRenderer? remotePlayers)
        {
            Persistence = persistence;
            SceneRoot = sceneRoot;
            Streamer = streamer;
            Player = player;
            Camera = camera;
            BrushRegistry = brushRegistry;
            AccessManager = accessManager;
            EntityManager = entityManager;
            Atmosphere = atmosphere;
            PointLights = pointLights;
            SkyDome = skyDome;
            ShadowMap = shadowMap;
            IoNetwork = ioNetwork;
            WireOverlay = wireOverlay;
            BuildPreview = buildPreview;
            EntityEffects = entityEffects;
            BiomeProps = biomeProps;
            SandboxManager = sandboxManager;
            PlayerDataStore = playerDataStore;
            ClientTransport = clientTransport;
            ClientSession = clientSession;
            RemotePlayers = remotePlayers;
        }

        public static WorldSession? Create(
            WorldLoadRequest request,
            string resolvedDataDir,
            EngineSettings engineSettings,
            GameBootConfig bootConfig,
            GameScenePreset scenePreset,
            bool enableScaffold,
            LuaState lua,
            AudioManager audioManager,
            Func<float> editReachProvider,
            Func<int> defaultEditDepthProvider,
            out bool ok,
            out string? error,
            WorldJoinResponse? remoteJoin = null,
            LiteNetTransport? remoteTransport = null,
            MultiplayerClientSession? remoteClient = null)
        {
            ok = true;
            error = null;
            bool isRemote = remoteJoin is not null && remoteClient is not null;

            var persistence = new WorldPersistenceService(
                resolvedDataDir,
                request.WorldId,
                engineSettings.InitialDataPrefix);
            persistence.OfflineCatchupMaxSeconds = engineSettings.OfflineCatchupMaxSeconds;
            persistence.PersistentCacheEnabled = !isRemote && engineSettings.TerrainPersistentCacheMegabytes > 0;
            persistence.PersistentCacheBudgetBytes = (long)engineSettings.TerrainPersistentCacheMegabytes * 1024 * 1024;
            persistence.EnsureInitialDataOnFirstBoot();
            persistence.LoadGameKeys(GameKeys.Default);
            Container.Register(persistence);

            var baseOptions = bootConfig.ToWorldStartupOptions(engineSettings, enableScaffold);
            baseOptions = new WorldStartupOptions
            {
                Biomes = remoteJoin?.Biomes is { Count: > 0 } ? remoteJoin.Biomes.ToArray() : baseOptions.Biomes,
                BiomeSeed = remoteJoin?.Seed ?? request.Seed,
                BiomeRegionSize = remoteJoin?.BiomeRegionSize ?? baseOptions.BiomeRegionSize,
                WorldHeight = remoteJoin?.WorldHeight ?? baseOptions.WorldHeight,
                SeaLevel = remoteJoin?.SeaLevel ?? baseOptions.SeaLevel,
                ChunkDepth = remoteJoin?.ChunkDepth ?? baseOptions.ChunkDepth,
                ChunkResolution = baseOptions.ChunkResolution,
                CellSize = baseOptions.CellSize,
                LoadRadius = baseOptions.LoadRadius,
                MinStreamChunkY = baseOptions.MinStreamChunkY,
                MaxStreamChunkY = baseOptions.MaxStreamChunkY,
                TerrainQuantizationLevel = baseOptions.TerrainQuantizationLevel,
                UseOrganicBiomeBlending = remoteJoin?.OrganicBiomeBlending ?? baseOptions.UseOrganicBiomeBlending,
                EnableMultiChunkStreaming = baseOptions.EnableMultiChunkStreaming,
                EnableBiomeGenerationScaffold = baseOptions.EnableBiomeGenerationScaffold,
            };

            var worldOptions = (request.NewWorld || isRemote)
                ? baseOptions
                : persistence.ApplySavedWorldMetadata(baseOptions);

            IWorldRuntimeFactory worldFactory = new DefaultWorldRuntimeFactory();
            var worldRuntime = worldFactory.Create(lua, worldOptions);
            var sceneTree = GameSceneTree.Create(worldRuntime, scenePreset);
            var root = sceneTree.Root;
            var streamerNode = root.GetNode($"{GameScenePaths.Terrain}/WorldRuntime") as OctreeChunkStreamer;
            streamerNode?.ApplyEngineSettings(engineSettings);

            var player = sceneTree.Player01 ?? new PlayerNode("Player01");
            // A remote client predicts with the server's authoritative controller path; JoinAsync
            // already verified that this local VFS hashes to the server's controller content.
            string playerScriptPath = remoteJoin?.ControllerPath is { Length: > 0 } serverControllerPath
                ? serverControllerPath
                : bootConfig.PlayerScript;
            if (remoteJoin is not null)
            {
                player.Position = new Vector3(remoteJoin.InitX ?? remoteJoin.SpawnX, remoteJoin.InitY ?? remoteJoin.SpawnY, remoteJoin.InitZ ?? remoteJoin.SpawnZ);
                player.Yaw = remoteJoin.InitYaw ?? remoteJoin.Yaw;
                player.Pitch = remoteJoin.InitPitch ?? remoteJoin.Pitch;
                player.BindWorld(streamerNode, lua, remoteJoin.MovementTuning!.ApplyTo(engineSettings), playerScriptPath,
                    controllerSource: remoteClient!.VerifiedControllerSource, loadController: !remoteJoin.NativeFallback);
                player.Position = new Vector3(remoteJoin.SpawnX, remoteJoin.SpawnY, remoteJoin.SpawnZ);
                player.Yaw = remoteJoin.Yaw;
                player.Pitch = remoteJoin.Pitch;
            }
            else
            {
                float spawnX = bootConfig.SpawnX;
                float spawnZ = bootConfig.SpawnZ;
                player.Position = new Vector3(spawnX, streamerNode?.SampleTerrainHeightAt(spawnX, spawnZ) ?? (bootConfig.SeaLevel + 6f), spawnZ);
                player.Yaw = -0.65f;
                player.Pitch = -0.14f;
                player.BindWorld(streamerNode, lua, engineSettings, playerScriptPath);
                player.SnapToGround();
            }
            if (streamerNode is not null)
                streamerNode.FocusPosition = player.Position;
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
                Projection = CameraProjection.Perspective,
            };

            var contentRegistry = streamerNode?.ContentRegistry ?? new WorldContentRegistry();
            var brushRegistry = BrushRegistry.FromSettings(engineSettings, contentRegistry);
            brushRegistry.BindLua(lua);
            var accessManager = new AccessManager();
            var entityManager = new EntityManager(contentRegistry, accessManager, sceneTree.Objects, lua, brushRegistry, streamerNode);
            ModelAssetCache.Shared.WarmupPrefabAnimationBanks(contentRegistry);
            remoteClient?.BindEntities(entityManager);
            if (streamerNode is not null) remoteClient?.BindTerrain(streamerNode);
            var atmosphere = new AtmosphereManager(engineSettings);
            var pointLights = new PointLightManager();
            var skyDome = new SkyDomeRenderer();
            var shadowMap = new ShadowMapRenderer();
            pointLights.AttachEntityManager(entityManager);
            var ioNetwork = new IONetworkManager(entityManager, accessManager, lua, engineSettings.LogicTickHz);
            var wireOverlay = new WireOverlayRenderer(ioNetwork, entityManager);
            var buildPreview = new BuildPreviewRenderer(entityManager);
            var entityEffects = new EntityEffectRenderer();
            var biomeProps = new BiomePropManager(streamerNode, contentRegistry, brushRegistry, entityManager, engineSettings);
            var sandboxManager = new SandboxManager(entityManager, ioNetwork);
            var playerDataStore = new PlayerDataStore();
            entityManager.Ai.AttachWorldContext(GameKeys.Default, playerDataStore);

            var remotePlayers = remoteClient is not null ? new RemotePlayerRenderer() : null;

            var session = new WorldSession(
                persistence, root, streamerNode, player, camera,
                brushRegistry, accessManager, entityManager, atmosphere,
                pointLights, skyDome, shadowMap, ioNetwork, wireOverlay,
                buildPreview, entityEffects, biomeProps, sandboxManager, playerDataStore,
                remoteTransport, remoteClient, remotePlayers);

            sceneTree.PlayerManager.SetRenderCameraProvider(() => session.Camera);
            player.BindEntityManager(entityManager);
            entityManager.BindLua(lua, streamerNode, () => session.Camera);
            accessManager.BindLua(lua, entityManager);
            atmosphere.BindLua(lua);
            pointLights.BindLua(lua);
            lua.RegisterFunction("Lighting.SetStaticLight", new Action<double, double, double, int>((x, y, z, level) =>
                streamerNode?.LightEngine.SetStaticLight(new Vector3((float)x, (float)y, (float)z), level)));
            lua.RegisterFunction("Lighting.ClearStaticLight", new Action<double, double, double>((x, y, z) =>
                streamerNode?.LightEngine.ClearStaticLight(new Vector3((float)x, (float)y, (float)z))));
            ioNetwork.BindLua(lua, wireOverlay);
            buildPreview.BindLua(lua);
            biomeProps.BindLua(lua);
            sandboxManager.BindLua(lua);
            playerDataStore.BindLua(lua);

            var editBindings = new WorldEditLuaBindings(
                () => streamerNode,
                () => isRemote,
                editReachProvider,
                defaultEditDepthProvider);
            editBindings.BindLua(lua);
            session.EditBindings = editBindings;

            Container.Register(brushRegistry);
            Container.Register(accessManager);
            Container.Register(entityManager);
            Container.Register(atmosphere);
            Container.Register(pointLights);
            Container.Register(ioNetwork);
            Container.Register(wireOverlay);
            Container.Register(buildPreview);
            Container.Register(biomeProps);
            Container.Register(sandboxManager);
            Container.Register(playerDataStore);

            persistence.BindRuntime(isRemote ? null : streamerNode, entityManager, ioNetwork, sandboxManager, player, GameKeys.Default, lua, wireOverlay, worldOptions, playerDataStore, atmosphere, pointLights, biomeProps);
            persistence.BindLua(lua, allowMutations: !isRemote);

            if (isRemote)
            {
                // Remote worlds are authoritative on the server; do not load or overwrite local chunks/world files.
                if (streamerNode is not null)
                {
                    streamerNode.ChunkPersistenceLoader = null;
                    streamerNode.ChunkPersistenceSaver = null;
                }
            }
            else if (request.NewWorld)
            {
                persistence.NewGame(request.WorldId, out var newErr);
                if (!string.IsNullOrWhiteSpace(newErr))
                {
                    ok = false;
                    error = newErr;
                    session.Dispose();
                    return null;
                }
            }
            else if (File.Exists(persistence.GetWorldMetadataPath()))
            {
                if (!persistence.LoadWorld(persistence.WorldId, out var loadErr, reloadChunks: false))
                {
                    ok = false;
                    error = loadErr;
                    session.Dispose();
                    return null;
                }
                var restoredEye = player.GetVisualEyePosition();
                var cam = session.Camera;
                cam.Position = restoredEye;
                cam.Target = restoredEye + player.GetLookDirection();
                session.Camera = cam;
                if (streamerNode is not null)
                    streamerNode.FocusPosition = player.Position;
            }
            else if (!isRemote && persistence.PersistentCacheEnabled)
            {
                streamerNode?.OpenPersistentProductStore(Path.Combine(persistence.ActiveWorldDirectory, "cache.bin"),
                    persistence.PersistentCacheBudgetBytes, true);
            }

            return session;
        }

        public void ApplySettings(EngineSettings settings)
        {
            Streamer?.ApplyEngineSettings(settings);
            Atmosphere.ApplySettings(settings);
            BiomeProps.Enabled = settings.PropsEnabled;
            BiomeProps.RenderDistance = settings.PropDistance;
            var cam = Camera;
            cam.FovY = settings.FieldOfView;
            Camera = cam;
        }

        public void Dispose()
        {
            EditBindings?.Disable();
            RemotePlayers?.Clear();
            ClientSession?.Dispose();
            ClientTransport?.Dispose();
            WireOverlay.Clear();
            WireOverlay.Dispose();
            BuildPreview.Clear();
            EntityEffects.Dispose();
            PointLights.Clear();
            BiomeProps.Dispose();
            ShadowMap.Dispose();
            SkyDome.Dispose();
            SandboxManager.Dispose();
            IoNetwork.Dispose();
            Streamer?.ClosePersistentProductStore();
            EntityManager.ClearAll();
            PlayerDataStore.ClearAll();
            AccessManager.ClearPolicy();
            Streamer?.StopStreaming();
            Streamer?.UnloadAllGpuResources();
        }
    }
}
