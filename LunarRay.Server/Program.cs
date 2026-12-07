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

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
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
        bool emptyWorld = false;
        string? dataDirOverride = null;
        int tickRate = 30;
        int idleTickRate = 2;
        double? offlineCatchupMaxSecOverride = null;
        int maxPlayers = 16;
        string key = "LunarRay:v1";
        string? logLevelArg = null;
        string? logFileOverride = null;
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
                case "--empty-world":
                    emptyWorld = true;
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
                case "--log-level" when i + 1 < args.Length:
                    logLevelArg = args[++i];
                    break;
                case "--log-file" when i + 1 < args.Length:
                    logFileOverride = args[++i];
                    break;
                case "--smoke-test":
                    smokeTest = true;
                    break;
            }
        }

        var settings = EngineSettings.Load(dataDirOverride);
        if (offlineCatchupMaxSecOverride.HasValue)
            settings = settings with { OfflineCatchupMaxSeconds = offlineCatchupMaxSecOverride.Value };

        LogLevel effectiveLogLevel = settings.LogLevel;
        bool invalidLogLevel = false;
        if (!string.IsNullOrWhiteSpace(logLevelArg))
        {
            if (Logger.TryParseLogLevel(logLevelArg, out var cliLevel))
                effectiveLogLevel = cliLevel;
            else
                invalidLogLevel = true;
        }

        string dataDir = !string.IsNullOrWhiteSpace(dataDirOverride)
            ? Path.GetFullPath(dataDirOverride)
            : settings.ResolveDataDirectory(ContentPathResolver.ResolveStorageBaseDir(settings.DataDir));

        bool debugEnabled = settings.Debug || effectiveLogLevel == LogLevel.Debug;
        Logger.ConfigureGlobalDebug(debugEnabled);
        Logger.ConfigureGlobalLogLevel(effectiveLogLevel);
        string? activeLogFile = Logger.ConfigureGlobalLogFile(
            string.IsNullOrWhiteSpace(logFileOverride)
                ? Path.Combine(dataDir, "logs", "server.log")
                : logFileOverride);

        var engineLogger = new Logger("Engine");
        var configLogger = new Logger("Config");
        var vfsLogger = new Logger("VFS");
        var simLogger = new Logger("Simulation");
        var networkLogger = new Logger("Network");
        var logger = new Logger("DedicatedServer");

        string version = typeof(Program).Assembly.GetName().Version?.ToString() ?? "1.0.0";
        engineLogger.LogInfo($"LunarRay starting (DedicatedServer, version={version}, pid={Environment.ProcessId})");
        if (settings.SourcePath is not null)
            configLogger.LogInfo($"Loaded engine config: {settings.SourcePath}");
        else
            configLogger.LogWarning("engine.toml not found; using built-in defaults");
        if (invalidLogLevel)
            configLogger.LogWarning($"Unrecognized --log-level '{logLevelArg}'; keeping '{effectiveLogLevel}'.");
        if (activeLogFile is not null)
            engineLogger.LogInfo($"Log file: {activeLogFile} (level={effectiveLogLevel}, debug={debugEnabled})");

        ContentPathResolver.MountDefaultContent(vfsLogger);

        LiteNetTransport? transport = null;
        ServerWorldHost? host = null;
        try
        {
            transport = LiteNetTransport.StartServer(port, key, maxPlayers);
            host = ServerWorldHost.Create(
                transport,
                settings,
                dataDir,
                worldId,
                seedOverride,
                newWorld,
                isDedicated: true,
                enableScaffold: !emptyWorld);
        }
        catch (Exception ex)
        {
            engineLogger.LogError($"Dedicated server startup failed: {ex.Message}");
            engineLogger.LogDebug($"Startup exception details: {ex}");
            host?.Dispose();
            transport?.Dispose();
            return 1;
        }

        using var transportScope = transport;
        using var hostScope = host;

        transport.OnPeerConnected += peerId => networkLogger.LogInfo($"Peer {peerId} connected (peers={transport.ConnectedPeers.Count}).");
        transport.OnPeerDisconnected += peerId => networkLogger.LogInfo($"Peer {peerId} disconnected (peers={transport.ConnectedPeers.Count}).");

        simLogger.LogInfo($"Active: {tickRate}Hz, idle: {idleTickRate}Hz, offline catchup max: {settings.OfflineCatchupMaxSeconds:F0}s");
        networkLogger.LogInfo(
            $"Listening on UDP port {transport.LocalPort} " +
            $"(world='{host.Persistence.WorldId}', seed={host.WorldOptions.BiomeSeed}, maxPlayers={maxPlayers})");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        var commandQueue = new ConcurrentQueue<string>();
        if (!smokeTest)
        {
            var consoleThread = new Thread(() =>
            {
                try
                {
                    while (!cts.IsCancellationRequested)
                    {
                        string? line = Console.ReadLine();
                        if (line is null)
                            break;
                        if (!string.IsNullOrWhiteSpace(line))
                            commandQueue.Enqueue(line);
                    }
                }
                catch
                {
                    // Stdin may be unavailable in headless service environments.
                }
            })
            {
                IsBackground = true,
                Name = "ServerConsoleReader",
            };
            consoleThread.Start();
        }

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

            while (!cts.IsCancellationRequested && commandQueue.TryDequeue(out string? rawCmd))
                ExecuteConsoleCommand(rawCmd, host, logger, activeRate, cts);

            if (cts.IsCancellationRequested)
                break;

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

    private static void ExecuteConsoleCommand(
        string rawCommand,
        ServerWorldHost host,
        Logger logger,
        int activeRateHz,
        CancellationTokenSource cts)
    {
        string trimmed = rawCommand.Trim().TrimStart('/', '!');
        if (trimmed.Length == 0)
            return;

        string[] parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string cmd = parts[0].ToLowerInvariant();

        switch (cmd)
        {
            case "help" or "?":
                logger.LogInfo("Server commands: help, status, players, anchors, save, tp <player|netId> <x> <y> <z>, stop");
                break;

            case "status":
                int loadedChunks = host.Streamer?.LoadedChunkWorldCount ?? 0;
                int anchorCount = host.Streamer?.GetAnchors().Count ?? 0;
                double worldTime = host.Streamer?.WorldTimeSeconds ?? 0.0;
                logger.LogInfo(
                    $"Status: world='{host.Persistence.WorldId}' seed={host.WorldOptions.BiomeSeed} " +
                    $"players={host.Players.Count} chunks={loadedChunks} anchors={anchorCount} " +
                    $"worldTime={worldTime:F1}s rate={activeRateHz}Hz");
                break;

            case "players":
                if (host.Players.Count == 0)
                {
                    logger.LogInfo("Players (0): none connected.");
                    break;
                }
                logger.LogInfo($"Players ({host.Players.Count}):");
                foreach (var p in host.Players.Values)
                {
                    bool colLoaded = host.Streamer?.AreCollisionChunksLoadedAt(p.Node.Position, p.Node.Radius, p.Node.Height) ?? true;
                    logger.LogInfo(
                        $"  netId={p.NetId} name='{p.DisplayName}' actor={p.ActorId} " +
                        $"pos=({p.Node.Position.X:F2}, {p.Node.Position.Y:F2}, {p.Node.Position.Z:F2}) " +
                        $"ready={p.IsClientReady} collisionLoaded={colLoaded}");
                }
                break;

            case "anchors":
                var anchors = host.Streamer?.GetAnchors() ?? [];
                if (anchors.Count == 0)
                {
                    logger.LogInfo("Anchors (0): none registered.");
                    break;
                }
                logger.LogInfo($"Anchors ({anchors.Count}):");
                foreach (var a in anchors)
                {
                    logger.LogInfo(
                        $"  id='{a.Id}' pos=({a.Position.X:F1}, {a.Position.Y:F1}, {a.Position.Z:F1}) " +
                        $"radius={a.RadiusChunks} owner='{a.Owner}' persist={a.Persist}");
                }
                break;

            case "save":
                if (host.SaveWorld(out string? err))
                    logger.LogInfo("Saved world state cleanly.");
                else
                    logger.LogError($"Failed to save world state: {err}");
                break;

            case "tp" when parts.Length >= 5
                && float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float tx)
                && float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float ty)
                && float.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out float tz)
                && float.IsFinite(tx) && float.IsFinite(ty) && float.IsFinite(tz):
                string query = parts[1];
                var match = uint.TryParse(query, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint qNetId)
                    ? host.Players.Values.FirstOrDefault(p => p.NetId == qNetId)
                    : null;
                match ??= host.Players.Values.FirstOrDefault(p =>
                    string.Equals(p.DisplayName, query, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p.ActorId, query, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p.PlayerId, query, StringComparison.OrdinalIgnoreCase));
                if (match is null)
                {
                    logger.LogWarning($"tp: player '{query}' not found.");
                    break;
                }
                match.Node.Position = new Vector3(tx, ty, tz);
                match.Node.Velocity = Vector3.Zero;
                match.LastSyncedState = null;
                logger.LogInfo($"Teleported '{match.DisplayName}' (netId={match.NetId}) to ({tx:F2}, {ty:F2}, {tz:F2}).");
                break;

            case "tp":
                logger.LogWarning("Usage: tp <player|netId> <x> <y> <z>");
                break;

            case "stop" or "quit" or "exit":
                logger.LogInfo("Stopping server by console command...");
                cts.Cancel();
                break;

            default:
                if (!host.TryExecuteLuaCommand(trimmed, out _))
                    logger.LogWarning($"Unknown command '{cmd}'. Type 'help' for available commands.");
                break;
        }
    }
}
