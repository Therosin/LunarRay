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

public enum EasingKind
{
    Linear = 0,
    InQuad,
    OutQuad,
    InOutQuad,
    InCubic,
    OutCubic,
    InOutCubic,
    InQuart,
    OutQuart,
    InOutQuart,
    InSine,
    OutSine,
    InOutSine,
    InExpo,
    OutExpo,
    InOutExpo,
    InBack,
    OutBack,
    InOutBack,
    OutBounce,
    Step,
}

public static class EasingFunctions
{
    public static EasingKind Parse(string? name, EasingKind fallback = EasingKind.Linear)
    {
        if (string.IsNullOrWhiteSpace(name))
            return fallback;

        // Normalize: strip underscores, hyphens, spaces, and optional "ease" prefix.
        Span<char> buf = stackalloc char[Math.Min(name.Length, 48)];
        int len = 0;
        for (int i = 0; i < name.Length && len < buf.Length; i++)
        {
            char c = name[i];
            if (c is '_' or '-' or ' ')
                continue;
            buf[len++] = char.ToLowerInvariant(c);
        }

        ReadOnlySpan<char> key = buf[..len];
        if (key.StartsWith("ease", StringComparison.Ordinal) && key.Length > 4)
            key = key[4..];

        return key switch
        {
            "linear" => EasingKind.Linear,
            "inquad" or "quadin" => EasingKind.InQuad,
            "outquad" or "quadout" => EasingKind.OutQuad,
            "inoutquad" or "quadinout" => EasingKind.InOutQuad,
            "incubic" or "cubicin" => EasingKind.InCubic,
            "outcubic" or "cubicout" => EasingKind.OutCubic,
            "inoutcubic" or "cubicinout" => EasingKind.InOutCubic,
            "inquart" or "quartin" => EasingKind.InQuart,
            "outquart" or "quartout" => EasingKind.OutQuart,
            "inoutquart" or "quartinout" => EasingKind.InOutQuart,
            "insine" or "sinein" => EasingKind.InSine,
            "outsine" or "sineout" => EasingKind.OutSine,
            "inoutsine" or "sineinout" => EasingKind.InOutSine,
            "inexpo" or "expoin" => EasingKind.InExpo,
            "outexpo" or "expoout" => EasingKind.OutExpo,
            "inoutexpo" or "expoinout" => EasingKind.InOutExpo,
            "inback" or "backin" => EasingKind.InBack,
            "outback" or "backout" => EasingKind.OutBack,
            "inoutback" or "backinout" => EasingKind.InOutBack,
            "outbounce" or "bounceout" or "bounce" => EasingKind.OutBounce,
            "step" or "instant" => EasingKind.Step,
            _ => fallback,
        };
    }

    public static float Evaluate(EasingKind kind, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return kind switch
        {
            EasingKind.Linear => t,
            EasingKind.InQuad => t * t,
            EasingKind.OutQuad => 1f - ((1f - t) * (1f - t)),
            EasingKind.InOutQuad => t < 0.5f ? 2f * t * t : 1f - (MathF.Pow(-2f * t + 2f, 2f) * 0.5f),
            EasingKind.InCubic => t * t * t,
            EasingKind.OutCubic => 1f - MathF.Pow(1f - t, 3f),
            EasingKind.InOutCubic => t < 0.5f ? 4f * t * t * t : 1f - (MathF.Pow(-2f * t + 2f, 3f) * 0.5f),
            EasingKind.InQuart => t * t * t * t,
            EasingKind.OutQuart => 1f - MathF.Pow(1f - t, 4f),
            EasingKind.InOutQuart => t < 0.5f ? 8f * t * t * t * t : 1f - (MathF.Pow(-2f * t + 2f, 4f) * 0.5f),
            EasingKind.InSine => 1f - MathF.Cos((t * MathF.PI) * 0.5f),
            EasingKind.OutSine => MathF.Sin((t * MathF.PI) * 0.5f),
            EasingKind.InOutSine => -(MathF.Cos(MathF.PI * t) - 1f) * 0.5f,
            EasingKind.InExpo => t <= 0f ? 0f : MathF.Pow(2f, 10f * t - 10f),
            EasingKind.OutExpo => t >= 1f ? 1f : 1f - MathF.Pow(2f, -10f * t),
            EasingKind.InOutExpo => t <= 0f ? 0f : t >= 1f ? 1f :
                t < 0.5f ? MathF.Pow(2f, 20f * t - 10f) * 0.5f : (2f - MathF.Pow(2f, -20f * t + 10f)) * 0.5f,
            EasingKind.InBack => EvalInBack(t),
            EasingKind.OutBack => EvalOutBack(t),
            EasingKind.InOutBack => EvalInOutBack(t),
            EasingKind.OutBounce => EvalOutBounce(t),
            EasingKind.Step => t >= 1f ? 1f : 0f,
            _ => t,
        };
    }

    private static float EvalInBack(float t)
    {
        const float c1 = 1.70158f;
        const float c3 = c1 + 1f;
        return (c3 * t * t * t) - (c1 * t * t);
    }

    private static float EvalOutBack(float t)
    {
        const float c1 = 1.70158f;
        const float c3 = c1 + 1f;
        float u = t - 1f;
        return 1f + (c3 * u * u * u) + (c1 * u * u);
    }

    private static float EvalInOutBack(float t)
    {
        const float c1 = 1.70158f;
        const float c2 = c1 * 1.525f;
        return t < 0.5f
            ? (MathF.Pow(2f * t, 2f) * (((c2 + 1f) * 2f * t) - c2)) * 0.5f
            : ((MathF.Pow(2f * t - 2f, 2f) * (((c2 + 1f) * (t * 2f - 2f)) + c2)) + 2f) * 0.5f;
    }

    private static float EvalOutBounce(float t)
    {
        const float n1 = 7.5625f;
        const float d1 = 2.75f;
        if (t < 1f / d1)
            return n1 * t * t;
        if (t < 2f / d1)
        {
            t -= 1.5f / d1;
            return (n1 * t * t) + 0.75f;
        }
        if (t < 2.5f / d1)
        {
            t -= 2.25f / d1;
            return (n1 * t * t) + 0.9375f;
        }
        t -= 2.625f / d1;
        return (n1 * t * t) + 0.984375f;
    }
}
