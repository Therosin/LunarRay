using System.Numerics;
using LunarRay.Core;
using LunarRay.Core.Access;
using LunarRay.Core.AI;
using LunarRay.Core.Entities;
using LunarRay.Core.Networking;
using LunarRay.Core.Persistence;
using LunarRay.Core.World.Content;
using LunarRay.FileSystem;
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class WorldEventsTests
{
    private readonly List<string> _tempDirs = [];

    [TestInitialize]
    public void Setup()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", TestLua.ScriptsRoot));
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", TestLua.AssetsRoot));
    }

    [TestCleanup]
    public void Cleanup()
    {
        foreach (var dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch { }
        }
        _tempDirs.Clear();
    }

    private string CreateTempDir(string name)
    {
        string path = Path.Combine(Path.GetTempPath(), $"LunarRay_{name}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        _tempDirs.Add(path);
        return path;
    }

    [TestMethod]
    public void WorldEventsAndActorMetaSurviveWorldSaveLoadRoundTrip()
    {
        string dataDir = CreateTempDir("world_events_rt");

        const string registerEventsLua = """
            local Session = require("Core.Session")
            local Stats = require("Core.Stats")
            local Containers = require("Core.Containers")
            local Items = require("Core.Items")
            local Inventory = require("Core.Inventory")
            local ActorMeta = require("Core.ActorMeta")
            local WorldEvents = require("Core.WorldEvents")

            Session.Init()
            Stats.Init()
            ActorMeta.Init()
            Containers.Init()
            Items.RegisterDefaults()
            Inventory.Init({ showHotbar = false, bindInputs = false })
            WorldEvents.Init()

            WorldEvents.Clear()

            WorldEvents.Register({
                id = "story:first_contact",
                name = "First Contact",
                active = true,
                autoTrigger = true,
                conditions = {
                    { type = "gameKey", name = "beacon_lit", value = true },
                    { type = "relationship", name = "npc:kael", value = 4 },
                    { type = "loreKey", name = "translated_signal", value = true },
                },
                linkedEvents = { "story:kael_trust" },
                action = function(actor)
                    ActorMeta.SetLoreKey(actor, "contact_made", true)
                    firstContactRuns = (firstContactRuns or 0) + 1
                end,
            })

            WorldEvents.Register({
                id = "story:kael_trust",
                name = "Kael's Trust",
                active = true,
                autoTrigger = false,
                conditions = {
                    { type = "loreKey", name = "contact_made", value = true },
                },
                action = function(actor)
                    ActorMeta.AddRelationship(actor, "npc:kael", 3)
                    kaelTrustRuns = (kaelTrustRuns or 0) + 1
                end,
            })

            WorldEvents.Register({
                id = "story:followup_summit",
                name = "Lunar Summit",
                active = true,
                autoTrigger = true,
                conditions = {
                    { type = "loreKey", name = "contact_made", value = true },
                    { type = "relationship", name = "npc:kael", value = 9 },
                    { type = "stat", name = "diplomacy", value = 2 },
                },
                action = function(actor)
                    ActorMeta.SetLoreKey(actor, "summit_held", true)
                    summitRuns = (summitRuns or 0) + 1
                end,
            })
            """;

        using (var lua1 = new LuaState())
        {
            var store1 = new PlayerDataStore();
            store1.BindLua(lua1);
            var gameKeys1 = new GameKeyRegistry();
            gameKeys1.BindLua(lua1);

            var persistence1 = new WorldPersistenceService(dataDir, "narrative_world");
            persistence1.ScopeGameKeysToWorld = true;
            persistence1.BindRuntime(null, null, null, null, null, gameKeys1, lua1, null, null, store1);
            persistence1.BindLua(lua1);

            lua1.Global.DoString(registerEventsLua);
            var res = lua1.Global.DoString("""
                local Session = require("Core.Session")
                local Stats = require("Core.Stats")
                local ActorMeta = require("Core.ActorMeta")
                local WorldEvents = require("Core.WorldEvents")

                local actor = Session.GetLocalActorId()
                Stats.EnsureDefaults(actor)
                Stats.SetBase(actor, "diplomacy", 2)

                local beacon = GameKeys.Create("beacon_lit", false)
                beacon:SetValue(true)
                ActorMeta.SetRelationship(actor, "npc:kael", 4)
                ActorMeta.SetLoreKey(actor, "translated_signal", true)

                local saved = Save.SaveWorld()
                return saved,
                    firstContactRuns or 0,
                    kaelTrustRuns or 0,
                    summitRuns or 0,
                    ActorMeta.GetRelationship(actor, "npc:kael"),
                    ActorMeta.HasLoreKey(actor, "contact_made"),
                    WorldEvents.GetExecutionCount(actor, "story:first_contact"),
                    WorldEvents.GetExecutionCount(actor, "story:kael_trust")
                """);

            Assert.IsTrue(res.Tuple[0].Boolean, "SaveWorld failed");
            Assert.AreEqual(1.0, res.Tuple[1].Number);
            Assert.AreEqual(1.0, res.Tuple[2].Number);
            Assert.AreEqual(0.0, res.Tuple[3].Number);
            Assert.AreEqual(7.0, res.Tuple[4].Number);
            Assert.IsTrue(res.Tuple[5].Boolean);
            Assert.AreEqual(1.0, res.Tuple[6].Number);
            Assert.AreEqual(1.0, res.Tuple[7].Number);
        }

        // Fresh VM + store + GameKeyRegistry loads saved world and restores everything without re-firing one-shot events.
        using (var lua2 = new LuaState())
        {
            var store2 = new PlayerDataStore();
            store2.BindLua(lua2);
            var gameKeys2 = new GameKeyRegistry();
            gameKeys2.BindLua(lua2);

            var persistence2 = new WorldPersistenceService(dataDir, "narrative_world");
            persistence2.ScopeGameKeysToWorld = true;
            persistence2.BindRuntime(null, null, null, null, null, gameKeys2, lua2, null, null, store2);
            persistence2.BindLua(lua2);

            Assert.IsTrue(persistence2.LoadWorld("narrative_world", out var err, reloadChunks: false), err);

            lua2.Global.DoString(registerEventsLua);
            var res2 = lua2.Global.DoString("""
                local Session = require("Core.Session")
                local Stats = require("Core.Stats")
                local ActorMeta = require("Core.ActorMeta")
                local WorldEvents = require("Core.WorldEvents")

                local actor = Session.GetLocalActorId()

                -- Trigger reactive evaluation before any new changes; completed one-shot events must NOT re-fire.
                WorldEvents.Check(actor, true)
                local preSummitRuns = summitRuns or 0

                -- Advance relationship to 9 -> should reactively trigger story:followup_summit only.
                ActorMeta.AddRelationship(actor, "npc:kael", 2)

                return firstContactRuns or 0,
                    kaelTrustRuns or 0,
                    preSummitRuns,
                    summitRuns or 0,
                    ActorMeta.GetRelationship(actor, "npc:kael"),
                    ActorMeta.HasLoreKey(actor, "translated_signal"),
                    ActorMeta.HasLoreKey(actor, "contact_made"),
                    ActorMeta.HasLoreKey(actor, "summit_held"),
                    Stats.GetBase(actor, "diplomacy"),
                    WorldEvents.GetExecutionCount(actor, "story:first_contact"),
                    WorldEvents.GetExecutionCount(actor, "story:followup_summit")
                """);

            Assert.AreEqual(0.0, res2.Tuple[0].Number, "story:first_contact must not re-fire after reload");
            Assert.AreEqual(0.0, res2.Tuple[1].Number, "story:kael_trust must not re-fire after reload");
            Assert.AreEqual(0.0, res2.Tuple[2].Number);
            Assert.AreEqual(1.0, res2.Tuple[3].Number, "story:followup_summit should fire when relationship reaches 9");
            Assert.AreEqual(9.0, res2.Tuple[4].Number);
            Assert.IsTrue(res2.Tuple[5].Boolean);
            Assert.IsTrue(res2.Tuple[6].Boolean);
            Assert.IsTrue(res2.Tuple[7].Boolean);
            Assert.AreEqual(2.0, res2.Tuple[8].Number);
            Assert.AreEqual(1.0, res2.Tuple[9].Number);
            Assert.AreEqual(1.0, res2.Tuple[10].Number);
        }
    }

    [TestMethod]
    public void MultiplayerHostEnforcesAuthorityAndSyncsActorMetaAndWorldEvents()
    {
        using var fixture = new GameplayHostFixture();
        var identity = PlayerIdentity.CreateEphemeral();
        using var alice = fixture.Connect("Alice", identity);
        var host = fixture.Host;
        var a = host.Players[alice.PeerId];
        var clientLua = alice.Session.Lua;
        new PlayerDataStore().BindLua(clientLua);

        const string registerEventLua = """
            local WorldEvents = require("Core.WorldEvents")
            local ActorMeta = require("Core.ActorMeta")
            WorldEvents.Register({
                id = "mp:welcome_aria",
                name = "Welcome Aria",
                active = true,
                autoTrigger = true,
                conditions = {
                    { type = "loreKey", name = "arrived_base", value = true },
                    { type = "relationship", name = "npc:aria", value = 3 },
                },
                action = function(actorId)
                    ActorMeta.SetLoreKey(actorId, "aria_welcomed", true)
                end,
            })
            """;

        host.Lua.Global.DoString(registerEventLua);
        clientLua.Global.DoString(registerEventLua);
        clientLua.Global.DoString("""
            local session = require("Core.Session")
            session.Init()
            require("Core.Stats").Init()
            require("Core.ActorMeta").Init()
            require("Core.Containers").Init()
            require("Core.Inventory").Init({ showHotbar = false, bindInputs = false })
            require("Core.WorldEvents").Init()
            session.RequestInitialSync(function(ok) synced = ok end)
            """);

        void PumpClients(int rounds = 16)
        {
            for (int i = 0; i < rounds; i++)
            {
                fixture.Pump();
                alice.Session.Pump();
                Thread.Sleep(2);
            }
        }

        PumpClients();
        Assert.IsTrue(clientLua.Global.GetValue("synced").Boolean);

        // Client attempts to mutate ActorMeta or trigger WorldEvents locally -> must be rejected/ignored
        clientLua.Global.DoString("""
            local session = require("Core.Session")
            local ActorMeta = require("Core.ActorMeta")
            local WorldEvents = require("Core.WorldEvents")
            local actor = session.GetLocalActorId()
            assert(ActorMeta.SetRelationship(actor, "npc:aria", 10) == 0)
            assert(ActorMeta.SetLoreKey(actor, "forged_key", true) == false)
            local ok, err = WorldEvents.TriggerEvent(actor, "mp:welcome_aria", false, true)
            assert(not ok and err == "not authoritative")
            """);

        // Server applies narrative changes -> reactive event fires and syncs to client
        host.Lua.Global.SetValue("alice", DynValue.NewString(a.ActorId));
        host.Lua.Global.DoString("""
            local ActorMeta = require("Core.ActorMeta")
            local WorldEvents = require("Core.WorldEvents")
            ActorMeta.SetRelationship(alice, "npc:aria", 3)
            ActorMeta.SetLoreKey(alice, "arrived_base", true)
            assert(ActorMeta.HasLoreKey(alice, "aria_welcomed"))
            assert(WorldEvents.HasExecuted(alice, "mp:welcome_aria"))
            """);

        PumpClients();

        clientLua.Global.DoString("""
            local actor = require("Core.Session").GetLocalActorId()
            local ActorMeta = require("Core.ActorMeta")
            local WorldEvents = require("Core.WorldEvents")
            assert(ActorMeta.GetRelationship(actor, "npc:aria") == 3, "relationship failed to sync to client")
            assert(ActorMeta.HasLoreKey(actor, "arrived_base"), "loreKey failed to sync to client")
            assert(ActorMeta.HasLoreKey(actor, "aria_welcomed"), "chained loreKey failed to sync to client")
            assert(WorldEvents.HasExecuted(actor, "mp:welcome_aria"), "world_events history failed to sync to client")
            assert(#WorldEvents.GetPotential(actor) == 0, "completed one-shot event should not remain potential on client")
            """);

        // Restart host from saved world and verify persisted state returns on reconnect
        fixture.Disconnect(alice);
        fixture.Restart();
        using var returning = fixture.Connect("Alice", identity);
        var restored = fixture.Host;
        var clientLua2 = returning.Session.Lua;
        new PlayerDataStore().BindLua(clientLua2);
        restored.Lua.Global.DoString(registerEventLua);
        clientLua2.Global.DoString(registerEventLua);
        clientLua2.Global.DoString("""
            local session = require("Core.Session")
            session.Init()
            require("Core.Stats").Init()
            require("Core.ActorMeta").Init()
            require("Core.Containers").Init()
            require("Core.Inventory").Init({ showHotbar = false, bindInputs = false })
            require("Core.WorldEvents").Init()
            session.RequestInitialSync(function(ok) synced2 = ok end)
            """);
        for (int i = 0; i < 16; i++)
        {
            fixture.Pump();
            returning.Session.Pump();
            Thread.Sleep(2);
        }
        Assert.IsTrue(clientLua2.Global.GetValue("synced2").Boolean);
        clientLua2.Global.DoString("""
            local actor = require("Core.Session").GetLocalActorId()
            local ActorMeta = require("Core.ActorMeta")
            local WorldEvents = require("Core.WorldEvents")
            assert(ActorMeta.GetRelationship(actor, "npc:aria") == 3)
            assert(ActorMeta.HasLoreKey(actor, "aria_welcomed"))
            assert(WorldEvents.GetExecutionCount(actor, "mp:welcome_aria") == 1)
            """);
    }

    [TestMethod]
    public void AiFactBagProjectsGameKeysAndPerPlayerNarrativeFacts()
    {
        var registry = new WorldContentRegistry();
        registry.RegisterPrefab(new PrefabDefinition
        {
            Id = "aria_npc",
            Name = "Aria",
            Kind = "entity",
            Ai = new PrefabAiSpec
            {
                Enabled = true,
                Role = "scout",
                DialogueRole = "aria",
                SocialId = "npc:aria",
                SightRadius = 25f,
                HearingRadius = 35f,
            },
        });
        registry.RegisterSituation(new SituationDefinition
        {
            Id = "relay_powered",
            Name = "Relay Powered",
            Priority = 50,
            MinDuration = 0f,
            Cooldown = 1f,
            When = new AiConditionSpec
            {
                Fact = "world.key.crater_power_restored",
                Op = "==",
                Value = true,
            },
        });
        registry.RegisterDialoguePool(new DialoguePoolDefinition
        {
            Id = "aria_friendly_greet",
            Triggers = ["stimulus:player_greet"],
            Role = "aria",
            Priority = 60,
            Cooldown = 0f,
            SpeakerCooldown = 0f,
            Condition = new AiConditionSpec
            {
                All =
                [
                    new AiConditionSpec { Fact = "social.relationship", Op = ">=", Value = 4 },
                    new AiConditionSpec { Fact = "player.lore.decoded_relay_logs", Op = "==", Value = true },
                ],
            },
            Lines =
            [
                new DialogueLineDefinition
                {
                    Key = "aria_warm_welcome",
                    Text = "Good to see you, {target}.",
                    Tone = "warm",
                },
            ],
        });
        registry.RegisterDialoguePool(new DialoguePoolDefinition
        {
            Id = "aria_hostile_greet",
            Triggers = ["stimulus:player_greet"],
            Role = "aria",
            Priority = 60,
            Cooldown = 0f,
            SpeakerCooldown = 0f,
            Condition = new AiConditionSpec
            {
                Fact = "social.relationship",
                Op = "<=",
                Value = -4,
            },
            Lines =
            [
                new DialogueLineDefinition
                {
                    Key = "aria_cold_warning",
                    Text = "Stay back, {target}.",
                    Tone = "hostile",
                },
            ],
        });

        using var lua = new LuaState();
        var access = new AccessManager();
        var entities = new EntityManager(registry, access, lua: lua);
        var playerData = new PlayerDataStore();
        var gameKeys = new GameKeyRegistry();

        entities.Ai.AttachWorldContext(gameKeys, playerData);
        entities.BindLua(lua);
        access.BindLua(lua, entities);
        playerData.BindLua(lua);
        gameKeys.BindLua(lua);

        var ariaNode = entities.Spawn("aria_npc", new Vector3(4f, 0f, 4f), customId: "ent_aria");
        Assert.IsNotNull(ariaNode.Ai);
        ariaNode.Ai.Mind.Emotion.Stress = 0.75f;

        var spoken = new List<NpcDialogueSpokenEvent>();
        entities.Ai.Dialogue.OnDialogueSpoken += spoken.Add;

        // 1. Ambient perception picks up world-global GameKey situation once created/set
        entities.Tick(0.6f);
        Assert.IsFalse(ariaNode.Ai.Mind.Situations.ContainsKey("relay_powered"));

        gameKeys.GetOrCreate("crater_power_restored", true);
        entities.Tick(0.6f);
        Assert.IsTrue(ariaNode.Ai.Mind.Situations.ContainsKey("relay_powered"),
            "Ambient AI perception should evaluate world.key.* facts from GameKeyRegistry.");

        // 2. Wire Lua Core modules and seed divergent standing for Alice vs Bob
        lua.Global.SetValue("ariaEntityId", DynValue.NewString(ariaNode.EntityId));
        lua.Global.DoString("""
            local Session = require("Core.Session")
            local Stats = require("Core.Stats")
            local ActorMeta = require("Core.ActorMeta")
            local WorldEvents = require("Core.WorldEvents")
            local NpcBridge = require("Core.NpcBridge")

            Session.Init()
            Stats.Init()
            ActorMeta.Init()
            WorldEvents.Init()
            NpcBridge.Init()

            local aria = Entities.Get(ariaEntityId)
            assert(aria:GetSocialId() == "npc:aria")
            assert(NpcBridge.GetSocialId(aria) == "npc:aria")

            -- Alice: friendly + has lore key; Bob: hostile
            ActorMeta.SetRelationship("player:alice", "npc:aria", 6)
            ActorMeta.SetLoreKey("player:alice", "decoded_relay_logs", true)
            ActorMeta.SetRelationship("player:bob", "npc:aria", -6)

            -- Greet from Alice
            assert(NpcBridge.NotifyInteraction("player:alice", aria, { kind = "player_greet" }))
            """);

        entities.Tick(0.1f);
        Assert.AreEqual(1, spoken.Count);
        Assert.AreEqual("aria_warm_welcome", spoken[0].LineKey);

        // Advance past DialogueDirector's 4s speaker cooldown before Bob greets Aria
        for (int i = 0; i < 10; i++)
            entities.Tick(0.5f);

        lua.Global.DoString("""
            local NpcBridge = require("Core.NpcBridge")
            local aria = Entities.Get(ariaEntityId)
            assert(NpcBridge.NotifyInteraction("player:bob", aria, { kind = "player_greet" }))
            """);

        entities.Tick(0.1f);
        Assert.AreEqual(2, spoken.Count);
        Assert.AreEqual("aria_cold_warning", spoken[1].LineKey);

        // 3. Lua WorldEvents can query live AI emotion/traits and automatically emit world_event stimuli
        var result = lua.Global.DoString("""
            local ActorMeta = require("Core.ActorMeta")
            local WorldEvents = require("Core.WorldEvents")
            local NpcBridge = require("Core.NpcBridge")

            WorldEvents.Register({
                id = "ai:noticed_stressed_aria",
                name = "Noticed Stressed Aria",
                active = true,
                autoTrigger = false,
                conditions = {
                    { type = "npcEmotion", entity = ariaEntityId, name = "stress", value = 0.5 },
                    { type = "relationship", name = "npc:aria", value = 5 },
                },
                action = function(actorId)
                    ActorMeta.SetLoreKey(actorId, "noticed_aria_stress", true)
                end,
            })

            local ok = WorldEvents.TriggerEvent("player:alice", "ai:noticed_stressed_aria", false)
            NpcBridge.Shutdown()
            WorldEvents.Shutdown()
            ActorMeta.Shutdown()
            return ok, ActorMeta.HasLoreKey("player:alice", "noticed_aria_stress")
            """);

        Assert.IsTrue(result.Tuple[0].Boolean);
        Assert.IsTrue(result.Tuple[1].Boolean);

        var recentStimuli = new List<Stimulus>();
        entities.Ai.Stimuli.ReadSince(0, recentStimuli);
        Assert.IsTrue(recentStimuli.Any(s => string.Equals(s.Kind, "world_event", StringComparison.OrdinalIgnoreCase)),
            "WorldEvents trigger should emit a world_event stimulus into StimulusBus via Core.NpcBridge.");
    }
}
