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

namespace LunarRay.Core.AI;

/// <summary>
/// Emotion appraisal, baseline computation, and exponential decay modeled on DeepWard's emotion engine.
/// </summary>
public static class NpcEmotion
{
    public static EmotionState ComputeBaseline(float hpRatio)
    {
        float clamped = Math.Clamp(hpRatio, 0f, 1f);
        return new EmotionState
        {
            Stress = (1f - clamped) * 0.45f,
            Excitement = 0f,
            Frustration = 0f,
            Boredom = 0f,
        };
    }

    public static void ApplyDelta(EmotionState emotion, float stress = 0f, float excitement = 0f, float frustration = 0f, float boredom = 0f)
    {
        emotion.Stress = Math.Clamp(emotion.Stress + stress, 0f, 1f);
        emotion.Excitement = Math.Clamp(emotion.Excitement + excitement, 0f, 1f);
        emotion.Frustration = Math.Clamp(emotion.Frustration + frustration, 0f, 1f);
        emotion.Boredom = Math.Clamp(emotion.Boredom + boredom, 0f, 1f);
    }

    public static void ApplyDelta(EmotionState emotion, EmotionDeltaSpec? delta, float scale = 1f)
    {
        if (delta is null)
            return;
        ApplyDelta(
            emotion,
            delta.Stress * scale,
            delta.Excitement * scale,
            delta.Frustration * scale,
            delta.Boredom * scale);
    }

    public static void Decay(EmotionState emotion, EmotionState baseline, float dt)
    {
        if (dt <= 0f)
            return;

        emotion.Stress = Math.Clamp(DecayToward(emotion.Stress, baseline.Stress, dt, 20f), 0f, 1f);
        emotion.Excitement = Math.Clamp(DecayToward(emotion.Excitement, baseline.Excitement, dt, 15f), 0f, 1f);
        emotion.Frustration = Math.Clamp(DecayToward(emotion.Frustration, baseline.Frustration, dt, 20f), 0f, 1f);
        emotion.Boredom = Math.Clamp(DecayToward(emotion.Boredom, baseline.Boredom, dt, 60f) + (dt * 0.012f), 0f, 1f);
    }

    public static void AppraiseStimulus(NpcTraits traits, EmotionState emotion, Stimulus stimulus)
    {
        float intensity = Math.Clamp(stimulus.Intensity, 0f, 1f);
        bool Has(string tag) => stimulus.Tags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase));

        float threat = Has("threat") || Has("danger") ? intensity : 0f;
        float novelty = Has("novelty") ? intensity : 0f;
        float reward = Has("reward") ? intensity : 0f;
        float loss = Has("loss") ? intensity : 0f;
        float blockage = Has("blockage") ? intensity : 0f;
        float relief = Has("relief") ? intensity : 0f;
        float social = Has("social") ? intensity : 0f;
        float discovery = Has("discovery") || Has("secret") ? intensity : 0f;

        ApplyDelta(
            emotion,
            stress: (threat * (1f - (traits.Courage / 100f)) * 0.35f) + (loss * 0.25f) - (relief * 0.15f),
            excitement: (threat * (traits.Courage / 100f) * 0.18f)
                      + (novelty * (traits.Curiosity / 100f) * 0.25f)
                      + (discovery * (traits.Curiosity / 100f) * 0.15f),
            frustration: blockage * (1f - (traits.Patience / 100f)) * 0.35f,
            boredom: -((novelty * 0.18f) + (reward * 0.08f) + (social * 0.05f)));
    }

    public static void RecordPeaks(NpcMind mind)
    {
        mind.EmotionPeaks.Stress = MathF.Max(mind.EmotionPeaks.Stress, mind.Emotion.Stress);
        mind.EmotionPeaks.Excitement = MathF.Max(mind.EmotionPeaks.Excitement, mind.Emotion.Excitement);
        mind.EmotionPeaks.Frustration = MathF.Max(mind.EmotionPeaks.Frustration, mind.Emotion.Frustration);
        mind.EmotionPeaks.Boredom = MathF.Max(mind.EmotionPeaks.Boredom, mind.Emotion.Boredom);
    }

    private static float DecayToward(float value, float target, float dt, float halfLife)
    {
        float factor = 1f - MathF.Exp(-dt / halfLife);
        return value + ((target - value) * factor);
    }
}
