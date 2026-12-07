using System.Numerics;
using LunarRay.Core;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.Core.World.Streaming;
using LunarRay.FileSystem;
using LunarRay.Lua;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LunarRay.Tests;

[TestClass]
public class VoxelUpdateSystemTests
{
    [TestMethod]
    public void VoxelUpdateSystem_CustomLuaCoverBehavior_SpreadsWithoutEngineRules()
    {
        LuaMainThread.MarkMainThread();
        var lua = new LuaState();
        var registry = new WorldContentRegistry();

        registry.RegisterBlock(new BlockDefinition { Id = "dirt", Name = "Dirt" }, lua);
        registry.RegisterCover(new CoverDefinition
        {
            Id = "test_moss",
            Name = "Test Moss",
            Simulation = new VoxelSimulationSpec
            {
                Activation = ["on_neighbor_changed"],
                Interval = 0.10f,
            },
            Script = new ScriptSpec
            {
                Source = """
                    function on_update(ctx)
                        local dirs = { {1,0,0}, {-1,0,0}, {0,0,1}, {0,0,-1} }
                        for _, d in ipairs(dirs) do
                            local n = ctx:GetNeighbor(d[1], d[2], d[3])
                            if n and n.solid and n.block == "dirt" and n.cover == nil then
                                ctx:SetCover(n.x, n.y, n.z, "test_moss")
                            end
                        end
                    end
                    """,
            },
        }, lua);

        var streamer = new OctreeChunkStreamer
        {
            ChunkResolution = 16,
            CellSize = 1f,
            ContentRegistry = registry,
            FocusPosition = new Vector3(6.5f, 5.5f, 6.5f),
        };

        for (int x = 5; x <= 7; x++)
            Assert.IsTrue(streamer.TrySetSolidBlockAt(x, 5, 6, "dirt"));
        Assert.IsTrue(streamer.TrySetVoxelCoverAt(5, 5, 6, "test_moss"));

        streamer.VoxelSim.Schedule(5, 5, 6, delaySec: 0.05);

        int totalMutated = 0;
        for (int i = 0; i < 6; i++)
            totalMutated += streamer.VoxelSim.Tick(0.15f, streamer.FocusPosition, streamer, registry);

        Assert.IsGreaterThan(0, totalMutated, "Custom Lua cover script should mutate adjacent dirt cells.");
        Assert.IsTrue(streamer.TryInspectVoxelLayersAt(6, 5, 6, out bool s6, out _, out _, out var cover6, out _, out _, out _));
        Assert.IsTrue(s6);
        Assert.AreEqual("test_moss", cover6);

        Assert.IsTrue(streamer.TryInspectVoxelLayersAt(7, 5, 6, out bool s7, out _, out _, out var cover7, out _, out _, out _));
        Assert.IsTrue(s7);
        Assert.AreEqual("test_moss", cover7, "Second-hop dirt cell should receive moss via cascaded neighbor wakeup.");
    }

    [TestMethod]
    public void VoxelUpdateSystem_WaterLua_ExecutesStepFluidAndSpreads()
    {
        LuaMainThread.MarkMainThread();
        var assetsPath = TestPaths.FindAssetsPath();
        var scriptsPath = Path.GetFullPath(Path.Combine(assetsPath, "..", "Scripts"));
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsPath));

        var lua = new LuaState();
        var registry = WorldContentRegistry.LoadFromAssetsVfs(lua);

        Assert.IsTrue(registry.TryGetBlock("water", out var waterDef));
        Assert.IsNotNull(waterDef.CompiledScript, "water.yml should compile Content/Water.lua.");
        Assert.IsTrue(waterDef.CompiledScript.HasEvent("on_update"), "Water.lua should bind on_update.");
        Assert.IsNotNull(waterDef.Simulation);
        Assert.IsTrue(waterDef.Simulation.HasActivation("on_load_exposed"));
        Assert.IsTrue(waterDef.Simulation.HasActivation("on_neighbor_changed"));

        var streamer = new OctreeChunkStreamer
        {
            ChunkResolution = 16,
            CellSize = 1f,
            ContentRegistry = registry,
            FocusPosition = new Vector3(6.5f, 5.5f, 6.5f),
        };

        for (int x = 4; x <= 8; x++)
        {
            for (int z = 4; z <= 8; z++)
                Assert.IsTrue(streamer.TrySetSolidBlockAt(x, 4, z, "stone"));
        }

        Assert.IsTrue(streamer.TrySetFluidVoxelAt(6, 5, 6, "water", 0));
        streamer.VoxelSim.Schedule(6, 5, 6, delaySec: 0.05);

        int mutated = 0;
        for (int i = 0; i < 6; i++)
            mutated += streamer.VoxelSim.Tick(0.16f, streamer.FocusPosition, streamer, registry);

        Assert.IsGreaterThan(0, mutated, "Water.lua on_update -> ctx:StepFluid() should spread water.");
        Assert.IsTrue(streamer.TryInspectVoxelAt(7, 5, 6, out bool solid, out var blockId, out var level));
        Assert.IsTrue(solid);
        Assert.AreEqual("water", blockId);
        Assert.IsGreaterThan(0, level);
    }

    [TestMethod]
    public void VoxelUpdateSystem_SuspendsOutOfRadiusCells_AndResumesWhenFocusApproaches()
    {
        var assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));
        var registry = WorldContentRegistry.LoadFromAssetsVfs();

        var streamer = new OctreeChunkStreamer
        {
            ChunkResolution = 16,
            CellSize = 1f,
            ContentRegistry = registry,
        };
        streamer.VoxelSim.SimulationRadius = 12f;

        for (int x = 4; x <= 8; x++)
        {
            for (int z = 4; z <= 8; z++)
                Assert.IsTrue(streamer.TrySetSolidBlockAt(x, 4, z, "stone"));
        }
        Assert.IsTrue(streamer.TrySetFluidVoxelAt(6, 5, 6, "water", 0));
        streamer.VoxelSim.Schedule(6, 5, 6, delaySec: 0.05);

        // Focus far away (100 units): cell should be suspended, not mutated or dropped
        var farFocus = new Vector3(106.5f, 5.5f, 6.5f);
        int mutatedFar = streamer.VoxelSim.Tick(0.20f, farFocus, streamer, registry);
        Assert.AreEqual(0, mutatedFar);
        Assert.AreEqual(1, streamer.VoxelSim.SuspendedCount, "Out-of-radius cell should be suspended rather than dropped.");

        // Move focus within radius: suspended cell resumes and spreads water
        var nearFocus = new Vector3(6.5f, 5.5f, 6.5f);
        int mutatedNear = 0;
        for (int i = 0; i < 4; i++)
            mutatedNear += streamer.VoxelSim.Tick(0.20f, nearFocus, streamer, registry);

        Assert.AreEqual(0, streamer.VoxelSim.SuspendedCount);
        Assert.IsGreaterThan(0, mutatedNear, "Resumed cell should execute once focus moves within SimulationRadius.");
        Assert.IsTrue(streamer.TryInspectVoxelAt(7, 5, 6, out bool spreadSolid, out var spreadBlock, out _));
        Assert.IsTrue(spreadSolid);
        Assert.AreEqual("water", spreadBlock);
    }

    [TestMethod]
    public void VoxelUpdateSystem_ResumesAndTicksCellsInsideRemoteAnchor_WhenFocusIsFarAway()
    {
        var assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));
        var registry = WorldContentRegistry.LoadFromAssetsVfs();

        var streamer = new OctreeChunkStreamer
        {
            ChunkResolution = 16,
            CellSize = 1f,
            ContentRegistry = registry,
            AllowEmptyFocusIdle = false,
            FocusPosition = new Vector3(500f, 5.5f, 500f),
        };
        streamer.VoxelSim.SimulationRadius = 12f;

        for (int x = 4; x <= 8; x++)
        {
            for (int z = 4; z <= 8; z++)
                Assert.IsTrue(streamer.TrySetSolidBlockAt(x, 4, z, "stone"));
        }
        Assert.IsTrue(streamer.TrySetFluidVoxelAt(6, 5, 6, "water", 0));
        streamer.VoxelSim.Schedule(6, 5, 6, delaySec: 0.05);

        // No anchor near (6,5,6) and FocusPosition is >500m away -> suspends instead of simulating.
        streamer.Update(0.20f);
        Assert.AreEqual(1, streamer.VoxelSim.SuspendedCount, "Cell outside focus and anchor regions should suspend.");

        // Add an anchor at the remote region and step the streamer -> resumes and spreads water.
        streamer.SetAnchor("remote_pump", new Vector3(6.5f, 5.5f, 6.5f), radiusChunks: 0, owner: "factory", persist: false);
        for (int i = 0; i < 4; i++)
            streamer.Update(0.20f);

        Assert.AreEqual(0, streamer.VoxelSim.SuspendedCount, "Anchor region should resume suspended cells even with focus far away.");
        Assert.IsTrue(streamer.TryInspectVoxelAt(7, 5, 6, out bool spreadSolid, out var spreadBlock, out _));
        Assert.IsTrue(spreadSolid);
        Assert.AreEqual("water", spreadBlock);
    }

    [TestMethod]
    public void VoxelUpdateSystem_RadiusZeroAnchorAtChunkOrigin_CoversOppositeChunkCorner()
    {
        var assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));
        var registry = WorldContentRegistry.LoadFromAssetsVfs();

        var streamer = new OctreeChunkStreamer
        {
            ChunkResolution = 16,
            CellSize = 1f,
            ContentRegistry = registry,
            AllowEmptyFocusIdle = false,
            FocusPosition = new Vector3(500f, 14.5f, 500f),
        };
        streamer.VoxelSim.SimulationRadius = 12f;

        for (int x = 12; x <= 15; x++)
        {
            for (int z = 12; z <= 15; z++)
                Assert.IsTrue(streamer.TrySetSolidBlockAt(x, 13, z, "stone"));
        }
        Assert.IsTrue(streamer.TrySetFluidVoxelAt(14, 14, 14, "water", 0));
        streamer.VoxelSim.Schedule(14, 14, 14, delaySec: 0.05);

        streamer.Update(0.20f);
        Assert.AreEqual(1, streamer.VoxelSim.SuspendedCount, "Cell should suspend when neither focus nor anchor covers its chunk.");

        // Radius-0 anchor placed at (0.5, 0.5, 0.5): opposite corner (14.5, 14.5, 14.5) is ~24.25 units away (> 16),
        // yet lies in the same chunk (0, 0, 0) and must be simulated and resumed.
        streamer.SetAnchor("origin_corner", new Vector3(0.5f, 0.5f, 0.5f), radiusChunks: 0, owner: "factory", persist: false);
        for (int i = 0; i < 4; i++)
            streamer.Update(0.20f);

        Assert.AreEqual(0, streamer.VoxelSim.SuspendedCount, "Opposite corner of an anchored chunk must remain eligible for simulation.");
        Assert.IsTrue(streamer.TryInspectVoxelAt(13, 14, 14, out bool spreadSolid, out var spreadBlock, out _));
        Assert.IsTrue(spreadSolid);
        Assert.AreEqual("water", spreadBlock);
    }

    [TestMethod]
    public void DiscoverChunkSimulationCells_SettledBasinDormant_ExposedWaterAndAirMaskCorrect()
    {
        var assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));
        var registry = WorldContentRegistry.LoadFromAssetsVfs();

        // 1. Empty air chunk: O(1) fast-path, all 6 faces open, 0 sim cells
        var airWorld = new EditableOctreeWorld(OctreeCellState.Empty);
        var airCells = OctreeChunkStreamer.DiscoverChunkSimulationCells(
            new OctreeChunkCoord(0, 0, 0), airWorld, 16f, 4, registry, out byte airOpen, out byte airSim);
        Assert.IsNull(airCells);
        Assert.AreEqual((byte)0x3F, airOpen);
        Assert.AreEqual((byte)0, airSim);

        // 2. Settled basin enclosed on bottom and all 4 sides (only air above at y+1): 0 discovered cells
        var streamer = new OctreeChunkStreamer
        {
            ChunkResolution = 16,
            CellSize = 1f,
            ContentRegistry = registry,
        };
        for (int x = 4; x <= 8; x++)
        {
            for (int z = 4; z <= 8; z++)
            {
                Assert.IsTrue(streamer.TrySetSolidBlockAt(x, 4, z, "stone"));
                if (x == 4 || x == 8 || z == 4 || z == 8)
                    Assert.IsTrue(streamer.TrySetSolidBlockAt(x, 5, z, "stone"));
                else
                    Assert.IsTrue(streamer.TrySetFluidVoxelAt(x, 5, z, "water", 0));
            }
        }

        var settled = OctreeChunkStreamer.DiscoverChunkSimulationCells(
            new OctreeChunkCoord(0, 0, 0), streamer.EditableWorld, 16f, 4, registry, out _, out _);
        Assert.IsTrue(settled is null || settled.Count == 0, "Settled water basin must stay dormant (0 discovered cells).");

        // 3. Carve one side wall -> exposed water cells are discovered
        Assert.IsTrue(streamer.TryClearVoxelAt(8, 5, 6));
        var exposed = OctreeChunkStreamer.DiscoverChunkSimulationCells(
            new OctreeChunkCoord(0, 0, 0), streamer.EditableWorld, 16f, 4, registry, out _, out _);
        Assert.IsNotNull(exposed);
        Assert.IsGreaterThan(0, exposed.Count, "Water adjacent to open side space must be discovered.");
        Assert.Contains(new VoxelCellCoord(7, 5, 6), exposed);
    }

    [TestMethod]
    public void AsyncRemesh_DiscardsStaleRevisionPayload_AndAcceptsCurrentRevision()
    {
        var streamer = new OctreeChunkStreamer
        {
            ChunkResolution = 16,
            CellSize = 1f,
        };

        var coord = new OctreeChunkCoord(0, 0, 0);
        // Seed a chunk world via ConfigureStreamingWorld-like edit path or direct single-chunk edit
        Assert.IsTrue(streamer.TrySetSolidBlockAt(4, 4, 4, "stone"));
        // Register chunk world into multi-chunk map via reflection-free path: ConfigureStreamingWorld + RegisterChunkWorldForStreaming
        var biomes = new Dictionary<string, BiomeAssetDefinition>(StringComparer.OrdinalIgnoreCase)
        {
            ["plains"] = new BiomeAssetDefinition { Name = "Plains" },
        };
        streamer.ConfigureStreamingWorld(biomes, new TemplateCatalog(), worldSeed: 1337, chunkDepth: 4);
        var remeshWorld = new EditableOctreeWorld(OctreeCellState.Empty);
        streamer.RegisterChunkWorldForStreaming(coord, remeshWorld);

        streamer.MarkChunkDirty(coord);
        long rev1 = streamer.GetChunkRevision(coord);
        Assert.AreEqual(1L, rev1);

        // Simulate a newer edit arriving while rev1 was meshing
        streamer.MarkChunkDirty(coord);
        long rev2 = streamer.GetChunkRevision(coord);
        Assert.AreEqual(2L, rev2);

        // Stale payload (rev1 < rev2) must be rejected and keep the chunk dirty
        var stalePayload = new ChunkMeshPayload(coord, "hash", 0, MeshData: null, Revision: rev1, IsDirtyRemesh: true, RemeshSource: remeshWorld);
        Assert.IsFalse(streamer.TryApplyMeshPayload(stalePayload, hasGpu: false), "Stale remesh payload must be discarded.");
        Assert.IsGreaterThan(0, streamer.DirtyChunkCount, "Discarded stale remesh must re-queue the chunk as dirty.");

        // Current payload (rev2 == currentRev) must be accepted
        var freshPayload = new ChunkMeshPayload(coord, "hash", 0, MeshData: null, Revision: rev2, IsDirtyRemesh: true, RemeshSource: remeshWorld);
        Assert.IsTrue(streamer.TryApplyMeshPayload(freshPayload, hasGpu: false), "Current-revision remesh payload must be accepted.");

        // Neighbor-only mesh invalidation must leave authoritative content unchanged.
        long contentRevision = streamer.GetReplicationChunks().Single(c => c.Coord == coord).Revision;
        streamer.MarkChunkDirty(coord, contentChanged: false);
        Assert.AreEqual(contentRevision, streamer.GetReplicationChunks().Single(c => c.Coord == coord).Revision);

        // A replacement at the same coordinate rejects the old world even with a current revision.
        streamer.RegisterChunkWorldForStreaming(coord, new EditableOctreeWorld(OctreeCellState.Empty));
        var oldInstancePayload = freshPayload with { Revision = streamer.GetChunkRevision(coord) };
        Assert.IsFalse(streamer.TryApplyMeshPayload(oldInstancePayload, hasGpu: false));
    }

    [TestMethod]
    public void EngineSettings_ParsesSimulationSection_AndFallsBackToFluidSimulation()
    {
        var explicitSettings = EngineSettings.LoadFromToml("""
            [performance]
            fluid_simulation = false

            [simulation]
            enabled = true
            radius = 96.0
            max_updates_per_tick = 128
            budget_ms = 3.5
            """);
        Assert.IsTrue(explicitSettings.SimulationEnabled);
        Assert.AreEqual(96.0f, explicitSettings.SimulationRadius, 1e-4f);
        Assert.AreEqual(128, explicitSettings.SimulationMaxUpdatesPerTick);
        Assert.AreEqual(3.5f, explicitSettings.SimulationBudgetMs, 1e-4f);

        var fallbackSettings = EngineSettings.LoadFromToml("""
            [performance]
            fluid_simulation = false
            """);
        Assert.IsFalse(fallbackSettings.SimulationEnabled);
        Assert.AreEqual(64.0f, fallbackSettings.SimulationRadius, 1e-4f);
    }
}
