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

using MoonSharp.Interpreter;

namespace LunarRay.Core.Animation;

/// <summary>
/// Live playback handle for a running AnimationDefinition bound to a specific target and context.
/// Exposed directly to Lua as the return value of animation:run(ctx) / animation(ctx).
/// </summary>
[MoonSharpUserData]
public sealed class AnimationPlayback
{
    private static readonly Logger _logger = new("Animation");

    // Shared per-dispatch cap on instant (0-duration) work: loop iterations + fired
    // callbacks. Bounds nested finite loops that otherwise multiply per-loop guards.
    private const int MaxInstantWorkPerAdvance = 4096;

    /// <summary>
    /// Playback-wide work budget shared across nested runtimes for a single dispatch
    /// (<see cref="Prime"/>, <see cref="Advance"/>, or <see cref="Seek"/>). Each instant
    /// loop iteration and each fired callback consumes one unit; when exhausted, runtimes
    /// return early with pending iterations/callbacks preserved for the next dispatch.
    /// </summary>
    private sealed class PlaybackWorkBudget(int initial)
    {
        public int Remaining = initial;
        public void Consume()
        {
            if (Remaining > 0)
                Remaining--;
        }
    }

    private readonly AnimationDefinition _definition;
    private readonly IAnimationTarget _target;
    private readonly object? _context;
    private readonly AnimationScheduler? _scheduler;
    private readonly NodeRuntime _rootRuntime;
    private readonly Func<bool> _isCancelledCheck;

    private float _elapsed;
    private float _speed = 1f;
    private bool _paused;
    private bool _finished;
    private bool _cancelled;

    public long Id { get; }
    public string TargetKey => _target.TargetKey;
    public float Elapsed => _elapsed;
    public float Duration => _definition.EstimatedDuration;
    public float Speed => _speed;
    public bool IsPaused => _paused;
    public bool IsFinished => _finished;
    public bool IsCancelled => _cancelled;

    internal IAnimationTarget Target => _target;
    internal bool IsActive => !_finished && !_cancelled && _target.IsAlive;

    internal AnimationPlayback(long id, AnimationDefinition definition, IAnimationTarget target, object? context, AnimationScheduler? scheduler = null)
    {
        Id = id;
        _definition = definition ?? throw new ArgumentNullException(nameof(definition));
        _target = target ?? throw new ArgumentNullException(nameof(target));
        _context = context;
        _scheduler = scheduler;
        _rootRuntime = CreateRuntime(definition.Root);
        _isCancelledCheck = () => _cancelled || !_target.IsAlive;
    }

    // --- Lua-friendly camelCase + C# PascalCase control API ---

    public bool IsPlaying() => !_paused && !_finished && !_cancelled && _target.IsAlive;
    public bool isPlaying() => IsPlaying();

    public void Pause()
    {
        if (!_finished && !_cancelled)
            _paused = true;
    }
    public void pause() => Pause();

    public void Resume()
    {
        if (!_finished && !_cancelled)
            _paused = false;
    }
    public void resume() => Resume();

    public void SetSpeed(double speed)
    {
        float s = (float)speed;
        if (!float.IsFinite(s) || s < 0f)
            s = 0f;
        _speed = s;
    }
    public void setSpeed(double speed) => SetSpeed(speed);

    public double GetSpeed() => _speed;
    public double getSpeed() => _speed;

    public double GetElapsed() => _elapsed;
    public double getElapsed() => _elapsed;

    public double GetDuration() => float.IsFinite(Duration) ? Duration : -1.0;
    public double getDuration() => GetDuration();

    public void Cancel()
    {
        _cancelled = true;
        _paused = false;
    }
    public void cancel() => Cancel();

    public void Seek(double seconds)
    {
        if (_cancelled || !_target.IsAlive || !double.IsFinite(seconds))
            return;

        float targetTime = MathF.Max(0f, (float)seconds);
        if (!float.IsFinite(targetTime))
            return;

        _finished = false;
        _elapsed = 0f;
        _rootRuntime.Reset(clearCaptured: false);
        var seekBudget = new PlaybackWorkBudget(MaxInstantWorkPerAdvance);
        if (targetTime <= 0f)
        {
            _rootRuntime.Advance(0f, _target, _context, reversed: false, fireCallbacks: false, _isCancelledCheck, seekBudget);
            if (_rootRuntime.IsDone)
                _finished = true;
            else
                _scheduler?.EnsureEnrolled(this);
            return;
        }

        // Advance in bounded slices so chained relative tweens and loops evaluate cleanly.
        float remaining = targetTime;
        float maxStep = MathF.Max(0.05f, targetTime / 2048f);
        int guard = 0;
        while (remaining > 1e-6f && !_finished && !_cancelled && _target.IsAlive && guard < 4096)
        {
            float step = MathF.Min(remaining, maxStep);
            float leftover = _rootRuntime.Advance(step, _target, _context, reversed: false, fireCallbacks: false, _isCancelledCheck, seekBudget);
            float consumed = step - leftover;
            _elapsed += MathF.Max(0f, consumed);
            remaining -= step;
            guard++;
            if (_rootRuntime.IsDone)
            {
                _finished = true;
                break;
            }
        }

        if (IsActive)
            _scheduler?.EnsureEnrolled(this);
    }
    public void seek(double seconds) => Seek(seconds);

    internal void Advance(float dt)
    {
        if (_paused || _finished || _cancelled || !float.IsFinite(dt) || dt <= 0f)
            return;

        if (!_target.IsAlive)
        {
            _cancelled = true;
            return;
        }

        float scaledDt = dt * _speed;
        if (!float.IsFinite(scaledDt) || scaledDt <= 0f)
            return;

        float leftover = _rootRuntime.Advance(scaledDt, _target, _context, reversed: false, fireCallbacks: true, _isCancelledCheck, new PlaybackWorkBudget(MaxInstantWorkPerAdvance));
        _elapsed += MathF.Max(0f, scaledDt - leftover);
        if (_rootRuntime.IsDone && !_cancelled)
            _finished = true;
    }

    /// <summary>
    /// Evaluates instant 0-duration start actions (e.g. initial :clip() or :call()) immediately on Run().
    /// </summary>
    internal void Prime()
    {
        if (_cancelled || _finished || !_target.IsAlive)
            return;

        var budget = new PlaybackWorkBudget(MaxInstantWorkPerAdvance);
        _rootRuntime.Advance(0f, _target, _context, reversed: false, fireCallbacks: true, _isCancelledCheck, budget);
        if (_rootRuntime.IsDone && !_cancelled)
            _finished = true;
    }

    private static NodeRuntime CreateRuntime(AnimationNode node) => node switch
    {
        SequenceNode seq => new SequenceRuntime(seq),
        ParallelNode par => new ParallelRuntime(par),
        WaitNode wait => new WaitRuntime(wait),
        TweenNode tween => new TweenRuntime(tween),
        ClipNode clip => new ClipRuntime(clip),
        LoopNode loop => new LoopRuntime(loop),
        ReverseNode rev => new ReverseRuntime(rev),
        CallbackNode cb => new CallbackRuntime(cb),
        _ => throw new NotSupportedException($"Unsupported animation node: {node.GetType().Name}"),
    };

    private abstract class NodeRuntime
    {
        public bool IsDone { get; protected set; }
        public abstract void Reset(bool clearCaptured = true);

        /// <summary>
        /// Advances this node by up to <paramref name="dt"/> seconds.
        /// Returns any unconsumed time leftover after this node finishes.
        /// When <paramref name="budget"/> is exhausted, runtimes must return early with
        /// pending iterations or callbacks preserved (not marked done).
        /// </summary>
        public abstract float Advance(float dt, IAnimationTarget target, object? context, bool reversed, bool fireCallbacks, Func<bool> isCancelled, PlaybackWorkBudget? budget = null);
    }

    private sealed class SequenceRuntime : NodeRuntime
    {
        private readonly NodeRuntime[] _children;
        private int _index;

        public SequenceRuntime(SequenceNode node)
        {
            _children = new NodeRuntime[node.Children.Count];
            for (int i = 0; i < node.Children.Count; i++)
                _children[i] = CreateRuntime(node.Children[i]);
        }

        public override void Reset(bool clearCaptured = true)
        {
            IsDone = false;
            _index = 0;
            for (int i = 0; i < _children.Length; i++)
                _children[i].Reset(clearCaptured);
        }

        public override float Advance(float dt, IAnimationTarget target, object? context, bool reversed, bool fireCallbacks, Func<bool> isCancelled, PlaybackWorkBudget? budget = null)
        {
            if (IsDone || isCancelled())
                return dt;
            if (_children.Length == 0)
            {
                IsDone = true;
                return dt;
            }

            float remaining = dt;
            while (_index < _children.Length && !isCancelled())
            {
                int childIdx = reversed ? (_children.Length - 1 - _index) : _index;
                var child = _children[childIdx];
                remaining = child.Advance(remaining, target, context, reversed, fireCallbacks, isCancelled, budget);
                if (isCancelled() || !child.IsDone)
                    return 0f;

                _index++;
                if (_index >= _children.Length)
                {
                    IsDone = true;
                    return remaining;
                }

                // Allow instant 0-duration nodes (like :clip or :call) to execute in the same tick even when remaining == 0.
                if (remaining <= 0f)
                {
                    int nextIdx = reversed ? (_children.Length - 1 - _index) : _index;
                    var next = _children[nextIdx];
                    next.Advance(0f, target, context, reversed, fireCallbacks, isCancelled, budget);
                    if (isCancelled() || !next.IsDone)
                        return 0f;
                    _index++;
                }
            }

            if (!isCancelled())
                IsDone = true;
            return remaining;
        }
    }

    private sealed class ParallelRuntime : NodeRuntime
    {
        private readonly NodeRuntime[] _children;

        public ParallelRuntime(ParallelNode node)
        {
            _children = new NodeRuntime[node.Children.Count];
            for (int i = 0; i < node.Children.Count; i++)
                _children[i] = CreateRuntime(node.Children[i]);
        }

        public override void Reset(bool clearCaptured = true)
        {
            IsDone = false;
            for (int i = 0; i < _children.Length; i++)
                _children[i].Reset(clearCaptured);
        }

        public override float Advance(float dt, IAnimationTarget target, object? context, bool reversed, bool fireCallbacks, Func<bool> isCancelled, PlaybackWorkBudget? budget = null)
        {
            if (IsDone || isCancelled())
                return dt;
            if (_children.Length == 0)
            {
                IsDone = true;
                return dt;
            }

            bool allDone = true;
            float minLeftover = dt;
            for (int i = 0; i < _children.Length; i++)
            {
                if (isCancelled())
                    return 0f;
                var child = _children[i];
                if (child.IsDone)
                    continue;

                float childLeftover = child.Advance(dt, target, context, reversed, fireCallbacks, isCancelled, budget);
                if (isCancelled())
                    return 0f;
                if (!child.IsDone)
                    allDone = false;
                else if (childLeftover < minLeftover)
                    minLeftover = childLeftover;
            }

            if (allDone)
            {
                IsDone = true;
                return minLeftover;
            }

            return 0f;
        }
    }

    private sealed class WaitRuntime : NodeRuntime
    {
        private readonly float _duration;
        private float _elapsed;

        public WaitRuntime(WaitNode node) => _duration = node.Duration;

        public override void Reset(bool clearCaptured = true)
        {
            IsDone = false;
            _elapsed = 0f;
        }

        public override float Advance(float dt, IAnimationTarget target, object? context, bool reversed, bool fireCallbacks, Func<bool> isCancelled, PlaybackWorkBudget? budget = null)
        {
            if (IsDone || isCancelled())
                return dt;
            if (_duration <= 0f)
            {
                IsDone = true;
                return dt;
            }

            _elapsed += dt;
            if (_elapsed >= _duration)
            {
                float leftover = _elapsed - _duration;
                _elapsed = _duration;
                IsDone = true;
                return leftover;
            }
            return 0f;
        }
    }

    private sealed class TweenRuntime : NodeRuntime
    {
        private readonly TweenNode _node;
        private bool _captured;
        private AnimationValue _startValue;
        private AnimationValue _endValue;
        private float _elapsed;

        public TweenRuntime(TweenNode node) => _node = node;

        public override void Reset(bool clearCaptured = true)
        {
            IsDone = false;
            if (clearCaptured)
                _captured = false;
            _elapsed = 0f;
        }

        public override float Advance(float dt, IAnimationTarget target, object? context, bool reversed, bool fireCallbacks, Func<bool> isCancelled, PlaybackWorkBudget? budget = null)
        {
            if (IsDone || isCancelled())
                return dt;

            if (!_captured)
            {
                _captured = true;
                if (!target.TryGetProperty(_node.Property, out _startValue))
                    _startValue = _node.Target;

                _endValue = _node.IsRelative ? _startValue.Add(_node.Target) : _node.Target;
            }

            if (_node.Duration <= 0f)
            {
                target.TrySetProperty(_node.Property, reversed ? _startValue : _endValue);
                IsDone = true;
                return dt;
            }

            _elapsed += dt;
            float rawT = Math.Clamp(_elapsed / _node.Duration, 0f, 1f);
            float evalT = reversed ? (1f - rawT) : rawT;
            float eased = EasingFunctions.Evaluate(_node.Easing, evalT);

            var current = AnimationValue.Lerp(_startValue, _endValue, eased);
            target.TrySetProperty(_node.Property, current);

            if (_elapsed >= _node.Duration)
            {
                float leftover = _elapsed - _node.Duration;
                _elapsed = _node.Duration;
                IsDone = true;
                return leftover;
            }

            return 0f;
        }
    }

    private sealed class ClipRuntime : NodeRuntime
    {
        private readonly ClipNode _node;
        private bool _started;
        private float _waitDuration;
        private float _elapsed;

        public ClipRuntime(ClipNode node) => _node = node;

        public override void Reset(bool clearCaptured = true)
        {
            IsDone = false;
            _started = false;
            _waitDuration = 0f;
            _elapsed = 0f;
        }

        public override float Advance(float dt, IAnimationTarget target, object? context, bool reversed, bool fireCallbacks, Func<bool> isCancelled, PlaybackWorkBudget? budget = null)
        {
            if (IsDone || isCancelled())
                return dt;

            if (!_started)
            {
                _started = true;
                target.TryPlayClip(_node.ClipName, _node.Loop, _node.Speed, _node.Blend, out float clipDur, out bool loopEffective);
                // Wait only for resolved one-shots: a named looping state (or an explicit
                // loop override) must not hold the timeline open for a single loop's duration.
                _waitDuration = _node.WaitForCompletion && !loopEffective && clipDur > 0f ? clipDur : 0f;
                if (_waitDuration <= 0f)
                {
                    IsDone = true;
                    return dt;
                }
            }

            _elapsed += dt;
            if (_elapsed >= _waitDuration)
            {
                float leftover = _elapsed - _waitDuration;
                _elapsed = _waitDuration;
                IsDone = true;
                return leftover;
            }
            return 0f;
        }
    }

    private sealed class LoopRuntime : NodeRuntime
    {
        private readonly int _count;
        private readonly NodeRuntime _body;
        private int _completedIterations;

        public LoopRuntime(LoopNode node)
        {
            _count = node.Count;
            _body = CreateRuntime(node.Body);
        }

        public override void Reset(bool clearCaptured = true)
        {
            IsDone = false;
            _completedIterations = 0;
            _body.Reset(clearCaptured);
        }

        public override float Advance(float dt, IAnimationTarget target, object? context, bool reversed, bool fireCallbacks, Func<bool> isCancelled, PlaybackWorkBudget? budget = null)
        {
            if (IsDone || isCancelled())
                return dt;

            float remaining = dt;
            int guard = 0;
            while (guard < 256 && !isCancelled())
            {
                if (budget is not null && budget.Remaining <= 0)
                    return 0f; // Budget exhausted: keep pending iterations for the next dispatch.
                guard++;
                float before = remaining;
                remaining = _body.Advance(remaining, target, context, reversed, fireCallbacks, isCancelled, budget);
                if (isCancelled() || !_body.IsDone)
                    return 0f;

                _completedIterations++;
                budget?.Consume();
                if (_count > 0 && _completedIterations >= _count)
                {
                    IsDone = true;
                    return remaining;
                }

                _body.Reset();
                // Prevent infinite tight loop on 0-duration infinite loop bodies; finite loops run all iterations.
                if (_count <= 0 && (remaining <= 0f || MathF.Abs(before - remaining) <= 1e-7f))
                    return 0f;
            }

            return 0f;
        }
    }

    private sealed class ReverseRuntime : NodeRuntime
    {
        private readonly NodeRuntime _body;

        public ReverseRuntime(ReverseNode node)
        {
            _body = CreateRuntime(node.Body);
        }

        public override void Reset(bool clearCaptured = true)
        {
            IsDone = false;
            _body.Reset(clearCaptured);
        }

        public override float Advance(float dt, IAnimationTarget target, object? context, bool reversed, bool fireCallbacks, Func<bool> isCancelled, PlaybackWorkBudget? budget = null)
        {
            if (IsDone || isCancelled())
                return dt;

            float leftover = _body.Advance(dt, target, context, !reversed, fireCallbacks, isCancelled, budget);
            if (_body.IsDone && !isCancelled())
                IsDone = true;
            return leftover;
        }
    }

    private sealed class CallbackRuntime : NodeRuntime
    {
        private readonly CallbackNode _node;

        public CallbackRuntime(CallbackNode node) => _node = node;

        public override void Reset(bool clearCaptured = true)
        {
            IsDone = false;
        }

        public override float Advance(float dt, IAnimationTarget target, object? context, bool reversed, bool fireCallbacks, Func<bool> isCancelled, PlaybackWorkBudget? budget = null)
        {
            if (IsDone || isCancelled())
                return dt;

            if (fireCallbacks)
            {
                if (budget is not null && budget.Remaining <= 0)
                    return 0f; // Budget exhausted: keep the callback pending for the next dispatch.
                IsDone = true;
                try
                {
                    _node.Callback(context);
                }
                catch (Exception ex)
                {
                    _logger.LogError($"Animation callback error on '{target.TargetKey}': {ex.Message}");
                }
                budget?.Consume();
                return dt;
            }

            IsDone = true;
            return dt;
        }
    }
}
