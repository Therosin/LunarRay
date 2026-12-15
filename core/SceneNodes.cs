using System.Numerics;
using LunarRay.Core.Entities;
using LunarRay.Core.World;
using LunarRay.Lua;
using Raylib_cs;
using LunarRay.Core.Renderer;
using MoonSharp.Interpreter;

namespace LunarRay.Core;

public enum GameScenePreset
{
    SinglePlayerDefault = 0,
    HeadlessServer = 1,
}

public static class GameScenePaths
{
    public const string WorldManager = "WorldManager";
    public const string QuestManager = "QuestManager";
    public const string InventoryManager = "InventoryManager";
    public const string PlayerInventories = "InventoryManager/PlayerInventories";
    public const string Player01Inventory = "InventoryManager/PlayerInventories/Player01Inventory";
    public const string World = "World";
    public const string Renderer = "World/Renderer";
    public const string Terrain = "World/Terrain";
    public const string Places = "World/Places";
    public const string Objects = "World/Objects";
    public const string PlayerManager = "PlayerManager";
    public const string Players = "PlayerManager/Players";
    public const string Player01 = "PlayerManager/Players/Player01";
    public const string Player01Camera = "PlayerManager/Players/Player01/Camera";
    public const string NPCManager = "NPCManager";
    public const string NPCs = "NPCManager/NPCs";
    public const string NPC01 = "NPCManager/NPCs/NPC01";
}

public sealed class RootNode : Node
{
    public RootNode() => Name = "Root";
}

public sealed class WorldManagerNode : Node
{
    private IWorldRuntime? _runtime;
    private PlayerManagerNode? _playerManager;

    public Vector3 FallbackFocusPosition { get; set; } = Vector3.Zero;
    public bool UsePlayerCameraFocus { get; set; } = true;

    public WorldManagerNode() => Name = "WorldManager";

    public void BindRuntime(IWorldRuntime runtime)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
    }

    public void BindPlayerManager(PlayerManagerNode playerManager)
    {
        _playerManager = playerManager ?? throw new ArgumentNullException(nameof(playerManager));
    }

    protected override void OnUpdateInternal(float dt)
    {
        if (_runtime is not null)
        {
            var focus = FallbackFocusPosition;
            if (UsePlayerCameraFocus)
            {
                var camera = _playerManager?.GetActiveCameraNode();
                if (camera is not null)
                    focus = camera.Position;
            }

            _runtime.SetFocusPosition(focus);
        }

        base.OnUpdateInternal(dt);
    }
}

public sealed class QuestManagerNode : Node
{
    public int TickCount { get; private set; }

    public QuestManagerNode() => Name = "QuestManager";

    protected override void OnUpdateInternal(float dt)
    {
        TickCount++;
        base.OnUpdateInternal(dt);
    }
}

public sealed class InventoryManagerNode : Node
{
    public InventoryManagerNode() => Name = "InventoryManager";
}

public sealed class PlayerInventoriesNode : Node
{
    public PlayerInventoriesNode() => Name = "PlayerInventories";
}

public sealed class PlayerInventoryNode : Node
{
    public string PlayerId { get; }

    public PlayerInventoryNode(string playerId)
    {
        PlayerId = string.IsNullOrWhiteSpace(playerId) ? "Player01" : playerId.Trim();
        Name = $"{PlayerId}Inventory";
    }
}

public sealed class WorldNode : Node
{
    public WorldNode() => Name = "World";
}

public sealed class RendererNode : Node
{
    public RendererNode() => Name = "Renderer";
}

public sealed class TerrainNode : Node
{
    public TerrainNode() => Name = "Terrain";
}

public sealed class PlacesNode : Node
{
    public PlacesNode() => Name = "Places";
}

public sealed class ObjectsNode : Node
{
    public ObjectsNode() => Name = "Objects";
}

public sealed class PlayerManagerNode : Node
{
    private PlayersNode? _playersRoot;
    private Func<Camera3D>? _renderCameraProvider;

    public string ActivePlayerId { get; set; } = "Player01";

    public PlayerManagerNode() => Name = "PlayerManager";

    public void BindPlayersRoot(PlayersNode playersRoot)
    {
        _playersRoot = playersRoot ?? throw new ArgumentNullException(nameof(playersRoot));
    }

    public void SetRenderCameraProvider(Func<Camera3D> renderCameraProvider)
    {
        _renderCameraProvider = renderCameraProvider ?? throw new ArgumentNullException(nameof(renderCameraProvider));
    }

    public PlayerNode? GetActivePlayer()
    {
        if (_playersRoot is null)
            return null;

        var active = _playersRoot.FindChild(ActivePlayerId, recursive: false);
        return active as PlayerNode;
    }

    public CameraNode? GetActiveCameraNode()
    {
        var player = GetActivePlayer();
        if (player is null)
            return null;
        return player.FindChild("Camera", recursive: false) as CameraNode;
    }

    protected override void OnUpdateInternal(float dt)
    {
        if (_renderCameraProvider is not null)
        {
            var renderCamera = _renderCameraProvider();
            var activeCamera = GetActiveCameraNode();
            if (activeCamera is not null)
            {
                activeCamera.Position = renderCamera.Position;
                activeCamera.Target = renderCamera.Target;
                activeCamera.Up = renderCamera.Up;
            }
        }

        base.OnUpdateInternal(dt);
    }
}

public sealed class PlayersNode : Node
{
    public PlayersNode() => Name = "Players";
}

public sealed class PlayerNode : Node
{
    private OctreeChunkStreamer? _streamer;
    private EntityManager? _entityManager;
    private PlayerScriptHost? _scriptHost;
    private PlayerScriptContext? _scriptContext;
    private readonly string _controllerInstanceId = Guid.NewGuid().ToString("N");
    private int _controllerNamespaceGeneration;
    private float _stepSmoothOffset;
    private float _currentEyeHeight = 1.56f;

    public string PlayerId { get; }

    // Physical transform & collider properties (engine state)
    public Vector3 Position { get; set; } = new(24f, 12f, 24f);
    public Vector3 Velocity { get; set; } = Vector3.Zero;
    public float Yaw { get; set; } = -0.65f;
    public float Pitch { get; set; } = -0.12f;

    public float Radius { get; set; } = 0.34f;
    public float Height { get; set; } = 1.75f;
    public float TargetEyeHeight { get; set; } = 1.56f;

    // Movement defaults populated from engine.toml (freely overridable by scripts/player.lua)
    public float WalkSpeed { get; set; } = 4.7f;
    public float SprintMultiplier { get; set; } = 1.2f;
    public float GroundAccel { get; set; } = 10.0f;
    public float GroundFriction { get; set; } = 5.2f;
    public float AirAccel { get; set; } = 12.0f;
    public float AirWishRatio { get; set; } = 0.35f;
    public float BhopMaxSpeed { get; set; } = 1.60f;
    public float BhopForwardGain { get; set; } = 0.035f;
    public float FlySpeed { get; set; } = 14f;
    public float JumpHeight { get; set; } = 1.45f;
    public float Gravity { get; set; } = 24f;
    public float StepHeight { get; set; } = 1.05f;

    // Engine collider & fluid sensor readouts
    public bool IsGrounded { get; private set; }
    public bool HitWall { get; private set; }
    public bool HitCeiling { get; private set; }
    public bool IsInFluid { get; private set; }
    public bool IsHeadInFluid { get; private set; }
    public float SubmersionDepth { get; private set; }
    public string? FluidBlockId { get; private set; }
    public int FluidViscosity { get; private set; } = 1;
    public float FluidDamagePerSec { get; private set; }

    // Gameplay state flags driven by Lua script
    public bool IsFlying { get; set; }
    public bool IsCrouching { get; set; }
    public bool IsSprinting { get; set; }
    public string ModeLabel { get; set; } = "Standing";

    // Gameplay resources. The movement controller owns the simulation (drain,
    // regen, gating) so prediction replays identically; Core.Stamina mirrors
    // these into Core.Vitals for HUD, sync and persistence.
    public float Stamina { get; set; } = 100f;
    public float MaxStamina { get; set; } = 100f;
    public float StaminaRegen { get; set; } = 14f;
    /// <summary>Scales the tuned walk speed (1.0 = 100% of engine.toml tuning).</summary>
    public float MoveSpeedScale { get; set; } = 1f;
    /// <summary>Scales the tuned jump height (1.0 = 100% of engine.toml tuning).</summary>
    public float JumpHeightScale { get; set; } = 1f;

    public bool HasLuaScript => _scriptHost is not null && _scriptHost.IsLoaded;
    public bool HasScriptedMovement => _scriptHost is { HasOperationalUpdate: true };
    public bool SupportsStateSnapshot => _scriptHost is { SupportsStateSnapshot: true };
    public PlayerScriptContext ScriptContext => _scriptContext ??= new PlayerScriptContext(this);

    /// <summary>Captures the controller's internal simulation state for replay after reconciliation.</summary>
    public Table? CaptureControllerState() => _scriptHost?.CaptureState(ScriptContext);

    /// <summary>Restores a controller-state snapshot produced by <see cref="CaptureControllerState"/>.</summary>
    public bool RestoreControllerState(Table? state)
        => state is not null && _scriptHost is not null && _scriptHost.RestoreState(ScriptContext, state);

    /// <summary>
    /// Applies authoritative movement state before replaying unacknowledged inputs.
    /// Engine state only; controller state is restored separately by the script.
    /// </summary>
    public void ApplyAuthoritativeMovementState(
        Vector3 position,
        Vector3 velocity,
        float yaw,
        float pitch,
        byte movementFlags,
        float? height = null,
        float? eyeHeight = null)
    {
        Position = position;
        Velocity = velocity;
        Yaw = float.IsFinite(yaw) ? yaw : Yaw;
        Pitch = float.IsFinite(pitch) ? Math.Clamp(pitch, -1.52f, 1.52f) : Pitch;
        // Collider dimensions are controller-defined (custom scripts may not use the bundled
        // standing/crouching values), so prefer the authoritative snapshot when it carries them.
        if (height is float h && float.IsFinite(h) && h > 0f)
            Height = h;
        if (eyeHeight is float eh && float.IsFinite(eh) && eh > 0f)
            TargetEyeHeight = eh;
        IsGrounded = (movementFlags & 1) != 0;
        IsFlying = (movementFlags & 2) != 0;
        IsCrouching = (movementFlags & 4) != 0;
        IsSprinting = (movementFlags & 8) != 0;
        HitWall = (movementFlags & 16) != 0;
        HitCeiling = (movementFlags & 32) != 0;
        RefreshFluidSensor();
        SyncCameraChild();
    }

    public PlayerNode(string playerId)
    {
        PlayerId = string.IsNullOrWhiteSpace(playerId) ? "Player01" : playerId.Trim();
        Name = PlayerId;
    }

    public void ApplySettings(EngineSettings settings)
    {
        if (settings is null) return;
        WalkSpeed = settings.WalkSpeed;
        SprintMultiplier = settings.SprintMultiplier;
        GroundAccel = settings.GroundAccel;
        GroundFriction = settings.GroundFriction;
        AirAccel = settings.AirAccel;
        AirWishRatio = settings.AirWishRatio;
        BhopMaxSpeed = settings.BhopMaxSpeed;
        BhopForwardGain = settings.BhopForwardGain;
        FlySpeed = settings.FlySpeed;
        JumpHeight = settings.JumpHeight;
        Gravity = settings.Gravity;
        StepHeight = settings.StepHeight;
    }

    public void BindWorld(
        OctreeChunkStreamer? streamer,
        LuaState? lua = null,
        EngineSettings? settings = null,
        string? scriptPathOverride = null,
        string? controllerNamespaceKey = null,
        string? controllerSource = null,
        bool loadController = true)
    {
        _streamer = streamer;
        if (settings is not null)
            ApplySettings(settings);

        _scriptContext ??= new PlayerScriptContext(this);

        if (lua is not null)
            ReleaseScript();
        if (lua is not null && loadController)
        {
            string scriptPath = !string.IsNullOrWhiteSpace(scriptPathOverride)
                ? scriptPathOverride
                : (settings?.PlayerScript ?? "Core/Player.lua");
            string namespaceKey = $"{_controllerInstanceId}_{++_controllerNamespaceGeneration}_{controllerNamespaceKey ?? PlayerId}";
            _scriptHost = controllerSource is null
                ? PlayerScriptHost.TryLoadFromVfs(lua, PlayerId, scriptPath, namespaceKey)
                : PlayerScriptHost.TryLoadFromSource(lua, PlayerId, controllerSource, $"scripts/{scriptPath}", namespaceKey);
            _scriptHost?.InvokeInit(_scriptContext);
        }

        _currentEyeHeight = TargetEyeHeight;
        RefreshFluidSensor();
    }

    public bool BindLuaSource(
        LuaState lua,
        string sourceCode,
        string label = "player.lua",
        string? controllerNamespaceKey = null)
    {
        _scriptContext ??= new PlayerScriptContext(this);
        ReleaseScript();
        string namespaceKey = $"{_controllerInstanceId}_{++_controllerNamespaceGeneration}_{controllerNamespaceKey ?? PlayerId}";
        _scriptHost = PlayerScriptHost.TryLoadFromSource(lua, PlayerId, sourceCode, label, namespaceKey);
        if (_scriptHost is null)
            return false;

        _scriptHost.InvokeInit(_scriptContext);
        _currentEyeHeight = TargetEyeHeight;
        return true;
    }

    /// <summary>
    /// Releases the controller script and its private Lua namespace. Called after disconnect
    /// callbacks have finished so session-owned script state does not accumulate in the host VM.
    /// </summary>
    public void ReleaseScript()
    {
        _scriptHost?.Dispose();
        _scriptHost = null;
    }

    public void Step(PlayerInputSnapshot input, float dt)
    {
        if (input is null || dt <= 0f)
            return;

        _scriptContext ??= new PlayerScriptContext(this);

        bool hasOperationalController = _scriptHost is { HasOperationalUpdate: true };
        bool updateFailed = false;
        if (hasOperationalController)
        {
            if (!_scriptHost!.InvokeUpdate(_scriptContext, input, dt))
                updateFailed = true;
        }

        // Fallback only when no operational controller exists at step entry. If an update
        // was attempted and failed part-way through, do not run the fallback this step,
        // avoiding double movement from the partial scripted update.
        if (!hasOperationalController)
        {
            // Minimal fallback only if no scripts/player.lua is mounted
            FallbackUpdate(input, dt);
        }
        else if (updateFailed)
        {
            // The controller disabled itself; later steps use the fallback via HasScriptedMovement.
        }

        // Smooth visual step-up damping and crouch eye-height interpolation
        float eyeLerp = 1f - MathF.Exp(-14f * dt);
        _currentEyeHeight += (TargetEyeHeight - _currentEyeHeight) * eyeLerp;

        float stepDecay = MathF.Exp(-18f * dt);
        _stepSmoothOffset *= stepDecay;
        if (MathF.Abs(_stepSmoothOffset) < 0.001f)
            _stepSmoothOffset = 0f;

        SyncCameraChild();
    }

    public void BindEntityManager(EntityManager? entityManager)
    {
        _entityManager = entityManager;
    }

    public bool MoveAndSlide(float dt, float stepHeight)
    {
        if (_streamer is null && _entityManager is null)
        {
            Position += Velocity * dt;
            return false;
        }

        var result = OctreeCollider.MoveAndSlide(
            _streamer,
            Position,
            Velocity,
            Radius,
            Height,
            stepHeight,
            IsGrounded,
            dt,
            _entityManager,
            eyeHeight: TargetEyeHeight);

        Position = result.Position;
        Velocity = result.Velocity;
        IsGrounded = result.IsGrounded;
        HitWall = result.HitWall;
        HitCeiling = result.HitCeiling;

        if (result.StepUpDelta > 0.01f)
            _stepSmoothOffset = Math.Clamp(_stepSmoothOffset - result.StepUpDelta, -1.1f, 0f);

        ApplyFluidProbe(result.Fluid);
        return IsGrounded;
    }

    public void MoveNoClip(Vector3 delta)
    {
        Position += delta;
        IsGrounded = false;
        HitWall = false;
        HitCeiling = false;
        _stepSmoothOffset = 0f;
        RefreshFluidSensor();
    }

    public float SampleGroundY(float worldX, float worldZ)
        => _streamer?.SampleTerrainHeightAt(worldX, worldZ) ?? 8f;

    public void SnapToGround()
    {
        float groundY = SampleGroundY(Position.X, Position.Z);
        Position = new Vector3(Position.X, MathF.Max(groundY + 0.05f, OctreeBiomeTerrainGenerator.SeaLevel + 0.2f), Position.Z);
        Velocity = Vector3.Zero;
        _stepSmoothOffset = 0f;
        RefreshFluidSensor();
        SyncCameraChild();
    }

    public Vector3 GetVisualEyePosition()
        => GetVisualEyePosition(Position);

    /// <summary>Eye position for a (possibly interpolated) feet position, keeping presentation separate from simulation.</summary>
    public Vector3 GetVisualEyePosition(Vector3 feetPosition)
        => new(feetPosition.X, feetPosition.Y + _currentEyeHeight + _stepSmoothOffset, feetPosition.Z);

    internal (float EyeHeight, float StepOffset) CapturePresentationState()
        => (_currentEyeHeight, _stepSmoothOffset);

    internal void RestorePresentationState((float EyeHeight, float StepOffset) state)
    {
        _currentEyeHeight = state.EyeHeight;
        _stepSmoothOffset = state.StepOffset;
        SyncCameraChild();
    }

    public Vector3 GetLookDirection()
    {
        var dir = new Vector3(
            MathF.Cos(Pitch) * MathF.Cos(Yaw),
            MathF.Sin(Pitch),
            MathF.Cos(Pitch) * MathF.Sin(Yaw));
        return Vector3.Normalize(dir);
    }

    private void RefreshFluidSensor()
    {
        if (_streamer is null)
        {
            ApplyFluidProbe(default);
            return;
        }

        ApplyFluidProbe(OctreeCollider.SampleFluid(_streamer, Position, Height, TargetEyeHeight));
    }

    private void ApplyFluidProbe(FluidProbeResult fluid)
    {
        IsInFluid = fluid.IsInFluid;
        IsHeadInFluid = fluid.IsHeadInFluid;
        SubmersionDepth = fluid.SubmersionDepth;
        FluidBlockId = fluid.FluidBlockId;
        FluidViscosity = fluid.Viscosity > 0 ? fluid.Viscosity : 1;
        FluidDamagePerSec = fluid.DamagePerSec;
    }

    private void SyncCameraChild()
    {
        if (FindChild("Camera", recursive: false) is CameraNode cam)
        {
            var eye = GetVisualEyePosition();
            cam.Position = eye;
            cam.Target = eye + GetLookDirection();
            cam.Up = Vector3.UnitY;
        }
    }

    private void FallbackUpdate(PlayerInputSnapshot input, float dt)
    {
        if (input.captured)
        {
            Yaw += input.mouse_dx * input.mouse_sensitivity;
            Pitch = Math.Clamp(Pitch + (input.mouse_dy * input.mouse_sensitivity * (input.invert_y ? 1f : -1f)), -1.52f, 1.52f);
        }

        if (input.edit_mode)
        {
            var fwd = GetLookDirection();
            var right = Vector3.Normalize(Vector3.Cross(fwd, Vector3.UnitY));
            var move = (fwd * input.forward) + (right * input.strafe);
            if (input.jump_down) move += Vector3.UnitY;
            if (input.crouch_down) move -= Vector3.UnitY;
            if (move.LengthSquared() > 1e-6f)
                MoveNoClip(Vector3.Normalize(move) * (FlySpeed * (input.sprint_down ? SprintMultiplier : 1f) * dt));
            IsFlying = true;
            ModeLabel = "Edit Fly";
            return;
        }

        var flatFwd = new Vector3(MathF.Cos(Yaw), 0f, MathF.Sin(Yaw));
        var flatRight = new Vector3(-flatFwd.Z, 0f, flatFwd.X);
        var wish = (flatFwd * input.forward) + (flatRight * input.strafe);
        if (wish.LengthSquared() > 1f) wish = Vector3.Normalize(wish);

        float spd = WalkSpeed * MoveSpeedScale * (input.sprint_down ? SprintMultiplier : 1f);
        if (input.crouch_down) spd *= 0.52f;
        float vy = Velocity.Y - (Gravity * dt);
        if (IsGrounded && (input.jump_down || input.jump_pressed))
            vy = MathF.Sqrt(2f * Gravity * JumpHeight * JumpHeightScale);

        Velocity = new Vector3(wish.X * spd, vy, wish.Z * spd);
        IsFlying = false;
        MoveAndSlide(dt, StepHeight);
        ModeLabel = IsGrounded ? "Walking" : "Air";
    }
}

public sealed class CameraNode : Node
{
    public Vector3 Position { get; set; }
    public Vector3 Target { get; set; }
    public Vector3 Up { get; set; } = Vector3.UnitY;

    public CameraNode() => Name = "Camera";
}

public sealed class NPCManagerNode : Node
{
    public NPCManagerNode() => Name = "NPCManager";
}

public sealed class NPCsNode : Node
{
    public NPCsNode() => Name = "NPCs";
}

public sealed class NPCNode : Node
{
    public string NpcId { get; }

    public NPCNode(string npcId)
    {
        NpcId = string.IsNullOrWhiteSpace(npcId) ? "NPC01" : npcId.Trim();
        Name = NpcId;
    }
}
