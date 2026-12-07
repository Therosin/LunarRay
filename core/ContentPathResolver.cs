/**
 * Copyright (C) 2026 Theros <https://github.com/therosin>
 *
 * This file is part of LunarRay.
 *
 * LunarRay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * LunarRay is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with LunarRay.  If not, see <https://www.gnu.org/licenses/>.
 */

using LunarRay.FileSystem;

namespace LunarRay.Core;

/// <summary>
/// Resolved loose-folder and/or zip-archive mount location for a VFS content root.
/// </summary>
public sealed record ResolvedContentMount(
    string FolderPath,
    string? ZipPath,
    bool HasFolder,
    bool HasZip,
    IReadOnlyList<string> ProbedPaths)
{
    public bool HasContent => HasFolder || HasZip;

    public string SourceKind => (HasFolder, HasZip) switch
    {
        (true, true) => "folder+zip",
        (true, false) => "folder",
        (false, true) => "zip",
        _ => "missing",
    };

    public string DisplayPath => HasFolder
        ? FolderPath
        : (HasZip && !string.IsNullOrWhiteSpace(ZipPath) ? ZipPath : FolderPath);

    public VirtualFileSystem CreateVfs(string mountName)
        => new(mountName, FolderPath, ZipPath);
}

/// <summary>
/// Shared content and storage path resolver used identically by the graphical client
/// and dedicated headless server, supporting unified <c>package/</c> layouts as well as
/// loose folders and <c>.zip</c> VFS archives.
/// </summary>
public static class ContentPathResolver
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    /// <summary>
    /// Resolves a VFS content mount (<c>Assets</c>, <c>Scripts</c>, etc.) by walking upward from
    /// <paramref name="baseDir"/> and then <paramref name="currentDir"/>, preferring
    /// <c>package/&lt;folderName&gt;[.zip]</c> before <c>&lt;folderName&gt;[.zip]</c>.
    /// </summary>
    public static ResolvedContentMount ResolveVfsMount(
        string folderName,
        string? baseDir = null,
        string? currentDir = null)
    {
        if (string.IsNullOrWhiteSpace(folderName))
            throw new ArgumentException("Folder name cannot be empty.", nameof(folderName));

        string targetName = folderName.Trim();
        string baseRoot = NormalizeDir(baseDir ?? AppContext.BaseDirectory);
        string cwdRoot = NormalizeDir(currentDir ?? Environment.CurrentDirectory);

        var visitedDirs = new HashSet<string>(PathComparer);
        var probed = new List<string>();

        static ResolvedContentMount? ProbeChain(
            string startDir,
            string target,
            HashSet<string> visited,
            List<string> probedList)
        {
            var current = new DirectoryInfo(startDir);
            while (current is not null)
            {
                string fullDir = NormalizeDir(current.FullName);
                if (visited.Add(fullDir))
                {
                    string[] candidates =
                    [
                        Path.Combine(fullDir, "package", target),
                        Path.Combine(fullDir, target),
                    ];

                    foreach (string candidate in candidates)
                    {
                        string zipCandidate = candidate + ".zip";
                        probedList.Add(candidate);
                        probedList.Add(zipCandidate);

                        bool hasFolder = Directory.Exists(candidate);
                        bool hasZip = File.Exists(zipCandidate);
                        if (hasFolder || hasZip)
                        {
                            return new ResolvedContentMount(
                                candidate,
                                hasZip ? zipCandidate : null,
                                hasFolder,
                                hasZip,
                                probedList.ToArray());
                        }
                    }
                }

                current = current.Parent;
            }

            return null;
        }

        var match = ProbeChain(baseRoot, targetName, visitedDirs, probed)
            ?? ProbeChain(cwdRoot, targetName, visitedDirs, probed);

        return match ?? new ResolvedContentMount(
            Path.Combine(baseRoot, targetName),
            null,
            HasFolder: false,
            HasZip: false,
            probed.ToArray());
    }

    /// <summary>
    /// Resolves and mounts both <c>assets</c> (<c>Assets</c>) and <c>scripts</c> (<c>Scripts</c>) VFS roots,
    /// logging the resolved path and source mode (or an error with probed paths when missing).
    /// </summary>
    public static void MountDefaultContent(Logger? vfsLogger = null)
    {
        var logger = vfsLogger ?? new Logger("VFS");
        MountVfsRoot("assets", "Assets", logger);
        MountVfsRoot("scripts", "Scripts", logger);
    }

    public static ResolvedContentMount MountVfsRoot(string mountName, string folderName, Logger? vfsLogger = null)
    {
        var logger = vfsLogger ?? new Logger("VFS");
        var mount = ResolveVfsMount(folderName);
        if (mount.HasContent)
        {
            LuaFSBinder.MountVFS(mount.CreateVfs(mountName));
            logger.LogInfo($"Mounted {mountName}: {mount.DisplayPath} ({mount.SourceKind})");
        }
        else
        {
            logger.LogError($"Missing {mountName} content (probed: {string.Join(", ", mount.ProbedPaths)})");
        }
        return mount;
    }

    /// <summary>
    /// Resolves the storage base directory for relative <c>[storage].data_dir</c> paths so
    /// unified builds place persistent state inside <c>package/data</c> when appropriate.
    /// Returns <c>null</c> when the default base directory (<c>AppContext.BaseDirectory</c>) should be used.
    /// </summary>
    public static string? ResolveStorageBaseDir(
        string? configuredDataDir,
        string? baseDir = null,
        string? currentDir = null)
    {
        string raw = string.IsNullOrWhiteSpace(configuredDataDir) ? "data" : configuredDataDir.Trim();
        if (Path.IsPathRooted(raw) || raw.Contains('{'))
            return null;

        string baseRoot = NormalizeDir(baseDir ?? AppContext.BaseDirectory);
        string cwdRoot = NormalizeDir(currentDir ?? Environment.CurrentDirectory);

        string baseDirect = Path.Combine(baseRoot, raw);
        string basePkgRoot = Path.Combine(baseRoot, "package");
        string basePkgData = Path.Combine(basePkgRoot, raw);

        if (Directory.Exists(basePkgRoot))
        {
            if (Directory.Exists(baseDirect) && !Directory.Exists(basePkgData))
                return null;
            return basePkgRoot;
        }

        if (!Directory.Exists(baseDirect))
        {
            string cwdPkgRoot = Path.Combine(cwdRoot, "package");
            if (Directory.Exists(Path.Combine(cwdPkgRoot, raw)))
                return cwdPkgRoot;
        }

        return null;
    }

    private static string NormalizeDir(string path)
    {
        string full = Path.GetFullPath(path);
        string? root = Path.GetPathRoot(full);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root, comparison))
            return full;
        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}
