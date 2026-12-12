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
using MoonSharp.Interpreter;

namespace LunarRay.Core.Networking;

/// <summary>
/// Fixed-step local movement prediction with sequence-numbered reconciliation.
///
/// The render loop is frame-driven; movement simulation always advances in fixed steps using the
/// same dt as the authoritative server. Inputs are recorded with an optional controller-state
/// snapshot so that after an authoritative correction the client can restore the server's state and
/// replay every unacknowledged step through the very same Lua controller.
/// </summary>
public sealed class LocalPlayerPrediction
{
    private const int MaxHistorySteps = 180;
    // Bounded reliable-edge retention. Acks are reliable-ordered; this cap only prevents a
    // pathological loss/ack failure from growing memory forever. Beyond this window, delivery is
    // not guaranteed.
    private const int MaxPendingEdgeIds = 128;
    private static readonly Logger _logger = new("Prediction");

    private readonly List<StepRecord> _history = new();
    private readonly SortedSet<uint> _pendingJumpEdges = new();
    private readonly SortedSet<uint> _pendingFlyEdges = new();
    private float _accumulator;
    private float _pendingMouseX;
    private float _pendingMouseY;
    private bool _pendingJumpPressed;
    private bool _pendingFlyToggle;
    private uint _sequence;
    private Vector3 _previousPosition;
    private bool _loggedMissingReplaySupport;
    private bool _loggedDesync;
    private bool _loggedEdgeRetentionLimit;
    private uint _lastReconciledServerStep;
    private uint _lastAcceptedAckSequence;

    public LocalPlayerPrediction(PlayerNode player, float stepDt)
    {
        ArgumentNullException.ThrowIfNull(player);
        if (!float.IsFinite(stepDt) || stepDt <= 0f)
            throw new ArgumentOutOfRangeException(nameof(stepDt));

        Player = player;
        StepDt = stepDt;
        _previousPosition = player.Position;
    }

    public PlayerNode Player { get; }
    public float StepDt { get; }
    public Vector3 PreviousPosition => _previousPosition;

    /// <summary>0..1 progress toward the next fixed step, for presentation-only interpolation.</summary>
    public float StepAlpha => Math.Clamp(_accumulator / StepDt, 0f, 1f);
    public uint LastSequence => _sequence;
    public int PendingStepCount => _history.Count;
    public IReadOnlyList<uint> PendingSequences => _history.ConvertAll(static r => r.Sequence);
    public IReadOnlyList<uint> PendingJumpEdgeIds => _pendingJumpEdges.ToArray();
    public IReadOnlyList<uint> PendingFlyEdgeIds => _pendingFlyEdges.ToArray();

    /// <summary>
    /// Advances prediction by one render frame. At most a bounded number of fixed steps run;
    /// frame time beyond that is dropped rather than replayed as a catch-up burst.
    /// </summary>
    public void Advance(float frameDt, PlayerInputSnapshot live, Action<PlayerInputCommand>? send)
    {
        ArgumentNullException.ThrowIfNull(live);

        if (!live.captured)
        {
            _pendingMouseX = 0f;
            _pendingMouseY = 0f;
            _pendingJumpPressed = false;
            _pendingFlyToggle = false;
        }
        else
        {
            _pendingMouseX += live.mouse_dx;
            _pendingMouseY += live.mouse_dy;
            _pendingJumpPressed |= live.jump_pressed;
            _pendingFlyToggle |= live.fly_toggle_pressed;
        }

        float frame = float.IsFinite(frameDt) ? Math.Clamp(frameDt, 0f, 0.25f) : 0f;
        _accumulator = MathF.Min(_accumulator + frame, StepDt * 5f);

        int steps = 0;
        while (_accumulator >= StepDt && steps < 5)
        {
            var stepInput = new PlayerInputSnapshot
            {
                forward = live.forward,
                strafe = live.strafe,
                jump_down = live.jump_down,
                jump_pressed = _pendingJumpPressed,
                crouch_down = live.crouch_down,
                sprint_down = live.sprint_down,
                fly_toggle_pressed = _pendingFlyToggle,
                mouse_dx = _pendingMouseX,
                mouse_dy = _pendingMouseY,
                mouse_sensitivity = live.mouse_sensitivity,
                invert_y = live.invert_y,
                captured = live.captured,
                edit_mode = live.edit_mode,
            };

            _pendingJumpPressed = false;
            _pendingFlyToggle = false;
            _pendingMouseX = 0f;
            _pendingMouseY = 0f;

            RunStep(stepInput, send);
            _accumulator -= StepDt;
            steps++;
        }
    }

    private void RunStep(PlayerInputSnapshot input, Action<PlayerInputCommand>? send)
    {
        uint sequence = ++_sequence;
        Table? stateBefore = Player.SupportsStateSnapshot ? Player.CaptureControllerState() : null;
        float yawBefore = Player.Yaw;
        float pitchBefore = Player.Pitch;
        float heightBefore = Player.Height;
        float eyeHeightBefore = Player.TargetEyeHeight;

        _previousPosition = Player.Position;
        Player.Step(input, StepDt);

        var replayInput = new PlayerInputSnapshot
        {
            forward = input.forward,
            strafe = input.strafe,
            jump_down = input.jump_down,
            jump_pressed = input.jump_pressed,
            crouch_down = input.crouch_down,
            sprint_down = input.sprint_down,
            fly_toggle_pressed = input.fly_toggle_pressed,
            mouse_dx = input.mouse_dx,
            mouse_dy = input.mouse_dy,
            mouse_sensitivity = input.mouse_sensitivity,
            invert_y = input.invert_y,
            captured = input.captured,
            edit_mode = input.edit_mode,
        };

        _history.Add(new StepRecord(sequence, replayInput, stateBefore, yawBefore, pitchBefore, heightBefore, eyeHeightBefore));
        if (_history.Count > MaxHistorySteps)
            _history.RemoveRange(0, _history.Count - MaxHistorySteps);

        bool networked = send is not null;
        if (networked)
        {
            if (input.jump_pressed)
                AddPendingEdge(_pendingJumpEdges, sequence);
            if (input.fly_toggle_pressed)
                AddPendingEdge(_pendingFlyEdges, sequence);
        }

        // Authority starts from the same pre-step aim and passes the original look input to
        // the controller, rather than applying the controller's resulting aim twice.
        var command = new PlayerInputCommand(
            sequence,
            input.forward,
            input.strafe,
            yawBefore,
            pitchBefore,
            input.jump_down,
            input.sprint_down,
            input.crouch_down,
            StepDt,
            input.jump_pressed,
            input.fly_toggle_pressed,
            networked && _pendingJumpEdges.Count > 0 ? _pendingJumpEdges.ToArray() : null,
            networked && _pendingFlyEdges.Count > 0 ? _pendingFlyEdges.ToArray() : null,
            input.mouse_dx, input.mouse_dy, input.mouse_sensitivity, input.invert_y, input.captured);

        send?.Invoke(command);

        if (networked)
        {
            RemoveAcknowledgedEdges(_pendingJumpEdges, command.AcknowledgedJumpEdgeIds);
            RemoveAcknowledgedEdges(_pendingFlyEdges, command.AcknowledgedFlyEdgeIds);
        }
    }

    private void AddPendingEdge(SortedSet<uint> pending, uint edgeId)
    {
        pending.Add(edgeId);
        if (pending.Count <= MaxPendingEdgeIds)
            return;

        pending.Remove(pending.Min);
        if (!_loggedEdgeRetentionLimit)
        {
            _loggedEdgeRetentionLimit = true;
            _logger.LogWarning(
                $"Edge retransmission window exceeded {MaxPendingEdgeIds} entries; " +
                "delivery is not guaranteed under sustained unbounded packet loss.");
        }
    }

    private static void RemoveAcknowledgedEdges(SortedSet<uint> pending, uint[]? acknowledged)
    {
        if (acknowledged is null)
            return;
        foreach (uint id in acknowledged)
            pending.Remove(id);
    }

    /// <summary>
    /// Applies an authoritative movement state and replays every unacknowledged input through the
    /// shared controller. Returns true when the local state was rewritten.
    /// <paramref name="authoritativeHeight"/> / <paramref name="authoritativeEyeHeight"/> carry the
    /// server's collider dimensions; scripted controllers may use arbitrary values, so they are
    /// applied verbatim rather than derived from a standing/crouching assumption.
    /// </summary>
    public bool Reconcile(
        uint ackSequence,
        uint serverStep,
        Vector3 position,
        Vector3 velocity,
        float yaw,
        float pitch,
        byte movementFlags,
        float? authoritativeHeight = null,
        float? authoritativeEyeHeight = null)
    {
        if (serverStep == 0)
            return false;

        // Server state advances every movement step even without fresh input; a new step id must be
        // adopted even when the acknowledged input sequence has not moved.
        if ((int)(serverStep - _lastReconciledServerStep) <= 0)
            return false;

        int index = -1;
        for (int i = 0; i < _history.Count; i++)
        {
            if (_history[i].Sequence == ackSequence)
            {
                index = i;
                break;
            }
        }

        // Reject a regressing acknowledgement outright, before any history or state mutation.
        bool staleAck = false;
        if (ackSequence == 0)
        {
            if (_lastAcceptedAckSequence != 0)
                staleAck = true;
        }
        else if (ackSequence < _lastAcceptedAckSequence)
        {
            staleAck = true;
        }

        if (staleAck)
            return false;

        _lastReconciledServerStep = serverStep;

        bool evictedHistory = false;

        if (_history.Count == 0)
        {
            // No pending history to reconcile against; nothing to trim.
        }
        else if (index >= 0)
        {
            // Acknowledged step is still retained: drop it and everything before it.
            _history.RemoveRange(0, index + 1);
        }
        else
        {
            uint oldest = _history[0].Sequence;
            uint newest = _history[^1].Sequence;

            if (ackSequence == 0)
            {
                // Preserve all pending history (nothing has been acknowledged yet).
            }
            else if (ackSequence == _lastAcceptedAckSequence)
            {
                // Repeated acknowledgement with a newer server step: preserve pending history.
            }
            else if (ackSequence >= newest)
            {
                // The acknowledgement covers every retained step.
                _history.Clear();
            }
            else if (oldest > 0 && ackSequence >= oldest - 1)
            {
                // Adjacent to the retained range without an exact match: treat as a repeated
                // acknowledgement and preserve pending history. This avoids the previous
                // overflow-prone `ackSequence + 1 >= oldest` comparison.
            }
            else
            {
                // The acknowledgement predates retained history (or is otherwise evicted):
                // a faithful replay is impossible, so snap to authority and rebuild.
                evictedHistory = true;
            }
        }

        if (evictedHistory)
        {
            if (!_loggedDesync)
            {
                _loggedDesync = true;
                _logger.LogWarning($"Prediction desync: acknowledgement {ackSequence} is older than retained history; snapping to authority.");
            }
            _history.Clear();
        }
        else if (ackSequence != 0 && ackSequence > _lastAcceptedAckSequence)
        {
            // Accept the new acknowledgement.
            _lastAcceptedAckSequence = ackSequence;
        }

        if (_history.Count > 0 && Player.SupportsStateSnapshot && _history[0].ControllerStateBefore is not null)
        {
            Player.Height = _history[0].HeightBefore;
            Player.TargetEyeHeight = _history[0].EyeHeightBefore;
        }
        Player.ApplyAuthoritativeMovementState(
            position, velocity, yaw, pitch, movementFlags, authoritativeHeight, authoritativeEyeHeight);
        _previousPosition = Player.Position;

        if (_history.Count == 0)
        {
            // No unacknowledged inputs remain, but the controller can still hold intent that the
            // server disagrees with (for example a flight toggle it rejected). Run the restore hook
            // once against the authoritative engine state so controllers that reconcile their
            // internal flags there (such as state.user_fly against player.is_flying) stay in sync.
            if (Player.SupportsStateSnapshot)
                Player.RestoreControllerState(Player.CaptureControllerState());
            return true;
        }

        if (!Player.SupportsStateSnapshot)
        {
            if (!_loggedMissingReplaySupport)
            {
                _loggedMissingReplaySupport = true;
                _logger.LogWarning("Player controller does not expose on_capture_state/on_restore_state; reconciliation will snap without replaying unacknowledged inputs.");
            }
            _history.Clear();
            return true;
        }

        Table? stateBefore = _history[0].ControllerStateBefore;
        if (stateBefore is null || !Player.RestoreControllerState(stateBefore))
        {
            _history.Clear();
            return true;
        }

        var presentation = Player.CapturePresentationState();
        try
        {
            for (int i = 0; i < _history.Count; i++)
            {
                var record = _history[i];

            // Refresh the captured pre-step controller snapshot while replaying, so a later
            // reconciliation does not reuse a stale snapshot from the original prediction.
                if (Player.SupportsStateSnapshot)
                {
                    var refreshed = Player.CaptureControllerState();
                    if (refreshed is not null)
                        record.ControllerStateBefore = refreshed;
                }

                record.HeightBefore = Player.Height;
                record.EyeHeightBefore = Player.TargetEyeHeight;
                Player.Yaw = record.YawBefore;
                Player.Pitch = record.PitchBefore;
                var beforeStep = Player.Position;
                Player.Step(record.ReplayInput, StepDt);
                _previousPosition = beforeStep;
            }
        }
        finally
        {
            Player.RestorePresentationState(presentation);
        }

        return true;
    }

    /// <summary>Drops prediction history (world unload, respawn, or teleport).</summary>
    public void Reset()
    {
        _history.Clear();
        _accumulator = 0f;
        _pendingMouseX = 0f;
        _pendingMouseY = 0f;
        _pendingJumpPressed = false;
        _pendingFlyToggle = false;
        _pendingJumpEdges.Clear();
        _pendingFlyEdges.Clear();
        _previousPosition = Player.Position;
        _loggedDesync = false;
        _loggedMissingReplaySupport = false;
        _loggedEdgeRetentionLimit = false;
    }

    private sealed class StepRecord
    {
        public uint Sequence { get; set; }
        public PlayerInputSnapshot ReplayInput { get; set; }
        public Table? ControllerStateBefore { get; set; }
        public float YawBefore { get; }
        public float PitchBefore { get; }
        public float HeightBefore { get; set; }
        public float EyeHeightBefore { get; set; }

        public StepRecord(uint sequence, PlayerInputSnapshot replayInput, Table? controllerStateBefore, float yawBefore, float pitchBefore, float heightBefore, float eyeHeightBefore)
        {
            Sequence = sequence;
            ReplayInput = replayInput;
            ControllerStateBefore = controllerStateBefore;
            YawBefore = yawBefore;
            PitchBefore = pitchBefore;
            HeightBefore = heightBefore;
            EyeHeightBefore = eyeHeightBefore;
        }
    }
}
