using System.IO.Compression;
using LunarRay.Core;

namespace LunarRay.Tests;

[TestClass]
public sealed class ContentPathResolverTests
{
    [TestMethod]
    public void ResolveVfsMount_PrefersPackageFolderAndSupportsZipAndOverlay()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"lunarray_cpr_{Guid.NewGuid():N}");
        try
        {
            // 1. Unified layout: package/Assets loose folder
            string caseFolder = Path.Combine(tempRoot, "case_folder");
            string pkgAssets = Path.Combine(caseFolder, "package", "Assets");
            Directory.CreateDirectory(pkgAssets);

            var mountFolder = ContentPathResolver.ResolveVfsMount("Assets", baseDir: caseFolder, currentDir: caseFolder);
            Assert.IsTrue(mountFolder.HasContent);
            Assert.IsTrue(mountFolder.HasFolder);
            Assert.IsFalse(mountFolder.HasZip);
            Assert.AreEqual("folder", mountFolder.SourceKind);
            Assert.AreEqual(pkgAssets, mountFolder.FolderPath);

            // 2. Zip-only layout: package/Assets.zip (VFS can still read packaged entries)
            string caseZip = Path.Combine(tempRoot, "case_zip");
            Directory.CreateDirectory(Path.Combine(caseZip, "package"));
            string zipPath = Path.Combine(caseZip, "package", "Assets.zip");
            using (var za = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                var entry = za.CreateEntry("World/Biomes/Plains.yml");
                using var writer = new StreamWriter(entry.Open());
                writer.Write("name: Plains\n");
            }

            var mountZip = ContentPathResolver.ResolveVfsMount("Assets", baseDir: caseZip, currentDir: caseZip);
            Assert.IsTrue(mountZip.HasContent);
            Assert.IsFalse(mountZip.HasFolder);
            Assert.IsTrue(mountZip.HasZip);
            Assert.AreEqual("zip", mountZip.SourceKind);
            Assert.AreEqual(zipPath, mountZip.ZipPath);
            Assert.AreEqual(zipPath, mountZip.DisplayPath);

            var vfs = mountZip.CreateVfs("assets");
            Assert.IsTrue(vfs.Exists("World/Biomes/Plains.yml"));
            StringAssert.Contains(vfs.ReadAllText("World/Biomes/Plains.yml"), "Plains");

            // 3. Overlay layout: both package/Assets and package/Assets.zip exist
            Directory.CreateDirectory(Path.Combine(caseZip, "package", "Assets"));
            var mountOverlay = ContentPathResolver.ResolveVfsMount("Assets", baseDir: caseZip, currentDir: caseZip);
            Assert.IsTrue(mountOverlay.HasContent);
            Assert.AreEqual("folder+zip", mountOverlay.SourceKind);

            // 4. Direct folder without package/
            string caseDirect = Path.Combine(tempRoot, "case_direct");
            string directAssets = Path.Combine(caseDirect, "Assets");
            Directory.CreateDirectory(directAssets);

            var mountDirect = ContentPathResolver.ResolveVfsMount("Assets", baseDir: caseDirect, currentDir: caseDirect);
            Assert.IsTrue(mountDirect.HasContent);
            Assert.AreEqual("folder", mountDirect.SourceKind);
            Assert.AreEqual(directAssets, mountDirect.FolderPath);

            // 5. Missing layout (isolated folder whose ancestors have no Assets or Assets.zip)
            string missingDir = Path.Combine(Path.GetPathRoot(tempRoot) ?? tempRoot, "lunarray_nonexistent_probe_" + Guid.NewGuid().ToString("N"));
            var mountMissing = ContentPathResolver.ResolveVfsMount("NeverExists_" + Guid.NewGuid().ToString("N"), baseDir: missingDir, currentDir: missingDir);
            Assert.IsFalse(mountMissing.HasContent);
            Assert.AreEqual("missing", mountMissing.SourceKind);
            Assert.IsTrue(mountMissing.ProbedPaths.Count >= 2);
            foreach (string probedPath in mountMissing.ProbedPaths)
                Assert.IsTrue(Path.IsPathRooted(probedPath), $"Expected rooted probed path, got '{probedPath}'.");

            // 6. Filesystem root probing must keep root paths rooted (never relative to CWD)
            string driveRoot = Path.GetPathRoot(tempRoot) ?? Path.GetTempPath();
            var rootMissing = ContentPathResolver.ResolveVfsMount("NeverExistsRoot_" + Guid.NewGuid().ToString("N"), baseDir: driveRoot, currentDir: driveRoot);
            Assert.IsFalse(rootMissing.HasContent);
            foreach (string probedPath in rootMissing.ProbedPaths)
                Assert.IsTrue(Path.IsPathRooted(probedPath), $"Expected rooted probed path from filesystem root, got '{probedPath}'.");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [TestMethod]
    public void EngineSettings_PrefersImmediateCwdOverBaseAncestors_AndLoadsDataDirUserOverlay()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"lunarray_cfg_test_{Guid.NewGuid():N}");
        try
        {
            string ancestorDir = Path.Combine(tempRoot, "repo");
            string nestedBase = Path.Combine(ancestorDir, "bin", "Release", "net10.0");
            string cwdDir = Path.Combine(tempRoot, "workdir");
            string dataDir = Path.Combine(tempRoot, "custom_data");
            Directory.CreateDirectory(nestedBase);
            Directory.CreateDirectory(cwdDir);
            Directory.CreateDirectory(dataDir);

            var candidates = EngineSettings.EnumerateConfigCandidates(nestedBase, cwdDir).ToList();
            int cwdIdx = candidates.IndexOf(Path.Combine(cwdDir, "engine.toml"));
            int ancestorIdx = candidates.IndexOf(Path.Combine(ancestorDir, "engine.toml"));
            Assert.IsTrue(cwdIdx >= 0 && ancestorIdx >= 0, "Expected both CWD and ancestor engine.toml candidates.");
            Assert.IsTrue(cwdIdx < ancestorIdx, $"Expected CWD config ({cwdIdx}) before base ancestor config ({ancestorIdx}).");

            File.WriteAllText(
                Path.Combine(dataDir, "user.toml"),
                "[storage]\nautosave_interval_seconds = 77\n[simulation]\noffline_catchup_max_seconds = 4321\n");

            var loaded = EngineSettings.Load(dataDir);
            Assert.AreEqual(77, loaded.AutosaveIntervalSeconds);
            Assert.AreEqual(4321.0, loaded.OfflineCatchupMaxSeconds, 0.01);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [TestMethod]
    public void ResolveStorageBaseDir_RoutesRelativeDataIntoUnifiedPackageWhenPresent()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"lunarray_storage_{Guid.NewGuid():N}");
        try
        {
            string unifiedBase = Path.Combine(tempRoot, "unified");
            string unifiedPkg = Path.Combine(unifiedBase, "package");
            Directory.CreateDirectory(unifiedPkg);

            string? resolved = ContentPathResolver.ResolveStorageBaseDir("data", baseDir: unifiedBase, currentDir: tempRoot);
            Assert.AreEqual(unifiedPkg, resolved);

            // Backwards compatibility: existing sibling <base>/data without package/data keeps baseDir
            string legacyBase = Path.Combine(tempRoot, "legacy");
            Directory.CreateDirectory(Path.Combine(legacyBase, "package"));
            Directory.CreateDirectory(Path.Combine(legacyBase, "data"));
            Assert.IsNull(ContentPathResolver.ResolveStorageBaseDir("data", baseDir: legacyBase, currentDir: tempRoot));

            // Rooted or tokenized data_dir returns null
            Assert.IsNull(ContentPathResolver.ResolveStorageBaseDir(Path.Combine(tempRoot, "abs_data"), baseDir: unifiedBase, currentDir: tempRoot));
            Assert.IsNull(ContentPathResolver.ResolveStorageBaseDir("{AppData}/LunarRay", baseDir: unifiedBase, currentDir: tempRoot));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }
}
