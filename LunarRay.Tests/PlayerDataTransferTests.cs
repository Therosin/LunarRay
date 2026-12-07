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

using LunarRay.Core.Persistence;
using LunarRay.Lua;

namespace LunarRay.Tests;

[TestClass]
public sealed class PlayerDataTransferTests
{
    [TestMethod]
    public void Transfer_ValidatesAndCommitsBothBalancesBeforeLuaObservers()
    {
        LuaMainThread.MarkMainThread();
        using var lua = new LuaState();
        var store = new PlayerDataStore();
        store.BindLua(lua);
        lua.Global.DoString("""
            PlayerData.Set('alice', 'bag', {wood=10, stone=3})
            PlayerData.Set('bob', 'bag', {wood=2})
            local observed = 0
            local observations = {}
            local off = PlayerData.OnChanged(function(actor, section)
                observed = observed + 1
                observations[observed] = {PlayerData.Get('alice', 'bag').wood, PlayerData.Get('bob', 'bag').wood}
            end)
            assert(PlayerData.Transfer('alice', 'bob', 'bag', 'wood', 4))
            assert(observed == 2)
            for _, balances in ipairs(observations) do assert(balances[1]==6 and balances[2]==6) end
            assert(not PlayerData.Transfer('alice', 'bob', 'bag', 'wood', 20))
            assert(not PlayerData.Transfer('alice', 'alice', 'bag', 'wood', 1))
            assert(not PlayerData.Transfer('alice', 'bob', 'bag', 'wood', -1))
            assert(not PlayerData.Transfer('alice', 'bob', 'bag', 'wood', 0/0))
            assert(PlayerData.Get('alice', 'bag').stone == 3)
            assert(observed == 2)
            off()
            PlayerData.Set('large','bag',{wood=1e16})
            PlayerData.Set('small','bag',{wood=0})
            assert(not PlayerData.Transfer('large','small','bag','wood',3))
            assert(PlayerData.Get('large','bag').wood==1e16 and PlayerData.Get('small','bag').wood==0)
            """);
    }
}
