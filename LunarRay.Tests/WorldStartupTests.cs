using LunarRay.Core;
using LunarRay.Core.Networking;
using LunarRay.Core.World;
using LunarRay.FileSystem;
using LunarRay.Lua;

namespace LunarRay.Tests;

[TestClass]
public sealed class WorldStartupTests
{
    [TestMethod]
    public void DefaultWorldRuntimeFactory_ThrowsWhenTerrainGenEnabledAndNoBiomesLoaded()
    {
        LuaMainThread.MarkMainThread();
        string emptyAssets = Path.Combine(Path.GetTempPath(), $"lunarray_empty_assets_{Guid.NewGuid():N}");
        Directory.CreateDirectory(emptyAssets);

        try
        {
            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", emptyAssets));
            using var lua = new LuaState();
            var factory = new DefaultWorldRuntimeFactory();

            bool threw = false;
            try
            {
                _ = factory.Create(lua, new WorldStartupOptions
                {
                    EnableBiomeGenerationScaffold = true,
                    EnableMultiChunkStreaming = true,
                });
            }
            catch (InvalidOperationException ex)
            {
                threw = true;
                StringAssert.Contains(ex.Message, "0 biome definitions");
            }

            Assert.IsTrue(threw, "Expected DefaultWorldRuntimeFactory.Create to fail fast when procedural terrain generation is enabled and 0 biomes loaded.");
        }
        finally
        {
            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", TestPaths.FindAssetsPath()));
            if (Directory.Exists(emptyAssets))
                Directory.Delete(emptyAssets, recursive: true);
        }
    }

    [TestMethod]
    public void ServerWorldHost_FailsFastWithZeroBiomesWhenScaffoldEnabled_AndAllowsEmptyWorldWhenDisabled()
    {
        LuaMainThread.MarkMainThread();
        string emptyAssets = Path.Combine(Path.GetTempPath(), $"lunarray_srv_empty_assets_{Guid.NewGuid():N}");
        string tempData = Path.Combine(Path.GetTempPath(), $"lunarray_srv_empty_data_{Guid.NewGuid():N}");
        Directory.CreateDirectory(emptyAssets);
        Directory.CreateDirectory(tempData);

        try
        {
            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", emptyAssets));
            var settings = EngineSettings.Default with { AutosaveIntervalSeconds = 0 };

            using (var net1 = new LoopbackNetwork())
            {
                bool threw = false;
                try
                {
                    using var _ = ServerWorldHost.Create(
                        net1.Server,
                        settings,
                        tempData,
                        worldId: "missing_biomes_world",
                        seedOverride: 1001,
                        newWorld: true,
                        isDedicated: true,
                        enableScaffold: true);
                }
                catch (InvalidOperationException ex)
                {
                    threw = true;
                    StringAssert.Contains(ex.Message, "0 biome definitions");
                }
                Assert.IsTrue(threw, "Dedicated server host must fail startup when procedural terrain generation is enabled without biome definitions.");
            }

            // Intentionally empty / Lua-managed world (enableScaffold: false) succeeds with 0 biomes.
            using (var net2 = new LoopbackNetwork())
            using (var host = ServerWorldHost.Create(
                net2.Server,
                settings,
                tempData,
                worldId: "lua_empty_world",
                seedOverride: 1002,
                newWorld: true,
                isDedicated: true,
                enableScaffold: false))
            {
                Assert.IsNotNull(host.Streamer);
                Assert.AreEqual("lua_empty_world", host.Persistence.WorldId);
            }
        }
        finally
        {
            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", TestPaths.FindAssetsPath()));
            if (Directory.Exists(emptyAssets))
                Directory.Delete(emptyAssets, recursive: true);
            if (Directory.Exists(tempData))
                Directory.Delete(tempData, recursive: true);
        }
    }

    [TestMethod]
    public void DefaultWorldRuntimeFactory_ThrowsWhenExplicitlySelectedBiomeIsMissingFromCatalog()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", TestPaths.FindAssetsPath()));
        using var lua = new LuaState();
        var factory = new DefaultWorldRuntimeFactory();

        bool threw = false;
        try
        {
            _ = factory.Create(lua, new WorldStartupOptions
            {
                EnableBiomeGenerationScaffold = true,
                EnableMultiChunkStreaming = true,
                Biomes = ["NonExistentBiome_" + Guid.NewGuid().ToString("N")],
            });
        }
        catch (InvalidOperationException ex)
        {
            threw = true;
            StringAssert.Contains(ex.Message, "Selected biome(s) failed to load");
        }

        Assert.IsTrue(threw, "Expected DefaultWorldRuntimeFactory.Create to reject explicitly selected biomes missing from Assets/World/Biomes/.");
    }
}
