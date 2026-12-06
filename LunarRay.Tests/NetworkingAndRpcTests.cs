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
using LunarRay.Core.Networking;
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Tests;

[TestClass]
public sealed class NetworkingAndRpcTests
{
    [TestMethod]
    public void NetChannelBus_LoopbackRequestResponseNotifyAndScopeRelease()
    {
        using var net = new LoopbackNetwork();
        using var client = net.ConnectClient();
        using var serverBus = new NetChannelBus(net.Server);
        using var clientBus = new NetChannelBus(client);

        using var serverScope = serverBus.OpenScope();
        using var clientScope = clientBus.OpenScope();

        var serverCh = serverScope.Channel("chat", "chat_srv");
        var clientCh = clientScope.Channel("chat", "chat_cli");

        var seenNotifs = new List<(long Sender, string Json)>();
        serverCh.OnJson("say", (msg, json) => seenNotifs.Add((msg.SenderPeerId, json)));
        serverCh.HandleJson("echo", (msg, json) => $"{{\"peer\":{msg.SenderPeerId},\"echo\":{json}}}");

        clientCh.EmitJson(client.ServerPeerId, "say", "{\"msg\":\"hello\"}");
        net.PumpAll();
        Assert.HasCount(1, seenNotifs);
        Assert.AreEqual(client.LocalPeerId, seenNotifs[0].Sender);
        Assert.Contains("hello", seenNotifs[0].Json);

        string? reqErr = "unset";
        string? reqResp = null;
        clientCh.RequestJson(client.ServerPeerId, "echo", "\"ping\"", (err, data) =>
        {
            reqErr = err;
            reqResp = data;
        });

        net.PumpAll();
        for (int i = 0; i < 20 && reqErr == "unset"; i++)
        {
            clientBus.Pump();
            Thread.Sleep(5);
        }

        Assert.IsNull(reqErr);
        Assert.AreEqual($"{{\"peer\":{client.LocalPeerId},\"echo\":\"ping\"}}", reqResp);

        // Release clears owner's listeners cleanly
        serverScope.Release("chat_srv");
        clientCh.EmitJson(client.ServerPeerId, "say", "{\"msg\":\"after_release\"}");
        net.PumpAll();
        Assert.HasCount(1, seenNotifs);
    }

    [TestMethod]
    public void BinarySyncStream_EncodeDecodeDiffAndValidation()
    {
        var a = new SyncEntityState { NetId = 42, X = 12.345f, Y = 43.001f, Z = 177.899f, Yaw = 1.25f, Pitch = -0.1f, Flags = 3 };
        var b = new SyncEntityState { NetId = 42, X = 12.346f, Y = 43.500f, Z = 177.899f, Yaw = 1.25f, Pitch = -0.1f, Flags = 7 };

        var delta = BinarySyncStream.Diff(a, b, step: 0.01f);
        Assert.IsNotNull(delta);
        Assert.IsNull(delta!.X, "Sub-quantize X move must be omitted.");
        Assert.AreEqual(43.5f, delta.Y!.Value, 1e-3f);
        Assert.IsNull(delta.Z);
        Assert.AreEqual((byte)7, delta.Flags!.Value);

        byte[] frame = BinarySyncStream.Encode([delta]);
        var decoded = BinarySyncStream.Decode(frame);
        Assert.HasCount(1, decoded);
        Assert.AreEqual(42u, decoded[0].NetId);
        Assert.AreEqual(43.5f, decoded[0].Y!.Value, 1e-3f);
        Assert.AreEqual((byte)7, decoded[0].Flags!.Value);

        Assert.Throws<ArgumentException>(() => BinarySyncStream.Encode([
            new SyncEntityState { NetId = 1, X = float.NaN }
        ]));
        Assert.Throws<ArgumentException>(() => BinarySyncStream.Encode([
            new SyncEntityState { NetId = 1 },
            new SyncEntityState { NetId = 1 },
        ]));

        // Live loopback delivery through BinarySyncScope
        using var net = new LoopbackNetwork();
        using var client = net.ConnectClient();
        using var srvSync = new BinarySyncStream(net.Server);
        using var cliSync = new BinarySyncStream(client);
        using var srvScope = srvSync.OpenScope();
        using var cliScope = cliSync.OpenScope();

        SyncEntityState[]? received = null;
        cliScope.On("entities", "transforms", (_, arr) => received = arr);
        srvScope.Send(client.LocalPeerId, "transforms", [a]);
        net.PumpAll();

        Assert.IsNotNull(received);
        Assert.HasCount(1, received!);
        Assert.AreEqual(42u, received![0].NetId);
        Assert.AreEqual(12.345f, received[0].X!.Value, 1e-4f);
    }

    [TestMethod]
    public void NetExpose_CryEngineStyleServerAndClientRpcs_TypedBinaryRoundTrip()
    {
        LuaMainThread.MarkMainThread();
        using var net = new LoopbackNetwork();
        using var c1 = net.ConnectClient();
        using var c2 = net.ConnectClient();

        using var srvLua = new LuaState();
        using var c1Lua = new LuaState();
        using var c2Lua = new LuaState();

        using var srvNet = new NetExposeRuntime(net.Server, isDedicated: true);
        using var c1Net = new NetExposeRuntime(c1);
        using var c2Net = new NetExposeRuntime(c2);
        srvNet.BindLua(srvLua);
        c1Net.BindLua(c1Lua);
        c2Net.BindLua(c2Lua);

        const string sharedScript = """
            ActionLog = {}
            DoorClass = {
                ServerMethods = {
                    OnClActionPerformed = { RELIABLE_ORDERED, POST_ATTACH, ENTITYID, ENTITYID, STRING },
                },
                ClientMethods = {
                    ClNotifyAction = { RELIABLE_ORDERED, POST_ATTACH, ENTITYID, STRING, BOOL, VEC3 },
                },
                ServerProperties = {
                    isOpen = BOOL,
                },
            }

            Net.Expose({
                Class = DoorClass,
                ClientMethods = DoorClass.ClientMethods,
                ServerMethods = DoorClass.ServerMethods,
                ServerProperties = DoorClass.ServerProperties,
            })

            function DoorClass.ServerMethods:OnClActionPerformed(actorId, targetId, actionName)
                local sender = Net.GetSender()
                table.insert(ActionLog, string.format("SV:%d:%s:%s:%s", sender, actorId, targetId, actionName))
                self.otherClients(sender):ClNotifyAction(actorId, actionName, true, { x = 1.5, y = 2.5, z = 3.5 })
                Net.SetProperty(self.__netEntityId, "isOpen", true)
            end

            function DoorClass.ClientMethods:ClNotifyAction(actorId, actionName, openFlag, pos)
                table.insert(ActionLog, string.format("CL:%s:%s:%s:%.1f:%.1f:%.1f", actorId, actionName, tostring(openFlag), pos.x, pos.y, pos.z))
            end

            DoorInst = setmetatable({ isOpen = false }, { __index = DoorClass })
            Net.BindEntity("door_42", DoorInst, DoorClass)
            """;

        srvLua.Global.DoString(sharedScript, "srv_door.lua");
        c1Lua.Global.DoString(sharedScript, "c1_door.lua");
        c2Lua.Global.DoString(sharedScript, "c2_door.lua");

        // Authority enforcement: client cannot invoke allClients RPCs directly
        Assert.Throws<ScriptRuntimeException>(() =>
            c1Lua.Global.DoString("DoorInst.allClients:ClNotifyAction('p1', 'hack', false, {0,0,0})"));

        // Client 1 calls ServerMethod OnClActionPerformed
        c1Lua.Global.DoString("DoorInst.server:OnClActionPerformed('player_c1', 'door_42', 'open')");
        net.PumpAll();
        srvNet.Pump();
        c1Net.Pump();
        c2Net.Pump();

        var srvLog = srvLua.Global.Globals.Get("ActionLog").Table;
        var c1Log = c1Lua.Global.Globals.Get("ActionLog").Table;
        var c2Log = c2Lua.Global.Globals.Get("ActionLog").Table;

        Assert.AreEqual(1, srvLog.Length);
        Assert.AreEqual($"SV:{c1.LocalPeerId}:player_c1:door_42:open", srvLog.Get(1).String);

        // otherClients(sender) sent to c2 only, not c1
        Assert.AreEqual(0, c1Log.Length);
        Assert.AreEqual(1, c2Log.Length);
        Assert.AreEqual("CL:player_c1:open:true:1.5:2.5:3.5", c2Log.Get(1).String);

        // ServerProperty replicated to both c1 and c2
        Assert.IsTrue(c1Lua.Global.Globals.Get("DoorInst").Table.Get("isOpen").Boolean);
        Assert.IsTrue(c2Lua.Global.Globals.Get("DoorInst").Table.Get("isOpen").Boolean);
    }

    [TestMethod]
    public void NetExpose_PostAttachBuffering_AndServerPropertiesReplication()
    {
        LuaMainThread.MarkMainThread();
        using var net = new LoopbackNetwork();
        using var c1 = net.ConnectClient();

        using var srvLua = new LuaState();
        using var c1Lua = new LuaState();
        using var srvNet = new NetExposeRuntime(net.Server);
        using var c1Net = new NetExposeRuntime(c1);
        srvNet.BindLua(srvLua);
        c1Net.BindLua(c1Lua);

        const string schemaDef = """
            PropChanges = {}
            RpcQueueLog = {}
            TerminalClass = {
                ClientMethods = {
                    ClShowBanner = { RELIABLE_ORDERED, POST_ATTACH, STRING },
                },
                ServerProperties = {
                    powerLevel = INT,
                    label = STRING,
                },
            }
            Net.Expose({
                Class = TerminalClass,
                ClientMethods = TerminalClass.ClientMethods,
                ServerProperties = TerminalClass.ServerProperties,
            })
            function TerminalClass.ClientMethods:ClShowBanner(msg)
                table.insert(RpcQueueLog, msg)
            end
            function TerminalClass:OnPropertyChanged(k, v)
                PropChanges[k] = v
            end
            """;

        srvLua.Global.DoString(schemaDef);
        c1Lua.Global.DoString(schemaDef);

        // Server binds and emits a POST_ATTACH RPC BEFORE client has bound 'term_99'
        srvLua.Global.DoString("""
            SrvTerm = setmetatable({ powerLevel = 0, label = "boot" }, { __index = TerminalClass })
            Net.BindEntity("term_99", SrvTerm, TerminalClass)
            SrvTerm.allClients:ClShowBanner("buffered_welcome")
            """);

        net.PumpAll();
        c1Net.Pump();
        Assert.AreEqual(0, c1Lua.Global.Globals.Get("RpcQueueLog").Table.Length);

        // Client now binds 'term_99' -> buffered POST_ATTACH RPC must replay immediately!
        c1Lua.Global.DoString("""
            CliTerm = setmetatable({ powerLevel = 0, label = "boot" }, { __index = TerminalClass })
            Net.BindEntity("term_99", CliTerm, TerminalClass)
            """);

        Assert.AreEqual(1, c1Lua.Global.Globals.Get("RpcQueueLog").Table.Length);
        Assert.AreEqual("buffered_welcome", c1Lua.Global.Globals.Get("RpcQueueLog").Table.Get(1).String);

        // Now server mutates ServerProperties and client's OnPropertyChanged fires
        srvLua.Global.DoString("""
            Net.SetProperty("term_99", "powerLevel", 9001)
            Net.SetProperty("term_99", "label", "Reactor A")
            """);

        net.PumpAll();
        c1Net.Pump();

        Assert.AreEqual(9001, (int)c1Lua.Global.Globals.Get("CliTerm").Table.Get("powerLevel").Number);
        Assert.AreEqual("Reactor A", c1Lua.Global.Globals.Get("CliTerm").Table.Get("label").String);
        Assert.AreEqual("Reactor A", c1Lua.Global.Globals.Get("PropChanges").Table.Get("label").String);
    }

    [TestMethod]
    public void LiteNetTransport_RealUdpServerAndClient_ExchangesRpcAndBinarySync()
    {
        LuaMainThread.MarkMainThread();
        using var server = LiteNetTransport.StartServer(port: 0, connectionKey: "LunarRayTest", maxPeers: 4);
        using var client = LiteNetTransport.ConnectClient("127.0.0.1", server.LocalPort, connectionKey: "LunarRayTest");

        using var srvNet = new NetExposeRuntime(server, isDedicated: true);
        using var cliNet = new NetExposeRuntime(client);
        using var srvLua = new LuaState();
        using var cliLua = new LuaState();
        srvNet.BindLua(srvLua);
        cliNet.BindLua(cliLua);

        using var cliSyncScope = cliNet.SyncStream.OpenScope();
        using var srvSyncScope = srvNet.SyncStream.OpenScope();

        SyncEntityState[]? receivedSync = null;
        srvSyncScope.On("test", "player_move", (_, arr) => receivedSync = arr);

        var sw = Stopwatch.StartNew();
        while (server.ConnectedPeers.Count == 0 && sw.ElapsedMilliseconds < 3000)
        {
            srvNet.Pump();
            cliNet.Pump();
            Thread.Sleep(5);
        }
        Assert.IsGreaterThan(0, server.ConnectedPeers.Count, "Expected UDP client to connect to ephemeral LiteNet server.");

        const string luaCode = """
            GotUdpRpc = nil
            PingObj = {
                ServerMethods = { SvPing = { RELIABLE_ORDERED, POST_ATTACH, STRING } },
                ClientMethods = { ClPong = { RELIABLE_ORDERED, POST_ATTACH, STRING } },
            }
            Net.Expose({
                Class = PingObj,
                ServerMethods = PingObj.ServerMethods,
                ClientMethods = PingObj.ClientMethods,
            })
            function PingObj.ServerMethods:SvPing(msg)
                GotUdpRpc = msg
                self.allClients:ClPong("pong:" .. msg)
            end
            function PingObj.ClientMethods:ClPong(msg)
                GotUdpRpc = msg
            end
            Net.BindEntity("udp_ping", PingObj, PingObj)
            """;

        srvLua.Global.DoString(luaCode);
        cliLua.Global.DoString(luaCode);

        cliLua.Global.DoString("PingObj.server:SvPing('over_udp')");
        cliSyncScope.Send(client.ServerPeerId, "player_move", [new SyncEntityState { NetId = 7, X = 10f, Y = 20f, Z = 30f }]);

        sw.Restart();
        while (sw.ElapsedMilliseconds < 3000)
        {
            cliNet.Pump();
            srvNet.Pump();
            if (receivedSync is not null
                && srvLua.Global.Globals.Get("GotUdpRpc").String == "over_udp"
                && cliLua.Global.Globals.Get("GotUdpRpc").String == "pong:over_udp")
            {
                break;
            }
            Thread.Sleep(5);
        }

        Assert.AreEqual("over_udp", srvLua.Global.Globals.Get("GotUdpRpc").String);
        Assert.AreEqual("pong:over_udp", cliLua.Global.Globals.Get("GotUdpRpc").String);
        Assert.IsNotNull(receivedSync);
        Assert.AreEqual(7u, receivedSync![0].NetId);
        Assert.AreEqual(20f, receivedSync[0].Y!.Value, 1e-3f);
    }

    [TestMethod]
    public void NetExpose_DeferredRpcExceptionIsolation_DoesNotDropSubsequentQueuedCalls()
    {
        LuaMainThread.MarkMainThread();
        using var net = new LoopbackNetwork();
        using var client = net.ConnectClient();

        using var srvLua = new LuaState();
        using var cliLua = new LuaState();
        using var srvNet = new NetExposeRuntime(net.Server, isDedicated: true);
        using var cliNet = new NetExposeRuntime(client, isDedicated: false);
        srvNet.BindLua(srvLua);
        cliNet.BindLua(cliLua);

        const string schemaLua = """
            Calls = {}
            TestClass = {
                ClientMethods = {
                    OnStep = { RELIABLE_ORDERED, POST_ATTACH, STRING },
                },
            }
            Net.Expose({
                Class = TestClass,
                ClientMethods = TestClass.ClientMethods,
            })
            function TestClass.ClientMethods:OnStep(tag)
                table.insert(Calls, tag)
                if tag == "boom" then
                    error("simulated handler failure")
                end
            end
            """;

        srvLua.Global.DoString(schemaLua);
        cliLua.Global.DoString(schemaLua);

        srvLua.Global.DoString("""
            local srvInst = setmetatable({}, { __index = TestClass })
            Net.BindEntity("late_ent", srvInst, TestClass)
            srvInst.allClients:OnStep("boom")
            srvInst.allClients:OnStep("after_boom")
            """);

        net.PumpAll();
        cliNet.Pump();

        cliLua.Global.DoString("""
            local cliInst = setmetatable({}, { __index = TestClass })
            Net.BindEntity("late_ent", cliInst, TestClass)
            """);

        var calls = cliLua.Global.Globals.Get("Calls").Table;
        Assert.AreEqual(2, calls.Length);
        Assert.AreEqual("boom", calls.Get(1).String);
        Assert.AreEqual("after_boom", calls.Get(2).String);
    }

    [TestMethod]
    public void NetExpose_PreBindServerProperty_AppliedAndNotifiesWhenEntityBinds()
    {
        LuaMainThread.MarkMainThread();
        using var net = new LoopbackNetwork();
        using var client = net.ConnectClient();

        using var srvLua = new LuaState();
        using var cliLua = new LuaState();
        using var srvNet = new NetExposeRuntime(net.Server, isDedicated: true);
        using var cliNet = new NetExposeRuntime(client, isDedicated: false);
        srvNet.BindLua(srvLua);
        cliNet.BindLua(cliLua);

        const string propLua = """
            ObservedProp = nil
            PropClass = {
                ServerProperties = { powerLevel = INT },
            }
            Net.Expose({
                Class = PropClass,
                ServerProperties = PropClass.ServerProperties,
            })
            function PropClass:OnPropertyChanged(key, val)
                ObservedProp = key .. "=" .. tostring(val)
            end
            """;

        srvLua.Global.DoString(propLua);
        cliLua.Global.DoString(propLua);

        srvLua.Global.DoString("""
            local srvInst = setmetatable({}, { __index = PropClass })
            Net.BindEntity("prop_ent", srvInst, PropClass)
            Net.SetProperty("prop_ent", "powerLevel", 9001)
            """);

        net.PumpAll();
        cliNet.Pump();

        cliLua.Global.DoString("""
            CliInst = setmetatable({}, { __index = PropClass })
            Net.BindEntity("prop_ent", CliInst, PropClass)
            """);

        Assert.AreEqual(9001.0, cliLua.Global.DoString("return Net.GetProperty('prop_ent', 'powerLevel')").Number);
        Assert.AreEqual(9001.0, cliLua.Global.DoString("return CliInst.powerLevel").Number);
        Assert.AreEqual("powerLevel=9001", cliLua.Global.Globals.Get("ObservedProp").String);
    }

    [TestMethod]
    public void NetExpose_CyclicLuaJsonTable_ThrowsScriptErrorWithoutStackOverflow()
    {
        LuaMainThread.MarkMainThread();
        using var net = new LoopbackNetwork();
        using var lua = new LuaState();
        using var srvNet = new NetExposeRuntime(net.Server, isDedicated: true);
        srvNet.BindLua(lua);

        var ex = Assert.Throws<ScriptRuntimeException>(() =>
        {
            lua.Global.DoString("""
                CycClass = {
                    ServerMethods = { SendJson = { RELIABLE_ORDERED, POST_ATTACH, JSON } },
                }
                Net.Expose({ Class = CycClass, ServerMethods = CycClass.ServerMethods })
                function CycClass.ServerMethods:SendJson(data) end
                local inst = setmetatable({}, { __index = CycClass })
                Net.BindEntity("cyc_ent", inst, CycClass)
                local t = {}
                t.self = t
                inst.server:SendJson(t)
                """);
        });
        StringAssert.Contains(ex.Message, "cyclic");
    }

    [TestMethod]
    public void NetExpose_GlobalUnboundDeferredRpcCap_LimitsMemoryAcrossEntities()
    {
        LuaMainThread.MarkMainThread();
        using var net = new LoopbackNetwork();
        using var client = net.ConnectClient();

        using var srvLua = new LuaState();
        using var cliLua = new LuaState();
        using var srvNet = new NetExposeRuntime(net.Server, isDedicated: true);
        using var cliNet = new NetExposeRuntime(client, isDedicated: false);
        srvNet.BindLua(srvLua);
        cliNet.BindLua(cliLua);

        const string schemaLua = """
            CapClass = {
                ClientMethods = { Ping = { RELIABLE_ORDERED, POST_ATTACH, INT } },
            }
            Net.Expose({ Class = CapClass, ClientMethods = CapClass.ClientMethods })
            SeenLate = false
            function CapClass.ClientMethods:Ping(v)
                SeenLate = true
            end
            """;

        srvLua.Global.DoString(schemaLua);
        cliLua.Global.DoString(schemaLua);

        // Flood 150 distinct unbound entity IDs on the server (exceeds MaxBufferedEntities=128)
        srvLua.Global.DoString("""
            for i = 1, 150 do
                local id = "flood_" .. i
                local inst = setmetatable({}, { __index = CapClass })
                Net.BindEntity(id, inst, CapClass)
                inst.allClients:Ping(i)
            end
            """);

        net.PumpAll();
        cliNet.Pump();

        // Entity #140 should have been dropped at the global entity queue cap without throwing
        cliLua.Global.DoString("""
            local late = setmetatable({}, { __index = CapClass })
            Net.BindEntity("flood_140", late, CapClass)
            """);

        Assert.IsFalse(cliLua.Global.Globals.Get("SeenLate").Boolean);
    }

    [TestMethod]
    public void LiteNetTransport_OversizedSequencedPayload_PromotesAndDeliversWithoutThrowing()
    {
        using var server = LiteNetTransport.StartServer(port: 0, connectionKey: "LunarRayBigSeq", maxPeers: 4);
        using var client = LiteNetTransport.ConnectClient("127.0.0.1", server.LocalPort, connectionKey: "LunarRayBigSeq");

        var sw = Stopwatch.StartNew();
        while ((server.ConnectedPeers.Count == 0 || client.ConnectedPeers.Count == 0) && sw.ElapsedMilliseconds < 3000)
        {
            server.PollEvents();
            client.PollEvents();
            Thread.Sleep(5);
        }
        Assert.IsGreaterThan(0, client.ConnectedPeers.Count);

        byte[]? received = null;
        using var sub = client.Subscribe("sync", "big_batch", false, (_, payload) =>
        {
            received = payload;
            return [];
        });

        byte[] bigPayload = new byte[2600];
        Array.Fill(bigPayload, (byte)0x5A);
        server.Send(server.EverybodyPeerId, "sync", "big_batch", bigPayload, NetDelivery.Sequenced);

        sw.Restart();
        while (received is null && sw.ElapsedMilliseconds < 3000)
        {
            server.PollEvents();
            client.PollEvents();
            Thread.Sleep(5);
        }

        Assert.IsNotNull(received, "Expected >2000-byte sequenced payload to deliver cleanly via fragmentation promotion.");
        Assert.HasCount(bigPayload.Length, received!);
        Assert.AreEqual((byte)0x5A, received[0]);
    }

    [TestMethod]
    public void NetExpose_PreBindPropertyReplay_StopsWhenCallbackUnbindsEntity()
    {
        LuaMainThread.MarkMainThread();
        using var net = new LoopbackNetwork();
        using var client = net.ConnectClient();

        using var srvLua = new LuaState();
        using var cliLua = new LuaState();
        using var srvNet = new NetExposeRuntime(net.Server, isDedicated: true);
        using var cliNet = new NetExposeRuntime(client, isDedicated: false);
        srvNet.BindLua(srvLua);
        cliNet.BindLua(cliLua);

        const string propLua = """
            ReplayLog = {}
            StopPropClass = {
                ServerProperties = { first = INT, second = INT },
            }
            Net.Expose({
                Class = StopPropClass,
                ServerProperties = StopPropClass.ServerProperties,
            })
            function StopPropClass:OnPropertyChanged(key, val)
                table.insert(ReplayLog, key)
                if key == "first" then
                    Net.UnbindEntity("stop_ent")
                end
            end
            """;

        srvLua.Global.DoString(propLua);
        cliLua.Global.DoString(propLua);

        srvLua.Global.DoString("""
            local srvInst = setmetatable({}, { __index = StopPropClass })
            Net.BindEntity("stop_ent", srvInst, StopPropClass)
            Net.SetProperty("stop_ent", "first", 1)
            Net.SetProperty("stop_ent", "second", 2)
            """);

        net.PumpAll();
        cliNet.Pump();

        cliLua.Global.DoString("""
            CliStopInst = setmetatable({ second = 0 }, { __index = StopPropClass })
            Net.BindEntity("stop_ent", CliStopInst, StopPropClass)
            """);

        var log = cliLua.Global.Globals.Get("ReplayLog").Table;
        Assert.AreEqual(1, log.Length, "Expected second buffered property not to replay after OnPropertyChanged unbound the entity.");
        Assert.AreEqual("first", log.Get(1).String);
        Assert.AreEqual(0.0, cliLua.Global.DoString("return CliStopInst.second").Number);
    }
}
