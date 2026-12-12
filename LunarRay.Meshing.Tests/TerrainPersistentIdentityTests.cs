using System.Numerics;
using LunarRay.Core.Mesher;
using LunarRay.Core.Persistence;
using LunarRay.Core.World;
using LunarRay.Core.World.Streaming;

namespace LunarRay.Meshing.Tests;

[TestClass]
public sealed class TerrainPersistentIdentityTests
{
    private static readonly MeshRegion Region = new(new Vector3(1, 2, 3), 16);
    private static readonly RenderQuality Quality = new(1, 0.5f);
    private static readonly TerrainIdentityQuantization Quantization = new(0.01, 0.1, 0.6, 4);

    [TestMethod]
    public void SnapshotHashReflectsCapturedDataAndNotLaterEdits()
    {
        var root = new EditableOctreeNode(OctreeCellState.Solid);
        root.SetBlockId("stone");
        root.Subdivide();
        var content = new Content(false);
        var snapshot = new SurfaceOctree(root, Region, content);
        string hash = TerrainPersistentIdentity.HashSnapshot(snapshot);
        Assert.AreEqual(hash, TerrainPersistentIdentity.HashSnapshot(new SurfaceOctree(root.CloneDeep(), Region, content)));
        Assert.AreNotEqual(hash, TerrainPersistentIdentity.HashSnapshot(new SurfaceOctree(root, Region, new Content(true))));
        root.GetChildOrThrow(0).AddCornerDisplacement(OctreeCorner.TopLeftFront, new Vector3(0, 0.1f, 0));
        Assert.AreEqual(hash, TerrainPersistentIdentity.HashSnapshot(snapshot));
        Assert.AreNotEqual(hash, TerrainPersistentIdentity.HashSnapshot(new SurfaceOctree(root, Region, content)));
    }

    [TestMethod]
    public void TreeHashIsContentBasedAndCoversLeafPayloadAndGeometry()
    {
        var root = new EditableOctreeNode(OctreeCellState.Solid);
        root.SetBlockId("stone");
        root.Subdivide();
        var leaf = root.GetChildOrThrow(3);
        leaf.SetResourceId("ore");
        leaf.SetStoredFaceMaterial(OctreeFace.Top, "paint");
        leaf.AddFaceOffset(OctreeFace.Top, 0.25f);
        leaf.AddCornerDisplacement(OctreeCorner.TopLeftFront, new Vector3(0.1f, 0.2f, 0.3f));
        string hash = TerrainPersistentIdentity.HashOctree(root);
        Assert.AreEqual(hash, TerrainPersistentIdentity.HashOctree(root.CloneDeep()));
        var copy = root.CloneDeep();
        copy.GetChildOrThrow(3).SetResourceId("other");
        Assert.AreNotEqual(hash, TerrainPersistentIdentity.HashOctree(copy));
        copy = root.CloneDeep();
        copy.GetChildOrThrow(3).SetStoredFaceMaterial(OctreeFace.Top, "other");
        Assert.AreNotEqual(hash, TerrainPersistentIdentity.HashOctree(copy));
        copy = root.CloneDeep();
        copy.GetChildOrThrow(3).AddCornerDisplacement(OctreeCorner.TopLeftFront, Vector3.UnitX);
        Assert.AreNotEqual(hash, TerrainPersistentIdentity.HashOctree(copy));
        copy = root.CloneDeep();
        copy.GetChildOrThrow(3).AddFaceOffset(OctreeFace.Top, 0.1f);
        Assert.AreNotEqual(hash, TerrainPersistentIdentity.HashOctree(copy));
        copy = root.CloneDeep();
        copy.GetChildOrThrow(3).SetFluidLevel(1);
        Assert.AreNotEqual(hash, TerrainPersistentIdentity.HashOctree(copy));
    }

    [TestMethod]
    public void KeyTracksNeighborPresenceContentQualityAndOrder()
    {
        string source = TerrainPersistentIdentity.HashOctree(new(OctreeCellState.Solid));
        string other = TerrainPersistentIdentity.HashOctree(new(OctreeCellState.Empty));
        var missing = new TerrainIdentityNeighbor(new(1, 0, 0), null, default, default);
        var present = missing with { ContentHash = source, Region = Region, SeamQuality = Quality };
        var second = new TerrainIdentityNeighbor(new(-1, 0, 0), other, Region, Quality);
        string baseline = Key(source, [present, second]);
        Assert.AreEqual(baseline, Key(source.ToUpperInvariant(), [present, second]));
        Assert.AreNotEqual(baseline, Key(source, [missing, second]));
        Assert.AreNotEqual(baseline, Key(source, [present with { ContentHash = other }, second]));
        Assert.AreNotEqual(baseline, Key(source, [present with { SeamQuality = new(2, 0.5f) }, second]));
        Assert.AreNotEqual(baseline, Key(source, [present with { Region = new(Vector3.Zero, 16) }, second]));
        Assert.AreNotEqual(baseline, Key(source, [second, present]));
        Assert.AreNotEqual(baseline, Key(other, [present, second]));
        Assert.AreEqual(Key(source, [missing]), Key(source, [missing with { SeamQuality = Quality }]));
        Assert.AreNotEqual(Key(source, [missing]), Key(source, [missing with { Region = Region }]));
        Assert.AreNotEqual(Key(source, [missing]), Key(source, [missing with { IsOutsideWorld = true }]));
    }

    [TestMethod]
    public void KeyTracksCoordinateRegionAndAllBuildSettings()
    {
        string source = TerrainPersistentIdentity.HashOctree(new(OctreeCellState.Solid));
        string Baseline(OctreeChunkCoord coord, MeshRegion region, RenderQuality quality, bool smooth,
            bool streamed, string fingerprint, string version, TerrainIdentityQuantization quantization)
            => TerrainPersistentIdentity.BuildKey(coord, region, source, [], quality, smooth, streamed,
                fingerprint, version, quantization);
        string Build(OctreeChunkCoord? coord = null, MeshRegion? region = null, RenderQuality? quality = null,
            bool smooth = true, bool streamed = true, string fingerprint = "content", string version = "v1",
            TerrainIdentityQuantization? quantization = null)
            => Baseline(coord ?? new(0, 0, 0), region ?? Region, quality ?? Quality, smooth, streamed,
                fingerprint, version, quantization ?? Quantization);
        string key = Build();
        Assert.AreEqual(key, Build());
        Assert.AreNotEqual(key, Build(coord: new(1, 0, 0)));
        Assert.AreNotEqual(key, Build(region: new(Vector3.Zero, 16)));
        Assert.AreNotEqual(key, Build(quality: new(2, 0.5f)));
        Assert.AreNotEqual(key, Build(quality: new(1, 1f)));
        Assert.AreNotEqual(key, Build(smooth: false));
        Assert.AreNotEqual(key, Build(streamed: false));
        Assert.AreNotEqual(key, Build(fingerprint: "changed"));
        Assert.AreNotEqual(key, Build(version: "v2"));
        Assert.AreNotEqual(key, Build(quantization: Quantization with { BaseErrorFraction = 0.02 }));
        Assert.AreNotEqual(key, Build(quantization: Quantization with { RelativeErrorCap = 0.2 }));
        Assert.AreNotEqual(key, Build(quantization: Quantization with { MaterialDominanceThreshold = 0.7 }));
        Assert.AreNotEqual(key, Build(quantization: Quantization with { LateralResolution = 8 }));
        Assert.ThrowsExactly<ArgumentException>(() => Key("invalid", []));
    }

    private static string Key(string source, IReadOnlyList<TerrainIdentityNeighbor> neighbors)
        => TerrainPersistentIdentity.BuildKey(new(0, 0, 0), Region, source, neighbors, Quality,
            true, true, "content", "v1", Quantization);

    private sealed class Content(bool fluid) : ISurfaceContent
    {
        public BlockSurface Block(string? id) => new(SurfaceOpacity.Opaque, fluid);
        public SurfaceFeather Feather(string? block, string? resource, string? cover) => SurfaceFeather.None;
        public bool AllowsBiomeBlend(string? block, string? resource, string? cover) => false;
        public float FoliageDensity(string? cover) => 0;
    }
}
