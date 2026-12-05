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
/// Per-entity AI runtime state attached to EntityNode when PrefabDefinition.Ai.Enabled
/// or enabled dynamically from Lua.
/// </summary>
public sealed class NpcAgentComponent
{
    public string EntityId { get; }
    public PrefabAiSpec Spec { get; }
    public NpcTraits Traits { get; }
    public NpcMind Mind { get; } = new();
    public SituationEvaluator Situations { get; } = new();

    public float HpRatio { get; set; } = 1f;
    public float DecisionCooldown { get; set; }
    public UtilityActionCandidate? CurrentAction { get; set; }
    public float ActionTimer { get; set; }
    public double NextPerceptionAt { get; set; }

    internal int? NearbyThreats { get; set; }
    internal int? NearbyAllies { get; set; }

    public bool UseBuiltInLocomotion { get; set; } = true;
    public Vector3 Velocity { get; set; }
    public bool IsGrounded { get; set; } = true;
    public float StuckTime { get; set; }

    public NpcAgentComponent(string entityId, PrefabAiSpec spec, NpcTraits? traits = null, double now = 0.0)
    {
        EntityId = entityId;
        Spec = spec;
        Traits = traits ?? NpcTraits.Roll(spec.TraitBiases);
        Mind.LastPerceptionAt = now;
        NextPerceptionAt = now + NpcMind.PhaseFromId(entityId);
    }
}
