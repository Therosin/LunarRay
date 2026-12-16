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

using LunarRay.Core.Entities;
using LunarRay.Core.Persistence;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.Core.Renderer;

namespace LunarRay.Core.AI;

public readonly record struct NpcDialogueSpokenEvent(
    string SpeakerEntityId,
    string SpeakerName,
    string PoolId,
    string LineKey,
    string Tone,
    string Text,
    double At);

/// <summary>
/// DeepWard-style dialogue director: matches stimuli, situation transitions, and idle chatter
/// against YAML dialogue pools, enforces speaker/global cooldowns, avoids recent line repeats,
/// and substitutes {speaker}/{target}/{biome} tokens.
/// </summary>
public sealed class DialogueDirector
{
    private readonly Dictionary<string, double> _globalPoolCooldowns = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Stimulus> _stimulusScratch = new(32);
    private long _lastProcessedStimulusId;

    public event Action<NpcDialogueSpokenEvent>? OnDialogueSpoken;

    public void Tick(
        IReadOnlyList<NpcAgentComponent> agents,
        IReadOnlyDictionary<string, EntityNode> entityLookup,
        WorldContentRegistry registry,
        StimulusBus bus,
        OctreeChunkStreamer? streamer,
        double now,
        Random? rng = null,
        EntityManager? entities = null,
        GameKeyRegistry? gameKeys = null,
        PlayerDataStore? playerData = null,
        Action<FactBag, NpcAgentComponent, EntityNode, string?>? factProjector = null)
    {
        if (agents.Count == 0 || registry.DialoguePools.Count == 0)
            return;

        rng ??= Random.Shared;
        bus.ReadSince(_lastProcessedStimulusId, _stimulusScratch);

        for (int i = 0; i < _stimulusScratch.Count; i++)
        {
            var stimulus = _stimulusScratch[i];
            _lastProcessedStimulusId = Math.Max(_lastProcessedStimulusId, stimulus.Id);

            if (string.Equals(stimulus.Kind, "situation_ended", StringComparison.OrdinalIgnoreCase))
                continue;

            var triggerKeys = BuildTriggerKeys(stimulus);
            if (triggerKeys.Count == 0)
                continue;

            TrySpeakForTriggers(agents, entityLookup, registry, streamer, triggerKeys, stimulus, now, rng, entities, gameKeys, playerData, factProjector);
        }

        // Occasional idle chatter when an agent hasn't spoken recently
        for (int i = 0; i < agents.Count; i++)
        {
            var agent = agents[i];
            if ((now - agent.Mind.LastSpokeAt) < 18.0)
                continue;

            if (!entityLookup.TryGetValue(agent.EntityId, out var self) || !self.IsAlive || !ReferenceEquals(self.Ai, agent))
                continue;

            if (rng.NextDouble() > 0.08)
                continue;

            TrySpeakSingle(agent, self, entityLookup, registry, streamer, ["idle"], null, now, rng, entities, gameKeys, playerData, factProjector);
        }
    }

    public bool TrySpeakForTriggers(
        IReadOnlyList<NpcAgentComponent> agents,
        IReadOnlyDictionary<string, EntityNode> entityLookup,
        WorldContentRegistry registry,
        OctreeChunkStreamer? streamer,
        IReadOnlyList<string> triggerKeys,
        Stimulus? stimulus,
        double now,
        Random? rng = null,
        EntityManager? entities = null,
        GameKeyRegistry? gameKeys = null,
        PlayerDataStore? playerData = null,
        Action<FactBag, NpcAgentComponent, EntityNode, string?>? factProjector = null)
    {
        rng ??= Random.Shared;

        // Prefer the stimulus actor or explicit target if they are an AI agent; otherwise pick any nearby eligible agent.
        if (stimulus?.ActorId is not null)
        {
            for (int i = 0; i < agents.Count; i++)
            {
                if (string.Equals(agents[i].EntityId, stimulus.ActorId, StringComparison.OrdinalIgnoreCase) &&
                    entityLookup.TryGetValue(agents[i].EntityId, out var self) &&
                    self.IsAlive && ReferenceEquals(self.Ai, agents[i]))
                {
                    if (TrySpeakSingle(agents[i], self, entityLookup, registry, streamer, triggerKeys, stimulus, now, rng, entities, gameKeys, playerData, factProjector))
                        return true;
                }
            }
        }

        if (stimulus?.TargetId is not null)
        {
            for (int i = 0; i < agents.Count; i++)
            {
                if (string.Equals(agents[i].EntityId, stimulus.TargetId, StringComparison.OrdinalIgnoreCase) &&
                    entityLookup.TryGetValue(agents[i].EntityId, out var self) &&
                    self.IsAlive && ReferenceEquals(self.Ai, agents[i]))
                {
                    if (TrySpeakSingle(agents[i], self, entityLookup, registry, streamer, triggerKeys, stimulus, now, rng, entities, gameKeys, playerData, factProjector))
                        return true;
                }
            }
        }

        for (int i = 0; i < agents.Count; i++)
        {
            var agent = agents[i];
            if (!entityLookup.TryGetValue(agent.EntityId, out var self) || !self.IsAlive || !ReferenceEquals(self.Ai, agent))
                continue;

            if (stimulus is not null && !PerceptionSystem.IsStimulusRelevant(agent, self, stimulus))
                continue;

            if (TrySpeakSingle(agent, self, entityLookup, registry, streamer, triggerKeys, stimulus, now, rng, entities, gameKeys, playerData, factProjector))
                return true;
        }

        return false;
    }

    private static bool IsPlayerActorId(string? id, PlayerDataStore? playerData)
        => !string.IsNullOrWhiteSpace(id) &&
           (id.StartsWith("player:", StringComparison.OrdinalIgnoreCase) || (playerData is not null && playerData.Has(id)));

    private bool TrySpeakSingle(
        NpcAgentComponent agent,
        EntityNode self,
        IReadOnlyDictionary<string, EntityNode> entityLookup,
        WorldContentRegistry registry,
        OctreeChunkStreamer? streamer,
        IReadOnlyList<string> triggerKeys,
        Stimulus? stimulus,
        double now,
        Random rng,
        EntityManager? entities = null,
        GameKeyRegistry? gameKeys = null,
        PlayerDataStore? playerData = null,
        Action<FactBag, NpcAgentComponent, EntityNode, string?>? factProjector = null)
    {
        if ((now - agent.Mind.LastSpokeAt) < 4.0)
            return false;

        string? focusActorId = IsPlayerActorId(stimulus?.ActorId, playerData)
            ? stimulus!.ActorId!.Trim()
            : (IsPlayerActorId(stimulus?.TargetId, playerData) ? stimulus!.TargetId!.Trim() : null);

        string? focusName = null;
        float focusDist = 0f;
        IReadOnlyCollection<string>? focusTags = null;
        if (stimulus?.EntityId is not null &&
            (focusActorId is null || !string.Equals(stimulus.EntityId, self.EntityId, StringComparison.OrdinalIgnoreCase)) &&
            entityLookup.TryGetValue(stimulus.EntityId, out var targetEntity))
        {
            focusName = targetEntity.DisplayName;
            focusDist = System.Numerics.Vector3.Distance(self.WorldCenter, targetEntity.WorldCenter);
            focusTags = targetEntity.Tags;
        }
        else if (focusActorId is not null)
        {
            focusName = focusActorId;
        }

        var facts = PerceptionSystem.BuildFactBag(agent, self, streamer,
            agent.NearbyThreats, agent.NearbyAllies, focusName, focusDist, focusTags,
            gameKeys, playerData, focusActorId, factProjector);

        var eligible = new List<(DialoguePoolDefinition Pool, List<DialogueLineDefinition> Lines)>();
        foreach (var pool in registry.DialoguePools.Values)
        {
            if (!MatchesAnyTrigger(pool, triggerKeys))
                continue;

            if (!string.Equals(pool.Role, "any", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(pool.Role, agent.Spec.DialogueRole, StringComparison.OrdinalIgnoreCase))
                continue;

            if (_globalPoolCooldowns.TryGetValue(pool.Id, out double globalUntil) && globalUntil > now)
                continue;

            if (agent.Mind.PoolCooldowns.TryGetValue(pool.Id, out double speakerUntil) && speakerUntil > now)
                continue;

            if (!facts.Evaluate(pool.Condition))
                continue;

            var lines = pool.Lines.Where(l => facts.Evaluate(l.Condition)).ToList();
            if (lines.Count > 0)
                eligible.Add((pool, lines));
        }

        if (eligible.Count == 0)
            return false;

        int topPriority = eligible.Max(static p => p.Pool.Priority);
        var band = eligible.Where(p => p.Pool.Priority == topPriority).ToList();
        var (chosenPool, validLines) = PickWeighted(band, static p => p.Pool.Weight, rng);

        var freshLines = validLines.Where(l => !agent.Mind.RecentLineIds.Contains(GetLineIdentity(l))).ToList();
        var chosenLine = PickWeighted(freshLines.Count > 0 ? freshLines : validLines, static l => l.Weight, rng);
        if (chosenLine is null)
            return false;

        string resolvedText = SubstituteTokens(chosenLine.Text, self.DisplayName, focusName, facts.GetString("world.biome", "unknown"));

        agent.Mind.LastSpokeAt = now;
        agent.Mind.PoolCooldowns[chosenPool.Id] = now + chosenPool.SpeakerCooldown;
        _globalPoolCooldowns[chosenPool.Id] = now + chosenPool.Cooldown;
        agent.Mind.RecordRecentLine(GetLineIdentity(chosenLine));

        var evt = new NpcDialogueSpokenEvent(
            self.EntityId,
            self.DisplayName,
            chosenPool.Id,
            chosenLine.Key,
            chosenLine.Tone,
            resolvedText,
            now);

        OnDialogueSpoken?.Invoke(evt);
        if (entities is not null && self.PrefabScript is not null && self.PrefabScript.HasEvent("on_npc_speak"))
        {
            var speakCtx = new EntityScriptContext(
                "on_npc_speak",
                entities.GetHandle(self),
                self.StateTable,
                text: evt.Text,
                tone: evt.Tone,
                poolId: evt.PoolId);
            self.PrefabScript.TryInvoke("on_npc_speak", speakCtx);
        }
        return true;
    }

    private static string GetLineIdentity(DialogueLineDefinition line)
        => string.IsNullOrWhiteSpace(line.Key) ? line.Text : line.Key;

    private static List<string> BuildTriggerKeys(Stimulus s)
    {
        var keys = new List<string>(4);
        if (string.Equals(s.Kind, "situation_entered", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(s.SituationId))
                keys.Add($"situation:{s.SituationId}");
            return keys;
        }

        keys.Add($"stimulus:{s.Kind}");
        for (int i = 0; i < s.Tags.Count; i++)
            keys.Add($"stimulus:tag:{s.Tags[i]}");
        return keys;
    }

    private static bool MatchesAnyTrigger(DialoguePoolDefinition pool, IReadOnlyList<string> triggerKeys)
    {
        for (int i = 0; i < pool.Triggers.Count; i++)
        {
            for (int j = 0; j < triggerKeys.Count; j++)
            {
                if (string.Equals(pool.Triggers[i], triggerKeys[j], StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    private static T? PickWeighted<T>(IReadOnlyList<T> items, Func<T, float> weightSelector, Random rng)
    {
        if (items.Count == 0)
            return default;

        float total = 0f;
        for (int i = 0; i < items.Count; i++)
            total += MathF.Max(0.01f, weightSelector(items[i]));

        float roll = (float)rng.NextDouble() * total;
        for (int i = 0; i < items.Count; i++)
        {
            roll -= MathF.Max(0.01f, weightSelector(items[i]));
            if (roll <= 0f)
                return items[i];
        }
        return items[^1];
    }

    private static string SubstituteTokens(string template, string speakerName, string? targetName, string biomeName)
    {
        return template
            .Replace("{speaker}", speakerName, StringComparison.OrdinalIgnoreCase)
            .Replace("{target}", string.IsNullOrWhiteSpace(targetName) ? "that" : targetName, StringComparison.OrdinalIgnoreCase)
            .Replace("{biome}", biomeName, StringComparison.OrdinalIgnoreCase);
    }
}
