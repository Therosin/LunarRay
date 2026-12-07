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

using LunarRay.Core;
using LunarRay.Core.Networking;
using LunarRay.FileSystem;
using LunarRay.Lua;

namespace LunarRay.Tests;

[TestClass]
public sealed class ServerGameplayExampleTests
{
    [TestMethod]
    public void OptionalGameplayPackage_DamageDeathTransfersAndProgression_PersistAcrossRestart()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", TestPaths.FindAssetsPath()));
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", TestPaths.FindScriptsPath()));
        string data = Path.Combine(Path.GetTempPath(), "lunarray_gameplay_" + Guid.NewGuid().ToString("N"));
        using var network = new LoopbackNetwork();
        var settings = EngineSettings.Default with { AutosaveIntervalSeconds = 0, SaveOnExit = false };
        try
        {
            using (var host = ServerWorldHost.Create(network.Server, settings, data, newWorld: true, enableScaffold: false))
            {
                host.Lua.Global.DoString("""
                    local rules = require('Server.Examples.Gameplay')
                    PlayerData.Set('alice', 'inventory', {wood=10})
                    assert(rules.Transfer('alice', 'bob', 'wood', 3))
                    assert(not rules.Transfer('alice', 'bob', 'wood', 30))
                    Server.On('game.before_damage', function(e) e.amount = e.amount / 2 end)
                    local seenActorId = nil
                    Server.On('game.damaged', function(e) seenActorId = e.actorId; reentered = rules.Damage(' ALICE ', 1, 'reentry') end)
                    Server.On('game.died', function(e) deaths = (deaths or 0) + 1 end)
                    assert(rules.Damage('alice', 20, 'fire'))
                    assert(seenActorId == 'alice')
                    assert(reentered==false)
                    assert(PlayerData.Get('alice', 'stats').health == 90)
                    assert(rules.Damage('alice', 200, 'fire'))
                    assert(deaths == 1)
                    assert(not rules.Damage('alice', 1, 'fire'))
                    assert(rules.SetQuestPhase('alice', 'shelter', 'complete'))
                    """);
                Assert.IsTrue(host.SaveWorld(out var error), error);
            }
            using var restored = ServerWorldHost.Create(network.Server, settings, data, enableScaffold: false);
            restored.Lua.Global.DoString("""
                assert(PlayerData.Get('alice', 'stats').health == 0)
                assert(PlayerData.Get('alice', 'inventory').wood == 7)
                assert(PlayerData.Get('bob', 'inventory').wood == 3)
                assert(PlayerData.Get('alice', 'quests').shelter == 'complete')
                """);
        }
        finally { if (Directory.Exists(data)) Directory.Delete(data, true); }
    }
}
