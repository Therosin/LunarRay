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
/// Six-axis procedural personality profile (0-100) driving emotion appraisal,
/// utility scoring, and dialogue tone.
/// </summary>
public sealed class NpcTraits
{
    public int Greed { get; set; } = 50;
    public int Curiosity { get; set; } = 50;
    public int Industrious { get; set; } = 50;
    public int Courage { get; set; } = 50;
    public int Patience { get; set; } = 50;
    public int Teamwork { get; set; } = 50;

    public static NpcTraits Roll(NpcTraitBiases? biases = null, Random? rng = null)
    {
        rng ??= Random.Shared;
        int Bell(float spread) => (int)MathF.Round((float)(rng.NextDouble() + rng.NextDouble() - 1.0) * spread);

        return new NpcTraits
        {
            Greed = Math.Clamp(48 + (biases?.Greed ?? 0) + Bell(28f), 8, 98),
            Curiosity = Math.Clamp(48 + (biases?.Curiosity ?? 0) + Bell(28f), 8, 98),
            Industrious = Math.Clamp(46 + (biases?.Industrious ?? 0) + Bell(28f), 8, 98),
            Courage = Math.Clamp(50 + (biases?.Courage ?? 0) + Bell(26f), 10, 98),
            Patience = Math.Clamp(52 + (biases?.Patience ?? 0) + Bell(30f), 8, 98),
            Teamwork = Math.Clamp(54 + (biases?.Teamwork ?? 0) + Bell(28f), 10, 98),
        };
    }

    public IReadOnlyList<string> DeriveLabels()
    {
        var candidates = new (string Label, int Strength)[]
        {
            ("Loot Goblin", Greed >= 72 ? Greed : 0),
            ("Ascetic", Greed <= 24 ? 100 - Greed : 0),
            ("Curiosity-Driven", Curiosity >= 72 ? Curiosity : 0),
            ("Tunnel-Visioned", Curiosity <= 24 ? 100 - Curiosity : 0),
            ("Industrious", Industrious >= 72 ? Industrious : 0),
            ("Reckless", Courage >= 76 && Patience <= 44 ? Courage + 12 : 0),
            ("Stalwart", Courage >= 74 && Patience > 44 ? Courage : 0),
            ("Skittish", Courage <= 28 ? 100 - Courage : 0),
            ("Impatient", Patience <= 28 ? 100 - Patience : 0),
            ("Methodical", Patience >= 74 ? Patience : 0),
            ("Team Anchor", Teamwork >= 74 ? Teamwork : 0),
            ("Lone Wolf", Teamwork <= 30 ? 100 - Teamwork : 0),
        };

        var picked = candidates
            .Where(static c => c.Strength > 0)
            .OrderByDescending(static c => c.Strength)
            .Take(2)
            .Select(static c => c.Label)
            .ToList();

        if (picked.Count == 0)
            picked.Add("Measured");

        return picked;
    }

    public NpcTraits Clone() => new()
    {
        Greed = Greed,
        Curiosity = Curiosity,
        Industrious = Industrious,
        Courage = Courage,
        Patience = Patience,
        Teamwork = Teamwork,
    };
}

public sealed class NpcTraitBiases
{
    public int Greed { get; init; }
    public int Curiosity { get; init; }
    public int Industrious { get; init; }
    public int Courage { get; init; }
    public int Patience { get; init; }
    public int Teamwork { get; init; }
}

/// <summary>
/// Semantic affordance vector advertised by world entities for Utility AI scoring.
/// Values are typically in [0, 1].
/// </summary>
public sealed class EntityAffordances
{
    public float Curiosity { get; set; }
    public float Novelty { get; set; }
    public float Reward { get; set; }
    public float Gathering { get; set; }
    public float Comfort { get; set; }
    public float Danger { get; set; }
    public float Interaction { get; set; }
    public float Social { get; set; }

    public EntityAffordances Clone() => new()
    {
        Curiosity = Curiosity,
        Novelty = Novelty,
        Reward = Reward,
        Gathering = Gathering,
        Comfort = Comfort,
        Danger = Danger,
        Interaction = Interaction,
        Social = Social,
    };
}

public sealed class PrefabAiSpec
{
    public bool Enabled { get; init; }
    public string Role { get; init; } = "scout";
    public string DialogueRole { get; init; } = "any";
    public string? SocialId { get; init; }
    public float SightRadius { get; init; } = 18f;
    public float HearingRadius { get; init; } = 28f;
    public float MoveSpeed { get; init; } = 3.6f;
    public float DecisionCooldown { get; init; } = 1.6f;
    public float SoftmaxTemperature { get; init; } = 13f;
    public bool Conspicuous { get; init; }
    public NpcTraitBiases? TraitBiases { get; init; }
}

public sealed class EmotionDeltaSpec
{
    public float Stress { get; init; }
    public float Excitement { get; init; }
    public float Frustration { get; init; }
    public float Boredom { get; init; }
}

public sealed class SituationAppraisalSpec
{
    public EmotionDeltaSpec? Enter { get; init; }
    public EmotionDeltaSpec? Tick { get; init; }
}

public sealed class AiConditionSpec
{
    public List<AiConditionSpec>? All { get; init; }
    public List<AiConditionSpec>? Any { get; init; }
    public AiConditionSpec? Not { get; init; }
    public string? Fact { get; init; }
    public string? Op { get; init; }
    public object? Value { get; init; }
    public string? Tag { get; init; }
}

public sealed class SituationDefinition
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public int Priority { get; init; } = 30;
    public float MinDuration { get; init; } = 0.5f;
    public float Cooldown { get; init; } = 12f;
    public AiConditionSpec? When { get; init; }
    public AiConditionSpec? Exit { get; init; }
    public SituationAppraisalSpec? Appraisal { get; init; }
}

public sealed class SituationCatalogFile
{
    public List<SituationDefinition> Situations { get; init; } = [];
}

public sealed class DialogueLineDefinition
{
    public string Key { get; init; } = string.Empty;
    public string Text { get; init; } = string.Empty;
    public float Weight { get; init; } = 1f;
    public string Tone { get; init; } = "neutral";
    public AiConditionSpec? Condition { get; init; }
}

public sealed class DialoguePoolDefinition
{
    public string Id { get; init; } = string.Empty;
    public List<string> Triggers { get; init; } = [];
    public string Role { get; init; } = "any";
    public int Priority { get; init; } = 30;
    public float Weight { get; init; } = 1f;
    public float Cooldown { get; init; } = 10f;
    public float SpeakerCooldown { get; init; } = 6f;
    public AiConditionSpec? Condition { get; init; }
    public List<DialogueLineDefinition> Lines { get; init; } = [];
}

public sealed class DialogueCatalogFile
{
    public List<DialoguePoolDefinition> Pools { get; init; } = [];
}
