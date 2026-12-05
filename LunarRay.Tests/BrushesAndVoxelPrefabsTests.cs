using System.Numerics;
using LunarRay.Core;
using LunarRay.Core.Access;
using LunarRay.Core.Entities;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.Lua;

namespace LunarRay.Tests;

[TestClass]
public sealed class BrushesAndVoxelPrefabsTests
{
    [TestInitialize]
    public void Setup() => LuaMainThread.MarkMainThread();

    [TestMethod]
    public void BrushRegistry_LoadsUnlimitedBrushesFromToml_AndResolvesDynamicSpecs()
    {
        var settings = EngineSettings.LoadFromToml("""
            [brushes]
            palette = [
                "dirt+grass",
                "dirt",
                "stone",
                "stone+copper",
                "sand",
                "wood",
                "water",
                "lava",
                "cobble",
                "stone+diamond+snow+wet",
                "glass",
                "leaves"
            ]
            mossy_wall = "cobble+grass"
        """);

        using var lua = new LuaState();
        var content = new WorldContentRegistry();
        content.RegisterBlock(new BlockDefinition { Id = "dirt" });
        content.RegisterBlock(new BlockDefinition { Id = "stone" });
        content.RegisterBlock(new BlockDefinition { Id = "cobble" });
        content.RegisterResource(new ResourceDefinition { Id = "copper" });
        content.RegisterResource(new ResourceDefinition { Id = "diamond" });
        content.RegisterCover(new CoverDefinition { Id = "grass" });
        content.RegisterCover(new CoverDefinition { Id = "snow" });
        content.RegisterEffect(new EffectDefinition { Id = "wet" });

        var brushes = BrushRegistry.FromSettings(settings, content);
        brushes.BindLua(lua);

        Assert.AreEqual(12, brushes.Count, "Expected all 12 configured brushes (no 8-brush limit).");
        Assert.HasCount(8, brushes.GetQuickSlots(), "Quick slots should expose the first 8 brushes.");

        var combo = brushes.Resolve("stone+diamond+snow+wet");
        Assert.AreEqual("stone", combo.BlockId);
        Assert.AreEqual("diamond", combo.ResourceId);
        Assert.AreEqual("snow", combo.CoverId);
        Assert.AreEqual("wet", combo.EffectId);

        var alias = brushes.Resolve("mossy_wall");
        Assert.AreEqual("cobble", alias.BlockId);
        Assert.AreEqual("grass", alias.CoverId);

        var luaRes = lua.Global.DoString("""
            local count = Brushes.Count()
            local quick = Brushes.GetQuickSlots()
            local extra = Brushes.Register("gilded_stone", "stone+gold")
            local resolved = Brushes.Resolve("gilded_stone")
            return count, #quick, extra.slot, resolved.block, resolved.resource
        """);
        Assert.AreEqual(12.0, luaRes.Tuple[0].Number);
        Assert.AreEqual(8.0, luaRes.Tuple[1].Number);
        Assert.AreEqual(13.0, luaRes.Tuple[2].Number);
        Assert.AreEqual("stone", luaRes.Tuple[3].String);
        Assert.AreEqual("gold", luaRes.Tuple[4].String);
    }

    [TestMethod]
    public void VoxelModelLoader_ParsesAssetStudioMultiResolutionLayers_AndMeshesCleanly()
    {
        const string assetStudioYaml = """
            gridsize: [3, 3]

            brushes:
              0: null
              1: "dirt+grass"
              3: "stone"
              12: "stone+copper"

            Layers:
              layer_0:
                name: "Base Pillars"
                gridsize: [3, 3]
                content: |
                  03:00:03
                  00:00:00
                  03:00:03
              layer_1:
                name: "Subdivided Arch Top"
                gridsize: [6, 6]
                content: |
                  12:12:12:12:12:12
                  12:00:00:00:00:12
                  12:00:00:00:00:12
                  12:00:00:00:00:12
                  12:00:00:00:00:12
                  12:12:12:12:12:12
            """;

        var brushes = new BrushRegistry();
        var model = VoxelModelLoader.ParseYaml(assetStudioYaml);
        Assert.AreEqual(3, model.BaseWidth);
        Assert.AreEqual(3, model.BaseDepth);
        Assert.AreEqual(2, model.Height);
        Assert.AreEqual("stone+copper", model.Brushes[12]);

        var built = VoxelModelLoader.BuildOctree(model, brushes);
        Assert.AreEqual(4, built.RootSize);
        Assert.AreEqual(2, built.BaseDepth);
        Assert.IsGreaterThan(20, built.FilledCellCount);

        var mesh = OctreeMesher.GenerateMesh(built.World.Root, Vector3.Zero, built.RootSize, built.BaseDepth, static _ => false);
        Assert.IsGreaterThan(0, mesh.TotalTriangleCount, "AssetStudio octree should mesh into triangles.");
    }

    [TestMethod]
    public void VoxelEntityRaycast_RespectsHollowArchway_MicroScale_AndYawRotation()
    {
        // 3x2x1 archway: left pillar (x=0), empty center (x=1, y=0), right pillar (x=2), top lintel (y=1)
        const string archwayYaml = """
            gridsize: [3, 1]

            brushes:
              0: null
              3: "stone"

            Layers:
              layer_0:
                name: "Pillars"
                gridsize: [3, 1]
                content: |
                  03:00:03
              layer_1:
                name: "Lintel"
                gridsize: [3, 1]
                content: |
                  03:03:03
            """;

        using var lua = new LuaState();
        var content = new WorldContentRegistry();
        var manager = new EntityManager(content, new AccessManager(), null, lua);
        manager.BindLua(lua);

        var arch = manager.SpawnFromModelYaml(archwayYaml, new Vector3(0f, 0f, 0f), yawDeg: 0f, voxelScale: 1.0f);

        // Ray straight through the hollow archway center (x=0, y=0.5, z=-5 -> +Z) MUST miss!
        bool hitHole = manager.TryRaycast(new Vector3(0f, 0.5f, -5f), Vector3.UnitZ, 20f, out _);
        Assert.IsFalse(hitHole, "Local octree raycast must pass through hollow center of an AssetStudio model.");

        // Ray hitting the top lintel (x=0, y=1.5, z=-5 -> +Z) MUST hit cell (1, 1, 0) with normal (0, 0, -1)
        bool hitLintel = manager.TryRaycast(new Vector3(0f, 1.5f, -5f), Vector3.UnitZ, 20f, out var hit);
        Assert.IsTrue(hitLintel);
        Assert.AreEqual(arch.EntityId, hit.Entity.EntityId);
        Assert.AreEqual(new VoxelGridCell(1, 1, 0), hit.HitCell);
        Assert.AreEqual(new VoxelGridCell(1, 1, -1), hit.AdjacentCell);
        Assert.AreEqual(-1f, hit.Normal.Z, 0.01f);

        // Rotate archway 90 deg yaw: now the 3-wide archway runs along Z (so ray along +X hits the lintel!)
        arch.SetYaw(90f);
        bool hitRotatedLintel = manager.TryRaycast(new Vector3(-5f, 1.5f, 0f), Vector3.UnitX, 20f, out var rotHit);
        Assert.IsTrue(hitRotatedLintel, "Rotated voxel entity raycast should align with yaw transform.");
        Assert.AreEqual(new VoxelGridCell(1, 1, 0), rotHit.HitCell);

        // Micro-voxel scale (0.25): 3x2x1 archway becomes 0.75 x 0.50 x 0.25 world units
        var microArch = manager.SpawnFromModelYaml(archwayYaml, new Vector3(10f, 0f, 0f), yawDeg: 0f, voxelScale: 0.25f);
        var microSize = microArch.WorldBoundsMax - microArch.WorldBoundsMin;
        Assert.AreEqual(0.75f, microSize.X, 0.01f);
        Assert.AreEqual(0.50f, microSize.Y, 0.01f);
        Assert.AreEqual(0.25f, microSize.Z, 0.01f);
    }

    [TestMethod]
    public void BuildableGrid_PrunesDisconnectedBlocksAndAttachedChildrenOnNextTick_AndDestroysOnAnchorRemoval()
    {
        using var lua = new LuaState();
        var content = new WorldContentRegistry();
        content.RegisterPrefab(new PrefabDefinition
        {
            Id = "sensor",
            Name = "Sensor",
            Kind = "entity",
            Solid = false,
            Bounds = new PrefabBoundsSpec { Size = [0.5f, 0.5f, 0.5f], Offset = [0f, 0.25f, 0f] },
        }, lua);

        var manager = new EntityManager(content, new AccessManager(), null, lua);
        manager.BindLua(lua);

        var grid = manager.SpawnBuildableGrid("stone", new Vector3(10f, 0f, 10f), yawDeg: 0f, gridRootSize: 16);
        var anchor = grid.VoxelGrid!.AnchorCell; // (8, 0, 8)
        var bridge = new VoxelGridCell(anchor.X + 1, anchor.Y, anchor.Z);
        var tip = new VoxelGridCell(anchor.X + 2, anchor.Y, anchor.Z);

        Assert.IsTrue(manager.PlaceGridVoxel(grid, bridge, "cobble"));
        Assert.IsTrue(manager.PlaceGridVoxel(grid, tip, "wood"));
        Assert.AreEqual(3, grid.VoxelGrid.OccupiedCellCount);

        // Attach a child device directly onto the tip block
        var sensor = manager.Spawn("sensor", Vector3.Zero);
        Assert.IsTrue(manager.AttachToGrid(sensor, grid, tip));
        Assert.AreEqual(12f, sensor.Position.X, 0.01f);
        Assert.AreEqual(1f, sensor.Position.Y, 0.01f);

        // Moving parent grid propagates world transform to attached child
        grid.SetPosition(new Vector3(20f, 2f, 10f));
        Assert.AreEqual(22f, sensor.Position.X, 0.01f);
        Assert.AreEqual(3f, sensor.Position.Y, 0.01f);

        var destroyedIds = new List<string>();
        manager.OnEntityDestroying += e => destroyedIds.Add(e.EntityId);

        // Remove the middle bridge block: tip & sensor are still alive until next Tick!
        Assert.IsTrue(manager.RemoveGridVoxel(grid, bridge));
        Assert.IsTrue(grid.VoxelGrid.HasCell(tip));
        Assert.IsTrue(sensor.IsAlive);

        // Next tick prunes disconnected tip cell AND destroys attached child sensor cleanly
        manager.Tick(0.016f);
        Assert.IsFalse(grid.VoxelGrid.HasCell(tip), "Disconnected block should be pruned on next tick.");
        Assert.IsTrue(grid.VoxelGrid.HasCell(anchor), "Anchor block should remain intact.");
        Assert.AreEqual(1, grid.VoxelGrid.OccupiedCellCount);
        Assert.IsFalse(sensor.IsAlive, "Child entity built on disconnected block must be destroyed on next tick.");
        CollectionAssert.Contains(destroyedIds, sensor.EntityId);

        // Removing the anchor cell destroys the entire grid on next tick
        Assert.IsTrue(manager.RemoveGridVoxel(grid, anchor));
        manager.Tick(0.016f);
        Assert.IsFalse(grid.IsAlive, "Removing anchor cell should destroy the entire grid on next tick.");
        Assert.IsFalse(manager.Contains(grid.EntityId));
    }

    [TestMethod]
    public void AuthoredModel_WithEnforceConnectivityFalse_PreservesFloatingVoxels()
    {
        const string floatingCrystalYaml = """
            gridsize: [3, 1]
            brushes:
              0: null
              3: "stone"
            Layers:
              layer_0:
                name: "Floating Pair"
                gridsize: [3, 1]
                content: |
                  03:00:03
            """;

        var manager = new EntityManager(new WorldContentRegistry(), new AccessManager());
        var model = manager.SpawnFromModelYaml(floatingCrystalYaml, Vector3.Zero, enforceConnectivity: false);
        Assert.AreEqual(2, model.VoxelGrid!.OccupiedCellCount);

        manager.Tick(0.016f);
        Assert.IsTrue(model.IsAlive);
        Assert.AreEqual(2, model.VoxelGrid.OccupiedCellCount, "Non-connectivity authored models must keep intentionally floating voxels.");
    }

    [TestMethod]
    public void ReviewFixes_CollapsedLeafSurfaceHit_PaletteAliases_AttachmentCycles_AndNonConnectivitySupportCleanup()
    {
        // 1. Collapsed uniform 2x2x2 cube reports exact surface hit cell (not collapsed leaf center)
        const string uniform2x2x2 = """
            gridsize: [2, 2]
            brushes:
              0: null
              3: "stone"
            Layers:
              layer_0:
                gridsize: [2, 2]
                content: |
                  03:03
                  03:03
              layer_1:
                gridsize: [2, 2]
                content: |
                  03:03
                  03:03
            """;

        var content = new WorldContentRegistry();
        content.RegisterBlock(new BlockDefinition { Id = "cobble" });
        content.RegisterCover(new CoverDefinition { Id = "grass" });
        content.RegisterPrefab(new PrefabDefinition { Id = "lamp", Name = "Lamp", Kind = "entity", Solid = false });

        // 2. Palette entry referencing a configured alias expands the alias instead of shadowing it
        var aliasSettings = EngineSettings.LoadFromToml("""
            [brushes]
            palette = ["mossy_wall"]
            mossy_wall = "cobble+grass"
        """);
        var brushes = BrushRegistry.FromSettings(aliasSettings, content);
        var resolvedAlias = brushes.Resolve("mossy_wall");
        Assert.AreEqual("cobble", resolvedAlias.BlockId, "Palette alias should expand to target block ID.");
        Assert.AreEqual("grass", resolvedAlias.CoverId, "Palette alias should expand to target cover ID.");
        Assert.AreEqual("cobble", brushes.GetByIndex(0).BlockId);

        var manager = new EntityManager(content, new AccessManager(), null, null, brushes);
        var block = manager.SpawnFromModelYaml(uniform2x2x2, Vector3.Zero, enforceConnectivity: false);

        // Model spans local X=[-1..1], Y=[0..2], Z=[-1..1]; hitting bottom-left front corner (x=-0.5, y=0.5, z=-5 -> +Z)
        // maps to octree cell (0, 0, 0) with exterior neighbor (0, 0, -1), NOT leaf center (1, 1, 1)!
        Assert.IsTrue(manager.TryRaycast(new Vector3(-0.5f, 0.5f, -5f), Vector3.UnitZ, 20f, out var hitA));
        Assert.AreEqual(new VoxelGridCell(0, 0, 0), hitA.HitCell);
        Assert.AreEqual(new VoxelGridCell(0, 0, -1), hitA.AdjacentCell);

        // Hitting top-right front corner (x=+0.5, y=1.5, z=-5 -> +Z) maps to cell (1, 1, 0) with neighbor (1, 1, -1)
        Assert.IsTrue(manager.TryRaycast(new Vector3(0.5f, 1.5f, -5f), Vector3.UnitZ, 20f, out var hitB));
        Assert.AreEqual(new VoxelGridCell(1, 1, 0), hitB.HitCell);
        Assert.AreEqual(new VoxelGridCell(1, 1, -1), hitB.AdjacentCell);

        // 3. Attachment cycle prevention: B -> A succeeds, then A -> B is rejected cleanly (no stack overflow)
        var gridA = manager.SpawnBuildableGrid("stone", new Vector3(10, 0, 0));
        var gridB = manager.SpawnBuildableGrid("stone", new Vector3(14, 0, 0));
        Assert.IsTrue(manager.AttachToGrid(gridB, gridA, gridA.VoxelGrid!.AnchorCell));
        Assert.IsFalse(manager.AttachToGrid(gridA, gridB, gridB.VoxelGrid!.AnchorCell), "Cyclic grid attachment must be rejected.");

        // 4. Non-connectivity grid/model still destroys attached child when its support cell is removed
        var lamp = manager.Spawn("lamp", Vector3.Zero);
        Assert.IsTrue(manager.AttachToGrid(lamp, block, new VoxelGridCell(0, 1, 0)));
        Assert.IsTrue(manager.RemoveGridVoxel(block, new VoxelGridCell(0, 1, 0)));
        manager.Tick(0.016f);
        Assert.IsFalse(lamp.IsAlive, "Child attached to removed support cell must be destroyed even when enforceConnectivity=false.");
        Assert.IsTrue(block.IsAlive, "Non-connectivity model itself remains alive after removing one cell.");

        // 5. Placing a disconnected block on a connectivity-enforced grid schedules next-tick pruning
        var floatingCell = new VoxelGridCell(gridA.VoxelGrid.AnchorCell.X + 4, 0, gridA.VoxelGrid.AnchorCell.Z);
        Assert.IsTrue(manager.PlaceGridVoxel(gridA, floatingCell, "stone"));
        manager.Tick(0.016f);
        Assert.IsFalse(gridA.VoxelGrid.HasCell(floatingCell), "Disconnected voxel placed on a connectivity-enforced grid must be pruned on next tick.");
    }

    [TestMethod]
    public void VoxelModelLoader_CoarseAndAsymmetricLayers_StampFullHorizontalFootprint()
    {
        // Case 1: 1x1 layer inside a 2x2 base grid must occupy the full 2x1x2 footprint (all 4 base cells)
        const string coarseLayerYaml = """
            gridsize: [2, 2]
            brushes:
              0: null
              3: "stone"
            Layers:
              layer_0:
                gridsize: [1, 1]
                content: |
                  03
            """;

        var brushes = new BrushRegistry();
        var coarseModel = VoxelModelLoader.ParseYaml(coarseLayerYaml);
        var coarseBuilt = VoxelModelLoader.BuildOctree(coarseModel, brushes);
        Assert.AreEqual(4, coarseBuilt.FilledCellCount, "1x1 cell in a 2x2 base grid should stamp all 4 base cells.");

        var manager = new EntityManager(new WorldContentRegistry(), new AccessManager(), null, null, brushes);
        var coarseEnt = manager.SpawnFromModelYaml(coarseLayerYaml, Vector3.Zero, enforceConnectivity: false);
        Assert.AreEqual(4, coarseEnt.VoxelGrid!.OccupiedCellCount);
        Assert.IsTrue(coarseEnt.VoxelGrid.HasCell(new VoxelGridCell(0, 0, 0)));
        Assert.IsTrue(coarseEnt.VoxelGrid.HasCell(new VoxelGridCell(1, 0, 0)));
        Assert.IsTrue(coarseEnt.VoxelGrid.HasCell(new VoxelGridCell(0, 0, 1)));
        Assert.IsTrue(coarseEnt.VoxelGrid.HasCell(new VoxelGridCell(1, 0, 1)));

        // Case 2: Asymmetric 4x2 layer inside a 2x2 base grid (2x subdivided in X, 1x in Z)
        // A single filled cell at (ix=0, iz=0) spans local X=[0..0.5], Z=[0..1.0], Y=[0..1.0] -> 1 x 2 x 2 = 4 sub-voxels
        const string asymmetricLayerYaml = """
            gridsize: [2, 2]
            brushes:
              0: null
              3: "stone"
            Layers:
              layer_0:
                gridsize: [4, 2]
                content: |
                  03:00:00:00
                  00:00:00:00
            """;

        var asymModel = VoxelModelLoader.ParseYaml(asymmetricLayerYaml);
        var asymBuilt = VoxelModelLoader.BuildOctree(asymModel, brushes);
        Assert.AreEqual(4, asymBuilt.FilledCellCount, "Single 0.5x1.0x1.0 cell at subFactor=2 should stamp 4 sub-voxels.");

        // Spawn at (10, 0, 0): content min=(0,0,0), max=(0.5,1,1), centered at X=0.25, Z=0.5 -> world X=[9.75..10.25], Z=[-0.5..0.5]
        var asymEnt = manager.SpawnFromModelYaml(asymmetricLayerYaml, new Vector3(10f, 0f, 0f), enforceConnectivity: false);
        // Raycast across both front half (Z=-0.25) and back half (Z=+0.25) of the Z span must hit solid geometry
        Assert.IsTrue(manager.TryRaycast(new Vector3(10f, 5f, -0.25f), -Vector3.UnitY, 10f, out var hitFront) && ReferenceEquals(hitFront.Entity, asymEnt),
            "Front half of asymmetric Z footprint must be solid.");
        Assert.IsTrue(manager.TryRaycast(new Vector3(10f, 5f, 0.25f), -Vector3.UnitY, 10f, out var hitBack) && ReferenceEquals(hitBack.Entity, asymEnt),
            "Back half of asymmetric Z footprint must be solid.");
        // Just outside the 0.5-wide X footprint must miss
        Assert.IsFalse(manager.TryRaycast(new Vector3(10.5f, 5f, 0f), -Vector3.UnitY, 10f, out _),
            "Empty neighboring X sub-cell must remain empty.");
    }
}
