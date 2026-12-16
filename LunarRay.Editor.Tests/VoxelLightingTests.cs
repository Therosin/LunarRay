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
}
