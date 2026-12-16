/**
 * Copyright (C) 2026 Theros <https://github.com/therosin>
 *
 * This file is part of LunarRay.
 *
 * LunarRay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 */
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using LunarRay.Assets;
using LunarRay.Core.Access;
using LunarRay.Core.Entities;
using LunarRay.Core.IO;
using LunarRay.Core.Persistence;
using LunarRay.Core.Sandbox;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.FileSystem;
using LunarRay.Lua;
using MoonSharp.Interpreter;
using LunarRay.Core.Renderer;

namespace LunarRay.Core.Networking;

public sealed record AuthChallengeRequest(string PublicKey);

public sealed record AuthChallengeResponse(string NonceBase64);

/// <summary>Authoritative controller settings applied before initializing client prediction.</summary>
public sealed record MovementTuning(
    float WalkSpeed, float SprintMultiplier, float GroundAccel, float GroundFriction,
    float AirAccel, float AirWishRatio, float BhopMaxSpeed, float BhopForwardGain,
    float FlySpeed, float JumpHeight, float Gravity, float StepHeight)
{
    public static MovementTuning FromSettings(EngineSettings s) => new(
        s.WalkSpeed, s.SprintMultiplier, s.GroundAccel, s.GroundFriction,
        s.AirAccel, s.AirWishRatio, s.BhopMaxSpeed, s.BhopForwardGain,
        s.FlySpeed, s.JumpHeight, s.Gravity, s.StepHeight);

    public bool IsValid =>
        float.IsFinite(WalkSpeed) && float.IsFinite(SprintMultiplier) &&
        float.IsFinite(GroundAccel) && float.IsFinite(GroundFriction) &&
        float.IsFinite(AirAccel) && float.IsFinite(AirWishRatio) &&
        float.IsFinite(BhopMaxSpeed) && float.IsFinite(BhopForwardGain) &&
        float.IsFinite(FlySpeed) && float.IsFinite(JumpHeight) &&
        float.IsFinite(Gravity) && float.IsFinite(StepHeight) &&
        WalkSpeed > 0 && SprintMultiplier > 0 && GroundAccel >= 0 && GroundFriction >= 0 &&
        AirAccel >= 0 && AirWishRatio >= 0 && BhopMaxSpeed >= 0 && BhopForwardGain >= 0 &&
        FlySpeed > 0 && JumpHeight > 0 && Gravity > 0 && StepHeight >= 0;

    public EngineSettings ApplyTo(EngineSettings s) => s with
    {
        WalkSpeed = WalkSpeed, SprintMultiplier = SprintMultiplier,
        GroundAccel = GroundAccel, GroundFriction = GroundFriction,
        AirAccel = AirAccel, AirWishRatio = AirWishRatio,
        BhopMaxSpeed = BhopMaxSpeed, BhopForwardGain = BhopForwardGain,
        FlySpeed = FlySpeed, JumpHeight = JumpHeight, Gravity = Gravity, StepHeight = StepHeight,
    };
}

// ProtocolVersion defaults to the legacy version when the field is absent from JSON. That lets a
// newer peer detect an older peer instead of silently accepting an incompatible movement codec.
public sealed record WorldJoinRequest(
    string? PlayerName,
    string? PublicKey = null,
    string? Signature = null,
    int ProtocolVersion = 1);

public sealed record WorldJoinResponse(
    long PeerId,
    uint NetId,
    string ActorId,
    string WorldId,
    int Seed,
    int WorldHeight,
    float SeaLevel,
    int ChunkDepth,
    int BiomeRegionSize,
    bool OrganicBiomeBlending,
    float SpawnX,
    float SpawnY,
    float SpawnZ,
    float Yaw,
    float Pitch,
    int MovementTickHz,
    bool AllowClientFlight,
    IReadOnlyList<string>? Biomes = null,
    int ProtocolVersion = 1,
    string? ControllerPath = null,
    string? ControllerHash = null,
    MovementTuning? MovementTuning = null,
    bool NativeFallback = false,
    float? InitX = null, float? InitY = null, float? InitZ = null,
    float? InitYaw = null, float? InitPitch = null);

public sealed record PlayerInputCommand(
    uint Sequence,
    float MoveForward,
    float MoveRight,
    float Yaw,
    float Pitch,
    bool Jump,
    bool Sprint,
    bool Crouch,
    // Advisory client frame time. Authority never uses it; the server steps at its fixed movement rate.
    float Dt,
    bool JumpPressed = false,
    bool FlyTogglePressed = false,
    // Original command sequence IDs for one-shot edges. They are repeated in later commands until
    // the server acknowledges receipt, so a lost Sequenced input packet does not swallow an edge.
    uint[]? JumpEdgeIds = null,
    uint[]? FlyToggleEdgeIds = null,
    float MouseDx = 0f,
    float MouseDy = 0f,
    float MouseSensitivity = 0.0024f,
    bool InvertY = false,
    bool Captured = false)
{
    // Client-only acknowledgement side channel; never serialized to the server.
    [JsonIgnore] public uint[]? AcknowledgedJumpEdgeIds { get; set; }
    [JsonIgnore] public uint[]? AcknowledgedFlyEdgeIds { get; set; }
}

public sealed record MovementEdgeAck(uint[] JumpEdgeIds, uint[] FlyToggleEdgeIds);

public sealed record PlayerJoinedNotice(long PeerId, uint NetId, string ActorId, string DisplayName);

public sealed record PlayerLeftNotice(long PeerId, uint NetId, string ActorId);

public readonly record struct QueuedPlayerInput(PlayerInputCommand Command, double ReceivedAtSec);

public readonly record struct QueuedMovementEdge(uint Id, bool IsJump, uint DueSequence);

public sealed class ServerPlayerSession
{
    private PlayerInputCommand? _latestInput;
    private PlayerInputCommand? _stepInput;

    public required long PeerId { get; init; }
    public required uint NetId { get; init; }
    public required string PlayerId { get; init; }
    public required string ActorId { get; init; }
    public required string DisplayName { get; init; }
    public required PlayerNode Node { get; init; }
    public required string ControllerPath { get; init; }
    public required string ControllerHash { get; init; }
    public bool NativeFallback { get; init; }
    public Vector3 InitPosition { get; init; }
    public float InitYaw { get; init; }
    public float InitPitch { get; init; }
    public uint LastAckedSequence { get; set; }

    /// <summary>
    /// While a fixed step is running, hooks read the command selected for that step rather than the
    /// newest command that happened to arrive. Outside a step this is the newest received command.
    /// </summary>
    public PlayerInputCommand? LatestInput
    {
        get => _stepInput ?? _latestInput;
        set => _latestInput = value;
    }

    public PlayerInputCommand? ReceivedLatestInput => _latestInput;
    public PlayerInputCommand? StepInput => _stepInput;
    public bool IsStepping { get; private set; }
    internal void BeginStep(PlayerInputCommand? input) { _stepInput = input; IsStepping = true; }
    internal void EndStep() { _stepInput = null; IsStepping = false; }

    public Queue<QueuedPlayerInput> InputQueue { get; } = new();
    public uint LastProcessedSequence { get; set; }
    public int DroppedInputCount { get; set; }

    // One-shot edges are accepted on receipt and applied one per fixed step, so a later input
    // command being dropped/expired cannot also discard the edge it redundantly carried.
    public List<QueuedMovementEdge> PendingEdges { get; } = new();
    public SortedSet<uint> SeenJumpEdgeIds { get; } = new();
    public SortedSet<uint> SeenFlyEdgeIds { get; } = new();

    // Legacy script/runtime compatibility: input edges no longer use these shared flags.
    public bool PendingJump { get; set; }
    public bool PendingFlyToggle { get; set; }

    public float TimeSinceLastInputSec { get; set; }
    public double LastInputReceivedAtSec { get; set; }
    public SyncEntityState? LastSyncedState { get; set; }
    public bool IsClientReady { get; set; }
    public float PendingReadyElapsedSec { get; set; }
}

/// <summary>
/// Shared headless authoritative world host powering both LunarRay.Server and singleplayer/listen hosts.
/// Owns chunk streaming, physics collisions, entity/IO/sandbox ticks, player sessions, and binary sync.
/// </summary>
public sealed partial class ServerWorldHost : IDisposable
{
    public const string SessionChannelName = "LunarRay:Session";
    public const string PlayerSyncStreamName = "players";
    public const string OwnerPlayerSyncStreamName = "player_owner";
    public const float FullSyncIntervalSec = 1.0f;
    private const float StaleInputTimeoutSec = 0.35f;
    private const double AuthChallengeTtlSeconds = 30.0;
    public float ClientReadyTimeoutSec { get; set; } = 45.0f;

    private sealed record PendingAuthChallenge(byte[] Nonce, string PublicKeyBase64, DateTime IssuedUtc);

    private static readonly Logger _logger = new("ServerWorld");
    private static readonly Logger _persistenceLogger = new("Persistence");
    private static readonly Logger _networkLogger = new("Network");
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    // PlayerInputCommand parsing only. Bounds edge-id arrays while reading so an oversized
    // command is rejected before the ignored tail is ever materialized (see HandleInputNotification).
    private static readonly JsonSerializerOptions InputJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new BoundedEdgeIdArrayConverter() },
    };

    private sealed class BoundedEdgeIdArrayConverter : JsonConverter<uint[]?>
    {
        public override uint[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null)
                return null;
            if (reader.TokenType != JsonTokenType.StartArray)
                throw new JsonException("Movement edge ids must be an array.");

            var ids = new List<uint>(MaxEdgeIdsPerInput);
            while (true)
            {
                if (!reader.Read())
                    throw new JsonException("Truncated movement edge id array.");
                if (reader.TokenType == JsonTokenType.EndArray)
                    break;
                if (ids.Count >= MaxEdgeIdsPerInput)
                    throw new JsonException(
                        $"Movement edge id array exceeds the {MaxEdgeIdsPerInput}-entry limit.");
                ids.Add(reader.GetUInt32());
            }
            return ids.ToArray();
        }

        public override void Write(Utf8JsonWriter writer, uint[]? value, JsonSerializerOptions options)
        {
            if (value is null)
            {
                writer.WriteNullValue();
                return;
            }
            writer.WriteStartArray();
            foreach (uint id in value)
                writer.WriteNumberValue(id);
            writer.WriteEndArray();
        }
    }

    private readonly INetTransport _transport;
    private readonly NetScope _sessionScope;
    private readonly BinarySyncScope _syncScope;
    private readonly EngineSettings _settings;
    private readonly GameBootConfig _bootConfig;
    private readonly IPlayerIdentityProvider _identityProvider;
    private readonly Dictionary<long, ServerPlayerSession> _players = new();
    private readonly Dictionary<long, PendingAuthChallenge> _pendingChallenges = new();
    private uint _nextNetId = 100;
    private float _fullSyncTimer;
    private float _autosaveTimer;
    private float _movementAccumulator;
    private double _worldElapsedSec;
    private uint _movementStepIndex;
    private bool _disposed;
    private const int MaxQueuedInputs = 64;
    private const int MaxMovementStepsPerTick = 64;
    // Edge reliability bounds. Acks are reliable-ordered; these caps bound memory under abusive or
    // unbounded retransmission. A very late duplicate outside the seen window could re-apply, and
    // an edge arriving while the pending queue is full is not acknowledged and must be retried.
    private const int MaxPendingEdges = 256;
    private const int MaxSeenEdgeIds = 4096;
    private const int MaxEdgeIdsPerInput = 64;
    // A legitimate input command (64+64 edge ids, every scalar field) serializes to well under
    // 2 KB; this generous cap rejects bloated payloads before deserialization allocates anything
    // proportional to them. The transport envelope already caps payloads at 256 KB.
    private const int MaxPlayerInputJsonChars = 8192;
    private readonly WorldManagerNode? _worldManager;

    public LuaState Lua { get; }
    public NetExposeRuntime NetRuntime { get; }
    public WorldPersistenceService Persistence { get; }
    public Node SceneRoot { get; }
    public PlayersNode PlayersRoot { get; }
    public OctreeChunkStreamer? Streamer { get; }
    public BrushRegistry BrushRegistry { get; }
    public AccessManager AccessManager { get; }
    public EntityManager EntityManager { get; }
    public AtmosphereManager Atmosphere { get; }
    public IONetworkManager IoNetwork { get; }
    public SandboxManager SandboxManager { get; }
    public PlayerDataStore PlayerDataStore { get; }
    public ConditionObserverHost ConditionHost { get; }
    public WorldStartupOptions WorldOptions { get; }

    public IReadOnlyDictionary<long, ServerPlayerSession> Players => _players;

    /// <summary>Fixed movement step shared by server authority and client prediction.</summary>
    public float MovementStepDt => 1f / Math.Clamp(_settings.MovementTickHz, 20, 240);

    private ServerWorldHost(
        INetTransport transport,
        EngineSettings settings,
        GameBootConfig bootConfig,
        LuaState lua,
        NetExposeRuntime netRuntime,
        WorldPersistenceService persistence,
        Node sceneRoot,
        PlayersNode playersRoot,
        OctreeChunkStreamer? streamer,
        BrushRegistry brushRegistry,
        AccessManager accessManager,
        EntityManager entityManager,
        AtmosphereManager atmosphere,
        IONetworkManager ioNetwork,
        SandboxManager sandboxManager,
        PlayerDataStore playerDataStore,
        ConditionObserverHost conditionHost,
        WorldStartupOptions worldOptions,
        IPlayerIdentityProvider? identityProvider)
    {
        _transport = transport;
        _settings = settings;
        _bootConfig = bootConfig;
        _identityProvider = identityProvider ?? new KeypairIdentityProvider();
        Lua = lua;
        NetRuntime = netRuntime;
        Persistence = persistence;
        SceneRoot = sceneRoot;
        _worldManager = sceneRoot.FindChild("WorldManager", recursive: false) as WorldManagerNode;
        PlayersRoot = playersRoot;
        Streamer = streamer;
        BrushRegistry = brushRegistry;
        AccessManager = accessManager;
        EntityManager = entityManager;
        Atmosphere = atmosphere;
        IoNetwork = ioNetwork;
        SandboxManager = sandboxManager;
        PlayerDataStore = playerDataStore;
        ConditionHost = conditionHost;
        WorldOptions = worldOptions;

        _sessionScope = NetRuntime.ChannelBus.OpenScope();
        _syncScope = NetRuntime.SyncStream.OpenScope();

        var sessionCh = _sessionScope.Channel(SessionChannelName, "server_session");
        sessionCh.HandleJson("auth_challenge", HandleAuthChallenge);
        sessionCh.HandleJson("join", HandleJoinRequest);
        sessionCh.OnJson("client_ready", HandleClientReady);
        sessionCh.OnJson("input", HandleInputNotification);
        sessionCh.HandleJson("interact", HandleInteractRequest);
        sessionCh.HandleJson("terrain_edit", HandleTerrainEdit);

        _transport.IncomingPeerFilter = IsIncomingMessageAllowed;
        _transport.OnPeerDisconnected += HandlePeerDisconnected;
        BindServerLua();
    }

    private bool IsIncomingMessageAllowed(long senderPeerId, string channel, string eventName)
    {
        if (_players.ContainsKey(senderPeerId))
            return true;

        return string.Equals(channel, SessionChannelName, StringComparison.Ordinal)
            && (string.Equals(eventName, "auth_challenge", StringComparison.Ordinal)
                || string.Equals(eventName, "join", StringComparison.Ordinal));
    }

    public static ServerWorldHost Create(
        INetTransport transport,
        EngineSettings settings,
        string dataDir,
        string? worldId = null,
        int? seedOverride = null,
        bool newWorld = false,
        bool isDedicated = true,
        bool enableScaffold = true,
        string? serverScriptOverride = null,
        IPlayerIdentityProvider? identityProvider = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        if (!transport.IsServer)
            throw new InvalidOperationException("ServerWorldHost requires a transport running in server mode.");
        ArgumentNullException.ThrowIfNull(settings);

        LuaMainThread.MarkMainThread();
        TaskManager.Start(targetFps: settings.TaskTargetFps, backgroundWorkers: settings.TaskBackgroundWorkers);
        var lua = new LuaState(executionSide: LuaExecutionSide.Server);
        try
        {
            LuaFSBinder.BindLua(lua);
            var gameKeys = new GameKeyRegistry();
            gameKeys.BindLua(lua);
            TaskManager.BindLua(lua);
            var bootConfig = GameBootConfig.LoadAndRun(lua, settings);

            string resolvedWorldId = string.IsNullOrWhiteSpace(worldId) ? bootConfig.WorldId : worldId.Trim();
            int resolvedSeed = seedOverride ?? bootConfig.WorldSeed;

            var persistence = new WorldPersistenceService(
                dataDir,
                resolvedWorldId,
                settings.InitialDataPrefix);
            persistence.OfflineCatchupMaxSeconds = settings.OfflineCatchupMaxSeconds;
            persistence.ScopeGameKeysToWorld = true;
            persistence.EnsureInitialDataOnFirstBoot();
            if (!newWorld) persistence.ImportLegacyGameKeys();
            persistence.LoadGameKeys(gameKeys);

            var baseOpts = bootConfig.ToWorldStartupOptions(settings, enableScaffold);
            baseOpts = new WorldStartupOptions
            {
                Biomes = baseOpts.Biomes,
                BiomeSeed = resolvedSeed,
                BiomeRegionSize = baseOpts.BiomeRegionSize,
                WorldHeight = baseOpts.WorldHeight,
                SeaLevel = baseOpts.SeaLevel,
                ChunkDepth = baseOpts.ChunkDepth,
                ChunkResolution = baseOpts.ChunkResolution,
                CellSize = baseOpts.CellSize,
                LoadRadius = baseOpts.LoadRadius,
                MinStreamChunkY = baseOpts.MinStreamChunkY,
                MaxStreamChunkY = baseOpts.MaxStreamChunkY,
                TerrainQuantizationLevel = baseOpts.TerrainQuantizationLevel,
                UseOrganicBiomeBlending = baseOpts.UseOrganicBiomeBlending,
                EnableMultiChunkStreaming = baseOpts.EnableMultiChunkStreaming,
                EnableBiomeGenerationScaffold = baseOpts.EnableBiomeGenerationScaffold,
            };

            var worldOptions = newWorld ? baseOpts : persistence.ApplySavedWorldMetadata(baseOpts);

            IWorldRuntimeFactory factory = new DefaultWorldRuntimeFactory();
            var worldRuntime = factory.Create(lua, worldOptions);
            var sceneTree = GameSceneTree.Create(worldRuntime, GameScenePreset.HeadlessServer);
            var streamer = sceneTree.Root.GetNode($"{GameScenePaths.Terrain}/WorldRuntime") as OctreeChunkStreamer;
            if (streamer is not null)
            {
                streamer.ApplyEngineSettings(settings);
                streamer.AllowEmptyFocusIdle = isDedicated;
            }

            var contentRegistry = streamer?.ContentRegistry ?? new WorldContentRegistry();
            var brushRegistry = BrushRegistry.FromSettings(settings, contentRegistry);
            var accessManager = new AccessManager();
            var entityManager = new EntityManager(contentRegistry, accessManager, sceneTree.Objects, lua, brushRegistry, streamer);
            var atmosphere = new AtmosphereManager(settings);
            var ioNetwork = new IONetworkManager(entityManager, accessManager, lua, settings.LogicTickHz);
            var sandboxManager = new SandboxManager(entityManager, ioNetwork);
            var playerDataStore = new PlayerDataStore();
            entityManager.Ai.AttachWorldContext(gameKeys, playerDataStore);
            var conditionHost = new ConditionObserverHost(defaultIntervalMs: 250);
            var netRuntime = new NetExposeRuntime(transport, isDedicated, msg => _logger.LogError(msg));

            // Bind shared non-UI Lua APIs onto server Lua state
            AssetLoader.BindLua(lua);
            brushRegistry.BindLua(lua);
            entityManager.BindLua(lua, streamer);
            accessManager.BindLua(lua, entityManager);
            atmosphere.BindLua(lua);
            ioNetwork.BindLua(lua, overlay: null);
            sandboxManager.BindLua(lua);
            playerDataStore.BindLua(lua);
            conditionHost.BindLua(lua);
            netRuntime.BindLua(lua);

            persistence.BindRuntime(
                streamer,
                entityManager,
                ioNetwork,
                sandboxManager,
                player: null,
                gameKeys: gameKeys,
                lua: lua,
                wireOverlay: null,
                worldOptions: worldOptions,
                playerData: playerDataStore,
                atmosphere: atmosphere,
                pointLights: null,
                props: null);
            persistence.BindLua(lua);

            if (newWorld)
            {
                if (!persistence.NewGame(resolvedWorldId, out var newErr))
                    throw new InvalidOperationException($"ServerWorldHost NewGame failed: {newErr}");
                _persistenceLogger.LogInfo($"Created new world '{resolvedWorldId}' (data='{dataDir}')");
            }
            else if (File.Exists(persistence.GetWorldMetadataPath()))
            {
                if (!persistence.LoadWorld(resolvedWorldId, out var loadErr, reloadChunks: false))
                    throw new InvalidOperationException($"ServerWorldHost LoadWorld failed: {loadErr}");
                _persistenceLogger.LogInfo(
                    $"Loaded world '{resolvedWorldId}' (data='{dataDir}', entities={entityManager.Count}, wires={ioNetwork.WireCount}, sandboxes={sandboxManager.Count})");
                if (streamer is not null && streamer.AppliedOfflineCatchupSeconds > 0.0)
                {
                    _persistenceLogger.LogInfo(
                        $"Applied {streamer.AppliedOfflineCatchupSeconds:F1}s offline world time catch-up (elapsed={streamer.OfflineElapsedSeconds:F1}s)");
                }
            }
            else
            {
                _persistenceLogger.LogInfo($"Initialized fresh world '{resolvedWorldId}' (data='{dataDir}')");
            }

            var host = new ServerWorldHost(
                transport,
                settings,
                bootConfig,
                lua,
                netRuntime,
                persistence,
                sceneTree.Root,
                sceneTree.Players,
                streamer,
                brushRegistry,
                accessManager,
                entityManager,
                atmosphere,
                ioNetwork,
                sandboxManager,
                playerDataStore,
                conditionHost,
                worldOptions,
                identityProvider);
            persistence.BeforeSave += host.BeforeServerSave;
            persistence.AfterSave += host.AfterServerSave;
            var startupEntities = entityManager.GetAll().ToArray();
            entityManager.OnEntitySpawned += (entity, _) => host.EmitServerEvent("entity.spawned", host.ServerEvent("entity", entityManager.GetHandle(entity)));
            entityManager.OnEntityDestroying += entity => host.EmitServerEvent("entity.destroying", host.ServerEvent("entity", entityManager.GetHandle(entity)));

            // Execute optional dedicated server entry script if present in scripts VFS
            string? srvScript = !string.IsNullOrWhiteSpace(serverScriptOverride)
                ? serverScriptOverride.Trim()
                : "Server/main.lua";
            var scriptsVfs = LuaFSBinder.UseVFS("scripts");
            if (scriptsVfs is not null && scriptsVfs.Exists(srvScript))
            {
                try
                {
                    lua.Global.DoString(scriptsVfs.ReadAllText(srvScript), $"Scripts/{srvScript}");
                    host.InvokeLuaGlobal("OnServerWorldReady", resolvedWorldId);
                    _logger.LogInfo($"Executed server script 'Scripts/{srvScript}'");
                }
                catch (Exception ex)
                {
                    _logger.LogError($"Server script '{srvScript}' failed: {ex.Message}");
                }
            }

            foreach (var restored in startupEntities)
            {
                if (ReferenceEquals(entityManager.Get(restored.EntityId), restored))
                    host.EmitServerEvent("entity.spawned", host.ServerEvent("entity", entityManager.GetHandle(restored)));
            }

            host.EmitServerEvent("world.ready", host.ServerEvent("worldId", persistence.WorldId));
            return host;
        }
        catch { lua.Dispose(); throw; }
    }

    public bool IsPlayerChunkLoaded(long peerId)
    {
        if (!_players.TryGetValue(peerId, out var session))
            return false;
        return Streamer is null || Streamer.AreCollisionChunksLoadedAt(session.Node.Position, session.Node.Radius, session.Node.Height);
    }

    public void Tick(float dt)
    {
        if (_disposed) return;

        float worldDt = Math.Clamp(dt, 0.0001f, 2.0f);
        _worldElapsedSec += worldDt;
        NetRuntime.Pump();
        _snapshotTransfer?.Pump();
        LuaMainThread.RunQueued();
        EmitServerEvent("tick", ServerEvent("dt", worldDt));

        if (_players.Count > 0)
        {
            Vector3 firstPos = default;
            bool hasFirst = false;
            foreach (var p in _players.Values)
            {
                if (!hasFirst)
                {
                    firstPos = p.Node.Position;
                    hasFirst = true;
                }
            }
            if (_worldManager is not null && hasFirst)
                _worldManager.FallbackFocusPosition = firstPos;
            Streamer?.SetFocusPositions(_players.Values.Select(static p => p.Node.Position));
        }
        else
        {
            Streamer?.SetFocusPositions(null);
        }

        SceneRoot.Update(worldDt);
        StepPlayers(worldDt);
        EntityManager.Tick(worldDt);
        int maxIoTicks = Math.Max(IONetworkManager.MaxCatchUpTicksPerFrame, (int)MathF.Ceiling(worldDt * IoNetwork.LogicTickHz) + 1);
        IoNetwork.Advance(worldDt, maxIoTicks);
        SandboxManager.TickAll();
        Atmosphere.Update(worldDt);
        ConditionHost.Advance(worldDt * 1000.0);

        BroadcastPlayerSync(worldDt);
        ReplicateEntities();
        ReplicateTerrain();

        if (_settings.AutosaveIntervalSeconds > 0)
        {
            _autosaveTimer += worldDt;
            if (_autosaveTimer >= _settings.AutosaveIntervalSeconds)
            {
                _autosaveTimer = 0f;
                SaveWorld(out _);
            }
        }
    }

    public void CaptureConnectedPlayerTransforms()
    {
        foreach (var p in _players.Values)
            SavePlayerTransform(p);
    }

    private void BeforeServerSave()
    {
        EmitServerEvent("world.saving", ServerEvent("worldId", Persistence.WorldId));
        CaptureConnectedPlayerTransforms();
    }

    private void AfterServerSave(bool success, string? error)
    {
        var context = ServerEvent("worldId", Persistence.WorldId);
        context.Set("error", error is null ? DynValue.Nil : DynValue.NewString(error));
        EmitServerEvent(success ? "world.saved" : "world.save_failed", context);
    }

    public bool SaveWorld(out string? error)
    {
        CaptureConnectedPlayerTransforms();
        return Persistence.SaveWorld(out error);
    }

    private string HandleAuthChallenge(NetMessage msg, string json)
    {
        AuthChallengeRequest? req = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(json))
                req = JsonSerializer.Deserialize<AuthChallengeRequest>(json, JsonOpts);
        }
        catch
        {
            req = null;
        }

        string? publicKey = req?.PublicKey?.Trim();
        if (string.IsNullOrWhiteSpace(publicKey))
            throw new InvalidOperationException("Auth challenge requires a client public key.");

        if (_identityProvider is KeypairIdentityProvider
            && !PlayerIdentity.IsValidPublicKey(publicKey, out _, out string? keyErr))
        {
            throw new InvalidOperationException(keyErr ?? "Invalid player identity public key.");
        }

        if (_pendingChallenges.Count > 256)
        {
            DateTime cutoff = DateTime.UtcNow.AddSeconds(-AuthChallengeTtlSeconds);
            foreach (long stalePeer in _pendingChallenges.Where(kv => kv.Value.IssuedUtc < cutoff).Select(kv => kv.Key).ToArray())
                _pendingChallenges.Remove(stalePeer);
        }

        byte[] nonce = RandomNumberGenerator.GetBytes(32);
        _pendingChallenges[msg.SenderPeerId] = new PendingAuthChallenge(nonce, publicKey, DateTime.UtcNow);
        return JsonSerializer.Serialize(new AuthChallengeResponse(Convert.ToBase64String(nonce)), JsonOpts);
    }

    private string HandleJoinRequest(NetMessage msg, string json)
    {
        WorldJoinRequest? req = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(json))
                req = JsonSerializer.Deserialize<WorldJoinRequest>(json, JsonOpts);
        }
        catch
        {
            req = null;
        }

        if (req is null)
            throw new InvalidOperationException(
                $"Malformed join request; expected protocol version {BinarySyncStream.ProtocolVersion}.");

        if (req.ProtocolVersion != BinarySyncStream.ProtocolVersion)
            throw new InvalidOperationException(
                $"Incompatible client protocol v{req.ProtocolVersion}; server requires v{BinarySyncStream.ProtocolVersion}.");

        if (_players.TryGetValue(msg.SenderPeerId, out var existing))
        {
            return JsonSerializer.Serialize(BuildJoinResponse(existing), JsonOpts);
        }

        if (!_pendingChallenges.Remove(msg.SenderPeerId, out var challenge))
            throw new InvalidOperationException("Missing auth challenge for peer; request auth_challenge before join.");

        if ((DateTime.UtcNow - challenge.IssuedUtc).TotalSeconds > AuthChallengeTtlSeconds)
            throw new InvalidOperationException("Auth challenge expired; retry join handshake.");

        string? reqKey = req?.PublicKey?.Trim();
        if (string.IsNullOrWhiteSpace(reqKey) || !string.Equals(reqKey, challenge.PublicKeyBase64, StringComparison.Ordinal))
            throw new InvalidOperationException("Join public key does not match issued auth challenge.");

        if (!_identityProvider.TryVerifyChallenge(
            challenge.PublicKeyBase64,
            challenge.Nonce,
            req?.Signature ?? string.Empty,
            out string verifiedPlayerId,
            out string? authErr))
        {
            throw new InvalidOperationException(authErr ?? "Identity verification failed.");
        }

        if (_players.Values.Any(p => p.PeerId != msg.SenderPeerId && string.Equals(p.PlayerId, verifiedPlayerId, StringComparison.Ordinal)))
            throw new InvalidOperationException($"Player identity '{verifiedPlayerId}' is already connected.");

        string safeName = SanitizePlayerName(req?.PlayerName, msg.SenderPeerId);
        string safeIdentityId = SanitizeIdentityId(verifiedPlayerId, msg.SenderPeerId);
        string actorId = $"player:{safeIdentityId}";
        var admission = ServerEvent("playerId", verifiedPlayerId);
        admission.Set("peerId", DynValue.NewNumber(msg.SenderPeerId));
        admission.Set("actorId", DynValue.NewString(actorId));
        admission.Set("name", DynValue.NewString(safeName));
        if (!EmitServerEvent("player.connecting", admission, decision: true))
            throw new InvalidOperationException(admission.Get("reason").CastToString() ?? "Admission rejected by server rules.");
        uint netId = ++_nextNetId;

        var playerNode = new PlayerNode(safeName)
        {
            WalkSpeed = _settings.WalkSpeed,
            SprintMultiplier = _settings.SprintMultiplier,
            FlySpeed = _settings.FlySpeed,
            JumpHeight = _settings.JumpHeight,
            Gravity = _settings.Gravity,
            StepHeight = _settings.StepHeight,
            Radius = 0.35f,
            Height = 1.8f,
        };
        // Apply the saved or resolved spawn transform before the controller initializes, matching
        // the client order, so on_init observes the real spawn environment rather than defaults.
        if (TryLoadPlayerTransform(actorId, out var pos, out float yaw, out float pitch))
        {
            const float MaxValidHorizontalCoord = 1_000_000f;
            float chunkSize = Streamer?.ChunkWorldSize ?? 16f;
            float minValidY = (Streamer?.MinStreamChunkY ?? 0) * chunkSize;
            float maxValidY = ((Streamer?.MaxStreamChunkY ?? 15) + 1) * chunkSize;
            bool finite = float.IsFinite(pos.X) && float.IsFinite(pos.Y) && float.IsFinite(pos.Z);
            bool inHorizontalBounds = finite
                && MathF.Abs(pos.X) <= MaxValidHorizontalCoord
                && MathF.Abs(pos.Z) <= MaxValidHorizontalCoord;
            if (!finite || !inHorizontalBounds || pos.Y < minValidY || pos.Y >= maxValidY)
            {
                float safeX = inHorizontalBounds ? pos.X : _bootConfig.SpawnX;
                float safeZ = inHorizontalBounds ? pos.Z : _bootConfig.SpawnZ;
                pos = ResolveSafeSpawnPosition(safeX, safeZ);
                _logger.LogWarning($"Recovered out-of-bounds saved position for '{actorId}' to surface {pos}.");
            }
            playerNode.Position = pos;
            playerNode.Yaw = float.IsFinite(yaw) ? yaw : -0.65f;
            playerNode.Pitch = float.IsFinite(pitch) ? Math.Clamp(pitch, -1.52f, 1.52f) : -0.14f;
        }
        else
        {
            playerNode.Position = ResolveSafeSpawnPosition(_bootConfig.SpawnX, _bootConfig.SpawnZ);
            playerNode.Yaw = -0.65f;
            playerNode.Pitch = -0.14f;
        }

        // Resolve once from the same boot configuration the graphical client uses, then bind that
        // exact path and advertise its content hash for client-side prediction verification.
        string controllerPath = _bootConfig.PlayerScript;
        string? controllerSource = GameBootConfig.ReadScriptSource(controllerPath);
        string controllerHash = GameBootConfig.HashScriptSource(controllerSource);
        var initPosition = playerNode.Position;
        float initYaw = playerNode.Yaw, initPitch = playerNode.Pitch;

        playerNode.BindEntityManager(EntityManager);
        playerNode.BindWorld(
            Streamer,
            Lua,
            _settings,
            scriptPathOverride: controllerPath,
            controllerNamespaceKey: $"session_{netId}",
            controllerSource: controllerSource,
            loadController: controllerSource is not null);
        if (!playerNode.HasScriptedMovement)
        {
            _networkLogger.LogWarning(
                $"Player movement for '{safeName}' is using the engine fallback controller; " +
                $"'{controllerPath}' has no operational update.");
        }

        PlayersRoot.AddChild(playerNode);
        if (_worldManager is not null)
            _worldManager.FallbackFocusPosition = playerNode.Position;
        if (Streamer is not null)
            Streamer.FocusPosition = playerNode.Position;

        var session = new ServerPlayerSession
        {
            PeerId = msg.SenderPeerId,
            NetId = netId,
            PlayerId = verifiedPlayerId,
            ActorId = actorId,
            DisplayName = safeName,
            Node = playerNode,
            ControllerPath = controllerPath,
            ControllerHash = controllerHash,
            NativeFallback = !playerNode.HasLuaScript,
            InitPosition = initPosition,
            InitYaw = initYaw,
            InitPitch = initPitch,
        };
        _players[msg.SenderPeerId] = session;
        EmitServerEvent("player.spawned", PlayerEvent(session));

        // Broadcast display name roster and initial binary transform state
        string joinedJson = JsonSerializer.Serialize(
            new PlayerJoinedNotice(msg.SenderPeerId, netId, actorId, safeName),
            JsonOpts);
        _sessionScope.Emit(_transport.EverybodyPeerId, SessionChannelName, "player_joined", joinedJson, NetDelivery.ReliableOrdered);
        _syncScope.Send(
            _transport.EverybodyPeerId,
            PlayerSyncStreamName,
            [ToSyncState(session)],
            NetDelivery.ReliableOrdered);
        foreach (var other in _players.Values)
        {
            if (other.PeerId != msg.SenderPeerId)
            {
                string otherJson = JsonSerializer.Serialize(
                    new PlayerJoinedNotice(other.PeerId, other.NetId, other.ActorId, other.DisplayName),
                    JsonOpts);
                _sessionScope.Emit(msg.SenderPeerId, SessionChannelName, "player_joined", otherJson, NetDelivery.ReliableOrdered);
                _syncScope.Send(
                    msg.SenderPeerId,
                    PlayerSyncStreamName,
                    [ToSyncState(other)],
                    NetDelivery.ReliableOrdered);
            }
        }

        InvokeLuaGlobal("OnPlayerJoined", msg.SenderPeerId, actorId, (int)netId);
        EmitServerEvent("player.joined", PlayerEvent(session));
        _networkLogger.LogInfo(
            $"Player '{safeName}' joined (peer={msg.SenderPeerId}, netId={netId}, actor={actorId}, " +
            $"spawn=({playerNode.Position.X:F1}, {playerNode.Position.Y:F1}, {playerNode.Position.Z:F1}))");
        return JsonSerializer.Serialize(BuildJoinResponse(session), JsonOpts);
    }

    private Vector3 ResolveSafeSpawnPosition(float x, float z)
    {
        float seaLevel = WorldOptions.SeaLevel ?? _bootConfig.SeaLevel;
        float sy = Streamer?.SampleTerrainHeightAt(x, z) ?? (seaLevel + 2f);
        return new Vector3(x, MathF.Max(sy + 0.1f, seaLevel + 0.2f), z);
    }

    private void HandleClientReady(NetMessage msg, string json)
    {
        if (!_players.TryGetValue(msg.SenderPeerId, out var session))
            return;

        if (!session.IsClientReady)
        {
            session.IsClientReady = true;
            session.PendingReadyElapsedSec = 0f;
            session.Node.Velocity = Vector3.Zero;
            session.TimeSinceLastInputSec = 0f;
            session.LastSyncedState = null;
            EmitServerEvent("player.ready", PlayerEvent(session));
            _networkLogger.LogInfo($"Peer {msg.SenderPeerId} ('{session.DisplayName}', netId={session.NetId}) signaled client_ready.");
        }
    }

    private void HandleInputNotification(NetMessage msg, string json)
    {
        if (!_players.TryGetValue(msg.SenderPeerId, out var session) || !session.IsClientReady)
            return;

        // Reject oversized payloads before parsing, matching the malformed-input policy below:
        // drop the command without touching session state. BoundedEdgeIdArrayConverter additionally
        // aborts edge-id arrays past MaxEdgeIdsPerInput while reading, so the ignored tail of an
        // oversized array is never allocated.
        if (json.Length > MaxPlayerInputJsonChars)
            return;

        PlayerInputCommand? cmd;
        try
        {
            cmd = JsonSerializer.Deserialize<PlayerInputCommand>(json, InputJsonOpts);
        }
        catch
        {
            return;
        }
        if (cmd is null)
            return;
        if (!float.IsFinite(cmd.MoveForward) || !float.IsFinite(cmd.MoveRight)
            || !float.IsFinite(cmd.Yaw) || !float.IsFinite(cmd.Pitch)
            || !float.IsFinite(cmd.MouseDx) || !float.IsFinite(cmd.MouseDy)
            || !float.IsFinite(cmd.MouseSensitivity)
            || MathF.Abs(cmd.MouseDx) > 32768f || MathF.Abs(cmd.MouseDy) > 32768f
            || cmd.MouseSensitivity < 0f || cmd.MouseSensitivity > 0.02f) return;

        // Edges must be accepted even when this command's movement sequence is a late duplicate or
        // already covered by the input ack watermark; it may be the first copy that arrives.
        ProcessInputEdges(session, cmd);

        // The edges now live in session.PendingEdges; nothing downstream reads the wire arrays, so
        // do not retain them in LatestInput or the input queue.
        cmd = cmd with { JumpEdgeIds = null, FlyToggleEdgeIds = null };

        if (cmd.Sequence <= session.LastAckedSequence)
            return;

        session.LatestInput = cmd;
        session.InputQueue.Enqueue(new QueuedPlayerInput(cmd, _worldElapsedSec));
        while (session.InputQueue.Count > MaxQueuedInputs)
        {
            RetireInput(session, session.InputQueue.Dequeue());
        }

        session.TimeSinceLastInputSec = 0f;
        session.LastInputReceivedAtSec = _worldElapsedSec;
        session.LastAckedSequence = cmd.Sequence;
    }

    private void ProcessInputEdges(ServerPlayerSession session, PlayerInputCommand cmd)
    {
        var ackedJump = new List<uint>();
        var ackedFly = new List<uint>();

        if (cmd.JumpEdgeIds is { Length: > 0 } jumpEdges)
        {
            for (int i = 0; i < jumpEdges.Length && i < MaxEdgeIdsPerInput; i++)
                AcceptInputEdge(session, jumpEdges[i], isJump: true, cmd.Sequence, ackedJump, allowed: true);
        }
        else if (cmd.JumpPressed)
        {
            AcceptInputEdge(session, cmd.Sequence, isJump: true, cmd.Sequence, ackedJump, allowed: true);
        }

        if (cmd.FlyToggleEdgeIds is { Length: > 0 } flyEdges)
        {
            for (int i = 0; i < flyEdges.Length && i < MaxEdgeIdsPerInput; i++)
                AcceptInputEdge(session, flyEdges[i], isJump: false, cmd.Sequence, ackedFly,
                    allowed: _settings.AllowClientFlight);
        }
        else if (cmd.FlyTogglePressed)
        {
            AcceptInputEdge(session, cmd.Sequence, isJump: false, cmd.Sequence, ackedFly,
                allowed: _settings.AllowClientFlight);
        }

        if (ackedJump.Count > 0 || ackedFly.Count > 0)
            SendEdgeAck(session, ackedJump, ackedFly);
    }

    private void AcceptInputEdge(
        ServerPlayerSession session,
        uint edgeId,
        bool isJump,
        uint commandSequence,
        List<uint> acknowledged,
        bool allowed)
    {
        // Edge IDs are the original input sequence; a copy cannot schedule an edge in the future.
        if (edgeId == 0 || edgeId > commandSequence)
            return;

        var seen = isJump ? session.SeenJumpEdgeIds : session.SeenFlyEdgeIds;
        if (seen.Contains(edgeId))
        {
            // Re-acknowledge duplicates so a lost acknowledgement cannot keep the client
            // retransmitting forever. Application remains deduplicated.
            acknowledged.Add(edgeId);
            return;
        }

        if (!allowed)
        {
            // Policy-denied edge (for example client flight off): acknowledge it so the client
            // stops retransmitting, but never queue it for simulation.
            acknowledged.Add(edgeId);
            return;
        }

        if (session.PendingEdges.Count >= MaxPendingEdges)
        {
            _networkLogger.LogWarning(
                $"Peer {session.PeerId} edge queue is full; edge {edgeId} will be retried.");
            return;
        }

        seen.Add(edgeId);
        if (seen.Count > MaxSeenEdgeIds)
            seen.Remove(seen.Min);

        int index = session.PendingEdges.Count;
        while (index > 0 && session.PendingEdges[index - 1].DueSequence > edgeId)
            index--;
        session.PendingEdges.Insert(index, new QueuedMovementEdge(edgeId, isJump, edgeId));
        acknowledged.Add(edgeId);
    }

    private void SendEdgeAck(ServerPlayerSession session, List<uint> jumpEdgeIds, List<uint> flyEdgeIds)
    {
        string ackJson = JsonSerializer.Serialize(
            new MovementEdgeAck(jumpEdgeIds.ToArray(), flyEdgeIds.ToArray()),
            JsonOpts);
        _sessionScope.Emit(
            session.PeerId,
            SessionChannelName,
            "edge_ack",
            ackJson,
            NetDelivery.ReliableOrdered);
    }

    private static QueuedMovementEdge? TakeDueEdge(ServerPlayerSession session)
    {
        if (session.PendingEdges.Count == 0)
            return null;

        var edge = session.PendingEdges[0];
        if (edge.DueSequence > session.LastProcessedSequence)
            return null;

        session.PendingEdges.RemoveAt(0);
        return edge;
    }

    private void StepPlayers(float elapsedDt)
    {
        if (_players.Count == 0)
        {
            _movementAccumulator = 0f;
            return;
        }

        List<long>? timedOutPeers = null;
        foreach (var session in _players.Values)
        {
            if (!session.IsClientReady)
            {
                session.Node.Velocity = Vector3.Zero;
                session.PendingReadyElapsedSec += elapsedDt;
                if (ClientReadyTimeoutSec > 0f && session.PendingReadyElapsedSec >= ClientReadyTimeoutSec)
                {
                    timedOutPeers ??= [];
                    timedOutPeers.Add(session.PeerId);
                }
                continue;
            }

            session.TimeSinceLastInputSec = session.ReceivedLatestInput is null
                ? float.PositiveInfinity
                : (float)Math.Max(0, _worldElapsedSec - session.LastInputReceivedAtSec);
        }

        // Player movement is authoritative but fixed-rate: each step consumes at most one queued
        // client input and never adopts a client-supplied dt. Inputless steps still advance physics.
        float stepDt = MovementStepDt;
        _movementAccumulator = MathF.Min(_movementAccumulator + elapsedDt, stepDt * MaxMovementStepsPerTick);
        int maxSteps = Math.Max(1, (int)MathF.Ceiling(_movementAccumulator / stepDt));
        int steps = 0;
        while (_movementAccumulator >= stepDt && steps < maxSteps)
        {
            _movementAccumulator -= stepDt;
            steps++;
            _movementStepIndex++;
            foreach (var session in _players.Values)
            {
                if (!session.IsClientReady)
                    continue;
                SimulatePlayerMovementStep(session, stepDt);
            }
        }

        if (timedOutPeers is not null)
        {
            foreach (long peerId in timedOutPeers)
            {
                _networkLogger.LogWarning($"Disconnecting peer {peerId} after {ClientReadyTimeoutSec:F1}s client-readiness timeout.");
                _transport.DisconnectPeer(peerId, "Timed out waiting for client readiness.");
                HandlePeerDisconnected(peerId);
            }
        }
    }

    private void RetireInput(ServerPlayerSession session, QueuedPlayerInput queued)
    {
        // Dropped/expired commands are retired in the acknowledgement watermark so the owning
        // client stops replaying inputs the server intentionally did not simulate.
        session.DroppedInputCount++;
        session.LastProcessedSequence = Math.Max(session.LastProcessedSequence, queued.Command.Sequence);
    }

    private void PruneExpiredInputs(ServerPlayerSession session)
    {
        while (session.InputQueue.Count > 0)
        {
            var queued = session.InputQueue.Peek();
            if (_worldElapsedSec - queued.ReceivedAtSec <= StaleInputTimeoutSec)
                break;
            session.InputQueue.Dequeue();
            RetireInput(session, queued);
        }
    }

    private static PlayerInputCommand ConsumeQueuedInput(ServerPlayerSession session)
    {
        var queued = session.InputQueue.Dequeue();
        session.LastProcessedSequence = Math.Max(session.LastProcessedSequence, queued.Command.Sequence);
        return queued.Command;
    }

    private static void ApplySelectedAim(ServerPlayerSession session, PlayerInputCommand? input)
    {
        if (input is null)
            return;
        if (float.IsFinite(input.Yaw))
            session.Node.Yaw = input.Yaw;
        if (float.IsFinite(input.Pitch))
            session.Node.Pitch = Math.Clamp(input.Pitch, -1.52f, 1.52f);
    }

    private static void RestoreAim(ServerPlayerSession session, float yaw, float pitch)
    {
        session.Node.Yaw = yaw;
        session.Node.Pitch = pitch;
    }

    private void SimulatePlayerMovementStep(ServerPlayerSession session, float stepDt)
    {
        // Expired commands must not resume moving the player after a backlog or collision stall.
        PruneExpiredInputs(session);

        // General simulation invariant: never apply gravity or movement unless collision chunks around
        // and beneath the player are loaded (protects spawn, teleportation, and fast movement). A
        // blocked step leaves queued commands (and their edges) untouched for a later step.
        if (Streamer is not null
            && !Streamer.AreCollisionChunksLoadedAt(session.Node.Position, session.Node.Radius, session.Node.Height))
        {
            session.Node.Velocity = Vector3.Zero;
            return;
        }

        bool hasFreshInput = session.ReceivedLatestInput is not null
            && session.TimeSinceLastInputSec <= StaleInputTimeoutSec;
        bool hasQueuedInput = session.InputQueue.Count > 0;
        PlayerInputCommand? selected = hasQueuedInput
            ? session.InputQueue.Peek().Command
            : (hasFreshInput ? session.ReceivedLatestInput : null);

        // Make the selected step's aim and held input visible to before_step hooks, but restore the
        // look if the step is cancelled or cannot run so cancellation keeps the pre-step state.
        float previousYaw = session.Node.Yaw;
        float previousPitch = session.Node.Pitch;
        if (hasQueuedInput)
            ApplySelectedAim(session, selected);
        session.BeginStep(selected);

        var stepEvent = PlayerEvent(session);
        stepEvent.Set("dt", DynValue.NewNumber(stepDt));
        if (!EmitServerEvent("player.before_step", stepEvent, decision: true))
        {
            RestoreAim(session, previousYaw, previousPitch);
            session.EndStep();
            session.Node.Velocity = Vector3.Zero;
            return;
        }
        if (Streamer is not null && !Streamer.AreCollisionChunksLoadedAt(session.Node.Position, session.Node.Radius, session.Node.Height))
        {
            RestoreAim(session, previousYaw, previousPitch);
            session.EndStep();
            session.Node.Velocity = Vector3.Zero;
            return;
        }
        if (stepEvent.Get("overrideVelocity").CastToBool())
        {
            var x = stepEvent.Get("vx"); var y = stepEvent.Get("vy"); var z = stepEvent.Get("vz");
            if (x.Type != DataType.Number || y.Type != DataType.Number || z.Type != DataType.Number
                || !float.IsFinite((float)x.Number) || !float.IsFinite((float)y.Number) || !float.IsFinite((float)z.Number))
            {
                _logger.LogError("player.before_step overrideVelocity requires finite vx, vy, vz.");
                RestoreAim(session, previousYaw, previousPitch);
                session.EndStep();
                session.Node.Velocity = Vector3.Zero;
                return;
            }

            // The override still advances the acknowledged input timeline so client history is
            // trimmed; its movement contribution is intentionally ignored. Retire one due edge so
            // it cannot surface unexpectedly on a later non-overridden step.
            if (hasQueuedInput)
                ConsumeQueuedInput(session);
            _ = TakeDueEdge(session);

            session.Node.Velocity = new Vector3((float)x.Number, (float)y.Number, (float)z.Number);
            session.Node.MoveAndSlide(stepDt, session.Node.StepHeight);
            session.EndStep();
            EmitServerEvent("player.stepped", PlayerEvent(session, stepDt));
            return;
        }

        PlayerInputCommand? cmd = null;
        if (hasQueuedInput)
        {
            // Edges belong to this dequeued command; they are not shared with other queued inputs.
            cmd = ConsumeQueuedInput(session);
        }
        else if (hasFreshInput)
        {
            // No new command arrived for this fixed step. Simulation must still advance (gravity,
            // momentum, collision, fluids, controller timers), so continue the last held input.
            cmd = session.ReceivedLatestInput;
        }

        float fwdInput = 0f;
        float rightInput = 0f;
        bool jumpHeld = false;
        bool sprint = false;
        bool crouch = false;
        bool jumpPressed = false;
        bool flyToggle = false;

        if (cmd is not null)
        {
            fwdInput = Math.Clamp(cmd.MoveForward, -1f, 1f);
            rightInput = Math.Clamp(cmd.MoveRight, -1f, 1f);
            jumpHeld = cmd.Jump;
            sprint = cmd.Sprint;
            crouch = cmd.Crouch;
        }

        // One-shot edges are queued independently of movement commands and applied one per step.
        // This preserves multiplicity (for example two flight toggles) and survives a dropped
        // input packet because the edge was accepted and acknowledged when its copy arrived.
        if (TakeDueEdge(session) is { } movementEdge)
        {
            if (movementEdge.IsJump)
                jumpPressed = true;
            else
                flyToggle = true;
        }

        {
            var snapshot = new PlayerInputSnapshot
            {
                forward = fwdInput,
                strafe = rightInput,
                jump_down = jumpHeld,
                jump_pressed = jumpPressed,
                crouch_down = crouch,
                sprint_down = sprint,
                fly_toggle_pressed = flyToggle,
                mouse_dx = hasQueuedInput && cmd!.Captured ? cmd.MouseDx : 0f,
                mouse_dy = hasQueuedInput && cmd!.Captured ? cmd.MouseDy : 0f,
                mouse_sensitivity = cmd?.MouseSensitivity ?? 0.0024f,
                invert_y = cmd?.InvertY ?? false,
                captured = cmd?.Captured ?? false,
                edit_mode = false,
            };
            session.Node.Step(snapshot, stepDt);
        }

        session.EndStep();
        EmitServerEvent("player.stepped", PlayerEvent(session, stepDt));
    }

    private void HandlePeerDisconnected(long peerId)
    {
        _pendingChallenges.Remove(peerId);
        if (!_players.TryGetValue(peerId, out var session))
            return;

        EmitServerEvent("player.disconnecting", PlayerEvent(session));
        _players.Remove(peerId);
        _sentEntities.Remove(peerId);
        _sentChunks.Remove(peerId);
        _snapshotTransfer?.ForgetPeer(peerId);
        SavePlayerTransform(session);
        PlayersRoot.RemoveChild(session.Node);

        string leftJson = JsonSerializer.Serialize(new PlayerLeftNotice(peerId, session.NetId, session.ActorId), JsonOpts);
        _sessionScope.Emit(_transport.EverybodyPeerId, SessionChannelName, "player_left", leftJson, NetDelivery.ReliableOrdered);
        InvokeLuaGlobal("OnPlayerLeft", peerId, session.ActorId, (int)session.NetId);
        EmitServerEvent("player.left", PlayerEvent(session));

        // Release only after leave callbacks finish; the controller owns a private Lua namespace
        // that would otherwise accumulate for every session the host ever accepted.
        session.Node.ReleaseScript();
        _networkLogger.LogInfo($"Player '{session.DisplayName}' left (peer={peerId}, netId={session.NetId}, actor={session.ActorId})");
    }

    private void BroadcastPlayerSync(float dt)
    {
        if (_players.Count == 0)
            return;

        _fullSyncTimer += dt;
        bool forceFullSnapshot = _fullSyncTimer >= FullSyncIntervalSec;
        if (forceFullSnapshot)
            _fullSyncTimer = 0f;

        var remoteBatch = new List<SyncEntityState>(_players.Count);
        foreach (var p in _players.Values)
        {
            var current = ToSyncState(p);

            // The owning client always receives a complete, self-contained movement snapshot.
            // Sequenced delivery may drop one of these, but the next snapshot is still valid on its
            // own and cannot be combined with an older transform/velocity/flags mix.
            _syncScope.Send(p.PeerId, OwnerPlayerSyncStreamName, [current], NetDelivery.Sequenced);

            // Remote avatars stay delta-encoded. The baseline advances only for fields that were
            // actually put on the wire, so slow changes accumulate to the next wire quantum.
            if (forceFullSnapshot || p.LastSyncedState is null)
            {
                remoteBatch.Add(current);
                p.LastSyncedState = current;
                continue;
            }

            var delta = BinarySyncStream.Diff(p.LastSyncedState, current, step: 0.005f);
            if (delta is not null && (delta.X.HasValue || delta.Y.HasValue || delta.Z.HasValue
                || delta.Yaw.HasValue || delta.Pitch.HasValue || delta.Flags.HasValue
                || delta.Vx.HasValue || delta.Height.HasValue || delta.EyeHeight.HasValue))
            {
                delta.AckSequence = current.AckSequence;
                delta.ServerStep = current.ServerStep;
                remoteBatch.Add(delta);
                p.LastSyncedState = BinarySyncStream.MergeEmitted(p.LastSyncedState, delta);
            }
        }

        if (remoteBatch.Count > 0)
        {
            const int MaxStatesPerPacket = 24;
            for (int i = 0; i < remoteBatch.Count; i += MaxStatesPerPacket)
            {
                int len = Math.Min(MaxStatesPerPacket, remoteBatch.Count - i);
                var slice = i == 0 && len == remoteBatch.Count ? remoteBatch : remoteBatch.GetRange(i, len);
                _syncScope.Send(_transport.EverybodyPeerId, PlayerSyncStreamName, slice, NetDelivery.Sequenced);
            }
        }
    }

    private SyncEntityState ToSyncState(ServerPlayerSession s) => new()
    {
        NetId = s.NetId,
        X = BinarySyncStream.Quantise(s.Node.Position.X, 0.005f),
        Y = BinarySyncStream.Quantise(s.Node.Position.Y, 0.005f),
        Z = BinarySyncStream.Quantise(s.Node.Position.Z, 0.005f),
        Yaw = BinarySyncStream.Quantise(s.Node.Yaw, 0.005f),
        Pitch = BinarySyncStream.Quantise(s.Node.Pitch, 0.005f),
        Flags = PackMovementFlags(s.Node),
        Vx = s.Node.Velocity.X,
        Vy = s.Node.Velocity.Y,
        Vz = s.Node.Velocity.Z,
        // Collider dimensions are controller-defined; send them verbatim so clients never have to
        // assume bundled standing/crouching values for scripted controllers.
        Height = s.Node.Height,
        EyeHeight = s.Node.TargetEyeHeight,
        AckSequence = s.LastProcessedSequence,
        ServerStep = _movementStepIndex,
    };

    private static byte PackMovementFlags(PlayerNode node)
        => (byte)(
            (node.IsGrounded ? 1 : 0) |
            (node.IsFlying ? 2 : 0) |
            (node.IsCrouching ? 4 : 0) |
            (node.IsSprinting ? 8 : 0) |
            (node.HitWall ? 16 : 0) |
            (node.HitCeiling ? 32 : 0));

    private WorldJoinResponse BuildJoinResponse(ServerPlayerSession s) => new(
        s.PeerId,
        s.NetId,
        s.ActorId,
        Persistence.WorldId,
        WorldOptions.BiomeSeed,
        WorldOptions.WorldHeight,
        WorldOptions.SeaLevel ?? _bootConfig.SeaLevel,
        WorldOptions.ChunkDepth,
        WorldOptions.BiomeRegionSize,
        WorldOptions.UseOrganicBiomeBlending,
        s.Node.Position.X,
        s.Node.Position.Y,
        s.Node.Position.Z,
        s.Node.Yaw,
        s.Node.Pitch,
        Math.Clamp(_settings.MovementTickHz, 20, 240),
        _settings.AllowClientFlight,
        WorldOptions.Biomes?.ToArray(),
        BinarySyncStream.ProtocolVersion,
        s.ControllerPath,
        s.ControllerHash,
        MovementTuning.FromSettings(_settings),
        s.NativeFallback,
        s.InitPosition.X, s.InitPosition.Y, s.InitPosition.Z, s.InitYaw, s.InitPitch);

    private void SavePlayerTransform(ServerPlayerSession s)
    {
        var tbl = new Dictionary<string, IOValue>(StringComparer.OrdinalIgnoreCase)
        {
            ["x"] = IOValue.FromNumber(s.Node.Position.X),
            ["y"] = IOValue.FromNumber(s.Node.Position.Y),
            ["z"] = IOValue.FromNumber(s.Node.Position.Z),
            ["yaw"] = IOValue.FromNumber(s.Node.Yaw),
            ["pitch"] = IOValue.FromNumber(s.Node.Pitch),
        };
        PlayerDataStore.SetSection(s.ActorId, "transform", IOValue.FromTable(tbl));
    }

    private bool TryLoadPlayerTransform(string actorId, out Vector3 position, out float yaw, out float pitch)
    {
        position = Vector3.Zero;
        yaw = 0f;
        pitch = 0f;

        var sec = PlayerDataStore.GetSection(actorId, "transform");
        if (sec.Kind != IOValueKind.Table || sec.TableEntries is null)
            return false;

        if (!TryGetNum(sec.TableEntries, "x", out double x)
            || !TryGetNum(sec.TableEntries, "y", out double y)
            || !TryGetNum(sec.TableEntries, "z", out double z))
            return false;

        TryGetNum(sec.TableEntries, "yaw", out double yw);
        TryGetNum(sec.TableEntries, "pitch", out double pt);
        position = new Vector3((float)x, (float)y, (float)z);
        yaw = (float)yw;
        pitch = (float)pt;
        return true;

        static bool TryGetNum(IReadOnlyDictionary<IOTableKey, IOValue> entries, string key, out double val)
        {
            if (entries.TryGetValue(IOTableKey.FromString(key), out var v) && v.Kind == IOValueKind.Number && double.IsFinite(v.NumberValue))
            {
                val = v.NumberValue;
                return true;
            }
            val = 0;
            return false;
        }
    }

    private static string SanitizePlayerName(string? rawName, long peerId)
        => SanitizeIdentifier(rawName, 48, $"Peer_{peerId}");

    private static string SanitizeIdentityId(string? rawId, long peerId)
        => SanitizeIdentifier(rawId, 128, $"Peer_{peerId}");

    private static string SanitizeIdentifier(string? raw, int maxLen, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        Span<char> buf = maxLen <= 128 ? stackalloc char[Math.Min(raw.Length, maxLen)] : new char[Math.Min(raw.Length, maxLen)];
        int n = 0;
        foreach (char c in raw.Trim())
        {
            if (n >= buf.Length) break;
            buf[n++] = (char.IsLetterOrDigit(c) || c == '_' || c == '-') ? c : '_';
        }
        return n > 0 ? new string(buf[..n]) : fallback;
    }

    private void InvokeLuaGlobal(string name, params object[] args)
    {
        if (_disposed) return;
        if (!LuaMainThread.IsMainThread)
        {
            LuaMainThread.Post(() => InvokeLuaGlobal(name, args));
            return;
        }
        var fn = Lua.Global.Globals.Get(name);
        if (fn.Type != DataType.Function) return;
        try { fn.Function.Call(args); }
        catch (Exception ex) { _logger.LogError($"Lua callback '{name}' failed: {ex.Message}"); }
    }

    public void Dispose()
    {
        if (_disposed || _disposing) return;
        _disposing = true;
        EmitServerEvent("shutdown", ServerEvent("worldId", Persistence.WorldId));
        _transport.OnPeerDisconnected -= HandlePeerDisconnected;
        _transport.IncomingPeerFilter = null;
        if (_settings.SaveOnExit)
        {
            if (SaveWorld(out string? saveError)) _logger.LogInfo("Saved world state on exit.");
            else _logger.LogError($"Failed to save world state on exit: {saveError}");
        }
        _disposed = true;
        Persistence.BeforeSave -= BeforeServerSave;
        Persistence.AfterSave -= AfterServerSave;
        _serverHandlers.Clear();
        _commands.Clear();
        _sentEntities.Clear();
        _sentChunks.Clear();
        _chunkSnapshots.Clear();
        _snapshotWarnings.Clear();
        _entityCaptures.Clear();
        _snapshotTransfer?.Clear();

        _pendingChallenges.Clear();
        _syncScope.Dispose();
        _sessionScope.Dispose();
        NetRuntime.Dispose();
        SandboxManager.Dispose();
        IoNetwork.Dispose();
        EntityManager.ClearAll();
        PlayerDataStore.ClearAll();
        AccessManager.ClearPolicy();
        Streamer?.StopStreaming();
        Streamer?.UnloadAllGpuResources();
        foreach (var session in _players.Values)
            session.Node.ReleaseScript();
        _players.Clear();
        Lua.Dispose();
    }
}
