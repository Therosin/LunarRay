using System.Numerics;
using LunarRay.Core.Access;
using LunarRay.Core.Entities;
using LunarRay.Core.Renderer;
using LunarRay.Core.World.Content;
using LunarRay.FileSystem;
using LunarRay.Lua;
using MoonSharp.Interpreter;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class EntityEffectsTests
{
    [TestInitialize]
    public void Setup()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", TestLua.ScriptsRoot));
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", TestLua.AssetsRoot));
    }

    [TestMethod]
    public void PrefabYamlEffectsAndLightSpawnAndLuaControlsWork()
    {
        const string yaml = """
            id: arcane_brazier
            name: Arcane Brazier
            kind: entity
            effects:
              - id: flame
                type: fire
                offset: [0.0, 0.8, 0.0]
                width: 0.45
                height: 0.90
                intensity: 0.8
                enabled: true
                colors:
                  core: "#180B30"
                  mid: "#6428B8"
                  tip: "#B76CFF"
            light:
              color: "#7020D0"
              radius: 8.0
              intensity: 0.6
              offset: [0.0, 0.9, 0.0]
              enabled: true
              staticLevel: 10
            """;

        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build();
        var prefab = deserializer.Deserialize<PrefabDefinition>(yaml);
        Assert.IsNotNull(prefab);

        var registry = new WorldContentRegistry();
        registry.RegisterPrefab(prefab);

        using var lua = new LuaState();
        var access = new AccessManager();
        var pointLights = new PointLightManager();
        var entities = new EntityManager(registry, access, lua: lua)
        {
            PointLights = pointLights,
        };
        entities.BindLua(lua);
        access.BindLua(lua, entities);
        pointLights.BindLua(lua);

        var brazier = entities.Spawn("arcane_brazier", new Vector3(4f, 10f, 4f), customId: "brazier_1");
        Assert.IsTrue(brazier.VisualEffects.TryGetValue("flame", out var flame));
        Assert.AreEqual("fire", flame.Type);
        Assert.AreEqual(0.45f, flame.Width, 0.001f);
        Assert.AreEqual(0.90f, flame.Height, 0.001f);
        Assert.AreEqual(0.8f, flame.Intensity, 0.001f);
        Assert.AreEqual(new Vector3(0f, 0.8f, 0f), flame.Offset);
        Assert.IsTrue(flame.Enabled);
        Assert.AreEqual(0x18 / 255f, flame.CoreColor.X, 0.01f);
        Assert.AreEqual(0x64 / 255f, flame.MidColor.X, 0.01f);
        Assert.AreEqual(0xB7 / 255f, flame.TipColor.X, 0.01f);

        Assert.IsTrue(pointLights.HasEntityLight(brazier.EntityId));
        var light = pointLights.GetAttachedLights(brazier.EntityId).Single();
        Assert.AreEqual(8.0f, light.Radius, 0.01f);
        Assert.AreEqual(0.6f, light.Intensity, 0.01f);
        Assert.AreEqual(0x70 / 255f, light.Color.X, 0.01f);
        Assert.AreEqual(0x20 / 255f, light.Color.Y, 0.01f);
        Assert.AreEqual(0xD0 / 255f, light.Color.Z, 0.01f);

        lua.Global.SetValue("brazierId", DynValue.NewString(brazier.EntityId));
        lua.Global.DoString("""
            local ent = Entities.Get(brazierId)
            assert(ent:HasEffect("flame"))
            assert(ent:SetEffectEnabled("flame", false))
            assert(ent:SetEffect("ember", {
                type = "fire",
                offset = { 0.1, 0.4, 0.0 },
                width = 0.25,
                height = 0.35,
                intensity = 0.9,
                colors = { core = "#FFFFFF", mid = "#40E0D0", tip = "#006688" },
            }))
            assert(ent:HasEffect("ember"))
            assert(ent:SetLight({ color = "#40E0D0", radius = 11.0, intensity = 1.2, offset = { 0, 1.0, 0 } }))
            """);

        Assert.IsFalse(brazier.VisualEffects["flame"].Enabled);
        Assert.IsTrue(brazier.VisualEffects.TryGetValue("ember", out var ember));
        Assert.AreEqual(0.25f, ember.Width, 0.001f);
        Assert.AreEqual(11.0f, light.Radius, 0.01f);

        lua.Global.DoString("""
            local ent = Entities.Get(brazierId)
            assert(ent:RemoveEffect("ember"))
            assert(not ent:HasEffect("ember"))
            """);
        Assert.IsFalse(brazier.VisualEffects.ContainsKey("ember"));

        Assert.IsTrue(entities.Destroy(brazier.EntityId));
        Assert.IsFalse(pointLights.HasEntityLight(brazier.EntityId));
    }

    [TestMethod]
    public void PlaceableTorchPrefabLoadsFromAssetsAndTogglesViaInteract()
    {
        using var lua = new LuaState();
        var registry = WorldContentRegistry.LoadFromAssetsVfs(lua);
        Assert.IsTrue(registry.Prefabs.TryGetValue("torch", out var torchPrefab), "Assets/Prefabs/torch.yml not loaded");
        Assert.IsTrue(torchPrefab.Effects.Count > 0, "torch prefab should define flame effect");
        Assert.IsNotNull(torchPrefab.Light, "torch prefab should define light");

        var access = new AccessManager();
        var pointLights = new PointLightManager();
        var entities = new EntityManager(registry, access, lua: lua)
        {
            PointLights = pointLights,
        };
        entities.BindLua(lua);
        access.BindLua(lua, entities);
        pointLights.BindLua(lua);

        var torch = entities.Spawn("torch", new Vector3(1f, 2f, 3f), customId: "torch_1");
        Assert.IsTrue(torch.VisualEffects.TryGetValue("flame", out var flame));
        Assert.IsTrue(flame.Enabled);
        Assert.IsTrue(pointLights.HasEntityLight(torch.EntityId));
        var light = pointLights.GetAttachedLights(torch.EntityId).Single();
        Assert.IsTrue(light.Enabled);

        Assert.IsTrue(entities.Interact(torch.EntityId, "player:Player01", out _));
        Assert.IsFalse(flame.Enabled);
        Assert.IsFalse(light.Enabled);

        Assert.IsTrue(entities.Interact(torch.EntityId, "player:Player01", out _));
        Assert.IsTrue(flame.Enabled);
        Assert.IsTrue(light.Enabled);
    }
}
