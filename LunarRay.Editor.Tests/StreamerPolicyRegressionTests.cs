using System.Numerics;
using System.Reflection;
using LunarRay.Core;
using LunarRay.Core.Mesher;
using LunarRay.Core.Renderer;
using LunarRay.Core.World;
using LunarRay.Core.World.Streaming;
using Raylib_cs;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class StreamerPolicyRegressionTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    [TestMethod]
    public void ProjectionAndLodControlsRefreshDemandWithoutCameraMovement()
    {
        var streamer = new OctreeChunkStreamer();
        var camera = new Camera3D { Position = Vector3.Zero, Target = Vector3.UnitZ, Up = Vector3.UnitY, FovY = 60 };
        long Signature(float aspect = 1.5f, float near = 0.1f, float far = 1000)
            => (long)typeof(OctreeChunkStreamer).GetMethod("DemandSignature", PrivateInstance)!
                .Invoke(streamer, [camera, aspect, near, far])!;
        long baseline = Signature();
        Assert.AreNotEqual(baseline, Signature(aspect: 1.6f));
        Assert.AreNotEqual(baseline, Signature(near: 0.2f));
        Assert.AreNotEqual(baseline, Signature(far: 900));
        streamer.EnableFrustumCulling = !streamer.EnableFrustumCulling;
        Assert.AreNotEqual(baseline, Signature());
        baseline = Signature();
        streamer.ToggleTerrainLod();
        Assert.AreNotEqual(baseline, Signature());
        baseline = Signature();
        streamer.CycleTerrainLodOverride();
        Assert.AreNotEqual(baseline, Signature());
        baseline = Signature();
        streamer.SetTerrainLodFixedQuality(new RenderQuality(2, 1));
        Assert.AreNotEqual(baseline, Signature());
        baseline = Signature();
        camera.Position += new Vector3(0.01f, 0, 0);
        camera.Target += new Vector3(0.01f, 0, 0);
        Assert.AreEqual(baseline, Signature(), "Subthreshold camera translation must not refresh demand.");
    }

    [TestMethod]
    public void CleanupPolicyInvalidatesColumnsAndDemandButPreservesWorlds()
    {
        var streamer = new OctreeChunkStreamer();
        var settings = EngineSettings.Default;
        streamer.ApplyEngineSettings(settings);
        var coord = new OctreeChunkCoord(0, 0, 0);
        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        streamer.RegisterChunkWorldForStreaming(coord, world);
        object Field(string name) => typeof(OctreeChunkStreamer).GetField(name, PrivateInstance)!.GetValue(streamer)!;
        var oldColumns = Field("_terrainColumns");
        int version = (int)Field("_columnScanVersion");
        typeof(OctreeChunkStreamer).GetField("_demandRefreshForced", PrivateInstance)!.SetValue(streamer, false);
        settings = settings with { GeometryCleanup = !settings.GeometryCleanup };
        streamer.ApplyEngineSettings(settings);
        Assert.AreNotSame(oldColumns, Field("_terrainColumns"));
        Assert.IsTrue((int)Field("_columnScanVersion") > version);
        Assert.IsTrue((bool)Field("_demandRefreshForced"));
        var worlds = (System.Collections.IDictionary)Field("_chunkWorlds");
        Assert.AreSame(world, worlds[coord]);
        oldColumns = Field("_terrainColumns");
        streamer.ApplyEngineSettings(settings);
        Assert.AreSame(oldColumns, Field("_terrainColumns"), "Equivalent policy must preserve cached columns.");
        settings = settings with { GeometryCleanupStrength = 0 };
        streamer.ApplyEngineSettings(settings);
        Assert.AreNotSame(oldColumns, Field("_terrainColumns"));
    }

    [TestMethod]
    public void UndiscoveredColumnIsPendingOnlyWhileDiscoveryIsInFlight()
    {
        var streamer = new OctreeChunkStreamer
        {
            FocusPosition = Vector3.Zero,
            LoadRadius = 8,
            MinStreamChunkY = 0,
            MaxStreamChunkY = 15,
        };
        var method = typeof(OctreeChunkStreamer).GetMethod("IsAwaitingGeneration", PrivateInstance)!;
        bool Pending(OctreeChunkCoord coord) => (bool)method.Invoke(streamer, [coord])!;
        var undiscovered = new OctreeChunkCoord(1, 0, 0);
        var outOfRing = new OctreeChunkCoord(20, 0, 0);
        var scanRunning = typeof(OctreeChunkStreamer).GetField("_columnScanRunning", PrivateInstance)!;

        scanRunning.SetValue(streamer, 1);
        Assert.IsTrue(Pending(undiscovered),
            "A provisional player-band chunk must wait for an undiscovered neighbour column.");
        Assert.IsFalse(Pending(outOfRing), "An out-of-range neighbour must not defer a boundary chunk.");

        scanRunning.SetValue(streamer, 0);
        Assert.IsFalse(Pending(undiscovered),
            "Once discovery settles, an absent neighbour is genuinely empty.");

        var worlds = (System.Collections.IDictionary)typeof(OctreeChunkStreamer)
            .GetField("_chunkWorlds", PrivateInstance)!.GetValue(streamer)!;
        worlds[undiscovered] = new EditableOctreeWorld(OctreeCellState.Empty);
        scanRunning.SetValue(streamer, 1);
        Assert.IsFalse(Pending(undiscovered), "A resident neighbour is never pending.");
    }
}
