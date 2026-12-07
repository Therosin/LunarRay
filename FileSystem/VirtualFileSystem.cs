// -----------------------------------------------------------------------------
//  VirtualFileSystem  – readonly overlay: loose folder (dev overrides) + zip
//  VfsFileInfo        – metadata record for both loose & zip-backed files
//  LuaFSBinder        – FS.* disk helpers (read/write), VFS registry, disk root
//                       MountVFS(name, { folderPath?, zipPath? }), UseVFS(name)
//                       Lua-friendly names: FS.List, FS.GetFileInfo, vfs:List
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using MoonSharp.Interpreter;          // for [MoonSharpUserData] and Table in binder

using LunarRay.Lua;

namespace LunarRay.FileSystem;

// ============================================================================
//  Shared metadata DTO for both loose + zip entries (exposed to Lua)
// ============================================================================
[MoonSharpUserData]
public sealed record VfsFileInfo(
    string Path,
    long Length,
    DateTime LastWriteTimeUtc,
    bool IsFromZip,
    long? CompressedLength,
    string? ContentType
);

// ============================================================================
//  VirtualFileSystem — readonly overlay (folder wins over zip)
// ============================================================================
[MoonSharpUserData]
public sealed class VirtualFileSystem
{
    private readonly Dictionary<string, byte[]> _zipEntries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, VfsFileInfo> _zipMeta = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ZipEntryRef> _zipEntryRefs = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _looseRootFull;
    private readonly List<string> _zipPaths = new();

    public string Name { get; }
    public bool IsReadOnly => true; // baked‑in
    public ZipLoadMode LoadMode { get; }

    public VirtualFileSystem(string name,
                             string? folderPath = null,
                             string? zipPath = null,
                             ZipLoadMode mode = ZipLoadMode.Preload)
    {
        Name = string.IsNullOrWhiteSpace(name) ? "unnamed" : name;
        LoadMode = mode;

        // Resolve loose folder (dev/mod overrides)
        _looseRootFull = Path.GetFullPath(
            string.IsNullOrWhiteSpace(folderPath)
                ? Path.Combine(Environment.CurrentDirectory, "data", name)
                : folderPath);

        // Resolve + load zip (readonly)
        zipPath ??= _looseRootFull + ".zip";
        if (File.Exists(zipPath)) { _zipPaths.Add(zipPath); LoadZip(zipPath); }
    }

    public VirtualFileSystem(string name,
                             string? folderPath,
                             IEnumerable<string> zipPaths,
                             ZipLoadMode mode = ZipLoadMode.Preload)
    {
        Name = string.IsNullOrWhiteSpace(name) ? "unnamed" : name;
        LoadMode = mode;

        _looseRootFull = Path.GetFullPath(
            string.IsNullOrWhiteSpace(folderPath)
                ? Path.Combine(Environment.CurrentDirectory, "data", name)
                : folderPath);

        foreach (var zp in zipPaths ?? Enumerable.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(zp)) continue;
            var full = Path.GetFullPath(zp);
            if (File.Exists(full)) { _zipPaths.Add(full); LoadZip(full); }
        }
    }

    // ------------------ private helpers ------------------
    private static string Normalize(string path)
    {
        var p = path.Replace('\\', '/');
        while (p.StartsWith("./") || p.StartsWith('/')) p = p.TrimStart('.', '/');
        return p;
    }

    private static string? GuessContentType(string vpath)
    {
        var ext = Path.GetExtension(vpath).ToLowerInvariant();
        return ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".dds" => "image/vnd.ms-dds",
            ".tga" => "image/x-targa",
            ".wav" => "audio/wav",
            ".ogg" => "audio/ogg",
            ".mp3" => "audio/mpeg",
            ".json" => "application/json",
            ".txt" => "text/plain",
            ".lua" => "text/x-lua",
            ".bin" => "application/octet-stream",
            _ => null
        };
    }

    private void LoadZip(string zipPath)
    {
        try
        {
            using var fs = File.OpenRead(zipPath);
            using var za = new ZipArchive(fs, ZipArchiveMode.Read);
            foreach (var entry in za.Entries)
            {
                if (string.IsNullOrEmpty(entry.FullName)) continue;
                if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')) continue; // dir marker

                var key = Normalize(entry.FullName);

                if (LoadMode == ZipLoadMode.Preload)
                {
                    // Preload bytes into memory
                    using var es = entry.Open();
                    using var ms = new MemoryStream();
                    es.CopyTo(ms);
                    var bytes = ms.ToArray();
                    _zipEntries[key] = bytes;
                }
                else
                {
                    // Stream on demand by storing reference
                    _zipEntryRefs[key] = new ZipEntryRef(zipPath, entry.FullName, entry.Length, entry.LastWriteTime.UtcDateTime);
                }

                // Metadata
                long? compressed = null;
                try { compressed = entry.CompressedLength; } catch { /* older runtimes may lack it */ }
                var info = new VfsFileInfo(
                    key,
                    entry.Length,
                    entry.LastWriteTime.UtcDateTime,
                    IsFromZip: true,
                    CompressedLength: compressed,
                    ContentType: GuessContentType(key)
                );
                _zipMeta[key] = info;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[VFS] Failed to load zip '{zipPath}': {ex.Message}");
        }
    }

    private bool TryGetLoosePath(string vpath, out string fullPath)
    {
        var rel = Normalize(vpath);
        var candidate = Path.GetFullPath(
            Path.Combine(_looseRootFull, rel.Replace('/', Path.DirectorySeparatorChar)));
        if (!IsUnderLooseRoot(candidate))
        {
            fullPath = string.Empty;
            return false;
        }

        if (File.Exists(candidate))
        {
            fullPath = candidate;
            return true;
        }
        fullPath = string.Empty;
        return false;
    }

    private bool IsUnderLooseRoot(string fullPath)
    {
        var relative = Path.GetRelativePath(_looseRootFull, fullPath);
        if (string.Equals(relative, "..", StringComparison.Ordinal))
            return false;

        if (relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            return false;

        if (relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
            return false;

        return !Path.IsPathFullyQualified(relative);
    }

    // ------------------ public API (readonly) ------------------
    public bool Exists(string vpath)
    {
        if (string.IsNullOrWhiteSpace(vpath)) return false;
        var key = Normalize(vpath);
        return TryGetLoosePath(vpath, out _) || _zipEntries.ContainsKey(key) || _zipEntryRefs.ContainsKey(key);
    }

    public byte[] ReadAllBytes(string vpath)
    {
        if (TryGetLoosePath(vpath, out var full)) return File.ReadAllBytes(full);
        var key = Normalize(vpath);
        if (_zipEntries.TryGetValue(key, out var bytes)) return bytes;
        if (_zipEntryRefs.TryGetValue(key, out var zref))
        {
            using var fs = File.OpenRead(zref.ZipPath);
            using var za = new ZipArchive(fs, ZipArchiveMode.Read);
            var e = za.GetEntry(zref.EntryName);
            if (e == null) throw new FileNotFoundException(vpath);
            using var es = e.Open();
            using var ms = new MemoryStream();
            es.CopyTo(ms);
            return ms.ToArray();
        }
        throw new FileNotFoundException(vpath);
    }

    public string ReadAllText(string vpath, Encoding? encoding = null)
    {
        encoding ??= Encoding.UTF8;
        return encoding.GetString(ReadAllBytes(vpath));
    }

    public Stream OpenRead(string vpath)
    {
        if (TryGetLoosePath(vpath, out var full))
            return File.OpenRead(full);

        var key = Normalize(vpath);
        if (_zipEntries.TryGetValue(key, out var bytes))
            return new MemoryStream(bytes, writable: false);
        if (_zipEntryRefs.TryGetValue(key, out var zref))
        {
            var fs = File.OpenRead(zref.ZipPath);
            var za = new ZipArchive(fs, ZipArchiveMode.Read);
            var e = za.GetEntry(zref.EntryName) ?? throw new FileNotFoundException(vpath);
            var inner = e.Open();
            return new ZipEntryStream(inner, za, fs);
        }
        throw new FileNotFoundException(vpath);
    }

    // file info (loose on demand, zip from cache)
    public VfsFileInfo? GetFileInfo(string vpath)
    {
        if (TryGetLoosePath(vpath, out var full))
        {
            var fi = new FileInfo(full);
            if (!fi.Exists) return null;
            var vpathNorm = Normalize(vpath);
            return new VfsFileInfo(
                vpathNorm,
                fi.Length,
                fi.LastWriteTimeUtc,
                IsFromZip: false,
                CompressedLength: null,
                ContentType: GuessContentType(vpathNorm)
            );
        }

        var key = Normalize(vpath);
        if (_zipMeta.TryGetValue(key, out var meta))
            return meta;

        return null;
    }

    // enumerate (loose ∪ zip)
    public IEnumerable<string> EnumerateFiles(string? startsWith = null)
    {
        var loose = Directory.Exists(_looseRootFull)
            ? Directory.EnumerateFiles(_looseRootFull, "*", SearchOption.AllDirectories)
                       .Select(p => Normalize(Path.GetRelativePath(_looseRootFull, p)))
            : Enumerable.Empty<string>();

        IEnumerable<string> keys = LoadMode == ZipLoadMode.Preload
            ? (IEnumerable<string>)_zipEntries.Keys
            : (IEnumerable<string>)_zipEntryRefs.Keys;
        var all = loose.Concat(keys).Distinct(StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(startsWith))
            return all.OrderBy(s => s, StringComparer.OrdinalIgnoreCase);

        var pre = Normalize(startsWith);
        return all.Where(f => f.StartsWith(pre, StringComparison.OrdinalIgnoreCase))
                  .OrderBy(s => s, StringComparer.OrdinalIgnoreCase);
    }

    // Lua-friendly alias
    public IEnumerable<string> List(string? startsWith = null) => EnumerateFiles(startsWith);
}

public enum ZipLoadMode
{
    Preload = 0,
    Stream = 1
}

internal sealed class ZipEntryRef
{
    public string ZipPath { get; }
    public string EntryName { get; }
    public long Length { get; }
    public DateTime LastWriteTimeUtc { get; }

    public ZipEntryRef(string zipPath, string entryName, long length, DateTime lastWrite)
    {
        ZipPath = zipPath;
        EntryName = entryName;
        Length = length;
        LastWriteTimeUtc = lastWrite;
    }
}

internal sealed class ZipEntryStream : Stream
{
    private readonly Stream _inner;
    private readonly ZipArchive _archive;
    private readonly Stream _archiveStream;

    public ZipEntryStream(Stream inner, ZipArchive archive, Stream archiveStream)
    {
        _inner = inner;
        _archive = archive;
        _archiveStream = archiveStream;
    }

    public override bool CanRead => _inner.CanRead;
    public override bool CanSeek => _inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => _inner.Length;
    public override long Position { get => _inner.Position; set => _inner.Position = value; }
    public override void Flush() => _inner.Flush();
    public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
    public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing)
    {
        try { if (disposing) _inner.Dispose(); }
        finally
        {
            try { _archive.Dispose(); } catch {}
            try { _archiveStream.Dispose(); } catch {}
            base.Dispose(disposing);
        }
    }
}

// ============================================================================
//  LuaFSBinder – disk‑root helpers + VFS mount/lookup exposed as FS.*
// ============================================================================
public static class LuaFSBinder
{
    private static readonly Dictionary<string, VirtualFileSystem> _views = new(StringComparer.OrdinalIgnoreCase);

    private static string _diskRoot = Path.Combine(Environment.CurrentDirectory, "data");

    // ---------------- path helpers ----------------
    private static string DiskFull(string rel)
    {
        var full = Path.GetFullPath(Path.Combine(_diskRoot, rel));
        // prevent escaping the root via .. segments
        var relBack = Path.GetRelativePath(_diskRoot, full);
        if (relBack == ".." || relBack.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Path escapes disk root");
        return full;
    }

    // ---------------- disk read helpers ----------------
    private static bool DiskExists(string path) => File.Exists(DiskFull(path));
    private static byte[] DiskReadAllBytes(string path) => File.ReadAllBytes(DiskFull(path));
    private static string DiskReadAllText(string path) => File.ReadAllText(DiskFull(path));
    private static IEnumerable<string> DiskListFiles(string? prefix)
    {
        if (!Directory.Exists(_diskRoot)) return Array.Empty<string>();
        var files = Directory.EnumerateFiles(_diskRoot, "*", SearchOption.AllDirectories)
                             .Select(p => Path.GetRelativePath(_diskRoot, p).Replace('\\', '/'));
        if (string.IsNullOrWhiteSpace(prefix)) return files;
        var pre = prefix!.Replace('\\', '/');
        return files.Where(f => f.StartsWith(pre, StringComparison.OrdinalIgnoreCase));
    }

    private static VfsFileInfo? DiskGetFileInfo(string path)
    {
        var full = DiskFull(path);
        var fi = new FileInfo(full);
        if (!fi.Exists) return null;
        var norm = path.Replace('\\', '/');
        return new VfsFileInfo(norm, fi.Length, fi.LastWriteTimeUtc, IsFromZip: false, CompressedLength: null, ContentType: null);
    }

    // ---------------- disk write helpers ----------------
    private static bool DiskWriteAllBytes(string path, byte[] data)
    {
        try
        {
            var full = DiskFull(path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            // Atomic-ish write
            var tmp = full + ".tmp";
            File.WriteAllBytes(tmp, data);
            if (File.Exists(full)) File.Replace(tmp, full, null);
            else File.Move(tmp, full);
            return true;
        }
        catch { return false; }
    }

    private static bool DiskWriteAllText(string path, string text)
    {
        try
        {
            var full = DiskFull(path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            var tmp = full + ".tmp";
            File.WriteAllText(tmp, text);
            if (File.Exists(full)) File.Replace(tmp, full, null);
            else File.Move(tmp, full);
            return true;
        }
        catch { return false; }
    }

    private static bool DiskAppendAllText(string path, string text)
    {
        try
        {
            var full = DiskFull(path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.AppendAllText(full, text);
            return true;
        }
        catch { return false; }
    }

    private static bool DiskDelete(string path)
    {
        try
        {
            var full = DiskFull(path);
            if (File.Exists(full)) { File.Delete(full); return true; }
            return false;
        }
        catch { return false; }
    }

    private static bool DiskEnsureDir(string path)
    {
        try
        {
            var full = DiskFull(path);
            Directory.CreateDirectory(full);
            return true;
        }
        catch { return false; }
    }

    // ---------------- configuration ----------------
    public static void SetRoot(string rootPath) => _diskRoot = Path.GetFullPath(rootPath);

    // ---------------- VFS registry ----------------
    public static bool MountVFS(string name, Table opts)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (_views.ContainsKey(name)) return false;

        string? folder = opts.Get("folderPath").CastToString() ?? opts.Get("folder").CastToString();
        string? zip = opts.Get("zipPath").CastToString();
        var zipsVal = opts.Get("zips");
        List<string>? zips = null;
        if (zipsVal.IsNotNil())
        {
            if (zipsVal.Type == DataType.Table)
            {
                zips = new List<string>();
                foreach (var kv in zipsVal.Table.Values)
                {
                    var s = kv.CastToString();
                    if (!string.IsNullOrWhiteSpace(s)) zips.Add(s!);
                }
            }
        }

        var modeStr = opts.Get("mode").CastToString();
        var mode = string.Equals(modeStr, "stream", StringComparison.OrdinalIgnoreCase) ? ZipLoadMode.Stream : ZipLoadMode.Preload;

        VirtualFileSystem vfs;
        if (zips != null && zips.Count > 0)
            vfs = new VirtualFileSystem(name, folder, zips, mode);
        else
            vfs = new VirtualFileSystem(name, folder, zip, mode);
        _views[name] = vfs;
        return true;
    }

    public static VirtualFileSystem? UseVFS(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        return _views.TryGetValue(name, out var v) ? v : null;
    }

    // ---------------- binder ----------------
    [LuaBindingGroup("File system")]
    [LuaBinding("FS.Exists", "path:string", "boolean", "exists.")]
    [LuaBinding("FS.ReadAllBytes", "path:string", "integer[]", "read all bytes.")]
    [LuaBinding("FS.ReadAllText", "path:string", "string", "read all text.")]
    [LuaBinding("FS.WriteAllBytes", "path:string;bytes:integer[]", "boolean", "write all bytes.")]
    [LuaBinding("FS.WriteAllText", "path:string;text:string", "boolean", "write all text.")]
    [LuaBinding("FS.AppendAllText", "path:string;text:string", "boolean", "append all text.")]
    [LuaBinding("FS.Delete", "path:string", "boolean", "delete.")]
    [LuaBinding("FS.EnsureDir", "path:string", "boolean", "ensure dir.")]
    [LuaBinding("FS.List", "prefix?:string|nil", "string[]", "list.")]
    [LuaBinding("FS.GetFileInfo", "path:string", "VfsFileInfo|nil", "get file info.")]
    [LuaBinding("FS.SetRoot", "path:string", "void", "set root.")]
    [LuaBinding("FS.MountVFS", "arg1:string;arg2:table", "boolean", "mount vfs.")]
    [LuaBinding("FS.UseVFS", "name:string", "VirtualFileSystem|nil", "use vfs.")]
    [LuaBindingType(typeof(VirtualFileSystem))]
    [LuaBindingType(typeof(VfsFileInfo))]
    internal static bool BindLua(LuaState lua)
    {
        try
        {
            lua.RegisterType<VirtualFileSystem>();
            lua.RegisterType<VfsFileInfo>();

            // disk R/W helpers
            lua.RegisterFunction("FS.Exists", new Func<string, bool>(DiskExists));
            lua.RegisterFunction("FS.ReadAllBytes", new Func<string, byte[]>(DiskReadAllBytes));
            lua.RegisterFunction("FS.ReadAllText", new Func<string, string>(DiskReadAllText));
            lua.RegisterFunction("FS.WriteAllBytes", new Func<string, byte[], bool>(DiskWriteAllBytes));
            lua.RegisterFunction("FS.WriteAllText", new Func<string, string, bool>(DiskWriteAllText));
            lua.RegisterFunction("FS.AppendAllText", new Func<string, string, bool>(DiskAppendAllText));
            lua.RegisterFunction("FS.Delete", new Func<string, bool>(DiskDelete));
            lua.RegisterFunction("FS.EnsureDir", new Func<string, bool>(DiskEnsureDir));
            lua.RegisterFunction("FS.List", new Func<string?, IEnumerable<string>>(DiskListFiles));
            lua.RegisterFunction("FS.GetFileInfo", new Func<string, VfsFileInfo?>(DiskGetFileInfo));

            // configuration & VFS mgmt
            lua.RegisterFunction("FS.SetRoot", new Action<string>(SetRoot));
            lua.RegisterFunction("FS.MountVFS", new Func<string, Table, bool>(MountVFS));
            lua.RegisterFunction("FS.UseVFS", new Func<string, VirtualFileSystem?>(UseVFS));

            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[LuaFSBinder] BindLua failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Mounts the specified <see cref="VirtualFileSystem"/> into the global VFS registry.
    /// The provided VFS is stored under its <c>Name</c> and will be used to resolve virtual file operations.
    /// </summary>
    /// <param name="vfs">The virtual file system to mount. Must not be <c>null</c> and must have a non-empty <c>Name</c>.</param>
    /// <exception cref="System.ArgumentNullException">Thrown when <paramref name="vfs"/> is <c>null</c>.</exception>
    /// <exception cref="System.ArgumentException">Thrown when <paramref name="vfs"/>.<c>Name</c> is <c>null</c>, empty, or consists only of white-space characters.</exception>
    /// <remarks>
    /// If a VFS with the same <c>Name</c> already exists in the registry, it will be replaced by the provided instance.
    /// </remarks>
    public static void MountVFS(VirtualFileSystem vfs)
    {
        if (vfs == null) throw new ArgumentNullException(nameof(vfs));
        if (string.IsNullOrWhiteSpace(vfs.Name)) throw new ArgumentException("VFS must have a valid name", nameof(vfs));
        _views[vfs.Name] = vfs;
    }

    /// <summary>
    /// Lists the names of all mounted virtual file systems in the global VFS registry.
    /// </summary>
    /// <returns>An enumerable collection of strings representing the names of all mounted VFS instances.</returns>
    /// <remarks>
    /// The names are returned in a case-insensitive sorted order.
    /// </remarks>
    public static IEnumerable<string> ListMountedVFS()
    {
        return _views.Keys.OrderBy(n => n, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Get all mounted VFS instances.
    /// </summary>
    /// <returns>An enumerable collection of all mounted VFS instances.</returns>
    /// <remarks>
    /// The instances are returned in a case-insensitive sorted order.
    /// </remarks>
    public static IEnumerable<VirtualFileSystem> GetMountedVFS()
    {
        return _views.Values;
    }

    /// <summary>
    /// Get a mounted VFS instance by name.
    /// </summary>
    /// <param name="name">The name of the VFS instance to retrieve.</param>
    /// <returns>The mounted VFS instance, or null if not found.</returns>
    public static VirtualFileSystem? GetMountedVFS(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        return _views.TryGetValue(name, out var vfs) ? vfs : null;
    }


    /// <summary>
    /// Unmount a VFS instance by name.
    /// </summary>
    /// <param name="name">The name of the VFS instance to unmount.</param>
    /// <returns><c>true</c> if the VFS was successfully unmounted; otherwise, <c>false</c>.</returns>
    public static bool UnmountVFS(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return _views.Remove(name);
    }

    /// <summary>
    /// Clear all mounted VFS instances.
    /// </summary>
    public static void ClearMountedVFS()
    {
        _views.Clear();
    }
}
