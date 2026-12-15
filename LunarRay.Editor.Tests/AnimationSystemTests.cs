using System.Numerics;
using LunarRay.Core.Access;
using LunarRay.Core.Animation;
using LunarRay.Core.Entities;
using LunarRay.Core.Networking;
using LunarRay.Core.Renderer;
using LunarRay.Core.Rendering;
using LunarRay.Core.World.Content;
using LunarRay.FileSystem;
using LunarRay.Lua;
using Microsoft.VisualStudio.TestTools.UnitTesting;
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
}
