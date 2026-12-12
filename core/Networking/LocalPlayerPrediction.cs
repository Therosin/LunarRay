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
    private static readonly Logger _logger = new("Prediction");

    private readonly List<StepRecord> _history = new();
    private float _accumulator;
    private float _pendingMouseX;
    private float _pendingMouseY;
    private bool _pendingJumpPressed;
    private bool _pendingFlyToggle;
    private uint _sequence;
    private Vector3 _previousPosition;
    private bool _loggedMissingReplaySupport;
    private bool _loggedDesync;
    private uint _lastReconciledServerStep;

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

    /// <summary>
    /// Advances prediction by one render frame. At most a bounded number of fixed steps run;
    /// frame time beyond that is dropped rather than replayed as a catch-up burst.
    /// </summary>
    public void Advance(float frameDt, PlayerInputSnapshot live, Action<PlayerInputCommand>? send)
    {
        ArgumentNullException.ThrowIfNull(live);

        _pendingMouseX += live.mouse_dx;
        _pendingMouseY += live.mouse_dy;
        _pendingJumpPressed |= live.jump_pressed;
        _pendingFlyToggle |= live.fly_toggle_pressed;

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
            captured = false,
            edit_mode = input.edit_mode,
        };

        _history.Add(new StepRecord(sequence, replayInput, stateBefore, Player.Yaw, Player.Pitch));
        if (_history.Count > MaxHistorySteps)
            _history.RemoveRange(0, _history.Count - MaxHistorySteps);

        send?.Invoke(new PlayerInputCommand(
            sequence,
            input.forward,
            input.strafe,
            Player.Yaw,
            Player.Pitch,
            input.jump_down,
            input.sprint_down,
            input.crouch_down,
            StepDt,
            input.jump_pressed,
            input.fly_toggle_pressed));
    }

    /// <summary>
    /// Applies an authoritative movement state and replays every unacknowledged input through the
    /// shared controller. Returns true when the local state was rewritten.
    /// </summary>
    public bool Reconcile(
        uint ackSequence,
        uint serverStep,
        Vector3 position,
        Vector3 velocity,
        float yaw,
        float pitch,
        byte movementFlags)
    {
        if (ackSequence == 0 || serverStep == 0)
            return false;

        // Server state advances every movement step even without fresh input; a new step id must be
        // adopted even when the acknowledged input sequence has not moved.
        if ((int)(serverStep - _lastReconciledServerStep) <= 0)
            return false;

        _lastReconciledServerStep = serverStep;

        int index = -1;
        for (int i = 0; i < _history.Count; i++)
        {
            if (_history[i].Sequence == ackSequence)
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            uint newest = _history.Count > 0 ? _history[^1].Sequence : 0;
            if (ackSequence >= newest)
            {
                _history.Clear();
            }
            else
            {
                // The acknowledgement predates retained history: a faithful replay is impossible,
                // so snap to authority and rebuild prediction from there.
                if (!_loggedDesync)
                {
                    _loggedDesync = true;
                    _logger.LogWarning($"Prediction desync: acknowledgement {ackSequence} is older than retained history; snapping to authority.");
                }
                _history.Clear();
            }
        }
        else
        {
            _history.RemoveRange(0, index + 1);
        }

        Player.ApplyAuthoritativeMovementState(position, velocity, yaw, pitch, movementFlags);
        _previousPosition = Player.Position;

        if (_history.Count == 0)
            return true;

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

        foreach (var record in _history)
        {
            Player.Yaw = record.YawAfter;
            Player.Pitch = record.PitchAfter;
            var beforeStep = Player.Position;
            Player.Step(record.ReplayInput, StepDt);
            _previousPosition = beforeStep;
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
        _sequence = 0;
        _previousPosition = Player.Position;
        _lastReconciledServerStep = 0;
        _loggedDesync = false;
        _loggedMissingReplaySupport = false;
    }

    private sealed record StepRecord(
        uint Sequence,
        PlayerInputSnapshot ReplayInput,
        Table? ControllerStateBefore,
        float YawAfter,
        float PitchAfter);
}
