using LunarRay.FileSystem;
using System.IO.Compression;

namespace LunarRay.Tests;

[TestClass]
public sealed class VirtualFileSystemTests
{
    private string _tempRoot = string.Empty;
    private string _looseRoot = string.Empty;

    [TestInitialize]
    public void Setup()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "LunarRayTests", Guid.NewGuid().ToString("N"));
        _looseRoot = Path.Combine(_tempRoot, "root");
        Directory.CreateDirectory(_looseRoot);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [TestMethod]
    public void ReadAllText_AllowsFilesInsideRoot()
    {
        var nestedPath = Path.Combine(_looseRoot, "a", "b");
        Directory.CreateDirectory(nestedPath);
        var filePath = Path.Combine(nestedPath, "inside.txt");
        File.WriteAllText(filePath, "hello");

        var vfs = new VirtualFileSystem("test", folderPath: _looseRoot);
        var text = vfs.ReadAllText("a/b/inside.txt");

        Assert.AreEqual("hello", text);
        Assert.IsTrue(vfs.Exists("a/b/inside.txt"));
    }

    [TestMethod]
    public void TraversalOutsideRoot_IsBlocked()
    {
        var outsideFile = Path.Combine(_tempRoot, "outside.txt");
        File.WriteAllText(outsideFile, "secret");

        var vfs = new VirtualFileSystem("test", folderPath: _looseRoot);

        Assert.IsFalse(vfs.Exists("../outside.txt"));
        Assert.Throws<FileNotFoundException>(() => vfs.ReadAllText("../outside.txt"));
    }

    [TestMethod]
    public void LooseFile_OverridesZipEntry()
    {
        var zipPath = Path.Combine(_tempRoot, "data.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("same/path.txt");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("from-zip");
        }

        var loosePath = Path.Combine(_looseRoot, "same");
        Directory.CreateDirectory(loosePath);
        File.WriteAllText(Path.Combine(loosePath, "path.txt"), "from-loose");

        var vfs = new VirtualFileSystem("test", folderPath: _looseRoot, zipPath: zipPath);
        var text = vfs.ReadAllText("same/path.txt");

        Assert.AreEqual("from-loose", text);
    }

    [TestMethod]
    public void EnumerateFiles_DeduplicatesLooseAndZipEntries()
    {
        var zipPath = Path.Combine(_tempRoot, "data.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            using (var e1 = new StreamWriter(archive.CreateEntry("shared.txt").Open()))
            {
                e1.Write("zip");
            }

            using (var e2 = new StreamWriter(archive.CreateEntry("zip-only.txt").Open()))
            {
                e2.Write("zip-only");
            }
        }

        File.WriteAllText(Path.Combine(_looseRoot, "shared.txt"), "loose");
        File.WriteAllText(Path.Combine(_looseRoot, "loose-only.txt"), "loose-only");

        var vfs = new VirtualFileSystem("test", folderPath: _looseRoot, zipPath: zipPath);
        var files = vfs.EnumerateFiles().ToArray();

        CollectionAssert.AreEquivalent(new[] { "shared.txt", "zip-only.txt", "loose-only.txt" }, files);
    }
}
