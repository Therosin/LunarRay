/**
 * Copyright (C) 2026 Theros <https://github.com/therosin>
 *
 * This file is part of LunarRay.
 *
 * LunarRay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 */

using System.Diagnostics;
using LunarRay.Core;
using LunarRay.Core.Networking;
using LunarRay.FileSystem;
using LunarRay.Lua;

namespace LunarRay.Server;

/// <summary>
/// Separate dedicated headless server entrypoint sharing LunarRay's core runtime and networking stack.
/// </summary>
internal static class Program
{
    public static int Main(string[] args)
    {
        int port = 27015;
        string worldId = "default";
        int? seedOverride = null;
        bool newWorld = false;
        string? dataDirOverride = null;
        int tickRate = 30;
        int idleTickRate = 2;
        double? offlineCatchupMaxSecOverride = null;
        int maxPlayers = 16;
        string key = "LunarRay:v1";
        bool smokeTest = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], out int p):
                    port = Math.Clamp(p, 0, 65535);
                    i++;
                    break;
                case "--world" when i + 1 < args.Length:
                    worldId = args[++i];
                    break;
                case "--seed" when i + 1 < args.Length && int.TryParse(args[i + 1], out int s):
                    seedOverride = s;
                    i++;
                    break;
                case "--new-world":
                    newWorld = true;
                    break;
                case "--data-dir" when i + 1 < args.Length:
                    dataDirOverride = args[++i];
                    break;
                case "--tickrate" when i + 1 < args.Length && int.TryParse(args[i + 1], out int tr):
                    tickRate = Math.Clamp(tr, 5, 120);
                    i++;
                    break;
                case "--idle-tickrate" when i + 1 < args.Length && int.TryParse(args[i + 1], out int itr):
                    idleTickRate = Math.Clamp(itr, 0, 120);
                    i++;
                    break;
                case "--offline-catchup-max-sec" when i + 1 < args.Length && double.TryParse(args[i + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double ocm) && double.IsFinite(ocm):
                    offlineCatchupMaxSecOverride = ocm < 0.0 ? -1.0 : Math.Min(ocm, 365.0 * 86400.0);
                    i++;
                    break;
                case "--max-players" when i + 1 < args.Length && int.TryParse(args[i + 1], out int mp):
                    maxPlayers = Math.Clamp(mp, 1, 128);
                    i++;
                    break;
                case "--key" when i + 1 < args.Length:
                    key = args[++i];
                    break;
                case "--smoke-test":
                    smokeTest = true;
                    break;
            }
        }

        var settings = EngineSettings.Load();
        if (offlineCatchupMaxSecOverride.HasValue)
            settings = settings with { OfflineCatchupMaxSeconds = offlineCatchupMaxSecOverride.Value };
        Logger.ConfigureGlobalDebug(settings.Debug);
        Logger.ConfigureGlobalLogLevel(settings.LogLevel);
        var logger = new Logger("DedicatedServer");

        string scriptsPath = ResolveContentDir("Scripts");
        string assetsPath = ResolveContentDir("Assets");
        if (Directory.Exists(scriptsPath))
            LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsPath));
        if (Directory.Exists(assetsPath))
            LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));

        string dataDir = !string.IsNullOrWhiteSpace(dataDirOverride)
            ? Path.GetFullPath(dataDirOverride)
            : settings.ResolveDataDirectory(ResolveStorageBaseDir(settings.DataDir));

        using var transport = LiteNetTransport.StartServer(port, key, maxPlayers);
        using var host = ServerWorldHost.Create(
            transport,
            settings,
            dataDir,
            worldId,
            seedOverride,
            newWorld,
            isDedicated: true);

        transport.OnPeerConnected += peerId => logger.LogInfo($"Peer {peerId} connected (peers={transport.ConnectedPeers.Count}).");
        transport.OnPeerDisconnected += peerId => logger.LogInfo($"Peer {peerId} disconnected (peers={transport.ConnectedPeers.Count}).");

        logger.LogInfo(
            $"LunarRay Dedicated Server listening on UDP port {transport.LocalPort} " +
            $"(world='{host.Persistence.WorldId}', seed={host.WorldOptions.BiomeSeed}, tickRate={tickRate}Hz, idleTickRate={idleTickRate}Hz, maxPlayers={maxPlayers}).");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        var sw = Stopwatch.StartNew();
        double lastTickElapsedMs = sw.Elapsed.TotalMilliseconds;
        int ticks = 0;

        while (!cts.IsCancellationRequested)
        {
            double frameStart = sw.Elapsed.TotalMilliseconds;
            int activeRate = (host.Players.Count == 0 && idleTickRate > 0)
                ? Math.Min(tickRate, idleTickRate)
                : tickRate;
            double tickIntervalMs = 1000.0 / activeRate;

            float tickDt = ticks == 0
                ? 1f / activeRate
                : (float)Math.Clamp((frameStart - lastTickElapsedMs) / 1000.0, 0.0001, 2.0);
            lastTickElapsedMs = frameStart;

            host.Tick(tickDt);
            ticks++;

            if (smokeTest && ticks >= 2)
                break;

            double elapsed = sw.Elapsed.TotalMilliseconds - frameStart;
            int sleepMs = (int)Math.Floor(tickIntervalMs - elapsed);
            if (sleepMs > 0)
                Thread.Sleep(sleepMs);
        }

        if (host.SaveWorld(out string? saveErr))
            logger.LogInfo("Saved world state cleanly.");
        else
            logger.LogError($"Failed to save world state on exit: {saveErr}");

        logger.LogInfo("Dedicated server shutting down cleanly.");
        return 0;
    }

    private static string ResolveContentDir(string folderName)
    {
        string[] probeRoots =
        [
            AppContext.BaseDirectory,
            Directory.GetCurrentDirectory(),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "package")),
            Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "package")),
        ];

        foreach (string root in probeRoots)
        {
            string candidate = Path.Combine(root, folderName);
            if (Directory.Exists(candidate))
                return candidate;
        }
        return Path.Combine(AppContext.BaseDirectory, folderName);
    }

    private static string? ResolveStorageBaseDir(string configuredDir)
    {
        string raw = string.IsNullOrWhiteSpace(configuredDir) ? "data" : configuredDir.Trim();
        if (Path.IsPathRooted(raw) || raw.Contains('{'))
            return null;

        string baseCandidate = Path.Combine(AppContext.BaseDirectory, raw);
        string pkgRoot = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "package"));
        string pkgCandidate = Path.Combine(pkgRoot, raw);
        return Directory.Exists(pkgCandidate) && !Directory.Exists(baseCandidate)
            ? pkgRoot
            : null;
    }
}
