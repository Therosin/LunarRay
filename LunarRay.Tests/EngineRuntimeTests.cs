using System.Diagnostics;
using System.Numerics;
using LunarRay.Core;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.Core.World.Streaming;
using LunarRay.FileSystem;
using LunarRay.Lua;

namespace LunarRay.Tests;

[TestClass]
public sealed class EngineRuntimeTests
{
    [TestCleanup]
    public void Cleanup()
    {
        TaskManager.Stop();
        LuaFSBinder.ClearMountedVFS();
    }

    [TestMethod]
    public void MacroRegionGeneration_128x128_CompletesRapidly()
    {
        var assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));

        var catalog = BiomeAssetCatalog.LoadFromAssetsVfs();
        var templates = TemplateAssetCatalog.LoadFromAssetsVfs();
        var provider = new RegionGridBiomeProvider(["Plains", "Highlands", "Islands"], regionSize: 256, seed: 4242);

        BiomeMacroWorld.ClearCache();
        var sw = Stopwatch.StartNew();
        var sample = BiomeMacroWorld.SampleTerrain(16f, 16f, 4242, provider, catalog, templates);
        sw.Stop();

        Assert.IsFalse(string.IsNullOrWhiteSpace(sample.BiomeName));
        Assert.IsLessThan(500L, sw.ElapsedMilliseconds, $"128x128 WFC macro region took {sw.ElapsedMilliseconds}ms (expected < 500ms).");
    }

    [TestMethod]
    public void OrganicBiomeBlending_ProducesContinuousVariedTerrainWithoutCliffWalls()
    {
        var assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));

        var catalog = BiomeAssetCatalog.LoadFromAssetsVfs();
        var templates = TemplateAssetCatalog.LoadFromAssetsVfs();
        var provider = new OrganicBiomeProvider(["Plains", "Highlands", "Islands"], cellSize: 256f, seed: 1337);

        var weights = new List<BiomeWeight>();
        float minH = float.PositiveInfinity;
        float maxH = float.NegativeInfinity;
        float maxStep = 0f;
        var seenBiomes = new HashSet<string>(StringComparer.Ordinal);

        for (int z = -200; z <= 200; z += 4)
        {
            float prevH = float.NaN;
            for (int x = -200; x <= 200; x += 4)
            {
                provider.GetBiomeWeights(x, z, weights);
                Assert.IsNotEmpty(weights);
                float sumW = weights.Sum(static w => w.Weight);
                Assert.AreEqual(1f, sumW, 0.01f, "Biome weights should sum to 1.");

                var s = BiomeMacroWorld.SampleTerrain(x, z, 1337, provider, catalog, templates);
                seenBiomes.Add(s.BiomeName);
                if (s.Height < minH) minH = s.Height;
                if (s.Height > maxH) maxH = s.Height;
                if (!float.IsNaN(prevH))
                {
                    float step = MathF.Abs(s.Height - prevH);
                    if (step > maxStep) maxStep = step;
                }
                prevH = s.Height;
            }
        }

        Assert.IsGreaterThanOrEqualTo(2, seenBiomes.Count, "Expected multiple biomes across 400x400 world slice.");
        Assert.IsGreaterThan(15f, maxH - minH, $"Expected rich elevation range across 400x400 slice, got min={minH:F1} max={maxH:F1}.");
        Assert.IsLessThan(12f, maxStep, $"Expected organic slopes/cliffs without shear region walls over 4-unit steps, got maxStep={maxStep:F2}.");
    }

    [TestMethod]
    public void OctreeRaycaster_PicksSubdividedLeafAndFace()
    {
        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        Assert.IsTrue(world.Execute(new SubdivideNodeCommand(OctreeNodePath.Root)).Success);
        // Child 0 occupies [0..4, 0..4, 0..4] inside an 8x8x8 root
        Assert.IsTrue(world.Execute(new SetLeafStateCommand(new OctreeNodePath([0]), OctreeCellState.Solid)).Success);

        bool hitFound = OctreeRaycaster.TryRaycastOctree(
            world.Root,
            new OctreeChunkCoord(0, 0, 0),
            rootOrigin: Vector3.Zero,
            rootSize: 8f,
            rayOrigin: new Vector3(2f, 10f, 2f),
            rayDirection: -Vector3.UnitY,
            maxDistance: 20f,
            out var hit);

        Assert.IsTrue(hitFound, "Expected raycast to hit solid child leaf 0.");
        Assert.AreEqual("0", hit.Path.ToString());
        Assert.AreEqual(OctreeFace.Top, hit.Face);
        Assert.AreEqual(4f, hit.LeafSize, 0.001f);
        Assert.AreEqual(6f, hit.Distance, 0.001f);
    }

    [TestMethod]
    public void Mesher_DoesNotCullNeighborSideFace_AgainstCornerDisplacedOrPushedLeaf()
    {
        // Two adjacent solid cubes at depth 1 (child 0 = X[0..4], child 1 = X[4..8]).
        // Displacing child 0's TopRightFront corner downward must NOT let child 1's Left face be culled!
        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        Assert.IsTrue(world.Execute(new SubdivideNodeCommand(OctreeNodePath.Root)).Success);
        Assert.IsTrue(world.Execute(new SetLeafStateCommand(new OctreeNodePath([0]), OctreeCellState.Solid)).Success);
        Assert.IsTrue(world.Execute(new SetLeafStateCommand(new OctreeNodePath([1]), OctreeCellState.Solid)).Success);
        Assert.IsTrue(world.Execute(new SetFaceMaterialCommand(new OctreeNodePath([0]), OctreeFace.Right, "stone")).Success);
        Assert.IsTrue(world.Execute(new SetFaceMaterialCommand(new OctreeNodePath([1]), OctreeFace.Left, "dirt")).Success);

        // Baseline: two full unmodified cubes share their internal X=4 wall, so dirt::sides is culled on Left
        // (only external faces of child 1 exist). Now deform child 0's shared corner:
        Assert.IsTrue(world.Execute(new CornerDisplacementCommand(
            new OctreeNodePath([0]),
            OctreeCorner.TopRightFront,
            new Vector3(0f, -0.5f, 0f))).Success);

        var mesh = OctreeMesher.GenerateMesh(
            world.Root,
            origin: Vector3.Zero,
            size: 8f,
            depth: 0,
            smoothFacePredicate: static f => f == OctreeFace.Top);

        Assert.IsTrue(mesh.VerticesByMaterial.TryGetValue("dirt::sides", out var dirtVerts),
            "Expected exposed dirt::sides face on child 1 against deformed child 0.");
        Assert.IsTrue(dirtVerts!.Any(v => MathF.Abs(v.X - 4f) < 0.01f),
            "Expected child 1's Left face at X=4 to remain visible against sloped neighbor.");
    }

    [TestMethod]
    public void SauerbratenEditing_GridCarvePlaceFaceAndCornerSculpt_RoundTripWithUndoRedo()
    {
        var streamer = new OctreeChunkStreamer
        {
            ChunkResolution = 16,
            CellSize = 1f,
        };

        // Create a single solid block at root depth 0 (16x16x16)
        Assert.IsTrue(streamer.ApplyEditCommand(new SetLeafStateCommand(OctreeNodePath.Root, OctreeCellState.Solid)).Success);
        string initialHash = streamer.ComputeEditorStateHash();

        // Raycast from above onto the Top face at (2.2, 16, 2.2)
        bool picked = streamer.TryRaycast(new Vector3(2.2f, 24f, 2.2f), -Vector3.UnitY, 32f, out var hit);
        Assert.IsTrue(picked);
        Assert.AreEqual(OctreeFace.Top, hit.Face);

        // 1. Sub-voxel Face Push/Pull at depth 5 (0.5 unit grid) -> F+Scroll
        Assert.IsTrue(streamer.TryPushPullFaceAtGrid(hit, targetDepth: 5, delta: -0.125f, fallbackMaterial: "stone"));
        string afterFacePush = streamer.ComputeEditorStateHash();
        Assert.AreNotEqual(initialHash, afterFacePush);

        // 2. Corner Push/Pull at depth 5 -> R+Scroll on nearest corner of Top face
        Assert.IsTrue(streamer.TryGetGridSelection(hit, targetDepth: 5, stepOutward: false, out var sel));
        Assert.IsTrue(streamer.TryPushPullCornerAtGrid(hit, targetDepth: 5, sel.NearestCorner, -Vector3.UnitY * 0.125f, "stone"));
        string afterCornerPush = streamer.ComputeEditorStateHash();
        Assert.AreNotEqual(afterFacePush, afterCornerPush);

        // 3. Carve at depth 5 -> Scroll Up
        Assert.IsTrue(streamer.TryCarveAtGrid(hit, targetDepth: 5));
        string afterCarve = streamer.ComputeEditorStateHash();
        Assert.AreNotEqual(afterCornerPush, afterCarve);

        // 4. Undo all 3 edits back to exact initial hash, then Redo all 3
        Assert.IsTrue(streamer.UndoEdit());
        Assert.IsTrue(streamer.UndoEdit());
        Assert.IsTrue(streamer.UndoEdit());
        Assert.AreEqual(initialHash, streamer.ComputeEditorStateHash());

        Assert.IsTrue(streamer.RedoEdit());
        Assert.IsTrue(streamer.RedoEdit());
        Assert.IsTrue(streamer.RedoEdit());
        Assert.AreEqual(afterCarve, streamer.ComputeEditorStateHash());
    }

    [TestMethod]
    public void MultiChunkStreaming_GeneratesRealMeshPayloadsAndSupportsLiveEdits()
    {
        var assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));

        var catalog = BiomeAssetCatalog.LoadFromAssetsVfs();
        var templates = TemplateAssetCatalog.LoadFromAssetsVfs();
        var provider = new RegionGridBiomeProvider(["Plains", "Highlands", "Islands"], regionSize: 256, seed: 1337);

        TaskManager.Start(targetFps: 120, backgroundWorkers: 2);

        var streamer = new OctreeChunkStreamer
        {
            BiomeProvider = provider,
            LoadRadius = 1,
            MinStreamChunkY = 0,
            MaxStreamChunkY = 1,
            FocusPosition = new Vector3(8f, 12f, 8f),
            MaxChunkLoadsPerTick = 8,
            MaxGpuUploadsPerTick = 8,
        };
        streamer.ConfigureStreamingWorld(catalog, templates, worldSeed: 1337, chunkDepth: 4);

        for (int i = 0; i < 40; i++)
        {
            streamer.Update(0.016f);
            if (streamer.GetStreamingSnapshot().Any(static c => c.State == ChunkLifecycleState.Active && (c.MeshPayload?.VertexCount ?? 0) > 0))
                break;
            Thread.Sleep(10);
        }

        var snapshot = streamer.GetStreamingSnapshot();
        var activeWithMesh = snapshot.FirstOrDefault(static c => c.State == ChunkLifecycleState.Active && (c.MeshPayload?.VertexCount ?? 0) > 0);
        Assert.IsNotNull(activeWithMesh, "Expected at least one streamed chunk to generate non-empty terrain mesh data.");

        // Raycast downward into the active streamed chunk (specifically on an exact split plane x=8, z=8!)
        var chunkOrigin = activeWithMesh!.Coord.ToWorldOrigin(streamer.ChunkWorldSize);
        bool picked = streamer.TryRaycast(
            new Vector3(chunkOrigin.X + 8f, chunkOrigin.Y + 40f, chunkOrigin.Z + 8f),
            -Vector3.UnitY,
            maxDistance: 60f,
            out var hit);
        Assert.IsTrue(picked, "Expected raycast to hit streamed terrain.");

        Assert.IsTrue(streamer.TryCarveAtGrid(hit, targetDepth: 4), "Carve edit should succeed on hit leaf.");
        Assert.AreEqual(1, streamer.UndoCount);
        Assert.IsTrue(streamer.UndoEdit(), "Undo should restore carved leaf.");
        Assert.AreEqual(0, streamer.UndoCount);
        Assert.AreEqual(1, streamer.RedoCount);
        Assert.IsTrue(streamer.RedoEdit(), "Redo should re-apply carve.");
        Assert.AreEqual(1, streamer.UndoCount);

        streamer.FocusPosition = new Vector3(256f, 12f, 256f);
        for (int i = 0; i < 60 && activeWithMesh.State != ChunkLifecycleState.Unloaded; i++)
            streamer.Update(0.016f);
        Assert.AreEqual(ChunkLifecycleState.Unloaded, activeWithMesh.State);
        Assert.IsNull(activeWithMesh.GenerationPayload);
        Assert.IsNull(activeWithMesh.MeshPayload);
    }

    [TestMethod]
    public void EngineSettings_ParsesGraphicsPerformanceControlsAndClampsBounds()
    {
        const string toml = @"
[window]
width = 1920
height = 1080
fullscreen = true

[graphics]
render_distance = 14
fov = 90.0
fog_enabled = false
smooth_terrain_normals = false
texture_filter = ""point""
mipmaps = false
lighting_shader = true
terrain_macro_variation = false
show_water = false

[atmosphere]
terrain_shadow_taps = 9

[performance]
frustum_culling = true
chunk_loads_per_tick = 999
chunk_gpu_uploads_per_tick = 16
unload_hysteresis_chunks = 3

[controls]
mouse_sensitivity = 0.005
invert_y = true
fly_speed = 25.0
sprint_multiplier = 4.0
edit_reach = 96.0
default_edit_grid_depth = 5

[world]
seed = 4242
biome_region_size = 512
organic_biome_blending = false
";

        var s = EngineSettings.LoadFromToml(toml);
        Assert.AreEqual(1920, s.WindowWidth);
        Assert.IsTrue(s.WindowFullscreen);
        Assert.AreEqual(14, s.RenderDistance);
        Assert.AreEqual(90f, s.FieldOfView, 0.01f);
        Assert.IsFalse(s.FogEnabled);
        Assert.IsFalse(s.SmoothTerrainNormals);
        Assert.AreEqual(Raylib_cs.TextureFilter.Point, s.TextureFilter);
        Assert.IsFalse(s.GenerateMipmaps);
        Assert.IsFalse(s.ShowWater);
        Assert.IsFalse(s.TerrainMacroVariation);
        Assert.AreEqual(9, s.TerrainShadowTaps);
        Assert.IsTrue(s.FrustumCulling);
        Assert.AreEqual(32, s.ChunkLoadsPerTick, "Out-of-range chunk_loads_per_tick should clamp to 32.");
        Assert.AreEqual(16, s.ChunkGpuUploadsPerTick);
        Assert.AreEqual(3, s.UnloadHysteresisChunks);
        Assert.IsTrue(s.InvertY);
        Assert.AreEqual(25f, s.FlySpeed, 0.01f);
        Assert.AreEqual(4f, s.SprintMultiplier, 0.01f);
        Assert.AreEqual(96f, s.EditReach, 0.01f);
        Assert.AreEqual(5, s.DefaultEditGridDepth);
        Assert.AreEqual(4242, s.WorldSeed);
        Assert.AreEqual(512, s.BiomeRegionSize);
        Assert.IsFalse(s.OrganicBiomeBlending);
    }

    [TestMethod]
    public void ViewFrustum_CullsBoxesBehindAndOutsideCamera()
    {
        var frustum = ViewFrustum.Create(
            position: Vector3.Zero,
            forward: Vector3.UnitZ,
            up: Vector3.UnitY,
            fovYDeg: 65f,
            aspect: 16f / 9f,
            nearDist: 0.1f,
            farDist: 200f);

        // Directly in front of camera
        Assert.IsTrue(frustum.IntersectsAabb(new Vector3(-4f, -4f, 20f), new Vector3(4f, 4f, 36f)));
        // Directly behind camera
        Assert.IsFalse(frustum.IntersectsAabb(new Vector3(-4f, -4f, -40f), new Vector3(4f, 4f, -20f)));
        // Way off to the right outside FOV
        Assert.IsFalse(frustum.IntersectsAabb(new Vector3(120f, -4f, 10f), new Vector3(136f, 4f, 26f)));
        // Past far clip plane
        Assert.IsFalse(frustum.IntersectsAabb(new Vector3(-4f, -4f, 220f), new Vector3(4f, 4f, 236f)));
    }

    [TestMethod]
    public void ContentRegistry_LoadsOrthogonalLayersAndDispatchesLuaScriptEvents()
    {
        var assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));

        LuaMainThread.MarkMainThread();
        using var lua = new LuaState();
        var registry = WorldContentRegistry.LoadFromAssetsVfs(lua);

        Assert.IsTrue(registry.TryGetBlock("dirt", out var dirt));
        Assert.IsTrue(registry.TryGetBlock("stone", out var stone));
        Assert.IsTrue(registry.TryGetBlock("water", out var water));
        Assert.IsTrue(water.IsFluid);
        Assert.AreEqual(VoxelOpacity.Translucent, water.ParsedOpacity);

        Assert.IsTrue(registry.TryGetResource("copper", out var copper));
        Assert.IsNotNull(copper.Overlay);
        Assert.IsTrue(registry.TryGetResource("branches", out var branches));
        Assert.IsNull(branches.Overlay, "Branches resource should work with no visual overlay.");

        Assert.IsTrue(registry.TryGetCover("grass", out var grass));
        Assert.IsNotEmpty(grass.Foliage);
        Assert.IsTrue(registry.TryGetCover("snow", out _));
        Assert.IsTrue(registry.TryGetEffect("wet", out _));
        Assert.IsTrue(registry.TryGetPrefab("boulder", out _));

        // Verify inline Lua script binding & event cancellation
        registry.RegisterBlock(new BlockDefinition
        {
            Id = "bedrock_test",
            Opacity = "opaque",
            Script = new ScriptSpec
            {
                Source = "function guard(ctx) ctx.Cancel = true end",
                Events = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["on_before_destroy"] = "guard",
                },
            },
        }, lua);

        var ctx = new ScriptEventContext("on_before_destroy", "bedrock_test", "copper", "snow", null, Vector3.Zero, OctreeFace.Top);
        bool invoked = registry.DispatchVoxelEvent("on_before_destroy", ctx);
        Assert.IsTrue(invoked);
        Assert.IsTrue(ctx.Cancel, "Lua on_before_destroy handler should be able to cancel destruction.");
    }

    [TestMethod]
    public void MultiPassMesher_WaterDoesNotCullSeabed_AndGrassCoverEmitsFoliage()
    {
        var assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));
        var registry = WorldContentRegistry.LoadFromAssetsVfs();

        // Depth 1 root (2x2x2): child 0 = dirt+grass at (0,0,0), child 1 = sand at (1,0,0), child 3 = water at (1,1,0)
        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        Assert.IsTrue(world.Execute(new SubdivideNodeCommand(OctreeNodePath.Root)).Success);

        var pGrass = new OctreeNodePath([0]);
        var pSand = new OctreeNodePath([1]);
        var pWater = new OctreeNodePath([3]);

        Assert.IsTrue(world.Execute(new SetLeafStateCommand(pGrass, OctreeCellState.Solid)).Success);
        Assert.IsTrue(world.Execute(new SetBlockLayersCommand(pGrass, "dirt", null, "grass")).Success);

        Assert.IsTrue(world.Execute(new SetLeafStateCommand(pSand, OctreeCellState.Solid)).Success);
        Assert.IsTrue(world.Execute(new SetBlockLayersCommand(pSand, "sand")).Success);

        Assert.IsTrue(world.Execute(new SetLeafStateCommand(pWater, OctreeCellState.Solid)).Success);
        Assert.IsTrue(world.Execute(new SetBlockLayersCommand(pWater, "water")).Success);

        var mesh = OctreeMesher.GenerateMesh(
            world.Root,
            origin: Vector3.Zero,
            size: 2f,
            depth: 0,
            smoothFacePredicate: static f => f == OctreeFace.Top,
            contentRegistry: registry);

        // Water sits directly above sand (child 3 over child 1); sand's top face MUST NOT be culled by translucent water!
        string sandTopKey = LayeredTextureCompositor.ComposeKey("sand", null, null, null, OctreeFace.Top);
        Assert.IsTrue(mesh.VerticesByMaterial.ContainsKey(sandTopKey), "Translucent water must not cull opaque seabed below it.");

        string waterTopKey = LayeredTextureCompositor.ComposeKey("water", null, null, null, OctreeFace.Top);
        Assert.IsTrue(mesh.OpacityByMaterial.TryGetValue(waterTopKey, out var waterPass) && waterPass == VoxelOpacity.Translucent);

        // Grass cover on dirt must emit FoliageSurfaces and build billboard foliage quads
        Assert.IsNotEmpty(mesh.FoliageSurfaces, "Grass-covered opaque top faces should emit foliage scatter triangles.");
        var foliage = ChunkFoliageBuilder.BuildFromSurfaces(mesh.FoliageSurfaces, registry, worldSeed: 1337, densityMultiplier: 2f);
        Assert.IsNotEmpty(foliage, "ChunkFoliageBuilder should emit crossed-quad foliage buffers.");
    }

    [TestMethod]
    public void FluidSimulation_SpreadsWaterDownhillAndHorizontally()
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

        // Floor at y=4 across x=4..8, z=4..8, and a water source at (6, 5, 6)
        for (int x = 4; x <= 8; x++)
        {
            for (int z = 4; z <= 8; z++)
            {
                Assert.IsTrue(streamer.TrySetFluidVoxelAt(x, 4, z, "stone", 0));
            }
        }
        Assert.IsTrue(streamer.TrySetFluidVoxelAt(6, 5, 6, "water", 0));
        streamer.FluidSim.ScheduleCellAndNeighbors(new Vector3(6.5f, 5.5f, 6.5f));

        int totalMutated = 0;
        for (int i = 0; i < 10; i++)
            totalMutated += streamer.FluidSim.Tick(0.20f, streamer, registry);

        Assert.IsGreaterThan(0, totalMutated, "Expected water source to spread horizontally across stone floor.");
        Assert.IsTrue(streamer.TryInspectVoxelAt(7, 5, 6, out bool spreadSolid, out var spreadBlock, out var spreadLevel));
        Assert.IsTrue(spreadSolid);
        Assert.AreEqual("water", spreadBlock);
        Assert.IsGreaterThan(0, (int)spreadLevel, "Spread neighbor should be a flowing water level > 0.");
    }

    [TestMethod]
    public void WaterShorelineMesher_UniformWaterSurfaceAndNoFloatingWallsAgainstSubmergedSand()
    {
        var assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));
        var registry = WorldContentRegistry.LoadFromAssetsVfs();

        // Depth 1 (2x2x2, size=2 => leaf size=1):
        // (0,0,0) = sloped sand submerged in water (top lowered to 0.40),
        // (1,0,0) = water source (top at 1 - 0.12 = 0.88).
        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        Assert.IsTrue(world.Execute(new SubdivideNodeCommand(OctreeNodePath.Root)).Success);

        var pSand = new OctreeNodePath([0]);
        var pWater = new OctreeNodePath([1]);

        Assert.IsTrue(world.Execute(new SetLeafStateCommand(pSand, OctreeCellState.Solid)).Success);
        Assert.IsTrue(world.Execute(new SetBlockLayersCommand(pSand, "sand", submergedFluidId: "water")).Success);
        Assert.IsTrue(world.Execute(new CornerDisplacementCommand(pSand, OctreeCorner.TopLeftFront, new Vector3(0f, -0.60f, 0f))).Success);
        Assert.IsTrue(world.Execute(new CornerDisplacementCommand(pSand, OctreeCorner.TopRightFront, new Vector3(0f, -0.60f, 0f))).Success);
        Assert.IsTrue(world.Execute(new CornerDisplacementCommand(pSand, OctreeCorner.TopLeftBack, new Vector3(0f, -0.60f, 0f))).Success);
        Assert.IsTrue(world.Execute(new CornerDisplacementCommand(pSand, OctreeCorner.TopRightBack, new Vector3(0f, -0.60f, 0f))).Success);

        Assert.IsTrue(world.Execute(new SetLeafStateCommand(pWater, OctreeCellState.Solid)).Success);
        Assert.IsTrue(world.Execute(new SetBlockLayersCommand(pWater, "water", fluidLevel: 0)).Success);

        var mesh = OctreeMesher.GenerateMesh(
            world.Root,
            origin: Vector3.Zero,
            size: 2f,
            depth: 0,
            smoothFacePredicate: static f => f == OctreeFace.Top,
            contentRegistry: registry);

        string waterTopKey = LayeredTextureCompositor.ComposeKey("water", null, null, null, OctreeFace.Top);
        string waterSideKey = LayeredTextureCompositor.ComposeKey("water", null, null, null, OctreeFace.Left);

        Assert.IsTrue(mesh.VerticesByMaterial.TryGetValue(waterTopKey, out var topVerts), "Expected translucent water top surface.");
        // Both (0,0,0) submerged sand cap AND (1,0,0) water source should emit top quads at exact uniform Y = 0.88
        Assert.HasCount(8, topVerts, "Expected both the water leaf and submerged shoreline sand leaf to emit uniform water top caps.");
        foreach (var v in topVerts)
            Assert.AreEqual(0.88f, v.Y, 0.002f, "All water surface vertices must align to the exact same uniform surface Y.");

        // Check that NO vertical water side wall was emitted at X = 1.0 facing the submerged sand leaf!
        if (mesh.VerticesByMaterial.TryGetValue(waterSideKey, out var sideVerts))
        {
            var sideIndices = mesh.IndicesByMaterial[waterSideKey];
            for (int i = 0; i < sideIndices.Count; i += 3)
            {
                var a = sideVerts[sideIndices[i]];
                var b = sideVerts[sideIndices[i + 1]];
                var c = sideVerts[sideIndices[i + 2]];
                bool isLeftBoundaryWall = MathF.Abs(a.X - 1f) < 0.01f && MathF.Abs(b.X - 1f) < 0.01f && MathF.Abs(c.X - 1f) < 0.01f;
                Assert.IsFalse(isLeftBoundaryWall, "Water must NOT emit a floating vertical blue wall against a submerged shoreline sand leaf.");
            }
        }
    }

    [TestMethod]
    public void FluidSimulation_DrainsWhenSourceRemoved_AndReactsWaterWithLava()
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

        // Stone floor at y=4 across x=3..11, z=5..7
        for (int x = 3; x <= 11; x++)
        {
            for (int z = 5; z <= 7; z++)
                Assert.IsTrue(streamer.TrySetSolidBlockAt(x, 4, z, "stone"));
        }

        // 1. Spread from water source at (5, 5, 6), then remove source and verify full drainage
        Assert.IsTrue(streamer.TrySetFluidVoxelAt(5, 5, 6, "water", 0));
        streamer.FluidSim.ScheduleCellAndNeighbors(new Vector3(5.5f, 5.5f, 6.5f));
        for (int i = 0; i < 8; i++)
            streamer.FluidSim.Tick(0.20f, streamer, registry);

        Assert.IsTrue(streamer.TryInspectVoxelAt(6, 5, 6, out bool s1, out var b1, out var lvl1) && s1 && b1 == "water" && lvl1 > 0);

        Assert.IsTrue(streamer.TryClearVoxelAt(5, 5, 6));
        streamer.FluidSim.ScheduleCellAndNeighbors(new Vector3(5.5f, 5.5f, 6.5f));
        for (int i = 0; i < 20; i++)
            streamer.FluidSim.Tick(0.20f, streamer, registry);

        Assert.IsTrue(streamer.TryInspectVoxelAt(6, 5, 6, out bool afterDrainSolid, out _, out _));
        Assert.IsFalse(afterDrainSolid, "Flowing water must drain back to air after its source is removed.");

        // 2. Opposing fluid reaction: water meets lava -> stone/cobble
        Assert.IsTrue(streamer.TrySetFluidVoxelAt(8, 5, 6, "water", 0));
        Assert.IsTrue(streamer.TrySetFluidVoxelAt(9, 5, 6, "lava", 0));
        streamer.FluidSim.ScheduleCellAndNeighbors(new Vector3(8.5f, 5.5f, 6.5f));
        for (int i = 0; i < 6; i++)
            streamer.FluidSim.Tick(0.20f, streamer, registry);

        Assert.IsTrue(streamer.TryInspectVoxelAt(9, 5, 6, out bool reactedSolid, out var reactedBlock, out _));
        Assert.IsTrue(reactedSolid);
        Assert.IsTrue(reactedBlock == "stone" || reactedBlock == "cobble", $"Expected water+lava to form stone or cobble, got '{reactedBlock}'.");
    }

    [TestMethod]
    public void FluidSimulation_SeedExposedFluids_KeepsSettledBasinDormant_AndWakesExposedCells()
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

        // Build a fully contained stone basin around (6, 5, 6) with air ONLY above at y=6
        for (int x = 5; x <= 7; x++)
        {
            for (int z = 5; z <= 7; z++)
                Assert.IsTrue(streamer.TrySetSolidBlockAt(x, 4, z, "stone"));
        }
        Assert.IsTrue(streamer.TrySetSolidBlockAt(5, 5, 6, "stone"));
        Assert.IsTrue(streamer.TrySetSolidBlockAt(7, 5, 6, "stone"));
        Assert.IsTrue(streamer.TrySetSolidBlockAt(6, 5, 5, "stone"));
        Assert.IsTrue(streamer.TrySetSolidBlockAt(6, 5, 7, "stone"));
        Assert.IsTrue(streamer.TrySetFluidVoxelAt(6, 5, 6, "water", 0));
        streamer.FluidSim.Clear();

        // Settled basin water must remain dormant (0 seeded cells)
        int dormantSeeded = streamer.SeedExposedFluidsInChunk(new OctreeChunkCoord(0, 0, 0), streamer.EditableWorld);
        Assert.AreEqual(0, dormantSeeded, "Settled contained water must not enter the simulation frontier.");
        Assert.AreEqual(0, streamer.FluidSim.PendingCellCount);

        // Open one wall at (7, 5, 6) and extend floor at (7, 4, 6) -> seeding wakes (6, 5, 6)
        Assert.IsTrue(streamer.TryClearVoxelAt(7, 5, 6));
        int exposedSeeded = streamer.SeedExposedFluidsInChunk(new OctreeChunkCoord(0, 0, 0), streamer.EditableWorld);
        Assert.IsGreaterThan(0, exposedSeeded, "Water adjacent to open space must be enqueued.");

        int mutated = 0;
        for (int i = 0; i < 4; i++)
            mutated += streamer.FluidSim.Tick(0.20f, streamer, registry);

        Assert.IsGreaterThan(0, mutated);
        Assert.IsTrue(streamer.TryInspectVoxelAt(7, 5, 6, out bool flowedSolid, out var flowedBlock, out _));
        Assert.IsTrue(flowedSolid);
        Assert.AreEqual("water", flowedBlock);
    }

    [TestMethod]
    public void FluidSimulation_TryPaintAtGrid_WithWater_WakesAndSpreads()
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

        for (int x = 4; x <= 8; x++)
        {
            for (int z = 4; z <= 8; z++)
                Assert.IsTrue(streamer.TrySetSolidBlockAt(x, 4, z, "stone"));
        }
        Assert.IsTrue(streamer.TrySetSolidBlockAt(6, 5, 6, "stone"));

        Assert.IsTrue(streamer.TryRaycast(new Vector3(6.5f, 8.0f, 6.5f), -Vector3.UnitY, 10f, out var hit));
        Assert.IsTrue(streamer.TryPaintAtGrid(hit, targetDepth: 4, "water", singleFaceOnly: false));

        int mutated = 0;
        for (int i = 0; i < 6; i++)
            mutated += streamer.VoxelSim.Tick(0.20f, streamer.FocusPosition, streamer, registry);

        Assert.IsGreaterThan(0, mutated, "Painting a block into water should wake VoxelUpdateSystem.");
        Assert.IsTrue(streamer.TryInspectVoxelAt(7, 5, 6, out bool spreadSolid, out var spreadBlock, out _));
        Assert.IsTrue(spreadSolid);
        Assert.AreEqual("water", spreadBlock);
    }

    [TestMethod]
    public void FluidSimulation_SubVoxelCarve_AllowsWaterFlowIntoOpening()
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

        for (int x = 4; x <= 7; x++)
        {
            for (int z = 5; z <= 7; z++)
                Assert.IsTrue(streamer.TrySetSolidBlockAt(x, 4, z, "stone"));
        }
        Assert.IsTrue(streamer.TrySetSolidBlockAt(6, 5, 6, "stone"));
        Assert.IsTrue(streamer.TrySetFluidVoxelAt(5, 5, 6, "water", 0));

        // Subdivide (6, 5, 6) to depth 5 and carve a sub-voxel
        Assert.IsTrue(streamer.TryRaycast(new Vector3(6.25f, 8.0f, 6.25f), -Vector3.UnitY, 10f, out var hit));
        Assert.IsTrue(streamer.TrySubdivideAtHit(hit));
        Assert.IsTrue(streamer.TryRaycast(new Vector3(6.25f, 8.0f, 6.25f), -Vector3.UnitY, 10f, out var subHit));
        Assert.IsTrue(streamer.TryCarveAtHit(subHit));

        int mutated = 0;
        for (int i = 0; i < 6; i++)
            mutated += streamer.VoxelSim.Tick(0.20f, streamer.FocusPosition, streamer, registry);

        Assert.IsGreaterThan(0, mutated, "Sub-voxel carve next to water should allow fluid entry.");
        Assert.IsTrue(streamer.TryInspectVoxelAt(6, 5, 6, out bool floodedSolid, out var floodedBlock, out _));
        Assert.IsTrue(floodedSolid);
        Assert.AreEqual("water", floodedBlock);
    }

    [TestMethod]
    public void PlayerNode_LuaScriptController_GravityJumpStepUpSwimAndFly()
    {
        var assetsPath = TestPaths.FindAssetsPath();
        var scriptsPath = Path.GetFullPath(Path.Combine(assetsPath, "..", "Scripts"));
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsPath));
        var registry = WorldContentRegistry.LoadFromAssetsVfs();

        using var lua = new LunarRay.Lua.LuaState();
        var streamer = new OctreeChunkStreamer
        {
            ChunkResolution = 16,
            CellSize = 1f,
            ContentRegistry = registry,
        };

        // Build test arena:
        // Floor at y=2 across x=2..13, z=4..8
        // 1-block step-up ledge at x=7..8, y=3, z=4..8
        // 2-block tall wall at x=10, y=3..4, z=4..8
        // Water pool at x=3..4, y=3..4, z=5..7 (on y=2 floor)
        for (int x = 2; x <= 13; x++)
        {
            for (int z = 4; z <= 8; z++)
                Assert.IsTrue(streamer.TrySetSolidBlockAt(x, 2, z, "stone"));
        }
        for (int z = 4; z <= 8; z++)
        {
            Assert.IsTrue(streamer.TrySetSolidBlockAt(7, 3, z, "stone"));
            Assert.IsTrue(streamer.TrySetSolidBlockAt(8, 3, z, "stone"));
            Assert.IsTrue(streamer.TrySetSolidBlockAt(9, 3, z, "stone"));
            Assert.IsTrue(streamer.TrySetSolidBlockAt(10, 3, z, "stone"));
            Assert.IsTrue(streamer.TrySetSolidBlockAt(10, 4, z, "stone"));
            Assert.IsTrue(streamer.TrySetSolidBlockAt(10, 5, z, "stone"));
        }
        for (int x = 3; x <= 4; x++)
        {
            for (int y = 3; y <= 4; y++)
            {
                for (int z = 5; z <= 7; z++)
                    Assert.IsTrue(streamer.TrySetFluidVoxelAt(x, y, z, "water", 0));
            }
        }

        var player = new PlayerNode("Player01")
        {
            Position = new Vector3(5.5f, 5.2f, 6.5f),
            Yaw = 0f, // facing +X
            Pitch = 0f,
        };
        player.BindWorld(streamer, lua, EngineSettings.Default);
        Assert.IsTrue(player.HasLuaScript, "PlayerNode should load external scripts/player.lua.");

        var input = new PlayerInputSnapshot { captured = true };

        // 1. Gravity drop onto floor y=3.0
        for (int i = 0; i < 60; i++)
            player.Step(input, 1f / 60f);
        Assert.IsTrue(player.IsGrounded, "Player should land on solid floor under Lua gravity.");
        Assert.AreEqual(3.0f, player.Position.Y, 0.06f, "Player feet should rest cleanly on top of y=2 stone block (y=3.0).");

        // 2. Walk forward (+X) onto 1-block ledge at x=7 (auto step-up to y=4.0!)
        input.forward = 1f;
        for (int i = 0; i < 45; i++)
            player.Step(input, 1f / 60f);
        Assert.IsGreaterThan(6.8f, player.Position.X, "Player should walk forward smoothly.");
        Assert.AreEqual(4.0f, player.Position.Y, 0.08f, "Forgiving auto step-up should climb 1-block ledge effortlessly.");

        // 3. Continue walking into 2-block tall wall at x=10 -> must block cleanly without clipping through!
        for (int i = 0; i < 60; i++)
            player.Step(input, 1f / 60f);
        Assert.IsLessThan(9.8f, player.Position.X, "Solid 2-block wall must block player without clipping.");

        // 4. Jump from grounded ledge
        input.forward = 0f;
        input.jump_pressed = true;
        input.jump_down = true;
        player.Step(input, 1f / 60f);
        input.jump_pressed = false;
        for (int i = 0; i < 12; i++)
            player.Step(input, 1f / 60f);
        Assert.IsGreaterThan(4.5f, player.Position.Y, "Lua jump should propel player well above the ledge.");

        // 5. Swim in water pool at (3.5, 3.2, 6.5)
        player.Position = new Vector3(3.5f, 3.2f, 6.5f);
        player.Velocity = Vector3.Zero;
        input.jump_down = true;
        for (int i = 0; i < 15; i++)
            player.Step(input, 1f / 60f);
        Assert.IsTrue(player.IsInFluid, "Player should detect voxel water immersion.");
        Assert.AreEqual("water", player.FluidBlockId);
        Assert.IsGreaterThan(3.5f, player.Position.Y, "Holding Space in fluid should swim upward.");

        // 6. Edit mode switches seamlessly into noclip fly mode in Lua
        input.edit_mode = true;
        input.jump_down = true;
        float beforeFlyY = player.Position.Y;
        for (int i = 0; i < 10; i++)
            player.Step(input, 1f / 60f);
        Assert.IsTrue(player.IsFlying);
        Assert.IsGreaterThan(beforeFlyY + 0.5f, player.Position.Y, "Edit mode should enable free-fly movement via scripts/player.lua.");
    }

    [TestMethod]
    public void GameBootConfig_InitLuaOverridesWorldHeightAndOneThirdSeaLevel()
    {
        var assetsPath = TestPaths.FindAssetsPath();
        var scriptsPath = Path.GetFullPath(Path.Combine(assetsPath, "..", "Scripts"));
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsPath));

        using var lua = new LunarRay.Lua.LuaState();

        // 1. Default package/Scripts/init.lua loads cleanly
        var fromVfs = GameBootConfig.LoadAndRun(lua, EngineSettings.Default);
        Assert.IsTrue(fromVfs.LoadedFromInitLua, "Expected package/Scripts/init.lua to load from scripts VFS.");
        Assert.AreEqual(256, fromVfs.WorldHeight);
        Assert.AreEqual(85f, fromVfs.SeaLevel, 0.01f, "Sea level should default to floor(WorldHeight / 3).");

        // 2. Custom init.lua below minimum clamps to 128 -> sea level 42; 384 -> sea level 128
        var lowBoot = GameBootConfig.LoadFromSource(lua, EngineSettings.Default, "return { world = { height = 64 } }", "low_init.lua");
        Assert.AreEqual(128, lowBoot.WorldHeight, "WorldHeight must enforce minimum of 128 blocks.");
        Assert.AreEqual(42f, lowBoot.SeaLevel, 0.01f);

        var tallBoot = GameBootConfig.LoadFromSource(lua, EngineSettings.Default, "return { game = { title = 'Alpine Mod' }, world = { height = 384, seed = 9999, biomes = { 'Plains', 'Highlands' } } }", "tall_init.lua");
        Assert.AreEqual("Alpine Mod", tallBoot.WindowTitle);
        Assert.AreEqual(384, tallBoot.WorldHeight);
        Assert.AreEqual(128f, tallBoot.SeaLevel, 0.01f);
        Assert.AreEqual(9999, tallBoot.WorldSeed);
        Assert.HasCount(2, tallBoot.Biomes);
    }

    [TestMethod]
    public void StampAssetCatalog_UShortHeightfield_AddAndSubtractOperationsWork()
    {
        // Build a synthetic 16x16 cone/mesa stamp in memory (center=65535, edges=0)
        const int sz = 16;
        var heights = new ushort[sz * sz];
        for (int y = 0; y < sz; y++)
        {
            for (int x = 0; x < sz; x++)
            {
                float dx = (x - 7.5f) / 7.5f;
                float dz = (y - 7.5f) / 7.5f;
                float r = MathF.Sqrt((dx * dx) + (dz * dz));
                float v = Math.Clamp(1f - r, 0f, 1f);
                heights[(y * sz) + x] = (ushort)MathF.Round(v * 65535f);
            }
        }

        var addStamp = new ParsedStampAsset
        {
            Name = "VolcanoTest",
            Width = sz,
            Height = sz,
            Heights = heights,
            Operation = StampBlendOperation.Add,
            Strength = 1.0f,
            Amplitude = 40f,
            WorldSize = 64f,
            EdgeFade = 0.15f,
            WarpStrength = 0f,
        };

        var carveStamp = new ParsedStampAsset
        {
            Name = "CanyonTest",
            Width = sz,
            Height = sz,
            Heights = heights,
            Operation = StampBlendOperation.Subtract,
            Strength = 1.0f,
            Amplitude = 30f,
            WorldSize = 64f,
            EdgeFade = 0.15f,
            WarpStrength = 0f,
        };

        float baseH = 90f;
        float peakH = BiomeMacroWorld.SampleSingleStamp(addStamp, 0f, 0f, baseH, seed: 1337);
        float edgeH = BiomeMacroWorld.SampleSingleStamp(addStamp, 50f, 50f, baseH, seed: 1337);
        float canyonFloorH = BiomeMacroWorld.SampleSingleStamp(carveStamp, 0f, 0f, baseH, seed: 1337);

        Assert.IsGreaterThan(baseH + 30f, peakH, "Add stamp should raise elevation cleanly at stamp center.");
        Assert.AreEqual(baseH, edgeH, 0.01f, "Outside stamp footprint must remain untouched.");
        Assert.IsLessThan(baseH - 22f, canyonFloorH, "Subtract stamp should carve deep canyon depression at center.");
    }

    [TestMethod]
    public void TerrainPreviewRenderer_HeadlessExportsHeightmapAndSlicePngs()
    {
        int prevHeight = OctreeBiomeTerrainGenerator.WorldHeight;
        float prevSea = OctreeBiomeTerrainGenerator.SeaLevel;
        string tempOut = Path.Combine(Path.GetTempPath(), "lunarray_preview_test_" + Guid.NewGuid().ToString("N"));
        try
        {
            var assetsPath = TestPaths.FindAssetsPath();
            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));
            var biomes = BiomeAssetCatalog.LoadFromAssetsVfs();
            var templates = TemplateAssetCatalog.LoadFromAssetsVfs();

            var req = new TerrainPreviewRequest(
                Mode: "biome",
                TargetName: "Highlands",
                Seed: 1337,
                WorldSpanBlocks: 256,
                ImageResolution: 128,
                WorldHeight: 256,
                SeaLevel: 85f,
                SliceZOffset: null,
                OutputDirectory: tempOut);

            var report = TerrainPreviewRenderer.Render(req, biomes, templates, StampCatalog.Empty);
            Assert.IsTrue(report.Success, report.FailureReason);
            Assert.IsTrue(File.Exists(report.HeightmapPath), "Expected heightmap PNG to be exported headlessly.");
            Assert.IsTrue(File.Exists(report.SlicePath), "Expected vertical slice PNG to be exported headlessly.");
            Assert.IsGreaterThan(1000L, new FileInfo(report.HeightmapPath).Length);
            Assert.IsGreaterThan(1000L, new FileInfo(report.SlicePath).Length);
            Assert.IsGreaterThan(report.MinY, report.MaxY, "Biome preview should have real elevation relief.");
        }
        finally
        {
            OctreeBiomeTerrainGenerator.WorldHeight = prevHeight;
            OctreeBiomeTerrainGenerator.SeaLevel = prevSea;
            BiomeMacroWorld.ClearCache();
            if (Directory.Exists(tempOut))
                Directory.Delete(tempOut, recursive: true);
        }
    }

    [TestMethod]
    public void BiomeSurfaceLayers_EnforceHeightAndSlopeBandLimitsForSnowAndSand()
    {
        int prevHeight = OctreeBiomeTerrainGenerator.WorldHeight;
        float prevSea = OctreeBiomeTerrainGenerator.SeaLevel;
        try
        {
            OctreeBiomeTerrainGenerator.ConfigureWorldScale(256, 85f);
            var assetsPath = TestPaths.FindAssetsPath();
            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));
            var biomes = BiomeAssetCatalog.LoadFromAssetsVfs();

            // Verify Mountains & Islands load their explicit YAML surfaceLayers
            Assert.IsNotEmpty(biomes["Mountains"].SurfaceLayers, "Mountains.yml should define CryEngine-style surfaceLayers.");
            Assert.IsNotEmpty(biomes["Islands"].SurfaceLayers, "Islands.yml should define CryEngine-style surfaceLayers.");
            Assert.AreEqual("Coastal", biomes["Islands"].Category, "Islands should be Coastal, not Arctic.");

            // Generate a low-elevation Islands chunk (Y = 80..96 around SeaLevel=85) and confirm ZERO snow appears on low hills
            // and ZERO sand appears high above SeaLevel + 2.5!
            var provider = new RegionGridBiomeProvider(["Islands"], regionSize: 256, seed: 1337);
            var world = new EditableOctreeWorld(OctreeCellState.Empty);
            OctreeBiomeTerrainGenerator.GenerateIntoWorld(
                world,
                provider,
                biomes,
                new OctreeBiomeGenerationSettings { Seed = 1337, TargetDepth = 4, OriginX = 0, OriginY = 80, OriginZ = 0 },
                includeCommands: false,
                generateVoxelWater: true);

            void AssertNoSnowOrHighSand(EditableOctreeNode node, int minY, int size)
            {
                if (!node.IsInternal)
                {
                    if (node.LeafState == OctreeCellState.Solid)
                    {
                        Assert.AreNotEqual("snow", node.CoverId, $"Islands must never place snow at low elevation Y={minY}.");
                        if (minY >= 89)
                            Assert.AreNotEqual("sand", node.BlockId, $"Islands must never place sand above shoreline band (Y={minY}).");
                    }
                    return;
                }
                int half = size / 2;
                for (byte c = 0; c < 8; c++)
                    AssertNoSnowOrHighSand(node.GetChildOrThrow(c), minY + (((c & 2) != 0) ? half : 0), half);
            }

            AssertNoSnowOrHighSand(world.Root, 80, 16);
        }
        finally
        {
            OctreeBiomeTerrainGenerator.WorldHeight = prevHeight;
            OctreeBiomeTerrainGenerator.SeaLevel = prevSea;
            BiomeMacroWorld.ClearCache();
        }
    }

    [TestMethod]
    public void TerrainTextureAtlas_PacksWrappedSlotsWithPeriodicPadding()
    {
        using var atlas = new TerrainTextureAtlas();
        int tileBytes = TerrainTextureAtlas.TileSize * TerrainTextureAtlas.TileSize * 4;
        var tile0 = new byte[tileBytes];
        var tile1 = new byte[tileBytes];

        for (int y = 0; y < TerrainTextureAtlas.TileSize; y++)
        {
            for (int x = 0; x < TerrainTextureAtlas.TileSize; x++)
            {
                int i = (y * TerrainTextureAtlas.TileSize + x) * 4;
                tile0[i + 0] = (byte)(x * 7);
                tile0[i + 1] = (byte)(y * 7);
                tile0[i + 2] = 42;
                tile0[i + 3] = 255;

                tile1[i + 0] = 200;
                tile1[i + 1] = (byte)(x * 5);
                tile1[i + 2] = (byte)(y * 5);
                tile1[i + 3] = 255;
            }
        }

        int id0 = atlas.AllocateSlot("dirt|c=grass|f=t", tile0);
        int id1 = atlas.AllocateSlot("sand|f=t", tile1);
        Assert.AreEqual(0, id0);
        Assert.AreEqual(1, id1);
        Assert.AreEqual(2, atlas.TileCount);
        Assert.IsTrue(atlas.TryGetTileIndex("dirt|c=grass|f=t", out int lookup0) && lookup0 == 0);
        Assert.IsTrue(atlas.TryGetTileIndex("sand|f=t", out int lookup1) && lookup1 == 1);

        // Duplicate registration returns the exact existing slot without allocating a third tile
        int id0Repeat = atlas.AllocateSlot("dirt|c=grass|f=t", tile0);
        Assert.AreEqual(0, id0Repeat);
        Assert.AreEqual(2, atlas.TileCount);

        // Verify interior + periodic wrap padding on slot 0 (origin = 0,0)
        int pad = TerrainTextureAtlas.PadPixels;
        int slot = TerrainTextureAtlas.SlotSize;

        // Interior pixel (3, 5) lives at (pad+3, pad+5)
        var (r0, g0, b0, a0) = atlas.SampleStagingPixel(pad + 3, pad + 5);
        Assert.AreEqual((byte)(3 * 7), r0);
        Assert.AreEqual((byte)(5 * 7), g0);
        Assert.AreEqual((byte)42, b0);
        Assert.AreEqual((byte)255, a0);

        // Left wrap border x=0 corresponds to srcX = (0 - 16) mod 32 = 16
        var (rl, gl, bl, al) = atlas.SampleStagingPixel(0, pad + 5);
        Assert.AreEqual((byte)(16 * 7), rl);
        Assert.AreEqual((byte)(5 * 7), gl);
        Assert.AreEqual((byte)42, bl);
        Assert.AreEqual((byte)255, al);

        // Bottom-right wrap border (slot-1, slot-1) corresponds to src = (15, 15)
        var (rbr, gbr, _, _) = atlas.SampleStagingPixel(slot - 1, slot - 1);
        Assert.AreEqual((byte)(15 * 7), rbr);
        Assert.AreEqual((byte)(15 * 7), gbr);

        // Slot 1 starts at X = slot (64), Y = 0
        var (r1, g1, b1, a1) = atlas.SampleStagingPixel(slot + pad + 4, pad + 6);
        Assert.AreEqual((byte)200, r1);
        Assert.AreEqual((byte)(4 * 5), g1);
        Assert.AreEqual((byte)(6 * 5), b1);
        Assert.AreEqual((byte)255, a1);
    }

    [TestMethod]
    public void OctreeMesher_TopFaceSpatialFeathering_EmitsSymmetricBlendWeightsAtMaterialBoundary()
    {
        var assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));
        var registry = WorldContentRegistry.LoadFromAssetsVfs();

        // Build a 2x2x2 world (size=2, depth=1 -> 1-unit leaves) with adjacent dirt+grass (x=0,z=0) and sand (x=1,z=0)
        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        world.Execute(new SubdivideNodeCommand(OctreeNodePath.Root));

        var leftPath = new OctreeNodePath([0]);  // (0,0,0)
        var rightPath = new OctreeNodePath([1]); // (1,0,0)
        world.Execute(new SetLeafStateCommand(leftPath, OctreeCellState.Solid));
        world.Execute(new SetBlockLayersCommand(leftPath, "dirt", coverId: "grass"));
        world.Execute(new SetLeafStateCommand(rightPath, OctreeCellState.Solid));
        world.Execute(new SetBlockLayersCommand(rightPath, "sand"));

        var mesh = OctreeMesher.GenerateMesh(
            world.Root,
            origin: Vector3.Zero,
            size: 2f,
            depth: 0,
            smoothFacePredicate: face => face == OctreeFace.Top,
            contentRegistry: registry);

        string grassTopKey = LayeredTextureCompositor.ComposeKey("dirt", null, "grass", null, OctreeFace.Top);
        string sandTopKey = LayeredTextureCompositor.ComposeKey("sand", null, null, null, OctreeFace.Top);

        Assert.IsTrue(mesh.VerticesByMaterial.ContainsKey(grassTopKey), "Expected grass top material in mesh.");
        Assert.IsTrue(mesh.VerticesByMaterial.ContainsKey(sandTopKey), "Expected sand top material in mesh.");

        // Check grass top vertices along shared boundary x=1.0 blend toward sand with weight 0.5, and outer x=0.0 is 0.0
        var grassVerts = mesh.VerticesByMaterial[grassTopKey];
        var grassBlendMats = mesh.BlendMaterialsByMaterial[grassTopKey];
        var grassWeights = mesh.BlendWeightsByMaterial[grassTopKey];
        int grassSharedCount = 0;
        for (int i = 0; i < grassVerts.Count; i++)
        {
            Assert.AreEqual(sandTopKey, grassBlendMats[i], "All corners of the boundary grass quad must carry sandTopKey as BlendMaterial.");
            if (MathF.Abs(grassVerts[i].X - 1f) < 1e-4f)
            {
                Assert.AreEqual(0.50f, grassWeights[i], 1e-4f, "Shared edge vertex on grass top must have 0.50 blend weight.");
                grassSharedCount++;
            }
            else if (MathF.Abs(grassVerts[i].X - 0f) < 1e-4f)
            {
                Assert.AreEqual(0f, grassWeights[i], 1e-4f, "Outer edge vertex on grass top must have 0.0 blend weight.");
            }
        }
        Assert.IsGreaterThanOrEqualTo(2, grassSharedCount);

        // Symmetric check on sand top vertices: shared boundary x=1.0 blends toward grass with weight 0.5
        var sandVerts = mesh.VerticesByMaterial[sandTopKey];
        var sandBlendMats = mesh.BlendMaterialsByMaterial[sandTopKey];
        var sandWeights = mesh.BlendWeightsByMaterial[sandTopKey];
        int sandSharedCount = 0;
        for (int i = 0; i < sandVerts.Count; i++)
        {
            Assert.AreEqual(grassTopKey, sandBlendMats[i], "All corners of the boundary sand quad must carry grassTopKey as BlendMaterial.");
            if (MathF.Abs(sandVerts[i].X - 1f) < 1e-4f)
            {
                Assert.AreEqual(0.50f, sandWeights[i], 1e-4f, "Shared edge vertex on sand top must have 0.50 blend weight.");
                sandSharedCount++;
            }
            else if (MathF.Abs(sandVerts[i].X - 2f) < 1e-4f)
            {
                Assert.AreEqual(0f, sandWeights[i], 1e-4f, "Outer edge vertex on sand top must have 0.0 blend weight.");
            }
        }
        Assert.IsGreaterThanOrEqualTo(2, sandSharedCount);

        // Side faces must never receive top-surface feathering
        string sandSideKey = LayeredTextureCompositor.ComposeKey("sand", null, null, null, OctreeFace.Left);
        if (mesh.BlendWeightsByMaterial.TryGetValue(sandSideKey, out var sideWeights))
        {
            for (int i = 0; i < sideWeights.Count; i++)
                Assert.AreEqual(0f, sideWeights[i], 1e-4f, "Vertical side faces must stay crisp (blendWeight == 0).");
        }
    }

    [TestMethod]
    public void MultiScaleSurfaceFeathering_CrispBlocksStaySharpAndMediumRampsTwoRings()
    {
        var assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));
        var registry = WorldContentRegistry.LoadFromAssetsVfs();

        // 1. Verify YAML defaults loaded cleanly
        Assert.AreEqual(SurfaceFeatherMode.None, registry.ResolveSurfaceFeather("cobble", null, null));
        Assert.AreEqual(SurfaceFeatherMode.None, registry.ResolveSurfaceFeather("wood", null, null));
        Assert.AreEqual(SurfaceFeatherMode.None, registry.ResolveSurfaceFeather("stone", "iron", null), "Ore veins must always stay crisp.");
        Assert.AreEqual(SurfaceFeatherMode.Short, registry.ResolveSurfaceFeather("stone", null, null));
        Assert.AreEqual(SurfaceFeatherMode.Medium, registry.ResolveSurfaceFeather("sand", null, null));
        Assert.AreEqual(SurfaceFeatherMode.Medium, registry.ResolveSurfaceFeather("dirt", null, "grass"));
        Assert.IsFalse(registry.AllowsBiomeBlend("cobble", null, null));
        Assert.IsFalse(registry.AllowsBiomeBlend("stone", null, null));
        Assert.IsTrue(registry.AllowsBiomeBlend("dirt", null, "grass"));
        Assert.IsTrue(registry.AllowsBiomeBlend("sand", null, null));

        // 2. Build a 4x4x4 world (depth 2 -> 1-unit leaves) with:
        //    Row z=0: x=0 sand, x=1 grass (Ring 1), x=2 grass (Ring 2), x=3 grass (Ring 3)
        //    Row z=3: x=0 cobble, x=1 grass (must stay razor sharp!)
        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        void SetCell(int x, int y, int z, string block, string? cover = null)
        {
            byte c0 = (byte)((x >= 2 ? 1 : 0) | (y >= 2 ? 2 : 0) | (z >= 2 ? 4 : 0));
            byte c1 = (byte)(((x & 1) != 0 ? 1 : 0) | ((y & 1) != 0 ? 2 : 0) | ((z & 1) != 0 ? 4 : 0));
            if (!world.Root.IsInternal)
                world.Execute(new SubdivideNodeCommand(OctreeNodePath.Root));
            var p0 = new OctreeNodePath([c0]);
            if (world.TryGetNode(p0, out var n0, out _) && n0 is not null && !n0.IsInternal)
                world.Execute(new SubdivideNodeCommand(p0));
            var p1 = new OctreeNodePath([c0, c1]);
            world.Execute(new SetLeafStateCommand(p1, OctreeCellState.Solid));
            world.Execute(new SetBlockLayersCommand(p1, block, coverId: cover));
        }

        SetCell(0, 0, 0, "sand");
        SetCell(1, 0, 0, "dirt", "grass");
        SetCell(2, 0, 0, "dirt", "grass");
        SetCell(3, 0, 0, "dirt", "grass");

        SetCell(0, 0, 3, "cobble");
        SetCell(1, 0, 3, "dirt", "grass");

        var mesh = OctreeMesher.GenerateMesh(
            world.Root,
            origin: Vector3.Zero,
            size: 4f,
            depth: 0,
            smoothFacePredicate: face => face == OctreeFace.Top,
            contentRegistry: registry);

        string grassKey = LayeredTextureCompositor.ComposeKey("dirt", null, "grass", null, OctreeFace.Top);
        string sandKey = LayeredTextureCompositor.ComposeKey("sand", null, null, null, OctreeFace.Top);
        string cobbleKey = LayeredTextureCompositor.ComposeKey("cobble", null, null, null, OctreeFace.Top);

        // Cobble must never emit blend weights
        var cobbleWeights = mesh.BlendWeightsByMaterial[cobbleKey];
        for (int i = 0; i < cobbleWeights.Count; i++)
            Assert.AreEqual(0f, cobbleWeights[i], 1e-4f, "Cobble (feather: none) must never feather.");

        // Grass touching cobble on row z=3 must ALSO stay crisp (0.0)
        var grassVerts = mesh.VerticesByMaterial[grassKey];
        var grassMats = mesh.BlendMaterialsByMaterial[grassKey];
        var grassWeights = mesh.BlendWeightsByMaterial[grassKey];

        bool sawRing1Edge50 = false;
        bool sawRing1Outer22 = false;
        bool sawRing2Inner22 = false;
        bool sawRing3Zero = false;

        for (int i = 0; i < grassVerts.Count; i++)
        {
            var v = grassVerts[i];
            if (v.Z >= 2.9f)
            {
                Assert.AreEqual(0f, grassWeights[i], 1e-4f, "Grass adjacent to cobble (feather: none) must stay crisp.");
            }
            else if (v.Z <= 1.1f)
            {
                if (MathF.Abs(v.X - 1f) < 1e-4f && string.Equals(grassMats[i], sandKey, StringComparison.Ordinal) && MathF.Abs(grassWeights[i] - 0.50f) < 1e-4f)
                    sawRing1Edge50 = true;
                if (MathF.Abs(v.X - 2f) < 1e-4f && string.Equals(grassMats[i], sandKey, StringComparison.Ordinal) && MathF.Abs(grassWeights[i] - 0.22f) < 1e-4f)
                {
                    if (!sawRing1Outer22) sawRing1Outer22 = true;
                    else sawRing2Inner22 = true;
                }
                if (MathF.Abs(v.X - 4f) < 1e-4f && grassWeights[i] < 1e-4f)
                    sawRing3Zero = true;
            }
        }

        Assert.IsTrue(sawRing1Edge50, "Expected 0.50 blend at Ring 1 shared sand<->grass edge (x=1).");
        Assert.IsTrue(sawRing1Outer22 && sawRing2Inner22, "Expected seamless 0.22 handoff across x=2 between Ring 1 and Ring 2 for Medium feathering.");
        Assert.IsTrue(sawRing3Zero, "Expected 0.0 blend beyond Ring 2 (x=4).");
    }

    [TestMethod]
    public void BiomeBorderBlend_WideGroundAndFoliageCrossfade_RespectsBiomeBlendFlag()
    {
        var assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));
        var registry = WorldContentRegistry.LoadFromAssetsVfs();

        // Build a 2x2x2 world with a grass leaf at x=0 and a cobble leaf at x=1 (z=0)
        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        world.Execute(new SubdivideNodeCommand(OctreeNodePath.Root));
        var grassPath = new OctreeNodePath([0]);
        var cobblePath = new OctreeNodePath([1]);
        world.Execute(new SetLeafStateCommand(grassPath, OctreeCellState.Solid));
        world.Execute(new SetBlockLayersCommand(grassPath, "dirt", coverId: "grass"));
        world.Execute(new SetLeafStateCommand(cobblePath, OctreeCellState.Solid));
        world.Execute(new SetBlockLayersCommand(cobblePath, "cobble"));

        string dryGrassTopKey = LayeredTextureCompositor.ComposeKey("dirt", null, "dry_grass", null, OctreeFace.Top);
        var mesh = OctreeMesher.GenerateMesh(
            world.Root,
            origin: Vector3.Zero,
            size: 2f,
            depth: 0,
            smoothFacePredicate: face => face == OctreeFace.Top,
            contentRegistry: registry,
            biomeBlendSampler: (_, _) => new OctreeBiomeTerrainGenerator.BiomeSurfaceBlendSample(dryGrassTopKey, "dry_grass", 0.35f));

        string grassTopKey = LayeredTextureCompositor.ComposeKey("dirt", null, "grass", null, OctreeFace.Top);
        string cobbleTopKey = LayeredTextureCompositor.ComposeKey("cobble", null, null, null, OctreeFace.Top);

        // Grass (biomeBlend: true) blends smoothly toward secondary biome's dry_grass with weight 0.35
        var gMats = mesh.BlendMaterialsByMaterial[grassTopKey];
        var gWeights = mesh.BlendWeightsByMaterial[grassTopKey];
        for (int i = 0; i < gWeights.Count; i++)
        {
            Assert.AreEqual(dryGrassTopKey, gMats[i]);
            Assert.AreEqual(0.35f, gWeights[i], 1e-4f);
        }

        // Cobble (biomeBlend: false) stays untouched even inside the biome transition zone
        var cWeights = mesh.BlendWeightsByMaterial[cobbleTopKey];
        for (int i = 0; i < cWeights.Count; i++)
            Assert.AreEqual(0f, cWeights[i], 1e-4f);

        // Foliage crossfade across multiple grass triangles with secondary dry_grass cover spawns BOTH green & dry grass textures
        var manyTris = new List<FoliageSurfaceTriangle>();
        for (int k = 0; k < 40; k++)
        {
            var o = new Vector3(k * 2f, 0f, 0f);
            manyTris.Add(new FoliageSurfaceTriangle(
                o, o + Vector3.UnitZ, o + new Vector3(1f, 0f, 1f),
                Vector3.UnitY, "grass", "dry_grass", 0.45f));
        }
        var foliage = ChunkFoliageBuilder.BuildFromSurfaces(manyTris, registry, worldSeed: 1337, densityMultiplier: 1.5f);
        bool hasGreen = foliage.Keys.Any(static k => k.Contains("default_grass_", StringComparison.OrdinalIgnoreCase));
        bool hasDry = foliage.Keys.Any(static k => k.Contains("dry_grass", StringComparison.OrdinalIgnoreCase) || k.Contains("dry_shrub", StringComparison.OrdinalIgnoreCase));
        Assert.IsTrue(hasGreen, "Expected primary biome green grass foliage in biome border crossfade.");
        Assert.IsTrue(hasDry, "Expected secondary biome dry grass/shrub foliage in biome border crossfade.");
    }

    private sealed class MockService { public string Tag { get; init; } = "ok"; }

    [TestMethod]
    public void ServiceContainer_RegistersResolvesByTypeAndNameAndClearsCleanly()
    {
        var container = new ServiceContainer();
        var svc = new MockService { Tag = "alpha" };

        Assert.IsFalse(container.IsRegistered<MockService>());
        container.Register(svc);

        Assert.AreEqual(1, container.Count);
        Assert.IsTrue(container.IsRegistered<MockService>());
        Assert.IsTrue(container.IsRegistered(svc));
        Assert.IsTrue(container.TryGet<MockService>(out var resolved));
        Assert.AreSame(svc, resolved);
        Assert.AreSame(svc, container.GetRequired<MockService>());

        Assert.IsTrue(container.TryGet(nameof(MockService), out var bySimpleName));
        Assert.AreSame(svc, bySimpleName);
        Assert.IsTrue(container.TryGet(typeof(MockService).FullName!, out var byFullName));
        Assert.AreSame(svc, byFullName);

        Assert.IsTrue(container.Clear<MockService>());
        Assert.IsFalse(container.IsRegistered<MockService>());
        Assert.AreEqual(0, container.Count);
    }

    [TestMethod]
    public void ConditionObserver_LuaBindings_EdgesUnsubscribeAndCustomCadenceWork()
    {
        LuaMainThread.MarkMainThread();
        using var lua = new LuaState();
        using var host = new ConditionObserverHost(defaultIntervalMs: 100);
        host.BindLua(lua);

        lua.Global.DoString(@"
            wet = false
            enters = 0
            stays = 0
            exits = 0
            fast_enters = 0
            bad_calls = 0

            Conditions.Observe('in_water', function() return wet end)
            unsub_stay = Conditions.On('in_water', function() stays = stays + 1 end)
            Conditions.On('in_water:Enter', function() enters = enters + 1 end)
            Conditions.Once('in_water:Exit', function() exits = exits + 1 end)

            -- Throwing predicate should isolate cleanly without crashing Advance()
            Conditions.Observe('flaky', function()
                bad_calls = bad_calls + 1
                error('boom')
            end)

            -- Dedicated 40ms child observer auto-ticked by host
            fast = Conditions.Create(40)
            fast_flag = false
            fast:Observe('sprint', function() return fast_flag end)
            fast:On('sprint:Enter', function() fast_enters = fast_enters + 1 end)
        ");

        // Sub-interval advance: fast (40ms) fires once, default (100ms) has not fired yet
        lua.Global.DoString("fast_flag = true");
        host.Advance(50);
        Assert.AreEqual(1, lua.Global.GetValueOrDefault<int>("fast_enters"));
        Assert.AreEqual(0, lua.Global.GetValueOrDefault<int>("enters"));

        // Default interval reaches 100ms with wet=true -> :Enter fires
        lua.Global.DoString("wet = true");
        host.Advance(60);
        Assert.AreEqual(1, lua.Global.GetValueOrDefault<int>("enters"));
        Assert.AreEqual(0, lua.Global.GetValueOrDefault<int>("stays"));
        Assert.IsTrue(lua.Global.DoString("return Conditions.Is('in_water')").Boolean);
        Assert.IsTrue(lua.Global.DoString("return Conditions.Changed('in_water')").Boolean);
        Assert.IsTrue(lua.Global.DoString("return Conditions.Snapshot().in_water").Boolean);

        // Next sample while still wet -> bare 'in_water' steady handler fires
        host.Advance(100);
        Assert.AreEqual(1, lua.Global.GetValueOrDefault<int>("stays"));

        // Unsubscribe steady handler via Lua closure and confirm it stops firing
        lua.Global.DoString("unsub_stay()");
        host.Advance(100);
        Assert.AreEqual(1, lua.Global.GetValueOrDefault<int>("stays"));

        // Exit edge fires Once handler once, then not on a second exit
        lua.Global.DoString("wet = false");
        host.Advance(100);
        Assert.AreEqual(1, lua.Global.GetValueOrDefault<int>("exits"));
        lua.Global.DoString("wet = true");
        host.Advance(100);
        lua.Global.DoString("wet = false");
        host.Advance(100);
        Assert.AreEqual(1, lua.Global.GetValueOrDefault<int>("exits"), "Once handler must only fire once.");
        Assert.IsGreaterThan(0, lua.Global.GetValueOrDefault<int>("bad_calls"));
    }

    private sealed class MockInputBackend : IInputBackend
    {
        public HashSet<Raylib_cs.KeyboardKey> DownKeys { get; } = new();
        public HashSet<Raylib_cs.KeyboardKey> PressedKeys { get; } = new();
        public HashSet<Raylib_cs.KeyboardKey> ReleasedKeys { get; } = new();
        public HashSet<Raylib_cs.MouseButton> DownMouse { get; } = new();
        public HashSet<Raylib_cs.MouseButton> PressedMouse { get; } = new();
        public HashSet<Raylib_cs.MouseButton> ReleasedMouse { get; } = new();
        public float WheelMove { get; set; }

        public bool IsKeyDown(Raylib_cs.KeyboardKey key) => DownKeys.Contains(key);
        public bool IsKeyPressed(Raylib_cs.KeyboardKey key) => PressedKeys.Contains(key);
        public bool IsKeyReleased(Raylib_cs.KeyboardKey key) => ReleasedKeys.Contains(key);
        public bool IsMouseButtonDown(Raylib_cs.MouseButton button) => DownMouse.Contains(button);
        public bool IsMouseButtonPressed(Raylib_cs.MouseButton button) => PressedMouse.Contains(button);
        public bool IsMouseButtonReleased(Raylib_cs.MouseButton button) => ReleasedMouse.Contains(button);
        public float GetMouseWheelMove() => WheelMove;
    }

    [TestMethod]
    public void KeyBindingRegistry_ChordsClaimingSnapshotSafetyAndLuaBindings()
    {
        LuaMainThread.MarkMainThread();
        using var lua = new LuaState();
        var backend = new MockInputBackend();
        var input = new KeyBindingRegistry(backend);
        input.BindLua(lua);

        // Verify chord parsing (modifier chords, mouse buttons, digits, punctuation)
        Assert.IsTrue(KeyBindingRegistry.TryParseChord("Ctrl+Z", out var ctrlZ));
        Assert.IsTrue(ctrlZ.Ctrl && ctrlZ.Key == Raylib_cs.KeyboardKey.Z);
        Assert.IsTrue(KeyBindingRegistry.TryParseChord("Shift+MouseLeft", out var shiftLmb));
        Assert.IsTrue(shiftLmb.Shift && shiftLmb.Mouse == Raylib_cs.MouseButton.Left);
        Assert.IsTrue(KeyBindingRegistry.TryParseChord("[", out var lBracket) && lBracket.Key == Raylib_cs.KeyboardKey.LeftBracket);
        Assert.IsTrue(KeyBindingRegistry.TryParseChord("1", out var k1) && k1.Key == Raylib_cs.KeyboardKey.One);

        // Test Lua Input.* + KeyBindingManager.* alias, chord claiming, and mid-dispatch rebinding safety
        lua.Global.DoString(@"
            undo_count = 0
            plain_z_count = 0
            hold_count = 0
            rebound_ok = false

            Input.RegisterBinding('undo', 'Ctrl+Z')
            Input.RegisterBinding('plain_z', 'Z')

            -- Higher-specificity chord Ctrl+Z returns true (claims!) so plain_z does NOT also fire
            Input.RegisterPressAction('undo', function()
                undo_count = undo_count + 1
                -- Mutate bindings mid-Update() to verify snapshot safety
                KeyBindingManager.RegisterBinding('dynamic_action', 'E')
                rebound_ok = true
                return true
            end)

            KeyBindingManager.RegisterPressAction('plain_z', function()
                plain_z_count = plain_z_count + 1
                return false
            end)

            Input.BindKeyHold('MouseRight', function()
                hold_count = hold_count + 1
            end)
        ");

        // Frame 1: Ctrl + Z pressed + MouseRight held
        backend.DownKeys.Add(Raylib_cs.KeyboardKey.LeftControl);
        backend.PressedKeys.Add(Raylib_cs.KeyboardKey.Z);
        backend.DownMouse.Add(Raylib_cs.MouseButton.Right);
        input.Update();

        Assert.IsTrue(input.HandledAny);
        Assert.AreEqual(1, lua.Global.GetValueOrDefault<int>("undo_count"));
        Assert.AreEqual(0, lua.Global.GetValueOrDefault<int>("plain_z_count"), "Claimed Ctrl+Z must prevent plain Z from firing.");
        Assert.AreEqual(1, lua.Global.GetValueOrDefault<int>("hold_count"));
        Assert.IsTrue(lua.Global.GetValueOrDefault<bool>("rebound_ok"));
        Assert.IsTrue(lua.Global.DoString("return Input.GetRawKeyState('MouseRight').isDown").Boolean);

        // Frame 2: Plain Z without Ctrl -> plain_z fires cleanly
        backend.DownKeys.Clear();
        backend.DownMouse.Clear();
        input.Update();
        Assert.AreEqual(1, lua.Global.GetValueOrDefault<int>("undo_count"));
        Assert.AreEqual(1, lua.Global.GetValueOrDefault<int>("plain_z_count"));
    }

    [TestMethod]
    public void BundledLuaLibs_PredicatesWithConditionsAndParseArgsNegativeCoords_WorkViaVfsRequire()
    {
        LuaMainThread.MarkMainThread();
        var scriptsPath = Path.GetFullPath(Path.Combine(TestPaths.FindAssetsPath(), "..", "Scripts"));
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsPath));

        using var lua = new LuaState();
        using var host = new ConditionObserverHost(defaultIntervalMs: 100);
        host.BindLua(lua);

        lua.Global.DoString(@"
            local P = require('lib.Predicates')
            local parseargs = require('lib.ParseArgs')
            local inspect = require('lib.Inspect')

            -- 1. Predicates + Conditions integration (delay, latch, P.state)
            underwater = false
            flying = false
            drown_enters = 0
            latched_exits = 0

            Conditions.Observe('underwater', function() return underwater end)
            Conditions.Observe('drowning', P.delay(P.all(P.state('underwater'), P.never(function() return flying end)), 2))
            Conditions.Observe('visited_water', P.latch(P.state('underwater')))

            Conditions.On('drowning:Enter', function() drown_enters = drown_enters + 1 end)
            Conditions.On('visited_water:Exit', function() latched_exits = latched_exits + 1 end)

            -- 2. parseargs handles negative 3D coordinates without turning them into -flags
            local parsed = parseargs.parseArgs('/tp -120 95.5 -45 +force -quiet --biome=""Highlands"" """"')
            tp_cmd = parsed:getArg(1)
            tp_x = parsed:getArg(2)
            tp_y = parsed:getArg(3)
            tp_z = parsed:getArg(4)
            tp_empty = parsed:getArg(5)
            tp_force = parsed:getFlag('force')
            tp_quiet = parsed:getFlag('quiet')
            tp_biome = parsed:getParam('biome')
            tp_neg_flag = parsed:hasFlag('120')

            -- 3. inspect formats tables cleanly
            inspected = inspect({ a = 1, b = 'ok' })
        ");

        // Tick 1: underwater becomes true, visited_water latches next tick, drowning starts delay (timer 0->1)
        lua.Global.DoString("underwater = true");
        host.Advance(100); // underwater=true; drowning sees underwater=true -> timer 1
        host.Advance(100); // drowning timer 2 (still false)
        Assert.AreEqual(0, lua.Global.GetValueOrDefault<int>("drown_enters"));
        host.Advance(100); // drowning becomes true -> :Enter fires!
        Assert.AreEqual(1, lua.Global.GetValueOrDefault<int>("drown_enters"));

        // Leave water: visited_water stays latched true -> zero :Exit events
        lua.Global.DoString("underwater = false");
        host.Advance(100);
        host.Advance(100);
        Assert.IsTrue(lua.Global.DoString("return Conditions.Is('visited_water')").Boolean);
        Assert.AreEqual(0, lua.Global.GetValueOrDefault<int>("latched_exits"));

        // Verify parseargs results
        Assert.AreEqual("/tp", lua.Global.GetValueOrDefault<string>("tp_cmd"));
        Assert.AreEqual("-120", lua.Global.GetValueOrDefault<string>("tp_x"));
        Assert.AreEqual("95.5", lua.Global.GetValueOrDefault<string>("tp_y"));
        Assert.AreEqual("-45", lua.Global.GetValueOrDefault<string>("tp_z"));
        Assert.AreEqual(string.Empty, lua.Global.GetValueOrDefault<string>("tp_empty"));
        Assert.IsTrue(lua.Global.GetValueOrDefault<bool>("tp_force"));
        Assert.IsFalse(lua.Global.GetValueOrDefault<bool>("tp_quiet"));
        Assert.AreEqual("Highlands", lua.Global.GetValueOrDefault<string>("tp_biome"));
        Assert.IsFalse(lua.Global.GetValueOrDefault<bool>("tp_neg_flag"));
        Assert.Contains("ok", lua.Global.GetValueOrDefault<string>("inspected"));
    }

    [TestMethod]
    public void EngineSettings_KeyBindingsSection_LoadsDefaultsOverridesAndCustomActions()
    {
        string toml = @"
[keybindings]
cursor_unlock = 'RightAlt'
toggle_edit = 'F4'
open_console = 'Grave'
";
        var settings = EngineSettings.LoadFromToml(toml);
        var input = new KeyBindingRegistry(new MockInputBackend());
        int loaded = input.ApplySettings(settings);

        Assert.IsGreaterThanOrEqualTo(20, loaded);
        Assert.IsTrue(input.TryGetBinding("cursor_unlock", out var unlock) && unlock.Key == Raylib_cs.KeyboardKey.RightAlt);
        Assert.IsTrue(input.TryGetBinding("toggle_edit", out var edit) && edit.Key == Raylib_cs.KeyboardKey.F4);
        Assert.IsTrue(input.TryGetBinding("open_console", out var console) && console.Key == Raylib_cs.KeyboardKey.Grave);
        // Untouched defaults remain intact
        Assert.IsTrue(input.TryGetBinding("edit_undo", out var undo) && undo.Ctrl && undo.Key == Raylib_cs.KeyboardKey.Z);
    }

    private sealed class MockScreenDrawBackend : IScreenDrawBackend
    {
        public int RectCount { get; private set; }
        public int TextCount { get; private set; }
        public int MeasureCount { get; private set; }
        public ScreenUiInputSnapshot NextInput { get; set; } =
            new(-99999f, -99999f, false, false, false, 0f, Array.Empty<string>(), string.Empty);

        public int GetWidth() => 1280;
        public int GetHeight() => 720;
        public void DrawRect(float x, float y, float width, float height, Raylib_cs.Color color) => RectCount++;
        public void DrawRectLines(float x, float y, float width, float height, float thickness, Raylib_cs.Color color) => RectCount++;
        public void DrawLine(float x1, float y1, float x2, float y2, float thickness, Raylib_cs.Color color) { }
        public void DrawCircle(float cx, float cy, float radius, Raylib_cs.Color color) { }
        public void DrawCircleLines(float cx, float cy, float radius, Raylib_cs.Color color) { }
        public void DrawText(string text, int x, int y, int fontSize, Raylib_cs.Color color) => TextCount++;
        public int MeasureText(string text, int fontSize) { MeasureCount++; return (text?.Length ?? 0) * 8; }
        public void BeginScissor(int x, int y, int width, int height) { }
        public void EndScissor() { }
        public (float X, float Y, bool Visible) WorldToScreen(Vector3 worldPos, Raylib_cs.Camera3D camera) => (640f, 360f, true);
        public ScreenUiInputSnapshot PollUiInput(bool pointerEnabled, bool keyboardEnabled)
            => pointerEnabled || keyboardEnabled
                ? NextInput
                : new ScreenUiInputSnapshot(-99999f, -99999f, false, false, false, 0f, Array.Empty<string>(), string.Empty);
    }

    [TestMethod]
    public void ScreenOverlay_RawDrawAndLunarUI_ButtonRelocksWhileInputRetainsCursorAndTextBoxCaches()
    {
        LuaMainThread.MarkMainThread();
        var scriptsPath = Path.GetFullPath(Path.Combine(TestPaths.FindAssetsPath(), "..", "Scripts"));
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsPath));

        using var lua = new LuaState();
        var backend = new MockScreenDrawBackend();
        var screen = new ScreenOverlay(backend);
        screen.BindLua(lua);

        lua.Global.DoString(@"
            local UI = require('lib.LunarUI')

            raw_draws = 0
            btn_clicks = 0
            submitted_text = ''

            Screen.OnDraw(function()
                raw_draws = raw_draws + 1
                Screen.Draw.Rect(4, 4, 20, 20, UI.Color(255, 0, 0, 200))
            end)

            root = UI.Panel({
                name = 'hud',
                style = { left = 10, top = 10, width = 300, gap = 6, padding = 8, background = UI.Theme.panel }
            })
            btn = root:Button({
                name = 'ping',
                text = 'Ping',
                events = { Click = function() btn_clicks = btn_clicks + 1 end }
            })
            inp = root:Input({
                name = 'cmd',
                placeholder = 'Type...',
                events = { Submit = function(self, e) submitted_text = e.value end }
            })
            logbox = root:TextBox({
                name = 'log',
                text = 'Line one with several words to trigger word wrap cleanly inside box'
            })

            Screen.AddRoot(root)
        ");

        // Frame 1: Initial layout + render (locked cursor)
        screen.RenderFrame(cursorUnlocked: false);
        Assert.AreEqual(1, lua.Global.GetValueOrDefault<int>("raw_draws"));
        Assert.IsGreaterThan(0, backend.RectCount);
        Assert.IsGreaterThan(0, backend.TextCount);
        Assert.IsFalse(screen.ConsumedTextInput);

        // Compute button & input center coordinates from LunarUI resolved bounds
        float btnX = (float)lua.Global.DoString("return btn.bounds.x + btn.bounds.width * 0.5").Number;
        float btnY = (float)lua.Global.DoString("return btn.bounds.y + btn.bounds.height * 0.5").Number;
        float inpX = (float)lua.Global.DoString("return inp.bounds.x + inp.bounds.width * 0.5").Number;
        float inpY = (float)lua.Global.DoString("return inp.bounds.y + inp.bounds.height * 0.5").Number;

        // Frame 2-3: Hold Alt -> press & release Button -> fires Click, but ConsumedTextInput stays FALSE (relocks on Alt release!)
        backend.NextInput = new ScreenUiInputSnapshot(btnX, btnY, true, true, false, 0f, Array.Empty<string>(), string.Empty);
        screen.RenderFrame(cursorUnlocked: true);
        backend.NextInput = new ScreenUiInputSnapshot(btnX, btnY, false, false, true, 0f, Array.Empty<string>(), string.Empty);
        screen.RenderFrame(cursorUnlocked: true);
        Assert.AreEqual(1, lua.Global.GetValueOrDefault<int>("btn_clicks"));
        Assert.IsFalse(screen.ConsumedTextInput, "Clicking a Button must NOT lock cursor into text input mode.");

        // Release Alt -> cursor re-locks and lingering non-text button focus is cleared automatically
        screen.RenderFrame(cursorUnlocked: false);
        Assert.IsFalse(screen.ConsumedKeyboard);

        // Frame 5-6: Hold Alt -> click text Input -> ConsumedTextInput becomes TRUE!
        backend.NextInput = new ScreenUiInputSnapshot(inpX, inpY, true, true, false, 0f, Array.Empty<string>(), string.Empty);
        screen.RenderFrame(cursorUnlocked: true);
        backend.NextInput = new ScreenUiInputSnapshot(inpX, inpY, false, false, true, 0f, Array.Empty<string>(), string.Empty);
        screen.RenderFrame(cursorUnlocked: true);
        Assert.IsTrue(screen.ConsumedTextInput, "Focusing a LunarUI.Input must retain cursor unlock for typing.");

        // Type 'hello' and submit with Enter
        backend.NextInput = new ScreenUiInputSnapshot(inpX, inpY, false, false, false, 0f, new[] { "Enter" }, "hello");
        screen.RenderFrame(cursorUnlocked: true);
        Assert.AreEqual("hello", lua.Global.GetValueOrDefault<string>("submitted_text"));
        Assert.IsTrue(screen.ConsumedTextInput);

        // ClearFocus (e.g. tapping Alt) releases textInput cleanly
        screen.ClearFocus();
        Assert.IsFalse(screen.ConsumedTextInput);

        // Verify TextBox wrap cache prevents character-by-character MeasureText storms on idle frames
        backend.NextInput = new ScreenUiInputSnapshot(-99999f, -99999f, false, false, false, 0f, Array.Empty<string>(), string.Empty);
        int measuresBefore = backend.MeasureCount;
        screen.RenderFrame(cursorUnlocked: false);
        int idleMeasures = backend.MeasureCount - measuresBefore;
        Assert.IsLessThan(25, idleMeasures, $"Expected cached TextBox wrap to avoid per-char MeasureText storm (actual={idleMeasures}).");
    }

    [TestMethod]
    public void ScriptVfsLoader_CommandManagerAndLuaConsole_EndToEndHotReloadAndExecution()
    {
        LuaMainThread.MarkMainThread();
        var scriptsPath = Path.GetFullPath(Path.Combine(TestPaths.FindAssetsPath(), "..", "Scripts"));
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsPath));

        using var lua = new LuaState();
        var inputBackend = new MockInputBackend();
        var input = new KeyBindingRegistry(inputBackend);
        input.ApplySettings(EngineSettings.Default);
        input.BindLua(lua);

        var screenBackend = new MockScreenDrawBackend();
        var screen = new ScreenOverlay(screenBackend);
        screen.BindLua(lua);

        var player = new PlayerNode("Player01") { Position = new Vector3(10f, 95f, 10f) };
        lua.RegisterType<PlayerScriptContext>();
        lua.Global.SetValue("Player", player.ScriptContext);
        lua.RegisterFunction("World.Biomes.GetAt", new Func<float, float, string>((_, _) => "Highlands"));
        lua.RegisterFunction("World.GetTerrainHeight", new Func<float, float, float>((_, _) => 92f));
        lua.RegisterFunction("World.GetSeaLevel", new Func<float>(() => 85f));
        int renderDist = 10;
        lua.RegisterFunction("World.GetRenderDistance", new Func<int>(() => renderDist));
        lua.RegisterFunction("World.SetRenderDistance", new Action<int>(r => renderDist = Math.Clamp(r, 2, 24)));

        var reloaded = new List<string>();
        lua.OnScriptReloaded += path => reloaded.Add(path);

        // 1. Load all self-registering commands via Script.LoadScriptFolder & verify Log.OnMessage
        lua.Global.DoString(@"
            log_seen = {}
            unsub_log = Log.OnMessage(function(level, src, msg)
                log_seen[#log_seen + 1] = level .. ':' .. msg
            end)

            load_res = Script.LoadScriptFolder('Commands')
            loaded_count = load_res.count
            error_count = #load_res.errors

            CM = require('Core.Command.Manager')
            cmd_count_before = #CM.List()

            -- Hot-reload a single command script and confirm zero duplicate commands
            Script.ReloadScript('Commands/Help.lua')
            cmd_count_after = #CM.List()

            print('hello_from_lua_log')
            unsub_log()
            print('after_unsub_ignored')

            -- Initialize the LunarUI Console (starts hidden, bound to toggle_console = Grave)
            Console = require('GUI.Console')
            Console.Init({ visible = false })
        ");

        Assert.AreEqual(0, lua.Global.GetValueOrDefault<int>("error_count"), "All bundled Commands/*.lua should load cleanly.");
        Assert.IsGreaterThanOrEqualTo(9, lua.Global.GetValueOrDefault<int>("loaded_count"));
        Assert.AreEqual(
            lua.Global.GetValueOrDefault<int>("cmd_count_before"),
            lua.Global.GetValueOrDefault<int>("cmd_count_after"),
            "Hot-reloading a command must replace cleanly without duplicates.");
        Assert.IsTrue(reloaded.Any(static p => p.EndsWith("Commands/Help.lua", StringComparison.OrdinalIgnoreCase)));
        Assert.IsTrue(lua.Global.DoString("for _, v in ipairs(log_seen) do if v:find('hello_from_lua_log', 1, true) then return true end end return false").Boolean);
        Assert.IsFalse(lua.Global.DoString("for _, v in ipairs(log_seen) do if v:find('after_unsub_ignored', 1, true) then return true end end return false").Boolean);

        // 2. Press Grave (`) -> opens Console and focuses console_input (suppressing stray '`' char!)
        Assert.IsFalse(lua.Global.DoString("return Console.IsOpen()").Boolean);
        inputBackend.PressedKeys.Add(Raylib_cs.KeyboardKey.Grave);
        input.Update();
        inputBackend.PressedKeys.Clear();

        Assert.IsTrue(lua.Global.DoString("return Console.IsOpen()").Boolean);
        Assert.IsTrue(screen.ConsumedTextInput, "Opening Console should immediately focus its text Input.");

        // Frame with stray '`' character on the opening frame must be suppressed
        screenBackend.NextInput = new ScreenUiInputSnapshot(-99999f, -99999f, false, false, false, 0f, Array.Empty<string>(), "`");
        screen.RenderFrame(cursorUnlocked: true);
        Assert.AreEqual(string.Empty, lua.Global.DoString("return Console._input.text").String);

        // 3. Submit '/lua 6 * 7', '/dist 18', '/fly on', '/tp -20 110 15' directly through the Console Input
        screenBackend.NextInput = new ScreenUiInputSnapshot(-99999f, -99999f, false, false, false, 0f, new[] { "Enter" }, "/lua 6 * 7");
        screen.RenderFrame(cursorUnlocked: true);
        Assert.IsTrue(lua.Global.DoString("return table.concat(Console._logBox.lines, '\\n'):find('42', 1, true) ~= nil").Boolean);

        screenBackend.NextInput = new ScreenUiInputSnapshot(-99999f, -99999f, false, false, false, 0f, new[] { "Enter" }, "dist 18");
        screen.RenderFrame(cursorUnlocked: true);
        Assert.AreEqual(18, renderDist);

        // Cheat gate check: disable cheats -> /fly must be rejected; re-enable -> /fly on & /tp succeed
        lua.Global.DoString("CM.SetCheatsEnabled(false)");
        screenBackend.NextInput = new ScreenUiInputSnapshot(-99999f, -99999f, false, false, false, 0f, new[] { "Enter" }, "fly on");
        screen.RenderFrame(cursorUnlocked: true);
        Assert.IsFalse(player.IsFlying, "Cheat command must be blocked when cheats are disabled.");

        lua.Global.DoString("CM.SetCheatsEnabled(true)");
        screenBackend.NextInput = new ScreenUiInputSnapshot(-99999f, -99999f, false, false, false, 0f, new[] { "Enter" }, "fly on");
        screen.RenderFrame(cursorUnlocked: true);
        Assert.IsTrue(player.IsFlying);

        screenBackend.NextInput = new ScreenUiInputSnapshot(-99999f, -99999f, false, false, false, 0f, new[] { "Enter" }, "tp -20 110 15");
        screen.RenderFrame(cursorUnlocked: true);
        Assert.AreEqual(-20f, player.Position.X, 1e-3f);
        Assert.AreEqual(110f, player.Position.Y, 1e-3f);
        Assert.AreEqual(15f, player.Position.Z, 1e-3f);

        // 4. Press Escape inside Console Input -> closes Console and clears textInput focus
        screenBackend.NextInput = new ScreenUiInputSnapshot(-99999f, -99999f, false, false, false, 0f, new[] { "Escape" }, string.Empty);
        screen.RenderFrame(cursorUnlocked: true);
        Assert.IsFalse(lua.Global.DoString("return Console.IsOpen()").Boolean);
        Assert.IsFalse(screen.ConsumedTextInput);
    }

    [TestMethod]
    public void LeaseTokens_IdempotentClaimsUseScopeMultiGateAndHotReloadSafety()
    {
        LuaMainThread.MarkMainThread();
        using var lua = new LuaState();
        var tokens = new TokenRegistry();
        tokens.BindLua(lua);

        var screen = new ScreenOverlay(new MockScreenDrawBackend(), tokens);
        screen.BindLua(lua);
        var input = new KeyBindingRegistry(new MockInputBackend());
        input.BindLua(lua, tokens);

        lua.Global.DoString(@"
            acquires = 0
            releases = 0
            changes = 0

            PauseToken = Tokens.Create('pause_menu', { description = 'Pause overlay' })
            InvToken = Tokens.Create('inventory', { description = 'Inventory screen' })

            PauseToken:OnAcquire(function() acquires = acquires + 1 end)
            PauseToken:OnRelease(function() releases = releases + 1 end)
            PauseToken:OnChanged(function() changes = changes + 1 end)

            -- Bind one token to multiple consumers, and a second token to Screen.Cursor
            Screen.Cursor.BindToken(PauseToken)
            Input.Suppress.BindToken(PauseToken)
            Screen.Cursor.BindToken(InvToken)

            relA = PauseToken:Acquire({ owner = 'menu', reason = 'open' })
            relB = PauseToken:Acquire({ owner = 'submodal', reason = 'confirm' })
            invRel = InvToken:Acquire('bag')

            -- Double-releasing relA must NOT drop relB's claim
            relA()
            relA()
            count_after_double_relA = PauseToken:GetCount()
            cursor_active_1 = Screen.Cursor.IsActive()
            suppress_active_1 = Input.Suppress.IsActive()

            -- Releasing PauseToken completely drops Input.Suppress, while InvToken keeps Screen.Cursor active!
            relB()
            cursor_active_2 = Screen.Cursor.IsActive()
            suppress_active_2 = Input.Suppress.IsActive()

            -- Hot-reload safety: Tokens.Create('inventory') returns the same live active token
            InvTokenReloaded = Tokens.Create('inventory')
            reloaded_still_active = InvTokenReloaded:IsActive()

            invRel()
            cursor_active_3 = Screen.Cursor.IsActive()

            -- Scoped Use() must release even when callback throws
            local ok = pcall(function()
                PauseToken:Use(function()
                    use_was_active = PauseToken:IsActive()
                    error('simulated failure')
                end)
            end)
            use_threw = not ok
            active_after_use_error = PauseToken:IsActive()
        ");

        Assert.AreEqual(1, lua.Global.GetValueOrDefault<int>("count_after_double_relA"));
        Assert.IsTrue(lua.Global.GetValueOrDefault<bool>("cursor_active_1"));
        Assert.IsTrue(lua.Global.GetValueOrDefault<bool>("suppress_active_1"));
        Assert.IsTrue(lua.Global.GetValueOrDefault<bool>("cursor_active_2"), "Inventory token must keep Screen.Cursor active after PauseToken releases.");
        Assert.IsFalse(lua.Global.GetValueOrDefault<bool>("suppress_active_2"), "Input.Suppress must deactivate when PauseToken releases.");
        Assert.IsTrue(lua.Global.GetValueOrDefault<bool>("reloaded_still_active"));
        Assert.IsFalse(lua.Global.GetValueOrDefault<bool>("cursor_active_3"));
        Assert.IsTrue(lua.Global.GetValueOrDefault<bool>("use_was_active"));
        Assert.IsTrue(lua.Global.GetValueOrDefault<bool>("use_threw"));
        Assert.IsFalse(lua.Global.GetValueOrDefault<bool>("active_after_use_error"), "token:Use() must guarantee claim release on error.");
        Assert.AreEqual(2, lua.Global.GetValueOrDefault<int>("acquires"), "OnAcquire should fire once per 0->1 activation.");
        Assert.AreEqual(2, lua.Global.GetValueOrDefault<int>("releases"), "OnRelease should fire once per 1->0 deactivation.");
    }

    [TestMethod]
    public void ConsoleDragWithoutAltAndMidDragCancel_StaysOnScreenAndRespectsAliasGuards()
    {
        LuaMainThread.MarkMainThread();
        var scriptsPath = Path.GetFullPath(Path.Combine(TestPaths.FindAssetsPath(), "..", "Scripts"));
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsPath));

        using var lua = new LuaState();
        var tokens = new TokenRegistry();
        tokens.BindLua(lua);

        var screenBackend = new MockScreenDrawBackend();
        var screen = new ScreenOverlay(screenBackend, tokens);
        screen.BindLua(lua);

        var inputBackend = new MockInputBackend();
        var input = new KeyBindingRegistry(inputBackend);
        input.ApplySettings(EngineSettings.Default);
        input.BindLua(lua, tokens);
        input.SuppressGate.BindToken(screen.TextInputToken);

        lua.Global.DoString(@"
            Console = require('GUI.Console')
            Console.Init({ visible = false, maxLines = 4 })
            Console.Open()
        ");

        // Frame 1: Initial layout while open -> both Console token and textInput are active
        Assert.IsTrue(screen.CursorGate.IsActive);
        screen.RenderFrame(cursorUnlocked: screen.CursorGate.IsActive);

        float titleX = (float)lua.Global.DoString("return Console._window.bounds.x + 80").Number;
        float titleY = (float)lua.Global.DoString("return Console._window.bounds.y + 12").Number;
        float startLeft = (float)lua.Global.DoString("return Console._window.bounds.x").Number;
        float startTop = (float)lua.Global.DoString("return Console._window.bounds.y").Number;

        // Frame 2: Click Console titlebar WITHOUT holding Alt -> Input blurs, BUT Console token keeps Screen.Cursor active!
        screenBackend.NextInput = new ScreenUiInputSnapshot(titleX, titleY, true, true, false, 0f, Array.Empty<string>(), string.Empty);
        screen.RenderFrame(cursorUnlocked: screen.CursorGate.IsActive);
        Assert.IsFalse(screen.ConsumedTextInput, "Clicking titlebar should blur the Input box.");
        Assert.IsTrue(screen.CursorGate.IsActive, "Console lease token must keep cursor unlocked while dragging titlebar without Alt.");

        // Frame 3: Drag +40, -30 -> Window moves cleanly by (+40, -30)
        screenBackend.NextInput = new ScreenUiInputSnapshot(titleX + 40f, titleY - 30f, true, false, false, 0f, Array.Empty<string>(), string.Empty);
        screen.RenderFrame(cursorUnlocked: screen.CursorGate.IsActive);
        float movedLeft = (float)lua.Global.DoString("return Console._window.bounds.x").Number;
        float movedTop = (float)lua.Global.DoString("return Console._window.bounds.y").Number;
        Assert.AreEqual(startLeft + 40f, movedLeft, 1.5f);
        Assert.AreEqual(startTop - 30f, movedTop, 1.5f);

        // Frame 4: Simulate forced mid-drag cursor re-lock -> CancelPointer must NOT teleport window to -99999!
        screen.RenderFrame(cursorUnlocked: false);
        float afterCancelLeft = (float)lua.Global.DoString("return Console._window.bounds.x").Number;
        float afterCancelTop = (float)lua.Global.DoString("return Console._window.bounds.y").Number;
        Assert.AreEqual(movedLeft, afterCancelLeft, 1.5f, "Mid-drag cursor lock must cancel drag cleanly without teleporting window.");
        Assert.AreEqual(movedTop, afterCancelTop, 1.5f);
        Assert.IsGreaterThanOrEqualTo(0f, afterCancelTop);

        // Verify TextBox public maxLines trimming (no private _rev access needed!)
        lua.Global.DoString(@"
            for i = 1, 10 do Console.Append('line_' .. i) end
            trimmed_count = #Console._logBox.lines
        ");
        Assert.AreEqual(4, lua.Global.GetValueOrDefault<int>("trimmed_count"));

        // Verify CommandManager alias collision protection
        lua.Global.DoString(@"
            local Command = require('Core.Command')
            local CM = require('Core.Command.Manager')
            CM.Clear()
            CM.Register(Command { name = 'alpha', aliases = { 'a' }, run = function() end })
            CM.Register(Command { name = 'beta', aliases = { 'a', 'alpha', 'b' }, run = function() end })
            owner_of_a = CM.Find('a').name
            owner_of_alpha = CM.Find('alpha').name
            owner_of_b = CM.Find('b').name
        ");
        Assert.AreEqual("alpha", lua.Global.GetValueOrDefault<string>("owner_of_a"), "Existing alias 'a' must not be stolen by beta.");
        Assert.AreEqual("alpha", lua.Global.GetValueOrDefault<string>("owner_of_alpha"), "Canonical command 'alpha' must not be shadowed.");
        Assert.AreEqual("beta", lua.Global.GetValueOrDefault<string>("owner_of_b"), "Non-colliding alias 'b' should still register cleanly.");
    }

    [TestMethod]
    public void GameKeys_LifecycleBurnConsumeRollbackReentrancyImmutabilityAndStableIds()
    {
        LuaMainThread.MarkMainThread();
        using var lua = new LuaState();
        var keysA = new GameKeyRegistry();
        var keysB = new GameKeyRegistry();
        keysA.BindLua(lua);

        using var condHost = new ConditionObserverHost(defaultIntervalMs: 50);
        condHost.BindLua(lua);

        // Deterministic IDs match across completely independent registries regardless of load order
        var detB = keysB.GetOrCreate("ancient_vault_code", "4829");

        lua.Global.DoString(@"
            changes = 0
            burns = 0
            consumes = 0
            vault_unlocked_events = 0

            -- 1. Create mutable key, update value, observe consumed state via ConditionObserver
            vault = GameKeys.Create('ancient_vault_code', '4829', { description = 'Vault PIN' })
            vault:OnChanged(function() changes = changes + 1 end)
            vault:OnConsumed(function() consumes = consumes + 1 end)

            Conditions.Observe('vault_spent', function()
                local k = GameKeys.Get('ancient_vault_code')
                return k ~= nil and k:IsConsumed()
            end)
            Conditions.On('vault_spent:Enter', function() vault_unlocked_events = vault_unlocked_events + 1 end)

            set_ok = vault:SetValue('5831')
            val_before = vault:GetValue()
            vault_id = vault:GetId()
            by_id_match = (GameKeys.GetById(vault_id):GetName() == 'ancient_vault_code')

            -- 2. Callback error during Consume() must roll back reservation and leave key Normal & intact
            local errOk = pcall(function()
                vault:Consume(function(v)
                    -- Re-entrancy guard: recursive Consume/SetValue while reserved must fail cleanly!
                    reenter_consume_ok, _ = vault:Consume()
                    reenter_set_ok, _ = vault:SetValue('9999')
                    reserved_inside = vault:IsReserved()
                    error('vault jammed')
                end)
            end)
            consume_error_propagated = not errOk
            still_normal_after_error = vault:IsNormal() and not vault:IsReserved()
            val_after_error = vault:GetValue()

            -- 3. Successful Consume() commits Consumed and scrubs stored value
            consume_ok, unlocked_pin = vault:Consume(function(v)
                return 'UNLOCKED:' .. tostring(v)
            end)
            val_after_consume = vault:GetValue()
            second_consume_ok, _ = vault:Consume()
            set_after_consume_ok, _ = vault:SetValue('0000')

            -- Hot-reload / Create idempotency: calling Create again must NOT revive a consumed key
            vault_recreated = GameKeys.Create('ancient_vault_code', '1111')
            revived_after_create = not vault_recreated:IsConsumed()

            -- 4. Burned key with table value: immutable & deep-cloned on read
            faction = GameKeys.Create('chosen_faction', { name = 'highlands', rank = 1 })
            faction:OnBurned(function() burns = burns + 1 end)
            burn_ok, burned_msg = faction:Burn(function(v)
                return 'JOINED:' .. v.name
            end)
            local leak = faction:GetValue()
            leak.name = 'bandits' -- mutating returned Lua table must NOT affect burned key!
            faction_after_tamper = faction:GetValue().name
            set_after_burn_ok, _ = faction:SetValue({ name = 'bandits' })
            consume_after_burn_ok, _ = faction:Consume()

            -- 5. Non-serializable values (functions / cyclic tables) are rejected
            local fnOk = pcall(function() GameKeys.Create('bad_fn', function() end) end)
            rejected_fn = not fnOk
            local cyc = {}
            cyc.self = cyc
            local cycOk = pcall(function() GameKeys.Create('bad_cyc', cyc) end)
            rejected_cycle = not cycOk

            -- 6. List() preserves consumed key metadata while omitting its value
            local list = GameKeys.List()
            list_count = #list
            for _, item in ipairs(list) do
                if item.name == 'ancient_vault_code' then
                    list_vault_state = item.state
                    list_vault_has_value = (item.value ~= nil)
                end
            end
        ");

        condHost.Advance(60);

        Assert.AreEqual(detB.Id, lua.Global.GetValueOrDefault<string>("vault_id"), "Deterministic ID must match across independent registries.");
        Assert.IsTrue(lua.Global.GetValueOrDefault<bool>("by_id_match"));
        Assert.IsTrue(lua.Global.GetValueOrDefault<bool>("set_ok"));
        Assert.AreEqual("5831", lua.Global.GetValueOrDefault<string>("val_before"));
        Assert.AreEqual(1, lua.Global.GetValueOrDefault<int>("changes"));

        // Rollback & re-entrancy checks
        Assert.IsTrue(lua.Global.GetValueOrDefault<bool>("reserved_inside"));
        Assert.IsFalse(lua.Global.GetValueOrDefault<bool>("reenter_consume_ok"));
        Assert.IsFalse(lua.Global.GetValueOrDefault<bool>("reenter_set_ok"));
        Assert.IsTrue(lua.Global.GetValueOrDefault<bool>("consume_error_propagated"));
        Assert.IsTrue(lua.Global.GetValueOrDefault<bool>("still_normal_after_error"));
        Assert.AreEqual("5831", lua.Global.GetValueOrDefault<string>("val_after_error"));

        // Commit & value scrubbing checks
        Assert.IsTrue(lua.Global.GetValueOrDefault<bool>("consume_ok"));
        Assert.AreEqual("UNLOCKED:5831", lua.Global.GetValueOrDefault<string>("unlocked_pin"));
        Assert.IsTrue(lua.Global.GetValue("val_after_consume").IsNil());
        Assert.IsFalse(lua.Global.GetValueOrDefault<bool>("second_consume_ok"));
        Assert.IsFalse(lua.Global.GetValueOrDefault<bool>("set_after_consume_ok"));
        Assert.IsFalse(lua.Global.GetValueOrDefault<bool>("revived_after_create"));
        Assert.AreEqual(1, lua.Global.GetValueOrDefault<int>("consumes"));
        Assert.AreEqual(1, lua.Global.GetValueOrDefault<int>("vault_unlocked_events"));

        // Burned immutability & deep-clone checks
        Assert.IsTrue(lua.Global.GetValueOrDefault<bool>("burn_ok"));
        Assert.AreEqual("JOINED:highlands", lua.Global.GetValueOrDefault<string>("burned_msg"));
        Assert.AreEqual("highlands", lua.Global.GetValueOrDefault<string>("faction_after_tamper"));
        Assert.IsFalse(lua.Global.GetValueOrDefault<bool>("set_after_burn_ok"));
        Assert.IsFalse(lua.Global.GetValueOrDefault<bool>("consume_after_burn_ok"));
        Assert.AreEqual(1, lua.Global.GetValueOrDefault<int>("burns"));

        // Serialization guard & metadata discovery checks
        Assert.IsTrue(lua.Global.GetValueOrDefault<bool>("rejected_fn"));
        Assert.IsTrue(lua.Global.GetValueOrDefault<bool>("rejected_cycle"));
        Assert.AreEqual(2, lua.Global.GetValueOrDefault<int>("list_count"));
        Assert.AreEqual("consumed", lua.Global.GetValueOrDefault<string>("list_vault_state"));
        Assert.IsFalse(lua.Global.GetValueOrDefault<bool>("list_vault_has_value"));

        // Verify C# snapshot round-trip preserves IDs, burned values, and consumed scrubbed state
        var snaps = keysA.ExportSnapshots();
        var restoredReg = new GameKeyRegistry();
        foreach (var s in snaps) restoredReg.RestoreSnapshot(s);
        Assert.IsTrue(restoredReg.Get("ancient_vault_code")!.IsConsumed);
        Assert.IsNull(restoredReg.Get("ancient_vault_code")!.GetValue());
        Assert.IsTrue(restoredReg.Get("chosen_faction")!.IsBurned);
        Assert.AreEqual(detB.Id, restoredReg.Get("ancient_vault_code")!.Id);
    }
}
