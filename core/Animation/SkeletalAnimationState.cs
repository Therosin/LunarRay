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

using LunarRay.Core.Entities;
using LunarRay.Core.Rendering;
using MoonSharp.Interpreter;

namespace LunarRay.Core.Animation;

/// <summary>
/// Declarative animation state definition inside a prefab YAML <c>animation.states</c> map.
/// </summary>
public sealed class PrefabAnimationStateSpec
{
    public string Clip { get; init; } = string.Empty;
    public bool Loop { get; init; } = true;
    public float Blend { get; init; } = 0.15f;
    public float Speed { get; init; } = 1.0f;
}

/// <summary>
/// Declarative animation controller specification inside a prefab YAML <c>animation:</c> block.
/// </summary>
public sealed class PrefabAnimationSpec
{
    public string? Model { get; init; }
    public List<string> Sources { get; init; } = [];
    public string? Default { get; init; }
    public float Fps { get; init; } = 60f;
    public Dictionary<string, string> BoneMap { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, PrefabAnimationStateSpec> States { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Per-entity skeletal animation playback & crossfade state.
/// Keeps poses completely independent across entities sharing one cached LoadedModelAsset,
/// and remains safe to tick on a headless dedicated server (no GPU calls during Tick).
/// </summary>
public sealed class SkeletalAnimationState
{
    public const float DefaultClipFps = 60f;

    public PrefabAnimationSpec? Controller { get; private set; }
    private Dictionary<string, string>? _runtimeBoneMap;

    public IReadOnlyDictionary<string, string>? EffectiveBoneMap =>
        _runtimeBoneMap is { Count: > 0 } ? _runtimeBoneMap
        : (Controller?.BoneMap is { Count: > 0 } ? Controller.BoneMap : null);

    public void SetBoneMap(IReadOnlyDictionary<string, string>? map)
    {
        if (map is null || map.Count == 0)
        {
            _runtimeBoneMap = null;
            return;
        }
        _runtimeBoneMap = new Dictionary<string, string>(map, StringComparer.OrdinalIgnoreCase);
    }

    public string? ActiveState { get; private set; }
    public string? ActiveClip { get; private set; }
    public float Time { get; private set; }
    public float Speed { get; private set; } = 1f;
    public bool Loop { get; private set; } = true;

    private bool _hasActiveClip;
    private bool _activeClipDurationResolved;
    private float _activeClipBaseDurationSeconds;

    /// <summary>Whether a clip is active, including a completed non-looping clip whose final pose is held.</summary>
    public bool HasActiveClip => _hasActiveClip;

    /// <summary>True while an active clip is still advancing toward its end; looping clips never complete.</summary>
    public bool IsPlaying => _hasActiveClip && !IsCompleted;

    /// <summary>
    /// True once a non-looping clip has reached its resolved duration. The final pose stays held
    /// (<see cref="HasActiveClip"/> remains true) until a new clip replaces it or <see cref="Stop"/> is called.
    /// </summary>
    public bool IsCompleted { get; private set; }

    public string? PreviousClip { get; private set; }
    public float PreviousTime { get; private set; }
    public float PreviousSpeed { get; private set; } = 1f;
    public bool PreviousLoop { get; private set; } = true;
    public float BlendDuration { get; private set; }
    public float BlendElapsed { get; private set; }

    /// <summary>Monotonically incremented whenever a clip/state transition occurs (used for replication).</summary>
    public int Revision { get; private set; }

    /// <summary>Whether at least one authoritative snapshot has been applied (used for initial sync).</summary>
    private bool _receivedAuthoritativeSnapshot;

    public float ClipFps => Controller is { Fps: > 1f } ? Controller.Fps : DefaultClipFps;

    public void Configure(PrefabAnimationSpec? spec)
    {
        Controller = spec;
        if (spec is not null && !string.IsNullOrWhiteSpace(spec.Default) && string.IsNullOrWhiteSpace(ActiveClip))
        {
            TryPlayState(spec.Default, loopOverride: null, speedOverride: null, blendOverride: 0f, out _);
        }
    }

    public bool TryPlayState(
        string stateName,
        bool? loopOverride,
        float? speedOverride,
        float? blendOverride,
        out float estimatedDuration)
    {
        estimatedDuration = 0f;
        if (Controller is null || string.IsNullOrWhiteSpace(stateName))
            return false;

        string key = stateName.Trim();
        if (!Controller.States.TryGetValue(key, out var stateSpec))
            return false;

        string clipName = string.IsNullOrWhiteSpace(stateSpec.Clip) ? key : stateSpec.Clip.Trim();
        bool loop = loopOverride ?? stateSpec.Loop;
        float rawSpeed = speedOverride ?? (float.IsFinite(stateSpec.Speed) && stateSpec.Speed > 0f ? stateSpec.Speed : 1f);
        float speed = float.IsFinite(rawSpeed) && rawSpeed >= 0f ? rawSpeed : 1f;
        float rawBlend = blendOverride ?? stateSpec.Blend;
        float blend = float.IsFinite(rawBlend) && rawBlend > 0f ? rawBlend : 0f;

        // Avoid restarting the same looping state if already active; non-looping one-shots always restart.
        if (_hasActiveClip
            && loop
            && Loop
            && string.Equals(ActiveState, key, StringComparison.OrdinalIgnoreCase)
            && string.Equals(ActiveClip, clipName, StringComparison.OrdinalIgnoreCase))
        {
            Speed = MathF.Max(0f, speed);
            return true;
        }

        TransitionTo(key, clipName, loop, speed, blend);
        return true;
    }

    public void PlayClip(string clipName, bool loop = true, float speed = 1f, float blend = 0f)
    {
        if (string.IsNullOrWhiteSpace(clipName))
            return;

        float safeSpeed = float.IsFinite(speed) && speed >= 0f ? speed : 1f;
        float safeBlend = float.IsFinite(blend) && blend > 0f ? blend : 0f;

        string trimmed = clipName.Trim();
        if (_hasActiveClip
            && loop
            && Loop
            && string.Equals(ActiveClip, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            Speed = safeSpeed;
            return;
        }

        TransitionTo(stateName: null, trimmed, loop, safeSpeed, safeBlend);
    }

    public void SetSpeed(float speed)
    {
        if (float.IsFinite(speed) && speed >= 0f)
            Speed = speed;
    }

    public void Stop()
    {
        _hasActiveClip = false;
        IsCompleted = false;
        _activeClipDurationResolved = false;
        _activeClipBaseDurationSeconds = 0f;
        ActiveState = null;
        ActiveClip = null;
        PreviousClip = null;
        BlendDuration = 0f;
        BlendElapsed = 0f;
        Time = 0f;
        Revision++;
        _receivedAuthoritativeSnapshot = false;
    }

    internal void SetTime(float timeSeconds)
    {
        if (float.IsFinite(timeSeconds) && timeSeconds >= 0f)
        {
            Time = timeSeconds;
            RefreshCompletion();
        }
    }

    public void Tick(float dt)
    {
        if (!_hasActiveClip || !float.IsFinite(dt) || dt <= 0f || string.IsNullOrWhiteSpace(ActiveClip))
            return;

        Time += dt * Speed;

        if (BlendDuration > 0f && !string.IsNullOrWhiteSpace(PreviousClip))
        {
            BlendElapsed += dt;
            PreviousTime += dt * PreviousSpeed;
            if (BlendElapsed >= BlendDuration)
            {
                PreviousClip = null;
                BlendDuration = 0f;
                BlendElapsed = 0f;
            }
        }

        RefreshCompletion();
    }

    /// <summary>
    /// Marks a non-looping clip completed once <see cref="Time"/> reaches its resolved base duration
    /// (unscaled seconds; <see cref="Time"/> already accumulates speed-scaled time). Looping clips and
    /// clips whose duration cannot be resolved (missing asset/clip) never complete. Recomputed from
    /// <see cref="Time"/> so timeline seeks (<see cref="SetTime"/>) can also clear the flag.
    /// </summary>
    private void RefreshCompletion()
    {
        if (!_hasActiveClip || Loop || string.IsNullOrWhiteSpace(ActiveClip))
        {
            IsCompleted = false;
            return;
        }

        if (!_activeClipDurationResolved
            && TryGetActiveClipBaseDurationSeconds(Controller?.Model, out float baseDuration)
            && float.IsFinite(baseDuration) && baseDuration >= 0f)
        {
            _activeClipBaseDurationSeconds = baseDuration;
            _activeClipDurationResolved = true;
        }

        IsCompleted = _activeClipDurationResolved && Time >= _activeClipBaseDurationSeconds;
    }

    public bool TryGetActiveClipBaseDurationSeconds(string? modelAssetPath, out float baseDurationSeconds)
    {
        baseDurationSeconds = 0f;
        if (string.IsNullOrWhiteSpace(ActiveClip))
            return false;

        string clip = ActiveClip;

        bool TryResolveFromModelAsset(string? path, out float dur)
        {
            dur = 0f;
            if (string.IsNullOrWhiteSpace(path))
                return false;

            if (Raylib_cs.Raylib.IsWindowReady())
            {
                var asset = ModelAssetCache.Shared.GetOrLoad(path);
                if (asset is not null && asset.AnimationCount > 0 && asset.TryFindAnimationInfo(clip, out var info))
                {
                    dur = info.FrameCount > 1 ? (info.FrameCount - 1) / MathF.Max(1f, ClipFps) : 0f;
                    return true;
                }
            }

            return ModelAssetCache.Shared.TryGetClipDurationSeconds(path, clip, out dur);
        }

        if (TryResolveFromModelAsset(modelAssetPath, out baseDurationSeconds))
            return true;

        if (Controller?.Sources is { Count: > 0 } sources)
        {
            for (int i = 0; i < sources.Count; i++)
            {
                string source = sources[i];
                if (Raylib_cs.Raylib.IsWindowReady())
                {
                    var bank = ModelAssetCache.Shared.TryGetOrBeginLoadAnimationBank(source);
                    if (bank is not null && bank.TryFindAnimationInfo(clip, out var info))
                    {
                        baseDurationSeconds = info.FrameCount > 1 ? (info.FrameCount - 1) / MathF.Max(1f, ClipFps) : 0f;
                        return true;
                    }
                }

                if (ModelAssetCache.Shared.TryGetClipDurationSeconds(source, clip, out baseDurationSeconds))
                    return true;
            }
        }

        return false;
    }

    public float GetActiveClipDurationSeconds(string? modelAssetPath)
    {
        if (!TryGetActiveClipBaseDurationSeconds(modelAssetPath, out float baseDur) || baseDur <= 0f)
            return 0f;

        return baseDur / MathF.Max(0.01f, Speed);
    }

    /// <summary>
    /// Applies this entity's current (possibly crossfading) pose to the shared LoadedModelAsset
    /// immediately before drawing. Resolves clips from <paramref name="clipSourceAsset"/> (defaulting
    /// to <paramref name="asset"/>) embedded animations first, then external Controller.Sources banks.
    /// No-op when headless or when no matching clip exists.
    /// </summary>
    public unsafe bool ApplyPoseForDraw(LoadedModelAsset asset, LoadedModelAsset? clipSourceAsset = null)
    {
        if (asset is null || !_hasActiveClip || string.IsNullOrWhiteSpace(ActiveClip))
            return false;

        var sourceAsset = clipSourceAsset ?? asset;
        if (!TryResolveRawClip(sourceAsset, ActiveClip, out Raylib_cs.ModelAnimation* activeAnim, out int activeFrames))
            return false;

        float fps = MathF.Max(1f, ClipFps);
        float activeFrame = ComputeFramePosition(Time * fps, activeFrames, Loop);

        if (BlendDuration > 0f
            && !string.IsNullOrWhiteSpace(PreviousClip)
            && TryResolveRawClip(sourceAsset, PreviousClip, out Raylib_cs.ModelAnimation* prevAnim, out int prevFrames))
        {
            float prevFrame = ComputeFramePosition(PreviousTime * fps, prevFrames, PreviousLoop);
            float blendWeight = Math.Clamp(BlendElapsed / BlendDuration, 0f, 1f);
            if (blendWeight < 0.999f)
                return asset.TryApplyBlendedExternalPose(ref *prevAnim, prevFrame, ref *activeAnim, activeFrame, blendWeight, EffectiveBoneMap);
        }

        return asset.TryApplyExternalInterpolatedPose(ref *activeAnim, activeFrame, EffectiveBoneMap);
    }

    private unsafe bool TryResolveRawClip(
        LoadedModelAsset asset,
        string clipName,
        out Raylib_cs.ModelAnimation* rawAnim,
        out int frameCount)
    {
        rawAnim = null;
        frameCount = 0;

        if (asset.RawAnimations is not null && asset.TryFindAnimationInfo(clipName, out var embedded) && embedded.IsValid)
        {
            rawAnim = &asset.RawAnimations[embedded.Index];
            frameCount = embedded.FrameCount;
            return true;
        }

        if (Controller?.Sources is { Count: > 0 } sources)
        {
            for (int i = 0; i < sources.Count; i++)
            {
                var bank = ModelAssetCache.Shared.TryGetOrBeginLoadAnimationBank(sources[i], out bool isPending);
                if (bank is not null && bank.RawAnimations is not null && bank.TryFindAnimationInfo(clipName, out var ext) && ext.IsValid)
                {
                    rawAnim = &bank.RawAnimations[ext.Index];
                    frameCount = ext.FrameCount;
                    return true;
                }
                if (isPending && ModelAssetCache.Shared.MayPendingSourceContainClip(sources[i], clipName))
                    return false;
            }
        }

        return false;
    }

    /// <summary>
    /// Applies a replicated animation snapshot from the server onto a client replica entity.
    /// </summary>
    public void ApplyReplicated(string? state, string? clip, bool loop, float speed, float blend, int revision, bool playing, float replicatedTime = 0f)
    {
        if (!playing || string.IsNullOrWhiteSpace(clip))
        {
            if (_hasActiveClip)
                Stop();
            Revision = revision;
            return;
        }

        float safeSpeed = float.IsFinite(speed) && speed >= 0f ? speed : 1f;
        float safeBlend = float.IsFinite(blend) && blend > 0f ? blend : 0f;
        float safeTime = float.IsFinite(replicatedTime) && replicatedTime >= 0f ? replicatedTime : 0f;

        if (revision == Revision
            && _hasActiveClip
            && string.Equals(ActiveClip, clip, StringComparison.OrdinalIgnoreCase)
            && string.Equals(ActiveState, state, StringComparison.OrdinalIgnoreCase))
        {
            Loop = loop;
            Speed = safeSpeed;
            if (!_receivedAuthoritativeSnapshot)
            {
                _receivedAuthoritativeSnapshot = true;
                if (safeTime > 0f)
                    Time = safeTime;
            }
            RefreshCompletion();
            return;
        }

        bool isInitialSync = !_receivedAuthoritativeSnapshot;
        TransitionTo(state, clip, loop, safeSpeed, isInitialSync ? 0f : safeBlend);
        if (isInitialSync && safeTime > 0f)
            Time = safeTime;
        RefreshCompletion();
        _receivedAuthoritativeSnapshot = true;
        Revision = revision;
    }

    private void TransitionTo(string? stateName, string clipName, bool loop, float speed, float blend)
    {
        float safeSpeed = float.IsFinite(speed) && speed >= 0f ? speed : 1f;
        float safeBlend = float.IsFinite(blend) && blend > 0f ? blend : 0f;

        if (_hasActiveClip && !string.IsNullOrWhiteSpace(ActiveClip) && safeBlend > 0.001f)
        {
            PreviousClip = ActiveClip;
            PreviousTime = Time;
            PreviousSpeed = Speed;
            PreviousLoop = Loop;
            BlendDuration = safeBlend;
            BlendElapsed = 0f;
        }
        else
        {
            PreviousClip = null;
            BlendDuration = 0f;
            BlendElapsed = 0f;
        }

        ActiveState = stateName;
        ActiveClip = clipName;
        Loop = loop;
        Speed = safeSpeed;
        Time = 0f;
        _hasActiveClip = true;
        IsCompleted = false;
        _activeClipDurationResolved = false;
        _activeClipBaseDurationSeconds = 0f;
        Revision++;
        RefreshCompletion();
    }

    private static float ComputeFramePosition(float rawFrame, int frameCount, bool loop)
    {
        if (frameCount <= 1)
            return 0f;

        if (loop)
        {
            float mod = rawFrame % frameCount;
            return mod < 0f ? mod + frameCount : mod;
        }

        return Math.Clamp(rawFrame, 0f, frameCount - 1);
    }
}

/// <summary>
/// Lua-facing animation controller handle exposed as <c>ctx.entity.Animation</c>.
/// Supports both camelCase (<c>:play("walking")</c>) and PascalCase (<c>:Play("walking")</c>).
/// </summary>
[MoonSharpUserData]
public sealed class EntityAnimationHandle
{
    private readonly EntityNode _entity;
    private readonly EntityManager _manager;

    internal EntityAnimationHandle(EntityNode entity, EntityManager manager)
    {
        _entity = entity;
        _manager = manager;
    }

    [LuaMember("Play a skeletal animation state or clip.", Parameters = "stateOrClip:string;opts?:AnimationPlayOptions|nil")]
    public bool Play(string stateOrClip, DynValue? opts = null)
    {
        if (!_entity.IsAlive || string.IsNullOrWhiteSpace(stateOrClip))
            return false;

        bool? loop = null;
        float? speed = null;
        float? blend = null;
        if (opts is { Type: DataType.Table, Table: var tbl })
        {
            var lv = tbl.Get("loop");
            if (!lv.IsNil()) loop = lv.CastToBool();
            var sv = tbl.Get("speed");
            if (sv.Type == DataType.Number) speed = (float)sv.Number;
            var bv = tbl.Get("blend");
            if (bv.Type == DataType.Number) blend = (float)bv.Number;
        }

        var skeletal = _entity.EnsureSkeletalAnimation();
        if (skeletal.TryPlayState(stateOrClip, loop, speed, blend, out _))
            return true;

        skeletal.PlayClip(stateOrClip, loop ?? true, speed ?? 1f, blend ?? 0f);
        return true;
    }
    [LuaMember("Play a skeletal animation state or clip.", Parameters = "stateOrClip:string;opts?:AnimationPlayOptions|nil")]
    public bool play(string stateOrClip, DynValue? opts = null) => Play(stateOrClip, opts);

    [LuaMember("Play a skeletal clip directly.", Parameters = "clipName:string;opts?:AnimationPlayOptions|nil")]
    public void PlayClip(string clipName, DynValue? opts = null)
    {
        if (!_entity.IsAlive || string.IsNullOrWhiteSpace(clipName))
            return;

        bool loop = true;
        float speed = 1f;
        float blend = 0f;
        if (opts is { Type: DataType.Table, Table: var tbl })
        {
            var lv = tbl.Get("loop");
            if (!lv.IsNil()) loop = lv.CastToBool();
            var sv = tbl.Get("speed");
            if (sv.Type == DataType.Number) speed = (float)sv.Number;
            var bv = tbl.Get("blend");
            if (bv.Type == DataType.Number) blend = (float)bv.Number;
        }

        _entity.EnsureSkeletalAnimation().PlayClip(clipName, loop, speed, blend);
    }
    [LuaMember("Play a skeletal clip directly.", Parameters = "clipName:string;opts?:AnimationPlayOptions|nil")]
    public void playClip(string clipName, DynValue? opts = null) => PlayClip(clipName, opts);

    public void Stop()
    {
        _entity.SkeletalAnimation?.Stop();
        _manager.Animations.CancelForTarget($"entity:{_entity.EntityId}");
    }
    public void stop() => Stop();

    public void StopTimelines() => _manager.Animations.CancelForTarget($"entity:{_entity.EntityId}");
    public void stopTimelines() => StopTimelines();

    public void SetSpeed(double speed) => _entity.SkeletalAnimation?.SetSpeed((float)speed);
    public void setSpeed(double speed) => SetSpeed(speed);

    [LuaMember("Set or clear the model-to-animation bone map.", Parameters = "mapTable?:table<string,string>|nil")]
    public void SetBoneMap(DynValue? mapTable)
    {
        if (mapTable is null || mapTable.IsNil())
        {
            _entity.SkeletalAnimation?.SetBoneMap(null);
            return;
        }
        if (mapTable.Type != DataType.Table || mapTable.Table is null)
            throw new ScriptRuntimeException("setBoneMap expects a table mapping modelBoneName -> animBoneName.");

        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in mapTable.Table.Pairs)
        {
            if (pair.Key.Type == DataType.String && pair.Value.Type == DataType.String)
                dict[pair.Key.String] = pair.Value.String;
        }
        _entity.EnsureSkeletalAnimation().SetBoneMap(dict);
    }
    [LuaMember("Set or clear the model-to-animation bone map.", Parameters = "mapTable?:table<string,string>|nil")]
    public void setBoneMap(DynValue? mapTable) => SetBoneMap(mapTable);

    [LuaMember("Get the current skeletal animation name, if any.", Returns = "string|nil")]
    public string? GetState() => _entity.SkeletalAnimation?.ActiveState;
    [LuaMember("Get the current skeletal animation name, if any.", Returns = "string|nil")]
    public string? getState() => GetState();

    [LuaMember("Get the current skeletal animation name, if any.", Returns = "string|nil")]
    public string? GetClip() => _entity.SkeletalAnimation?.ActiveClip;
    [LuaMember("Get the current skeletal animation name, if any.", Returns = "string|nil")]
    public string? getClip() => GetClip();

    public bool IsPlaying() => _entity.SkeletalAnimation?.IsPlaying ?? false;
    public bool isPlaying() => IsPlaying();
}
