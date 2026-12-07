using System.Numerics;
using LunarRay.Core;
using LunarRay.Core.Access;
using LunarRay.Core.AI;
using LunarRay.Core.Entities;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.Lua;
using MoonSharp.Interpreter;
using Raylib_cs;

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
    public void NpcMind_RefreshesMemoryOrder_AndHydratesIndependentSnapshots()
    {
        var mind = new NpcMind();
        mind.NoteEntity("wolf", "wolf", Vector3.Zero, true, now: 1);
        mind.NoteAcquaintance("wolf", "Wolf", now: 1);
        mind.AddMemory(new EpisodicMemoryEntry { Kind = "sighting", EntityId = "wolf", At = 1, Salience = 0.9f });
        mind.AddMemory(new EpisodicMemoryEntry { Kind = "noise", At = 2 });
        mind.AddMemory(new EpisodicMemoryEntry
        {
            Kind = "sighting", EntityId = "wolf", At = 3, Salience = 0.5f,
            Position = Vector3.UnitX, Tags = ["threat"],
        });

        Assert.HasCount(2, mind.Memories);
        Assert.AreEqual("sighting", mind.Memories[^1].Kind);
        Assert.AreEqual(3.0, mind.Memories[^1].At);
        Assert.AreEqual(Vector3.UnitX, mind.Memories[^1].Position);
        Assert.AreEqual(0.9f, mind.Memories[^1].Salience);
        Assert.AreEqual("threat", mind.Memories[^1].Tags.Single());

        var snapshot = mind.CreateSnapshot();
        var restored = new NpcMind();
        restored.Hydrate(snapshot);
        restored.NoteEntity("wolf", "wolf", Vector3.One, false, now: 4);
        restored.NoteAcquaintance("wolf", "Different name", now: 4);
        restored.Memories[^1].Position = Vector3.One;
        restored.Memories[^1].Tags.Clear();

        var restoredAgain = new NpcMind();
        restoredAgain.Hydrate(snapshot);
        Assert.AreEqual(Vector3.Zero, restoredAgain.Entities["wolf"].LastPosition);
        Assert.AreEqual("Wolf", restoredAgain.Acquaintances["wolf"].DisplayName);
        Assert.AreEqual(Vector3.UnitX, restoredAgain.Memories[^1].Position);
        Assert.AreEqual("threat", restoredAgain.Memories[^1].Tags.Single());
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
    public void DialogueDirector_UsesPerceptionAndSelectsAnEligibleFreshLine()
    {
        var registry = new WorldContentRegistry();
        registry.RegisterPrefab(new PrefabDefinition
        {
            Id = "listener",
            Ai = new PrefabAiSpec { Enabled = true, SightRadius = 10f, HearingRadius = 25f },
        });
        registry.RegisterPrefab(new PrefabDefinition { Id = "threat", Affordances = new EntityAffordances { Danger = 1f } });
        var zeroThreats = new AiConditionSpec { Fact = "social.nearbyThreats", Value = 0 };
        var observedThreat = new AiConditionSpec { Fact = "social.nearbyThreats", Op = ">", Value = 0 };
        registry.RegisterDialoguePool(new DialoguePoolDefinition
        {
            Id = "quiet", Triggers = ["test"], Priority = 90,
            Lines = [new DialogueLineDefinition { Text = "All clear", Condition = zeroThreats }],
        });
        registry.RegisterDialoguePool(new DialoguePoolDefinition
        {
            Id = "warning", Triggers = ["test"], Priority = 50, Condition = observedThreat,
            Lines =
            [
                new DialogueLineDefinition { Key = " ", Text = "Look out", Weight = 1000f },
                new DialogueLineDefinition { Key = "fresh", Text = "Watch your step" },
            ],
        });
        registry.RegisterDialoguePool(new DialoguePoolDefinition
        {
            Id = "generic", Triggers = ["test"], Priority = 10,
            Lines = [new DialogueLineDefinition { Text = "Hello" }],
        });

        var entities = new EntityManager(registry, new AccessManager(), new ObjectsNode());
        var npc = entities.Spawn("listener", new Vector3(0f, 10f, 0f))!;
        var threat = entities.Spawn("threat", new Vector3(3f, 10f, 0f));
        var affordanceUpdate = new Table(null);
        affordanceUpdate["reward"] = 0.5;
        entities.GetHandle(threat).SetAffordances(DynValue.NewTable(affordanceUpdate));
        var agent = npc.Ai!;
        PerceptionSystem.Perceive(agent, npc, entities, registry, new StimulusBus(), null, now: 1);
        agent.Mind.RecordRecentLine("Look out");
        var lookup = new Dictionary<string, EntityNode> { [npc.EntityId] = npc };
        var director = new DialogueDirector();
        var spoken = new List<NpcDialogueSpokenEvent>();
        director.OnDialogueSpoken += spoken.Add;
        var farPosition = npc.WorldCenter + new Vector3(15f, 0f, 0f);

        Assert.IsFalse(director.TrySpeakForTriggers([agent], lookup, registry, null, ["test"],
            new Stimulus { WorldPos = farPosition, Radius = 20f }, now: 2));
        Assert.IsFalse(director.TrySpeakForTriggers([new NpcAgentComponent(npc.EntityId, agent.Spec)], lookup,
            registry, null, ["test"], new Stimulus { ActorId = npc.EntityId }, now: 2));
        Assert.IsTrue(director.TrySpeakForTriggers([agent], lookup, registry, null, ["test"],
            new Stimulus { WorldPos = farPosition, Radius = 5f, Loud = true }, now: 2, rng: new Random(1)));
        Assert.AreEqual("warning", spoken.Single().PoolId);
        Assert.AreEqual("Watch your step", spoken.Single().Text);

        Assert.IsTrue(director.TrySpeakForTriggers([agent], lookup, registry, null, ["test"],
            new Stimulus { TargetId = npc.EntityId, WorldPos = farPosition, Radius = 1f }, now: 20));
    }

    [TestMethod]
    public void Simulation_DoesNotTickAnAgentReplacedMidFrame()
    {
        var registry = new WorldContentRegistry();
        registry.RegisterPrefab(new PrefabDefinition { Id = "npc", Ai = new PrefabAiSpec { Enabled = true } });
        var entities = new EntityManager(registry, new AccessManager(), new ObjectsNode());
        var trigger = entities.Spawn("npc", Vector3.Zero);
        // This ID hashes to int.MinValue in the phase function.
        var original = entities.Spawn("npc", Vector3.UnitX, customId: "polygenelubricants");
        EntityNode? restored = null;
        NpcAgentComponent? announcedAgent = null;
        var decisions = new List<string>();
        entities.OnEntitySpawned += (entity, _) => announcedAgent = entity.Ai;
        entities.Ai.OnDecisionMade += (id, _) =>
        {
            decisions.Add(id);
            if (id == trigger.EntityId)
            {
                restored = entities.RestoreEntity(original.EntityId, original.PrefabId, "Restored", Vector3.UnitX,
                    0f, Vector3.One, Vector3.One, new Vector3(0f, 0.5f, 0f), false, true, Color.White, false,
                    "box", Vector3.One, Vector3.Zero, null, null, null, null, null, null);
            }
        };

        entities.Tick(0.1f);

        CollectionAssert.AreEqual(new[] { trigger.EntityId }, decisions);
        Assert.IsNotNull(restored);
        Assert.IsNotNull(announcedAgent);
        Assert.AreSame(restored.Ai, announcedAgent);
        Assert.AreEqual(original.EntityId, announcedAgent.EntityId);
        Assert.AreEqual(entities.Ai.ElapsedSec, announcedAgent.Mind.LastPerceptionAt);
        Assert.AreEqual(0.148, announcedAgent.NextPerceptionAt - entities.Ai.ElapsedSec, 1e-6);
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
    public void NpcLocomotion_IgnoresItsOwnBoundsButLandsOnOtherEntities()
    {
        var registry = new WorldContentRegistry();
        registry.RegisterPrefab(new PrefabDefinition
        {
            Id = "npc", Solid = true, Ai = new PrefabAiSpec { Enabled = true },
            Bounds = new PrefabBoundsSpec { Size = [1f, 1f, 1f], Offset = [0f, -0.5f, 0f] },
        });
        registry.RegisterPrefab(new PrefabDefinition
        {
            Id = "platform", Solid = true,
            Bounds = new PrefabBoundsSpec { Size = [2f, 1f, 2f], Offset = [0f, 0.5f, 0f] },
        });
        var entities = new EntityManager(registry, new AccessManager(), new ObjectsNode());
        var npc = entities.Spawn("npc", new Vector3(0f, 2.15f, 0f));
        entities.Spawn("platform", new Vector3(0f, 1f, 0f));

        npc.Ai!.IsGrounded = false;
        npc.Ai.Velocity = new Vector3(0f, -4f, 0f);
        NpcLocomotion.Step(npc.Ai, npc, null, entities, 0.1f);

        Assert.IsTrue(npc.Ai.IsGrounded);
        Assert.AreEqual(2f, npc.Position.Y, 0.01f);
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

    [TestMethod]
    public void NpcLocomotion_LargeIdleDt_SubstepsGravityAndDoesNotOvershootTarget()
    {
        var registry = new WorldContentRegistry();
        registry.RegisterPrefab(new PrefabDefinition
        {
            Id = "npc_fast",
            Solid = false,
            Ai = new PrefabAiSpec { Enabled = true, MoveSpeed = 30f },
            Bounds = new PrefabBoundsSpec { Size = [1f, 1f, 1f], Offset = [0f, -0.5f, 0f] },
        });
        registry.RegisterPrefab(new PrefabDefinition
        {
            Id = "floor",
            Solid = true,
            Bounds = new PrefabBoundsSpec { Size = [20f, 1f, 20f], Offset = [0f, 0.5f, 0f] },
        });

        var entities = new EntityManager(registry, new AccessManager(), new ObjectsNode());
        entities.Spawn("floor", new Vector3(0f, 9f, 0f));

        // 1. Free-fall over dt=0.5s (2 Hz idle) substeps gravity instead of single-step 6.0m overshoot.
        var falling = entities.Spawn("npc_fast", new Vector3(0f, 20f, 0f))!;
        falling.Ai!.IsGrounded = false;
        falling.Ai.Velocity = Vector3.Zero;
        NpcLocomotion.Step(falling.Ai, falling, null, entities, 0.5f);

        float fallen = 20f - falling.Position.Y;
        Assert.AreEqual(-12f, falling.Ai.Velocity.Y, 0.05f);
        Assert.IsGreaterThan(3.0f, fallen);
        Assert.IsLessThan(4.5f, fallen, $"Substepped free fall should stay close to 3.2-3.6m instead of single-step 6.0m (actual={fallen}).");

        // 2. Fast approach over dt=0.5s stops at/before target instead of overshooting past it.
        var walker = entities.Spawn("npc_fast", new Vector3(0f, 10f, 0f))!;
        walker.Ai!.IsGrounded = true;
        walker.Ai.CurrentAction = new UtilityActionCandidate
        {
            Task = NpcTaskKind.Wander,
            Label = "WalkToTarget",
            TargetCoord = new Vector3(2.5f, 10f, 0f),
            DurationSec = 3f,
        };
        NpcLocomotion.Step(walker.Ai, walker, null, entities, 0.5f);

        Assert.IsGreaterThan(0.5f, walker.Position.X);
        Assert.IsLessThanOrEqualTo(2.51f, walker.Position.X, $"Fast NPC should not overshoot target X=2.5 (actual={walker.Position.X}).");
    }
}
