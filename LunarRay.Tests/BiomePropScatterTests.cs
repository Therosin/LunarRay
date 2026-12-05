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
using LunarRay.Assets;
using LunarRay.Core;
using LunarRay.Core.Access;
using LunarRay.Core.Entities;
using LunarRay.Core.Persistence;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.Core.World.Streaming;
using LunarRay.FileSystem;
using LunarRay.Lua;

namespace LunarRay.Tests;

[TestClass]
public sealed class BiomePropScatterTests
{
    private int _prevWorldHeight;
    private float _prevSeaLevel;
    private VirtualFileSystem? _prevAssetsMount;

    [TestInitialize]
    public void CaptureTerrainGlobals()
    {
        _prevWorldHeight = OctreeBiomeTerrainGenerator.WorldHeight;
        _prevSeaLevel = OctreeBiomeTerrainGenerator.SeaLevel;
        _prevAssetsMount = LuaFSBinder.GetMountedVFS("assets");
    }

    [TestCleanup]
    public void RestoreTerrainGlobals()
    {
        OctreeBiomeTerrainGenerator.WorldHeight = _prevWorldHeight;
        OctreeBiomeTerrainGenerator.SeaLevel = _prevSeaLevel;
        BiomeMacroWorld.ClearCache();
        if (_prevAssetsMount is null)
            LuaFSBinder.UnmountVFS("assets");
        else
            LuaFSBinder.MountVFS(_prevAssetsMount);
    }

    private static OctreeChunkStreamer CreateStreamer()
    {
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", TestPaths.FindAssetsPath()));
        OctreeBiomeTerrainGenerator.ConfigureWorldScale(256, 85f);

        var catalog = BiomeAssetCatalog.LoadFromAssetsVfs();
        var templates = TemplateAssetCatalog.LoadFromAssetsVfs();
        var provider = new RegionGridBiomeProvider(catalog.Keys, regionSize: 256, seed: 1337);

        var streamer = new OctreeChunkStreamer
        {
            ChunkResolution = 16,
            CellSize = 1f,
            LoadRadius = 1,
            MinStreamChunkY = 0,
            MaxStreamChunkY = 3,
            BiomeProvider = provider,
            ContentRegistry = WorldContentRegistry.LoadFromAssetsVfs(),
        };
        streamer.ConfigureStreamingWorld(catalog, templates, worldSeed: 1337, chunkDepth: 4);
        return streamer;
    }

    private static IReadOnlyList<BiomePropInstance> FindPopulatedColumn(
        BiomePropManager props,
        out int chunkX,
        out int chunkZ)
    {
        for (int cx = 0; cx < 6; cx++)
        {
            for (int cz = 0; cz < 6; cz++)
            {
                var found = props.GetPropsInChunk(cx, cz);
                if (found.Count > 0)
                {
                    chunkX = cx;
                    chunkZ = cz;
                    return found;
                }
            }
        }

        chunkX = 0;
        chunkZ = 0;
        return [];
    }

    [TestMethod]
    public void PropScatter_IsDeterministicAcrossCacheAndManagerInstances()
    {
        var streamer = CreateStreamer();
        using var props = new BiomePropManager(streamer, streamer.ContentRegistry, null, null, EngineSettings.Default);

        var first = FindPopulatedColumn(props, out int cx, out int cz);
        Assert.IsNotEmpty(first, "Expected at least one biome prop in the first 6x6 chunk columns.");
        foreach (var prop in first)
        {
            Assert.IsTrue(AssetLoader.Exists(prop.ModelPath), $"Prop model must resolve in the assets VFS: {prop.ModelPath}");
            Assert.IsGreaterThan(prop.WorldBoundsMin.Y, prop.WorldBoundsMax.Y, "Prop world bounds must be non-degenerate.");
        }

        props.InvalidateChunkCache();
        var regenerated = props.GetPropsInChunk(cx, cz);
        Assert.HasCount(first.Count, regenerated);
        for (int i = 0; i < first.Count; i++)
        {
            Assert.AreEqual(first[i].Id, regenerated[i].Id, "Prop IDs must be stable across cache invalidation.");
            Assert.AreEqual(first[i].Position, regenerated[i].Position, "Prop positions must not drift.");
            Assert.AreEqual(first[i].YawDeg, regenerated[i].YawDeg, 1e-4f);
            Assert.AreEqual(first[i].UniformScale, regenerated[i].UniformScale, 1e-4f);
        }

        using var other = new BiomePropManager(streamer, streamer.ContentRegistry, null, null, EngineSettings.Default);
        var fromOtherInstance = other.GetPropsInChunk(cx, cz);
        CollectionAssert.AreEqual(
            first.Select(static p => p.Id).ToArray(),
            fromOtherInstance.Select(static p => p.Id).ToArray(),
            "A fresh manager with the same seed must regenerate the same props.");
    }

    [TestMethod]
    public void PrepareFrame_GeneratesNearbyColumnsOverMultipleFrames()
    {
        var streamer = CreateStreamer();
        using var props = new BiomePropManager(streamer, streamer.ContentRegistry) { RenderDistance = 24f };

        props.PrepareFrame(new(8f, 0f, 8f));
        Assert.IsGreaterThan(0, props.CachedChunkColumnCount);
        Assert.IsLessThan(25, props.CachedChunkColumnCount);

        for (int frame = 0; frame < 10; frame++)
            props.PrepareFrame(new(8f, 0f, 8f));
        Assert.AreEqual(25, props.CachedChunkColumnCount);
    }

    [TestMethod]
    public void QueryRadius_RejectsInvalidAndOversizedSearchesWithoutGeneratingColumns()
    {
        var streamer = CreateStreamer();
        using var props = new BiomePropManager(streamer, streamer.ContentRegistry);

        Assert.IsEmpty(props.QueryRadius(Vector3.Zero, 16_000f));
        Assert.IsEmpty(props.QueryRadius(Vector3.Zero, float.NaN));
        Assert.IsEmpty(props.QueryRadius(new(0f, float.PositiveInfinity, 0f), 8f));
        Assert.IsEmpty(props.QueryRadius(new(float.MaxValue, 0f, 0f), 8f));
        Assert.AreEqual(0, props.CachedChunkColumnCount);

        var populated = FindPopulatedColumn(props, out _, out _);
        Assert.IsNotEmpty(populated);
        var prop = populated[0];
        Assert.IsTrue(props.QueryRadius(prop.Position, 1f).Any(found => found.Id == prop.Id));
    }

    [TestMethod]
    public void Raycast_DiagonalMissOnlyGeneratesCorridorColumns()
    {
        var streamer = CreateStreamer();
        using var props = new BiomePropManager(streamer, streamer.ContentRegistry);
        var origin = new Vector3(8f, 1000f, 8f);

        Assert.IsFalse(props.TryRaycast(origin, new Vector3(1f, 0f, 1f), 384f, out _));
        Assert.IsGreaterThan(0, props.CachedChunkColumnCount);
        Assert.IsLessThan(160, props.CachedChunkColumnCount);
    }

    [TestMethod]
    public void PropPrefabs_BuildCutoutCanopyMeshes()
    {
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", TestPaths.FindAssetsPath()));
        var registry = WorldContentRegistry.LoadFromAssetsVfs();
        var brushes = BrushRegistry.FromSettings(EngineSettings.Default, registry);

        var cases = new (string Path, bool ExpectCutout)[]
        {
            ("Prefabs/Props/oak_tree.yml", true),
            ("Prefabs/Props/pine_tree.yml", true),
            ("Prefabs/Props/boulder.yml", false),
        };

        foreach (var (path, expectCutout) in cases)
        {
            var model = VoxelModelLoader.LoadFromAssetsVfs(path);
            Assert.IsNotNull(model, $"{path} must parse as an AssetStudio voxel model.");
            var built = VoxelModelLoader.BuildOctree(model, brushes);
            Assert.IsGreaterThan(0, built.FilledCellCount, $"{path} must stamp solid voxels.");

            var mesh = OctreeMesher.GenerateMesh(
                built.World.Root,
                System.Numerics.Vector3.Zero,
                built.RootSize,
                built.BaseDepth,
                static _ => false,
                contentRegistry: registry);

            Assert.IsNotEmpty(mesh.VerticesByMaterial, $"{path} must produce renderable mesh vertices.");
            bool hasCutout = mesh.OpacityByMaterial.Values.Contains(VoxelOpacity.Cutout);
            Assert.AreEqual(expectCutout, hasCutout, $"{path} cutout canopy mismatch.");
        }
    }

    [TestMethod]
    public void WorldProps_LuaBindingsQueryAndRemove()
    {
        LuaMainThread.MarkMainThread();
        var streamer = CreateStreamer();
        using var props = new BiomePropManager(streamer, streamer.ContentRegistry, null, null, EngineSettings.Default);
        using var lua = new LuaState();
        props.BindLua(lua);

        Assert.IsTrue(lua.Global.DoString("return World.Props.IsEnabled()").Boolean);

        var populated = FindPopulatedColumn(props, out int cx, out int cz);
        Assert.IsNotEmpty(populated);
        int expected = populated.Count;

        var luaCount = lua.Global.DoString($"return #World.Props.GetInChunk({cx}, {cz})").Number;
        Assert.AreEqual(expected, (int)luaCount, "World.Props.GetInChunk must expose every scattered prop.");

        string propId = populated[0].Id;
        Assert.IsTrue(lua.Global.DoString($"return World.Props.Remove([[{propId}]])").Boolean);
        Assert.IsTrue(props.IsRemoved(propId), "Removal through Lua must reach the manager's delta set.");

        var luaRemoved = lua.Global.DoString("return World.Props.GetRemovedCount()").Number;
        Assert.AreEqual(1, (int)luaRemoved, "GetRemovedCount must reflect Lua-driven removals.");

        var queryType = lua.Global.DoString("return type(World.Props.QueryRadius(0, 0, 0, 8))").String;
        Assert.AreEqual("table", queryType, "World.Props.QueryRadius must return a Lua table.");
    }

    [TestMethod]
    public void PropDeltas_PersistOnlyRemovedIdsAndRestoreOnLoad()
    {
        string dataDir = Path.Combine(Path.GetTempPath(), $"lunar_props_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataDir);
        try
        {
            var streamer = CreateStreamer();
            var persistence = new WorldPersistenceService(dataDir, "props_test");
            var settings = EngineSettings.Default;

            var props = new BiomePropManager(streamer, streamer.ContentRegistry, null, null, settings);
            persistence.BindRuntime(streamer, null, null, null, null, null, null, null, null, null, null, null, props);

            var populated = FindPopulatedColumn(props, out _, out _);
            Assert.IsNotEmpty(populated);
            string propId = populated[0].Id;
            Assert.IsTrue(props.RemoveProp(propId));

            Assert.IsTrue(persistence.SaveWorld(out var saveError), saveError);
            string deltaPath = persistence.GetPropDeltasPath();
            Assert.IsTrue(File.Exists(deltaPath), "Removing a prop must write prop_deltas.json.");
            StringAssert.Contains(File.ReadAllText(deltaPath), propId);

            var restored = new BiomePropManager(streamer, streamer.ContentRegistry, null, null, settings);
            persistence.BindRuntime(streamer, null, null, null, null, null, null, null, null, null, null, null, restored);
            Assert.IsTrue(persistence.LoadWorld("props_test", out var loadError, reloadChunks: false), loadError);
            Assert.IsTrue(restored.IsRemoved(propId), "Removed prop delta must survive a save/load round-trip.");
            Assert.AreEqual(1, restored.RemovedCount);

            // With no deltas left, saving deletes the file so untouched worlds stay zero-byte.
            Assert.IsTrue(restored.RestoreProp(propId));
            Assert.IsTrue(persistence.SaveWorld(out var secondSaveError), secondSaveError);
            Assert.IsFalse(File.Exists(deltaPath), "A world without prop deltas must not keep prop_deltas.json.");
        }
        finally
        {
            Directory.Delete(dataDir, recursive: true);
        }
    }

    [TestMethod]
    public void PropDeltas_UnreadableFileFailsLoadInsteadOfClearing()
    {
        string dataDir = Path.Combine(Path.GetTempPath(), $"lunar_props_corrupt_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataDir);
        try
        {
            var streamer = CreateStreamer();
            var persistence = new WorldPersistenceService(dataDir, "corrupt_props");
            var props = new BiomePropManager(streamer, streamer.ContentRegistry, null, null, EngineSettings.Default);
            persistence.BindRuntime(streamer, null, null, null, null, null, null, null, null, null, null, null, props);

            var populated = FindPopulatedColumn(props, out _, out _);
            Assert.IsNotEmpty(populated);
            string propId = populated[0].Id;
            Assert.IsTrue(props.RemoveProp(propId));
            Assert.IsTrue(persistence.SaveWorld(out var saveError), saveError);

            // Corrupt another world's delta file: loading it must fail before the runtime is cleared.
            string otherWorldDir = persistence.GetWorldDirectory("other_world");
            Directory.CreateDirectory(otherWorldDir);
            string corruptDeltaPath = persistence.GetPropDeltasPath("other_world");
            File.WriteAllText(corruptDeltaPath, "{ not valid json");

            string activeWorld = persistence.WorldId;
            bool loaded = persistence.LoadWorld("other_world", out var loadError, reloadChunks: false);

            Assert.IsFalse(loaded, "Unreadable prop deltas must abort the load.");
            StringAssert.Contains(loadError, "prop_deltas.json");
            Assert.AreEqual(activeWorld, persistence.WorldId, "A failed load must not switch the active world.");
            Assert.IsTrue(props.IsRemoved(propId), "A failed load must leave in-memory prop deltas intact.");
            Assert.IsTrue(File.Exists(corruptDeltaPath), "The unreadable delta file must be preserved for recovery.");

            // Autosave must keep writing the healthy world and never delete the corrupt target file.
            Assert.IsTrue(persistence.SaveWorld(out var secondSaveError), secondSaveError);
            Assert.AreEqual(activeWorld, persistence.WorldId);
            Assert.IsTrue(File.Exists(corruptDeltaPath), "Autosave must not delete the unreadable target delta file.");
        }
        finally
        {
            Directory.Delete(dataDir, recursive: true);
        }
    }

    [TestMethod]
    public void PropConversion_EntityTagRestoresDeltaWhenFileMissing()
    {
        string dataDir = Path.Combine(Path.GetTempPath(), $"lunar_props_convert_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataDir);
        try
        {
            var streamer = CreateStreamer();
            var persistence = new WorldPersistenceService(dataDir, "convert_recovery");
            var registry = streamer.ContentRegistry!;
            var entities = new EntityManager(
                registry,
                new AccessManager(),
                brushes: BrushRegistry.FromSettings(EngineSettings.Default, registry));
            var props = new BiomePropManager(streamer, registry, null, entities, EngineSettings.Default);
            persistence.BindRuntime(streamer, entities, null, null, null, null, null, null, null, null, null, null, props);

            var populated = FindPopulatedColumn(props, out _, out _);
            Assert.IsNotEmpty(populated);
            string propId = populated[0].Id;
            var entity = props.ConvertToEntity(propId);
            Assert.IsNotNull(entity, "Converting a procedural prop must spawn an editable entity.");
            Assert.IsTrue(entity.HasTag(BiomePropManager.ConversionTagPrefix + propId));
            Assert.IsFalse(props.RestoreProp($" {propId.ToUpperInvariant()} "));
            Assert.IsTrue(props.IsRemoved(propId));

            Assert.IsTrue(persistence.SaveWorld(out var saveError), saveError);

            // Simulate a failed delta write: the replacement entity persists, the delta file does not.
            File.Delete(persistence.GetPropDeltasPath());
            Assert.IsFalse(File.Exists(persistence.GetPropDeltasPath()));

            var restored = new BiomePropManager(streamer, registry, null, entities, EngineSettings.Default);
            persistence.BindRuntime(streamer, entities, null, null, null, null, null, null, null, null, null, null, restored);
            Assert.IsTrue(persistence.LoadWorld("convert_recovery", out var loadError, reloadChunks: false), loadError);

            Assert.IsTrue(restored.IsRemoved(propId), "Entity conversion tags must restore the missing prop delta on load.");
            CollectionAssert.Contains(restored.ExportRemovedPropIds(), propId);
            var replacement = entities.FindByTag(BiomePropManager.ConversionTagPrefix + propId).Single();
            Assert.IsTrue(entities.Destroy(replacement.EntityId));
            Assert.IsTrue(restored.RestoreProp(propId));
        }
        finally
        {
            Directory.Delete(dataDir, recursive: true);
        }
    }
}
