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
using LunarRay.Core.Entities;
using LunarRay.Core.Renderer;
using MoonSharp.Interpreter;
using Raylib_cs;

namespace LunarRay.Core.Animation;

/// <summary>
/// Live progress snapshot for an entity's currently active skeletal clip.
/// </summary>
public readonly record struct ActiveClipStatus(
    bool IsPlaying,
    bool MatchesRevision,
    float TimeSeconds,
    float BaseDurationSeconds,
    float Speed,
    bool DurationResolved);

/// <summary>
/// Abstraction for any object that can be driven by the native animation scheduler
/// (EntityNode, PointLightNode, LunarUI Lua tables, cameras, etc.).
/// </summary>
public interface IAnimationTarget
{
    bool IsAlive { get; }
    string TargetKey { get; }

    bool TryGetProperty(string property, out AnimationValue value);
    bool TrySetProperty(string property, AnimationValue value);

    /// <summary>
    /// Plays a skeletal clip or named animation controller state on this target.
    /// Returns true if handled; clipDuration is > 0 when a finite clip length is known,
    /// and loopEffective reports the resolved looping behavior (explicit override wins,
    /// otherwise the named state's configured flag, defaulting to looping for raw clips).
    /// </summary>
    bool TryPlayClip(string clipOrState, bool? loop, float? speed, float? blend, out float clipDuration, out bool loopEffective);

    int CurrentClipRevision => 0;
    bool TryGetActiveClipStatus(int expectedRevision, out ActiveClipStatus status)
    {
        status = default;
        return false;
    }
    void AdvanceActiveClipForCurrentFrame(int expectedRevision, float wallDt) { }
    void SyncActiveClipTime(int expectedRevision, float clipTimeSeconds) { }
    string CanonicalizePropertyKey(string property) => property;
    bool UsesCompositePropertyAliases => false;
}

/// <summary>
/// Drives EntityNode transform, visual properties, attached point lights, and skeletal animation.
/// </summary>
public sealed class EntityAnimationTarget : IAnimationTarget
{
    private readonly EntityNode _entity;
    private readonly PointLightManager? _pointLights;

    public EntityNode Entity => _entity;
    public bool IsAlive => _entity.IsAlive;
    public string TargetKey => $"entity:{_entity.EntityId}";

    public EntityAnimationTarget(EntityNode entity, PointLightManager? pointLights = null)
    {
        _entity = entity ?? throw new ArgumentNullException(nameof(entity));
        _pointLights = pointLights;
    }

    public bool TryGetProperty(string property, out AnimationValue value)
    {
        value = default;
        if (!_entity.IsAlive)
            return false;

        switch (NormalizeProperty(property))
        {
            case "position":
                value = AnimationValue.FromVec3(_entity.Position);
                return true;
            case "x":
                value = AnimationValue.FromScalar(_entity.Position.X);
                return true;
            case "y":
                value = AnimationValue.FromScalar(_entity.Position.Y);
                return true;
            case "z":
                value = AnimationValue.FromScalar(_entity.Position.Z);
                return true;
            case "visualoffset":
                value = AnimationValue.FromVec3(_entity.VisualOffset);
                return true;
            case "visualoffsetx":
                value = AnimationValue.FromScalar(_entity.VisualOffset.X);
                return true;
            case "visualoffsety":
                value = AnimationValue.FromScalar(_entity.VisualOffset.Y);
                return true;
            case "visualoffsetz":
                value = AnimationValue.FromScalar(_entity.VisualOffset.Z);
                return true;
            case "rotation":
                value = AnimationValue.FromVec3(_entity.RotationEulerDeg);
                return true;
            case "rotationx":
            case "pitch":
                value = AnimationValue.FromScalar(_entity.RotationEulerDeg.X);
                return true;
            case "rotationy":
            case "yaw":
                value = AnimationValue.FromScalar(_entity.RotationEulerDeg.Y);
                return true;
            case "rotationz":
            case "roll":
                value = AnimationValue.FromScalar(_entity.RotationEulerDeg.Z);
                return true;
            case "scale":
                value = AnimationValue.FromVec3(_entity.Scale);
                return true;
            case "scalex":
                value = AnimationValue.FromScalar(_entity.Scale.X);
                return true;
            case "scaley":
                value = AnimationValue.FromScalar(_entity.Scale.Y);
                return true;
            case "scalez":
                value = AnimationValue.FromScalar(_entity.Scale.Z);
                return true;
            case "visualscale":
                value = AnimationValue.FromVec3(_entity.VisualScale);
                return true;
            case "visualscalex":
                value = AnimationValue.FromScalar(_entity.VisualScale.X);
                return true;
            case "visualscaley":
                value = AnimationValue.FromScalar(_entity.VisualScale.Y);
                return true;
            case "visualscalez":
                value = AnimationValue.FromScalar(_entity.VisualScale.Z);
                return true;
            case "color":
                value = AnimationValue.FromColor(_entity.Color);
                return true;
            case "opacity":
            case "alpha":
                value = AnimationValue.FromScalar(_entity.Color.A / 255f);
                return true;
            case "emission":
            case "emissionintensity":
                value = AnimationValue.FromScalar(_entity.EmissionIntensity);
                return true;
            case "lightintensity":
                value = AnimationValue.FromScalar(GetAttachedLightIntensity());
                return true;
            default:
                return false;
        }
    }

    public bool TrySetProperty(string property, AnimationValue value)
    {
        if (!_entity.IsAlive || !IsFiniteValue(value))
            return false;

        switch (NormalizeProperty(property))
        {
            case "position":
                _entity.SetPosition(value.AsVec3());
                return true;
            case "x":
                _entity.SetPosition(new Vector3(value.AsScalar(), _entity.Position.Y, _entity.Position.Z));
                return true;
            case "y":
                _entity.SetPosition(new Vector3(_entity.Position.X, value.AsScalar(), _entity.Position.Z));
                return true;
            case "z":
                _entity.SetPosition(new Vector3(_entity.Position.X, _entity.Position.Y, value.AsScalar()));
                return true;
            case "visualoffset":
                _entity.VisualOffset = value.AsVec3();
                return true;
            case "visualoffsetx":
                _entity.VisualOffset = new Vector3(value.AsScalar(), _entity.VisualOffset.Y, _entity.VisualOffset.Z);
                return true;
            case "visualoffsety":
                _entity.VisualOffset = new Vector3(_entity.VisualOffset.X, value.AsScalar(), _entity.VisualOffset.Z);
                return true;
            case "visualoffsetz":
                _entity.VisualOffset = new Vector3(_entity.VisualOffset.X, _entity.VisualOffset.Y, value.AsScalar());
                return true;
            case "rotation":
                _entity.SetRotationEuler(value.AsVec3());
                return true;
            case "rotationx":
            case "pitch":
                _entity.SetRotationEuler(new Vector3(value.AsScalar(), _entity.RotationEulerDeg.Y, _entity.RotationEulerDeg.Z));
                return true;
            case "rotationy":
            case "yaw":
                _entity.SetRotationEuler(new Vector3(_entity.RotationEulerDeg.X, value.AsScalar(), _entity.RotationEulerDeg.Z));
                return true;
            case "rotationz":
            case "roll":
                _entity.SetRotationEuler(new Vector3(_entity.RotationEulerDeg.X, _entity.RotationEulerDeg.Y, value.AsScalar()));
                return true;
            case "scale":
                _entity.SetScale(ClampScale(value.AsVec3()));
                return true;
            case "scalex":
                _entity.SetScale(ClampScale(new Vector3(value.AsScalar(), _entity.Scale.Y, _entity.Scale.Z)));
                return true;
            case "scaley":
                _entity.SetScale(ClampScale(new Vector3(_entity.Scale.X, value.AsScalar(), _entity.Scale.Z)));
                return true;
            case "scalez":
                _entity.SetScale(ClampScale(new Vector3(_entity.Scale.X, _entity.Scale.Y, value.AsScalar())));
                return true;
            case "visualscale":
                _entity.VisualScale = ClampScale(value.AsVec3());
                return true;
            case "visualscalex":
                _entity.VisualScale = ClampScale(new Vector3(value.AsScalar(), _entity.VisualScale.Y, _entity.VisualScale.Z));
                return true;
            case "visualscaley":
                _entity.VisualScale = ClampScale(new Vector3(_entity.VisualScale.X, value.AsScalar(), _entity.VisualScale.Z));
                return true;
            case "visualscalez":
                _entity.VisualScale = ClampScale(new Vector3(_entity.VisualScale.X, _entity.VisualScale.Y, value.AsScalar()));
                return true;
            case "color":
                _entity.Color = value.AsColor();
                return true;
            case "opacity":
            case "alpha":
            {
                float alpha01 = value.AsScalar();
                if (alpha01 > 1.001f)
                    alpha01 /= 255f;
                byte a = (byte)Math.Clamp((int)MathF.Round(alpha01 * 255f), 0, 255);
                var c = _entity.Color;
                _entity.Color = new Color(c.R, c.G, c.B, a);
                return true;
            }
            case "emission":
            case "emissionintensity":
            {
                float e = MathF.Max(0f, value.AsScalar());
                _entity.EmissionIntensity = e;
                _entity.IsEmissive = e > 0.001f;
                return true;
            }
            case "lightintensity":
                SetAttachedLightIntensity(Math.Clamp(value.AsScalar(), 0f, 16f));
                return true;
            default:
                return false;
        }
    }

    public int CurrentClipRevision => _entity.SkeletalAnimation?.Revision ?? 0;
    public bool UsesCompositePropertyAliases => true;

    public string CanonicalizePropertyKey(string property) => NormalizeProperty(property) switch
    {
        "pitch" => "rotationx",
        "yaw" => "rotationy",
        "roll" => "rotationz",
        "alpha" => "opacity",
        "emissionintensity" => "emission",
        var norm => norm,
    };

    public bool TryGetActiveClipStatus(int expectedRevision, out ActiveClipStatus status)
    {
        if (_entity.SkeletalAnimation is not { } anim)
        {
            status = new ActiveClipStatus(false, false, 0f, 0f, 1f, false);
            return true;
        }

        bool matches = anim.Revision == expectedRevision;
        float baseDur = 0f;
        bool resolved = matches && anim.TryGetActiveClipBaseDurationSeconds(_entity.VisualModel, out baseDur);
        // Status.IsPlaying reports clip presence; ClipRuntime separately detects completion via Time >= duration.
        status = new ActiveClipStatus(anim.HasActiveClip, matches, anim.Time, resolved ? baseDur : 0f, anim.Speed, resolved);
        return true;
    }

    public void AdvanceActiveClipForCurrentFrame(int expectedRevision, float wallDt)
    {
        if (_entity.SkeletalAnimation is { HasActiveClip: true } anim
            && anim.Revision == expectedRevision
            && float.IsFinite(wallDt)
            && wallDt > 0f)
        {
            anim.Tick(wallDt);
        }
    }

    public void SyncActiveClipTime(int expectedRevision, float clipTimeSeconds)
    {
        if (_entity.SkeletalAnimation is { HasActiveClip: true } anim
            && anim.Revision == expectedRevision)
        {
            anim.SetTime(clipTimeSeconds);
        }
    }

    public bool TryPlayClip(string clipOrState, bool? loop, float? speed, float? blend, out float clipDuration, out bool loopEffective)
    {
        clipDuration = 0f;
        loopEffective = loop ?? true;
        if (!_entity.IsAlive || string.IsNullOrWhiteSpace(clipOrState))
            return false;

        var anim = _entity.EnsureSkeletalAnimation();
        if (anim.TryPlayState(clipOrState, loop, speed, blend, out _))
        {
            loopEffective = anim.Loop;
            clipDuration = anim.GetActiveClipDurationSeconds(_entity.VisualModel);
            return true;
        }

        anim.PlayClip(clipOrState, loop ?? true, speed ?? 1f, blend ?? 0f);
        loopEffective = anim.Loop;
        clipDuration = anim.GetActiveClipDurationSeconds(_entity.VisualModel);
        return true;
    }

    private float GetAttachedLightIntensity()
    {
        if (_pointLights is null)
            return 0f;

        foreach (var light in _pointLights.GetAttachedLights(_entity.EntityId))
            return light.Intensity;

        return 0f;
    }

    private void SetAttachedLightIntensity(float intensity)
    {
        if (_pointLights is null)
            return;

        foreach (var light in _pointLights.GetAttachedLights(_entity.EntityId))
        {
            light.Intensity = intensity;
            light.Enabled = intensity > 0.001f;
        }
    }

    private static Vector3 ClampScale(Vector3 s) => new(
        MathF.Max(0.001f, s.X),
        MathF.Max(0.001f, s.Y),
        MathF.Max(0.001f, s.Z));

    internal static bool IsFiniteValue(AnimationValue v) => v.Kind switch
    {
        AnimationValueKind.Scalar => float.IsFinite(v.Components.X),
        AnimationValueKind.Vec3 => float.IsFinite(v.Components.X) && float.IsFinite(v.Components.Y) && float.IsFinite(v.Components.Z),
        AnimationValueKind.Color => float.IsFinite(v.Components.X) && float.IsFinite(v.Components.Y) && float.IsFinite(v.Components.Z) && float.IsFinite(v.Components.W),
        _ => false,
    };

    internal static string NormalizeProperty(string property)
    {
        if (string.IsNullOrWhiteSpace(property))
            return string.Empty;

        Span<char> buf = stackalloc char[Math.Min(property.Length, 48)];
        int len = 0;
        for (int i = 0; i < property.Length && len < buf.Length; i++)
        {
            char c = property[i];
            if (c is '_' or '-' or ' ')
                continue;
            buf[len++] = char.ToLowerInvariant(c);
        }
        return new string(buf[..len]);
    }
}

/// <summary>
/// Drives a standalone PointLightNode directly.
/// </summary>
public sealed class PointLightAnimationTarget : IAnimationTarget
{
    private readonly PointLightNode _light;

    public bool IsAlive => _light.IsAlive;
    public string TargetKey => $"light:{_light.Id}";

    public PointLightAnimationTarget(PointLightNode light)
    {
        _light = light ?? throw new ArgumentNullException(nameof(light));
    }

    public bool TryGetProperty(string property, out AnimationValue value)
    {
        value = default;
        if (!_light.IsAlive)
            return false;

        switch (EntityAnimationTarget.NormalizeProperty(property))
        {
            case "position":
                value = AnimationValue.FromVec3(_light.Position);
                return true;
            case "x":
                value = AnimationValue.FromScalar(_light.Position.X);
                return true;
            case "y":
                value = AnimationValue.FromScalar(_light.Position.Y);
                return true;
            case "z":
                value = AnimationValue.FromScalar(_light.Position.Z);
                return true;
            case "intensity":
            case "lightintensity":
                value = AnimationValue.FromScalar(_light.Intensity);
                return true;
            case "radius":
                value = AnimationValue.FromScalar(_light.Radius);
                return true;
            case "color":
                value = AnimationValue.FromColor(_light.Color.X * 255f, _light.Color.Y * 255f, _light.Color.Z * 255f, 255f);
                return true;
            default:
                return false;
        }
    }

    public bool TrySetProperty(string property, AnimationValue value)
    {
        if (!_light.IsAlive || !EntityAnimationTarget.IsFiniteValue(value))
            return false;

        switch (EntityAnimationTarget.NormalizeProperty(property))
        {
            case "position":
                _light.Position = value.AsVec3();
                return true;
            case "x":
                _light.Position = new Vector3(value.AsScalar(), _light.Position.Y, _light.Position.Z);
                return true;
            case "y":
                _light.Position = new Vector3(_light.Position.X, value.AsScalar(), _light.Position.Z);
                return true;
            case "z":
                _light.Position = new Vector3(_light.Position.X, _light.Position.Y, value.AsScalar());
                return true;
            case "intensity":
            case "lightintensity":
                _light.Intensity = Math.Clamp(value.AsScalar(), 0f, 16f);
                _light.Enabled = _light.Intensity > 0.001f;
                return true;
            case "radius":
                _light.Radius = Math.Clamp(value.AsScalar(), 0.5f, 128f);
                return true;
            case "color":
            {
                var c = value.AsColor();
                _light.Color = new Vector3(c.R / 255f, c.G / 255f, c.B / 255f);
                return true;
            }
            default:
                return false;
        }
    }

    public bool UsesCompositePropertyAliases => true;

    public string CanonicalizePropertyKey(string property) => EntityAnimationTarget.NormalizeProperty(property) switch
    {
        "lightintensity" => "intensity",
        var norm => norm,
    };

    public bool TryPlayClip(string clipOrState, bool? loop, float? speed, float? blend, out float clipDuration, out bool loopEffective)
    {
        clipDuration = 0f;
        loopEffective = false;
        return false;
    }
}

/// <summary>
/// Drives arbitrary numeric/color/vector fields on a Lua table (e.g. LunarUI elements or custom state).
/// </summary>
public sealed class LuaTableAnimationTarget : IAnimationTarget
{
    private readonly Table _table;
    private readonly string _key;

    public bool IsAlive => true;
    public string TargetKey => _key;

    public LuaTableAnimationTarget(Table table, string? key = null)
    {
        _table = table ?? throw new ArgumentNullException(nameof(table));
        _key = string.IsNullOrWhiteSpace(key) ? $"lua_table:{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(table)}" : key;
    }

    public bool TryGetProperty(string property, out AnimationValue value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(property))
            return false;

        var raw = _table.Get(property);
        if (raw.Type == DataType.Number)
        {
            value = AnimationValue.FromScalar((float)raw.Number);
            return true;
        }

        if (raw.Type == DataType.Table && raw.Table is { } tbl)
        {
            var r = tbl.Get("r");
            var g = tbl.Get("g");
            var b = tbl.Get("b");
            if (r.Type == DataType.Number && g.Type == DataType.Number && b.Type == DataType.Number)
            {
                var a = tbl.Get("a");
                value = AnimationValue.FromColor((float)r.Number, (float)g.Number, (float)b.Number,
                    a.Type == DataType.Number ? (float)a.Number : 255f);
                return true;
            }

            var x = tbl.Get("x");
            var y = tbl.Get("y");
            var z = tbl.Get("z");
            if (x.Type == DataType.Number && y.Type == DataType.Number && z.Type == DataType.Number)
            {
                value = AnimationValue.FromVec3(new Vector3((float)x.Number, (float)y.Number, (float)z.Number));
                return true;
            }
        }

        return false;
    }

    public bool TrySetProperty(string property, AnimationValue value)
    {
        if (string.IsNullOrWhiteSpace(property))
            return false;

        switch (value.Kind)
        {
            case AnimationValueKind.Scalar:
                _table.Set(property, DynValue.NewNumber(value.AsScalar()));
                return true;
            case AnimationValueKind.Vec3:
            {
                var v = value.AsVec3();
                var existing = _table.Get(property);
                var tbl = existing.Type == DataType.Table ? existing.Table : new Table(_table.OwnerScript);
                tbl.Set("x", DynValue.NewNumber(v.X));
                tbl.Set("y", DynValue.NewNumber(v.Y));
                tbl.Set("z", DynValue.NewNumber(v.Z));
                _table.Set(property, DynValue.NewTable(tbl));
                return true;
            }
            case AnimationValueKind.Color:
            {
                var c = value.AsColor();
                var existing = _table.Get(property);
                var tbl = existing.Type == DataType.Table ? existing.Table : new Table(_table.OwnerScript);
                tbl.Set("r", DynValue.NewNumber(c.R));
                tbl.Set("g", DynValue.NewNumber(c.G));
                tbl.Set("b", DynValue.NewNumber(c.B));
                tbl.Set("a", DynValue.NewNumber(c.A));
                _table.Set(property, DynValue.NewTable(tbl));
                return true;
            }
            default:
                return false;
        }
    }

    public bool TryPlayClip(string clipOrState, bool? loop, float? speed, float? blend, out float clipDuration, out bool loopEffective)
    {
        clipDuration = 0f;
        loopEffective = false;
        return false;
    }
}
