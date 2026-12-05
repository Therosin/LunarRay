using System.Numerics;
using LunarRay.Core.World;
using LunarRay.FileSystem;

namespace LunarRay.Tests;

[TestClass]
public sealed class ValidationMatrixTests
{
    [TestCleanup]
    public void Cleanup()
    {
        LuaFSBinder.ClearMountedVFS();
    }

    [TestMethod]
    public void Phase1Validation_Succeeds()
    {
        var report = OctreePhase1Validation.RunDeterminismRoundTripScenario();

        Assert.IsTrue(report.Success, report.FailureReason);
        Assert.IsFalse(string.IsNullOrWhiteSpace(report.InitialHash));
        Assert.IsFalse(string.IsNullOrWhiteSpace(report.PostEditHash));
        Assert.AreEqual(report.InitialHash, report.RoundTripHash, "Round-trip hash should match initial hash.");
        Assert.AreEqual(report.PostEditHash, report.ReplayHash, "Replay hash should match post-edit hash.");
    }

    [TestMethod]
    public void Phase2Validation_Succeeds()
    {
        var report = OctreePhase2Validation.RunDeterministicGenerationScenario(
            LoadBiomeCatalog(),
            seed: 1337,
            depth: 4);

        Assert.IsTrue(report.Success, report.FailureReason);
        Assert.IsFalse(string.IsNullOrWhiteSpace(report.HashA));
        Assert.IsFalse(string.IsNullOrWhiteSpace(report.HashB));
        Assert.AreEqual(report.HashA, report.HashB, "Deterministic generation hashes should match.");
        Assert.AreEqual(report.CommandCountA, report.CommandCountB, "Deterministic generation command counts should match.");
    }

    [TestMethod]
    public void Phase3Validation_Succeeds()
    {
        var biomeCatalog = LoadBiomeCatalog();
        var biomeNames = biomeCatalog.Keys.OrderBy(static n => n).ToArray();
        var provider = new RegionGridBiomeProvider(
            biomeNames,
            regionSize: 256,
            seed: 1337);

        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        var settings = new OctreeBiomeGenerationSettings
        {
            Seed = 1337,
            TargetDepth = 4,
            OriginX = 0,
            OriginY = 0,
            OriginZ = 0,
        };

        OctreeBiomeTerrainGenerator.GenerateIntoWorld(world, provider, biomeCatalog, settings);
        var report = OctreePhase3Validation.RunPhase3Checks(world);

        Assert.IsTrue(report.Success, report.FailureReason);
        Assert.IsGreaterThan(0, report.MeshCount, "Generated biome world should produce mesh triangles.");
        Assert.AreEqual(0, report.CrackCount, "Current phase 3 implementation expects zero cracks.");
    }

    [TestMethod]
    public void Phase4Validation_Succeeds()
    {
        var persistence = OctreePhase4Validation.RunPersistenceReplayScenario();
        var streaming = OctreePhase4Validation.RunAsyncStreamingScenario();

        Assert.IsTrue(persistence.Success, persistence.FailureReason);
        Assert.IsFalse(string.IsNullOrWhiteSpace(persistence.ReplayHash));
        Assert.IsGreaterThan(0, persistence.TransitionCount);
        Assert.IsTrue(streaming.Success, streaming.FailureReason);
        Assert.IsGreaterThan(0, streaming.TransitionCount);
    }

    [TestMethod]
    public void Phase5Validation_Succeeds()
    {
        var report = OctreePhase5Validation.RunEditorWorkflowScenario();

        Assert.IsTrue(report.Success, report.FailureReason);
        Assert.AreEqual(report.InitialHash, report.PostUndoHash, "Undo should return state hash to initial.");
        Assert.AreEqual(report.PostEditHash, report.PostRedoHash, "Redo should return state hash to post-edit.");
        Assert.AreNotEqual(report.PostRedoHash, report.PostMultiDepthHash, "Multi-depth workflow should produce a different hash.");
    }

    [TestMethod]
    public void Phase2Validation_FailsWithEmptyBiomeCatalog()
    {
        var report = OctreePhase2Validation.RunDeterministicGenerationScenario(
            new Dictionary<string, BiomeAssetDefinition>(),
            seed: 1337,
            depth: 4);

        Assert.IsFalse(report.Success);
        Assert.AreEqual(0, report.CommandCountA);
        Assert.AreEqual(0, report.CommandCountB);
        StringAssert.Contains(report.FailureReason ?? string.Empty, "Biome catalog is empty");
    }

    private static IReadOnlyDictionary<string, BiomeAssetDefinition> LoadBiomeCatalog()
    {
        var assetsPath = TestPaths.FindAssetsPath();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));

        var catalog = BiomeAssetCatalog.LoadFromAssetsVfs();
        Assert.IsNotEmpty(catalog, $"No biome assets loaded from '{assetsPath}'.");
        return catalog;
    }
}
