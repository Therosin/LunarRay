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
using LunarRay.Core.Persistence;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.Core.Renderer;

namespace LunarRay.Core.AI;

/// <summary>
/// Coordinates StimulusBus, staggered PerceptionSystem, UtilityScorer decisions,
/// NpcLocomotion steering, and DialogueDirector across all live AI entities.
/// </summary>
public sealed class AiSimulationManager
{
    private readonly List<NpcAgentComponent> _agentsScratch = new(32);
    private GameKeyRegistry? _gameKeys;
    private PlayerDataStore? _playerData;

    public StimulusBus Stimuli { get; } = new();
    public DialogueDirector Dialogue { get; } = new();
    public double ElapsedSec { get; private set; }
    public Action<FactBag, NpcAgentComponent, EntityNode, string?>? FactProjector { get; set; }

    public event Action<string, UtilityActionCandidate>? OnDecisionMade;

    public void AttachWorldContext(GameKeyRegistry? gameKeys, PlayerDataStore? playerData)
    {
        _gameKeys = gameKeys;
        _playerData = playerData;
    }

    public Stimulus EmitStimulus(
        string kind,
        IReadOnlyList<string>? tags = null,
        Vector3? worldPos = null,
        float radius = 20f,
        bool loud = false,
        float intensity = 0.5f,
        string? actorId = null,
        string? targetId = null,
        string? entityId = null,
        string? situationId = null,
        string? itemId = null)
    {
        return Stimuli.Emit(
            ElapsedSec,
            kind,
            tags,
            worldPos,
            radius,
            loud,
            intensity,
            actorId,
            targetId,
            entityId,
            situationId,
            itemId);
    }

    public void Tick(
        float dt,
        EntityManager entities,
        IReadOnlyDictionary<string, EntityNode> entityMap,
        WorldContentRegistry registry,
        OctreeChunkStreamer? streamer)
    {
        if (dt <= 0f)
            return;

        ElapsedSec += dt;
        _agentsScratch.Clear();

        foreach (var entity in entityMap.Values)
        {
            if (!entity.IsAlive || entity.Ai is null)
                continue;
            _agentsScratch.Add(entity.Ai);
        }

        if (_agentsScratch.Count == 0)
            return;

        for (int i = 0; i < _agentsScratch.Count; i++)
        {
            var agent = _agentsScratch[i];
            if (!entityMap.TryGetValue(agent.EntityId, out var self) || !self.IsAlive || !ReferenceEquals(self.Ai, agent))
                continue;

            if (ElapsedSec >= agent.NextPerceptionAt)
            {
                agent.NextPerceptionAt = ElapsedSec + PerceptionSystem.PerceptionIntervalSec;
                var prevSituations = self.PrefabScript?.HasEvent("on_situation_entered") == true
                    ? agent.Mind.Situations.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase)
                    : null;

                PerceptionSystem.Perceive(agent, self, entities, registry, Stimuli, streamer, ElapsedSec,
                    _gameKeys, _playerData, FactProjector);

                if (prevSituations is not null && self.PrefabScript is not null)
                {
                    foreach (var sitId in agent.Mind.Situations.Keys)
                    {
                        if (!prevSituations.Contains(sitId))
                        {
                            var sitCtx = new EntityScriptContext(
                                "on_situation_entered",
                                entities.GetHandle(self),
                                self.StateTable,
                                situationId: sitId);
                            self.PrefabScript.TryInvoke("on_situation_entered", sitCtx);
                        }
                    }
                }
            }

            agent.DecisionCooldown -= dt;
            agent.ActionTimer -= dt;

            if (agent.DecisionCooldown <= 0f && agent.ActionTimer <= 0f)
            {
                List<UtilityActionCandidate>? extraCandidates = null;
                if (self.PrefabScript is not null && self.PrefabScript.HasEvent("on_ai_candidates"))
                {
                    extraCandidates = [];
                    var candCtx = new EntityScriptContext(
                        "on_ai_candidates",
                        entities.GetHandle(self),
                        self.StateTable,
                        candidateCollector: extraCandidates);
                    self.PrefabScript.TryInvoke("on_ai_candidates", candCtx);
                }

                var chosen = UtilityScorer.Evaluate(agent, self, entities, registry, extraCandidates: extraCandidates);
                agent.DecisionCooldown = MathF.Max(0.25f, agent.Spec.DecisionCooldown);

                if (self.PrefabScript is not null && self.PrefabScript.HasEvent("on_ai_decision"))
                {
                    var decCtx = new EntityScriptContext(
                        "on_ai_decision",
                        entities.GetHandle(self),
                        self.StateTable,
                        action: new AiActionView(chosen));
                    self.PrefabScript.TryInvoke("on_ai_decision", decCtx);

                    if (decCtx.Cancel)
                    {
                        agent.CurrentAction = null;
                        agent.ActionTimer = 0f;
                        continue;
                    }

                    if (decCtx.OverriddenAction is not null)
                        chosen = decCtx.OverriddenAction;
                }

                agent.CurrentAction = chosen;
                agent.ActionTimer = chosen.DurationSec;
                OnDecisionMade?.Invoke(self.EntityId, chosen);
            }

            if (agent.UseBuiltInLocomotion)
                NpcLocomotion.Step(agent, self, streamer, entities, dt);
        }

        Dialogue.Tick(_agentsScratch, entityMap, registry, Stimuli, streamer, ElapsedSec,
            entities: entities, gameKeys: _gameKeys, playerData: _playerData, factProjector: FactProjector);
    }
}
