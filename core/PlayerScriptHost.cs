/**
 * Copyright (C) 2026 Theros <https://github.com/therosin>
 *
 * This file is part of LunarRay.
 *
 * LunarRay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * LunarRay is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with LunarRay.  If not, see <https://www.gnu.org/licenses/>.
 */

using System.Numerics;
using LunarRay.Core.World;
using LunarRay.FileSystem;
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Core;

/// <summary>
/// Frame input snapshot passed from the engine host into scripts/player.lua: on_update(player, input, dt).
/// </summary>
[MoonSharpUserData]
public sealed class PlayerInputSnapshot
{
    public float forward { get; set; }
    public float strafe { get; set; }
    public bool jump_down { get; set; }
    public bool jump_pressed { get; set; }
    public bool crouch_down { get; set; }
    public bool sprint_down { get; set; }
    public bool fly_toggle_pressed { get; set; }
    public float mouse_dx { get; set; }
    public float mouse_dy { get; set; }
    public float mouse_sensitivity { get; set; } = 0.0024f;
    public bool invert_y { get; set; }
    public bool captured { get; set; }
    public bool edit_mode { get; set; }
}

/// <summary>
/// Lua-facing handle for a PlayerNode entity.
/// Exposes fast engine collision/fluid primitives while letting Lua own all gameplay movement logic.
/// </summary>
[MoonSharpUserData]
public sealed class PlayerScriptContext
{
    private static readonly Logger _logger = new("PlayerLua");
    private readonly PlayerNode _player;

    public PlayerScriptContext(PlayerNode player)
    {
        _player = player ?? throw new ArgumentNullException(nameof(player));
    }

    public string id => _player.PlayerId;

    // Position (feet)
    public float x { get => _player.Position.X; set => _player.Position = new Vector3(value, _player.Position.Y, _player.Position.Z); }
    public float y { get => _player.Position.Y; set => _player.Position = new Vector3(_player.Position.X, value, _player.Position.Z); }
    public float z { get => _player.Position.Z; set => _player.Position = new Vector3(_player.Position.X, _player.Position.Y, value); }

    // Velocity
    public float vx { get => _player.Velocity.X; set => _player.Velocity = new Vector3(value, _player.Velocity.Y, _player.Velocity.Z); }
    public float vy { get => _player.Velocity.Y; set => _player.Velocity = new Vector3(_player.Velocity.X, value, _player.Velocity.Z); }
    public float vz { get => _player.Velocity.Z; set => _player.Velocity = new Vector3(_player.Velocity.X, _player.Velocity.Y, value); }

    // Look angles (radians)
    public float yaw { get => _player.Yaw; set => _player.Yaw = value; }
    public float pitch { get => _player.Pitch; set => _player.Pitch = Math.Clamp(value, -1.52f, 1.52f); }

    // Collider & camera dimensions
    public float radius { get => _player.Radius; set => _player.Radius = Math.Clamp(value, 0.12f, 1.5f); }
    public float height { get => _player.Height; set => _player.Height = Math.Clamp(value, 0.5f, 4.0f); }
    public float eye_height { get => _player.TargetEyeHeight; set => _player.TargetEyeHeight = Math.Clamp(value, 0.3f, 3.8f); }

    // Engine settings defaults (overridable by Lua!)
    public float walk_speed { get => _player.WalkSpeed; set => _player.WalkSpeed = Math.Clamp(value, 0.5f, 50f); }
    public float sprint_multiplier { get => _player.SprintMultiplier; set => _player.SprintMultiplier = Math.Clamp(value, 1f, 10f); }
    public float ground_accel { get => _player.GroundAccel; set => _player.GroundAccel = Math.Clamp(value, 1f, 40f); }
    public float ground_friction { get => _player.GroundFriction; set => _player.GroundFriction = Math.Clamp(value, 0f, 30f); }
    public float air_accel { get => _player.AirAccel; set => _player.AirAccel = Math.Clamp(value, 0f, 40f); }
    public float air_wish_ratio { get => _player.AirWishRatio; set => _player.AirWishRatio = Math.Clamp(value, 0.05f, 1f); }
    public float bhop_max_speed { get => _player.BhopMaxSpeed; set => _player.BhopMaxSpeed = Math.Clamp(value, 1f, 4f); }
    public float bhop_forward_gain { get => _player.BhopForwardGain; set => _player.BhopForwardGain = Math.Clamp(value, 0f, 0.2f); }
    public float fly_speed { get => _player.FlySpeed; set => _player.FlySpeed = Math.Clamp(value, 1f, 120f); }
    public float jump_height { get => _player.JumpHeight; set => _player.JumpHeight = Math.Clamp(value, 0.2f, 12f); }
    public float gravity { get => _player.Gravity; set => _player.Gravity = Math.Clamp(value, 1f, 100f); }
    public float step_height { get => _player.StepHeight; set => _player.StepHeight = Math.Clamp(value, 0f, 1.5f); }

    // Physics & fluid sensors (updated by engine collider)
    public bool is_grounded => _player.IsGrounded;
    public bool is_in_fluid => _player.IsInFluid;
    public bool is_head_in_fluid => _player.IsHeadInFluid;
    public float submersion => _player.SubmersionDepth;
    public string fluid_id => _player.FluidBlockId ?? string.Empty;
    public int fluid_viscosity => _player.FluidViscosity;
    public float fluid_damage => _player.FluidDamagePerSec;
    public bool hit_wall => _player.HitWall;
    public bool hit_ceiling => _player.HitCeiling;

    // Gameplay state flags (driven by Lua)
    public bool is_flying { get => _player.IsFlying; set => _player.IsFlying = value; }
    public bool is_crouching { get => _player.IsCrouching; set => _player.IsCrouching = value; }
    public bool is_sprinting { get => _player.IsSprinting; set => _player.IsSprinting = value; }
    public string mode_label { get => _player.ModeLabel; set => _player.ModeLabel = string.IsNullOrWhiteSpace(value) ? "Explore" : value; }

    // Gameplay resources (controller-owned; mirrored by Core.Stamina)
    public float stamina
    {
        get => _player.Stamina;
        set => _player.Stamina = float.IsFinite(value) ? Math.Clamp(value, 0f, Math.Max(0f, _player.MaxStamina)) : _player.Stamina;
    }
    public float stamina_max
    {
        get => _player.MaxStamina;
        set
        {
            if (!float.IsFinite(value)) return;
            _player.MaxStamina = Math.Clamp(value, 1f, 10000f);
            if (_player.Stamina > _player.MaxStamina) _player.Stamina = _player.MaxStamina;
        }
    }
    public float stamina_regen
    {
        get => _player.StaminaRegen;
        set { if (float.IsFinite(value)) _player.StaminaRegen = Math.Clamp(value, 0f, 1000f); }
    }
    public float move_speed_scale
    {
        get => _player.MoveSpeedScale;
        set { if (float.IsFinite(value)) _player.MoveSpeedScale = Math.Clamp(value, 0.1f, 10f); }
    }
    public float jump_height_scale
    {
        get => _player.JumpHeightScale;
        set { if (float.IsFinite(value)) _player.JumpHeightScale = Math.Clamp(value, 0.1f, 10f); }
    }

    /// <summary>Current stamina as simulated by this controller.</summary>
    public float GetStamina() => _player.Stamina;

    /// <summary>Restores stamina to the current cap (respawn).</summary>
    public void RefillStamina() => _player.Stamina = _player.MaxStamina;

    /// <summary>
    /// Applies stat-driven resource configuration. Called by Core.Stamina from
    /// Core.Stats so max/regen/speed bonuses reach the controller.
    /// </summary>
    public void ConfigureResources(float maxStamina, float staminaRegen, float moveSpeedScale, float jumpHeightScale)
    {
        if (!float.IsFinite(maxStamina) || !float.IsFinite(staminaRegen)
            || !float.IsFinite(moveSpeedScale) || !float.IsFinite(jumpHeightScale))
            throw new ScriptRuntimeException("Resource configuration must be finite.");
        _player.MaxStamina = Math.Clamp(maxStamina, 1f, 10000f);
        _player.StaminaRegen = Math.Clamp(staminaRegen, 0f, 1000f);
        _player.MoveSpeedScale = Math.Clamp(moveSpeedScale, 0.1f, 10f);
        _player.JumpHeightScale = Math.Clamp(jumpHeightScale, 0.1f, 10f);
        if (_player.Stamina > _player.MaxStamina) _player.Stamina = _player.MaxStamina;
    }


    /// <summary>
    /// Executes engine octree collision sweep with sloped-surface traversal and auto step-up.
    /// </summary>
    public bool move_and_slide(float dt, float? customStepHeight = null)
        => _player.MoveAndSlide(dt, customStepHeight ?? _player.StepHeight);

    /// <summary>
    /// Moves freely without terrain collision (used for Edit Mode and Fly Mode) while updating fluid sensors.
    /// </summary>
    public void move_noclip(float dx, float dy, float dz)
        => _player.MoveNoClip(new Vector3(dx, dy, dz));

    public float sample_ground_y(float wx, float wz)
        => _player.SampleGroundY(wx, wz);

    public void snap_to_ground()
        => _player.SnapToGround();

    public void log(string message)
    {
        if (!string.IsNullOrWhiteSpace(message))
            _logger.LogInfo($"[{_player.PlayerId}] {message}");
    }
}

/// <summary>
/// Compiles and hosts an external Lua entity script (e.g. scripts/player.lua) inside an isolated LuaNamespace.
/// </summary>
public sealed class PlayerScriptHost : IDisposable
{
    private static readonly Logger _logger = new("PlayerScriptHost");

    private readonly LuaState _lua;
    private readonly string _namespaceName;
    private bool _hasOnInit;
    private bool _hasOnUpdate;
    private bool _hasCaptureState;
    private bool _hasRestoreState;
    private bool _disposed;

    public string ScriptPath { get; }
    public string NamespaceName => _namespaceName;
    public bool IsLoaded => !_disposed && (_hasOnUpdate || _hasOnInit);

    /// <summary>
    /// True when the controller can snapshot and restore its own simulation state, which is required
    /// for authoritative input replay after reconciliation.
    /// </summary>
    public bool SupportsStateSnapshot => _hasCaptureState && _hasRestoreState;

    /// <summary>
    /// True when the controller defines an operational on_update handler. Init-only or disabled
    /// controllers are not operational movement controllers.
    /// </summary>
    public bool HasOperationalUpdate => _hasOnUpdate;

    private PlayerScriptHost(LuaState lua, string namespaceName, string scriptPath, bool hasOnInit, bool hasOnUpdate, bool hasCaptureState, bool hasRestoreState)
    {
        _lua = lua;
        _namespaceName = namespaceName;
        ScriptPath = scriptPath;
        _hasOnInit = hasOnInit;
        _hasOnUpdate = hasOnUpdate;
        _hasCaptureState = hasCaptureState;
        _hasRestoreState = hasRestoreState;
    }

    public static PlayerScriptHost? TryLoadFromVfs(
        LuaState lua,
        string playerId,
        string scriptPath = "Core/Player.lua",
        string? namespaceKey = null)
    {
        if (lua is null || string.IsNullOrWhiteSpace(scriptPath))
            return null;

        try
        {
            var scriptsVfs = LuaFSBinder.UseVFS("scripts");
            if (scriptsVfs is null || !scriptsVfs.Exists(scriptPath))
            {
                _logger.LogWarning($"Player script '{scriptPath}' not found in 'scripts' VFS.");
                return null;
            }

            string code = scriptsVfs.ReadAllText(scriptPath);
            return TryLoadFromSource(lua, playerId, code, $"scripts/{scriptPath}", namespaceKey);
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Player script '{scriptPath}' could not be read from 'scripts' VFS: {ex.Message}");
            return null;
        }
    }

    [LuaBindingGroup("Player script context")]
    [LuaBindingType(typeof(PlayerScriptContext))]
    [LuaBindingType(typeof(PlayerInputSnapshot))]
    public static PlayerScriptHost? TryLoadFromSource(
        LuaState lua,
        string playerId,
        string sourceCode,
        string label = "player.lua",
        string? namespaceKey = null)
    {
        if (lua is null || string.IsNullOrWhiteSpace(sourceCode))
            return null;

        string nsName = BuildNamespaceName(playerId, namespaceKey);
        try
        {
            lua.RegisterType<PlayerScriptContext>();
            lua.RegisterType<PlayerInputSnapshot>();

            // Always start from a fresh environment: reusing globals from a previous load would
            // leave stale callbacks (for example on_capture_state) visible to the replacement script.
            lua.RemoveNamespace(nsName);
            var ns = lua.GetNamespace(nsName);
            using var scope = lua.OwnNamespaceResources(nsName);
            ns.DoString(sourceCode, label);

            bool hasInit = ns.IsFunction("on_init");
            bool hasUpdate = ns.IsFunction("on_update");
            if (!hasInit && !hasUpdate)
            {
                _logger.LogWarning($"Player script '{label}' defines neither 'on_init' nor 'on_update'.");
                lua.RemoveNamespace(nsName);
                return null;
            }

            bool hasCapture = ns.IsFunction("on_capture_state");
            bool hasRestore = ns.IsFunction("on_restore_state");

            _logger.LogInfo($"Loaded player script '{label}' into namespace '{nsName}'.");
            return new PlayerScriptHost(lua, nsName, label, hasInit, hasUpdate, hasCapture, hasRestore);
        }
        catch (Exception ex)
        {
            // Roll back the partially-initialized namespace so a failed load cannot retain globals.
            try { lua.RemoveNamespace(nsName); }
            catch { /* Preserve the original load error. */ }
            _logger.LogError($"Failed to load player script '{label}': {ex.Message}");
            return null;
        }
    }

    public void InvokeInit(PlayerScriptContext ctx)
    {
        if (_disposed || !_hasOnInit)
            return;

        try
        {
            using var scope = _lua.OwnNamespaceResources(_namespaceName);
            _lua.CallFunction("on_init", _namespaceName, ctx);
        }
        catch (Exception ex)
        {
            _logger.LogError($"Player script on_init failed: {ex.Message}");
            _hasOnInit = false;
        }
    }

    public bool InvokeUpdate(PlayerScriptContext ctx, PlayerInputSnapshot input, float dt)
    {
        if (_disposed || !_hasOnUpdate)
            return false;

        try
        {
            using var scope = _lua.OwnNamespaceResources(_namespaceName);
            _lua.CallFunction("on_update", _namespaceName, ctx, input, dt);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError($"Player script on_update failed: {ex.Message}");
            _hasOnUpdate = false;
            return false;
        }
    }

    /// <summary>
    /// Returns an independent snapshot of the controller's internal simulation state, or null when
    /// the script does not implement <c>on_capture_state</c>.
    /// </summary>
    public Table? CaptureState(PlayerScriptContext ctx)
    {
        if (_disposed || !_hasCaptureState)
            return null;

        try
        {
            using var scope = _lua.OwnNamespaceResources(_namespaceName);
            var value = _lua.CallFunction("on_capture_state", _namespaceName, ctx);
            return value.Type == DataType.Table ? value.Table : null;
        }
        catch (Exception ex)
        {
            _logger.LogError($"Player script on_capture_state failed: {ex.Message}");
            _hasCaptureState = false;
            return null;
        }
    }

    /// <summary>
    /// Restores a controller-state snapshot produced by <see cref="CaptureState"/>.
    /// </summary>
    public bool RestoreState(PlayerScriptContext ctx, Table state)
    {
        if (_disposed || !_hasRestoreState || state is null)
            return false;

        try
        {
            using var scope = _lua.OwnNamespaceResources(_namespaceName);
            _lua.CallFunction("on_restore_state", _namespaceName, ctx, state);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError($"Player script on_restore_state failed: {ex.Message}");
            _hasRestoreState = false;
            return false;
        }
    }

    /// <summary>
    /// Releases this controller's private Lua namespace. Call after disconnect callbacks have run,
    /// or when a load fails after the namespace was created.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _hasOnInit = false;
        _hasOnUpdate = false;
        _hasCaptureState = false;
        _hasRestoreState = false;

        if (LuaMainThread.IsMainThread)
        {
            ReleaseNamespace();
            return;
        }

        // Transport callbacks can arrive off the Lua thread. Queue the release in order after any
        // pending leave callback instead of leaving the namespace registered until shutdown.
        LuaMainThread.Post(ReleaseNamespace);
    }

    private void ReleaseNamespace()
    {
        try
        {
            _lua.RemoveNamespace(_namespaceName);
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Failed to release player script namespace '{_namespaceName}': {ex.Message}");
        }
    }

    private static string BuildNamespaceName(string playerId, string? namespaceKey)
    {
        string key = string.IsNullOrWhiteSpace(namespaceKey)
            ? $"entity_{playerId}"
            : $"entity_{namespaceKey}";
        var chars = key.Select(static c => char.IsLetterOrDigit(c) || c == '_' ? c : '_').ToArray();
        return new string(chars);
    }
}
