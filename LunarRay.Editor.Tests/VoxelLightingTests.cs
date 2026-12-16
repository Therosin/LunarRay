using System.Numerics;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.Core.World.Streaming;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class VoxelLightingTests
{
    private static string RepoRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));

    private static void SetVoxel(EditableOctreeWorld world, int x, int y, int z, OctreeCellState state, string? blockId = null)
    {
        var node = world.Root;
        int size = 16;
        int rx = x;
        int ry = y;
        int rz = z;
        for (int depth = 0; depth < 4; depth++)
        {
            if (!node.IsInternal)
                node.Subdivide();
            int half = size >> 1;
            int childIdx = (rx >= half ? 1 : 0)
                         | (ry >= half ? 2 : 0)
                         | (rz >= half ? 4 : 0);
            if (rx >= half) rx -= half;
            if (ry >= half) ry -= half;
            if (rz >= half) rz -= half;
            size = half;
            node = node.GetChildOrThrow((byte)childIdx);
        }

        node.ForceLeafState(state);
        node.SetLayeredState(state == OctreeCellState.Solid ? (blockId ?? "stone") : null);
    }

    private static void FillBox(EditableOctreeWorld world, int x0, int y0, int z0, int x1, int y1, int z1, OctreeCellState state, string? blockId = null)
    {
        for (int y = y0; y <= y1; y++)
            for (int z = z0; z <= z1; z++)
                for (int x = x0; x <= x1; x++)
                    SetVoxel(world, x, y, z, state, blockId);
    }

    [TestMethod]
    public void SkyLight_OpenSkyIs15_SealedCaveIsZero_AndCaveMouthFallsOffSmoothly()
    {
        var registry = new WorldContentRegistry();
        registry.RegisterBlock(new BlockDefinition { Id = "stone", Opacity = "opaque" });

        var chunks = new Dictionary<OctreeChunkCoord, EditableOctreeWorld>();
        var coord = new OctreeChunkCoord(0, 0, 0);
        var chunk = new EditableOctreeWorld(OctreeCellState.Empty);
        chunk.SetWorldBounds(coord.ToWorldOrigin(16f), 16f);

        // Build a solid stone slab roof at y=10..12 across x=4..15, z=0..15, plus sealed back/side walls
        // Leave x=0..3 open to the sky, and create an open cave mouth along x=4..14 at y=4..9, z=4..11
        FillBox(chunk, 4, 2, 2, 15, 12, 13, OctreeCellState.Solid, "stone");
        // Hollow out cave tunnel opening toward x=3 (open sky)
        FillBox(chunk, 4, 4, 5, 13, 8, 10, OctreeCellState.Empty);
        // Also build a completely sealed pocket at x=4..12, y=13..15? No, put a sealed room at y=1..1 in stone?
        // Better: put a sealed room at z=12..14? Let's make a separate sealed chamber at x=12..14, y=4..6, z=12..14?
        // Actually our tunnel ends at x=13, and x=14 is stone; let's check both open cave mouth and sealed room:
        chunks[coord] = chunk;

        var sealedCoord = new OctreeChunkCoord(0, -1, 0);
        var sealedChunk = new EditableOctreeWorld(OctreeCellState.Solid);
        sealedChunk.Root.SetLayeredState("stone");
        FillBox(sealedChunk, 4, 4, 4, 10, 8, 10, OctreeCellState.Empty);
        sealedChunk.SetWorldBounds(sealedCoord.ToWorldOrigin(16f), 16f);
        chunks[sealedCoord] = sealedChunk;

        var engine = new VoxelLightEngine(
            c => chunks.TryGetValue(c, out var w) ? w : null,
            _ => 0,
            registry,
            _ => 0);

        engine.OnChunkLoaded(coord);
        engine.OnChunkLoaded(sealedCoord);
        var changed = engine.ProcessDirty(16);

        Assert.IsTrue(changed.Contains(coord));
        Assert.IsTrue(changed.Contains(sealedCoord));

        Assert.IsTrue(engine.TryGetVolume(coord, out var vol));
        // Open sky at x=2, y=6, z=7 must be full 15
        Assert.AreEqual(15, vol.GetSky(2, 6, 7));
        // Cave entrance at x=4, y=6, z=7 receives diffused skylight < 15
        int mouthSky = vol.GetSky(4, 6, 7);
        int midSky = vol.GetSky(8, 6, 7);
        int deepSky = vol.GetSky(13, 6, 7);
        Assert.IsTrue(mouthSky > 10 && mouthSky < 15, $"Expected cave mouth sky in (10..14), got {mouthSky}");
        Assert.IsTrue(midSky < mouthSky && midSky > 0, $"Expected mid cave sky < mouthSky and > 0, got {midSky}");
        Assert.IsTrue(deepSky < midSky, $"Expected deep cave sky ({deepSky}) < midSky ({midSky})");

        // Sealed underground pocket in chunk (0,-1,0) must have 0 sky light
        Assert.IsTrue(engine.TryGetVolume(sealedCoord, out var sealedVol));
        Assert.AreEqual(0, sealedVol.GetSky(7, 6, 7));
    }

    [TestMethod]
    public void SkyLight_DeepCaveWithoutLoadedSurfaceChunk_StaysDarkWhenSurfaceIsAbove()
    {
        var chunks = new Dictionary<OctreeChunkCoord, EditableOctreeWorld>();
        var deepCoord = new OctreeChunkCoord(0, -2, 0);
        var deepChunk = new EditableOctreeWorld(OctreeCellState.Empty);
        deepChunk.SetWorldBounds(deepCoord.ToWorldOrigin(16f), 16f);
        chunks[deepCoord] = deepChunk;

        // Surface chunk Y is +1, while only deep chunk Y=-2 is loaded
        var engine = new VoxelLightEngine(
            c => chunks.TryGetValue(c, out var w) ? w : null,
            _ => 0,
            null,
            _ => 1);

        engine.OnChunkLoaded(deepCoord);
        engine.ProcessDirty(8);

        Assert.IsTrue(engine.TryGetVolume(deepCoord, out var vol));
        Assert.AreEqual(0, vol.GetSky(8, 15, 8));
        Assert.AreEqual(0, vol.GetSky(8, 8, 8));
    }

    [TestMethod]
    public void BlockLight_PropagatesFromEmitter_AndDoesNotBleedThroughOpaqueWall()
    {
        var registry = new WorldContentRegistry();
        registry.RegisterBlock(new BlockDefinition { Id = "stone", Opacity = "opaque" });
        registry.RegisterBlock(new BlockDefinition { Id = "lava", Opacity = "translucent", Emissive = true, LightEmission = 14 });

        var coord = new OctreeChunkCoord(0, 0, 0);
        var chunk = new EditableOctreeWorld(OctreeCellState.Empty);
        chunk.SetWorldBounds(coord.ToWorldOrigin(16f), 16f);

        // Solid opaque wall at x = 8 separating left room (x=0..7) from right room (x=9..15)
        FillBox(chunk, 8, 0, 0, 8, 15, 15, OctreeCellState.Solid, "stone");
        // Place lava emitter at (5, 8, 8)
        SetVoxel(chunk, 5, 8, 8, OctreeCellState.Solid, "lava");

        var chunks = new Dictionary<OctreeChunkCoord, EditableOctreeWorld> { [coord] = chunk };
        var engine = new VoxelLightEngine(
            c => chunks.TryGetValue(c, out var w) ? w : null,
            _ => 0,
            registry);

        engine.OnChunkLoaded(coord);
        engine.ProcessDirty(8);

        Assert.IsTrue(engine.TryGetVolume(coord, out var vol));
        Assert.AreEqual(14, vol.GetBlock(5, 8, 8));
        Assert.AreEqual(13, vol.GetBlock(6, 8, 8));
        Assert.AreEqual(12, vol.GetBlock(7, 8, 8));
        // Solid wall and the air on the far side must remain 0 (no light bleed!)
        Assert.AreEqual(0, vol.GetBlock(8, 8, 8));
        Assert.AreEqual(0, vol.GetBlock(9, 8, 8));
        Assert.AreEqual(0, vol.GetBlock(10, 8, 8));
    }

    [TestMethod]
    public void LightEngine_PropagatesAcrossChunkBoundaries_AndUpdatesRevisions()
    {
        var c0 = new OctreeChunkCoord(0, 0, 0);
        var c1 = new OctreeChunkCoord(1, 0, 0);
        var w0 = new EditableOctreeWorld(OctreeCellState.Empty);
        var w1 = new EditableOctreeWorld(OctreeCellState.Empty);
        w0.SetWorldBounds(c0.ToWorldOrigin(16f), 16f);
        w1.SetWorldBounds(c1.ToWorldOrigin(16f), 16f);

        var chunks = new Dictionary<OctreeChunkCoord, EditableOctreeWorld> { [c0] = w0, [c1] = w1 };
        var engine = new VoxelLightEngine(c => chunks.TryGetValue(c, out var w) ? w : null, _ => 0);

        engine.OnChunkLoaded(c0);
        engine.OnChunkLoaded(c1);
        engine.ProcessDirty(8);

        Assert.IsTrue(engine.TryGetVolume(c1, out var v1));
        long revBefore = v1.Revision;

        // Place static light right next to chunk boundary in c0 (x=14, y=8, z=8 -> 1 cell from c1)
        engine.SetStaticLight(new Vector3(14.5f, 8.5f, 8.5f), 12);
        var changed = engine.ProcessDirty(8);

        Assert.IsTrue(changed.Contains(c0));
        Assert.IsTrue(changed.Contains(c1));
        Assert.IsTrue(v1.Revision > revBefore);
        // Distance 2 cells from (14,8,8) across boundary into (16,8,8) -> local (0,8,8) in c1 = 10
        Assert.AreEqual(10, v1.GetBlock(0, 8, 8));
        Assert.AreEqual(9, v1.GetBlock(1, 8, 8));
    }

    [TestMethod]
    public void WorldContentRegistry_LavaBlockHasLightEmission()
    {
        var blocksDir = Path.Combine(RepoRoot, "package", "Assets", "Blocks");
        var lavaPath = Path.Combine(blocksDir, "lava.yml");
        Assert.IsTrue(File.Exists(lavaPath), $"Expected lava.yml at {lavaPath}");

        var deserializer = new YamlDotNet.Serialization.DeserializerBuilder()
            .WithNamingConvention(YamlDotNet.Serialization.NamingConventions.CamelCaseNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build();
        var lavaDef = deserializer.Deserialize<BlockDefinition>(File.ReadAllText(lavaPath));

        var registry = new WorldContentRegistry();
        registry.RegisterBlock(lavaDef);

        Assert.AreEqual(14, registry.ResolveLightEmission("lava"));
        Assert.AreEqual(0, registry.ResolveLightEmission("stone"));
    }

    [TestMethod]
    public void SkyLight_LoadingOpaqueRoofChunkAboveLitChunk_CastsShadowDownward()
    {
        var registry = new WorldContentRegistry();
        registry.RegisterBlock(new BlockDefinition { Id = "stone", Opacity = "opaque" });

        var bottomCoord = new OctreeChunkCoord(0, 0, 0);
        var topCoord = new OctreeChunkCoord(0, 1, 0);
        var bottom = new EditableOctreeWorld(OctreeCellState.Empty);
        bottom.SetWorldBounds(bottomCoord.ToWorldOrigin(16f), 16f);

        var chunks = new Dictionary<OctreeChunkCoord, EditableOctreeWorld>
        {
            [bottomCoord] = bottom,
        };
        var engine = new VoxelLightEngine(
            c => chunks.TryGetValue(c, out var w) ? w : null,
            _ => 0,
            registry,
            _ => 0);

        engine.OnChunkLoaded(bottomCoord);
        engine.ProcessDirty(8);
        Assert.IsTrue(engine.TryGetVolume(bottomCoord, out var bottomVol));
        Assert.AreEqual(15, bottomVol.GetSky(8, 8, 8));
        long revBefore = bottomVol.Revision;

        // Now load an opaque stone roof chunk directly above it
        var top = new EditableOctreeWorld(OctreeCellState.Solid);
        top.Root.SetLayeredState("stone");
        top.SetWorldBounds(topCoord.ToWorldOrigin(16f), 16f);
        chunks[topCoord] = top;

        engine.OnChunkLoaded(topCoord);
        var changed = engine.ProcessDirty(8);

        Assert.IsTrue(changed.Contains(topCoord));
        Assert.IsTrue(changed.Contains(bottomCoord));
        Assert.IsTrue(bottomVol.Revision > revBefore);
        Assert.AreEqual(0, bottomVol.GetSky(8, 8, 8));
    }

    [TestMethod]
    public void LightEngine_LoadingAdjacentChunk_ExchangesSkyAndBlockLightAcrossBorder()
    {
        var registry = new WorldContentRegistry();
        registry.RegisterBlock(new BlockDefinition { Id = "stone", Opacity = "opaque" });
        registry.RegisterBlock(new BlockDefinition { Id = "lava", Opacity = "translucent", Emissive = true, LightEmission = 14 });

        var leftCoord = new OctreeChunkCoord(0, 0, 0);
        var rightCoord = new OctreeChunkCoord(1, 0, 0);

        // Left chunk: solid roof above y=12, open cave mouth toward +X (rightCoord), lava near border
        var left = new EditableOctreeWorld(OctreeCellState.Empty);
        FillBox(left, 0, 12, 0, 15, 15, 15, OctreeCellState.Solid, "stone");
        SetVoxel(left, 14, 6, 8, OctreeCellState.Solid, "lava");
        left.SetWorldBounds(leftCoord.ToWorldOrigin(16f), 16f);

        // Right chunk: open sky air
        var right = new EditableOctreeWorld(OctreeCellState.Empty);
        right.SetWorldBounds(rightCoord.ToWorldOrigin(16f), 16f);

        var chunks = new Dictionary<OctreeChunkCoord, EditableOctreeWorld>
        {
            [leftCoord] = left,
        };
        var engine = new VoxelLightEngine(
            c => chunks.TryGetValue(c, out var w) ? w : null,
            _ => 0,
            registry,
            _ => 0);

        // Process left chunk before right chunk exists
        engine.OnChunkLoaded(leftCoord);
        engine.ProcessDirty(8);
        Assert.IsTrue(engine.TryGetVolume(leftCoord, out var leftVol));
        Assert.AreEqual(0, leftVol.GetSky(15, 6, 8));

        // Now load right chunk: sky light must flood into left's cave, and lava must flood into right
        chunks[rightCoord] = right;
        engine.OnChunkLoaded(rightCoord);
        var changed = engine.ProcessDirty(8);

        Assert.IsTrue(changed.Contains(rightCoord));
        Assert.IsTrue(changed.Contains(leftCoord));
        Assert.AreEqual(14, leftVol.GetSky(15, 6, 8));
        Assert.IsTrue(engine.TryGetVolume(rightCoord, out var rightVol));
        Assert.AreEqual(12, rightVol.GetBlock(0, 6, 8));
    }

    [TestMethod]
    public void ProcessDirty_OpenSkyStreamingBatch_AllocatesMinimalMemory()
    {
        var chunks = new Dictionary<OctreeChunkCoord, EditableOctreeWorld>();
        var engine = new VoxelLightEngine(c => chunks.TryGetValue(c, out var w) ? w : null, _ => 0);

        // Warm up once so scratch collections and ArrayPool buckets are initialized
        var warmupCoord = new OctreeChunkCoord(-10, 0, -10);
        var warmupWorld = new EditableOctreeWorld(OctreeCellState.Empty);
        warmupWorld.SetWorldBounds(warmupCoord.ToWorldOrigin(16f), 16f);
        chunks[warmupCoord] = warmupWorld;
        engine.OnChunkLoaded(warmupCoord);
        engine.ProcessDirty(12);

        // Queue 12 open-sky chunks across 12 distinct columns
        for (int i = 0; i < 12; i++)
        {
            var c = new OctreeChunkCoord(i, 0, 0);
            var w = new EditableOctreeWorld(OctreeCellState.Empty);
            w.SetWorldBounds(c.ToWorldOrigin(16f), 16f);
            chunks[c] = w;
            engine.OnChunkLoaded(c);
        }

        long beforeBytes = GC.GetAllocatedBytesForCurrentThread();
        var changed = engine.ProcessDirty(12);
        long allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - beforeBytes;

        Assert.AreEqual(12, changed.Count);
        Assert.IsLessThan(512 * 1024L, allocatedBytes,
            $"Expected < 512 KB allocated for 12 open-sky chunks, got {allocatedBytes} bytes.");
    }

    [TestMethod]
    public void ComputeNeighborhoodRevisionHash_ReflectsSelfAndNeighborLightChanges()
    {
        var c0 = new OctreeChunkCoord(0, 0, 0);
        var c1 = new OctreeChunkCoord(1, 0, 0);
        var c2 = new OctreeChunkCoord(2, 0, 0);

        var w0 = new EditableOctreeWorld(OctreeCellState.Empty);
        var w1 = new EditableOctreeWorld(OctreeCellState.Empty);
        var w2 = new EditableOctreeWorld(OctreeCellState.Empty);
        w0.SetWorldBounds(c0.ToWorldOrigin(16f), 16f);
        w1.SetWorldBounds(c1.ToWorldOrigin(16f), 16f);
        w2.SetWorldBounds(c2.ToWorldOrigin(16f), 16f);

        var chunks = new Dictionary<OctreeChunkCoord, EditableOctreeWorld>
        {
            [c0] = w0,
            [c1] = w1,
            [c2] = w2,
        };
        var engine = new VoxelLightEngine(c => chunks.TryGetValue(c, out var w) ? w : null, _ => 0);
        engine.OnChunkLoaded(c0);
        engine.OnChunkLoaded(c1);
        engine.OnChunkLoaded(c2);
        engine.ProcessDirty(8);

        long initialHash = engine.ComputeNeighborhoodRevisionHash(c0);
        Assert.AreEqual(initialHash, engine.ComputeNeighborhoodRevisionHash(c0));

        // Editing lighting inside c2 (2 chunks away, outside c0's 3x3x3 neighborhood) leaves c0's hash intact
        // as long as the light does not reach c1.
        engine.SetStaticLight(new Vector3(38.5f, 8.5f, 8.5f), 4);
        engine.ProcessDirty(8);
        Assert.AreEqual(initialHash, engine.ComputeNeighborhoodRevisionHash(c0));

        // Changing lighting in neighbor c1 (at x=24, reaching c1's volume without touching c0) updates c0's hash.
        engine.SetStaticLight(new Vector3(24.5f, 8.5f, 8.5f), 5);
        engine.ProcessDirty(8);
        long afterNeighborHash = engine.ComputeNeighborhoodRevisionHash(c0);
        Assert.AreNotEqual(initialHash, afterNeighborHash);

        // Changing lighting directly inside c0 updates c0's hash again.
        engine.SetStaticLight(new Vector3(8.5f, 8.5f, 8.5f), 8);
        engine.ProcessDirty(8);
        long afterSelfHash = engine.ComputeNeighborhoodRevisionHash(c0);
        Assert.AreNotEqual(afterNeighborHash, afterSelfHash);
    }

    [TestMethod]
    public unsafe void SampleBatchVertices_IgnoresUnlitNeighborVolume_InsteadOfBakingBlack()
    {
        var c0 = new OctreeChunkCoord(0, 0, 0);
        var cAbove = new OctreeChunkCoord(0, 1, 0);
        var w0 = new EditableOctreeWorld(OctreeCellState.Empty);
        var wAbove = new EditableOctreeWorld(OctreeCellState.Empty);
        w0.SetWorldBounds(c0.ToWorldOrigin(16f), 16f);
        wAbove.SetWorldBounds(cAbove.ToWorldOrigin(16f), 16f);

        var chunks = new Dictionary<OctreeChunkCoord, EditableOctreeWorld>
        {
            [c0] = w0,
        };
        var engine = new VoxelLightEngine(c => chunks.TryGetValue(c, out var w) ? w : null, _ => 0);
        engine.OnChunkLoaded(c0);
        engine.ProcessDirty(8);

        // Register cAbove via OnChunkLoaded without running ProcessDirty yet, leaving an unlit volume above c0.
        chunks[cAbove] = wAbove;
        engine.OnChunkLoaded(cAbove);

        float* positions = stackalloc float[3];
        positions[0] = 8f;
        positions[1] = 15.9f;
        positions[2] = 8f;
        float* normals = stackalloc float[3];
        normals[0] = 0f;
        normals[1] = 1f;
        normals[2] = 0f;
        float* texCoords2 = stackalloc float[2];
        byte* colors = stackalloc byte[4];

        engine.SampleBatchVertices(
            Vector3.Zero,
            positions,
            normals,
            1,
            texCoords2,
            colors,
            255, 255, 255, 255,
            baseRgba: null);

        Assert.AreEqual(1.0f, texCoords2[0], 1e-4f,
            "Unlit neighbor volume must not bake black (Sky01 = 0) into adjacent vertices.");
    }
}
