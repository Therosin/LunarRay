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

namespace LunarRay.Core.AI;

/// <summary>
/// Evaluates YAML-authored situations against an NPC's FactBag with enter/exit
/// hysteresis and cooldowns to prevent rapid state thrashing.
/// </summary>
public sealed class SituationEvaluator
{
    private readonly Dictionary<string, double> _enterCandidates = new(StringComparer.OrdinalIgnoreCase);

    public event Action<string, SituationDefinition>? OnSituationEntered;

    public void Evaluate(
        IReadOnlyDictionary<string, SituationDefinition> catalog,
        NpcMind mind,
        FactBag facts,
        StimulusBus bus,
        string actorId,
        Vector3 worldPos,
        double now,
        float dt,
        ref float decisionCooldown)
    {
        foreach (var situation in catalog.Values)
        {
            bool hasActive = mind.Situations.TryGetValue(situation.Id, out var active);
            bool holds = facts.Evaluate(situation.When);
            bool exits = situation.Exit is not null ? facts.Evaluate(situation.Exit) : !holds;

            if (!hasActive)
            {
                if (!holds)
                {
                    _enterCandidates.Remove(situation.Id);
                    continue;
                }

                if (mind.SituationCooldowns.TryGetValue(situation.Id, out double cooldownUntil) && now < cooldownUntil)
                {
                    _enterCandidates.Remove(situation.Id);
                    continue;
                }

                if (!_enterCandidates.TryGetValue(situation.Id, out double since))
                {
                    _enterCandidates[situation.Id] = now;
                    if (situation.MinDuration > 0f)
                        continue;
                }
                else if ((now - since) < situation.MinDuration)
                {
                    continue;
                }

                _enterCandidates.Remove(situation.Id);
                mind.Situations[situation.Id] = new ActiveSituationEntry { EnteredAt = now };
                NpcEmotion.ApplyDelta(mind.Emotion, situation.Appraisal?.Enter);
                NpcEmotion.RecordPeaks(mind);
                if (decisionCooldown > 0.35f)
                    decisionCooldown = 0.35f;

                bus.Emit(
                    now,
                    kind: "situation_entered",
                    tags: ["situation"],
                    worldPos: worldPos,
                    radius: 14f,
                    loud: false,
                    intensity: Math.Clamp(situation.Priority / 100f, 0.1f, 1f),
                    actorId: actorId,
                    situationId: situation.Id);

                OnSituationEntered?.Invoke(actorId, situation);
                continue;
            }

            if (exits)
            {
                if (!active!.ExitCandidateAt.HasValue)
                    active.ExitCandidateAt = now;

                if ((now - active.ExitCandidateAt.Value) < situation.MinDuration)
                    continue;

                mind.Situations.Remove(situation.Id);
                mind.SituationCooldowns[situation.Id] = now + situation.Cooldown;
                if (decisionCooldown > 0.35f)
                    decisionCooldown = 0.35f;

                bus.Emit(
                    now,
                    kind: "situation_ended",
                    tags: ["situation"],
                    worldPos: worldPos,
                    radius: 12f,
                    loud: false,
                    intensity: Math.Clamp(situation.Priority / 100f, 0.1f, 1f),
                    actorId: actorId,
                    situationId: situation.Id);
                continue;
            }

            active!.ExitCandidateAt = null;
            if (situation.Appraisal?.Tick is not null)
            {
                NpcEmotion.ApplyDelta(mind.Emotion, situation.Appraisal.Tick, dt);
                NpcEmotion.RecordPeaks(mind);
            }
        }
    }
}
