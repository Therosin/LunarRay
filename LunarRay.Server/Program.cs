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
        int tickRate = 30;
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
                case "--tickrate" when i + 1 < args.Length && int.TryParse(args[i + 1], out int tr):
                    tickRate = Math.Clamp(tr, 5, 120);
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
        Logger.ConfigureGlobalDebug(settings.Debug);
        Logger.ConfigureGlobalLogLevel(settings.LogLevel);
        var logger = new Logger("DedicatedServer");

        LuaMainThread.MarkMainThread();
        using var lua = new LuaState();
        using var transport = LiteNetTransport.StartServer(port, key, maxPlayers);
        using var netRuntime = new NetExposeRuntime(transport, isDedicated: true, msg => logger.LogError(msg));
        netRuntime.BindLua(lua);

        transport.OnPeerConnected += peerId => logger.LogInfo($"Peer {peerId} connected (peers={transport.ConnectedPeers.Count}).");
        transport.OnPeerDisconnected += peerId => logger.LogInfo($"Peer {peerId} disconnected (peers={transport.ConnectedPeers.Count}).");

        logger.LogInfo($"LunarRay Dedicated Server listening on UDP port {transport.LocalPort} (world='{worldId}', tickRate={tickRate}Hz, maxPlayers={maxPlayers}).");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        var tickIntervalMs = 1000.0 / tickRate;
        var sw = Stopwatch.StartNew();
        int ticks = 0;

        while (!cts.IsCancellationRequested)
        {
            double frameStart = sw.Elapsed.TotalMilliseconds;

            netRuntime.Pump();
            LuaMainThread.RunQueued();
            ticks++;

            if (smokeTest && ticks >= 2)
                break;

            double elapsed = sw.Elapsed.TotalMilliseconds - frameStart;
            int sleepMs = (int)Math.Floor(tickIntervalMs - elapsed);
            if (sleepMs > 0)
                Thread.Sleep(sleepMs);
        }

        logger.LogInfo("Dedicated server shutting down cleanly.");
        return 0;
    }
}
