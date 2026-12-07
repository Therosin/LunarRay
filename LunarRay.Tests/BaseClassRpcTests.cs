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
            local Middle=Class 'RpcMiddle' (Base)
            function Middle:Ping(value) self.super.Ping(self,value+1) end
            local Derived=Class 'RpcDerived' (Middle)
            Derived.ClassName='RpcDerived'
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

    [TestMethod]
    public void Rpc_DynamicInstanceHandlerPrecedesSchemaHandler()
    {
        LuaMainThread.MarkMainThread();
        using var network = new LoopbackNetwork();
        using var peer = network.ConnectClient();
        using var serverLua = new LuaState();
        using var clientLua = new LuaState();
        using var server = new NetExposeRuntime(network.Server, isDedicated: true);
        using var client = new NetExposeRuntime(peer);
        server.BindLua(serverLua); client.BindLua(clientLua);
        const string script = """
            schema = { Ping = function(self) self.called = 'schema' end }
            Net.Expose { Class = schema, Name = 'Dynamic', ServerMethods = { Ping = { RELIABLE_ORDERED, POST_ATTACH, INT } } }
            instance = setmetatable({}, { __index = function(_, key)
                if key == 'Ping' then return function(self) self.called = 'instance' end end
            end })
            Net.BindEntity('dynamic', instance, 'Dynamic')
            """;
        serverLua.Global.DoString(script); clientLua.Global.DoString(script);
        clientLua.Global.DoString("instance.server:Ping(1)");
        network.PumpAll(); server.Pump();
        Assert.AreEqual("instance", serverLua.Global.DoString("return instance.called").String);
    }

    [TestMethod]
    public void Rpc_UnnamedDerivedTableDoesNotReplaceBaseSchema()
    {
        LuaMainThread.MarkMainThread();
        using var network = new LoopbackNetwork();
        using var peer = network.ConnectClient();
        using var serverLua = new LuaState();
        using var clientLua = new LuaState();
        using var server = new NetExposeRuntime(network.Server, isDedicated: true);
        using var client = new NetExposeRuntime(peer);
        server.BindLua(serverLua); client.BindLua(clientLua);
        const string script = """
            base = { ClassName = 'NamedBase', Ping = function(self) self.called = 'base' end }
            derived = setmetatable({ Pong = function(self) self.called = 'derived' end }, { __index = base })
            Net.Expose { Class = base, ServerMethods = { Ping = { RELIABLE_ORDERED, POST_ATTACH, INT } } }
            Net.Expose { Class = derived, ServerMethods = { Pong = { RELIABLE_ORDERED, POST_ATTACH, INT } } }
            baseInst = {}; derivedInst = {}
            Net.BindEntity('base', baseInst, 'NamedBase')
            Net.BindEntity('derived', derivedInst, derived)
            """;
        serverLua.Global.DoString(script); clientLua.Global.DoString(script);
        clientLua.Global.DoString("baseInst.server:Ping(1); derivedInst.server:Pong(1)");
        network.PumpAll(); server.Pump();
        Assert.AreEqual("base", serverLua.Global.DoString("return baseInst.called").String);
        Assert.AreEqual("derived", serverLua.Global.DoString("return derivedInst.called").String);
        Assert.AreNotEqual("NamedBase", serverLua.Global.DoString("return derived.__netClassName").String);
    }

    [TestMethod]
    public void Rpc_PrefersDirectOverrideOverInheritedGroup_PreservesDerivedSchemaName_AndHandlesLookupEdgeCases()
    {
        LuaMainThread.MarkMainThread();
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", TestPaths.FindScriptsPath()));
        using var network = new LoopbackNetwork();
        using var peer = network.ConnectClient();
        using var serverLua = new LuaState();
        using var clientLua = new LuaState();
        var errors = new List<string>();
        using var server = new NetExposeRuntime(network.Server, isDedicated: true, logError: errors.Add);
        using var client = new NetExposeRuntime(peer, logError: errors.Add);
        server.BindLua(serverLua); client.BindLua(clientLua);

        const string setup = """
            local Class = require 'lib.BaseClass'
            BaseEntity = Class 'NetBaseEntity' { ClassName = 'NetBaseEntity' }
            BaseEntity.ServerMethods = {
                Ping = function(self, v) self.called = 'inherited_group:' .. v end
            }
            Net.Expose {
                Class = BaseEntity,
                ServerMethods = { Ping = { RELIABLE_ORDERED, POST_ATTACH, INT } },
                ServerProperties = { Score = INT, Bonus = INT }
            }

            DerivedEntity = Class 'NetDerivedEntity' (BaseEntity)
            DerivedEntity.PrefabId = 'DerivedCustomPrefab'
            function DerivedEntity:Ping(v) self.called = 'derived_method:' .. v end
            Net.Expose {
                Class = DerivedEntity,
                ServerMethods = { Ping = { RELIABLE_ORDERED, POST_ATTACH, INT } },
                ServerProperties = { Score = INT, Bonus = INT }
            }

            baseInst = BaseEntity()
            baseInst.Ping = function(self, v) self.called = 'instance_direct:' .. v end
            Net.BindEntity('inst_override', baseInst, 'NetBaseEntity')

            derivedInst = DerivedEntity()
            Net.BindEntity('derived_custom', derivedInst, 'DerivedCustomPrefab')
            """;
        serverLua.Global.DoString(setup);
        clientLua.Global.DoString(setup);

        // Derived schema name must not have overwritten NetBaseEntity, so both work independently.
        clientLua.Global.DoString("baseInst.server:Ping(3); derivedInst.server:Ping(7)");
        network.PumpAll(); server.Pump(); client.Pump();
        Assert.AreEqual("instance_direct:3", serverLua.Global.DoString("return baseInst.called").String);
        Assert.AreEqual("derived_method:7", serverLua.Global.DoString("return derivedInst.called").String);

        // Test 3: Throwing __index on OnPropertyChanged lookup must not abort pending properties or queued RPCs.
        serverLua.Global.DoString("""
            PropSchema = {}
            Net.Expose {
                Class = PropSchema,
                Name = 'PropSchema',
                ServerMethods = { Ping = { RELIABLE_ORDERED, POST_ATTACH, INT } },
                ServerProperties = { A = INT, B = INT }
            }
            propSrv = {}
            Net.BindEntity('prop_e', propSrv, 'PropSchema')
            Net.SetProperty('prop_e', 'A', 11)
            Net.SetProperty('prop_e', 'B', 22)
            """);
        clientLua.Global.DoString("""
            PropSchema = {}
            Net.Expose {
                Class = PropSchema,
                Name = 'PropSchema',
                ServerMethods = { Ping = { RELIABLE_ORDERED, POST_ATTACH, INT } },
                ServerProperties = { A = INT, B = INT }
            }
            function PropSchema.Ping() end
            propCli = setmetatable({}, {
                __index = function(_, k)
                    if k == 'OnPropertyChanged' then error('boom in __index') end
                end
            })
            propCli.onClient = nil
            """);
        network.PumpAll(); client.Pump();
        clientLua.Global.DoString("Net.BindEntity('prop_e', propCli, 'PropSchema')");
        Assert.AreEqual(11d, clientLua.Global.DoString("return propCli.A").Number);
        Assert.AreEqual(22d, clientLua.Global.DoString("return propCli.B").Number);

        // Test 4: Entity unbound inside ResolveLuaHandler __index must not have its handler invoked.
        serverLua.Global.DoString("""
            UnbindCls = {}
            Net.Expose {
                Class = UnbindCls,
                Name = 'UnbindCls',
                ServerMethods = { Ping = { RELIABLE_ORDERED, POST_ATTACH, INT } }
            }
            unbindRan = false
            unbindInst = setmetatable({}, {
                __index = function(_, k)
                    if k == 'Ping' then
                        Net.UnbindEntity('unbind_e')
                        return function() unbindRan = true end
                    end
                end
            })
            Net.BindEntity('unbind_e', unbindInst, 'UnbindCls')
            """);
        clientLua.Global.DoString("""
            UnbindCls = {}
            Net.Expose {
                Class = UnbindCls,
                Name = 'UnbindCls',
                ServerMethods = { Ping = { RELIABLE_ORDERED, POST_ATTACH, INT } }
            }
            clientUnbind = {}
            Net.BindEntity('unbind_e', clientUnbind, 'UnbindCls')
            clientUnbind.server:Ping(9)
            """);
        network.PumpAll(); server.Pump();
        Assert.IsFalse(serverLua.Global.DoString("return unbindRan").Boolean);
    }
}
