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
