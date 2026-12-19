using System.IO.Compression;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using LunarRay.Core.Access;
using LunarRay.Core.Animation;
using LunarRay.Core.Entities;
using LunarRay.Core.Networking;
using LunarRay.Core.Persistence;
using LunarRay.Core.Renderer;
using LunarRay.Core.Rendering;
using LunarRay.Core.World.Content;
using LunarRay.FileSystem;
using LunarRay.Lua;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MoonSharp.Interpreter;
using Raylib_cs;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class AnimationSystemTests
{
    private static string RepoRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
    private static string PackageAssetsRoot => Path.Combine(RepoRoot, "package", "Assets");

    private static (LuaState Lua, EntityManager Entities, PointLightManager Lights, WorldContentRegistry Registry) CreateTestWorld()
    {
        LuaMainThread.MarkMainThread();
        var lua = new LuaState();
        var registry = new WorldContentRegistry();
        var access = new AccessManager();
        var entities = new EntityManager(registry, access, lua: lua);
        var lights = new PointLightManager();
        lights.AttachEntityManager(entities);
        entities.BindLua(lua);
        return (lua, entities, lights, registry);
    }

    private static EntityNode SpawnTestEntity(EntityManager entities, string id = "ent_test_1")
    {
        return entities.RestoreEntity(
            id, "test_box", "Test Box", Vector3.Zero, 0f, Vector3.One,
            Vector3.One, new Vector3(0f, 0.5f, 0f), true, true,
            new Color(100, 100, 100, 255), false, "box",
            Vector3.One, Vector3.Zero, ["test"], null, null, null, null, null);
    }

    [TestMethod]
    public void EasingFunctions_ParseAndEvaluateBounds()
    {
        Assert.AreEqual(EasingKind.Linear, EasingFunctions.Parse("linear"));
        Assert.AreEqual(EasingKind.InOutQuad, EasingFunctions.Parse("ease_in_out_quad"));
        Assert.AreEqual(EasingKind.OutCubic, EasingFunctions.Parse("outCubic"));
        Assert.AreEqual(EasingKind.OutBack, EasingFunctions.Parse("back-out"));

        foreach (EasingKind kind in Enum.GetValues<EasingKind>())
        {
            if (kind == EasingKind.Step)
            {
                Assert.AreEqual(0f, EasingFunctions.Evaluate(kind, 0.5f), 1e-4f);
                Assert.AreEqual(1f, EasingFunctions.Evaluate(kind, 1f), 1e-4f);
                continue;
            }
            Assert.AreEqual(0f, EasingFunctions.Evaluate(kind, 0f), 1e-3f, $"{kind} at t=0");
            Assert.AreEqual(1f, EasingFunctions.Evaluate(kind, 1f), 1e-3f, $"{kind} at t=1");
        }
    }

    [TestMethod]
    public void HostRegistrationSupportsNamespacedBuildersAndNativeCallbacks()
    {
        var (lua, entities, _, _) = CreateTestWorld();
        using var _ = lua;
        int callbacks = 0;
        lua.RegisterFunction("native_done", new Action<DynValue>(ctx =>
        {
            Assert.AreEqual(DataType.Table, ctx.Type);
            callbacks++;
        }));
        var target = lua.GetNamespace("animation_consumer").DoString("""
            local widget = {x = 0, y = 0}
            local animation = Animation():Tween({duration = 1}):translateX(2)
                :parallel(function(child) child:TranslateY(3) end)
                :call(native_done)
            local playback = animation(widget)
            playback:Pause()
            assert(not playback:isPlaying())
            playback:Resume()
            return widget
            """).Table;
        Assert.AreEqual(1, entities.Animations.ActiveCount);
        entities.Tick(1f);
        Assert.AreEqual(2d, target.Get("x").Number, 1e-6);
        Assert.AreEqual(0d, target.Get("y").Number, 1e-6);
        entities.Tick(1f);
        Assert.AreEqual(3d, target.Get("y").Number, 1e-6);
        Assert.AreEqual(1, callbacks);
        Assert.AreEqual(0, entities.Animations.ActiveCount);
    }

    [TestMethod]
    public void NativeCallbacksUseTheScriptCallingTheConstructor()
    {
        LuaMainThread.MarkMainThread();
        using var host = new LuaState();
        using var caller = new LuaState();
        var scheduler = new AnimationScheduler();
        AnimationLuaBindings.BindLua(host, scheduler);
        caller.Global.SetValue("Animation", host.Global.GetValue("Animation"));
        var owners = new List<Script>();
        caller.Global.SetValue("record_owner", DynValue.NewCallback((ctx, args) =>
        {
            owners.Add(ctx.GetScript());
            return DynValue.Nil;
        }));
        var ns = caller.GetNamespace("entity");
        Assert.AreSame(caller.Global.Script, ns.Script);
        ns.DoString("""
            Animation():parallel(record_owner):wait(0.1)
                :parallel(function(child) child:call(record_owner) end)
                :run({})
            """);
        Assert.AreEqual(1, owners.Count);
        scheduler.Tick(0.2f);
        Assert.AreEqual(2, owners.Count);
        foreach (var owner in owners)
            Assert.AreSame(caller.Global.Script, owner);
    }

    [TestMethod]
    public void BuilderTableShapesAndExplicitInvocationRemainCompatible()
    {
        var (lua, _, _, _) = CreateTestWorld();
        using var _ = lua;
        lua.Global.DoString("""
            local a = Animation():tween():colorTo({g=10}):colorTo({1,2,3}, 0.2)
                :colorTo(1,2,3,{duration=1}):colorTo(1,2,3,4,0.2)
                :property("position", {x=1,y=2,z=3}, {relative=true})
                :property("position", {1,2,3}):property("color", {r=1,g=2,b=3})
            for _, value in ipairs({{x=1}, {r=1,g=2}, {1,2}}) do
                assert(not pcall(function() a:property("test", value) end))
            end
            Animation():loop()
            Animation():loop(nil)
            assert(a:Invoke(a, {}):isPlaying())
            assert(a({}):isPlaying())
            """);
    }

    [TestMethod]
    public void EntityOptionsSupportPartialComponentsAndArrayFallbacks()
    {
        var (lua, entities, _, _) = CreateTestWorld();
        using var _ = lua;
        var entity = SpawnTestEntity(entities);
        lua.Global.SetValue("actor", entities.GetHandle(entity));
        lua.Global.DoString("""
            actor.Equipment:equip("hand", "hand_r", "Objects/Equipment/sword_1handed.obj", {
                offset = {x=2}, rotation = {10,20}, scale = {z=3},
                tint = {1,2,r=10}, visible = false
            })
            actor.Animation:setBoneMap({arm="upperArm"})
            actor.Animation:setBoneMap()
            """);
        var item = entity.Equipment!.Equipment["hand"];
        Assert.AreEqual(new Vector3(2, 0, 0), item.LocalOffset);
        Assert.AreEqual(new Vector3(10, 20, 0), item.LocalRotationDeg);
        Assert.AreEqual(new Vector3(1, 1, 3), item.LocalScale);
        Assert.AreEqual(new Color(10, 2, 255, 255), item.Tint!.Value);
        Assert.IsFalse(item.Visible);
        Assert.IsNull(entity.SkeletalAnimation!.EffectiveBoneMap);
    }

    [TestMethod]
    public void RebindingKeepsExistingBuildersAttachedToTheirOriginalScheduler()
    {
        LuaMainThread.MarkMainThread();
        using var lua = new LuaState();
        var first = new AnimationScheduler();
        var second = new AnimationScheduler();
        AnimationLuaBindings.BindLua(lua, first);
        lua.Global.DoString("existing = Animation():translateX(3, 1)");
        AnimationLuaBindings.BindLua(lua, second);
        lua.Global.DoString("""
            a = {x = 0}; b = {x = 0}
            existing(a)
            Animation():translateX(4, 1):run(b)
            """);
        Assert.AreEqual(1, first.ActiveCount);
        Assert.AreEqual(1, second.ActiveCount);
        first.Tick(1f);
        Assert.AreEqual(3d, lua.Global.DoString("return a.x").Number, 1e-6);
        Assert.AreEqual(0d, lua.Global.DoString("return b.x").Number, 1e-6);
        second.Tick(1f);
        Assert.AreEqual(4d, lua.Global.DoString("return b.x").Number, 1e-6);
    }

    [TestMethod]
    public void LuaDsl_ParallelClipAndTranslate_CallableAndReusable()
    {
        var (lua, entities, _, _) = CreateTestWorld();
        using var _ = lua;

        var e1 = SpawnTestEntity(entities, "npc_1");
        var e2 = SpawnTestEntity(entities, "npc_2");
        e2.SetPosition(new Vector3(10f, 0f, 0f));

        lua.Global.Globals.Set("e1", MoonSharp.Interpreter.UserData.Create(entities.GetHandle(e1)));
        lua.Global.Globals.Set("e2", MoonSharp.Interpreter.UserData.Create(entities.GetHandle(e2)));

        lua.Global.DoString("""
            called = 0
            anim = Animation()
              :parallel(function(a)
                  a:clip("walk")
                  a:tween { duration = 2, easing = "linear" }:translateZ(4)
              end)
              :clip("idle")
              :call(function(ctx)
                  called = called + 1
              end)

            p1 = anim(e1)
            p2 = anim:run(e2)
            p2:setSpeed(2)
            """);

        Assert.AreEqual("walk", e1.SkeletalAnimation?.ActiveClip);
        Assert.AreEqual("walk", e2.SkeletalAnimation?.ActiveClip);
        Assert.AreEqual(2, entities.Animations.ActiveCount);

        // At t = 1.0s: e1 (speed 1x) is halfway (z=2, still walking); e2 (speed 2x) finished (z=4, now idle)
        entities.Tick(1.0f);
        Assert.AreEqual(2.0f, e1.Position.Z, 1e-3f);
        Assert.AreEqual("walk", e1.SkeletalAnimation?.ActiveClip);

        Assert.AreEqual(10.0f, e2.Position.X, 1e-3f);
        Assert.AreEqual(4.0f, e2.Position.Z, 1e-3f);
        Assert.AreEqual("idle", e2.SkeletalAnimation?.ActiveClip);
        Assert.AreEqual(1.0, lua.Global.Globals.Get("called").Number, 1e-6);

        // At t = 2.0s: e1 finishes and transitions to idle
        entities.Tick(1.0f);
        Assert.AreEqual(4.0f, e1.Position.Z, 1e-3f);
        Assert.AreEqual("idle", e1.SkeletalAnimation?.ActiveClip);
        Assert.AreEqual(2.0, lua.Global.Globals.Get("called").Number, 1e-6);
        Assert.AreEqual(0, entities.Animations.ActiveCount);
    }

    [TestMethod]
    public void LuaDsl_Properties_LightIntensity_Emission_Color_Opacity_AndRotation()
    {
        var (lua, entities, lights, _) = CreateTestWorld();
        using var _ = lua;

        var ent = SpawnTestEntity(entities, "lamp_1");
        var light = lights.SetEntityLight(ent, Vector3.One, intensity: 0f, radius: 8f, enabled: false);

        lua.Global.Globals.Set("ent", MoonSharp.Interpreter.UserData.Create(entities.GetHandle(ent)));
        lua.Global.DoString("""
            local anim = Animation()
              :parallel(function(a)
                  a:tween { duration = 1, easing = "linear" }
                   :rotateX(90)
                  a:tween { duration = 1, easing = "linear" }
                   :colorTo({ r = 200, g = 100, b = 50, a = 255 })
                  a:tween { duration = 1, easing = "linear" }
                   :emissionTo(2.5)
                  a:tween { duration = 1, easing = "linear" }
                   :lightIntensityTo(4.0)
              end)
              :opacityTo(0.5, { duration = 1, easing = "linear" })

            anim(ent)
            """);

        entities.Tick(0.5f);
        Assert.AreEqual(45f, ent.RotationEulerDeg.X, 0.5f);
        Assert.AreEqual(1.25f, ent.EmissionIntensity, 1e-2f);
        Assert.IsTrue(ent.IsEmissive);
        Assert.AreEqual(2.0f, light.Intensity, 1e-2f);
        Assert.IsTrue(light.Enabled);

        entities.Tick(0.5f);
        Assert.AreEqual(90f, ent.RotationEulerDeg.X, 0.5f);
        Assert.AreEqual(200, ent.Color.R);
        Assert.AreEqual(100, ent.Color.G);
        Assert.AreEqual(50, ent.Color.B);
        Assert.AreEqual(2.5f, ent.EmissionIntensity, 1e-2f);
        Assert.AreEqual(4.0f, light.Intensity, 1e-2f);

        entities.Tick(1.0f);
        Assert.AreEqual(128, ent.Color.A, 2);
    }

    [TestMethod]
    public void PlaybackHandle_PauseResumeSeekCancelAndLifecycleCleanup()
    {
        var (lua, entities, _, _) = CreateTestWorld();
        using var _ = lua;

        var ent = SpawnTestEntity(entities, "mover");
        lua.Global.Globals.Set("ent", MoonSharp.Interpreter.UserData.Create(entities.GetHandle(ent)));

        var pb = lua.Global.DoString("""
            local anim = Animation():moveTo(10, 0, 0, { duration = 2, easing = "linear" })
            return anim:run(ent)
            """).ToObject<AnimationPlayback>();

        Assert.IsTrue(pb.IsPlaying());
        entities.Tick(0.5f);
        Assert.AreEqual(2.5f, ent.Position.X, 1e-3f);

        pb.Pause();
        Assert.IsFalse(pb.IsPlaying());
        entities.Tick(0.5f);
        Assert.AreEqual(2.5f, ent.Position.X, 1e-3f);

        pb.Seek(1.5);
        Assert.AreEqual(7.5f, ent.Position.X, 1e-2f);

        pb.Resume();
        Assert.IsTrue(pb.IsPlaying());
        entities.Tick(0.25f);
        Assert.AreEqual(8.75f, ent.Position.X, 1e-2f);

        // Destroying the entity automatically cancels its active animations
        entities.Destroy(ent.EntityId);
        Assert.IsFalse(pb.IsPlaying());
        Assert.AreEqual(0, entities.Animations.ActiveCount);
    }

    [TestMethod]
    public void LuaDsl_LoopReverseWaitAndLuaTableTargetForUi()
    {
        var (lua, entities, _, _) = CreateTestWorld();
        using var _ = lua;

        lua.Global.DoString("""
            widget = { alpha = 0, x = 0 }
            local a = Animation()
              :property("alpha", 1, { duration = 1, easing = "linear" })
              :wait(0.5)
              :property("x", 100, { duration = 1, easing = "linear" })
            a:run(widget)
            """);

        entities.Tick(1.0f);
        Assert.AreEqual(1.0, lua.Global.DoString("return widget.alpha").Number, 1e-3);
        Assert.AreEqual(0.0, lua.Global.DoString("return widget.x").Number, 1e-3);

        entities.Tick(0.5f);
        Assert.AreEqual(0.0, lua.Global.DoString("return widget.x").Number, 1e-3);

        entities.Tick(0.5f);
        Assert.AreEqual(50.0, lua.Global.DoString("return widget.x").Number, 1e-2);

        entities.Tick(0.5f);
        Assert.AreEqual(100.0, lua.Global.DoString("return widget.x").Number, 1e-2);

        // Test :reverse() and :loop(2)
        lua.Global.DoString("""
            pulse = { v = 0 }
            hits = 0
            local rev = Animation()
              :property("v", 10, { duration = 1, easing = "linear" })
              :reverse()
              :call(function() hits = hits + 1 end)
              :loop(2)
            rev:run(pulse)
            """);

        entities.Tick(0.25f);
        // Reversed from 10 -> 0, so at t=0.25 value is 7.5
        Assert.AreEqual(7.5, lua.Global.DoString("return pulse.v").Number, 1e-2);

        entities.Tick(0.75f);
        Assert.AreEqual(1.0, lua.Global.DoString("return hits").Number, 1e-6);

        entities.Tick(1.0f);
        Assert.AreEqual(2.0, lua.Global.DoString("return hits").Number, 1e-6);
        Assert.AreEqual(0, entities.Animations.ActiveCount);
    }

    [TestMethod]
    public void CharacterPrefabYaml_LoadsExternalAnimationSourcesAndReplicates()
    {
        LuaMainThread.MarkMainThread();
        Assert.IsTrue(Directory.Exists(PackageAssetsRoot), $"Expected assets at {PackageAssetsRoot}");

        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", PackageAssetsRoot));
        using var lua = new LuaState();
        var registry = WorldContentRegistry.LoadFromAssetsVfs(lua);

        Assert.IsTrue(registry.TryGetPrefab("ranger_npc", out var rangerPrefab), "Expected Characters/Prefabs/ranger.yml to be loaded.");
        Assert.IsNotNull(rangerPrefab.Animation);
        Assert.AreEqual("Characters/Models/SuperheroBase/Superhero_Male_FullBody.gltf", rangerPrefab.Animation!.Model);
        Assert.AreEqual(2, rangerPrefab.Animation.Sources.Count);
        Assert.AreEqual("idle", rangerPrefab.Animation.Default);
        Assert.IsTrue(rangerPrefab.Animation.States.ContainsKey("walking"));

        var access = new AccessManager();
        var serverEntities = new EntityManager(registry, access, lua: lua);
        serverEntities.BindLua(lua);

        var spawned = serverEntities.Spawn("ranger_npc", new Vector3(5f, 10f, 5f));
        Assert.AreEqual("Characters/Models/SuperheroBase/Superhero_Male_FullBody.gltf", spawned.VisualModel);
        Assert.AreEqual("idle", spawned.SkeletalAnimation?.ActiveState);
        Assert.AreEqual("Idle_Loop", spawned.SkeletalAnimation?.ActiveClip);

        // Transition via Lua handle: ctx.entity.Animation:play("walking")
        lua.Global.Globals.Set("ranger", MoonSharp.Interpreter.UserData.Create(serverEntities.GetHandle(spawned)));
        lua.Global.DoString("""ranger.Animation:play("walking")""");
        Assert.AreEqual("walking", spawned.SkeletalAnimation?.ActiveState);
        Assert.AreEqual("Walk_Loop", spawned.SkeletalAnimation?.ActiveClip);
        Assert.AreEqual("Idle_Loop", spawned.SkeletalAnimation?.PreviousClip);
        Assert.AreEqual(0.2f, spawned.SkeletalAnimation!.BlendDuration, 1e-4f);

        // Replicate to a separate client EntityManager and verify animation state + 3D rotation survive round-trip
        spawned.SetRotationEuler(new Vector3(15f, 90f, -10f));
        spawned.EmissionIntensity = 1.75f;
        var snapshot = ReplicatedEntity.Capture(spawned);

        var clientEntities = new EntityManager(registry, new AccessManager());
        var replica = snapshot.Apply(clientEntities);

        Assert.AreEqual(15f, replica.RotationEulerDeg.X, 1e-3f);
        Assert.AreEqual(90f, replica.RotationEulerDeg.Y, 1e-3f);
        Assert.AreEqual(-10f, replica.RotationEulerDeg.Z, 1e-3f);
        Assert.AreEqual(1.75f, replica.EmissionIntensity, 1e-3f);
        Assert.AreEqual("walking", replica.SkeletalAnimation?.ActiveState);
        Assert.AreEqual("Walk_Loop", replica.SkeletalAnimation?.ActiveClip);
        Assert.AreEqual(2, replica.SkeletalAnimation?.Controller?.Sources.Count);
    }

    [TestMethod]
    public void ModularClothingAndSocketEquipment_LoadsFromYaml_MutatesFromLua_AndReplicates()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", PackageAssetsRoot));
        using var lua = new LuaState();
        var registry = WorldContentRegistry.LoadFromAssetsVfs(lua);

        var serverEntities = new EntityManager(registry, new AccessManager(), lua: lua);
        serverEntities.BindLua(lua);

        var ranger = serverEntities.Spawn("ranger_npc", new Vector3(0f, 10f, 0f));
        Assert.IsNotNull(ranger.Equipment);
        Assert.AreEqual(9, ranger.Equipment!.Clothing.Count);
        Assert.AreEqual("Clothing/Modular Parts/Male_Ranger_Body.gltf", ranger.Equipment.Clothing["body"].ModelPath);
        Assert.AreEqual(2, ranger.Equipment.Equipment.Count);
        Assert.AreEqual("hand_l", ranger.Equipment.Equipment["offhand"].BoneName);
        Assert.AreEqual("Objects/Equipment/bow_withString.obj", ranger.Equipment.Equipment["offhand"].ModelPath);

        // Mutate clothing & equipment from Lua
        lua.Global.Globals.Set("ranger", MoonSharp.Interpreter.UserData.Create(serverEntities.GetHandle(ranger)));
        lua.Global.DoString("""
            ranger.Equipment:removeClothing("hood")
            ranger.Equipment:wear("hair", "Characters/Models/SuperheroBase/Hair_Long.gltf", { tint = { 210, 180, 140, 255 } })
            ranger.Equipment:equip("mainhand", "hand_r", "Objects/Equipment/sword_1handed.obj", {
                offset = { 0, 0.05, 0 },
                rotation = { 0, 0, 90 },
                scale = 0.6
            })
            """);

        Assert.IsFalse(ranger.Equipment.Clothing.ContainsKey("hood"));
        Assert.AreEqual("Characters/Models/SuperheroBase/Hair_Long.gltf", ranger.Equipment.Clothing["hair"].ModelPath);
        Assert.AreEqual("Objects/Equipment/sword_1handed.obj", ranger.Equipment.Equipment["mainhand"].ModelPath);
        Assert.AreEqual(0.6f, ranger.Equipment.Equipment["mainhand"].LocalScale.X, 1e-4f);

        // Replicate to client EntityManager and verify clothing + socket equipment round-trip
        var snapshot = ReplicatedEntity.Capture(ranger);
        Assert.IsTrue(snapshot.SamePublicState(ReplicatedEntity.Capture(ranger)));

        var clientEntities = new EntityManager(registry, new AccessManager());
        var replica = snapshot.Apply(clientEntities);

        Assert.IsNotNull(replica.Equipment);
        Assert.IsFalse(replica.Equipment!.Clothing.ContainsKey("hood"));
        Assert.AreEqual("Characters/Models/SuperheroBase/Hair_Long.gltf", replica.Equipment.Clothing["hair"].ModelPath);
        Assert.AreEqual(210, replica.Equipment.Clothing["hair"].Tint!.Value.R);
        Assert.AreEqual("hand_r", replica.Equipment.Equipment["mainhand"].BoneName);
        Assert.AreEqual("Objects/Equipment/sword_1handed.obj", replica.Equipment.Equipment["mainhand"].ModelPath);
        Assert.AreEqual(90f, replica.Equipment.Equipment["mainhand"].LocalRotationDeg.Z, 1e-3f);

        // Verify persisted RestoreEntity (world reload) hydrates animation controller + prefab clothing/equipment
        var reloadedEntities = new EntityManager(registry, new AccessManager(), lua: lua);
        var restored = reloadedEntities.RestoreEntity(
            "ent_reload_1", "ranger_npc", "Frontier Ranger", new Vector3(1f, 5f, 1f), 0f,
            Vector3.One, new Vector3(0.8f, 1.8f, 0.8f), new Vector3(0f, 0.9f, 0f),
            true, true, new Color(255, 255, 255, 255), false, "box",
            Vector3.One, Vector3.Zero, ["npc"], null, null, null, null, null);
        Assert.AreEqual("idle", restored.SkeletalAnimation?.ActiveState);
        Assert.AreEqual("Idle_Loop", restored.SkeletalAnimation?.ActiveClip);
        Assert.AreEqual(9, restored.Equipment?.Clothing.Count);
        Assert.AreEqual(2, restored.Equipment?.Equipment.Count);
    }

    [TestMethod]
    public void TryPlayClip_ResolvesEffectiveLoopFlagForNamedStates()
    {
        var (lua, entities, _, _) = CreateTestWorld();
        using var _ = lua;

        var ent = SpawnTestEntity(entities, "looper");
        ent.EnsureSkeletalAnimation().Configure(new PrefabAnimationSpec
        {
            Default = "idle",
            States = new Dictionary<string, PrefabAnimationStateSpec>(StringComparer.OrdinalIgnoreCase)
            {
                ["idle"] = new PrefabAnimationStateSpec { Clip = "Idle_Loop", Loop = true, Blend = 0.1f },
                ["interact"] = new PrefabAnimationStateSpec { Clip = "Yes", Loop = false, Blend = 0.1f },
            },
        });

        var target = new EntityAnimationTarget(ent);

        Assert.IsTrue(target.TryPlayClip("interact", null, null, null, out float dur1, out bool oneShotLoop));
        Assert.IsFalse(oneShotLoop, "A named one-shot state must resolve as non-looping so wait=true waits for it.");

        Assert.IsTrue(target.TryPlayClip("idle", null, null, null, out float dur2, out bool loopingLoop));
        Assert.IsTrue(loopingLoop, "A named looping state must resolve as looping so wait=true does not hang the timeline.");

        Assert.IsTrue(target.TryPlayClip("idle", false, null, null, out float dur3, out bool overriddenLoop));
        Assert.IsFalse(overriddenLoop, "An explicit loop=false override must win over the state's configured flag.");
    }

    [TestMethod]
    public void FullEuler_BoundsAndLocalPointMatchYawOnlyBehavior()
    {
        var (lua, entities, _, _) = CreateTestWorld();
        using var _ = lua;

        // Yaw-only behavior is unchanged.
        var yawEnt = SpawnTestEntity(entities, "yaw_box");
        yawEnt.SetLocalBounds(new Vector3(4f, 2f, 2f), Vector3.Zero);
        yawEnt.SetRotationEuler(new Vector3(0f, 90f, 0f));
        Assert.AreEqual(2f, yawEnt.WorldBoundsMax.X - yawEnt.WorldBoundsMin.X, 1e-3f);
        Assert.AreEqual(4f, yawEnt.WorldBoundsMax.Z - yawEnt.WorldBoundsMin.Z, 1e-3f);
        var yawMapped = yawEnt.TransformLocalPoint(new Vector3(1f, 0f, 0f));
        Assert.AreEqual(0f, yawMapped.X - yawEnt.Position.X, 1e-4f);
        Assert.AreEqual(-1f, yawMapped.Z - yawEnt.Position.Z, 1e-4f);

        // Pitch 90deg rotates the tall local Y extent onto world Z.
        var pitchEnt = SpawnTestEntity(entities, "pitch_box");
        pitchEnt.SetLocalBounds(new Vector3(2f, 4f, 2f), new Vector3(0f, 2f, 0f));
        pitchEnt.SetRotationEuler(new Vector3(90f, 0f, 0f));
        Assert.AreEqual(2f, pitchEnt.WorldBoundsMax.X - pitchEnt.WorldBoundsMin.X, 1e-3f);
        Assert.AreEqual(2f, pitchEnt.WorldBoundsMax.Y - pitchEnt.WorldBoundsMin.Y, 1e-3f);
        Assert.AreEqual(4f, pitchEnt.WorldBoundsMax.Z - pitchEnt.WorldBoundsMin.Z, 1e-3f);
        Assert.AreEqual(0f, pitchEnt.WorldCenter.X, 1e-3f);
        Assert.AreEqual(0f, pitchEnt.WorldCenter.Y, 1e-3f);
        Assert.AreEqual(2f, pitchEnt.WorldCenter.Z, 1e-3f);

        // Emission tint folds numeric intensity in while 0 stays off.
        pitchEnt.IsEmissive = true;
        pitchEnt.EmissionIntensity = 2f;
        var boosted = pitchEnt.GetDrawTint();
        Assert.IsTrue(boosted.R > pitchEnt.Color.R && boosted.B > pitchEnt.Color.B);
        pitchEnt.IsEmissive = false;
        Assert.AreEqual(pitchEnt.Color, pitchEnt.GetDrawTint());
    }

    [TestMethod]
    public void RestoreEntity_HydratesAnimationControllerWithoutSpawnScript()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", PackageAssetsRoot));
        using var lua = new LuaState();
        var registry = WorldContentRegistry.LoadFromAssetsVfs(lua);
        Assert.IsTrue(registry.TryGetPrefab("ranger_npc", out _));

        var entities = new EntityManager(registry, new AccessManager(), lua: lua);
        var restored = entities.RestoreEntity(
            "ranger_save_1", "ranger_npc", "Ranger", new Vector3(1f, 0f, 2f), 45f, Vector3.One,
            new Vector3(0.8f, 1.8f, 0.8f), new Vector3(0f, 0.9f, 0f), true, true,
            new Color(200, 200, 200, 255), false, "box",
            Vector3.One, Vector3.Zero, null, null, null, null, null, null);

        Assert.IsNotNull(restored.SkeletalAnimation?.Controller, "Restore must configure the prefab animation controller.");
        Assert.AreEqual(2, restored.SkeletalAnimation!.Controller!.Sources.Count);
        Assert.AreEqual("idle", restored.SkeletalAnimation.ActiveState);
        Assert.AreEqual("Idle_Loop", restored.SkeletalAnimation.ActiveClip);
    }

    [TestMethod]
    public void ResolveModelFileOnDisk_CoExtractsGltfBinSibling()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", PackageAssetsRoot));

        const string gltf = "Characters/Models/SuperheroBase/Superhero_Male_FullBody.gltf";
        string? resolved = ModelAssetCache.ResolveModelFileOnDisk(gltf);
        Assert.IsNotNull(resolved, "The ranger glTF must resolve (loose file or VFS extraction).");
        Assert.IsTrue(File.Exists(resolved));

        // When served from the VFS fallback (no loose file), the sibling .bin must sit
        // next to the extracted temp file or Raylib cannot load the model's geometry.
        if (!File.Exists(Path.Combine(RepoRoot, "package", "Assets", gltf.Replace('/', Path.DirectorySeparatorChar))))
        {
            string? binPath = Path.Combine(Path.GetDirectoryName(resolved)!, "Superhero_Male_FullBody.bin");
            Assert.IsTrue(File.Exists(binPath), $"Expected co-extracted buffer at {binPath}.");
        }
    }

    [TestMethod]
    public void ReviewRegressions_SeekAfterComplete_CancelInCallback_NonFiniteGuard_OneShotReplay()
    {
        var (lua, entities, _, _) = CreateTestWorld();
        using var _ = lua;

        var ent = SpawnTestEntity(entities, "reg_ent");
        lua.Global.Globals.Set("ent", MoonSharp.Interpreter.UserData.Create(entities.GetHandle(ent)));

        // 1. Seek after completion re-enrolls in scheduler so subsequent ticks advance
        var pb = lua.Global.DoString("""
            local a = Animation():moveTo(10, 0, 0, { duration = 1, easing = "linear" })
            return a:run(ent)
            """).ToObject<AnimationPlayback>();

        entities.Tick(1.0f);
        Assert.IsTrue(pb.IsFinished);
        Assert.AreEqual(0, entities.Animations.ActiveCount);

        pb.Seek(0.25);
        Assert.AreEqual(2.5f, ent.Position.X, 1e-2f);
        Assert.IsTrue(pb.IsPlaying());
        Assert.AreEqual(1, entities.Animations.ActiveCount);

        entities.Tick(0.25f);
        Assert.AreEqual(5.0f, ent.Position.X, 1e-2f);

        // 2. Non-finite tick deltas must not poison position or playback
        entities.Tick(float.NaN);
        entities.Tick(float.PositiveInfinity);
        Assert.AreEqual(5.0f, ent.Position.X, 1e-2f);

        // 3. Cancelling inside :call(fn) prevents subsequent steps from running
        lua.Global.DoString("""
            afterCancel = false
            local p
            local c = Animation()
              :call(function() if p then p:cancel() end end)
              :moveTo(99, 0, 0, { duration = 0 })
              :call(function() afterCancel = true end)
            -- Delay slightly so p is assigned before callback runs
            local c2 = Animation()
              :wait(0.1)
              :call(function() p:cancel() end)
              :moveTo(99, 0, 0, { duration = 0 })
              :call(function() afterCancel = true end)
            p = c2:run(ent)
            """);
        entities.Tick(0.2f);
        Assert.IsFalse(lua.Global.Globals.Get("afterCancel").Boolean);
        Assert.AreNotEqual(99f, ent.Position.X);

        // 4. Non-looping one-shot clips can replay cleanly
        var skel = ent.EnsureSkeletalAnimation();
        skel.PlayClip("Yes", loop: false, speed: 1f, blend: 0f);
        skel.Tick(1.0f);
        Assert.AreEqual(1.0f, skel.Time, 1e-4f);
        skel.PlayClip("Yes", loop: false, speed: 1f, blend: 0f);
        Assert.AreEqual(0.0f, skel.Time, 1e-4f, "Non-looping one-shot should restart from t=0 on replay.");

        // 5. Startup replace inside initial :call() leaves only replacement active
        lua.Global.DoString("""
            local second = Animation():wait(1)
            local first = Animation()
              :call(function(c) second:run(c, { replace = true }) end)
              :wait(2)
            first:run(ent)
            """);
        Assert.AreEqual(1, entities.Animations.ActiveCount, "Startup replacement should cancel the first animation.");

        // 6. Finite 0-duration loop runs all iterations immediately
        lua.Global.DoString("""
            instantCount = 0
            local instant = Animation():call(function() instantCount = instantCount + 1 end):loop(3)
            instant:run(ent)
            """);
        Assert.AreEqual(3.0, lua.Global.Globals.Get("instantCount").Number, 1e-6);

        // 7. Light intensity clamps to PointLightManager max (16) and non-finite positions are rejected
        var target = new EntityAnimationTarget(ent);
        var beforePos = ent.Position;
        Assert.IsFalse(target.TrySetProperty("position", AnimationValue.FromVec3(new Vector3(float.NaN, 0f, 0f))));
        Assert.AreEqual(beforePos, ent.Position);

        // 8. ReplicatedAnimationState carries Time for late joiners without breaking SamePublicState
        skel.Tick(2.5f);
        var snap1 = ReplicatedEntity.Capture(ent);
        skel.Tick(0.5f);
        var snap2 = ReplicatedEntity.Capture(ent);
        Assert.IsTrue(snap1.SamePublicState(snap2), "Ticking Time alone should not trigger snapshot diffs.");
        Assert.AreEqual(3.0f, snap2.Animation!.Time, 1e-3f);
    }

    [TestMethod]
    public void RetargetedClothingPose_MatchesBaseSkinningDeltaAcrossDifferentBindPoses()
    {
        // Real pelvis rest pose differences between Superhero_Male_FullBody.gltf and Male_Ranger_Body.gltf
        var baseBind = new Transform
        {
            Translation = new Vector3(0f, 0.9491f, -0.0430f),
            Rotation = Quaternion.Normalize(new Quaternion(0.8006f, 0f, 0f, 0.5992f)),
            Scale = Vector3.One,
        };
        var partBind = new Transform
        {
            Translation = new Vector3(0f, 0.9582f, -0.0144f),
            Rotation = Quaternion.Normalize(new Quaternion(0.7437f, 0f, 0f, 0.6686f)),
            Scale = Vector3.One,
        };
        var basePose = new Transform
        {
            Translation = new Vector3(0.12f, 0.91f, 0.08f),
            Rotation = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.35f, -0.25f, 0.18f) * baseBind.Rotation),
            Scale = new Vector3(1.1f, 0.95f, 1.05f),
        };

        var partPose = LoadedModelAsset.ComputeRetargetedBoneTransform(baseBind, basePose, partBind);

        static Vector3 ApplySkinningDelta(in Transform bind, in Transform pose, Vector3 vertex)
        {
            var qBind = Quaternion.Normalize(bind.Rotation);
            var qPose = Quaternion.Normalize(pose.Rotation);
            var boneRot = Quaternion.Normalize(Quaternion.Multiply(qPose, Quaternion.Conjugate(qBind)));
            var boneScale = new Vector3(pose.Scale.X / bind.Scale.X, pose.Scale.Y / bind.Scale.Y, pose.Scale.Z / bind.Scale.Z);
            var boneTrans = pose.Translation
                + Vector3.Transform(pose.Scale * Vector3.Transform(-bind.Translation, Quaternion.Conjugate(qBind)), qPose);
            return boneTrans + Vector3.Transform(vertex * boneScale, boneRot);
        }

        Vector3[] sampleVertices =
        [
            new Vector3(0f, 0.95f, 0f),
            new Vector3(0.18f, 1.25f, 0.14f),
            new Vector3(-0.21f, 0.88f, -0.17f),
        ];

        foreach (var v in sampleVertices)
        {
            var expected = ApplySkinningDelta(baseBind, basePose, v);
            var actual = ApplySkinningDelta(partBind, partPose, v);
            Assert.IsTrue(Vector3.Distance(expected, actual) < 1e-4f,
                $"Retargeted clothing vertex {actual} diverged from base vertex {expected}.");
        }

        // Rest pose returns partBind identically; matching skeletons return basePose identically
        var restRetarget = LoadedModelAsset.ComputeRetargetedBoneTransform(baseBind, baseBind, partBind);
        Assert.IsTrue(Vector3.Distance(partBind.Translation, restRetarget.Translation) < 1e-5f);
        Assert.IsTrue(MathF.Abs(Quaternion.Dot(partBind.Rotation, restRetarget.Rotation)) > 0.9999f);

        var sameBindRetarget = LoadedModelAsset.ComputeRetargetedBoneTransform(baseBind, basePose, baseBind);
        Assert.IsTrue(Vector3.Distance(basePose.Translation, sameBindRetarget.Translation) < 1e-5f);
        Assert.IsTrue(MathF.Abs(Quaternion.Dot(basePose.Rotation, sameBindRetarget.Rotation)) > 0.9999f);
    }

    [TestMethod]
    public void WorldPersistence_SavesAndRestoresModifiedAndClearedEquipment_AndPreservesLegacyDefaults()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", PackageAssetsRoot));
        string tempDir = Path.Combine(Path.GetTempPath(), "lunarray_equip_save_" + Guid.NewGuid().ToString("N"));

        try
        {
            using var lua = new LuaState();
            var registry = WorldContentRegistry.LoadFromAssetsVfs(lua);
            var entities = new EntityManager(registry, new AccessManager(), lua: lua);
            entities.BindLua(lua);

            var rangerModified = entities.Spawn("ranger_npc", new Vector3(1f, 5f, 1f));
            var rangerCleared = entities.Spawn("ranger_npc", new Vector3(4f, 5f, 1f));

            lua.Global.Globals.Set("rangerMod", UserData.Create(entities.GetHandle(rangerModified)));
            lua.Global.Globals.Set("rangerClr", UserData.Create(entities.GetHandle(rangerCleared)));
            lua.Global.DoString("""
                rangerMod.Equipment:removeClothing("hood")
                rangerMod.Equipment:wear("hair", "Characters/Models/SuperheroBase/Hair_Long.gltf", { tint = { 210, 180, 140, 255 } })
                rangerMod.Equipment:equip("mainhand", "hand_r", "Objects/Equipment/sword_1handed.obj", {
                    offset = { 0, 0.05, 0 },
                    rotation = { 0, 0, 90 },
                    scale = 0.6
                })
                rangerClr.Equipment:clearClothing()
                rangerClr.Equipment:clearEquipment()
                """);

            var saver = new WorldPersistenceService(tempDir, "equip_test");
            saver.BindRuntime(null, entities, null, null, null, null, lua);
            Assert.IsTrue(saver.SaveWorld(out string? saveErr), saveErr);

            // 1. Reload saved world: modified gear and explicitly cleared outfits both persist accurately
            var reloadedEntities = new EntityManager(registry, new AccessManager(), lua: lua);
            var loader = new WorldPersistenceService(tempDir, "equip_test");
            loader.BindRuntime(null, reloadedEntities, null, null, null, null, lua);
            Assert.IsTrue(loader.LoadWorld(null, out string? loadErr, reloadChunks: false), loadErr);

            var modAfter = reloadedEntities.Get(rangerModified.EntityId);
            Assert.IsNotNull(modAfter?.Equipment);
            Assert.AreEqual(9, modAfter!.Equipment!.Clothing.Count);
            Assert.IsFalse(modAfter.Equipment.Clothing.ContainsKey("hood"));
            Assert.AreEqual("Characters/Models/SuperheroBase/Hair_Long.gltf", modAfter.Equipment.Clothing["hair"].ModelPath);
            Assert.AreEqual(new Color(210, 180, 140, 255), modAfter.Equipment.Clothing["hair"].Tint);
            Assert.AreEqual("Objects/Equipment/sword_1handed.obj", modAfter.Equipment.Equipment["mainhand"].ModelPath);
            Assert.AreEqual(90f, modAfter.Equipment.Equipment["mainhand"].LocalRotationDeg.Z, 1e-3f);

            var clrAfter = reloadedEntities.Get(rangerCleared.EntityId);
            Assert.IsNotNull(clrAfter?.Equipment);
            Assert.AreEqual(0, clrAfter!.Equipment!.Clothing.Count, "Explicitly cleared clothing must stay cleared across reload.");
            Assert.AreEqual(0, clrAfter.Equipment.Equipment.Count, "Explicitly cleared equipment must stay cleared across reload.");

            // 2. Simulate pre-PR legacy save by omitting clothing & equipment from rangerCleared
            string entitiesPath = loader.GetEntitiesPath();
            var rootNode = JsonNode.Parse(File.ReadAllText(entitiesPath))!.AsObject();
            foreach (var node in rootNode["entities"]!.AsArray())
            {
                var obj = node!.AsObject();
                if (string.Equals(obj["id"]?.GetValue<string>(), rangerCleared.EntityId, StringComparison.OrdinalIgnoreCase))
                {
                    obj.Remove("clothing");
                    obj.Remove("equipment");
                }
            }
            File.WriteAllText(entitiesPath, rootNode.ToJsonString());

            var legacyEntities = new EntityManager(registry, new AccessManager(), lua: lua);
            var legacyLoader = new WorldPersistenceService(tempDir, "equip_test");
            legacyLoader.BindRuntime(null, legacyEntities, null, null, null, null, lua);
            Assert.IsTrue(legacyLoader.LoadWorld(null, out string? legacyErr, reloadChunks: false), legacyErr);

            var legacyRanger = legacyEntities.Get(rangerCleared.EntityId);
            Assert.AreEqual(9, legacyRanger?.Equipment?.Clothing.Count, "Legacy save without equipment fields must keep prefab defaults.");
            Assert.AreEqual(2, legacyRanger?.Equipment?.Equipment.Count);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void Equip_RejectsNonFiniteTransformsFromCSharpAndLua_KeepingEntitySerializable()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", PackageAssetsRoot));
        using var lua = new LuaState();
        var registry = WorldContentRegistry.LoadFromAssetsVfs(lua);
        var entities = new EntityManager(registry, new AccessManager(), lua: lua);
        entities.BindLua(lua);

        var ranger = entities.Spawn("ranger_npc", Vector3.Zero);
        var initialOffhand = ranger.Equipment!.Equipment["offhand"];

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ranger.Equipment.Equip("offhand", "hand_l", "Objects/Equipment/bow_withString.obj", localOffset: new Vector3(float.NaN, 0f, 0f)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ranger.Equipment.Equip("offhand", "hand_l", "Objects/Equipment/bow_withString.obj", localRotationDeg: new Vector3(0f, float.PositiveInfinity, 0f)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ranger.Equipment.Equip("offhand", "hand_l", "Objects/Equipment/bow_withString.obj", localScale: new Vector3(1f, float.NaN, 1f)));

        Assert.AreEqual(initialOffhand, ranger.Equipment.Equipment["offhand"]);

        lua.Global.Globals.Set("ranger", UserData.Create(entities.GetHandle(ranger)));
        Assert.Throws<ScriptRuntimeException>(() => lua.Global.DoString("""
            ranger.Equipment:equip("offhand", "hand_l", "Objects/Equipment/sword_1handed.obj", { offset = { 0/0, 0, 0 } })
            """));
        Assert.Throws<ScriptRuntimeException>(() => lua.Global.DoString("""
            ranger.Equipment:equip("offhand", "hand_l", "Objects/Equipment/sword_1handed.obj", { scale = math.huge })
            """));
        Assert.Throws<ScriptRuntimeException>(() => lua.Global.DoString("""
            ranger.Equipment:equip("offhand", "hand_l", "Objects/Equipment/sword_1handed.obj", { rotation = { 1e39, 0, 0 } })
            """));
        Assert.Throws<ScriptRuntimeException>(() => lua.Global.DoString("""
            ranger.Equipment:wear("hair", "Characters/Models/SuperheroBase/Hair_Long.gltf", { tint = { 0/0, 128, 128, 255 } })
            """));

        Assert.AreEqual(initialOffhand, ranger.Equipment.Equipment["offhand"]);
        Assert.IsFalse(ranger.Equipment.Clothing.ContainsKey("hair"));

        string json = JsonSerializer.Serialize(ReplicatedEntity.Capture(ranger));
        Assert.IsFalse(string.IsNullOrWhiteSpace(json));
    }

    [TestMethod]
    public void ReplicatedEntity_MalformedOrEscapingAttachmentThrowsBeforeMutatingExistingReplica()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", PackageAssetsRoot));
        using var lua = new LuaState();
        var registry = WorldContentRegistry.LoadFromAssetsVfs(lua);

        var serverEntities = new EntityManager(registry, new AccessManager(), lua: lua);
        var ranger = serverEntities.Spawn("ranger_npc", Vector3.Zero);
        var validSnapshot = ReplicatedEntity.Capture(ranger);

        var clientEntities = new EntityManager(registry, new AccessManager());
        var replica = validSnapshot.Apply(clientEntities);
        int expectedClothingCount = replica.Equipment!.Clothing.Count;
        int expectedEquipmentCount = replica.Equipment.Equipment.Count;
        var expectedBody = replica.Equipment.Clothing["body"];
        var expectedOffhand = replica.Equipment.Equipment["offhand"];

        ReplicatedEntity[] malformedSnapshots =
        [
            // Valid clothing update + non-finite socket vector
            validSnapshot with
            {
                Clothing = new Dictionary<string, ReplicatedClothingPart>(StringComparer.OrdinalIgnoreCase)
                {
                    ["body"] = new("Characters/Models/SuperheroBase/Hair_Long.gltf", null, true),
                },
                Equipment = new Dictionary<string, ReplicatedSocketEquipment>(StringComparer.OrdinalIgnoreCase)
                {
                    ["offhand"] = new("hand_l", "Objects/Equipment/sword_1handed.obj", [float.NaN, 0f, 0f], [0f, 0f, 0f], [1f, 1f, 1f], null, true),
                },
            },
            // Null socket record
            validSnapshot with
            {
                Equipment = new Dictionary<string, ReplicatedSocketEquipment>(StringComparer.OrdinalIgnoreCase)
                {
                    ["offhand"] = null!,
                },
            },
            // Malformed 3-byte tint
            validSnapshot with
            {
                Clothing = new Dictionary<string, ReplicatedClothingPart>(StringComparer.OrdinalIgnoreCase)
                {
                    ["body"] = new("Clothing/Modular Parts/Male_Ranger_Body.gltf", [255, 0, 0], true),
                },
            },
            // Traversal escape in clothing model
            validSnapshot with
            {
                Clothing = new Dictionary<string, ReplicatedClothingPart>(StringComparer.OrdinalIgnoreCase)
                {
                    ["body"] = new("../outside.gltf", null, true),
                },
            },
            // Rooted Windows path in equipment model
            validSnapshot with
            {
                Equipment = new Dictionary<string, ReplicatedSocketEquipment>(StringComparer.OrdinalIgnoreCase)
                {
                    ["offhand"] = new("hand_l", "C:/Windows/evil.obj", [0f, 0f, 0f], [0f, 0f, 0f], [1f, 1f, 1f], null, true),
                },
            },
            // Unsupported model extension
            validSnapshot with
            {
                Equipment = new Dictionary<string, ReplicatedSocketEquipment>(StringComparer.OrdinalIgnoreCase)
                {
                    ["offhand"] = new("hand_l", "Objects/Equipment/script.lua", [0f, 0f, 0f], [0f, 0f, 0f], [1f, 1f, 1f], null, true),
                },
            },
        ];

        foreach (var bad in malformedSnapshots)
        {
            Assert.Throws<InvalidDataException>(() => bad.Validate(validSnapshot));
            Assert.Throws<InvalidDataException>(() => bad.Apply(clientEntities, validSnapshot));

            Assert.AreSame(replica, clientEntities.Get(ranger.EntityId));
            Assert.AreEqual(expectedClothingCount, replica.Equipment.Clothing.Count);
            Assert.AreEqual(expectedEquipmentCount, replica.Equipment.Equipment.Count);
            Assert.AreEqual(expectedBody, replica.Equipment.Clothing["body"]);
            Assert.AreEqual(expectedOffhand, replica.Equipment.Equipment["offhand"]);
        }
    }

    [TestMethod]
    public void ResolveModelFileOnDisk_ArchiveOnlyVfs_CoExtractsGltfBinAndTextures_AndBlocksEscapes()
    {
        LuaMainThread.MarkMainThread();
        string tempRoot = Path.Combine(Path.GetTempPath(), "lunarray_archive_test_" + Guid.NewGuid().ToString("N"));
        string zipPath = Path.Combine(tempRoot, "Assets.zip");
        string missingLooseDir = Path.Combine(tempRoot, "no_loose_assets");
        string sourceRangerDir = Path.Combine(PackageAssetsRoot, "Clothing", "Modular Parts");

        try
        {
            Directory.CreateDirectory(tempRoot);
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                string[] files =
                [
                    "Male_Ranger_Body.gltf",
                    "Male_Ranger_Body.bin",
                    "T_Ranger_BaseColor.png",
                    "T_Ranger_Normal.png",
                    "T_Ranger_ORM.png",
                ];
                foreach (string name in files)
                {
                    zip.CreateEntryFromFile(Path.Combine(sourceRangerDir, name), $"ArchiveOnlyTest/Ranger/{name}");
                }
            }

            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", missingLooseDir, zipPath));

            string? resolved = ModelAssetCache.ResolveModelFileOnDisk("ArchiveOnlyTest/Ranger/Male_Ranger_Body.gltf");
            Assert.IsNotNull(resolved, "Archive-resident glTF must extract from Assets.zip.");
            Assert.IsTrue(File.Exists(resolved));

            string dir = Path.GetDirectoryName(resolved)!;
            Assert.IsTrue(File.Exists(Path.Combine(dir, "Male_Ranger_Body.bin")));
            Assert.IsTrue(File.Exists(Path.Combine(dir, "T_Ranger_BaseColor.png")));
            Assert.IsTrue(File.Exists(Path.Combine(dir, "T_Ranger_Normal.png")));
            Assert.IsTrue(File.Exists(Path.Combine(dir, "T_Ranger_ORM.png")));

            Assert.IsNull(ModelAssetCache.ResolveModelFileOnDisk("../outside.gltf"));
            Assert.IsNull(ModelAssetCache.ResolveModelFileOnDisk("Characters/../../outside.gltf"));
            Assert.IsNull(ModelAssetCache.ResolveModelFileOnDisk("C:/Windows/win.ini"));
            Assert.IsNull(ModelAssetCache.ResolveModelFileOnDisk("/etc/passwd"));
            Assert.IsNull(ModelAssetCache.Shared.GetOrLoad("../outside.obj", ensureGpu: false));
            Assert.Throws<FileNotFoundException>(() => ObjModelLoader.Load("../outside.obj"));
        }
        finally
        {
            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", PackageAssetsRoot));
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [TestMethod]
    public void ModulateColor_AppliesPerDrawTintAccurately()
    {
        var baseColor = new Color(200, 100, 50, 200);
        Assert.AreEqual(baseColor, ModelAssetCache.ModulateColor(baseColor, Color.White));

        var tinted = ModelAssetCache.ModulateColor(baseColor, new Color(128, 255, 0, 128));
        Assert.AreEqual(100, tinted.R);
        Assert.AreEqual(100, tinted.G);
        Assert.AreEqual(0, tinted.B);
        Assert.AreEqual(100, tinted.A);

        var secondTint = ModelAssetCache.ModulateColor(baseColor, new Color(255, 0, 255, 255));
        Assert.AreEqual(new Color(200, 0, 50, 200), secondTint);
    }

    [TestMethod]
    public void ReplicatedEntity_MovementOnlyUpdateSkipsRebuildingUnchangedOutfit()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", PackageAssetsRoot));
        using var lua = new LuaState();
        var registry = WorldContentRegistry.LoadFromAssetsVfs(lua);

        var serverEntities = new EntityManager(registry, new AccessManager(), lua: lua);
        var ranger = serverEntities.Spawn("ranger_npc", Vector3.Zero);
        var snap1 = ReplicatedEntity.Capture(ranger);

        var clientEntities = new EntityManager(registry, new AccessManager());
        var replica = snap1.Apply(clientEntities);
        var bodyPartBefore = replica.Equipment!.Clothing["body"];
        var offhandBefore = replica.Equipment.Equipment["offhand"];

        // 1. Movement-only update keeps the exact same clothing & equipment record instances in place
        ranger.SetPosition(new Vector3(12f, 5f, -3f));
        var snap2 = ReplicatedEntity.Capture(ranger);
        snap2.Apply(clientEntities, previous: snap1);

        Assert.AreEqual(new Vector3(12f, 5f, -3f), replica.Position);
        Assert.AreSame(bodyPartBefore, replica.Equipment.Clothing["body"]);
        Assert.AreSame(offhandBefore, replica.Equipment.Equipment["offhand"]);

        // 2. Transitioning to empty sets still clears the replica's clothing and equipment
        ranger.Equipment!.ClearAll();
        var snap3 = ReplicatedEntity.Capture(ranger);
        snap3.Apply(clientEntities, previous: snap2);

        Assert.AreEqual(0, replica.Equipment.Clothing.Count);
        Assert.AreEqual(0, replica.Equipment.Equipment.Count);

        // 3. Replacement (null previous or prefab mismatch) still applies the full outfit
        var replaced = snap1.Apply(clientEntities, previous: null);
        Assert.AreEqual(9, replaced.Equipment!.Clothing.Count);
        Assert.AreEqual(2, replaced.Equipment.Equipment.Count);
    }

    [TestMethod]
    public void TransformLocalPoint_ScalesBeforeApplyingEulerRotation()
    {
        var (lua, entities, _, _) = CreateTestWorld();
        using var _ = lua;

        var ent = SpawnTestEntity(entities, "scaled_pitch");
        ent.SetLocalBounds(new Vector3(2f, 4f, 2f), new Vector3(0f, 2f, 0f));
        ent.SetScale(new Vector3(1f, 2f, 1f));
        ent.SetRotationEuler(new Vector3(90f, 0f, 0f));

        Assert.AreEqual(0f, ent.WorldCenter.X, 1e-3f);
        Assert.AreEqual(0f, ent.WorldCenter.Y, 1e-3f);
        Assert.AreEqual(4f, ent.WorldCenter.Z, 1e-3f);
        Assert.AreEqual(0f, ent.WorldBoundsMin.Z, 1e-3f);
        Assert.AreEqual(8f, ent.WorldBoundsMax.Z, 1e-3f);

        var mapped = ent.TransformLocalPoint(new Vector3(0f, 2f, 0f));
        Assert.AreEqual(0f, mapped.X, 1e-3f);
        Assert.AreEqual(0f, mapped.Y, 1e-3f);
        Assert.AreEqual(4f, mapped.Z, 1e-3f);

        // Non-uniform X scale under 90deg yaw also scales before rotating onto -Z.
        var yawEnt = SpawnTestEntity(entities, "scaled_yaw");
        yawEnt.SetScale(new Vector3(2f, 1f, 1f));
        yawEnt.SetRotationEuler(new Vector3(0f, 90f, 0f));
        var yawMapped = yawEnt.TransformLocalPoint(new Vector3(1f, 0f, 0f));
        Assert.AreEqual(0f, yawMapped.X, 1e-3f);
        Assert.AreEqual(-2f, yawMapped.Z, 1e-3f);
    }

    [TestMethod]
    public void SeekAndAdvance_PreserveTimeWhenWorkBudgetExhausted()
    {
        var (lua, entities, _, _) = CreateTestWorld();
        using var _ = lua;

        // 1. Seek hitting budget exhaustion preserves seek time for subsequent ticks without inflating Elapsed.
        var pb = lua.Global.DoString("""
            widget = { v = 0 }
            local p = Animation()
              :call(function() end)
              :loop(256)
              :loop(32)
              :property("v", 10, { duration = 1, easing = "linear" })
              :run(widget)
            p:pause()
            p:seek(0.5)
            return p
            """).ToObject<AnimationPlayback>();

        Assert.AreEqual(0f, pb.Elapsed, 1e-5f, "Budget-exhausted seek must not mark unconsumed time as elapsed.");
        Assert.AreEqual(0.0, lua.Global.DoString("return widget.v").Number, 1e-5);

        pb.Resume();
        entities.Tick(0.1f);
        entities.Tick(0.1f);

        Assert.AreEqual(0.7f, pb.Elapsed, 1e-3f);
        Assert.AreEqual(7.0, lua.Global.DoString("return widget.v").Number, 1e-2);

        // 2. Normal Advance preserves tick dt when instant loop work exhausts the dispatch budget.
        var pb2 = lua.Global.DoString("""
            widget2 = { v = 0 }
            return Animation()
              :call(function() end)
              :loop(256)
              :loop(32)
              :property("v", 10, { duration = 1, easing = "linear" })
              :run(widget2)
            """).ToObject<AnimationPlayback>();

        entities.Tick(0.1f);
        Assert.AreEqual(0f, pb2.Elapsed, 1e-5f, "Elapsed must stay 0 while the loop budget is exhausted.");

        entities.Tick(0.1f);
        entities.Tick(0.1f);
        entities.Tick(0.1f);
        Assert.AreEqual(0.4f, pb2.Elapsed, 1e-3f);
        Assert.AreEqual(4.0, lua.Global.DoString("return widget2.v").Number, 1e-2);

        // 3. Single finite loop over 256 iterations runs all iterations within one dispatch.
        lua.Global.DoString("""
            count300 = 0
            Animation():call(function() count300 = count300 + 1 end):loop(300):run({ x = 0 })
            """);
        Assert.AreEqual(300.0, lua.Global.Globals.Get("count300").Number, 1e-6);
    }

    [TestMethod]
    public void ClearAll_CancelsTimelinesSpawnedInOnDestroy()
    {
        var (lua, entities, _, _) = CreateTestWorld();
        using var _ = lua;

        bool fired = false;
        lua.Global.Globals.Set("onDestroyTimerFired", MoonSharp.Interpreter.DynValue.FromObject(
            lua.Global.Script, (Action)(() => fired = true)));

        var spec = new ScriptSpec
        {
            Source = """
                function on_destroy(ctx)
                  Animation():wait(0.1):call(function() onDestroyTimerFired() end):run({ v = 0 })
                end
                """,
            Events = { ["on_destroy"] = "on_destroy" },
        };
        var compiled = CompiledScriptBinding.TryCompile(lua, "test_destroy_leak", spec);
        Assert.IsNotNull(compiled);

        var ent = SpawnTestEntity(entities, "destroy_spawner");
        ent.PrefabScript = compiled;

        entities.ClearAll();
        Assert.AreEqual(0, entities.Animations.ActiveCount, "ClearAll must cancel timelines spawned inside on_destroy.");

        entities.Tick(0.25f);
        Assert.IsFalse(fired, "Non-entity timelines spawned during ClearAll must never fire later.");
    }

    [TestMethod]
    public void ExtractModelFromVfs_IsolatesPerAssetBuffersAndRejectsDirectoryEscape()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "lunarray_gltf_extract_" + Guid.NewGuid().ToString("N"));
        string siblingDir = tempRoot + "Sibling";
        string vfsRoot = Path.Combine(Path.GetTempPath(), "lunarray_gltf_vfs_" + Guid.NewGuid().ToString("N"));

        try
        {
            LuaMainThread.MarkMainThread();
            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", PackageAssetsRoot));

            string? bonfireA = ModelAssetCache.ExtractModelFromVfs("Objects/MedievalCampKit/Bonfire_01.gltf", tempRoot);
            string? bonfireB = ModelAssetCache.ExtractModelFromVfs("Objects/SurvivalKit/Bonfire_01.gltf", tempRoot);

            Assert.IsNotNull(bonfireA);
            Assert.IsNotNull(bonfireB);

            string dirA = Path.GetDirectoryName(bonfireA)!;
            string dirB = Path.GetDirectoryName(bonfireB)!;
            Assert.AreNotEqual(dirA, dirB, "Each extracted glTF must have its own subdirectory.");

            string binA = Path.Combine(dirA, "Bonfire_01.bin");
            string binB = Path.Combine(dirB, "Bonfire_01.bin");
            Assert.IsTrue(File.Exists(binA));
            Assert.IsTrue(File.Exists(binB));
            Assert.AreEqual(116024L, new FileInfo(binA).Length);
            Assert.AreEqual(137076L, new FileInfo(binB).Length);

            // Synthetic VFS with traversal, leading-slash, and sibling-prefix rooted buffer URIs.
            Directory.CreateDirectory(Path.Combine(vfsRoot, "Bad"));
            Directory.CreateDirectory(Path.Combine(vfsRoot, "Bad", "tmp"));
            File.WriteAllBytes(Path.Combine(vfsRoot, "outside.bin"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(vfsRoot, "Bad", "good.bin"), [4, 5, 6, 7]);
            string rootedSiblingProbe = Path.Combine(siblingDir, "probe.bin");
            string leadingSlashProbe = "/tmp/probe_escape.bin";
            Directory.CreateDirectory(Path.Combine(vfsRoot, "Bad", "tmp"));
            File.WriteAllBytes(Path.Combine(vfsRoot, "Bad", "tmp", "probe_escape.bin"), [8, 9]);

            string gltfJson = $$"""
                {
                  "asset": { "version": "2.0" },
                  "buffers": [
                    { "uri": "../outside.bin", "byteLength": 3 },
                    { "uri": "{{rootedSiblingProbe.Replace("\\", "\\\\")}}", "byteLength": 2 },
                    { "uri": "{{leadingSlashProbe}}", "byteLength": 2 },
                    { "uri": "good.bin", "byteLength": 4 }
                  ]
                }
                """;
            File.WriteAllText(Path.Combine(vfsRoot, "Bad", "escape.gltf"), gltfJson);

            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", vfsRoot));
            string? badExtracted = ModelAssetCache.ExtractModelFromVfs("Bad/escape.gltf", tempRoot);
            Assert.IsNotNull(badExtracted);

            string badDir = Path.GetDirectoryName(badExtracted)!;
            Assert.IsTrue(File.Exists(Path.Combine(badDir, "good.bin")));
            Assert.IsFalse(File.Exists(rootedSiblingProbe));
            Assert.IsFalse(Directory.Exists(siblingDir));
            Assert.IsFalse(File.Exists(Path.Combine(badDir, "probe_escape.bin")));
            Assert.IsFalse(File.Exists(Path.Combine(tempRoot, "outside.bin")));
        }
        finally
        {
            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", PackageAssetsRoot));
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
            try { if (Directory.Exists(siblingDir)) Directory.Delete(siblingDir, true); } catch { }
            try { if (Directory.Exists(vfsRoot)) Directory.Delete(vfsRoot, true); } catch { }
        }
    }

    [TestMethod]
    public void HeadlessClipWait_ResolvesDurationAndFollowsActiveClipProgress()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", PackageAssetsRoot));
        using var lua = new LuaState();
        var registry = WorldContentRegistry.LoadFromAssetsVfs(lua);
        var entities = new EntityManager(registry, new AccessManager(), lua: lua);
        entities.BindLua(lua);

        Assert.IsTrue(ModelAssetCache.Shared.TryGetClipDurationSeconds("Animations/Characters/UAL2_Standard.glb", "Yes", out float yesDur));
        Assert.AreEqual(2.5f, yesDur, 1e-3f);
        Assert.IsFalse(ModelAssetCache.Shared.TryGetClipDurationSeconds("Animations/Characters/UAL2_Standard.glb", "Missing_Clip_XYZ", out _));

        var ranger = entities.Spawn("ranger_npc", Vector3.Zero);
        ranger.Ai = null; // Isolate clip progress from AI decision transitions.
        lua.Global.Globals.Set("ranger", MoonSharp.Interpreter.UserData.Create(entities.GetHandle(ranger)));

        var pb = lua.Global.DoString("""
            clipDone = false
            local p = Animation()
              :clip("interact", { wait = true })
              :call(function() clipDone = true end)
              :run(ranger)
            p:setSpeed(2)
            return p
            """).ToObject<AnimationPlayback>();

        // 1.25s wall time = 2.5s timeline time (at 2x), but skeletal Yes clip (1x speed) is only halfway.
        entities.Tick(1.25f);
        Assert.IsFalse(lua.Global.Globals.Get("clipDone").Boolean, "wait=true must follow actual clip progress, not scaled timeline time.");
        Assert.IsFalse(pb.IsFinished);

        // At 2.5s wall time, the 2.5s Yes clip finishes and releases the callback.
        entities.Tick(1.25f);
        Assert.IsTrue(lua.Global.Globals.Get("clipDone").Boolean);
        Assert.IsTrue(pb.IsFinished);

        // Mid-tick clip start after :wait(0.2) advances the new clip by the leftover 0.05s of the tick.
        lua.Global.DoString("""
            hitDone = false
            Animation()
              :wait(0.2)
              :clip("Hit_Chest", { loop = false, wait = true })
              :call(function() hitDone = true end)
              :run(ranger)
            """);
        entities.Tick(0.25f);
        Assert.IsFalse(lua.Global.Globals.Get("hitDone").Boolean);
        Assert.AreEqual("Hit_Chest", ranger.SkeletalAnimation?.ActiveClip);
        Assert.AreEqual(0.05f, ranger.SkeletalAnimation!.Time, 1e-3f);

        entities.Tick(0.25f);
        Assert.IsFalse(lua.Global.Globals.Get("hitDone").Boolean);

        entities.Tick(0.05f);
        Assert.IsTrue(lua.Global.Globals.Get("hitDone").Boolean);
    }

    [TestMethod]
    public void CompletedOneShot_ReportsNotPlayingWhileLoopingClipKeepsPlaying()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", PackageAssetsRoot));
        using var lua = new LuaState();
        var registry = WorldContentRegistry.LoadFromAssetsVfs(lua);
        var entities = new EntityManager(registry, new AccessManager(), lua: lua);
        entities.BindLua(lua);

        var ranger = entities.Spawn("ranger_npc", Vector3.Zero);
        ranger.Ai = null; // Isolate clip progress from AI decision transitions.
        lua.Global.Globals.Set("ranger", MoonSharp.Interpreter.UserData.Create(entities.GetHandle(ranger)));
        var skel = ranger.SkeletalAnimation!;
        Assert.IsTrue(ModelAssetCache.Shared.TryGetClipDurationSeconds("Animations/Characters/UAL2_Standard.glb", "Yes", out float yesDur));
        Assert.AreEqual(2.5f, yesDur, 1e-3f);

        // One-shot "interact" (Yes, 2.5s, loop=false) still reports playing before its end.
        lua.Global.DoString("""ranger.Animation:play("interact")""");
        Assert.AreEqual("Yes", skel.ActiveClip);
        Assert.IsTrue(skel.IsPlaying);
        Assert.IsFalse(skel.IsCompleted);
        skel.Tick(1.0f);
        Assert.IsTrue(skel.IsPlaying, "One-shot must keep playing before reaching its duration.");
        Assert.IsTrue(lua.Global.DoString("return ranger.Animation:IsPlaying()").Boolean);

        // Past the duration: completed, Lua/C# report not playing, final clip/pose still held.
        skel.Tick(2.0f);
        Assert.IsTrue(skel.IsCompleted);
        Assert.IsFalse(skel.IsPlaying, "Finished one-shot must not report playback indefinitely.");
        Assert.IsFalse(lua.Global.DoString("return ranger.Animation:IsPlaying()").Boolean);
        Assert.IsTrue(skel.HasActiveClip, "Completed one-shot must retain its held final pose.");
        Assert.AreEqual("Yes", skel.ActiveClip);

        // Completed state replicates as an active (held) clip and completes on the replica too.
        var snapshot = ReplicatedEntity.Capture(ranger);
        Assert.IsTrue(snapshot.Animation!.Playing, "Replication must carry the held completed clip, not a stop.");
        var clientEntities = new EntityManager(registry, new AccessManager());
        var replica = snapshot.Apply(clientEntities);
        replica.Ai = null;
        Assert.AreEqual("Yes", replica.SkeletalAnimation?.ActiveClip);
        replica.SkeletalAnimation!.Tick(3.0f);
        Assert.IsTrue(replica.SkeletalAnimation.IsCompleted);
        Assert.IsFalse(replica.SkeletalAnimation.IsPlaying);

        // A completed one-shot can be replayed.
        lua.Global.DoString("""ranger.Animation:play("interact")""");
        Assert.IsTrue(skel.IsPlaying);
        Assert.IsFalse(skel.IsCompleted);

        // Looping clips never complete, however long they run.
        lua.Global.DoString("""ranger.Animation:play("idle")""");
        skel.Tick(100f);
        Assert.IsTrue(skel.IsPlaying, "Looping clip must keep reporting playback.");
        Assert.IsFalse(skel.IsCompleted);
        Assert.IsTrue(lua.Global.DoString("return ranger.Animation:IsPlaying()").Boolean);
    }

    [TestMethod]
    public void ReverseSequenceAndLoop_EvaluateForwardEndpointsWithoutJumping()
    {
        var (lua, entities, _, _) = CreateTestWorld();
        using var _ = lua;

        // 1. Chained absolute sequence: 0 -> 10 -> 20 played backward = 20 -> 10 -> 0.
        lua.Global.DoString("""
            seq = { v = 0 }
            Animation()
              :property("v", 10, { duration = 1, easing = "linear" })
              :property("v", 20, { duration = 1, easing = "linear" })
              :reverse()
              :run(seq)
            """);

        entities.Tick(0.5f);
        Assert.AreEqual(15.0, lua.Global.DoString("return seq.v").Number, 1e-2);
        entities.Tick(0.5f);
        Assert.AreEqual(10.0, lua.Global.DoString("return seq.v").Number, 1e-2);
        entities.Tick(0.5f);
        Assert.AreEqual(5.0, lua.Global.DoString("return seq.v").Number, 1e-2);
        entities.Tick(0.5f);
        Assert.AreEqual(0.0, lua.Global.DoString("return seq.v").Number, 1e-2);

        // 2. Chained relative sequence: 5 -> +10 (15) -> +4 (19) played backward = 19 -> 15 -> 5.
        lua.Global.DoString("""
            relSeq = { v = 5 }
            Animation()
              :property("v", 10, { duration = 1, easing = "linear", relative = true })
              :property("v", 4, { duration = 1, easing = "linear", relative = true })
              :reverse()
              :run(relSeq)
            """);

        entities.Tick(0.5f);
        Assert.AreEqual(17.0, lua.Global.DoString("return relSeq.v").Number, 1e-2);
        entities.Tick(0.5f);
        Assert.AreEqual(15.0, lua.Global.DoString("return relSeq.v").Number, 1e-2);
        entities.Tick(0.5f);
        Assert.AreEqual(10.0, lua.Global.DoString("return relSeq.v").Number, 1e-2);
        entities.Tick(0.5f);
        Assert.AreEqual(5.0, lua.Global.DoString("return relSeq.v").Number, 1e-2);

        // 3. Reversed finite relative loop: 3 x translateX(+10) backward = 30 -> 20 -> 10 -> 0.
        var ent = SpawnTestEntity(entities, "rev_loop");
        lua.Global.Globals.Set("ent", MoonSharp.Interpreter.UserData.Create(entities.GetHandle(ent)));
        lua.Global.DoString("""
            Animation()
              :tween({ duration = 1, easing = "linear" }):translateX(10)
              :loop(3)
              :reverse()
              :run(ent)
            """);

        entities.Tick(0.5f);
        Assert.AreEqual(25f, ent.Position.X, 1e-2f);
        entities.Tick(1.0f);
        Assert.AreEqual(15f, ent.Position.X, 1e-2f);
        entities.Tick(1.0f);
        Assert.AreEqual(5f, ent.Position.X, 1e-2f);
        entities.Tick(0.5f);
        Assert.AreEqual(0f, ent.Position.X, 1e-2f);
    }

    [TestMethod]
    public void BackwardSeek_RestoresPropertiesTouchedByLaterNodesAndRelativeLoops()
    {
        var (lua, entities, _, _) = CreateTestWorld();
        using var _ = lua;

        // 1. Rewinding into position tween restores opacity changed by later opacity tween.
        var ent = SpawnTestEntity(entities, "seek_restore");
        lua.Global.Globals.Set("ent", MoonSharp.Interpreter.UserData.Create(entities.GetHandle(ent)));
        var pb = lua.Global.DoString("""
            return Animation()
              :moveTo(10, 0, 0, { duration = 1, easing = "linear" })
              :opacityTo(0, { duration = 1, easing = "linear" })
              :run(ent)
            """).ToObject<AnimationPlayback>();

        entities.Tick(1.5f);
        Assert.AreEqual(10f, ent.Position.X, 1e-2f);
        Assert.AreEqual(128, ent.Color.A, 2);

        pb.Seek(0.5);
        Assert.AreEqual(5f, ent.Position.X, 1e-2f);
        Assert.AreEqual(255, ent.Color.A, "Backward seek must restore properties modified by later nodes.");

        // 2. Seeking forward and backward through relative tweens inside a loop stays deterministic.
        var loopEnt = SpawnTestEntity(entities, "seek_rel_loop");
        lua.Global.Globals.Set("loopEnt", MoonSharp.Interpreter.UserData.Create(entities.GetHandle(loopEnt)));
        var loopPb = lua.Global.DoString("""
            return Animation()
              :tween({ duration = 1, easing = "linear" }):translateX(10)
              :loop(3)
              :run(loopEnt)
            """).ToObject<AnimationPlayback>();

        entities.Tick(2.5f);
        Assert.AreEqual(25f, loopEnt.Position.X, 1e-2f);

        loopPb.Seek(0.5);
        Assert.AreEqual(5f, loopEnt.Position.X, 1e-2f);

        loopPb.Seek(1.5);
        Assert.AreEqual(15f, loopEnt.Position.X, 1e-2f);
    }

    private sealed class UnresolvingDurationClipTarget : IAnimationTarget
    {
        private bool _dropResolutionAfterStart;
        public float TimeSeconds { get; private set; }
        public int CurrentClipRevision => 1;
        public bool IsAlive => true;
        public string TargetKey => "test:unresolving_clip";

        public bool TryGetProperty(string property, out AnimationValue value)
        {
            value = default;
            return false;
        }

        public bool TrySetProperty(string property, AnimationValue value) => false;

        public bool TryPlayClip(string clipOrState, bool? loop, float? speed, float? blend, out float clipDuration, out bool loopEffective)
        {
            clipDuration = 1.0f;
            loopEffective = false;
            TimeSeconds = 0f;
            _dropResolutionAfterStart = false;
            return true;
        }

        public bool TryGetActiveClipStatus(int expectedRevision, out ActiveClipStatus status)
        {
            bool resolved = !_dropResolutionAfterStart;
            status = new ActiveClipStatus(
                IsPlaying: true,
                MatchesRevision: expectedRevision == 1,
                TimeSeconds: TimeSeconds,
                BaseDurationSeconds: resolved ? 1.0f : 0f,
                Speed: 1.0f,
                DurationResolved: resolved);
            _dropResolutionAfterStart = true;
            return true;
        }

        public void AdvanceActiveClipForCurrentFrame(int expectedRevision, float wallDt)
        {
            if (expectedRevision == 1 && wallDt > 0f)
                TimeSeconds += wallDt;
        }
    }

    [TestMethod]
    public void NonFiniteTick_DoesNotPoisonSkeletalTimeOrHangWaitedClip()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", PackageAssetsRoot));
        using var lua = new LuaState();
        var registry = WorldContentRegistry.LoadFromAssetsVfs(lua);
        var entities = new EntityManager(registry, new AccessManager(), lua: lua);
        entities.BindLua(lua);

        var ranger = entities.Spawn("ranger_npc", Vector3.Zero);
        ranger.Ai = null; // Isolate clip progress from AI state transitions.
        lua.Global.Globals.Set("ranger", MoonSharp.Interpreter.UserData.Create(entities.GetHandle(ranger)));

        var pb = lua.Global.DoString("""
            interactDone = false
            return Animation()
              :clip("interact", { wait = true })
              :call(function() interactDone = true end)
              :run(ranger)
            """).ToObject<AnimationPlayback>();

        entities.Tick(0.5f);
        Assert.AreEqual(0.5f, ranger.SkeletalAnimation!.Time, 1e-4f);

        entities.Tick(float.NaN);
        entities.Tick(float.PositiveInfinity);
        ranger.SkeletalAnimation.Tick(float.NaN);
        ranger.SkeletalAnimation.Tick(float.PositiveInfinity);

        Assert.IsTrue(float.IsFinite(ranger.SkeletalAnimation.Time));
        Assert.AreEqual(0.5f, ranger.SkeletalAnimation.Time, 1e-4f);
        Assert.IsFalse(lua.Global.Globals.Get("interactDone").Boolean);

        entities.Tick(2.05f);
        Assert.IsTrue(lua.Global.Globals.Get("interactDone").Boolean);
        Assert.IsTrue(pb.IsFinished);
    }

    [TestMethod]
    public void ReviewRegressions_ReentrantSeek_UnresolvedMidWait_NumericBank_RestoreWireframe_DrawCenter()
    {
        var (lua, entities, _, registry) = CreateTestWorld();
        using var luaCleanup = lua;

        // 1. Re-entrant seek inside :call(fn) must not let the unwinding dispatch commit stale progress.
        var reentrantPb = lua.Global.DoString("""
            reentrant = { v = 0 }
            reentrantPb = Animation()
              :wait(0.1)
              :call(function() reentrantPb:seek(0.35) end)
              :property("v", 10, { duration = 1, easing = "linear" })
              :run(reentrant)
            return reentrantPb
            """).ToObject<AnimationPlayback>();

        entities.Tick(0.5f);
        Assert.AreEqual(0.35f, reentrantPb.Elapsed, 1e-3f);
        Assert.AreEqual(2.5, lua.Global.DoString("return reentrant.v").Number, 1e-2);

        entities.Tick(0.25f);
        Assert.AreEqual(0.60f, reentrantPb.Elapsed, 1e-3f);
        Assert.AreEqual(5.0, lua.Global.DoString("return reentrant.v").Number, 1e-2);

        // 2. ClipRuntime retains its resolved duration if BaseDurationSeconds drops to unresolved mid-wait.
        var scheduler = new AnimationScheduler();
        var target = new UnresolvingDurationClipTarget();
        var clipPb = scheduler.Run(new AnimationDefinition(new ClipNode("test", loop: false, waitForCompletion: true)), target);
        Assert.IsFalse(clipPb.IsFinished);

        target.AdvanceActiveClipForCurrentFrame(1, 0.5f);
        scheduler.Tick(0.5f);
        Assert.IsFalse(clipPb.IsFinished);

        target.AdvanceActiveClipForCurrentFrame(1, 0.5f);
        scheduler.Tick(0.5f);
        Assert.IsTrue(clipPb.IsFinished, "Waited clip must still finish using its previously resolved duration.");

        // 3. External LoadedAnimationBank resolves numeric clip indices identically to LoadedModelAsset.
        using var bank = new LoadedAnimationBank { AssetPath = "Animations/test.glb" };
        bank.SetAnimationInfos([new ModelAnimationInfo(0, "Idle_Loop", 30, 10, true)]);
        Assert.IsTrue(bank.TryFindAnimationInfo("0", out var byIndex));
        Assert.AreEqual(0, byIndex.Index);
        Assert.AreEqual("Idle_Loop", byIndex.Name);
        Assert.IsTrue(bank.TryFindAnimationInfo("idle_loop", out var byName));
        Assert.AreEqual(0, byName.Index);
        Assert.IsFalse(bank.TryFindAnimationInfo("5", out _));

        // 4. RestoreEntity disables default wireframe when animation.model supplies the visual model.
        registry.RegisterPrefab(new PrefabDefinition
        {
            Id = "anim_model_default_wire",
            Name = "Anim Default Wire",
            Kind = "entity",
            Animation = new PrefabAnimationSpec
            {
                Model = "Characters/Models/SuperheroBase/Superhero_Male_FullBody.gltf",
            },
        });
        registry.RegisterPrefab(new PrefabDefinition
        {
            Id = "anim_model_explicit_wire",
            Name = "Anim Explicit Wire",
            Kind = "entity",
            Visual = new PrefabVisualSpec
            {
                WireframeBorder = true,
            },
            Animation = new PrefabAnimationSpec
            {
                Model = "Characters/Models/SuperheroBase/Superhero_Male_FullBody.gltf",
            },
        });

        var defaultRestored = entities.RestoreEntity(
            "rest_default", "anim_model_default_wire", "Default", Vector3.Zero, 0f, Vector3.One,
            Vector3.One, Vector3.Zero, true, true, new Color(255, 255, 255, 255), false, "box",
            Vector3.One, Vector3.Zero, null, null, null, null, null, null);
        Assert.IsFalse(defaultRestored.DrawWireframeBorder);
        Assert.AreEqual("Characters/Models/SuperheroBase/Superhero_Male_FullBody.gltf", defaultRestored.VisualModel);

        var explicitRestored = entities.RestoreEntity(
            "rest_explicit", "anim_model_explicit_wire", "Explicit", Vector3.Zero, 0f, Vector3.One,
            Vector3.One, Vector3.Zero, true, true, new Color(255, 255, 255, 255), false, "box",
            Vector3.One, Vector3.Zero, null, null, null, null, null, null);
        Assert.IsTrue(explicitRestored.DrawWireframeBorder);

        // 5. ComputeDrawLocalCenter scales local bounds offset without scaling VisualOffset.
        var scaledEnt = SpawnTestEntity(entities, "draw_center_ent");
        scaledEnt.SetLocalBounds(new Vector3(2f, 4f, 2f), new Vector3(0f, 2f, 0f));
        scaledEnt.VisualOffset = new Vector3(0f, 0.5f, 0f);
        Assert.AreEqual(new Vector3(0f, 2.5f, 0f), scaledEnt.ComputeDrawLocalCenter());

        scaledEnt.SetScale(new Vector3(1f, 2f, 1f));
        var scaledCenter = scaledEnt.ComputeDrawLocalCenter();
        Assert.AreEqual(0f, scaledCenter.X, 1e-5f);
        Assert.AreEqual(4.5f, scaledCenter.Y, 1e-5f);
        Assert.AreEqual(0f, scaledCenter.Z, 1e-5f);
    }

    [TestMethod]
    public void Equipment_RejectsInvalidPathsAndSkipsInvalidPersistedEntries()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", PackageAssetsRoot));
        string tempDir = Path.Combine(Path.GetTempPath(), "lunarray_equip_path_" + Guid.NewGuid().ToString("N"));

        try
        {
            using var lua = new LuaState();
            var registry = WorldContentRegistry.LoadFromAssetsVfs(lua);
            var entities = new EntityManager(registry, new AccessManager(), lua: lua);
            entities.BindLua(lua);

            var ranger = entities.Spawn("ranger_npc", Vector3.Zero);
            var initialClothingCount = ranger.Equipment!.Clothing.Count;
            var initialOffhand = ranger.Equipment.Equipment["offhand"];

            Assert.Throws<ArgumentException>(() => ranger.Equipment.Wear("hair", "../outside.gltf"));
            Assert.Throws<ArgumentException>(() => ranger.Equipment.Wear("hair", "Textures/not_a_model.png"));
            Assert.Throws<ArgumentException>(() => ranger.Equipment.Equip("offhand", "hand_l", "/etc/passwd"));
            Assert.Throws<ArgumentException>(() => ranger.Equipment.Equip("offhand", "hand_l", "C:/evil.obj"));

            lua.Global.Globals.Set("ranger", MoonSharp.Interpreter.UserData.Create(entities.GetHandle(ranger)));
            Assert.Throws<ScriptRuntimeException>(() => lua.Global.DoString("""ranger.Equipment:wear("hair", "../outside.gltf")"""));
            Assert.Throws<ScriptRuntimeException>(() => lua.Global.DoString("""ranger.Equipment:equip("offhand", "hand_l", "/abs.obj")"""));

            Assert.AreEqual(initialClothingCount, ranger.Equipment.Clothing.Count);
            Assert.AreSame(initialOffhand, ranger.Equipment.Equipment["offhand"]);

            var clientEntities = new EntityManager(registry, new AccessManager());
            var replica = ReplicatedEntity.Capture(ranger).Apply(clientEntities);
            Assert.AreEqual(initialClothingCount, replica.Equipment!.Clothing.Count);

            var saver = new WorldPersistenceService(tempDir, "path_test");
            saver.BindRuntime(null, entities, null, null, null, null, lua);
            Assert.IsTrue(saver.SaveWorld(out string? saveErr), saveErr);

            string entitiesPath = saver.GetEntitiesPath();
            var rootNode = JsonNode.Parse(File.ReadAllText(entitiesPath))!.AsObject();
            foreach (var node in rootNode["entities"]!.AsArray())
            {
                var obj = node!.AsObject();
                if (!string.Equals(obj["id"]?.GetValue<string>(), ranger.EntityId, StringComparison.OrdinalIgnoreCase))
                    continue;
                obj["clothing"]!.AsObject()["bad_cloth"] = new JsonObject
                {
                    ["model"] = "../outside.gltf",
                    ["visible"] = true,
                };
                obj["equipment"]!.AsObject()["bad_eq"] = new JsonObject
                {
                    ["bone"] = "hand_l",
                    ["model"] = "/etc/passwd",
                    ["offset"] = new JsonArray(0f, 0f, 0f),
                    ["rotation"] = new JsonArray(0f, 0f, 0f),
                    ["scale"] = new JsonArray(1f, 1f, 1f),
                    ["visible"] = true,
                };
            }
            File.WriteAllText(entitiesPath, rootNode.ToJsonString());

            var reloadedEntities = new EntityManager(registry, new AccessManager(), lua: lua);
            var loader = new WorldPersistenceService(tempDir, "path_test");
            loader.BindRuntime(null, reloadedEntities, null, null, null, null, lua);
            Assert.IsTrue(loader.LoadWorld(null, out string? loadErr, reloadChunks: false), loadErr);

            var restored = reloadedEntities.Get(ranger.EntityId)!;
            Assert.IsFalse(restored.Equipment!.Clothing.ContainsKey("bad_cloth"));
            Assert.IsFalse(restored.Equipment.Equipment.ContainsKey("bad_eq"));
            Assert.AreEqual(initialClothingCount, restored.Equipment.Clothing.Count);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void ModelCache_FrameBudget_WarmupSettled_AndRelativeObjPaths()
    {
        ModelAssetCache.Shared.Clear();
        try
        {
            // 1. Frame-explicit upload budget resets only on BeginFrame().
            ModelAssetCache.Shared.BeginFrame();
            Assert.IsTrue(ModelAssetCache.Shared.TryConsumeAttachmentUploadBudget());
            Assert.IsFalse(ModelAssetCache.Shared.TryConsumeAttachmentUploadBudget(), "Budget must stay exhausted within the same frame.");

            ModelAssetCache.Shared.BeginFrame();
            ModelAssetCache.Shared.MarkBaseModelUploadedThisFrame();
            Assert.IsFalse(ModelAssetCache.Shared.TryConsumeAttachmentUploadBudget(), "Base model upload must exhaust remaining attachment budget for the frame.");

            ModelAssetCache.Shared.BeginFrame();
            Assert.IsTrue(ModelAssetCache.Shared.TryConsumeAttachmentUploadBudget());

            // 2. Warmup settling records failed loads cleanly; relative MTL overrides resolve or reject safely.
            const string missingObj = "Objects/DoesNotExist_WarmupTest.obj";
            Assert.IsFalse(ModelAssetCache.Shared.IsGpuWarmupSettled(missingObj));
            Assert.IsNull(ModelAssetCache.Shared.GetOrLoad(missingObj, ensureGpu: false));
            Assert.IsTrue(ModelAssetCache.Shared.IsGpuWarmupSettled(missingObj), "Failed load must settle warmup so later frames do not stall.");

            Assert.IsTrue(ModelAssetCache.TryResolveRelativeAssetPath("Models/Ship", "../Shared/paint.mtl", out string relMtl));
            Assert.AreEqual("Models/Shared/paint.mtl", relMtl);
            Assert.IsTrue(ModelAssetCache.TryResolveRelativeAssetPath("Models/Ship", "./local.mtl", out string dotMtl));
            Assert.AreEqual("Models/Ship/local.mtl", dotMtl);
            Assert.IsFalse(ModelAssetCache.TryResolveRelativeAssetPath("Models/Ship", "../../../escape.mtl", out _));
            Assert.IsFalse(ModelAssetCache.TryResolveRelativeAssetPath("Models/Ship", "/abs.mtl", out _));
            Assert.IsNull(ModelAssetCache.Shared.GetOrLoad("Objects/Equipment/sword_1handed.obj", ensureGpu: false, mtlOverridePath: "../../../escape.mtl"));

            // 3. Relative OBJ mtllib and map_Kd resolve inside Assets while rejecting escapes and rooted paths.
            var fakeFs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Models/Shared/paint.mtl"] = "newmtl sharedMat\nKd 0.5 0.5 0.5\nmap_Kd ../Textures/hull.png\n",
                ["Models/Ship/local.mtl"] = "newmtl localMat\nKd 0.5 0.5 0.5\nmap_Kd ./local.png\n",
                ["Models/Ship/escaped_tex.mtl"] = "newmtl escMat\nKd 0.5 0.5 0.5\nmap_Kd ../../../escape.png\nmap_Kd C:/evil.png\n",
            };
            var requestedPaths = new List<string>();
            string? FakeReader(string p)
            {
                requestedPaths.Add(p);
                return fakeFs.TryGetValue(p, out string? txt) ? txt : null;
            }

            var sharedParsed = ObjModelLoader.ParseObj(
                "mtllib ../Shared/paint.mtl\nusemtl sharedMat\nv 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n",
                baseAssetDir: "Models/Ship",
                textReader: FakeReader);
            Assert.AreEqual(1, sharedParsed.SubMeshes.Count);
            Assert.AreEqual("Models/Textures/hull.png", sharedParsed.SubMeshes[0].DiffuseMapPath);

            var localParsed = ObjModelLoader.ParseObj(
                "mtllib ./local.mtl\nusemtl localMat\nv 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n",
                baseAssetDir: "Models/Ship",
                textReader: FakeReader);
            Assert.AreEqual(1, localParsed.SubMeshes.Count);
            Assert.AreEqual("Models/Ship/local.png", localParsed.SubMeshes[0].DiffuseMapPath);

            requestedPaths.Clear();
            var badMtlParsed = ObjModelLoader.ParseObj(
                "mtllib ../../../escape.mtl\nmtllib /abs.mtl\nmtllib ./escaped_tex.mtl\nusemtl escMat\nv 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n",
                baseAssetDir: "Models/Ship",
                textReader: FakeReader);
            Assert.AreEqual(1, requestedPaths.Count, "Escaping/rooted mtllib entries must be rejected before reader lookup.");
            Assert.AreEqual("Models/Ship/escaped_tex.mtl", requestedPaths[0]);
            Assert.IsNull(badMtlParsed.SubMeshes[0].DiffuseMapPath);
        }
        finally
        {
            ModelAssetCache.Shared.Clear();
        }
    }

    [TestMethod]
    public void ModelCache_PendingClipCheck_AndArchiveRefreshExtraction()
    {
        LuaMainThread.MarkMainThread();
        string tempRoot = Path.Combine(Path.GetTempPath(), "lunarray_extract_refresh_" + Guid.NewGuid().ToString("N"));
        string vfsRoot = Path.Combine(Path.GetTempPath(), "lunarray_vfs_refresh_" + Guid.NewGuid().ToString("N"));

        try
        {
            ModelAssetCache.Shared.Clear();
            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", PackageAssetsRoot));

            Assert.IsTrue(ModelAssetCache.Shared.MayPendingSourceContainClip("Animations/Characters/UAL1_Standard.glb", "Idle_Loop"));
            Assert.IsFalse(ModelAssetCache.Shared.MayPendingSourceContainClip("Animations/Characters/UAL1_Standard.glb", "Yes"));
            Assert.IsTrue(ModelAssetCache.Shared.MayPendingSourceContainClip("Animations/Characters/UAL2_Standard.glb", "Yes"));

            Directory.CreateDirectory(Path.Combine(vfsRoot, "Mod"));
            File.WriteAllBytes(Path.Combine(vfsRoot, "Mod", "shared.bin"), [1, 2, 3, 4]);
            File.WriteAllText(Path.Combine(vfsRoot, "Mod", "a.gltf"), """{"asset":{"version":"2.0"},"buffers":[{"uri":"shared.bin","byteLength":4}]}""");
            File.WriteAllText(Path.Combine(vfsRoot, "Mod", "b.gltf"), """{"asset":{"version":"2.0"},"buffers":[{"uri":"shared.bin","byteLength":5}]}""");

            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", vfsRoot));
            string? extractedA = ModelAssetCache.ExtractModelFromVfs("Mod/a.gltf", tempRoot);
            Assert.IsNotNull(extractedA);
            string extractDir = Path.GetDirectoryName(extractedA)!;
            string sharedBinPath = Path.Combine(extractDir, "shared.bin");
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(sharedBinPath));

            // Updating shared.bin in a newer VFS revision must refresh the extracted dependency in the same directory.
            File.WriteAllBytes(Path.Combine(vfsRoot, "Mod", "shared.bin"), [9, 8, 7, 6, 5]);
            string? extractedB = ModelAssetCache.ExtractModelFromVfs("Mod/b.gltf", tempRoot);
            Assert.IsNotNull(extractedB);
            Assert.AreEqual(extractDir, Path.GetDirectoryName(extractedB)!);
            CollectionAssert.AreEqual(new byte[] { 9, 8, 7, 6, 5 }, File.ReadAllBytes(sharedBinPath));
        }
        finally
        {
            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", PackageAssetsRoot));
            ModelAssetCache.Shared.Clear();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
            try { if (Directory.Exists(vfsRoot)) Directory.Delete(vfsRoot, true); } catch { }
        }
    }
}
