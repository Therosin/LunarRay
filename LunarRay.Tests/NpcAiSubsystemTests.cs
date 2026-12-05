using System.Numerics;
using LunarRay.Core;
using LunarRay.Core.Access;
using LunarRay.Core.AI;
using LunarRay.Core.Entities;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.Lua;

namespace LunarRay.Tests;

[TestClass]
public sealed class NpcAiSubsystemTests
{
    [TestInitialize]
    public void Setup() => LuaMainThread.MarkMainThread();

    [TestMethod]
    public void Traits_RollWithBiases_AndDeriveLabels()
    {
        var rng = new Random(1337);
        var traits = NpcTraits.Roll(new NpcTraitBiases { Greed = 35, Courage = -25 }, rng);
        Assert.IsGreaterThanOrEqualTo(8, traits.Greed);
        Assert.IsLessThanOrEqualTo(98, traits.Greed);

        var greedyTraits = new NpcTraits { Greed = 88, Courage = 22, Curiosity = 50, Patience = 50, Industrious = 50, Teamwork = 50 };
        var labels = greedyTraits.DeriveLabels();
        CollectionAssert.Contains(labels.ToList(), "Loot Goblin");
        CollectionAssert.Contains(labels.ToList(), "Skittish");
    }

    [TestMethod]
    public void NpcMind_EnforcesMemoryBounds_AndRoundTripsSnapshot()
    {
        var mind = new NpcMind();

        for (int i = 0; i < NpcMind.MaxEntityMemories + 15; i++)
            mind.NoteEntity($"ent_{i}", "crate", new Vector3(i, 0, 0), true, now: i);

        for (int i = 0; i < NpcMind.MaxEpisodicMemories + 10; i++)
        {
            mind.AddMemory(new EpisodicMemoryEntry
            {
                At = i * 20.0,
                Kind = $"ev_{i}",
                Salience = (i % 10) / 10f,
            });
        }

        for (int i = 0; i < NpcMind.MaxAcquaintances + 5; i++)
            mind.NoteAcquaintance($"npc_{i}", $"NPC {i}", now: i, familiarityDelta: 0.05f * (i % 5 + 1));

        for (int i = 0; i < NpcMind.MaxRecentLines + 6; i++)
            mind.RecordRecentLine($"line_{i}");

        Assert.HasCount(NpcMind.MaxEntityMemories, mind.Entities);
        Assert.HasCount(NpcMind.MaxEpisodicMemories, mind.Memories);
        Assert.HasCount(NpcMind.MaxAcquaintances, mind.Acquaintances);
        Assert.HasCount(NpcMind.MaxRecentLines, mind.RecentLineIds);

        mind.Emotion.Stress = 0.64f;
        mind.Emotion.Excitement = 0.33f;
        var snap = mind.CreateSnapshot();

        var restored = new NpcMind();
        restored.Hydrate(snap);

        Assert.AreEqual(0.64f, restored.Emotion.Stress, 1e-4f);
        Assert.AreEqual(0.33f, restored.Emotion.Excitement, 1e-4f);
        Assert.HasCount(mind.Entities.Count, restored.Entities);
        Assert.HasCount(mind.Memories.Count, restored.Memories);
        Assert.HasCount(mind.Acquaintances.Count, restored.Acquaintances);
    }

    [TestMethod]
    public void Emotion_AppraisesStimuliByTraits_AndDecaysTowardBaseline()
    {
        var brave = new NpcTraits { Courage = 90, Curiosity = 80, Patience = 80 };
        var timid = new NpcTraits { Courage = 15, Curiosity = 30, Patience = 20 };

        var braveEmo = new EmotionState();
        var timidEmo = new EmotionState();

        var threat = new Stimulus { Id = 1, At = 1.0, Kind = "ambush", Tags = ["threat"], Intensity = 0.8f };
        NpcEmotion.AppraiseStimulus(brave, braveEmo, threat);
        NpcEmotion.AppraiseStimulus(timid, timidEmo, threat);

        Assert.IsGreaterThan(braveEmo.Stress, timidEmo.Stress, "Timid NPC should gain more stress from threat.");
        Assert.IsGreaterThan(timidEmo.Excitement, braveEmo.Excitement, "Brave NPC should gain more excitement from threat.");

        float beforeDecay = timidEmo.Stress;
        NpcEmotion.Decay(timidEmo, NpcEmotion.ComputeBaseline(1.0f), dt: 10f);
        Assert.IsLessThan(beforeDecay, timidEmo.Stress, "Stress should decay toward baseline.");
    }

    [TestMethod]
    public void PerceptionAndSituations_ConsumeStimuli_AndEnforceHysteresis()
    {
        var registry = new WorldContentRegistry();
        registry.RegisterSituation(new SituationDefinition
        {
            Id = "low_health",
            Name = "Low Health",
            Priority = 85,
            MinDuration = 0.5f,
            Cooldown = 10f,
            When = new AiConditionSpec { Fact = "self.hpRatio", Op = "<=", Value = 0.35 },
            Exit = new AiConditionSpec { Fact = "self.hpRatio", Op = ">=", Value = 0.60 },
            Appraisal = new SituationAppraisalSpec { Enter = new EmotionDeltaSpec { Stress = 0.2f } },
        });
        registry.RegisterPrefab(new PrefabDefinition
        {
            Id = "npc_scout",
            Name = "Scout",
            Kind = "entity",
            Ai = new PrefabAiSpec { Enabled = true, SightRadius = 20f, HearingRadius = 30f },
        });

        var access = new AccessManager();
        var entities = new EntityManager(registry, access, new ObjectsNode());
        var npc = entities.Spawn("npc_scout", new Vector3(0f, 10f, 0f))!;
        var agent = npc.Ai!;
        agent.HpRatio = 0.25f;

        var bus = new StimulusBus();
        bus.Emit(1.0, "loud_boom", tags: ["threat"], worldPos: new Vector3(12f, 10f, 0f), radius: 25f, loud: true, intensity: 0.9f);

        // First perceive starts hysteresis timer (MinDuration = 0.5s)
        PerceptionSystem.Perceive(agent, npc, entities, registry, bus, null, now: 1.0);
        Assert.IsFalse(agent.Mind.Situations.ContainsKey("low_health"), "Situation should respect MinDuration hysteresis.");
        Assert.IsGreaterThan(0, agent.Mind.Memories.Count, "Loud threat stimulus should be remembered.");

        // Second perceive after 0.6s activates situation
        PerceptionSystem.Perceive(agent, npc, entities, registry, bus, null, now: 1.6);
        Assert.IsTrue(agent.Mind.Situations.ContainsKey("low_health"));
    }

    [TestMethod]
    public void UtilityScorer_ScoresAffordancesAgainstTraits()
    {
        var registry = new WorldContentRegistry();
        registry.RegisterPrefab(new PrefabDefinition
        {
            Id = "npc_greedy",
            Name = "Greedy Scout",
            Kind = "entity",
            Ai = new PrefabAiSpec { Enabled = true, SightRadius = 25f, SoftmaxTemperature = 1f },
        });
        registry.RegisterPrefab(new PrefabDefinition
        {
            Id = "treasure_chest",
            Name = "Treasure Chest",
            Kind = "entity",
            Affordances = new EntityAffordances { Reward = 1.0f, Curiosity = 0.8f, Interaction = 0.6f },
        });

        var entities = new EntityManager(registry, new AccessManager(), new ObjectsNode());
        var npc = entities.Spawn("npc_greedy", new Vector3(0f, 10f, 0f))!;
        npc.Ai!.Traits.Greed = 95;
        npc.Ai.Traits.Curiosity = 90;

        var chest = entities.Spawn("treasure_chest", new Vector3(4f, 10f, 0f))!;

        // Unperceived entities must NOT be scored (no perception bypass)
        var beforePerceive = UtilityScorer.Evaluate(npc.Ai, npc, entities, registry, new Random(42));
        Assert.AreNotEqual(chest.EntityId, beforePerceive.TargetEntityId);

        // After perception, chest is in NpcMind.Entities and gets scored
        PerceptionSystem.Perceive(npc.Ai, npc, entities, registry, entities.Ai.Stimuli, null, now: 1.0);
        var chosen = UtilityScorer.Evaluate(npc.Ai, npc, entities, registry, new Random(42));
        Assert.AreEqual(NpcTaskKind.ApproachEntity, chosen.Task);
        Assert.AreEqual(chest.EntityId, chosen.TargetEntityId);
    }

    [TestMethod]
    public void DialogueDirector_MatchesTriggers_EnforcesCooldowns_AndSubstitutesTokens()
    {
        var registry = new WorldContentRegistry();
        registry.RegisterPrefab(new PrefabDefinition
        {
            Id = "npc_talker",
            Name = "Aria",
            Kind = "entity",
            Ai = new PrefabAiSpec { Enabled = true, SightRadius = 20f },
        });
        registry.RegisterPrefab(new PrefabDefinition
        {
            Id = "gem_node",
            Name = "Ruby Vein",
            Kind = "entity",
        });
        registry.RegisterDialoguePool(new DialoguePoolDefinition
        {
            Id = "loot_pool",
            Triggers = ["stimulus:tag:reward"],
            Priority = 70,
            Cooldown = 10f,
            SpeakerCooldown = 10f,
            Lines =
            [
                new DialogueLineDefinition { Key = "gem_line", Text = "{speaker} spotted {target}!", Tone = "cheerful", Weight = 1f },
            ],
        });

        var entities = new EntityManager(registry, new AccessManager(), new ObjectsNode());
        var npc = entities.Spawn("npc_talker", new Vector3(0f, 10f, 0f))!;
        var gem = entities.Spawn("gem_node", new Vector3(3f, 10f, 0f))!;

        var spoken = new List<NpcDialogueSpokenEvent>();
        entities.Ai.Dialogue.OnDialogueSpoken += evt => spoken.Add(evt);

        entities.Ai.EmitStimulus(
            "found_loot",
            tags: ["reward"],
            worldPos: gem.WorldCenter,
            intensity: 0.8f,
            actorId: npc.EntityId,
            entityId: gem.EntityId);

        entities.Tick(0.1f);
        Assert.HasCount(1, spoken);
        Assert.AreEqual("Aria spotted Ruby Vein!", spoken[0].Text);

        // Emit again immediately — cooldown should block repeat
        entities.Ai.EmitStimulus(
            "found_loot",
            tags: ["reward"],
            worldPos: gem.WorldCenter,
            intensity: 0.8f,
            actorId: npc.EntityId,
            entityId: gem.EntityId);

        entities.Tick(0.1f);
        Assert.HasCount(1, spoken, "Cooldown should prevent immediate repeat dialogue.");
    }

    [TestMethod]
    public void EntityManagerTick_RunsNpcLocomotion_AndMovesTowardTarget()
    {
        var registry = new WorldContentRegistry();
        registry.RegisterPrefab(new PrefabDefinition
        {
            Id = "npc_walker",
            Name = "Walker",
            Kind = "entity",
            Ai = new PrefabAiSpec { Enabled = true, MoveSpeed = 4.0f, DecisionCooldown = 5.0f },
        });

        var entities = new EntityManager(registry, new AccessManager(), new ObjectsNode());
        var npc = entities.Spawn("npc_walker", new Vector3(0f, 10f, 0f))!;
        npc.Ai!.CurrentAction = new UtilityActionCandidate
        {
            Task = NpcTaskKind.Wander,
            Label = "Walk East",
            TargetCoord = new Vector3(10f, 10f, 0f),
            DurationSec = 4.0f,
        };
        npc.Ai.ActionTimer = 4.0f;
        npc.Ai.DecisionCooldown = 4.0f;

        for (int i = 0; i < 10; i++)
            entities.Tick(0.05f);

        Assert.IsGreaterThan(0.5f, npc.Position.X, "NPC should steer toward its X=10 target.");
    }

    [TestMethod]
    public void NpcLocomotion_ExecutesInteract_AndLuaHooksCanAddAndOverrideDecisions()
    {
        using var lua = new LuaState();
        var registry = new WorldContentRegistry();

        registry.RegisterPrefab(new PrefabDefinition
        {
            Id = "lua_npc",
            Name = "Lua Scout",
            Kind = "entity",
            Ai = new PrefabAiSpec { Enabled = true, SightRadius = 20f, MoveSpeed = 4.0f, DecisionCooldown = 0.25f, SoftmaxTemperature = 1f },
            Script = new ScriptSpec
            {
                Events = new Dictionary<string, string>
                {
                    ["on_spawn"] = "on_spawn",
                    ["on_interact"] = "on_interact",
                },
                Source = """
                    function on_ai_candidates(ctx)
                        ctx:AddCandidate("InteractEntity", "Custom Lever Pull", 500, {
                            targetId = ctx.state.leverId,
                            duration = 2.0
                        })
                    end

                    function on_ai_decision(ctx)
                        ctx.state.lastTask = ctx.action.task
                        ctx.state.lastScore = ctx.action.score
                        if ctx.state.forceIdle then
                            ctx:OverrideAction("Idle", "Forced Idle", { duration = 1.5 })
                        end
                    end
                """,
            },
        }, lua);

        registry.RegisterPrefab(new PrefabDefinition
        {
            Id = "test_lever",
            Name = "Lever",
            Kind = "entity",
            Script = new ScriptSpec
            {
                Events = new Dictionary<string, string>
                {
                    ["on_spawn"] = "on_spawn",
                    ["on_interact"] = "on_interact",
                },
                Source = """
                    function on_spawn(ctx)
                        ctx.state.pulls = 0
                    end
                    function on_interact(ctx)
                        ctx.state.pulls = (ctx.state.pulls or 0) + 1
                    end
                """,
            },
        }, lua);

        var access = new AccessManager();
        var entities = new EntityManager(registry, access, new ObjectsNode(), lua);
        entities.BindLua(lua);
        access.BindLua(lua, entities);
        var npc = entities.Spawn("lua_npc", new Vector3(0f, 10f, 0f))!;
        var lever = entities.Spawn("test_lever", new Vector3(1.5f, 10f, 0f))!;
        npc.StateTable!["leverId"] = lever.EntityId;

        // Tick enough to trigger decision -> on_ai_candidates -> on_ai_decision -> locomotion interact
        for (int i = 0; i < 6; i++)
            entities.Tick(0.1f);

        Assert.AreEqual("InteractEntity", npc.StateTable["lastTask"]?.ToString());
        Assert.AreEqual(1.0, lever.StateTable!["pulls"]);
    }
}
