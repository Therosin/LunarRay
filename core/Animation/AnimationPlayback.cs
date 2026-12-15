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
    /// return early without consuming remaining timeline time so pending iterations,
    /// callbacks, and seek/tick durations are preserved for later dispatches.
    /// </summary>
    private sealed class PlaybackWorkBudget(int initial)
    {
        public int Remaining = initial;
        public bool Exhausted { get; private set; }

        public bool CheckAvailable()
        {
            if (Remaining <= 0)
            {
                Exhausted = true;
                return false;
            }
            return true;
        }

        public void Consume()
        {
            if (Remaining > 0)
                Remaining--;
        }
    }

    private readonly record struct AdvanceContext(
        bool Reversed,
        bool FireCallbacks,
        bool IsSeeking,
        float SpeedScale,
        PlaybackWorkBudget? Budget);

    private readonly AnimationDefinition _definition;
    private readonly IAnimationTarget _target;
    private readonly object? _context;
    private readonly AnimationScheduler? _scheduler;
    private readonly NodeRuntime _rootRuntime;
    private readonly Func<bool> _isCancelledCheck;
    private readonly List<(string Property, AnimationValue Value)> _initialBaseline = [];

    private float _elapsed;
    private float _pendingSeekTime;
    private float _pendingAdvanceTime;
    private float _speed = 1f;
    private bool _paused;
    private bool _finished;
    private bool _cancelled;
    private int _seekGeneration;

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
        CaptureInitialBaseline(definition.Root);
    }

    private void CaptureInitialBaseline(AnimationNode root)
    {
        var comparer = _target.UsesCompositePropertyAliases
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);

        void Visit(AnimationNode node)
        {
            switch (node)
            {
                case SequenceNode seq:
                    for (int i = 0; i < seq.Children.Count; i++)
                        Visit(seq.Children[i]);
                    break;
                case ParallelNode par:
                    for (int i = 0; i < par.Children.Count; i++)
                        Visit(par.Children[i]);
                    break;
                case LoopNode loop:
                    Visit(loop.Body);
                    break;
                case ReverseNode rev:
                    Visit(rev.Body);
                    break;
                case TweenNode tween:
                {
                    string key = _target.CanonicalizePropertyKey(tween.Property);
                    if (!string.IsNullOrEmpty(key) && seen.Add(key) && _target.TryGetProperty(tween.Property, out var initial))
                        _initialBaseline.Add((tween.Property, initial));
                    break;
                }
            }
        }

        Visit(root);
    }

    private void RestoreInitialBaseline()
    {
        for (int i = 0; i < _initialBaseline.Count; i++)
        {
            var (prop, value) = _initialBaseline[i];
            _target.TrySetProperty(prop, value);
        }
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

        _seekGeneration++;
        RestoreInitialBaseline();
        _finished = false;
        _elapsed = 0f;
        _pendingSeekTime = 0f;
        _pendingAdvanceTime = 0f;
        _rootRuntime.Reset(clearCaptured: true);
        var seekBudget = new PlaybackWorkBudget(MaxInstantWorkPerAdvance);
        if (targetTime <= 0f)
        {
            var ctx = new AdvanceContext(Reversed: false, FireCallbacks: false, IsSeeking: true, SpeedScale: 1f, Budget: seekBudget);
            _rootRuntime.Advance(0f, _target, _context, ctx, _isCancelledCheck);
            if (_rootRuntime.IsDone && !_cancelled)
                _finished = true;
            else if (IsActive)
                _scheduler?.EnsureEnrolled(this);
            return;
        }

        _pendingSeekTime = AdvanceSeekSlices(targetTime, seekBudget);
        if (IsActive)
            _scheduler?.EnsureEnrolled(this);
    }
    public void seek(double seconds) => Seek(seconds);

    private float AdvanceSeekSlices(float duration, PlaybackWorkBudget budget)
    {
        // Advance in bounded slices so chained relative tweens and loops evaluate cleanly.
        float remaining = duration;
        float maxStep = MathF.Max(0.05f, duration / 2048f);
        int guard = 0;
        while (remaining > 1e-6f && !_finished && !_cancelled && _target.IsAlive && guard < 4096)
        {
            float step = MathF.Min(remaining, maxStep);
            var ctx = new AdvanceContext(Reversed: false, FireCallbacks: false, IsSeeking: true, SpeedScale: 1f, Budget: budget);
            float leftover = _rootRuntime.Advance(step, _target, _context, ctx, _isCancelledCheck);
            float consumed = MathF.Max(0f, step - leftover);
            _elapsed += consumed;
            remaining = MathF.Max(0f, remaining - consumed);
            guard++;

            if (_rootRuntime.IsDone && !_cancelled)
            {
                _finished = true;
                return 0f;
            }

            if (budget.Exhausted)
                break;
        }

        return remaining > 1e-6f ? remaining : 0f;
    }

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
        if (!float.IsFinite(scaledDt) || scaledDt < 0f)
            scaledDt = 0f;

        var budget = new PlaybackWorkBudget(MaxInstantWorkPerAdvance);

        if (_pendingSeekTime > 1e-6f)
        {
            _pendingSeekTime = AdvanceSeekSlices(_pendingSeekTime, budget);
            if (_finished || _cancelled || !_target.IsAlive)
                return;
            if (budget.Exhausted || _pendingSeekTime > 1e-6f)
            {
                if (scaledDt > 0f)
                    _pendingAdvanceTime += scaledDt;
                return;
            }
        }

        float totalDt = _pendingAdvanceTime + scaledDt;
        _pendingAdvanceTime = 0f;
        if (!float.IsFinite(totalDt) || totalDt <= 0f)
            return;

        float speedScale = _speed > 1e-6f ? _speed : 1f;
        int dispatchGen = _seekGeneration;
        Func<bool> isAborted = () => _cancelled || !_target.IsAlive || _seekGeneration != dispatchGen;
        var ctx = new AdvanceContext(Reversed: false, FireCallbacks: true, IsSeeking: false, SpeedScale: speedScale, Budget: budget);
        float leftover = _rootRuntime.Advance(totalDt, _target, _context, ctx, isAborted);
        if (_seekGeneration != dispatchGen)
            return;

        float consumed = MathF.Max(0f, totalDt - leftover);
        _elapsed += consumed;

        if (_rootRuntime.IsDone && !_cancelled)
            _finished = true;
        else if (budget.Exhausted && leftover > 1e-6f && !_cancelled && _target.IsAlive)
            _pendingAdvanceTime = leftover;
    }

    /// <summary>
    /// Evaluates instant 0-duration start actions (e.g. initial :clip() or :call()) immediately on Run().
    /// </summary>
    internal void Prime()
    {
        if (_cancelled || _finished || !_target.IsAlive)
            return;

        var budget = new PlaybackWorkBudget(MaxInstantWorkPerAdvance);
        int dispatchGen = _seekGeneration;
        Func<bool> isAborted = () => _cancelled || !_target.IsAlive || _seekGeneration != dispatchGen;
        var ctx = new AdvanceContext(Reversed: false, FireCallbacks: true, IsSeeking: false, SpeedScale: _speed > 1e-6f ? _speed : 1f, Budget: budget);
        _rootRuntime.Advance(0f, _target, _context, ctx, isAborted);
        if (_seekGeneration != dispatchGen)
            return;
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

    /// <summary>
    /// Tracks simulated property values during forward-endpoint resolution for reversed timelines
    /// so sequential, relative, and composite/scalar alias tweens evaluate cleanly backward.
    /// </summary>
    private sealed class SimulatedPropertyMap
    {
        private readonly IAnimationTarget _target;
        private readonly bool _compositeAliases;
        private readonly Dictionary<string, AnimationValue> _initialCache;
        private readonly Dictionary<string, AnimationValue> _values;

        public SimulatedPropertyMap(IAnimationTarget target)
        {
            _target = target;
            _compositeAliases = target.UsesCompositePropertyAliases;
            var comparer = _compositeAliases ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            _initialCache = new Dictionary<string, AnimationValue>(comparer);
            _values = new Dictionary<string, AnimationValue>(comparer);
        }

        private SimulatedPropertyMap(
            IAnimationTarget target,
            bool compositeAliases,
            Dictionary<string, AnimationValue> initialCache,
            Dictionary<string, AnimationValue> values)
        {
            _target = target;
            _compositeAliases = compositeAliases;
            _initialCache = initialCache;
            _values = new Dictionary<string, AnimationValue>(values, compositeAliases ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        }

        public SimulatedPropertyMap Clone() => new(_target, _compositeAliases, _initialCache, _values);

        private bool TryGetTargetInitial(string property, string canonicalKey, out AnimationValue value)
        {
            if (_initialCache.TryGetValue(canonicalKey, out value))
                return true;

            if (_target.TryGetProperty(property, out value))
            {
                _initialCache[canonicalKey] = value;
                return true;
            }

            return false;
        }

        public bool TryGet(string property, out AnimationValue value)
        {
            value = default;
            string key = _target.CanonicalizePropertyKey(property);
            if (string.IsNullOrEmpty(key))
                return false;

            if (!_compositeAliases)
                return _values.TryGetValue(key, out value) || TryGetTargetInitial(property, key, out value);

            if (TrySplitVec3Component(key, out string parentKey, out int axis))
            {
                if (_values.TryGetValue(key, out value))
                    return true;
                if (_values.TryGetValue(parentKey, out var parentVal))
                {
                    value = AnimationValue.FromScalar(GetAxis(parentVal.AsVec3(), axis));
                    return true;
                }
                return TryGetTargetInitial(property, key, out value);
            }

            if (TryGetVec3Children(key, out string xKey, out string yKey, out string zKey))
            {
                if (!_values.TryGetValue(key, out var baseVec) && !TryGetTargetInitial(property, key, out baseVec))
                    return false;

                var v = baseVec.AsVec3();
                if (_values.TryGetValue(xKey, out var vx)) v.X = vx.AsScalar();
                if (_values.TryGetValue(yKey, out var vy)) v.Y = vy.AsScalar();
                if (_values.TryGetValue(zKey, out var vz)) v.Z = vz.AsScalar();
                value = AnimationValue.FromVec3(v);
                return true;
            }

            if (key == "opacity")
            {
                if (_values.TryGetValue("opacity", out value))
                    return true;
                if (_values.TryGetValue("color", out var colVal))
                {
                    value = AnimationValue.FromScalar(colVal.AsColor().A / 255f);
                    return true;
                }
                return TryGetTargetInitial(property, "opacity", out value);
            }

            if (key == "color")
            {
                if (!_values.TryGetValue("color", out var baseCol) && !TryGetTargetInitial(property, "color", out baseCol))
                    return false;
                var c = baseCol.AsColor();
                byte a = c.A;
                if (_values.TryGetValue("opacity", out var opVal))
                    a = (byte)Math.Clamp((int)MathF.Round(opVal.AsScalar() * 255f), 0, 255);
                value = AnimationValue.FromColor(c.R, c.G, c.B, a);
                return true;
            }

            return _values.TryGetValue(key, out value) || TryGetTargetInitial(property, key, out value);
        }

        public void Set(string property, AnimationValue value)
        {
            string key = _target.CanonicalizePropertyKey(property);
            if (string.IsNullOrEmpty(key))
                return;

            if (!_compositeAliases)
            {
                _values[key] = value;
                return;
            }

            if (TrySplitVec3Component(key, out string parentKey, out int axis))
            {
                _values[key] = value;
                if (_values.TryGetValue(parentKey, out var parentVal))
                {
                    var v = parentVal.AsVec3();
                    v = SetAxis(v, axis, value.AsScalar());
                    _values[parentKey] = AnimationValue.FromVec3(v);
                }
                return;
            }

            if (TryGetVec3Children(key, out string xKey, out string yKey, out string zKey))
            {
                _values[key] = value;
                _values.Remove(xKey);
                _values.Remove(yKey);
                _values.Remove(zKey);
                return;
            }

            if (key == "opacity")
            {
                float alpha01 = value.AsScalar();
                if (alpha01 > 1.001f)
                    alpha01 /= 255f;
                byte aByte = (byte)Math.Clamp((int)MathF.Round(alpha01 * 255f), 0, 255);
                _values["opacity"] = AnimationValue.FromScalar(aByte / 255f);
                if (_values.TryGetValue("color", out var colVal))
                {
                    var c = colVal.AsColor();
                    _values["color"] = AnimationValue.FromColor(c.R, c.G, c.B, aByte);
                }
                return;
            }

            if (key == "color")
            {
                _values["color"] = value;
                _values.Remove("opacity");
                return;
            }

            _values[key] = value;
        }

        private static bool TrySplitVec3Component(string key, out string parentKey, out int axis)
        {
            switch (key)
            {
                case "x": parentKey = "position"; axis = 0; return true;
                case "y": parentKey = "position"; axis = 1; return true;
                case "z": parentKey = "position"; axis = 2; return true;
                case "visualoffsetx": parentKey = "visualoffset"; axis = 0; return true;
                case "visualoffsety": parentKey = "visualoffset"; axis = 1; return true;
                case "visualoffsetz": parentKey = "visualoffset"; axis = 2; return true;
                case "rotationx": parentKey = "rotation"; axis = 0; return true;
                case "rotationy": parentKey = "rotation"; axis = 1; return true;
                case "rotationz": parentKey = "rotation"; axis = 2; return true;
                case "scalex": parentKey = "scale"; axis = 0; return true;
                case "scaley": parentKey = "scale"; axis = 1; return true;
                case "scalez": parentKey = "scale"; axis = 2; return true;
                case "visualscalex": parentKey = "visualscale"; axis = 0; return true;
                case "visualscaley": parentKey = "visualscale"; axis = 1; return true;
                case "visualscalez": parentKey = "visualscale"; axis = 2; return true;
                default: parentKey = string.Empty; axis = -1; return false;
            }
        }

        private static bool TryGetVec3Children(string key, out string xKey, out string yKey, out string zKey)
        {
            switch (key)
            {
                case "position": xKey = "x"; yKey = "y"; zKey = "z"; return true;
                case "visualoffset": xKey = "visualoffsetx"; yKey = "visualoffsety"; zKey = "visualoffsetz"; return true;
                case "rotation": xKey = "rotationx"; yKey = "rotationy"; zKey = "rotationz"; return true;
                case "scale": xKey = "scalex"; yKey = "scaley"; zKey = "scalez"; return true;
                case "visualscale": xKey = "visualscalex"; yKey = "visualscaley"; zKey = "visualscalez"; return true;
                default: xKey = yKey = zKey = string.Empty; return false;
            }
        }

        private static float GetAxis(Vector3 v, int axis) => axis switch
        {
            0 => v.X,
            1 => v.Y,
            _ => v.Z,
        };

        private static Vector3 SetAxis(Vector3 v, int axis, float val) => axis switch
        {
            0 => new Vector3(val, v.Y, v.Z),
            1 => new Vector3(v.X, val, v.Z),
            _ => new Vector3(v.X, v.Y, val),
        };
    }

    private abstract class NodeRuntime
    {
        public bool IsDone { get; protected set; }
        public virtual bool ContainsTweens => false;
        public abstract void Reset(bool clearCaptured = true);
        public virtual void ResolveForwardEndpoints(IAnimationTarget target, SimulatedPropertyMap state) { }

        /// <summary>
        /// Advances this node by up to <paramref name="dt"/> seconds.
        /// Returns any unconsumed time leftover after this node finishes or yields on an exhausted work budget.
        /// </summary>
        public abstract float Advance(float dt, IAnimationTarget target, object? context, AdvanceContext ctx, Func<bool> isCancelled);
    }

    private sealed class SequenceRuntime : NodeRuntime
    {
        private readonly NodeRuntime[] _children;
        private readonly bool _containsTweens;
        private int _index;

        public override bool ContainsTweens => _containsTweens;

        public SequenceRuntime(SequenceNode node)
        {
            _children = new NodeRuntime[node.Children.Count];
            for (int i = 0; i < node.Children.Count; i++)
            {
                _children[i] = CreateRuntime(node.Children[i]);
                if (_children[i].ContainsTweens)
                    _containsTweens = true;
            }
        }

        public override void Reset(bool clearCaptured = true)
        {
            IsDone = false;
            _index = 0;
            for (int i = 0; i < _children.Length; i++)
                _children[i].Reset(clearCaptured);
        }

        public override void ResolveForwardEndpoints(IAnimationTarget target, SimulatedPropertyMap state)
        {
            for (int i = 0; i < _children.Length; i++)
                _children[i].ResolveForwardEndpoints(target, state);
        }

        public override float Advance(float dt, IAnimationTarget target, object? context, AdvanceContext ctx, Func<bool> isCancelled)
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
                int childIdx = ctx.Reversed ? (_children.Length - 1 - _index) : _index;
                var child = _children[childIdx];
                remaining = child.Advance(remaining, target, context, ctx, isCancelled);
                if (isCancelled())
                    return 0f;
                if (!child.IsDone)
                    return remaining;

                _index++;
                if (_index >= _children.Length)
                {
                    IsDone = true;
                    return remaining;
                }

                // Allow instant 0-duration nodes (like :clip or :call) to execute in the same tick even when remaining == 0.
                if (remaining <= 0f)
                {
                    if (ctx.Budget is { Exhausted: true })
                        return 0f;
                    int nextIdx = ctx.Reversed ? (_children.Length - 1 - _index) : _index;
                    var next = _children[nextIdx];
                    next.Advance(0f, target, context, ctx, isCancelled);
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
        private readonly bool _containsTweens;
        private float[]? _pendingChildDt;

        public override bool ContainsTweens => _containsTweens;

        public ParallelRuntime(ParallelNode node)
        {
            _children = new NodeRuntime[node.Children.Count];
            for (int i = 0; i < node.Children.Count; i++)
            {
                _children[i] = CreateRuntime(node.Children[i]);
                if (_children[i].ContainsTweens)
                    _containsTweens = true;
            }
        }

        public override void Reset(bool clearCaptured = true)
        {
            IsDone = false;
            _pendingChildDt = null;
            for (int i = 0; i < _children.Length; i++)
                _children[i].Reset(clearCaptured);
        }

        public override void ResolveForwardEndpoints(IAnimationTarget target, SimulatedPropertyMap state)
        {
            for (int i = 0; i < _children.Length; i++)
                _children[i].ResolveForwardEndpoints(target, state);
        }

        public override float Advance(float dt, IAnimationTarget target, object? context, AdvanceContext ctx, Func<bool> isCancelled)
        {
            if (IsDone || isCancelled())
                return dt;
            if (_children.Length == 0)
            {
                IsDone = true;
                return dt;
            }

            bool allDone = true;
            bool hadPendingChildDt = _pendingChildDt is not null;
            bool anyTimeConsumed = false;
            float minLeftover = dt;

            for (int i = 0; i < _children.Length; i++)
            {
                if (isCancelled())
                    return 0f;
                var child = _children[i];
                if (child.IsDone)
                    continue;

                float childDt = dt + (_pendingChildDt is not null ? _pendingChildDt[i] : 0f);
                if (_pendingChildDt is not null)
                    _pendingChildDt[i] = 0f;

                float childLeftover = child.Advance(childDt, target, context, ctx, isCancelled);
                if (isCancelled())
                    return 0f;

                if (childDt - childLeftover > 1e-7f)
                    anyTimeConsumed = true;

                if (ctx.Budget is { Exhausted: true } && !child.IsDone)
                {
                    if (!anyTimeConsumed && !hadPendingChildDt && MathF.Abs(childLeftover - dt) <= 1e-6f)
                        return dt;

                    _pendingChildDt ??= new float[_children.Length];
                    _pendingChildDt[i] += childLeftover;
                    for (int k = i + 1; k < _children.Length; k++)
                    {
                        if (!_children[k].IsDone)
                            _pendingChildDt[k] += dt;
                    }
                    return 0f;
                }

                if (!child.IsDone)
                    allDone = false;
                else if (childLeftover < minLeftover)
                    minLeftover = childLeftover;
            }

            if (allDone)
            {
                _pendingChildDt = null;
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

        public override float Advance(float dt, IAnimationTarget target, object? context, AdvanceContext ctx, Func<bool> isCancelled)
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

        public override bool ContainsTweens => true;

        public TweenRuntime(TweenNode node) => _node = node;

        public override void Reset(bool clearCaptured = true)
        {
            IsDone = false;
            if (clearCaptured)
                _captured = false;
            _elapsed = 0f;
        }

        public override void ResolveForwardEndpoints(IAnimationTarget target, SimulatedPropertyMap state)
        {
            if (!state.TryGet(_node.Property, out _startValue))
                _startValue = _node.Target;

            _endValue = _node.IsRelative ? _startValue.Add(_node.Target) : _node.Target;
            _captured = true;
            state.Set(_node.Property, _endValue);
        }

        public override float Advance(float dt, IAnimationTarget target, object? context, AdvanceContext ctx, Func<bool> isCancelled)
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
                target.TrySetProperty(_node.Property, ctx.Reversed ? _startValue : _endValue);
                IsDone = true;
                return dt;
            }

            _elapsed += dt;
            float rawT = Math.Clamp(_elapsed / _node.Duration, 0f, 1f);
            float evalT = ctx.Reversed ? (1f - rawT) : rawT;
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
        private int _startedRevision;
        private float _baseDurationSeconds;
        private float _waitDuration;
        private float _clipSpeed = 1f;
        private float _elapsed;
        private bool _trackLiveClip;

        public ClipRuntime(ClipNode node) => _node = node;

        public override void Reset(bool clearCaptured = true)
        {
            IsDone = false;
            _started = false;
            _startedRevision = 0;
            _baseDurationSeconds = 0f;
            _waitDuration = 0f;
            _clipSpeed = 1f;
            _elapsed = 0f;
            _trackLiveClip = false;
        }

        public override float Advance(float dt, IAnimationTarget target, object? context, AdvanceContext ctx, Func<bool> isCancelled)
        {
            if (IsDone || isCancelled())
                return dt;

            if (!_started)
            {
                _started = true;
                target.TryPlayClip(_node.ClipName, _node.Loop, _node.Speed, _node.Blend, out float clipDur, out bool loopEffective);
                _startedRevision = target.CurrentClipRevision;

                // Keep non-waiting and looping clips immediate.
                if (!_node.WaitForCompletion || loopEffective)
                {
                    IsDone = true;
                    return dt;
                }

                if (target.TryGetActiveClipStatus(_startedRevision, out var initialStatus))
                {
                    _trackLiveClip = true;
                    _clipSpeed = initialStatus.Speed > 0.001f ? initialStatus.Speed : 1f;
                    _baseDurationSeconds = initialStatus.BaseDurationSeconds > 0f ? initialStatus.BaseDurationSeconds : 0f;
                    _waitDuration = _baseDurationSeconds > 0f
                        ? _baseDurationSeconds / MathF.Max(0.01f, _clipSpeed)
                        : 0f;

                    if (!initialStatus.DurationResolved)
                    {
                        _logger.LogWarning($"Clip wait on '{target.TargetKey}' could not resolve duration for '{_node.ClipName}'; completing immediately.");
                    }

                    if (_waitDuration <= 0f)
                    {
                        IsDone = true;
                        return dt;
                    }

                    if (!ctx.IsSeeking && dt > 0f)
                    {
                        float wallDt = dt / MathF.Max(1e-6f, ctx.SpeedScale);
                        target.AdvanceActiveClipForCurrentFrame(_startedRevision, wallDt);
                    }
                }
                else
                {
                    _trackLiveClip = false;
                    _waitDuration = clipDur > 0f ? clipDur : 0f;
                    if (_waitDuration <= 0f)
                    {
                        IsDone = true;
                        return dt;
                    }
                }
            }

            if (ctx.IsSeeking)
            {
                _elapsed += dt;
                if (_trackLiveClip)
                    target.SyncActiveClipTime(_startedRevision, MathF.Min(_elapsed, _waitDuration) * _clipSpeed);

                if (_elapsed >= _waitDuration)
                {
                    float leftover = _elapsed - _waitDuration;
                    _elapsed = _waitDuration;
                    IsDone = true;
                    return leftover;
                }
                return 0f;
            }

            if (_trackLiveClip)
            {
                if (!target.TryGetActiveClipStatus(_startedRevision, out var status)
                    || !status.MatchesRevision
                    || !status.IsPlaying)
                {
                    IsDone = true;
                    return 0f;
                }

                if (status.BaseDurationSeconds > 0f)
                    _baseDurationSeconds = status.BaseDurationSeconds;

                float effectiveBaseDuration = _baseDurationSeconds;
                if (effectiveBaseDuration <= 0f)
                {
                    IsDone = true;
                    return 0f;
                }

                if (status.TimeSeconds >= effectiveBaseDuration)
                {
                    float overshootWall = status.Speed > 1e-4f
                        ? (status.TimeSeconds - effectiveBaseDuration) / status.Speed
                        : 0f;
                    float leftover = Math.Clamp(overshootWall * ctx.SpeedScale, 0f, dt);
                    IsDone = true;
                    return leftover;
                }

                return 0f;
            }

            float unscaledWallDt = dt / MathF.Max(1e-6f, ctx.SpeedScale);
            _elapsed += unscaledWallDt;
            if (_elapsed >= _waitDuration)
            {
                float overshootWall = _elapsed - _waitDuration;
                _elapsed = _waitDuration;
                IsDone = true;
                return Math.Clamp(overshootWall * ctx.SpeedScale, 0f, dt);
            }
            return 0f;
        }
    }

    private sealed class LoopRuntime : NodeRuntime
    {
        private readonly int _count;
        private readonly NodeRuntime _body;
        private int _completedIterations;
        private List<SimulatedPropertyMap>? _reversedIterationStates;

        public override bool ContainsTweens => _body.ContainsTweens;

        public LoopRuntime(LoopNode node)
        {
            _count = node.Count;
            _body = CreateRuntime(node.Body);
        }

        public override void Reset(bool clearCaptured = true)
        {
            IsDone = false;
            _completedIterations = 0;
            if (clearCaptured)
                _reversedIterationStates = null;
            _body.Reset(clearCaptured);
        }

        public override void ResolveForwardEndpoints(IAnimationTarget target, SimulatedPropertyMap state)
        {
            if (!_body.ContainsTweens)
                return;

            if (_count <= 0)
            {
                _body.ResolveForwardEndpoints(target, state);
                return;
            }

            int snapshotCap = Math.Min(_count, MaxInstantWorkPerAdvance);
            _reversedIterationStates = new List<SimulatedPropertyMap>(snapshotCap);
            for (int i = 0; i < snapshotCap; i++)
            {
                _reversedIterationStates.Add(state.Clone());
                _body.ResolveForwardEndpoints(target, state);
            }
        }

        public override float Advance(float dt, IAnimationTarget target, object? context, AdvanceContext ctx, Func<bool> isCancelled)
        {
            if (IsDone || isCancelled())
                return dt;

            float remaining = dt;
            int guard = 0;
            while ((ctx.Budget is not null || guard < MaxInstantWorkPerAdvance) && !isCancelled())
            {
                if (ctx.Budget is not null && !ctx.Budget.CheckAvailable())
                    return remaining;

                guard++;
                float before = remaining;
                remaining = _body.Advance(remaining, target, context, ctx, isCancelled);
                if (isCancelled())
                    return 0f;
                if (!_body.IsDone)
                    return remaining;

                _completedIterations++;
                ctx.Budget?.Consume();
                if (_count > 0 && _completedIterations >= _count)
                {
                    IsDone = true;
                    return remaining;
                }

                _body.Reset(clearCaptured: true);
                if (ctx.Reversed && _count > 0 && _reversedIterationStates is not null)
                {
                    int forwardIterIdx = _count - 1 - _completedIterations;
                    if (forwardIterIdx >= 0 && forwardIterIdx < _reversedIterationStates.Count)
                        _body.ResolveForwardEndpoints(target, _reversedIterationStates[forwardIterIdx].Clone());
                }

                // Prevent infinite tight loop on 0-duration infinite loop bodies; finite loops run all iterations.
                if (_count <= 0 && (remaining <= 0f || MathF.Abs(before - remaining) <= 1e-7f))
                    return 0f;
            }

            return remaining;
        }
    }

    private sealed class ReverseRuntime : NodeRuntime
    {
        private readonly NodeRuntime _body;
        private bool _endpointsResolved;

        public override bool ContainsTweens => _body.ContainsTweens;

        public ReverseRuntime(ReverseNode node)
        {
            _body = CreateRuntime(node.Body);
        }

        public override void Reset(bool clearCaptured = true)
        {
            IsDone = false;
            if (clearCaptured)
                _endpointsResolved = false;
            _body.Reset(clearCaptured);
        }

        public override void ResolveForwardEndpoints(IAnimationTarget target, SimulatedPropertyMap state)
        {
            if (_body.ContainsTweens)
                _body.ResolveForwardEndpoints(target, state.Clone());
        }

        public override float Advance(float dt, IAnimationTarget target, object? context, AdvanceContext ctx, Func<bool> isCancelled)
        {
            if (IsDone || isCancelled())
                return dt;

            if (!_endpointsResolved && !ctx.Reversed)
            {
                _endpointsResolved = true;
                if (_body.ContainsTweens)
                    _body.ResolveForwardEndpoints(target, new SimulatedPropertyMap(target));
            }

            float leftover = _body.Advance(dt, target, context, ctx with { Reversed = !ctx.Reversed }, isCancelled);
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

        public override float Advance(float dt, IAnimationTarget target, object? context, AdvanceContext ctx, Func<bool> isCancelled)
        {
            if (IsDone || isCancelled())
                return dt;

            if (ctx.FireCallbacks)
            {
                if (ctx.Budget is not null && !ctx.Budget.CheckAvailable())
                    return dt; // Budget exhausted: keep the callback pending without consuming timeline time.
                IsDone = true;
                try
                {
                    _node.Callback(context);
                }
                catch (Exception ex)
                {
                    _logger.LogError($"Animation callback error on '{target.TargetKey}': {ex.Message}");
                }
                ctx.Budget?.Consume();
                return dt;
            }

            IsDone = true;
            return dt;
        }
    }
}
