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

using System.IO.Compression;
using System.Numerics;
using LunarRay.Core;
using LunarRay.Core.Access;
using LunarRay.Core.Entities;
using LunarRay.Core.IO;
using LunarRay.Core.Persistence;
using LunarRay.Core.Sandbox;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.Core.World.Streaming;
using LunarRay.FileSystem;
using LunarRay.Lua;
using Raylib_cs;

namespace LunarRay.Tests;

[TestClass]
public sealed class WorldPersistenceTests
{
    private readonly List<string> _tempDirs = [];

    [TestInitialize]
    public void Setup() => LuaMainThread.MarkMainThread();

    [TestCleanup]
    public void Cleanup()
    {
        LuaFSBinder.ClearMountedVFS();
        foreach (var dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // Ignore transient file locks during cleanup
            }
        }
        _tempDirs.Clear();
    }

    private string CreateTempDir(string prefix)
    {
        string path = Path.Combine(Path.GetTempPath(), $"LunarRay_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        _tempDirs.Add(path);
        return path;
    }

    [TestMethod]
    public void StorageSettings_ParsesTomlAndResolvesPortableAndProfileTokens()
    {
        var settings = EngineSettings.LoadFromToml("""
            [storage]
            data_dir = "custom_saves"
            world_id = "moon_base"
            initial_data_prefix = "StarterPack"
            save_on_exit = false
            autosave_interval_seconds = 45
        """);

        Assert.AreEqual("custom_saves", settings.DataDir);
        Assert.AreEqual("moon_base", settings.WorldId);
        Assert.AreEqual("StarterPack", settings.InitialDataPrefix);
        Assert.IsFalse(settings.SaveOnExit);
        Assert.AreEqual(45, settings.AutosaveIntervalSeconds);

        string baseDir = CreateTempDir("base");
        Assert.AreEqual(Path.GetFullPath(Path.Combine(baseDir, "custom_saves")), settings.ResolveDataDirectory(baseDir));

        string appDataPath = EngineSettings.ResolveStoragePath("{AppData}/LunarRayTest");
        StringAssert.EndsWith(appDataPath, Path.Combine("LunarRayTest"));
        Assert.IsTrue(Path.IsPathRooted(appDataPath));

        string homePath = EngineSettings.ResolveStoragePath("{UserHome}/.lunarray_test");
        Assert.IsTrue(Path.IsPathRooted(homePath));
        StringAssert.EndsWith(homePath, ".lunarray_test");
    }

    [TestMethod]
    public void OctreeBinaryCodec_RoundTripsLayeredVoxelsFluidsGeometryAndFaceMaterialsLosslessly()
    {
        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        world.Root.Subdivide();

        var c0 = world.Root.GetChildOrThrow(0);
        c0.ForceLeafState(OctreeCellState.Solid);
        c0.SetLayeredState("stone", "copper", "grass", "wet", fluidLevel: 0, submergedFluidId: "water");
        c0.AddFaceOffset(OctreeFace.Top, -0.25f);
        c0.AddCornerDisplacement(OctreeCorner.TopLeftFront, new Vector3(0.125f, -0.125f, 0.25f));
        c0.SetFaceMaterial(OctreeFace.Left, "wood");
        c0.SetFaceMaterial(OctreeFace.Right, "cobble");

        var c3 = world.Root.GetChildOrThrow(3);
        c3.Subdivide();
        var sub = c3.GetChildOrThrow(5);
        sub.ForceLeafState(OctreeCellState.Solid);
        sub.SetLayeredState("water", fluidLevel: 4);

        byte[] encoded = OctreeBinaryCodec.Serialize(world);
        Assert.IsGreaterThan(6, encoded.Length);

        var decoded = OctreeBinaryCodec.Deserialize(encoded);
        Assert.AreEqual(world.ComputeDeterministicStateHash(), decoded.ComputeDeterministicStateHash());

        var d0 = decoded.Root.GetChildOrThrow(0);
        Assert.AreEqual(OctreeNodeKind.Solid, d0.Kind);
        Assert.AreEqual("stone", d0.BlockId);
        Assert.AreEqual("copper", d0.ResourceId);
        Assert.AreEqual("grass", d0.CoverId);
        Assert.AreEqual("wet", d0.EffectId);
        Assert.AreEqual("water", d0.SubmergedFluidId);
        Assert.AreEqual(-0.25f, d0.GetFaceOffset(OctreeFace.Top), 1e-5f);
        Assert.AreEqual(new Vector3(0.125f, -0.125f, 0.25f), d0.GetCornerDisplacement(OctreeCorner.TopLeftFront));
        Assert.AreEqual("wood", d0.GetFaceMaterial(OctreeFace.Left));
        Assert.AreEqual("cobble", d0.GetFaceMaterial(OctreeFace.Right));
        Assert.IsNull(d0.GetFaceMaterial(OctreeFace.Front));

        var dSub = decoded.Root.GetChildOrThrow(3).GetChildOrThrow(5);
        Assert.AreEqual("water", dSub.BlockId);
        Assert.AreEqual((byte)4, dSub.FluidLevel);

        Assert.AreEqual(OctreeNodeKind.Empty, decoded.Root.GetChildOrThrow(7).Kind);
    }

    [TestMethod]
    public void LoadFromAssetsVfs_SkipsInvalidAiYamlAndLoadsOtherEntries()
    {
        string assets = CreateTempDir("ai_catalogs");
        string situations = Directory.CreateDirectory(Path.Combine(assets, "AI", "Situations")).FullName;
        string dialogue = Directory.CreateDirectory(Path.Combine(assets, "AI", "Dialogue")).FullName;
        File.WriteAllText(Path.Combine(situations, "01_bad.yml"), "situations: [");
        File.WriteAllText(Path.Combine(situations, "02_valid.yml"), "situations:\n  - id: good_situation");
        // The catalog parse ignores priority, but the single pool parse must reject it.
        File.WriteAllText(Path.Combine(dialogue, "01_bad.yml"), "id: bad_pool\npriority: invalid");
        File.WriteAllText(Path.Combine(dialogue, "02_valid.yml"), "id: good_pool");
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assets));

        var content = WorldContentRegistry.LoadFromAssetsVfs();

        Assert.IsTrue(content.Situations.ContainsKey("good_situation"));
        Assert.IsTrue(content.DialoguePools.ContainsKey("good_pool"));
        Assert.IsFalse(content.DialoguePools.ContainsKey("bad_pool"));
    }

    [TestMethod]
    public void FullWorldRoundTrip_PersistsEntitiesGridsAccessIOSandboxesGameKeysAndPlayer()
    {
        string dataDir = CreateTempDir("roundtrip_data");
        string scriptsPath = TestPaths.FindScriptsPath();
        string assetsPath = Path.Combine(Directory.GetParent(scriptsPath)!.FullName, "Assets");

        // --- Session 1: Create devices, buildable grid, attached child, wires, sandbox program, GameKeys, and save ---
        string swId, pbId, lampId, gridId, customId;
        {
            LuaFSBinder.ClearMountedVFS();
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsPath));
            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));

            using var lua = new LuaState();
            var content = WorldContentRegistry.LoadFromAssetsVfs(lua);
            content.RegisterPrefab(new PrefabDefinition
            {
                Id = "custom_beacon",
                Name = "Custom Beacon",
                Kind = "entity",
                Solid = true,
                Script = new ScriptSpec
                {
                    Source = """
                        function on_spawn(ctx)
                            ctx.state.hits = 0
                        end
                        function on_save(ctx)
                            return { secret = "moon_" .. tostring(ctx.state.hits) }
                        end
                        function on_load(ctx, data)
                            ctx.state.loadedSecret = data and data.secret or "missing"
                        end
                    """,
                },
            }, lua);

            var access = new AccessManager();
            var entities = new EntityManager(content, access, null, lua);
            using var io = new IONetworkManager(entities, access, lua);
            using var sandboxes = new SandboxManager(entities, io);
            var gameKeys = new GameKeyRegistry();
            var player = new PlayerNode("Player01") { Position = new Vector3(42.5f, 71.25f, -18.75f), Yaw = 1.2f, Pitch = -0.3f };

            entities.BindLua(lua);
            access.BindLua(lua, entities);
            io.BindLua(lua);
            sandboxes.BindLua(lua);
            gameKeys.BindLua(lua);

            var persistence = new WorldPersistenceService(dataDir, "alpha");
            persistence.BindRuntime(null, entities, io, sandboxes, player, gameKeys, lua);
            persistence.BindLua(lua);

            var sw = entities.Spawn("switch", new Vector3(0, 10, 0), yawDeg: 90f, ownerId: "player:Player01");
            var pb = entities.Spawn("programmable_block", new Vector3(2, 10, 0), ownerId: "player:Player01");
            var lamp = entities.Spawn("lamp", new Vector3(4, 10, 0), ownerId: "player:Player01");
            swId = sw.EntityId;
            pbId = pb.EntityId;
            lampId = lamp.EntityId;

            // Grant custom access & group on lamp
            lamp.Access.AccessGroup = "station_core";
            lamp.Access.Grant("player:Friend02", ActorPermission.Operate);

            // Wire switch -> pb -> lamp + subscribe & silence channel
            Assert.IsTrue(io.TryConnect(swId, "out", pbId, "in1", out _, out _));
            Assert.IsTrue(io.TryConnect(pbId, "out1", lampId, "on", out _, out _));
            Assert.IsTrue(io.Subscribe(pbId, "telemetry"));
            io.SilenceChannel("noisy_alerts");

            // Load custom program & persistent memory into programmable block
            var vm = sandboxes.Get($"pb_{pbId}")!;
            var loadRes = vm.Load("""
                function on_input(port, value)
                    if port == "in1" then
                        local count = (memory.get("toggles") or 0) + 1
                        memory.set("toggles", count)
                        io.write("out1", value)
                    end
                end
            """);
            Assert.IsTrue(loadRes.Ok, loadRes.ErrorMessage);
            // Flip switch ON once -> memory.toggles becomes 1 and lamp lights
            Assert.IsTrue(entities.Interact(swId, "player:Player01", out _));
            io.StepTick();
            io.StepTick();
            Assert.IsTrue(lamp.IsEmissive);
            Assert.AreEqual(1.0, vm.GetMemoryValue("toggles").NumberValue);

            // Buildable voxel grid with an extra block and attached custom_beacon
            var grid = entities.SpawnBuildableGrid("stone", new Vector3(10, 10, 10), ownerId: "player:Player01");
            gridId = grid.EntityId;
            var neighborCell = new VoxelGridCell(grid.VoxelGrid!.AnchorCell.X + 1, grid.VoxelGrid.AnchorCell.Y, grid.VoxelGrid.AnchorCell.Z);
            Assert.IsTrue(entities.PlaceGridVoxel(grid, neighborCell, "wood"));
            var beacon = entities.Spawn("custom_beacon", new Vector3(10, 11, 10), ownerId: "player:Player01");
            customId = beacon.EntityId;
            beacon.StateTable!["hits"] = 7;
            Assert.IsTrue(entities.AttachToGrid(beacon, grid, neighborCell));

            // GameKeys (Normal, Burned, Consumed)
            gameKeys.GetOrCreate("quest_stage", 3.0, "Active stage");
            var burned = gameKeys.GetOrCreate("boss_defeated", true);
            Assert.IsTrue(burned.TryBurn<object?>(null, out _, out _));
            var consumed = gameKeys.GetOrCreate("one_time_key", "vault_pass");
            Assert.IsTrue(consumed.TryConsume<object?>(null, out _, out _, out _));

            // Save via Lua Save.SaveWorld()
            var saveRes = lua.Global.DoString("return Save.SaveWorld()");
            Assert.IsTrue(saveRes.Tuple[0].Boolean, saveRes.Tuple[1].String);
            Assert.IsTrue(File.Exists(persistence.GetWorldMetadataPath()));
            Assert.IsTrue(File.Exists(persistence.GetEntitiesPath()));
            Assert.IsTrue(File.Exists(persistence.GetIOPath()));
            Assert.IsTrue(File.Exists(persistence.GetSandboxesPath()));
            Assert.IsTrue(File.Exists(persistence.GetGameKeysPath()));
        }

        // --- Session 2: Fresh runtime loads world 'alpha' and verifies every restored subsystem works live ---
        {
            LuaFSBinder.ClearMountedVFS();
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsPath));
            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));

            using var lua = new LuaState();
            var content = WorldContentRegistry.LoadFromAssetsVfs(lua);
            content.RegisterPrefab(new PrefabDefinition
            {
                Id = "custom_beacon",
                Name = "Custom Beacon",
                Kind = "entity",
                Solid = true,
                Script = new ScriptSpec
                {
                    Source = """
                        function on_spawn(ctx)
                            ctx.state.hits = 0
                        end
                        function on_save(ctx)
                            return { secret = "moon_" .. tostring(ctx.state.hits) }
                        end
                        function on_load(ctx, data)
                            ctx.state.loadedSecret = data and data.secret or "missing"
                        end
                    """,
                },
            }, lua);

            var access = new AccessManager();
            var entities = new EntityManager(content, access, null, lua);
            using var io = new IONetworkManager(entities, access, lua);
            using var sandboxes = new SandboxManager(entities, io);
            var gameKeys = new GameKeyRegistry();
            var player = new PlayerNode("Player01");

            entities.BindLua(lua);
            access.BindLua(lua, entities);
            io.BindLua(lua);
            sandboxes.BindLua(lua);
            gameKeys.BindLua(lua);

            var persistence = new WorldPersistenceService(dataDir, "alpha");
            persistence.BindRuntime(null, entities, io, sandboxes, player, gameKeys, lua);
            persistence.BindLua(lua);

            Assert.IsTrue(persistence.LoadWorld("alpha", out var loadErr, reloadChunks: false), loadErr);

            // Player restored
            Assert.AreEqual(42.5f, player.Position.X, 1e-4f);
            Assert.AreEqual(71.25f, player.Position.Y, 1e-4f);
            Assert.AreEqual(-18.75f, player.Position.Z, 1e-4f);
            Assert.AreEqual(1.2f, player.Yaw, 1e-4f);

            // Entities, access, grid, attachment, and custom on_save/on_load restored
            Assert.IsTrue(entities.TryGet(lampId, out var lamp));
            Assert.IsTrue(lamp.IsEmissive);
            Assert.AreEqual("station_core", lamp.Access.AccessGroup);
            Assert.IsTrue(access.Can("player:Friend02", lamp, ActorPermission.Operate));

            Assert.IsTrue(entities.TryGet(gridId, out var grid));
            Assert.AreEqual(2, grid.VoxelGrid!.OccupiedCellCount);

            Assert.IsTrue(entities.TryGet(customId, out var beacon));
            Assert.AreEqual(gridId, beacon.ParentGrid?.EntityId);
            Assert.AreEqual("moon_7", beacon.StateTable!.Get("loadedSecret").String);

            // IO wires, subscriptions, silenced channels restored
            Assert.AreEqual(2, io.WireCount);
            CollectionAssert.Contains(io.GetSubscriptions(pbId).ToArray(), "telemetry");
            Assert.IsTrue(io.IsChannelSilenced("noisy_alerts"));

            // Sandbox memory & custom program restored and live-wired!
            var vm = sandboxes.Get($"pb_{pbId}");
            Assert.IsNotNull(vm);
            Assert.AreEqual(1.0, vm.GetMemoryValue("toggles").NumberValue);

            // Flip restored switch OFF -> restored programmable block toggles memory to 2 and turns restored lamp OFF!
            Assert.IsTrue(entities.Interact(swId, "player:Player01", out _));
            io.StepTick();
            io.StepTick();
            Assert.IsFalse(lamp.IsEmissive, "Restored switch -> programmable_block -> lamp circuit must stay live after load.");
            Assert.AreEqual(2.0, vm.GetMemoryValue("toggles").NumberValue);

            // GameKeys restored with exact lifecycle states
            Assert.AreEqual(3.0, Convert.ToDouble(gameKeys.Get("quest_stage")!.GetValue()));
            Assert.AreEqual(GameKeyState.Burned, gameKeys.Get("boss_defeated")!.State);
            Assert.AreEqual(GameKeyState.Consumed, gameKeys.Get("one_time_key")!.State);

            // Save console commands load cleanly
            var cmdRes = lua.Global.DoString("""
                Script.LoadScriptFolder("Commands")
                local CM = require("Core.Command.Manager")
                return CM.Find("save") ~= nil, CM.Find("load") ~= nil, CM.Find("newgame") ~= nil
            """);
            Assert.IsTrue(cmdRes.Tuple[0].Boolean);
            Assert.IsTrue(cmdRes.Tuple[1].Boolean);
            Assert.IsTrue(cmdRes.Tuple[2].Boolean);
        }
    }

    [TestMethod]
    public void InitialData_MaterializesFromZipOnFirstBoot_SurvivesUpdates_AndResetsOnNewGameWithoutTouchingOtherWorlds()
    {
        string tempRoot = CreateTempDir("initial_data");
        string initialSourceDir = Path.Combine(tempRoot, "pkg_source");
        string dataDir = Path.Combine(tempRoot, "writable_data");
        string assetsZipPath = Path.Combine(tempRoot, "Assets.zip");

        // Build an authored initial world + custom quest file inside Assets.zip under InitialData/
        string initialWorldDir = Path.Combine(initialSourceDir, "InitialData", "worlds", "default");
        Directory.CreateDirectory(initialWorldDir);
        Directory.CreateDirectory(Path.Combine(initialSourceDir, "InitialData", "quests"));

        File.WriteAllText(Path.Combine(initialWorldDir, "world.json"), """
            {
              "formatVersion": 1,
              "worldId": "default",
              "seed": 9001,
              "worldHeight": 256,
              "seaLevel": 85,
              "chunkDepth": 4,
              "biomeRegionSize": 256,
              "organicBiomeBlending": true
            }
            """);
        File.WriteAllText(Path.Combine(initialSourceDir, "InitialData", "quests", "intro.txt"), "initial_quest_v1");

        // Include a pre-edited chunk inside InitialData/worlds/default/chunks/c_0_0_0.lrch
        var authoredChunk = new EditableOctreeWorld(OctreeCellState.Empty);
        authoredChunk.Root.ForceLeafState(OctreeCellState.Solid);
        authoredChunk.Root.SetBlockId("gold");
        OctreeBinaryCodec.SaveToFileAtomic(Path.Combine(initialWorldDir, "chunks", "c_0_0_0.lrch"), authoredChunk);

        ZipFile.CreateFromDirectory(initialSourceDir, assetsZipPath);

        // Mount Assets.zip via VirtualFileSystem (loose folder intentionally absent — purely zip-backed!)
        var zipVfs = new VirtualFileSystem("assets", Path.Combine(tempRoot, "nonexistent_loose"), assetsZipPath);

        var persistence = new WorldPersistenceService(dataDir, "default", "InitialData", () => zipVfs);
        Assert.IsTrue(persistence.HasInitialData());

        // 1. First boot materializes InitialData from Assets.zip into data/
        int firstBootCopied = persistence.EnsureInitialDataOnFirstBoot();
        Assert.AreEqual(3, firstBootCopied);
        Assert.AreEqual(9001, persistence.TryReadWorldMetadata()!.Seed);
        Assert.AreEqual("initial_quest_v1", File.ReadAllText(Path.Combine(dataDir, "quests", "intro.txt")));
        var loadedChunk = persistence.TryLoadChunk(new OctreeChunkCoord(0, 0, 0));
        Assert.IsNotNull(loadedChunk);
        Assert.AreEqual("gold", loadedChunk.Root.BlockId);

        // 2. Player edits the chunk & creates a separate second world 'creative'
        var playerChunk = new EditableOctreeWorld(OctreeCellState.Empty);
        playerChunk.Root.ForceLeafState(OctreeCellState.Solid);
        playerChunk.Root.SetBlockId("wood");
        persistence.SaveChunk(new OctreeChunkCoord(0, 0, 0), playerChunk);
        File.WriteAllText(Path.Combine(dataDir, "quests", "intro.txt"), "player_progress");

        string otherWorldMeta = persistence.GetWorldMetadataPath("creative");
        Directory.CreateDirectory(Path.GetDirectoryName(otherWorldMeta)!);
        File.WriteAllText(otherWorldMeta, "{\"worldId\":\"creative\",\"seed\":42}");

        // 3. Second ordinary launch MUST NOT overwrite player progress from InitialData
        int secondBootCopied = persistence.EnsureInitialDataOnFirstBoot();
        Assert.AreEqual(0, secondBootCopied);
        Assert.AreEqual("wood", persistence.TryLoadChunk(new OctreeChunkCoord(0, 0, 0))!.Root.BlockId);
        Assert.AreEqual("player_progress", File.ReadAllText(Path.Combine(dataDir, "quests", "intro.txt")));

        // 4. Explicit NewGame("default") cleanly resets 'default' back to InitialData WITHOUT touching 'creative'
        Assert.IsTrue(persistence.NewGame("default", out var err), err);
        Assert.AreEqual("gold", persistence.TryLoadChunk(new OctreeChunkCoord(0, 0, 0))!.Root.BlockId);
        Assert.AreEqual("initial_quest_v1", File.ReadAllText(Path.Combine(dataDir, "quests", "intro.txt")));
        Assert.IsTrue(File.Exists(otherWorldMeta), "NewGame('default') must never clobber other saved worlds.");
        CollectionAssert.AreEquivalent(new[] { "creative", "default" }, persistence.ListWorlds().ToArray());
    }

    [TestMethod]
    public void ChunkStreamerPersistence_SavesOnlyEditedChunksAndReloadsFromDisk()
    {
        string dataDir = CreateTempDir("chunk_stream_data");
        var persistence = new WorldPersistenceService(dataDir, "chunk_test");

        var streamer = new OctreeChunkStreamer
        {
            ChunkResolution = 16,
            CellSize = 1f,
            ChunkPersistenceLoader = persistence.TryLoadChunk,
            ChunkPersistenceSaver = persistence.SaveChunk,
        };

        // Edit a single voxel in EditableWorld (single-chunk mode uses coord 0,0,0)
        Assert.IsTrue(streamer.TrySetSolidBlockAt(3, 4, 5, "wood"));
        Assert.AreEqual(1, streamer.UnsavedChunkCount);

        int flushed = streamer.FlushUnsavedChunks();
        Assert.AreEqual(1, flushed);
        Assert.AreEqual(0, streamer.UnsavedChunkCount);

        string chunksDir = Path.Combine(persistence.ActiveWorldDirectory, "chunks");
        var chunkFiles = Directory.GetFiles(chunksDir, "*.lrch");
        Assert.HasCount(1, chunkFiles, "Only the single edited chunk should be written to disk.");

        var reloaded = persistence.TryLoadChunk(new OctreeChunkCoord(0, 0, 0));
        Assert.IsNotNull(reloaded);
        Assert.AreEqual(streamer.EditableWorld.ComputeDeterministicStateHash(), reloaded.ComputeDeterministicStateHash());
    }

    [TestMethod]
    public void LoadWorld_AppliesCompleteTargetGenerationConfigAndDropsStaleInFlightChunks()
    {
        string dataDir = CreateTempDir("switch_world_data");

        // Pre-author a target world 'beta' with completely different generation parameters than startup defaults
        var persistence = new WorldPersistenceService(dataDir, "default");
        string betaMetaPath = persistence.GetWorldMetadataPath("beta");
        Directory.CreateDirectory(Path.GetDirectoryName(betaMetaPath)!);
        File.WriteAllText(betaMetaPath, """
            {
              "formatVersion": 1,
              "worldId": "beta",
              "seed": 7777,
              "worldHeight": 320,
              "seaLevel": 110,
              "chunkDepth": 5,
              "biomeRegionSize": 512,
              "organicBiomeBlending": false
            }
            """);

        var startupOptions = new WorldStartupOptions
        {
            BiomeSeed = 1337,
            WorldHeight = 256,
            SeaLevel = 85f,
            ChunkDepth = 4,
            ChunkResolution = 16,
            BiomeRegionSize = 256,
            UseOrganicBiomeBlending = true,
            EnableMultiChunkStreaming = true,
        };

        var streamer = new OctreeChunkStreamer
        {
            ChunkResolution = 16,
            CellSize = 1f,
            LoadRadius = 2,
            MinStreamChunkY = 0,
            MaxStreamChunkY = 3,
            BiomeProvider = new OrganicBiomeProvider(["Plains", "Highlands"], cellSize: 256, seed: 1337),
        };
        var catalog = new Dictionary<string, BiomeAssetDefinition>(StringComparer.OrdinalIgnoreCase)
        {
            ["Plains"] = new BiomeAssetDefinition { Name = "Plains" },
            ["Highlands"] = new BiomeAssetDefinition { Name = "Highlands" },
        };
        streamer.ConfigureStreamingWorld(catalog, new TemplateCatalog(), worldSeed: 1337, chunkDepth: 4);

        persistence.BindRuntime(streamer, null, null, null, null, null, null, null, startupOptions);

        // Start an in-flight chunk load for world 'default' that blocks inside ChunkPersistenceLoader
        using var enteredLoader = new ManualResetEventSlim(false);
        using var releaseLoader = new ManualResetEventSlim(false);
        var staleChunk = new EditableOctreeWorld(OctreeCellState.Solid);
        staleChunk.Root.SetBlockId("lava");

        streamer.ChunkPersistenceLoader = coord =>
        {
            if (coord == new OctreeChunkCoord(0, 0, 0) && !enteredLoader.IsSet)
            {
                enteredLoader.Set();
                releaseLoader.Wait(TimeSpan.FromSeconds(5));
                return staleChunk;
            }
            return persistence.TryLoadChunk(coord);
        };

        TaskManager.Start(targetFps: 60, backgroundWorkers: 2);
        try
        {
            streamer.FocusPosition = Vector3.Zero;
            streamer.Update(0.016f);
            Assert.IsTrue(enteredLoader.Wait(TimeSpan.FromSeconds(5)), "Background chunk loader should enter for default world.");

            long epochBefore = streamer.StreamEpoch;

            // Switch to world 'beta' while the old-world job is still in flight!
            streamer.ChunkPersistenceLoader = persistence.TryLoadChunk;
            Assert.IsTrue(persistence.LoadWorld("beta", out var loadErr, reloadChunks: true), loadErr);
            Assert.IsGreaterThan(epochBefore, streamer.StreamEpoch);

            // Release the stale in-flight job and allow it to complete
            releaseLoader.Set();
            Thread.Sleep(150);

            // Verify target world's full generation config was applied cleanly
            Assert.AreEqual(7777, streamer.StreamWorldSeed);
            Assert.AreEqual(5, streamer.StreamChunkDepth);
            Assert.AreEqual(32, streamer.ChunkResolution);
            Assert.IsInstanceOfType<RegionGridBiomeProvider>(streamer.BiomeProvider);
            Assert.AreEqual(320, OctreeBiomeTerrainGenerator.WorldHeight);
            Assert.AreEqual(110f, OctreeBiomeTerrainGenerator.SeaLevel, 1e-4f);
            Assert.AreEqual(7777, persistence.ActiveWorldOptions!.BiomeSeed);
            Assert.AreEqual(5, persistence.ActiveWorldOptions.ChunkDepth);

            // Verify saving 'beta' preserves its own metadata (never overwritten with startup 'default' config!)
            Assert.IsTrue(persistence.SaveWorld(out var saveErr), saveErr);
            var resavedMeta = persistence.TryReadWorldMetadata("beta");
            Assert.IsNotNull(resavedMeta);
            Assert.AreEqual(7777, resavedMeta.Seed);
            Assert.AreEqual(5, resavedMeta.ChunkDepth);
            Assert.AreEqual(320, resavedMeta.WorldHeight);
            Assert.AreEqual(110f, resavedMeta.SeaLevel, 1e-4f);
            Assert.IsFalse(resavedMeta.OrganicBiomeBlending);

            // Stale lava chunk from old epoch must NEVER have been inserted into beta's chunk map
            bool loadedChunk0 = streamer.TryInspectVoxelAt(0, 0, 0, out _, out var blockAtOrigin, out _);
            if (loadedChunk0)
                Assert.AreNotEqual("lava", blockAtOrigin, "Stale in-flight chunk from previous epoch must not pollute new world.");
        }
        finally
        {
            TaskManager.Stop();
            OctreeBiomeTerrainGenerator.ConfigureWorldScale(256, 85f);
        }
    }
}
