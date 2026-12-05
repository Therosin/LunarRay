---
title: NPC & AI subsystem
description: Architecture of LunarRay's DeepWard-inspired Utility AI, Perception/Awareness, Locomotion, and Dialogue Director systems.
---

# NPC & AI subsystem

`core/AI/` provides an optional, data-driven NPC brain and simulation layer attached to `EntityNode` instances (`entity.Ai`) and ticked by `EntityManager.Ai` (`AiSimulationManager`).

## Architecture overview

```text
World / Entities / Lua ──▶ StimulusBus (ring buffer)
                               │
EntityManager._spatialGrid ────┼──▶ PerceptionSystem (0.5s staggered)
                               │       │
                               │       ▼
                               │    NpcMind (Traits, Emotion, Memories, Acquaintances)
                               │       │
                               │       ▼
                               ├──▶ FactBag + SituationEvaluator (hysteresis + cooldowns)
                               │       │
                               ▼       ▼
                          UtilityScorer (Affordances + Softmax)
                               │
                               ├──▶ NpcLocomotion (OctreeCollider.MoveAndSlide)
                               └──▶ DialogueDirector (YAML pools + cooldowns)
```

## Core modules

| File | Responsibility |
|---|---|
| `core/AI/AiDefinitions.cs` | `NpcTraits` (6-axis personality 0–100 + label derivation), `EntityAffordances`, `PrefabAiSpec`, `SituationDefinition`, and `DialoguePoolDefinition`. |
| `core/AI/NpcMind.cs` | Bounded per-NPC memory (`MaxEntityMemories = 40`, `MaxEpisodicMemories = 24`, `MaxAcquaintances = 12`, `MaxRecentLines = 24`) with `CreateSnapshot()` / `Hydrate()`. |
| `core/AI/NpcEmotion.cs` | `EmotionState` (`Stress`, `Excitement`, `Frustration`, `Boredom`), HP-based baseline, exponential decay, and trait-weighted `AppraiseStimulus`. |
| `core/AI/StimulusBus.cs` | Ring-buffered 3D event bus (`kind`, `tags`, `worldPos`, `radius`, `loud`, `intensity`, `actorId`, `targetId`, `entityId`). |
| `core/AI/FactBag.cs` | Flat key/value + tag bag (`self.*`, `world.*`, `focus.*`, `social.*`) with recursive `all`/`any`/`not` condition evaluation. |
| `core/AI/SituationEvaluator.cs` | Evaluates YAML situations with `minDuration` hysteresis and `cooldown`, emitting `situation_entered` / `situation_ended` stimuli. |
| `core/AI/PerceptionSystem.cs` | Staggered `0.5s` perception pass querying `EntityManager.QuerySphere` (with `OctreeChunkStreamer.TryRaycast` LOS check) and `StimulusBus`. |
| `core/AI/UtilityScorer.cs` | Scores nearby `EntityAffordances` and contextual tasks (`Idle`, `Wander`, `ApproachEntity`, `InteractEntity`, `InvestigateStimulus`, `FleeDanger`, `Socialize`) via temperature-scaled softmax. |
| `core/AI/NpcLocomotion.cs` | Lightweight 3D steering over `OctreeCollider.MoveAndSlide` (gravity, step-up, yaw facing, and stuck detection feeding `Frustration`). |
| `core/AI/DialogueDirector.cs` | Matches `stimulus:*`, `stimulus:tag:*`, `situation:*`, and `idle` triggers against YAML pools with priority bands, speaker/global cooldowns, and `{speaker}`/`{target}`/`{biome}` token substitution. |
| `core/AI/NpcAgentComponent.cs` | Per-entity AI state attached to `EntityNode.Ai`. |
| `core/AI/AiSimulationManager.cs` | Owned by `EntityManager.Ai`; coordinates perception, utility decisions, locomotion, and dialogue each `EntityManager.Tick(dt)`. |

## YAML authoring

`WorldContentRegistry.LoadFromAssetsVfs` automatically loads:
- **Situations**: `Assets/AI/Situations/*.yml` (wrapper `situations: [...]` or single `SituationDefinition`)
- **Dialogue pools**: `Assets/AI/Dialogue/*.yml` (wrapper `pools: [...]` or single `DialoguePoolDefinition`)

Prefabs opt in via `ai:` and advertise affordances via `affordances:` in their prefab YAML:

```yaml
id: scout_npc
name: Scout
kind: entity
ai:
  enabled: true
  role: scout
  sightRadius: 20
  hearingRadius: 30
  moveSpeed: 3.8
  decisionCooldown: 1.5
  traitBiases:
    curiosity: 20
    courage: 10
```

## Cave & world context

`PerceptionSystem.BuildFactBag` samples `OctreeChunkStreamer` so situations and dialogue can react directly to world state:
- `world.biome` — current biome name at `(X, Z)`
- `world.surfaceHeight` — macro terrain height
- `world.inCave` — `true` when below `surfaceHeight - 1.5`
- `world.depth` — vertical depth below surface
- `world.submerged` — `true` when below `SeaLevel` outside dry caves
