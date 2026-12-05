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
using LunarRay.Core.Entities;
using LunarRay.Core.World.Content;

namespace LunarRay.Core.AI;

public enum NpcTaskKind
{
    Idle = 0,
    Wander = 1,
    ApproachEntity = 2,
    InteractEntity = 3,
    InvestigateStimulus = 4,
    FleeDanger = 5,
    Socialize = 6,
}

public sealed class UtilityActionCandidate
{
    public NpcTaskKind Task { get; init; }
    public string Label { get; init; } = string.Empty;
    public float Score { get; set; }
    public string? TargetEntityId { get; init; }
    public Vector3? TargetCoord { get; init; }
    public float DurationSec { get; init; } = 3f;
    public IReadOnlyList<string> ReasonTags { get; init; } = Array.Empty<string>();
}

/// <summary>
/// DeepWard-style Utility AI evaluator: scores nearby entity affordances and
/// contextual tasks against NpcTraits, EmotionState, and active Situations,
/// then selects via temperature-scaled softmax.
/// </summary>
public static class UtilityScorer
{
    public static UtilityActionCandidate Evaluate(
        NpcAgentComponent agent,
        EntityNode self,
        EntityManager entities,
        WorldContentRegistry registry,
        Random? rng = null,
        IReadOnlyList<UtilityActionCandidate>? extraCandidates = null)
    {
        rng ??= Random.Shared;
        var traits = agent.Traits;
        var emo = agent.Mind.Emotion;
        var pos = self.WorldCenter;

        var candidates = new List<UtilityActionCandidate>(12);

        // 1. Always-available baseline tasks
        float idleScore = 18f + (traits.Patience * 0.20f) - (emo.Boredom * 24f) - (emo.Stress * 20f);
        candidates.Add(new UtilityActionCandidate
        {
            Task = NpcTaskKind.Idle,
            Label = "Idle",
            Score = MathF.Max(1f, idleScore),
            DurationSec = 1.8f,
        });

        float wanderAngle = (float)(rng.NextDouble() * Math.PI * 2.0);
        float wanderDist = 5f + (float)(rng.NextDouble() * 8.0);
        var wanderTarget = new Vector3(
            pos.X + (MathF.Cos(wanderAngle) * wanderDist),
            pos.Y,
            pos.Z + (MathF.Sin(wanderAngle) * wanderDist));

        float wanderScore = 24f + (traits.Curiosity * 0.28f) + (emo.Boredom * 26f) - (emo.Stress * 10f);
        candidates.Add(new UtilityActionCandidate
        {
            Task = NpcTaskKind.Wander,
            Label = "Wander",
            Score = MathF.Max(2f, wanderScore),
            TargetCoord = wanderTarget,
            DurationSec = 3.5f,
            ReasonTags = ["curiosity"],
        });

        // 2. Score recent high-salience episodic stimulus locations
        for (int i = agent.Mind.Memories.Count - 1; i >= 0; i--)
        {
            var mem = agent.Mind.Memories[i];
            if (!mem.Position.HasValue)
                continue;

            bool isThreat = mem.Tags.Any(static t => t.Equals("threat", StringComparison.OrdinalIgnoreCase) || t.Equals("danger", StringComparison.OrdinalIgnoreCase));
            if (isThreat)
            {
                Vector3 away = pos - mem.Position.Value;
                away.Y = 0f;
                if (away.LengthSquared() < 0.1f)
                    away = new Vector3(MathF.Cos(wanderAngle), 0f, MathF.Sin(wanderAngle));
                away = Vector3.Normalize(away);

                float fleeScore = 16f + (emo.Stress * 58f) + ((100 - traits.Courage) * 0.42f) + ((1f - agent.HpRatio) * 35f);
                candidates.Add(new UtilityActionCandidate
                {
                    Task = NpcTaskKind.FleeDanger,
                    Label = "Flee Danger",
                    Score = fleeScore,
                    TargetCoord = pos + (away * 12f),
                    TargetEntityId = mem.EntityId,
                    DurationSec = 3.2f,
                    ReasonTags = ["threat"],
                });
                break;
            }
            else if (mem.Salience >= 0.4f)
            {
                float invScore = 20f + (traits.Curiosity * 0.35f) + (mem.Salience * 24f) - (emo.Stress * 15f);
                candidates.Add(new UtilityActionCandidate
                {
                    Task = NpcTaskKind.InvestigateStimulus,
                    Label = $"Investigate {mem.Kind}",
                    Score = invScore,
                    TargetCoord = mem.Position.Value,
                    TargetEntityId = mem.EntityId,
                    DurationSec = 3.5f,
                    ReasonTags = ["curiosity"],
                });
                break;
            }
        }

        // 3. Score only perceived entities from NpcMind.Entities (no perception bypass)
        float maxRangeSq = agent.Spec.SightRadius * agent.Spec.SightRadius * 1.44f;
        foreach (var mem in agent.Mind.Entities.Values)
        {
            if (!mem.IsAlive || !entities.TryGet(mem.EntityId, out var other) || !other.IsAlive || ReferenceEquals(other, self))
                continue;

            float distSq = Vector3.DistanceSquared(pos, other.WorldCenter);
            if (distSq > maxRangeSq)
                continue;

            var aff = other.CustomAffordances ?? (registry.TryGetPrefab(other.PrefabId, out var prefab) ? prefab.Affordances : null);
            if (aff is null)
                continue;

            float dist = MathF.Sqrt(distSq);
            float distPenalty = dist * 0.65f;

            float score = 14f
                + (aff.Reward * traits.Greed * 0.55f)
                + (aff.Curiosity * traits.Curiosity * 0.50f)
                + (aff.Novelty * traits.Curiosity * 0.35f)
                + (aff.Gathering * traits.Industrious * 0.50f)
                + (aff.Comfort * (1f - agent.HpRatio) * 45f)
                + (aff.Interaction * 22f)
                + (aff.Social * traits.Teamwork * 0.42f)
                - (aff.Danger * (100 - traits.Courage) * 0.48f)
                - distPenalty;

            if (score <= 5f)
                continue;

            bool inInteractRange = dist <= 2.4f;
            var task = aff.Social >= 0.5f
                ? NpcTaskKind.Socialize
                : (inInteractRange ? NpcTaskKind.InteractEntity : NpcTaskKind.ApproachEntity);

            candidates.Add(new UtilityActionCandidate
            {
                Task = task,
                Label = $"{task}: {other.DisplayName}",
                Score = score,
                TargetEntityId = other.EntityId,
                TargetCoord = other.WorldCenter,
                DurationSec = inInteractRange ? 2.0f : 4.0f,
            });
        }

        // 4. Include any script-supplied candidates (e.g. from Lua on_ai_candidates)
        if (extraCandidates is { Count: > 0 })
        {
            for (int i = 0; i < extraCandidates.Count; i++)
                candidates.Add(extraCandidates[i]);
        }

        return SampleSoftmax(candidates, agent.Spec.SoftmaxTemperature, rng);
    }

    public static UtilityActionCandidate SampleSoftmax(
        IReadOnlyList<UtilityActionCandidate> candidates,
        float temperature = 13f,
        Random? rng = null)
    {
        if (candidates.Count == 1)
            return candidates[0];

        rng ??= Random.Shared;
        var topPool = candidates
            .OrderByDescending(static c => c.Score)
            .Take(Math.Min(4, candidates.Count))
            .ToArray();

        float maxScore = topPool[0].Score;
        float temp = MathF.Max(1f, temperature);

        Span<float> weights = stackalloc float[topPool.Length];
        float total = 0f;
        for (int i = 0; i < topPool.Length; i++)
        {
            float w = MathF.Exp((topPool[i].Score - maxScore) / temp);
            weights[i] = w;
            total += w;
        }

        float roll = (float)rng.NextDouble() * total;
        for (int i = 0; i < topPool.Length; i++)
        {
            roll -= weights[i];
            if (roll <= 0f)
                return topPool[i];
        }

        return topPool[0];
    }
}
