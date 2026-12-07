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

using LunarRay.Core.Networking;
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Tests;

[TestClass]
public sealed class LuaSideWrapperTests
{
    [TestMethod]
    public void StandaloneWrappers_PreserveArgumentsResultsMethodsErrorsAndYields()
    {
        LuaMainThread.MarkMainThread();
        using var lua = new LuaState();
        lua.RegisterFunction("NativeAdd", new Func<int, int, int>((a, b) => a + b));
        lua.Global.DoString("""
            for _, wrap in ipairs({ServerOnly, ClientOnly}) do
                local f = wrap(function(...)
                    assert(select('#', ...) == 3)
                    local a,b,c = ...
                    assert(a == 'first' and b == nil and c == 'last')
                    return a, nil, c
                end)
                local function check(...)
                    assert(select('#', ...) == 3)
                    local a,b,c = ...
                    assert(a == 'first' and b == nil and c == 'last')
                end
                check(f('first', nil, 'last'))
                local thing = { value=40 }
                thing.add = wrap(function(self, n) return self.value + n end)
                assert(thing:add(2) == 42)
                assert(wrap(NativeAdd)(20,22) == 42)
                local ok, err = pcall(wrap(function() error('wrapped failure') end))
                assert(not ok and string.find(err, 'wrapped failure'))
                assert(not pcall(wrap, 42))
                assert(not pcall(wrap))
                local co = coroutine.create(wrap(function()
                    coroutine.yield('paused')
                    return 'done'
                end))
                local ok1, value1 = coroutine.resume(co)
                local ok2, value2 = coroutine.resume(co)
                assert(ok1 and value1 == 'paused' and ok2 and value2 == 'done')
            end
            """);
    }

    [TestMethod]
    public void Wrappers_CheckAtInvocation_AndNetworkTeardownRestoresStandalone()
    {
        LuaMainThread.MarkMainThread();
        using var lua = new LuaState();
        lua.Global.DoString("""
            serverCalls=0; clientCalls=0
            server = ServerOnly(function() serverCalls=serverCalls+1; return 7 end)
            client = ClientOnly(function() clientCalls=clientCalls+1; return 9 end)
            """);
        using var network = new LoopbackNetwork();
        using (var dedicated = new NetExposeRuntime(network.Server, isDedicated: true))
        {
            dedicated.BindLua(lua);
            lua.Global.DoString("assert(server()==7 and select('#', client())==0)");
        }
        using var peer = network.ConnectClient();
        using (var session = new MultiplayerClientSession(peer, lua))
            lua.Global.DoString("assert(client()==9 and select('#', server())==0)");
        lua.Global.DoString("assert(server()==7 and client()==9 and serverCalls==2 and clientCalls==2)");
        using (var localHost = new NetExposeRuntime(network.Server))
        {
            localHost.BindLua(lua);
            lua.Global.DoString("assert(server()==7 and client()==9)");
        }
        using var serverBoot = new LuaState(executionSide: LuaExecutionSide.Server);
        serverBoot.Global.DoString("assert(ServerOnly(function() return 1 end)()==1 and select('#',ClientOnly(function() error('must skip') end)())==0)");
    }

    [TestMethod]
    public void WrongSideCalls_AreSilentExceptWhenDebugLoggingIsEnabled()
    {
        LuaMainThread.MarkMainThread();
        bool debug = Logger.GlobalDebugEnabled;
        var level = Logger.GlobalLogLevel;
        var messages = new List<string>();
        using var subscription = Logger.Subscribe((severity, source, message) =>
        {
            if (source == "LuaState" && severity == LogLevel.Debug) messages.Add(message);
        });
        try
        {
            Logger.ConfigureGlobalDebug(false);
            Logger.ConfigureGlobalLogLevel(LogLevel.Info);
            using var lua = new LuaState(executionSide: LuaExecutionSide.Client);
            lua.Global.DoString("skip = ServerOnly(function() error('must not run') end); skip()");
            Assert.HasCount(0, messages);
            Logger.ConfigureGlobalDebug(true);
            lua.Global.DoString("skip()");
            Assert.HasCount(1, messages);
            StringAssert.Contains(messages[0], "ServerOnly");
        }
        finally
        {
            Logger.ConfigureGlobalDebug(debug);
            Logger.ConfigureGlobalLogLevel(level);
        }
    }
}
