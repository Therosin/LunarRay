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
using LunarRay.Core;
using LunarRay.Core.Access;
using LunarRay.Core.Entities;
using LunarRay.Core.IO;
using LunarRay.Core.Persistence;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.FileSystem;
using LunarRay.Lua;
using Raylib_cs;

namespace LunarRay.Tests;

[TestClass]
public sealed class AtmosphereAndLightingTests
{
    private readonly List<string> _tempDirs = [];

    [TestInitialize]
    public void Setup() => LuaMainThread.MarkMainThread();

    [TestCleanup]
    public void Cleanup()
    {
        LuaFSBinder.ClearMountedVFS();
        foreach (var d in _tempDirs)
        {
            try
            {
                if (Directory.Exists(d))
                    Directory.Delete(d, recursive: true);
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

    private static (string ScriptsPath, string AssetsPath) MountPackageVfs()
    {
        string scriptsPath = TestPaths.FindScriptsPath();
        string assetsPath = Path.Combine(Directory.GetParent(scriptsPath)!.FullName, "Assets");
        LuaFSBinder.ClearMountedVFS();
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsPath));
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));
        return (scriptsPath, assetsPath);
    }

    [TestMethod]
    public void AtmosphereManager_TimeOfDay_Overrides_IndependentBudgets_AndPersistenceRoundTrip()
    {
        string dataDir = CreateTempDir("atmo_rt");

        using (var lua = new LuaState())
        {
            var atmo = new AtmosphereManager();
            atmo.BindLua(lua);
            var persistence = new WorldPersistenceService(dataDir, "atmo_world");
            persistence.BindRuntime(null, null, null, null, null, null, lua, null, null, null, atmo);
            persistence.BindLua(lua);

            var res = lua.Global.DoString("""
                Atmosphere.SetTimeOfDay(12.0)
                local noon = Atmosphere.GetState()

                Atmosphere.SetTimeOfDay(0.5)
                local night = Atmosphere.GetState()

                -- Independent shadow & point-light performance budgets
                Atmosphere.SetTimeOfDay(17.5)
                Atmosphere.SetTimeScale(0.05)
                Atmosphere.SetShadowsEnabled(false)
                Atmosphere.SetShadowMapSize(1024)
                Atmosphere.SetShadowDistance(72.0)
                Atmosphere.SetShadowStrength(0.5)
                Atmosphere.SetMaxPointLights(6)
                Atmosphere.SetPointLightDistance(48.0)
                Atmosphere.SetFog({ enabled = true, density = 0.012, heightFalloff = 0.04, baseHeight = 22.0 })

                local cur = Atmosphere.GetState()
                local saved = Save.SaveWorld()
                return noon.sunY, night.starVisibility, cur.shadowsEnabled, cur.shadowMapSize,
                       cur.shadowDistance, cur.maxPointLights, cur.pointLightDistance, cur.fogDensity, saved
            """);

            Assert.IsGreaterThan(0.5, res.Tuple[0].Number, "Noon sun must sit high above horizon.");
            Assert.IsGreaterThan(0.5, res.Tuple[1].Number, "Night sky should reveal stars.");
            Assert.IsFalse(res.Tuple[2].Boolean);
            Assert.AreEqual(1024.0, res.Tuple[3].Number);
            Assert.AreEqual(72.0, res.Tuple[4].Number, 1e-4);
            Assert.AreEqual(6.0, res.Tuple[5].Number);
            Assert.AreEqual(48.0, res.Tuple[6].Number, 1e-4);
            Assert.AreEqual(0.012, res.Tuple[7].Number, 1e-5);
            Assert.IsTrue(res.Tuple[8].Boolean);
        }

        // Fresh session restores saved atmosphere time, shadow, and fog state from world.json
        using (var lua2 = new LuaState())
        {
            var atmo2 = new AtmosphereManager();
            atmo2.BindLua(lua2);
            var persistence2 = new WorldPersistenceService(dataDir, "atmo_world");
            persistence2.BindRuntime(null, null, null, null, null, null, lua2, null, null, null, atmo2);
            Assert.IsTrue(persistence2.LoadWorld("atmo_world", out var err, reloadChunks: false), err);

            Assert.AreEqual(17.5f, atmo2.TimeOfDay, 1e-3f);
            Assert.AreEqual(0.05f, atmo2.TimeScale, 1e-4f);
            Assert.IsFalse(atmo2.ShadowsEnabled);
            Assert.AreEqual(72.0f, atmo2.ShadowDistance, 1e-3f);
            Assert.AreEqual(0.012f, atmo2.FogDensity, 1e-5f);
            Assert.AreEqual(22.0f, atmo2.FogBaseHeight, 1e-3f);
        }
    }

    [TestMethod]
    public void PointLightManager_SupportsNearestNCulling_EntityAttachment_AndLampIOIntegration()
    {
        MountPackageVfs();

        using var lua = new LuaState();
        var content = WorldContentRegistry.LoadFromAssetsVfs(lua);
        var entities = new EntityManager(content, new AccessManager(), null, lua);
        var lights = new PointLightManager();
        lights.AttachEntityManager(entities);
        using var io = new IONetworkManager(entities, entities.Access, lua);

        entities.BindLua(lua);
        lights.BindLua(lua);
        io.BindLua(lua);

        var res = lua.Global.DoString("""
            -- Standalone point lights at varying distances
            local near1 = Lighting.CreatePointLight({ x = 2, y = 1, z = 0, radius = 10, intensity = 2.0, color = { 255, 180, 90 } })
            local near2 = Lighting.CreatePointLight({ x = 5, y = 1, z = 0, radius = 8, intensity = 1.5 })
            local far1  = Lighting.CreatePointLight({ x = 200, y = 1, z = 0, radius = 6, intensity = 2.0 })

            -- Lamp prefab turns on its entity-attached point light when powered via IO
            local sw = Entities.Spawn("switch", 0, 0, 0)
            local lamp = Entities.Spawn("lamp", 3, 0, 0)
            local hasBefore = lamp:HasLight()

            IO.Connect(sw, "out", lamp, "on")
            Entities.Interact(sw, "player:Player01")
            IO.StepTick()
            local hasWhenOn = lamp:HasLight()

            -- Destroying the lamp automatically cleans up its attached point light
            local countBeforeDestroy = Lighting.Count()
            lamp:Destroy()
            local countAfterDestroy = Lighting.Count()

            return near1:IsValid(), far1:IsValid(), hasBefore, hasWhenOn, countBeforeDestroy, countAfterDestroy
        """);

        Assert.IsTrue(res.Tuple[0].Boolean);
        Assert.IsTrue(res.Tuple[1].Boolean);
        Assert.IsFalse(res.Tuple[2].Boolean, "Unpowered lamp should not emit a point light.");
        Assert.IsTrue(res.Tuple[3].Boolean, "Powered lamp must emit a dynamic point light.");
        Assert.AreEqual(4.0, res.Tuple[4].Number);
        Assert.AreEqual(3.0, res.Tuple[5].Number, "Destroying an entity must destroy its attached point light.");

        // Verify nearest-N distance culling and budget cap (cap = 2, maxDistance = 30 => excludes far1 at x=200)
        Span<Vector4> posRad = stackalloc Vector4[4];
        Span<Vector4> colInt = stackalloc Vector4[4];
        int collected = lights.CollectNearest(Vector3.Zero, maxLights: 2, maxDistance: 30f, posRad, colInt);
        Assert.AreEqual(2, collected, "CollectNearest must cull out-of-range lights and respect maxLights budget.");
        Assert.AreEqual(2f, posRad[0].X, 1e-4f);
        Assert.AreEqual(5f, posRad[1].X, 1e-4f);
    }

    [TestMethod]
    public void OctreeMesher_ComputesBakedCornerAo_InInteriorStepCrevice()
    {
        // Build a 4x4x4 octree world with floor blocks at y=0 and a raised step wall block at (1,1,0)
        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        var root = world.Root;
        var stone = new BrushSpec(0, "stone", "stone");
        VoxelModelLoader.SetVoxelAtDepth(root, 4, 2, 0.5f, 0.5f, 0.5f, stone);
        VoxelModelLoader.SetVoxelAtDepth(root, 4, 2, 1.5f, 0.5f, 0.5f, stone);
        VoxelModelLoader.SetVoxelAtDepth(root, 4, 2, 1.5f, 1.5f, 0.5f, stone);

        var mesh = OctreeMesher.GenerateMesh(root, Vector3.Zero, 4f, 2, static _ => false);

        float minAo = 1f;
        float maxAo = 0f;
        foreach (var aoList in mesh.VertexAoByMaterial.Values)
        {
            for (int i = 0; i < aoList.Count; i++)
            {
                minAo = MathF.Min(minAo, aoList[i]);
                maxAo = MathF.Max(maxAo, aoList[i]);
            }
        }

        Assert.AreEqual(1.0f, maxAo, 1e-4f, "Open exposed corners must retain 1.0 AO.");
        Assert.IsLessThan(0.90f, minAo, "Interior step corners adjacent to solid occluders must darken via baked vertex AO.");
    }

    [TestMethod]
    public void LayeredTextureCompositor_SupportsBlankBaseOverlayOnlyCutoutBlocks()
    {
        // Create a self-contained temp Assets VFS with a half-transparent cutout PNG overlay (no external texture dependency)
        string assetsDir = CreateTempDir("blank_cutout_assets");
        string texPath = Path.Combine(assetsDir, "grate.png");
        var img = Raylib.GenImageColor(8, 8, new Color((byte)0, (byte)0, (byte)0, (byte)0));
        Raylib.ImageDrawRectangle(ref img, 0, 0, 4, 8, new Color((byte)90, (byte)190, (byte)80, (byte)255));
        Raylib.ExportImage(img, texPath);
        Raylib.UnloadImage(img);

        LuaFSBinder.ClearMountedVFS();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsDir));

        var registry = new WorldContentRegistry();
        registry.RegisterBlock(new BlockDefinition
        {
            Id = "blank_grate",
            Name = "Blank Cutout Base",
            Opacity = "cutout",
        });
        registry.RegisterCover(new CoverDefinition
        {
            Id = "grate_overlay",
            Name = "Grate Overlay",
            Overlay = new FaceTextureSet { All = "grate.png" },
        });

        using var compositor = new LayeredTextureCompositor();
        string key = LayeredTextureCompositor.ComposeKey("blank_grate", null, "grate_overlay", null, OctreeFace.Front);
        Assert.IsTrue(compositor.TryComposeTileRgba32(key, registry, 32, out var rgba), "Overlay-only blank-base cutout block must composite cleanly.");
        Assert.HasCount(32 * 32 * 4, rgba);

        bool hasTransparent = false;
        bool hasOpaque = false;
        for (int i = 3; i < rgba.Length; i += 4)
        {
            if (rgba[i] == 0) hasTransparent = true;
            if (rgba[i] > 200) hasOpaque = true;
        }
        Assert.IsTrue(hasTransparent, "Blank-base regions uncovered by overlay must remain alpha=0.");
        Assert.IsTrue(hasOpaque, "Overlay pixels must composite onto the transparent canvas cleanly.");
    }

    [TestMethod]
    public void ShadowMapRenderer_BuildSnappedLightCamera_StaysStableWithinTexelCell()
    {
        var sun = Vector3.Normalize(new Vector3(0.45f, 0.80f, 0.35f));
        var camA = ShadowMapRenderer.BuildSnappedLightCamera(new Vector3(10.01f, 30f, 10.01f), sun, 110f, 2048);
        var camB = ShadowMapRenderer.BuildSnappedLightCamera(new Vector3(10.02f, 30f, 10.02f), sun, 110f, 2048);

        Assert.AreEqual(CameraProjection.Orthographic, camA.Projection);
        Assert.AreEqual(220f, camA.FovY, 1e-4f);
        Assert.IsLessThan(0.15f, Vector3.Distance(camA.Target, camB.Target));
    }

    [TestMethod]
    public void AtmosphereConsoleCommands_RegisterAndModifyAtmosphereCleanly()
    {
        MountPackageVfs();
        using var lua = new LuaState();
        var atmo = new AtmosphereManager();
        atmo.BindLua(lua);

        var res = lua.Global.DoString("""
            Script.LoadScriptFolder("Commands")
            local CM = require("Core.Command.Manager")
            local hasTime = CM.Find("time") ~= nil
            local hasShadows = CM.Find("shadows") ~= nil
            local hasFog = CM.Find("fog") ~= nil
            CM.Execute("time dusk")
            CM.Execute("shadows dist 80")
            CM.Execute("fog density 0.015")
            return hasTime, hasShadows, hasFog, Atmosphere.GetTimeOfDay(), Atmosphere.GetShadowDistance(), Atmosphere.GetState().fogDensity
        """);

        Assert.IsTrue(res.Tuple[0].Boolean);
        Assert.IsTrue(res.Tuple[1].Boolean);
        Assert.IsTrue(res.Tuple[2].Boolean);
        Assert.AreEqual(17.75, res.Tuple[3].Number, 1e-3);
        Assert.AreEqual(80.0, res.Tuple[4].Number, 1e-3);
        Assert.AreEqual(0.015, res.Tuple[5].Number, 1e-5);
    }

    [TestMethod]
    public void LoadWorld_ClearsPreviousWorldManualAtmosphereOverrides_AndRuntimeFogOverridesStartupSetting()
    {
        string dataDir = CreateTempDir("atmo_override_clear");
        using var lua = new LuaState();

        var startupSettings = EngineSettings.Default with { FogEnabled = false };
        var atmo = new AtmosphereManager(startupSettings);
        var lights = new PointLightManager();
        atmo.BindLua(lua);
        lights.BindLua(lua);
        var persistence = new WorldPersistenceService(dataDir, "world_b");
        persistence.BindRuntime(null, null, null, null, null, null, lua, null, null, null, atmo, lights);
        persistence.BindLua(lua);

        // Save world_b with default automatic lighting at noon and fog enabled
        atmo.SetTimeOfDay(12.0f);
        atmo.FogEnabled = true;
        Assert.IsTrue(persistence.SaveWorld(out var errSave), errSave);

        // Switch into world_a with manual crimson sun/sky/fog overrides, fog disabled, and a standalone point light
        lua.Global.DoString("""
            Atmosphere.SetSun({ color = { 255, 10, 10 }, intensity = 2.5 })
            Atmosphere.SetSky({ zenith = { 255, 0, 0 }, horizon = { 200, 20, 20 } })
            Atmosphere.SetFog({ enabled = false, color = { 255, 0, 0 } })
            Lighting.CreatePointLight({ x = 5, y = 2, z = 5, radius = 12, intensity = 2.0 })
        """);
        Assert.IsNotNull(atmo.SunColorOverride);
        Assert.IsNotNull(atmo.SkyZenithOverride);
        Assert.IsNotNull(atmo.FogColorOverride);
        Assert.IsFalse(atmo.Evaluate().FogEnabled);
        Assert.AreEqual(1, lights.Count);

        // Load world_b: all manual overrides and standalone point lights from world_a must be cleared
        Assert.IsTrue(persistence.LoadWorld("world_b", out var errLoad, reloadChunks: false), errLoad);
        Assert.IsNull(atmo.SunColorOverride, "Loading a new world must clear previous sun overrides.");
        Assert.IsNull(atmo.SkyZenithOverride, "Loading a new world must clear previous sky overrides.");
        Assert.IsNull(atmo.FogColorOverride, "Loading a new world must clear previous fog color overrides.");
        Assert.AreEqual(0, lights.Count, "Loading a world must clear standalone point lights from the previous world.");
        Assert.IsTrue(atmo.Evaluate().FogEnabled, "Loaded world fog=true must override startup fog_enabled=false.");

        // Confirm streamer's FogEnabled syncs with runtime atmosphere fog toggle even after startup fog_enabled=false
        var streamer = new OctreeChunkStreamer();
        streamer.ApplyEngineSettings(startupSettings);
        Assert.IsFalse(streamer.FogEnabled);
        streamer.UpdateAtmosphere(Vector3.Zero, atmo.Evaluate(), null, null);
        Assert.IsTrue(streamer.FogEnabled, "UpdateAtmosphere must let runtime Atmosphere fog=true override startup fog_enabled=false.");
    }
}
