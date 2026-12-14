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

namespace LunarRay.Core.Animation;

/// <summary>
/// Native C# animation scheduler owned by EntityManager (and usable standalone for UI/tests).
/// Executes timeline playbacks frame-rate-independently without invoking Lua every frame.
/// </summary>
public sealed class AnimationScheduler
{
    private long _nextPlaybackId;
    private readonly List<AnimationPlayback> _active = [];
    private readonly List<AnimationPlayback> _tickScratch = [];

    public int ActiveCount => _active.Count;

    public AnimationPlayback Run(
        AnimationDefinition definition,
        IAnimationTarget target,
        object? context = null,
        bool replaceExistingForTarget = false)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(target);

        if (replaceExistingForTarget)
            CancelForTarget(target.TargetKey);

        var playback = new AnimationPlayback(Interlocked.Increment(ref _nextPlaybackId), definition, target, context, this);
        if (playback.IsActive)
            _active.Add(playback);
        playback.Prime();
        if (!playback.IsActive)
            _active.Remove(playback);

        return playback;
    }

    internal void EnsureEnrolled(AnimationPlayback playback)
    {
        if (playback is null || !playback.IsActive)
            return;
        if (!_active.Contains(playback))
            _active.Add(playback);
    }

    public void Tick(float dt)
    {
        if (!float.IsFinite(dt) || dt <= 0f || _active.Count == 0)
            return;

        _tickScratch.Clear();
        _tickScratch.AddRange(_active);

        for (int i = 0; i < _tickScratch.Count; i++)
        {
            var playback = _tickScratch[i];
            if (!playback.IsActive)
                continue;
            playback.Advance(dt);
        }

        _tickScratch.Clear();

        for (int i = _active.Count - 1; i >= 0; i--)
        {
            if (!_active[i].IsActive)
                _active.RemoveAt(i);
        }
    }

    public int CancelForTarget(string targetKey)
    {
        if (string.IsNullOrWhiteSpace(targetKey) || _active.Count == 0)
            return 0;

        int cancelled = 0;
        for (int i = _active.Count - 1; i >= 0; i--)
        {
            if (string.Equals(_active[i].TargetKey, targetKey, StringComparison.OrdinalIgnoreCase))
            {
                _active[i].Cancel();
                _active.RemoveAt(i);
                cancelled++;
            }
        }
        return cancelled;
    }

    public void Clear()
    {
        for (int i = 0; i < _active.Count; i++)
            _active[i].Cancel();
        _active.Clear();
    }
}
