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

using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Core.Networking;

public enum NetAttachTiming : byte
{
    PreAttach = 0,
    PostAttach = 1,
}

public enum NetFieldType : byte
{
    Bool = 1,
    Int = 2,
    Float = 3,
    String = 4,
    Vec3 = 5,
    EntityId = 6,
    Json = 7,
}

/// <summary>
/// CryEngine-style Net.Expose RPC &amp; ServerProperties runtime + Lua Net.* channel/sync bindings.
/// Supports typed binary RPC serialization, authority validation (server vs client proxies),
/// POST_ATTACH buffering before entity attachment, and reliable ServerProperties replication.
/// </summary>
public sealed class NetExposeRuntime : IDisposable
{
    public const string RpcChannelName = "LunarRay:NetExpose";
    private const string MethodCallEvent = "rpc";
    private const string PropertySyncEvent = "prop";
    private const int MaxBufferedRpcsPerEntity = 64;
    private const int MaxBufferedEntities = 128;
    private const int MaxTotalBufferedRpcs = 512;
    private const int MaxBufferedPropertiesPerEntity = 64;
    private const int MaxLuaJsonDepth = 32;

    private sealed record ExposedMethodSpec(
        string Name,
        bool IsServerMethod,
        NetDelivery Delivery,
        NetAttachTiming AttachTiming,
        NetFieldType[] ArgTypes);

    private sealed class ExposedClassSchema
    {
        public required string ClassName { get; init; }
        public required Table ClassTable { get; init; }
        public Dictionary<string, ExposedMethodSpec> ServerMethods { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, ExposedMethodSpec> ClientMethods { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, NetFieldType> ServerProperties { get; } = new(StringComparer.Ordinal);
    }

    private sealed class BoundEntityEntry
    {
        public required string EntityId { get; init; }
        public required Table Instance { get; init; }
        public required ExposedClassSchema Schema { get; init; }
        public Table? ServerProxy { get; set; }
        public Table? AllClientsProxy { get; set; }
        public Dictionary<string, DynValue> Properties { get; } = new(StringComparer.Ordinal);
    }

    private readonly record struct BufferedRpc(
        long SenderPeerId,
        string EntityId,
        string MethodName,
        byte[] ArgsPayload);

    private readonly INetTransport _transport;
    private readonly bool _isDedicated;
    private readonly NetChannelBus _channelBus;
    private readonly NetScope _channelScope;
    private readonly BinarySyncStream _syncStream;
    private readonly BinarySyncScope _syncScope;
    private readonly List<IDisposable> _transportSubs = [];
    private readonly List<IDisposable> _luaSideLeases = [];
    private readonly Dictionary<Script, DynValue> _luaIndexers = new();
    private readonly Dictionary<string, ExposedClassSchema> _schemasByName = new(StringComparer.Ordinal);
    private readonly Dictionary<Table, ExposedClassSchema> _schemasByTable = new();
    private readonly Dictionary<string, BoundEntityEntry> _boundEntities = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Queue<BufferedRpc>> _postAttachQueue = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, (NetFieldType FieldType, byte[] RawPayload)>> _pendingPropertyUpdates = new(StringComparer.Ordinal);
    private readonly Action<string> _logError;
    private int _totalBufferedRpcs;
    private int _autoSchemaSeq;
    private long _currentSenderPeerId;
    private bool _disposed;

    public NetChannelBus ChannelBus => _channelBus;
    public BinarySyncStream SyncStream => _syncStream;

    public NetExposeRuntime(INetTransport transport, bool isDedicated = false, Action<string>? logError = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _isDedicated = isDedicated;
        _logError = logError ?? (message => new Logger("Network").LogError(message));
        _channelBus = new NetChannelBus(_transport, logError);
        _channelScope = _channelBus.OpenScope();
        _syncStream = new BinarySyncStream(_transport);
        _syncScope = _syncStream.OpenScope();

        _transportSubs.Add(_transport.Subscribe(RpcChannelName, MethodCallEvent, false, (msg, payload) =>
        {
            HandleIncomingRpc(msg.SenderPeerId, payload);
            return [];
        }));
        _transportSubs.Add(_transport.Subscribe(RpcChannelName, PropertySyncEvent, false, (msg, payload) =>
        {
            HandleIncomingPropertySync(msg.SenderPeerId, payload);
            return [];
        }));
    }

    public void Pump()
    {
        if (_disposed) return;
        _transport.PollEvents();
        _channelBus.Pump();
    }

    [LuaBindingGroup("Networking")]
    [LuaBinding("Net.IsServer", "", "boolean", "returns true when running as authoritative server or singleplayer host.")]
    [LuaBinding("Net.IsClient", "", "boolean", "returns true when connected as a network client.")]
    [LuaBinding("Net.IsDedicated", "", "boolean", "returns true on a headless dedicated server binary.")]
    [LuaBinding("Net.GetLocalPeerId", "", "integer", "returns this process's network peer ID.")]
    [LuaBinding("Net.GetServerPeerId", "", "integer", "returns the authoritative server peer ID.")]
    [LuaBinding("Net.GetConnectedPeers", "", "integer[]", "returns connected peer IDs.")]
    [LuaBinding("Net.GetSender", "", "integer", "returns the sender peer ID inside an active RPC callback.")]
    [LuaBinding("Net.Expose", "spec:table", "table", "registers CryEngine-style ServerMethods, ClientMethods, and ServerProperties on a class/entity table.")]
    [LuaBinding("Net.BindEntity", "entityId:string;instance:table;classOrName:any", "table", "binds a spawned entity instance to its Net.Expose schema and attaches .server / .allClients / .otherClients / .onClient proxies.")]
    [LuaBinding("Net.UnbindEntity", "entityId:string", "boolean", "unbinds a replicated entity instance and clears its buffered RPCs.")]
    [LuaBinding("Net.SetProperty", "entityId:string;key:string;value:any", "void", "sets and replicates a ServerProperty from server to clients.")]
    [LuaBinding("Net.GetProperty", "entityId:string;key:string", "any", "gets the replicated value of a ServerProperty.")]
    [LuaBinding("Net.SyncProperties", "entityId:string;targetPeerId:integer?", "void", "broadcasts or sends all ServerProperties for an entity to clients.")]
    [LuaBinding("Net.Channel", "name:string;owner:string?", "table", "opens a scoped JSON message channel (On, Handle, Emit, Request, Off).")]
    public bool BindLua(LuaState lua)
    {
        if (lua is null) return false;
        _luaSideLeases.Add(lua.UseExecutionSide(_transport.IsClient ? LuaExecutionSide.Client
            : _isDedicated ? LuaExecutionSide.Server : lua.ExecutionSide));
        var net = new Table(lua.Global.Globals.OwnerScript)
        {
            // Delivery constants
            ["RELIABLE_ORDERED"] = (int)NetDelivery.ReliableOrdered,
            ["RELIABLE_UNORDERED"] = (int)NetDelivery.ReliableUnordered,
            ["SEQUENCED"] = (int)NetDelivery.Sequenced,
            ["UNRELIABLE"] = (int)NetDelivery.Unreliable,

            // Attach timing constants
            ["PRE_ATTACH"] = (int)NetAttachTiming.PreAttach,
            ["POST_ATTACH"] = (int)NetAttachTiming.PostAttach,

            // Typed argument constants
            ["BOOL"] = (int)NetFieldType.Bool,
            ["INT"] = (int)NetFieldType.Int,
            ["FLOAT"] = (int)NetFieldType.Float,
            ["STRING"] = (int)NetFieldType.String,
            ["VEC3"] = (int)NetFieldType.Vec3,
            ["ENTITYID"] = (int)NetFieldType.EntityId,
            ["JSON"] = (int)NetFieldType.Json,
        };

        net["IsServer"] = new Func<bool>(() => _transport.IsServer);
        net["IsClient"] = new Func<bool>(() => _transport.IsClient);
        net["IsDedicated"] = new Func<bool>(() => _isDedicated);
        net["GetLocalPeerId"] = new Func<long>(() => _transport.LocalPeerId);
        net["GetServerPeerId"] = new Func<long>(() => _transport.ServerPeerId);
        net["GetSender"] = new Func<long>(() => _currentSenderPeerId);
        net["GetConnectedPeers"] = new Func<DynValue>(() =>
        {
            var tbl = new Table(lua.Global.Globals.OwnerScript);
            int idx = 1;
            foreach (long p in _transport.ConnectedPeers)
                tbl[idx++] = p;
            return DynValue.NewTable(tbl);
        });

        net["Expose"] = new Func<Table, DynValue>(Expose);
        net["BindEntity"] = new Func<string, Table, DynValue, DynValue>(BindEntity);
        net["UnbindEntity"] = new Func<string, bool>(UnbindEntity);
        net["SetProperty"] = new Action<string, string, DynValue>(SetProperty);
        net["GetProperty"] = new Func<string, string, DynValue>(GetProperty);
        net["SyncProperties"] = new Action<string, DynValue>(SyncProperties);
        net["Channel"] = new Func<string, string?, DynValue>((name, owner) => CreateLuaChannel(lua.Global.Globals.OwnerScript, name, owner ?? "lua"));

        lua.Global.SetValue("Net", DynValue.NewTable(net));

        // Expose matching CryEngine global constants too so specs written literally as:
        // { RELIABLE_ORDERED, POST_ATTACH, ENTITYID, ENTITYID, STRING } work out of the box.
        foreach (string key in new[]
        {
            "RELIABLE_ORDERED", "RELIABLE_UNORDERED", "SEQUENCED", "UNRELIABLE",
            "PRE_ATTACH", "POST_ATTACH",
            "BOOL", "INT", "FLOAT", "STRING", "VEC3", "ENTITYID", "JSON",
        })
        {
            lua.Global.SetValue(key, net.Get(key));
        }

        return true;
    }

    private DynValue Expose(Table spec)
    {
        if (spec is null)
            throw new ScriptRuntimeException("Net.Expose requires a specification table.");

        var clsVal = spec.Get("Class");
        if (clsVal.Type != DataType.Table || clsVal.Table is null)
            throw new ScriptRuntimeException("Net.Expose requires Class = <table|self>.");

        var clsTable = clsVal.Table;
        string className = ResolveSchemaName(spec, clsTable);

        var schema = new ExposedClassSchema
        {
            ClassName = className,
            ClassTable = clsTable,
        };

        ParseMethodGroup(spec.Get("ServerMethods"), isServerMethod: true, schema.ServerMethods);
        ParseMethodGroup(spec.Get("ClientMethods"), isServerMethod: false, schema.ClientMethods);
        ParsePropertyGroup(spec.Get("ServerProperties"), schema.ServerProperties);

        _schemasByName[className] = schema;
        _schemasByTable[clsTable] = schema;
        clsTable["__netClassName"] = className;

        // Convenience: if an entityId was passed inline on the table or spec, bind immediately.
        var entityIdVal = spec.Get("EntityId");
        if (entityIdVal.Type != DataType.String)
            entityIdVal = clsTable.Get("__netEntityId");
        if (entityIdVal.Type == DataType.String && !string.IsNullOrWhiteSpace(entityIdVal.String))
            BindEntityInternal(entityIdVal.String.Trim(), clsTable, schema);

        return DynValue.NewTable(clsTable);
    }

    private DynValue BindEntity(string entityId, Table instance, DynValue classOrName)
    {
        if (string.IsNullOrWhiteSpace(entityId))
            throw new ScriptRuntimeException("Net.BindEntity requires a non-empty entityId.");
        if (instance is null)
            throw new ScriptRuntimeException("Net.BindEntity requires an entity instance table.");

        var schema = ResolveSchema(instance, classOrName);
        BindEntityInternal(entityId.Trim(), instance, schema);
        return DynValue.NewTable(instance);
    }

    private void BindEntityInternal(string entityId, Table instance, ExposedClassSchema schema)
    {
        var entry = new BoundEntityEntry
        {
            EntityId = entityId,
            Instance = instance,
            Schema = schema,
        };

        foreach (var kv in schema.ServerProperties)
        {
            var initial = instance.Get(kv.Key);
            entry.Properties[kv.Key] = initial.IsNil() ? DefaultForFieldType(kv.Value) : initial;
        }

        var script = instance.OwnerScript;
        var serverProxy = new Table(script);
        var allClientsProxy = new Table(script);

        foreach (var method in schema.ServerMethods.Values)
        {
            var captured = method;
            serverProxy[captured.Name] = CallbackFunction.FromDelegate(script, (CallbackArguments args) =>
            {
                InvokeProxyRpc(entry, captured, targetMode: ProxyTargetMode.Server, explicitTargetPeer: 0, excludePeer: 0, serverProxy, args);
                return DynValue.Nil;
            });
        }

        foreach (var method in schema.ClientMethods.Values)
        {
            var captured = method;
            allClientsProxy[captured.Name] = CallbackFunction.FromDelegate(script, (CallbackArguments args) =>
            {
                InvokeProxyRpc(entry, captured, targetMode: ProxyTargetMode.AllClients, explicitTargetPeer: 0, excludePeer: 0, allClientsProxy, args);
                return DynValue.Nil;
            });
        }

        entry.ServerProxy = serverProxy;
        entry.AllClientsProxy = allClientsProxy;

        instance["__netEntityId"] = entityId;
        instance["__netClassName"] = schema.ClassName;
        instance["server"] = serverProxy;
        instance["allClients"] = allClientsProxy;
        instance["otherClients"] = new Func<long, DynValue>(excludePeer =>
        {
            var proxy = new Table(script);
            foreach (var method in schema.ClientMethods.Values)
            {
                var captured = method;
                proxy[captured.Name] = CallbackFunction.FromDelegate(script, (CallbackArguments args) =>
                {
                    InvokeProxyRpc(entry, captured, targetMode: ProxyTargetMode.OtherClients, explicitTargetPeer: 0, excludePeer: excludePeer, proxy, args);
                    return DynValue.Nil;
                });
            }
            return DynValue.NewTable(proxy);
        });
        instance["onClient"] = new Func<long, DynValue>(targetPeer =>
        {
            var proxy = new Table(script);
            foreach (var method in schema.ClientMethods.Values)
            {
                var captured = method;
                proxy[captured.Name] = CallbackFunction.FromDelegate(script, (CallbackArguments args) =>
                {
                    InvokeProxyRpc(entry, captured, targetMode: ProxyTargetMode.SingleClient, explicitTargetPeer: targetPeer, excludePeer: 0, proxy, args);
                    return DynValue.Nil;
                });
            }
            return DynValue.NewTable(proxy);
        });

        _boundEntities[entityId] = entry;

        // Apply any ServerProperties received prior to entity attachment.
        if (_pendingPropertyUpdates.Remove(entityId, out var pendingProps))
        {
            foreach (var kv in pendingProps)
            {
                if (!_boundEntities.TryGetValue(entityId, out var currentEntry) || !ReferenceEquals(currentEntry, entry))
                    break;
                if (!entry.Schema.ServerProperties.TryGetValue(kv.Key, out var expectedType) || expectedType != kv.Value.FieldType)
                    continue;

                DynValue decoded = DecodeSingleTypedValue(entry.Instance.OwnerScript, kv.Value.FieldType, kv.Value.RawPayload);
                entry.Properties[kv.Key] = decoded;
                entry.Instance[kv.Key] = decoded;

                try
                {
                    var cb = LuaField(entry.Instance, "OnPropertyChanged");
                    if (cb.Type != DataType.Function)
                        cb = LuaField(entry.Schema.ClassTable, "OnPropertyChanged");
                    if (cb.Type == DataType.Function)
                        cb.Function.Call(DynValue.NewTable(entry.Instance), DynValue.NewString(kv.Key), decoded);
                }
                catch (Exception ex)
                {
                    _logError($"OnPropertyChanged error for '{entityId}.{kv.Key}': {ex.Message}");
                }
            }
        }

        // Flush any POST_ATTACH RPCs that arrived before attachment completed.
        if (_postAttachQueue.Remove(entityId, out var queued))
        {
            _totalBufferedRpcs = Math.Max(0, _totalBufferedRpcs - queued.Count);
            while (queued.Count > 0)
            {
                var pending = queued.Dequeue();
                if (!_boundEntities.TryGetValue(entityId, out var currentEntry) || !ReferenceEquals(currentEntry, entry))
                    break;
                try
                {
                    DispatchToBoundEntity(currentEntry, pending.SenderPeerId, pending.MethodName, pending.ArgsPayload);
                }
                catch (Exception ex)
                {
                    _logError($"Deferred RPC '{entityId}.{pending.MethodName}' failed: {ex.Message}");
                }
            }
        }
    }

    public bool UnbindEntity(string entityId)
    {
        if (string.IsNullOrWhiteSpace(entityId))
            return false;
        string key = entityId.Trim();
        if (_postAttachQueue.Remove(key, out var removedQueue))
            _totalBufferedRpcs = Math.Max(0, _totalBufferedRpcs - removedQueue.Count);
        _pendingPropertyUpdates.Remove(key);
        return _boundEntities.Remove(key);
    }

    private enum ProxyTargetMode : byte
    {
        Server = 0,
        AllClients = 1,
        OtherClients = 2,
        SingleClient = 3,
    }

    private void InvokeProxyRpc(
        BoundEntityEntry entry,
        ExposedMethodSpec spec,
        ProxyTargetMode targetMode,
        long explicitTargetPeer,
        long excludePeer,
        Table proxyTable,
        CallbackArguments rawArgs)
    {
        int offset = (rawArgs.Count > 0 && rawArgs[0].Type == DataType.Table && ReferenceEquals(rawArgs[0].Table, proxyTable))
            ? 1
            : 0;

        int argCount = rawArgs.Count - offset;
        if (argCount != spec.ArgTypes.Length)
        {
            throw new ScriptRuntimeException(
                $"RPC '{spec.Name}' expected {spec.ArgTypes.Length} argument(s), got {argCount}.");
        }

        byte[] argsPayload = EncodeTypedArgs(spec.ArgTypes, rawArgs, offset);

        if (targetMode == ProxyTargetMode.Server)
        {
            if (_transport.IsServer)
            {
                DispatchToBoundEntity(entry, _transport.LocalPeerId, spec.Name, argsPayload);
                return;
            }
            byte[] packet = EncodeRpcPacket(entry.EntityId, spec.Name, argsPayload);
            _transport.Send(_transport.ServerPeerId, RpcChannelName, MethodCallEvent, packet, spec.Delivery);
            return;
        }

        if (!_transport.IsServer)
        {
            throw new ScriptRuntimeException(
                $"Authority violation: client cannot invoke ClientMethod RPC '{spec.Name}' on entity '{entry.EntityId}'.");
        }

        byte[] clientPacket = EncodeRpcPacket(entry.EntityId, spec.Name, argsPayload);
        switch (targetMode)
        {
            case ProxyTargetMode.AllClients:
                _transport.Send(_transport.EverybodyPeerId, RpcChannelName, MethodCallEvent, clientPacket, spec.Delivery);
                break;
            case ProxyTargetMode.OtherClients:
                foreach (long peerId in _transport.ConnectedPeers)
                {
                    if (peerId != excludePeer)
                        _transport.Send(peerId, RpcChannelName, MethodCallEvent, clientPacket, spec.Delivery);
                }
                break;
            case ProxyTargetMode.SingleClient:
                if (explicitTargetPeer > 0)
                    _transport.Send(explicitTargetPeer, RpcChannelName, MethodCallEvent, clientPacket, spec.Delivery);
                break;
        }
    }

    private void HandleIncomingRpc(long senderPeerId, byte[] packet)
    {
        DecodeRpcPacket(packet, out string entityId, out string methodName, out byte[] argsPayload);
        if (!_boundEntities.TryGetValue(entityId, out var entry))
        {
            if (_totalBufferedRpcs >= MaxTotalBufferedRpcs)
                return;

            // Buffer until BindEntity runs on this peer (CryEngine POST_ATTACH semantics).
            if (!_postAttachQueue.TryGetValue(entityId, out var q))
            {
                if (_postAttachQueue.Count >= MaxBufferedEntities)
                    return;
                q = new Queue<BufferedRpc>();
                _postAttachQueue[entityId] = q;
            }
            if (q.Count < MaxBufferedRpcsPerEntity)
            {
                q.Enqueue(new BufferedRpc(senderPeerId, entityId, methodName, argsPayload));
                _totalBufferedRpcs++;
            }
            return;
        }

        DispatchToBoundEntity(entry, senderPeerId, methodName, argsPayload);
    }

    private void DispatchToBoundEntity(BoundEntityEntry entry, long senderPeerId, string methodName, byte[] argsPayload)
    {
        ExposedMethodSpec? spec;
        if (_transport.IsServer)
        {
            if (!entry.Schema.ServerMethods.TryGetValue(methodName, out spec))
                return; // Reject non-ServerMethods sent by clients.
        }
        else
        {
            if (senderPeerId != _transport.ServerPeerId || !entry.Schema.ClientMethods.TryGetValue(methodName, out spec))
                return; // Reject spoofed non-server senders or non-ClientMethods.
        }

        DynValue fn = ResolveLuaHandler(entry, spec);
        if (!_boundEntities.TryGetValue(entry.EntityId, out var currentEntry) || !ReferenceEquals(currentEntry, entry))
            return;
        if (fn.Type != DataType.Function)
        {
            _logError($"Registered RPC '{entry.Schema.ClassName}.{spec.Name}' has no callable Lua handler.");
            return;
        }

        DynValue[] args = DecodeTypedArgs(entry.Instance.OwnerScript, spec.ArgTypes, argsPayload);
        var callArgs = new object[args.Length + 1];
        callArgs[0] = DynValue.NewTable(entry.Instance);
        for (int i = 0; i < args.Length; i++)
            callArgs[i + 1] = args[i];

        long prevSender = _currentSenderPeerId;
        _currentSenderPeerId = senderPeerId;
        try
        {
            fn.Function.Call(callArgs);
        }
        finally
        {
            _currentSenderPeerId = prevSender;
        }
    }

    private DynValue LuaField(Table table, string key)
    {
        if (!_luaIndexers.TryGetValue(table.OwnerScript, out var indexer))
            _luaIndexers[table.OwnerScript] = indexer = table.OwnerScript.DoString("return function(t,k) return t[k] end");
        return table.OwnerScript.Call(indexer, DynValue.NewTable(table), DynValue.NewString(key));
    }

    private DynValue TryResolveOnSingleTable(Table tbl, string groupKey, string methodName)
    {
        DynValue TryMembers(Table container)
        {
            var grp = container.Get(groupKey);
            if (grp.Type == DataType.Table)
            {
                var gfn = LuaField(grp.Table, methodName);
                if (gfn.Type == DataType.Function) return gfn;
            }
            var direct = container.Get(methodName);
            return direct.Type == DataType.Function ? direct : DynValue.Nil;
        }

        var own = TryMembers(tbl);
        if (own.Type == DataType.Function) return own;

        var members = tbl.MetaTable?.Get("__members");
        if (members is not { Type: DataType.Table }) return DynValue.Nil;
        var group = members.Table.Get(groupKey);
        if (group.Type == DataType.Table)
        {
            var grouped = LuaField(group.Table, methodName);
            if (grouped.Type == DataType.Function) return grouped;
        }
        if (members.Table.Get(methodName).Type != DataType.Function) return DynValue.Nil;
        // Class methods need BaseClass's index wrapper to establish the declaring
        // class for self.super. Group handlers are already resolved separately.
        return LuaField(tbl, methodName);
    }

    private DynValue WalkPrototypeChain(Table start, string groupKey, string methodName)
    {
        var visited = new HashSet<Table>();
        Table? current = start;
        for (int depth = 0; current is not null && depth < 32 && visited.Add(current); depth++)
        {
            var found = TryResolveOnSingleTable(current, groupKey, methodName);
            if (found.Type == DataType.Function) return found;

            var meta = current.MetaTable;
            if (meta is null) break;

            if (string.Equals(meta.Get("__kind").String, "Instance", StringComparison.Ordinal)
                && meta.Get("__class") is { Type: DataType.Table } instCls)
            {
                current = instCls.Table;
                continue;
            }

            if (meta.Get("__super") is { Type: DataType.Table } superCls)
            {
                current = superCls.Table;
                continue;
            }

            if (meta.Get("__index") is { Type: DataType.Table } idxTbl)
            {
                current = idxTbl.Table;
                continue;
            }

            break;
        }
        return DynValue.Nil;
    }

    private DynValue ResolveLuaHandler(BoundEntityEntry entry, ExposedMethodSpec spec)
    {
        string groupKey = spec.IsServerMethod ? "ServerMethods" : "ClientMethods";

        var fromInstanceChain = WalkPrototypeChain(entry.Instance, groupKey, spec.Name);
        if (fromInstanceChain.Type == DataType.Function) return fromInstanceChain;

        var instGroup = LuaField(entry.Instance, groupKey);
        if (instGroup.Type == DataType.Table)
        {
            var fn = LuaField(instGroup.Table, spec.Name);
            if (fn.Type == DataType.Function) return fn;
        }

        var directInst = LuaField(entry.Instance, spec.Name);
        if (directInst.Type == DataType.Function) return directInst;

        var fromClassChain = WalkPrototypeChain(entry.Schema.ClassTable, groupKey, spec.Name);
        if (fromClassChain.Type == DataType.Function) return fromClassChain;

        var clsGroup = LuaField(entry.Schema.ClassTable, groupKey);
        if (clsGroup.Type == DataType.Table)
        {
            var fn = LuaField(clsGroup.Table, spec.Name);
            if (fn.Type == DataType.Function) return fn;
        }

        return LuaField(entry.Schema.ClassTable, spec.Name);
    }

    private void SetProperty(string entityId, string key, DynValue value)
    {
        if (!_transport.IsServer)
            throw new ScriptRuntimeException("Authority violation: clients cannot mutate ServerProperties.");
        if (!_boundEntities.TryGetValue(entityId, out var entry))
            return;
        if (!entry.Schema.ServerProperties.TryGetValue(key, out var fieldType))
            throw new ScriptRuntimeException($"Unknown ServerProperty '{key}' on '{entry.Schema.ClassName}'.");

        entry.Properties[key] = value;
        entry.Instance[key] = value;

        byte[] pkt = EncodePropertyPacket(entityId, key, fieldType, value);
        _transport.Send(_transport.EverybodyPeerId, RpcChannelName, PropertySyncEvent, pkt, NetDelivery.ReliableOrdered);
    }

    private DynValue GetProperty(string entityId, string key)
    {
        if (!_boundEntities.TryGetValue(entityId, out var entry))
            return DynValue.Nil;
        return entry.Properties.TryGetValue(key, out var val) ? val : DynValue.Nil;
    }

    private void SyncProperties(string entityId, DynValue targetPeerArg)
    {
        if (!_transport.IsServer)
            throw new ScriptRuntimeException("Authority violation: clients cannot sync ServerProperties.");
        if (!_boundEntities.TryGetValue(entityId, out var entry))
            return;

        long targetPeer = targetPeerArg.Type == DataType.Number && double.IsFinite(targetPeerArg.Number)
            ? (long)targetPeerArg.Number
            : _transport.EverybodyPeerId;

        foreach (var kv in entry.Schema.ServerProperties)
        {
            var val = entry.Properties.TryGetValue(kv.Key, out var stored) ? stored : DefaultForFieldType(kv.Value);
            byte[] pkt = EncodePropertyPacket(entityId, kv.Key, kv.Value, val);
            _transport.Send(targetPeer, RpcChannelName, PropertySyncEvent, pkt, NetDelivery.ReliableOrdered);
        }
    }

    private void HandleIncomingPropertySync(long senderPeerId, byte[] packet)
    {
        if (_transport.IsServer || senderPeerId != _transport.ServerPeerId)
            return;

        DecodePropertyPacket(packet, out string entityId, out string key, out var fieldType, out var rawPayload);
        if (!_boundEntities.TryGetValue(entityId, out var entry))
        {
            if (!_pendingPropertyUpdates.TryGetValue(entityId, out var props))
            {
                if (_pendingPropertyUpdates.Count >= MaxBufferedEntities)
                    return;
                props = new Dictionary<string, (NetFieldType FieldType, byte[] RawPayload)>(StringComparer.Ordinal);
                _pendingPropertyUpdates[entityId] = props;
            }
            if (props.Count < MaxBufferedPropertiesPerEntity || props.ContainsKey(key))
                props[key] = (fieldType, rawPayload);
            return;
        }
        if (!entry.Schema.ServerProperties.TryGetValue(key, out var expectedType) || expectedType != fieldType)
            return;

        DynValue decoded = DecodeSingleTypedValue(entry.Instance.OwnerScript, fieldType, rawPayload);
        entry.Properties[key] = decoded;
        entry.Instance[key] = decoded;

        try
        {
            var cb = LuaField(entry.Instance, "OnPropertyChanged");
            if (cb.Type != DataType.Function)
                cb = LuaField(entry.Schema.ClassTable, "OnPropertyChanged");
            if (cb.Type == DataType.Function)
                cb.Function.Call(DynValue.NewTable(entry.Instance), DynValue.NewString(key), decoded);
        }
        catch (Exception ex)
        {
            _logError($"OnPropertyChanged error for '{entityId}.{key}': {ex.Message}");
        }
    }

    private DynValue CreateLuaChannel(Script script, string name, string owner)
    {
        var ch = _channelScope.Channel(name, owner);
        var tbl = new Table(script);
        tbl["On"] = new Func<string, Closure, int>((eventName, handler) =>
            ch.OnJson(eventName, (msg, json) => handler.Call(msg.SenderPeerId, json)));
        tbl["Handle"] = new Func<string, Closure, int>((eventName, handler) =>
            ch.HandleJson(eventName, (msg, json) =>
            {
                var res = handler.Call(msg.SenderPeerId, json);
                return res.Type == DataType.String ? res.String : res.ToPrintString();
            }));
        tbl["Emit"] = new Action<long, string, string>((peerId, eventName, json) => ch.EmitJson(peerId, eventName, json));
        tbl["Request"] = new Action<long, string, string, Closure, DynValue>((peerId, eventName, json, cb, timeoutMs) =>
        {
            int timeout = timeoutMs.Type == DataType.Number ? (int)timeoutMs.Number : 30_000;
            ch.RequestJson(peerId, eventName, json, (err, data) => cb.Call(err, data), timeout);
        });
        tbl["Off"] = new Action<int>(id => ch.Off(id));
        return DynValue.NewTable(tbl);
    }

    private string ResolveSchemaName(Table spec, Table clsTable)
    {
        var explicitName = spec.Get("Name");
        if (explicitName.Type == DataType.String && !string.IsNullOrWhiteSpace(explicitName.String))
            return explicitName.String.Trim();

        var ownMembers = clsTable.MetaTable?.Get("__members");
        foreach (string candidate in new[] { "ClassName", "__name", "PrefabId", "id" })
        {
            var raw = clsTable.Get(candidate);
            if (raw.Type == DataType.String && !string.IsNullOrWhiteSpace(raw.String))
                return raw.String.Trim();
            if (ownMembers is { Type: DataType.Table })
            {
                var member = ownMembers.Table.Get(candidate);
                if (member.Type == DataType.String && !string.IsNullOrWhiteSpace(member.String))
                    return member.String.Trim();
            }
        }

        var baseClassType = clsTable.MetaTable?.Get("__type");
        if (baseClassType is { Type: DataType.String } && !string.IsNullOrWhiteSpace(baseClassType.String))
            return baseClassType.String.Trim();

        string generated;
        do { generated = $"NetClass_{++_autoSchemaSeq}"; }
        while (_schemasByName.ContainsKey(generated));
        return generated;
    }

    private ExposedClassSchema ResolveSchema(Table instance, DynValue classOrName)
    {
        if (classOrName.Type == DataType.Table && _schemasByTable.TryGetValue(classOrName.Table, out var byTbl))
            return byTbl;
        if (classOrName.Type == DataType.String && !string.IsNullOrWhiteSpace(classOrName.String)
            && _schemasByName.TryGetValue(classOrName.String.Trim(), out var byName))
            return byName;
        if (_schemasByTable.TryGetValue(instance, out var direct))
            return direct;
        var clsName = instance.Get("__netClassName");
        if (clsName.Type == DataType.String && _schemasByName.TryGetValue(clsName.String, out var fromProp))
            return fromProp;
        var meta = instance.MetaTable;
        var indexVal = meta?.Get("__index");
        if (indexVal is { Type: DataType.Table } && _schemasByTable.TryGetValue(indexVal.Table, out var fromMeta))
            return fromMeta;
        throw new ScriptRuntimeException("Net.BindEntity could not find an exposed Net.Expose schema for this instance.");
    }

    private static void ParseMethodGroup(DynValue groupVal, bool isServerMethod, Dictionary<string, ExposedMethodSpec> dest)
    {
        if (groupVal.Type != DataType.Table || groupVal.Table is null)
            return;

        foreach (var pair in groupVal.Table.Pairs)
        {
            if (pair.Key.Type != DataType.String || string.IsNullOrWhiteSpace(pair.Key.String) || pair.Value.Type != DataType.Table)
                continue;

            string methodName = pair.Key.String.Trim();
            var arr = pair.Value.Table;
            int len = arr.Length;
            if (len < 2)
                throw new ScriptRuntimeException($"RPC spec '{methodName}' must specify {{ delivery, attachTiming, ...argTypes }}.");

            var delivery = ParseDelivery(arr.Get(1));
            var attach = ParseAttachTiming(arr.Get(2));
            var argTypes = new NetFieldType[Math.Max(0, len - 2)];
            for (int i = 3; i <= len; i++)
                argTypes[i - 3] = ParseFieldType(arr.Get(i));

            dest[methodName] = new ExposedMethodSpec(methodName, isServerMethod, delivery, attach, argTypes);
        }
    }

    private static void ParsePropertyGroup(DynValue groupVal, Dictionary<string, NetFieldType> dest)
    {
        if (groupVal.Type != DataType.Table || groupVal.Table is null)
            return;

        foreach (var pair in groupVal.Table.Pairs)
        {
            if (pair.Key.Type == DataType.String && !string.IsNullOrWhiteSpace(pair.Key.String))
                dest[pair.Key.String.Trim()] = ParseFieldType(pair.Value);
        }
    }

    private static NetDelivery ParseDelivery(DynValue v)
    {
        if (v.Type == DataType.Number) return (NetDelivery)(int)v.Number;
        if (v.Type == DataType.String && Enum.TryParse<NetDelivery>(v.String.Replace("_", "", StringComparison.Ordinal), ignoreCase: true, out var parsed))
            return parsed;
        return NetDelivery.ReliableOrdered;
    }

    private static NetAttachTiming ParseAttachTiming(DynValue v)
    {
        if (v.Type == DataType.Number) return (NetAttachTiming)(int)v.Number;
        if (v.Type == DataType.String && Enum.TryParse<NetAttachTiming>(v.String.Replace("_", "", StringComparison.Ordinal), ignoreCase: true, out var parsed))
            return parsed;
        return NetAttachTiming.PostAttach;
    }

    private static NetFieldType ParseFieldType(DynValue v)
    {
        if (v.Type == DataType.Number) return (NetFieldType)(int)v.Number;
        if (v.Type == DataType.String && Enum.TryParse<NetFieldType>(v.String.Replace("_", "", StringComparison.Ordinal), ignoreCase: true, out var parsed))
            return parsed;
        throw new ScriptRuntimeException($"Unsupported Net.Expose field type '{v.ToPrintString()}'.");
    }

    private static DynValue DefaultForFieldType(NetFieldType t) => t switch
    {
        NetFieldType.Bool => DynValue.False,
        NetFieldType.Int or NetFieldType.Float => DynValue.NewNumber(0),
        NetFieldType.String or NetFieldType.EntityId => DynValue.NewString(string.Empty),
        _ => DynValue.Nil,
    };

    private static byte[] EncodeTypedArgs(NetFieldType[] types, CallbackArguments args, int offset)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        for (int i = 0; i < types.Length; i++)
            WriteTypedValue(bw, types[i], args[offset + i]);
        bw.Flush();
        return ms.ToArray();
    }

    private static DynValue[] DecodeTypedArgs(Script script, NetFieldType[] types, byte[] payload)
    {
        using var ms = new MemoryStream(payload, writable: false);
        using var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
        var result = new DynValue[types.Length];
        for (int i = 0; i < types.Length; i++)
            result[i] = ReadTypedValue(script, br, types[i]);
        return result;
    }

    private static void WriteTypedValue(BinaryWriter bw, NetFieldType type, DynValue val)
    {
        switch (type)
        {
            case NetFieldType.Bool:
                bw.Write(val.CastToBool());
                break;
            case NetFieldType.Int:
                bw.Write(val.Type == DataType.Number && double.IsFinite(val.Number) ? (int)Math.Round(val.Number) : 0);
                break;
            case NetFieldType.Float:
                float f = val.Type == DataType.Number && double.IsFinite(val.Number) ? (float)val.Number : 0f;
                bw.Write(f);
                break;
            case NetFieldType.String:
            case NetFieldType.EntityId:
                string s = val.IsNil() ? string.Empty : (val.Type == DataType.String ? val.String : val.ToPrintString());
                byte[] utf8 = Encoding.UTF8.GetBytes(s);
                bw.Write(utf8.Length);
                bw.Write(utf8);
                break;
            case NetFieldType.Vec3:
                float vx = 0f, vy = 0f, vz = 0f;
                if (val.Type == DataType.Table && val.Table is Table vt)
                {
                    vx = (float)ReadVecComponent(vt, "x", 1);
                    vy = (float)ReadVecComponent(vt, "y", 2);
                    vz = (float)ReadVecComponent(vt, "z", 3);
                }
                bw.Write(vx); bw.Write(vy); bw.Write(vz);
                break;
            case NetFieldType.Json:
                string json = JsonSerializer.Serialize(DynValueToClr(val));
                byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
                bw.Write(jsonBytes.Length);
                bw.Write(jsonBytes);
                break;
        }
    }

    private static DynValue ReadTypedValue(Script script, BinaryReader br, NetFieldType type)
    {
        switch (type)
        {
            case NetFieldType.Bool:
                return DynValue.NewBoolean(br.ReadBoolean());
            case NetFieldType.Int:
                return DynValue.NewNumber(br.ReadInt32());
            case NetFieldType.Float:
                return DynValue.NewNumber(br.ReadSingle());
            case NetFieldType.String:
            case NetFieldType.EntityId:
                int strLen = br.ReadInt32();
                if (strLen < 0 || strLen > NetEnvelopeCodec.MaxPayloadBytes)
                    throw new InvalidDataException("Invalid RPC string length.");
                return DynValue.NewString(Encoding.UTF8.GetString(br.ReadBytes(strLen)));
            case NetFieldType.Vec3:
                float x = br.ReadSingle(), y = br.ReadSingle(), z = br.ReadSingle();
                var t = new Table(script) { ["x"] = x, ["y"] = y, ["z"] = z, [1] = x, [2] = y, [3] = z };
                return DynValue.NewTable(t);
            case NetFieldType.Json:
                int jLen = br.ReadInt32();
                if (jLen < 0 || jLen > NetEnvelopeCodec.MaxPayloadBytes)
                    throw new InvalidDataException("Invalid RPC json length.");
                string json = Encoding.UTF8.GetString(br.ReadBytes(jLen));
                using (var doc = JsonDocument.Parse(json))
                    return JsonElementToDynValue(script, doc.RootElement);
            default:
                return DynValue.Nil;
        }
    }

    private static double ReadVecComponent(Table t, string namedKey, int index)
    {
        var v = t.Get(namedKey);
        if (v.Type != DataType.Number)
            v = t.Get(index);
        return v.Type == DataType.Number && double.IsFinite(v.Number) ? v.Number : 0.0;
    }

    private static object? DynValueToClr(DynValue val, HashSet<Table>? activePath = null, int depth = 0) => val.Type switch
    {
        DataType.Nil or DataType.Void => null,
        DataType.Boolean => val.Boolean,
        DataType.Number => val.Number,
        DataType.String => val.String,
        DataType.Table => TableToClr(val.Table, activePath ?? [], depth),
        _ => val.ToPrintString(),
    };

    private static object TableToClr(Table table, HashSet<Table> activePath, int depth)
    {
        if (depth >= MaxLuaJsonDepth)
            throw new ScriptRuntimeException($"JSON table exceeded maximum nesting depth ({MaxLuaJsonDepth}).");
        if (!activePath.Add(table))
            throw new ScriptRuntimeException("Cannot serialize cyclic Lua table to JSON RPC argument.");

        try
        {
            int nextDepth = depth + 1;
            int n = table.Length;
            bool isArray = n > 0 && table.Keys.All(k => k.Type == DataType.Number && k.Number >= 1 && k.Number <= n && Math.Abs(k.Number - Math.Floor(k.Number)) < 1e-9);
            if (isArray)
            {
                var list = new List<object?>(n);
                for (int i = 1; i <= n; i++)
                    list.Add(DynValueToClr(table.Get(i), activePath, nextDepth));
                return list;
            }
            var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var pair in table.Pairs)
            {
                if (pair.Key.Type == DataType.String)
                    dict[pair.Key.String] = DynValueToClr(pair.Value, activePath, nextDepth);
            }
            return dict;
        }
        finally
        {
            activePath.Remove(table);
        }
    }

    private static DynValue JsonElementToDynValue(Script script, JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => DynValue.Nil,
        JsonValueKind.True => DynValue.True,
        JsonValueKind.False => DynValue.False,
        JsonValueKind.Number => DynValue.NewNumber(el.GetDouble()),
        JsonValueKind.String => DynValue.NewString(el.GetString() ?? string.Empty),
        JsonValueKind.Array => ArrayToTable(script, el),
        JsonValueKind.Object => ObjectToTable(script, el),
        _ => DynValue.Nil,
    };

    private static DynValue ArrayToTable(Script script, JsonElement el)
    {
        var tbl = new Table(script);
        int i = 1;
        foreach (var item in el.EnumerateArray())
            tbl[i++] = JsonElementToDynValue(script, item);
        return DynValue.NewTable(tbl);
    }

    private static DynValue ObjectToTable(Script script, JsonElement el)
    {
        var tbl = new Table(script);
        foreach (var prop in el.EnumerateObject())
            tbl[prop.Name] = JsonElementToDynValue(script, prop.Value);
        return DynValue.NewTable(tbl);
    }

    private static byte[] EncodeRpcPacket(string entityId, string methodName, byte[] argsPayload)
    {
        byte[] eBytes = Encoding.UTF8.GetBytes(entityId);
        byte[] mBytes = Encoding.UTF8.GetBytes(methodName);
        byte[] buf = new byte[4 + eBytes.Length + mBytes.Length + argsPayload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(0, 2), (ushort)eBytes.Length);
        eBytes.CopyTo(buf, 2);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2 + eBytes.Length, 2), (ushort)mBytes.Length);
        mBytes.CopyTo(buf, 4 + eBytes.Length);
        argsPayload.CopyTo(buf, 4 + eBytes.Length + mBytes.Length);
        return buf;
    }

    private static void DecodeRpcPacket(byte[] packet, out string entityId, out string methodName, out byte[] argsPayload)
    {
        if (packet.Length < 4)
            throw new InvalidDataException("Truncated RPC packet.");
        int eLen = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(0, 2));
        if (2 + eLen + 2 > packet.Length)
            throw new InvalidDataException("Truncated RPC entityId.");
        entityId = Encoding.UTF8.GetString(packet, 2, eLen);
        int mLen = BinaryPrimitives.ReadUInt16BigEndian(packet.AsSpan(2 + eLen, 2));
        int hdr = 4 + eLen + mLen;
        if (hdr > packet.Length)
            throw new InvalidDataException("Truncated RPC method name.");
        methodName = Encoding.UTF8.GetString(packet, 4 + eLen, mLen);
        argsPayload = packet.AsSpan(hdr).ToArray();
    }

    private static byte[] EncodePropertyPacket(string entityId, string key, NetFieldType fieldType, DynValue value)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(entityId);
        bw.Write(key);
        bw.Write((byte)fieldType);
        WriteTypedValue(bw, fieldType, value);
        bw.Flush();
        return ms.ToArray();
    }

    private static void DecodePropertyPacket(byte[] packet, out string entityId, out string key, out NetFieldType fieldType, out byte[] rawVal)
    {
        using var ms = new MemoryStream(packet, writable: false);
        using var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
        entityId = br.ReadString();
        key = br.ReadString();
        fieldType = (NetFieldType)br.ReadByte();
        int remaining = (int)(ms.Length - ms.Position);
        rawVal = br.ReadBytes(remaining);
    }

    private static DynValue DecodeSingleTypedValue(Script script, NetFieldType fieldType, byte[] rawVal)
    {
        using var ms = new MemoryStream(rawVal, writable: false);
        using var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
        return ReadTypedValue(script, br, fieldType);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var sub in _transportSubs)
            sub.Dispose();
        _transportSubs.Clear();
        _boundEntities.Clear();
        _postAttachQueue.Clear();
        _pendingPropertyUpdates.Clear();
        _totalBufferedRpcs = 0;
        _schemasByName.Clear();
        _schemasByTable.Clear();
        _syncScope.Dispose();
        _syncStream.Dispose();
        _channelScope.Dispose();
        _channelBus.Dispose();
        foreach (var lease in _luaSideLeases) lease.Dispose();
        _luaSideLeases.Clear();
        _luaIndexers.Clear();
    }
}
