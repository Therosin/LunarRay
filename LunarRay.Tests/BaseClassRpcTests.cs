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
using LunarRay.FileSystem;
using LunarRay.Lua;

namespace LunarRay.Tests;

[TestClass]
public sealed class BaseClassRpcTests
{
    [TestMethod]
    public void Rpc_UsesBaseClassLookupAndVirtualSuper_AndReportsMissingHandlers()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", TestPaths.FindScriptsPath()));
        using var network = new LoopbackNetwork();
        using var peer = network.ConnectClient();
        using var serverLua = new LuaState();
        using var clientLua = new LuaState();
        var errors = new List<string>();
        using var server = new NetExposeRuntime(network.Server, isDedicated:true, logError:errors.Add);
        using var client = new NetExposeRuntime(peer);
        server.BindLua(serverLua); client.BindLua(clientLua);
        const string script = """
            local Class=require 'lib.BaseClass'
            local Base=Class 'RpcBase' {}
            function Base:Ping(value) self.value=value end
            local Derived=Class 'RpcDerived' (Base)
            Derived.ClassName='RpcDerived'
            function Derived:Ping(value) self.super.Ping(self,value+1) end
            Net.Expose {Class=Derived, ServerMethods={
                Ping={RELIABLE_ORDERED,POST_ATTACH,INT},
                Missing={RELIABLE_ORDERED,POST_ATTACH,INT}
            }}
            rpc=Derived()
            Net.BindEntity('rpc',rpc,'RpcDerived')
            """;
        serverLua.Global.DoString(script); clientLua.Global.DoString(script);
        clientLua.Global.DoString("rpc.server:Ping(4); rpc.server:Missing(1)");
        network.PumpAll(); server.Pump(); client.Pump();
        Assert.AreEqual(5d, serverLua.Global.DoString("return rpc.value").Number);
        Assert.IsTrue(errors.Any(e => e.Contains("Missing") && e.Contains("no callable")));
    }
}
