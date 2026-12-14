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
using Raylib_cs;

namespace LunarRay.Core.Animation;

public enum AnimationValueKind
{
    Scalar = 0,
    Vec3 = 1,
    Color = 2,
}

/// <summary>
/// Value union for interpolated animation properties (scalar, Vector3, or RGBA color in 0..255).
/// </summary>
public readonly struct AnimationValue
{
    public AnimationValueKind Kind { get; }
    public Vector4 Components { get; }

    private AnimationValue(AnimationValueKind kind, Vector4 components)
    {
        Kind = kind;
        Components = components;
    }

    public static AnimationValue FromScalar(float v) => new(AnimationValueKind.Scalar, new Vector4(v, 0f, 0f, 0f));
    public static AnimationValue FromVec3(Vector3 v) => new(AnimationValueKind.Vec3, new Vector4(v.X, v.Y, v.Z, 0f));
    public static AnimationValue FromColor(Color c) => new(AnimationValueKind.Color, new Vector4(c.R, c.G, c.B, c.A));
    public static AnimationValue FromColor(float r, float g, float b, float a = 255f)
        => new(AnimationValueKind.Color, new Vector4(r, g, b, a));

    public float AsScalar() => Components.X;
    public Vector3 AsVec3() => new(Components.X, Components.Y, Components.Z);
    public Color AsColor() => new(
        (byte)Math.Clamp((int)MathF.Round(Components.X), 0, 255),
        (byte)Math.Clamp((int)MathF.Round(Components.Y), 0, 255),
        (byte)Math.Clamp((int)MathF.Round(Components.Z), 0, 255),
        (byte)Math.Clamp((int)MathF.Round(Components.W), 0, 255));

    public AnimationValue Add(AnimationValue delta)
    {
        if (Kind == AnimationValueKind.Scalar && delta.Kind == AnimationValueKind.Scalar)
            return FromScalar(Components.X + delta.Components.X);
        if (Kind == AnimationValueKind.Vec3 && delta.Kind == AnimationValueKind.Vec3)
            return FromVec3(AsVec3() + delta.AsVec3());
        return new(Kind, Components + delta.Components);
    }

    public static AnimationValue Lerp(AnimationValue a, AnimationValue b, float t)
        => new(b.Kind, Vector4.Lerp(a.Components, b.Components, t));
}

public abstract class AnimationNode
{
    /// <summary>Estimated finite duration in seconds, or float.PositiveInfinity for infinite loops.</summary>
    public abstract float EstimateDuration();
}

public sealed class SequenceNode : AnimationNode
{
    public IReadOnlyList<AnimationNode> Children { get; }

    public SequenceNode(IReadOnlyList<AnimationNode> children)
    {
        Children = children;
    }

    public override float EstimateDuration()
    {
        float total = 0f;
        for (int i = 0; i < Children.Count; i++)
        {
            float d = Children[i].EstimateDuration();
            if (float.IsPositiveInfinity(d))
                return float.PositiveInfinity;
            total += d;
        }
        return total;
    }
}

public sealed class ParallelNode : AnimationNode
{
    public IReadOnlyList<AnimationNode> Children { get; }

    public ParallelNode(IReadOnlyList<AnimationNode> children)
    {
        Children = children;
    }

    public override float EstimateDuration()
    {
        float max = 0f;
        for (int i = 0; i < Children.Count; i++)
        {
            float d = Children[i].EstimateDuration();
            if (float.IsPositiveInfinity(d))
                return float.PositiveInfinity;
            if (d > max)
                max = d;
        }
        return max;
    }
}

public sealed class WaitNode : AnimationNode
{
    public float Duration { get; }

    public WaitNode(float duration)
    {
        Duration = float.IsFinite(duration) && duration > 0f ? duration : 0f;
    }

    public override float EstimateDuration() => Duration;
}

public sealed class TweenNode : AnimationNode
{
    public string Property { get; }
    public AnimationValue Target { get; }
    public bool IsRelative { get; }
    public float Duration { get; }
    public EasingKind Easing { get; }

    public TweenNode(string property, AnimationValue target, bool isRelative, float duration, EasingKind easing)
    {
        Property = property;
        Target = target;
        IsRelative = isRelative;
        Duration = float.IsFinite(duration) && duration > 0f ? duration : 0f;
        Easing = easing;
    }

    public override float EstimateDuration() => Duration;
}

public sealed class ClipNode : AnimationNode
{
    public string ClipName { get; }
    public bool? Loop { get; }
    public float? Speed { get; }
    public float? Blend { get; }
    public bool WaitForCompletion { get; }

    public ClipNode(string clipName, bool? loop = null, float? speed = null, float? blend = null, bool waitForCompletion = false)
    {
        ClipName = clipName;
        Loop = loop;
        Speed = speed;
        Blend = blend;
        WaitForCompletion = waitForCompletion;
    }

    public override float EstimateDuration() => 0f;
}

public sealed class LoopNode : AnimationNode
{
    public AnimationNode Body { get; }

    /// <summary>Total number of iterations. 0 or negative means infinite loop.</summary>
    public int Count { get; }

    public LoopNode(AnimationNode body, int count)
    {
        Body = body;
        Count = count;
    }

    public override float EstimateDuration()
    {
        if (Count <= 0)
            return float.PositiveInfinity;
        float bodyDur = Body.EstimateDuration();
        return float.IsPositiveInfinity(bodyDur) ? float.PositiveInfinity : bodyDur * Count;
    }
}

public sealed class ReverseNode : AnimationNode
{
    public AnimationNode Body { get; }

    public ReverseNode(AnimationNode body)
    {
        Body = body;
    }

    public override float EstimateDuration() => Body.EstimateDuration();
}

public sealed class CallbackNode : AnimationNode
{
    public Action<object?> Callback { get; }

    public CallbackNode(Action<object?> callback)
    {
        Callback = callback;
    }

    public override float EstimateDuration() => 0f;
}

/// <summary>
/// Immutable, reusable animation timeline definition.
/// Calling Run() on an AnimationScheduler creates an independent AnimationPlayback instance.
/// </summary>
public sealed class AnimationDefinition
{
    public AnimationNode Root { get; }
    public float EstimatedDuration { get; }

    public AnimationDefinition(AnimationNode root)
    {
        Root = root ?? throw new ArgumentNullException(nameof(root));
        EstimatedDuration = root.EstimateDuration();
    }
}
