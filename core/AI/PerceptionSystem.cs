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
using LunarRay.Core.IO;
using LunarRay.Core.Persistence;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.Core.Renderer;

namespace LunarRay.Core.AI;

/// <summary>
/// Throttled (0.5s staggered) sensory perception pass for an NPC entity.
/// Scans nearby entities via EntityManager's 3D spatial grid, consumes relevant stimuli,
/// updates NpcMind &amp; EmotionState, and evaluates Situations.
/// </summary>
public static class PerceptionSystem
{
    public const float PerceptionIntervalSec = 0.5f;

    [ThreadStatic]
    private static List<Stimulus>? _stimulusScratch;

    [ThreadStatic]
    private static List<EntityNode>? _nearbyScratch;

    public static void Perceive(
        NpcAgentComponent agent,
        EntityNode self,
        EntityManager entities,
        WorldContentRegistry registry,
        StimulusBus bus,
        OctreeChunkStreamer? streamer,
        double now,
        GameKeyRegistry? gameKeys = null,
        PlayerDataStore? playerData = null,
        Action<FactBag, NpcAgentComponent, EntityNode, string?>? factProjector = null)
    {
        float dt = (float)Math.Max(0.0, now - agent.Mind.LastPerceptionAt);
        agent.Mind.LastPerceptionAt = now;

        Vector3 pos = self.WorldCenter;
        float sightSq = agent.Spec.SightRadius * agent.Spec.SightRadius;

        // 1. Scan nearby entities via spatial grid
        var nearby = _nearbyScratch ??= new List<EntityNode>(24);
        nearby.Clear();
        float queryRadius = MathF.Max(agent.Spec.SightRadius, agent.Spec.HearingRadius);
        entities.QuerySphere(pos, queryRadius, nearby);

        int nearbyThreats = 0;
        int nearbyAllies = 0;

        for (int i = 0; i < nearby.Count; i++)
        {
            var other = nearby[i];
            if (!other.IsAlive || ReferenceEquals(other, self))
                continue;

            float distSq = Vector3.DistanceSquared(pos, other.WorldCenter);
            if (distSq > sightSq)
                continue;

            registry.TryGetPrefab(other.PrefabId, out var prefab);
            var aff = other.CustomAffordances ?? prefab?.Affordances;
            bool conspicuous = prefab?.Ai?.Conspicuous ?? false;
            if (!conspicuous && streamer is not null && !HasLineOfSight(pos, other.WorldCenter, streamer))
                continue;

            agent.Mind.NoteEntity(other.EntityId, other.PrefabId, other.WorldCenter, other.IsAlive, now);

            if (other.Ai is not null || other.HasTag("npc") || other.HasTag("player"))
            {
                agent.Mind.NoteAcquaintance(other.EntityId, other.DisplayName, now);
                if (other.HasTag("hostile") || (aff?.Danger ?? 0f) >= 0.5f)
                    nearbyThreats++;
                else
                    nearbyAllies++;
            }
            else if ((aff?.Danger ?? 0f) >= 0.6f)
            {
                nearbyThreats++;
            }
        }

        agent.NearbyThreats = nearbyThreats;
        agent.NearbyAllies = nearbyAllies;

        // 2. Consume relevant stimuli from StimulusBus
        var stimuli = _stimulusScratch ??= new List<Stimulus>(16);
        bus.ReadSince(agent.Mind.LastConsumedStimulusId, stimuli);

        for (int i = 0; i < stimuli.Count; i++)
        {
            var s = stimuli[i];
            agent.Mind.LastConsumedStimulusId = Math.Max(agent.Mind.LastConsumedStimulusId, s.Id);

            if (!IsStimulusRelevant(agent, self, s))
                continue;

            NpcEmotion.AppraiseStimulus(agent.Traits, agent.Mind.Emotion, s);

            if (!string.Equals(s.Kind, "situation_entered", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(s.Kind, "situation_ended", StringComparison.OrdinalIgnoreCase))
            {
                bool important = s.Intensity >= 0.35f || s.Tags.Any(static t =>
                    t.Equals("threat", StringComparison.OrdinalIgnoreCase) ||
                    t.Equals("danger", StringComparison.OrdinalIgnoreCase) ||
                    t.Equals("reward", StringComparison.OrdinalIgnoreCase) ||
                    t.Equals("discovery", StringComparison.OrdinalIgnoreCase) ||
                    t.Equals("secret", StringComparison.OrdinalIgnoreCase) ||
                    t.Equals("loss", StringComparison.OrdinalIgnoreCase));

                if (important)
                {
                    agent.Mind.AddMemory(new EpisodicMemoryEntry
                    {
                        At = s.At,
                        Kind = s.Kind,
                        Salience = s.Intensity,
                        EntityId = s.EntityId,
                        Position = s.WorldPos,
                        Tags = [.. s.Tags],
                    });
                }
            }
        }

        // 3. Build FactBag & evaluate Situations (ambient perception projects world-global keys only, never per-player state)
        var facts = BuildFactBag(agent, self, streamer, nearbyThreats, nearbyAllies,
            gameKeys: gameKeys, playerData: playerData, focusActorId: null, factProjector: factProjector);
        float cooldown = agent.DecisionCooldown;
        agent.Situations.Evaluate(
            registry.Situations,
            agent.Mind,
            facts,
            bus,
            self.EntityId,
            pos,
            now,
            dt,
            ref cooldown);
        agent.DecisionCooldown = cooldown;

        // 4. Decay emotions toward HP baseline
        NpcEmotion.Decay(agent.Mind.Emotion, NpcEmotion.ComputeBaseline(agent.HpRatio), dt);
        NpcEmotion.RecordPeaks(agent.Mind);
        agent.Mind.Prune();
    }

    public static string ResolveSocialId(NpcAgentComponent? agent, EntityNode self)
    {
        if (!string.IsNullOrWhiteSpace(agent?.Spec.SocialId))
            return agent.Spec.SocialId.Trim();

        foreach (var tag in self.Tags)
        {
            if (tag.StartsWith("npc:", StringComparison.OrdinalIgnoreCase) ||
                tag.StartsWith("faction:", StringComparison.OrdinalIgnoreCase))
            {
                return tag;
            }
        }

        return self.EntityId;
    }

    public static string? ResolveFactionTag(EntityNode self)
    {
        foreach (var tag in self.Tags)
        {
            if (tag.StartsWith("faction:", StringComparison.OrdinalIgnoreCase))
                return tag;
        }
        return null;
    }

    public static string ClassifyRelationshipTier(double value) => value switch
    {
        <= -7.0 => "hatred",
        <= -4.0 => "strong_dislike",
        < 0.0 => "distrust",
        < 1e-6 => "neutral",
        < 4.0 => "acquaintance",
        < 7.0 => "friendly",
        < 9.0 => "trusted_ally",
        < 10.0 => "close_companion",
        _ => "deep_bond",
    };

    private static double LookupNumericEntry(IOValue section, string key)
    {
        if (section.Kind != IOValueKind.Table || section.TableEntries is null || string.IsNullOrWhiteSpace(key))
            return 0.0;

        foreach (var kv in section.TableEntries)
        {
            if (kv.Key.Kind == IOValueKind.String &&
                string.Equals(kv.Key.StringKey, key, StringComparison.OrdinalIgnoreCase) &&
                kv.Value.Kind == IOValueKind.Number &&
                double.IsFinite(kv.Value.NumberValue))
            {
                return kv.Value.NumberValue;
            }
        }
        return 0.0;
    }

    public static void ProjectNarrativeFacts(
        FactBag bag,
        NpcAgentComponent agent,
        EntityNode self,
        GameKeyRegistry? gameKeys,
        PlayerDataStore? playerData,
        string? focusActorId)
    {
        string socialId = ResolveSocialId(agent, self);
        bag.Set("self.socialId", socialId);

        if (gameKeys is not null)
        {
            foreach (var key in gameKeys.List())
            {
                bag.Set($"world.key.{key.Name}.state", key.State.ToString().ToLowerInvariant());
                if (key.TryGetValue(out var val))
                {
                    if (val is bool b)
                    {
                        bag.Set($"world.key.{key.Name}", b);
                        if (b) bag.AddTag($"world_key:{key.Name}");
                    }
                    else if (val is double or float or int or long or string)
                    {
                        bag.Set($"world.key.{key.Name}", val);
                    }
                }
            }
        }

        if (playerData is not null && !string.IsNullOrWhiteSpace(focusActorId))
        {
            string actor = focusActorId.Trim();
            bag.Set("focus.actorId", actor);

            var rels = playerData.GetSection(actor, "relationships");
            double relVal = LookupNumericEntry(rels, socialId);
            string tier = ClassifyRelationshipTier(relVal);
            bag.Set("social.relationship", relVal);
            bag.Set("social.relationshipTier", tier);
            bag.AddTag($"relationship_tier:{tier}");

            string? factionTag = ResolveFactionTag(self);
            if (factionTag is not null)
                bag.Set("social.factionRelationship", LookupNumericEntry(rels, factionTag));

            var lore = playerData.GetSection(actor, "lore_keys");
            if (lore.Kind == IOValueKind.Table && lore.TableEntries is not null)
            {
                foreach (var kv in lore.TableEntries)
                {
                    if (kv.Key.Kind == IOValueKind.String && kv.Value.Kind == IOValueKind.Boolean)
                    {
                        bag.Set($"player.lore.{kv.Key.StringKey}", kv.Value.BoolValue);
                        if (kv.Value.BoolValue)
                            bag.AddTag($"player_lore:{kv.Key.StringKey}");
                    }
                }
            }

            var events = playerData.GetSection(actor, "world_events");
            if (events.Kind == IOValueKind.Table && events.TableEntries is not null)
            {
                foreach (var kv in events.TableEntries)
                {
                    if (kv.Key.Kind == IOValueKind.String && kv.Value.Kind == IOValueKind.Number)
                    {
                        bag.Set($"player.event.{kv.Key.StringKey}", kv.Value.NumberValue);
                        if (kv.Value.NumberValue > 0)
                            bag.AddTag($"player_event:{kv.Key.StringKey}");
                    }
                }
            }
        }
    }

    public static FactBag BuildFactBag(
        NpcAgentComponent agent,
        EntityNode self,
        OctreeChunkStreamer? streamer,
        int? nearbyThreats = 0,
        int? nearbyAllies = 0,
        string? focusName = null,
        float focusDistance = 0f,
        IReadOnlyCollection<string>? focusTags = null,
        GameKeyRegistry? gameKeys = null,
        PlayerDataStore? playerData = null,
        string? focusActorId = null,
        Action<FactBag, NpcAgentComponent, EntityNode, string?>? factProjector = null)
    {
        var bag = new FactBag();
        bag.Set("self.hpRatio", agent.HpRatio);
        bag.Set("self.stress", agent.Mind.Emotion.Stress);
        bag.Set("self.excitement", agent.Mind.Emotion.Excitement);
        bag.Set("self.frustration", agent.Mind.Emotion.Frustration);
        bag.Set("self.boredom", agent.Mind.Emotion.Boredom);
        bag.Set("self.courage", agent.Traits.Courage);
        bag.Set("self.curiosity", agent.Traits.Curiosity);
        bag.Set("self.greed", agent.Traits.Greed);
        bag.Set("self.patience", agent.Traits.Patience);
        bag.Set("self.teamwork", agent.Traits.Teamwork);
        bag.Set("self.role", agent.Spec.Role);
        if (nearbyThreats.HasValue)
            bag.Set("social.nearbyThreats", nearbyThreats.Value);
        if (nearbyAllies.HasValue)
            bag.Set("social.nearbyAllies", nearbyAllies.Value);

        foreach (var sitId in agent.Mind.Situations.Keys)
            bag.AddTag($"situation:{sitId}");

        foreach (var tag in self.Tags)
            bag.AddTag(tag);

        if (streamer is not null)
        {
            var pos = self.WorldCenter;
            string biome = streamer.BiomeProvider.GetBiomeAt(pos.X, pos.Z);
            float surfaceH = streamer.SampleTerrainHeightAt(pos.X, pos.Z);
            bool inCave = pos.Y < surfaceH - 1.5f;
            var fluid = OctreeCollider.SampleFluid(
                streamer,
                self.Position,
                Math.Clamp(self.LocalSize.Y, 0.8f, 3.5f),
                MathF.Min(self.LocalSize.Y * 0.85f, 1.4f));
            bag.Set("world.biome", biome);
            bag.Set("world.surfaceHeight", surfaceH);
            bag.Set("world.inCave", inCave);
            bag.Set("world.depth", MathF.Max(0f, surfaceH - pos.Y));
            bag.Set("world.submerged", fluid.IsInFluid);
            bag.Set("world.headSubmerged", fluid.IsHeadInFluid);
            bag.Set("world.fluid", fluid.FluidBlockId ?? string.Empty);
        }

        if (!string.IsNullOrWhiteSpace(focusName))
        {
            bag.Set("focus.name", focusName);
            bag.Set("focus.distance", focusDistance);
        }

        if (focusTags is not null)
        {
            foreach (var tag in focusTags)
                bag.AddTag(tag);
        }

        ProjectNarrativeFacts(bag, agent, self, gameKeys, playerData, focusActorId);
        factProjector?.Invoke(bag, agent, self, focusActorId);

        return bag;
    }

    internal static bool IsStimulusRelevant(NpcAgentComponent agent, EntityNode self, Stimulus s)
    {
        if (string.Equals(s.ActorId, self.EntityId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(s.TargetId, self.EntityId, StringComparison.OrdinalIgnoreCase))
            return true;

        if (!s.WorldPos.HasValue)
            return false;

        float sightSq = agent.Spec.SightRadius * agent.Spec.SightRadius;
        float hearSq = agent.Spec.HearingRadius * agent.Spec.HearingRadius;
        float distSq = Vector3.DistanceSquared(self.WorldCenter, s.WorldPos.Value);
        float maxRange = s.Loud ? MathF.Max(hearSq, s.Radius * s.Radius) : MathF.Min(sightSq, s.Radius * s.Radius);
        return distSq <= maxRange;
    }

    private static bool HasLineOfSight(Vector3 from, Vector3 to, OctreeChunkStreamer streamer)
    {
        Vector3 delta = to - from;
        float dist = delta.Length();
        if (dist <= 1.25f)
            return true;

        return !streamer.TryRaycast(from, delta / dist, dist - 0.5f, out _);
    }
}
