---
title: NPCs & AI
description: Authoring autonomous NPCs in LunarRay using prefabs, affordances, stimuli, situations, dialogue pools, and Lua AI hooks.
---

# NPCs & AI

Any entity in LunarRay can gain an autonomous brain—perceiving nearby objects, feeling emotions, evaluating situations, choosing actions via Utility AI, steering through the voxel world, and speaking contextual dialogue.

```mermaid
flowchart LR
  A["1. Entity Prefab"] --> B["2. Enable AI"]
  B --> C["3. Object Affordances"]
  C --> D["4. World Stimuli"]
  D --> E["5. Situations"]
  E --> F["6. Contextual Dialogue"]
  F --> G["7. Lua AI Hooks"]
```

## 1. Create an entity prefab

Define a `kind: entity` prefab in `Assets/Prefabs/` just like any other world object:

```yaml
# Assets/Prefabs/scout.yml
id: scout_npc
name: Cave Scout
kind: entity
solid: true
bounds:
  size: [0.8, 1.8, 0.8]
  offset: [0, 0.9, 0]
visual:
  shape: box
  color: [120, 195, 220, 255]
script:
  source: |
    function on_spawn(ctx)
      ctx:Log("Scout spawned!")
    end
```

## 2. Enable its AI component

Add an `ai:` block to the prefab YAML (or call `ent:EnableAi(opts)` at runtime from Lua):

```yaml
ai:
  enabled: true
  role: scout
  dialogueRole: any
  sightRadius: 20
  hearingRadius: 30
  moveSpeed: 3.8
  decisionCooldown: 1.5
  traitBiases:
    curiosity: 20
    courage: 10
```

When spawned, the NPC rolls a 6-axis personality profile (`Greed`, `Curiosity`, `Industrious`, `Courage`, `Patience`, `Teamwork`), initializes its bounded `NpcMind`, and begins staggered perception every `0.5s`.

::: tip A shipped animated character to copy
`package/Assets/Characters/Prefabs/ranger.yml` (`id: ranger_npc`) is a complete
animated scout: a `.gltf` body (`visual.model`), modular `clothing:` slots, bone-socketed
`equipment:` (bow on `hand_l`, quiver on `spine_03`), an `animation:` block with
`idle`/`walking`/`running`/`interact`/`dying` clip states, and an `on_ai_decision`
callback that plays the matching state per task. Character prefabs under
`Assets/Characters/Prefabs/` load into the same registry as `Assets/Prefabs/` — see
[Animation](/lua/animation) and [Equipment](/lua/equipment) for the field details.
:::

**Spawn and verify:** with the prefab saved, open the console and run
`spawn scout_npc`, then look at the spawned entity. You should see the box scout
appear in front of you and the log line `Scout spawned!` (from `ctx:Log` in
`on_spawn`). If nothing appears, check the console error output first — the usual
causes are a YAML indentation error or a script `source:` block that failed to
compile. Once it spawns and starts perceiving, the sections below add affordances,
stimuli, situations, dialogue and custom actions on top of this base.

## 3. Define objects with affordances

Other entities advertise what they offer to NPCs using `affordances:` in YAML or `ent:SetAffordances(...)` in Lua:

```yaml
# Assets/Prefabs/treasure_chest.yml
id: treasure_chest
name: Ancient Chest
kind: entity
affordances:
  reward: 0.95
  curiosity: 0.70
  interaction: 0.80
```

NPCs only score entities they have **actually perceived** (within `sightRadius` and line-of-sight, or marked `conspicuous: true`). When an NPC approaches an entity and reaches interaction range, it automatically invokes `Entities.Interact(...)` and emits an `entity_interacted` stimulus.

## 4. Emit world stimuli

Gameplay scripts can broadcast world events that nearby NPCs hear or see:

```lua
ctx.entity:EmitStimulus("chest_opened", {
  radius = 24,
  intensity = 0.85,
  loud = true,
  tags = { "reward", "discovery" }
})
```

NPCs appraise stimuli through their traits (e.g. `threat` raises `stress` more on timid NPCs; `novelty` raises `excitement` on curious NPCs) and store salient events in episodic memory.

## 5. Author situations

Situations live in `Assets/AI/Situations/*.yml` and track ongoing states with `minDuration` hysteresis and `cooldown`s:

```yaml
situations:
  - id: entered_cave
    name: Underground
    priority: 45
    minDuration: 1.0
    cooldown: 20
    when:
      fact: world.inCave
      op: "=="
      value: true
    exit:
      fact: world.inCave
      op: "=="
      value: false
    appraisal:
      enter:
        excitement: 0.14
        boredom: -0.25
```

Available facts include `self.*` (`hpRatio`, `stress`, `excitement`, `frustration`, `boredom`, traits), `world.*` (`biome`, `inCave`, `depth`, `submerged`, `headSubmerged`, `fluid`), and `social.*` (`nearbyThreats`, `nearbyAllies`).

## 6. Author contextual dialogue

Dialogue pools live in `Assets/AI/Dialogue/*.yml` and trigger on `stimulus:*`, `stimulus:tag:*`, `situation:*`, or `idle`:

```yaml
pools:
  - id: cave_entry_chatter
    triggers:
      - situation:entered_cave
    priority: 50
    cooldown: 18
    speakerCooldown: 14
    lines:
      - key: cave_echo
        text: "Looks like this tunnel goes deep under {biome}."
        tone: curious
```

## 7. Implement custom gameplay actions

Prefab Lua scripts can inspect, extend, or override the native Utility AI using `on_ai_*` callbacks:

```lua
function on_ai_candidates(ctx)
  -- Supply custom candidates alongside native affordance/wander choices
  if ctx.state.homeX then
    ctx:AddCandidate("Wander", "Return Home", 65, {
      x = ctx.state.homeX, y = ctx.state.homeY, z = ctx.state.homeZ, duration = 4
    })
  end
end

function on_ai_decision(ctx)
  local act = ctx.action
  -- Inspect, override, or cancel the chosen action:
  if act.task == "FleeDanger" and ctx.entity:HasTag("fearless") then
    ctx:OverrideAction("Idle", "Stand Ground", { duration = 2 })
  end
end

function on_situation_entered(ctx)
  ctx:Log("Entered situation: " .. tostring(ctx.situationId))
end

function on_npc_speak(ctx)
  ctx:Log("[" .. tostring(ctx.tone) .. "] " .. tostring(ctx.text))
end
```
