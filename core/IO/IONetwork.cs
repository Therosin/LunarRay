/**
 * Copyright (C) 2026 Theros <https://github.com/therosin>
 *
 * This file is part of LunarRay.
 *
 * LunarRay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * LunarRay is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with LunarRay.  If not, see <https://www.gnu.org/licenses/>.
 */

using System.Numerics;
using LunarRay.Core.Access;
using LunarRay.Core.Entities;
using LunarRay.Core.World.Content;
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Core.IO;

public sealed class IOWire
{
    public string WireId { get; }
    public string SourceEntityId { get; }
    public string SourcePort { get; }
    public string TargetEntityId { get; }
    public string TargetPort { get; }
    public IOValue LastValue { get; internal set; }
    public long SignalRevision { get; internal set; }

    internal IOWire(
        string wireId,
        string sourceEntityId,
        string sourcePort,
        string targetEntityId,
        string targetPort,
        IOValue initialValue)
    {
        WireId = wireId;
        SourceEntityId = sourceEntityId;
        SourcePort = sourcePort;
        TargetEntityId = targetEntityId;
        TargetPort = targetPort;
        LastValue = initialValue;
    }
}

public sealed record IONetworkComponentResult(
    IReadOnlyList<string> EntityIds,
    IReadOnlyList<IOWire> Wires);

public enum IOMessageScope
{
    /// <summary>Deliver to subscribed entities in the sender's wired IO connected component.</summary>
    Network = 0,
    /// <summary>Deliver to subscribed entities within a world-space radius (e.g. wireless/radio relay).</summary>
    Radius = 1,
    /// <summary>Deliver to all subscribed entities globally.</summary>
    Global = 2,
}

public sealed record IOMessage(
    string Channel,
    IOValue Payload,
    string SenderEntityId,
    IOMessageScope Scope,
    float Range,
    bool IncludeSelf,
    long SentOnTick);

/// <summary>
/// Game-agnostic directed IO signal graph with deterministic two-phase fixed-tick propagation.
/// Phase 1 (Commit): promotes staged outputs and recomputes affected destination input buffers.
/// Phase 2 (Evaluate): notifies affected entities reading committed inputs; any new outputs stage for the NEXT tick.
/// Guarantees zero stack overflows on feedback loops (NOT-gate clocks, SR latches) and iteration-order independence.
/// </summary>
public sealed class IONetworkManager : IDisposable
{
    public const int MaxCatchUpTicksPerFrame = 4;
    private const int MaxStagedMessagesPerTick = 512;

    private readonly EntityManager _entityManager;
    private readonly AccessManager _accessManager;
    private readonly LuaState? _lua;

    private readonly Dictionary<string, IOWire> _wiresById = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<IOWire>> _outgoingByEntity = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<IOWire>> _incomingByEntity = new(StringComparer.OrdinalIgnoreCase);

    private readonly HashSet<(string EntityId, string PortName)> _stagedOutputKeys = new(PortKeyComparer.Instance);
    private readonly HashSet<(string EntityId, string PortName)> _dirtyInputKeys = new(PortKeyComparer.Instance);

    // Channel-based pub/sub messaging (staged & delivered on logic tick boundary for loop safety)
    private readonly Dictionary<string, HashSet<string>> _subscribersByChannel = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> _channelsByEntity = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _silencedChannels = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<IOMessage> _stagedMessages = [];

    private long _nextWireNumber;
    private float _tickAccumulator;
    private float _logicTickHz = 20f;
    private bool _disposed;

    public long TickCount { get; private set; }
    public int WireCount => _wiresById.Count;
    public float LogicTickHz
    {
        get => _logicTickHz;
        set => _logicTickHz = Math.Clamp(value, 1f, 240f);
    }

    public EntityManager Entities => _entityManager;

    /// <summary>
    /// Fired during Phase 2 (Evaluate) for every entity input port whose committed value changed.
    /// Allows both native C# devices and Branch 3 restricted Lua sandboxes to subscribe cleanly.
    /// </summary>
    public event Action<EntityNode, string, IOValue, IOValue>? OnInputChanged;

    /// <summary>
    /// Fired during Phase 2 (Evaluate) for every entity receiving a channel pub/sub message.
    /// Allows both native C# devices and Branch 3 restricted Lua sandboxes to receive structured payloads.
    /// </summary>
    public event Action<EntityNode, IOMessage>? OnMessageReceived;

    public IONetworkManager(
        EntityManager entityManager,
        AccessManager accessManager,
        LuaState? lua = null,
        float logicTickHz = 20f)
    {
        _entityManager = entityManager ?? throw new ArgumentNullException(nameof(entityManager));
        _accessManager = accessManager ?? throw new ArgumentNullException(nameof(accessManager));
        _lua = lua;
        LogicTickHz = logicTickHz;

        _entityManager.OnEntitySpawned += HandleEntitySpawned;
        _entityManager.OnEntityDestroying += HandleEntityDestroying;

        // Hydrate any already-spawned entities that have IO definitions
        foreach (var existing in _entityManager.GetAll())
        {
            existing.IONetwork = this;
            if (_entityManager.ContentRegistry.TryGetPrefab(existing.PrefabId, out var prefab) && prefab.Io is not null)
                HydratePrefabPorts(existing, prefab.Io);
        }
    }

    public EntityIOComponent EnsureIO(EntityNode entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        entity.IONetwork = this;
        return entity.IO ??= new EntityIOComponent();
    }

    public void AddPort(EntityNode entity, IOPortDefinition port)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(port);
        var io = EnsureIO(entity);
        io.AddPort(port);
    }

    public bool RemovePort(EntityNode entity, IOPortDirection direction, string portName)
    {
        if (entity is null || entity.IO is null || string.IsNullOrWhiteSpace(portName))
            return false;

        string key = portName.Trim();
        var toRemove = new List<string>();
        if (direction == IOPortDirection.Output && _outgoingByEntity.TryGetValue(entity.EntityId, out var outWires))
        {
            for (int i = 0; i < outWires.Count; i++)
            {
                if (string.Equals(outWires[i].SourcePort, key, StringComparison.OrdinalIgnoreCase))
                    toRemove.Add(outWires[i].WireId);
            }
        }
        else if (direction == IOPortDirection.Input && _incomingByEntity.TryGetValue(entity.EntityId, out var inWires))
        {
            for (int i = 0; i < inWires.Count; i++)
            {
                if (string.Equals(inWires[i].TargetPort, key, StringComparison.OrdinalIgnoreCase))
                    toRemove.Add(inWires[i].WireId);
            }
        }

        for (int i = 0; i < toRemove.Count; i++)
            DisconnectById(toRemove[i]);

        return entity.IO.RemovePort(direction, key);
    }

    public bool TryConnect(
        string sourceEntityId,
        string sourcePort,
        string targetEntityId,
        string targetPort,
        out string? wireId,
        out string? error,
        string? actorId = null)
    {
        wireId = null;
        error = null;

        if (!_entityManager.TryGet(sourceEntityId, out var src) || !src.IsAlive)
        {
            error = $"Source entity '{sourceEntityId}' was not found.";
            return false;
        }
        if (!_entityManager.TryGet(targetEntityId, out var dst) || !dst.IsAlive)
        {
            error = $"Target entity '{targetEntityId}' was not found.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(actorId))
        {
            if (!_accessManager.Can(actorId, src, ActorPermission.Configure))
            {
                error = $"Permission denied (configure) on source entity '{src.EntityId}'.";
                return false;
            }
            if (!_accessManager.Can(actorId, dst, ActorPermission.Configure))
            {
                error = $"Permission denied (configure) on target entity '{dst.EntityId}'.";
                return false;
            }
        }

        if (src.IO is null || !src.IO.TryGetOutputPort(sourcePort, out var srcPortDef))
        {
            error = $"Source entity '{src.EntityId}' does not have output port '{sourcePort}'.";
            return false;
        }
        if (dst.IO is null || !dst.IO.TryGetInputPort(targetPort, out var dstPortDef))
        {
            error = $"Target entity '{dst.EntityId}' does not have input port '{targetPort}'.";
            return false;
        }

        if (!IOValue.ArePortTypesCompatible(srcPortDef.Type, dstPortDef.Type))
        {
            error = $"Incompatible port types: {IOPortUtility.ToTypeName(srcPortDef.Type)} -> {IOPortUtility.ToTypeName(dstPortDef.Type)}.";
            return false;
        }

        // Duplicate identical wire check (idempotent)
        if (_outgoingByEntity.TryGetValue(src.EntityId, out var existingOut))
        {
            for (int i = 0; i < existingOut.Count; i++)
            {
                var w = existingOut[i];
                if (string.Equals(w.SourcePort, srcPortDef.Name, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(w.TargetEntityId, dst.EntityId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(w.TargetPort, dstPortDef.Name, StringComparison.OrdinalIgnoreCase))
                {
                    wireId = w.WireId;
                    return true;
                }
            }
        }

        // Single-mode input replaces any existing incoming wire on that port
        if (dstPortDef.Mode == IOInputMode.Single && _incomingByEntity.TryGetValue(dst.EntityId, out var existingIn))
        {
            var replacedIds = existingIn
                .Where(w => string.Equals(w.TargetPort, dstPortDef.Name, StringComparison.OrdinalIgnoreCase))
                .Select(static w => w.WireId)
                .ToArray();
            for (int i = 0; i < replacedIds.Length; i++)
                RemoveWireInternal(replacedIds[i]);
        }

        string id = $"wire_{++_nextWireNumber:D6}";
        var initialVal = src.IO.GetCommittedOutput(srcPortDef.Name);
        if (!initialVal.TryCoerceTo(dstPortDef.Type, out var coercedInitial))
            coercedInitial = dstPortDef.DefaultValue;

        var wire = new IOWire(id, src.EntityId, srcPortDef.Name, dst.EntityId, dstPortDef.Name, coercedInitial);
        _wiresById[id] = wire;
        GetOrCreateList(_outgoingByEntity, src.EntityId).Add(wire);
        GetOrCreateList(_incomingByEntity, dst.EntityId).Add(wire);

        // Queue target input port to receive the initial signal on the next logic tick
        _dirtyInputKeys.Add((dst.EntityId, dstPortDef.Name));

        wireId = id;
        return true;
    }

    public bool Disconnect(
        string sourceEntityId,
        string sourcePort,
        string targetEntityId,
        string targetPort,
        out string? error,
        string? actorId = null)
    {
        error = null;
        if (!_outgoingByEntity.TryGetValue(sourceEntityId, out var list))
        {
            error = "Wire not found.";
            return false;
        }

        IOWire? match = null;
        for (int i = 0; i < list.Count; i++)
        {
            var w = list[i];
            if (string.Equals(w.SourcePort, sourcePort, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(w.TargetEntityId, targetEntityId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(w.TargetPort, targetPort, StringComparison.OrdinalIgnoreCase))
            {
                match = w;
                break;
            }
        }

        if (match is null)
        {
            error = "Wire not found.";
            return false;
        }

        return DisconnectById(match.WireId, out error, actorId);
    }

    public bool DisconnectById(string wireId, string? actorId = null)
        => DisconnectById(wireId, out _, actorId);

    public bool DisconnectById(string wireId, out string? error, string? actorId = null)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(wireId) || !_wiresById.TryGetValue(wireId.Trim(), out var wire))
        {
            error = "Wire not found.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(actorId))
        {
            if (_entityManager.TryGet(wire.SourceEntityId, out var src) && src.IsAlive &&
                !_accessManager.Can(actorId, src, ActorPermission.Configure))
            {
                error = $"Permission denied (configure) on source entity '{src.EntityId}'.";
                return false;
            }
            if (_entityManager.TryGet(wire.TargetEntityId, out var dst) && dst.IsAlive &&
                !_accessManager.Can(actorId, dst, ActorPermission.Configure))
            {
                error = $"Permission denied (configure) on target entity '{dst.EntityId}'.";
                return false;
            }
        }

        RemoveWireInternal(wire.WireId);
        return true;
    }

    public void DisconnectAllForEntity(string entityId)
    {
        if (string.IsNullOrWhiteSpace(entityId))
            return;

        var wireIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_outgoingByEntity.TryGetValue(entityId, out var outList))
        {
            for (int i = 0; i < outList.Count; i++)
                wireIds.Add(outList[i].WireId);
        }
        if (_incomingByEntity.TryGetValue(entityId, out var inList))
        {
            for (int i = 0; i < inList.Count; i++)
                wireIds.Add(inList[i].WireId);
        }

        foreach (var id in wireIds)
            RemoveWireInternal(id);
    }

    public IReadOnlyList<IOWire> GetAllWires() => _wiresById.Values.ToArray();

    public IReadOnlyDictionary<string, IReadOnlyList<string>> ExportSubscriptionsByEntity()
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in _channelsByEntity)
        {
            if (kv.Value.Count > 0)
                result[kv.Key] = kv.Value.OrderBy(static c => c, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        return result;
    }

    public IReadOnlyList<string> ExportSilencedChannels()
        => _silencedChannels.OrderBy(static c => c, StringComparer.OrdinalIgnoreCase).ToArray();

    public void ClearAll()
    {
        _wiresById.Clear();
        _outgoingByEntity.Clear();
        _incomingByEntity.Clear();
        _stagedOutputKeys.Clear();
        _dirtyInputKeys.Clear();
        _subscribersByChannel.Clear();
        _channelsByEntity.Clear();
        _silencedChannels.Clear();
        _stagedMessages.Clear();
        _nextWireNumber = 0;
        TickCount = 0;
    }

    public bool RestoreCommittedOutput(string entityId, string portName, IOValue value)
    {
        if (!_entityManager.TryGet(entityId, out var entity) || entity.IO is null)
            return false;
        if (!entity.IO.TryGetOutputPort(portName, out var portDef))
            return false;
        if (!value.TryCoerceTo(portDef.Type, out var coerced))
            coerced = portDef.DefaultValue;

        entity.IO.StageOutput(portDef.Name, coerced);
        entity.IO.CommitStagedOutput(portDef.Name, out _);
        return true;
    }

    public bool RestoreWire(string wireId, string sourceEntityId, string sourcePort, string targetEntityId, string targetPort)
    {
        if (!TryConnect(sourceEntityId, sourcePort, targetEntityId, targetPort, out var createdId, out _))
            return false;

        if (!string.IsNullOrWhiteSpace(wireId) && !string.IsNullOrWhiteSpace(createdId) &&
            !string.Equals(createdId, wireId, StringComparison.OrdinalIgnoreCase) &&
            _wiresById.Remove(createdId, out var createdWire))
        {
            string targetId = wireId.Trim();
            var renamed = new IOWire(targetId, createdWire.SourceEntityId, createdWire.SourcePort,
                createdWire.TargetEntityId, createdWire.TargetPort, createdWire.LastValue);
            _wiresById[targetId] = renamed;

            if (_outgoingByEntity.TryGetValue(createdWire.SourceEntityId, out var outList))
            {
                int idx = outList.IndexOf(createdWire);
                if (idx >= 0) outList[idx] = renamed;
            }
            if (_incomingByEntity.TryGetValue(createdWire.TargetEntityId, out var inList))
            {
                int idx = inList.IndexOf(createdWire);
                if (idx >= 0) inList[idx] = renamed;
            }

            if (targetId.StartsWith("wire_", StringComparison.OrdinalIgnoreCase) &&
                long.TryParse(targetId.AsSpan(5), out long parsedNum) && parsedNum > _nextWireNumber)
            {
                _nextWireNumber = parsedNum;
            }
        }

        return true;
    }

    public IReadOnlyList<IOWire> GetOutgoingWires(string entityId, string? portName = null)
    {
        if (!_outgoingByEntity.TryGetValue(entityId, out var list) || list.Count == 0)
            return [];
        if (string.IsNullOrWhiteSpace(portName))
            return list.ToArray();
        return list.Where(w => string.Equals(w.SourcePort, portName.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    public IReadOnlyList<IOWire> GetIncomingWires(string entityId, string? portName = null)
    {
        if (!_incomingByEntity.TryGetValue(entityId, out var list) || list.Count == 0)
            return [];
        if (string.IsNullOrWhiteSpace(portName))
            return list.ToArray();
        return list.Where(w => string.Equals(w.TargetPort, portName.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    public bool SetOutput(string entityId, string portName, IOValue value)
    {
        if (!_entityManager.TryGet(entityId, out var entity) || !entity.IsAlive || entity.IO is null)
            return false;

        if (!entity.IO.TryGetOutputPort(portName, out var portDef))
            return false;

        if (!value.TryCoerceTo(portDef.Type, out var coerced))
            return false;

        entity.IO.StageOutput(portDef.Name, coerced);
        _stagedOutputKeys.Add((entity.EntityId, portDef.Name));
        return true;
    }

    public IOValue GetOutput(string entityId, string portName)
    {
        if (!_entityManager.TryGet(entityId, out var entity) || entity.IO is null)
            return IOValue.Nil;
        return entity.IO.GetLatestOutput(portName);
    }

    public IOValue GetInput(string entityId, string portName)
    {
        if (!_entityManager.TryGet(entityId, out var entity) || entity.IO is null)
            return IOValue.Nil;
        return entity.IO.GetCommittedInput(portName);
    }

    public IReadOnlyList<IOValue> GetInputValues(string entityId, string portName)
    {
        if (!_entityManager.TryGet(entityId, out var entity) || entity.IO is null)
            return [];
        return entity.IO.GetCommittedInputValues(portName);
    }

    // --- Channel-Based Pub/Sub Messaging (Two-Phase Tick-Staged) ---

    public bool Subscribe(string entityId, string channel)
    {
        if (string.IsNullOrWhiteSpace(channel) || !_entityManager.TryGet(entityId, out var entity) || !entity.IsAlive)
            return false;

        string ch = channel.Trim();
        if (!_subscribersByChannel.TryGetValue(ch, out var subs))
        {
            subs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _subscribersByChannel[ch] = subs;
        }
        subs.Add(entity.EntityId);

        if (!_channelsByEntity.TryGetValue(entity.EntityId, out var chSet))
        {
            chSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _channelsByEntity[entity.EntityId] = chSet;
        }
        return chSet.Add(ch);
    }

    public bool Unsubscribe(string entityId, string channel)
    {
        if (string.IsNullOrWhiteSpace(entityId) || string.IsNullOrWhiteSpace(channel))
            return false;

        string ch = channel.Trim();
        bool removed = false;
        if (_subscribersByChannel.TryGetValue(ch, out var subs))
        {
            removed = subs.Remove(entityId.Trim());
            if (subs.Count == 0)
                _subscribersByChannel.Remove(ch);
        }

        if (_channelsByEntity.TryGetValue(entityId.Trim(), out var chSet))
        {
            chSet.Remove(ch);
            if (chSet.Count == 0)
                _channelsByEntity.Remove(entityId.Trim());
        }

        return removed;
    }

    public void UnsubscribeAll(string entityId)
    {
        if (string.IsNullOrWhiteSpace(entityId) || !_channelsByEntity.Remove(entityId.Trim(), out var chSet))
            return;

        foreach (var ch in chSet)
        {
            if (_subscribersByChannel.TryGetValue(ch, out var subs))
            {
                subs.Remove(entityId.Trim());
                if (subs.Count == 0)
                    _subscribersByChannel.Remove(ch);
            }
        }
    }

    public IReadOnlyList<string> GetSubscriptions(string entityId)
    {
        if (string.IsNullOrWhiteSpace(entityId) || !_channelsByEntity.TryGetValue(entityId.Trim(), out var chSet))
            return [];
        return chSet.OrderBy(static c => c, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public void SilenceChannel(string channel)
    {
        if (!string.IsNullOrWhiteSpace(channel))
            _silencedChannels.Add(channel.Trim());
    }

    public void UnsilenceChannel(string channel)
    {
        if (!string.IsNullOrWhiteSpace(channel))
            _silencedChannels.Remove(channel.Trim());
    }

    public bool IsChannelSilenced(string channel)
        => !string.IsNullOrWhiteSpace(channel) && _silencedChannels.Contains(channel.Trim());

    /// <summary>
    /// Stages a generic serializable payload message on a named channel for delivery on the next logic tick.
    /// Default scope is IOMessageScope.Network (wired connected component), keeping separate wired networks isolated.
    /// </summary>
    public bool Publish(
        string senderEntityId,
        string channel,
        IOValue payload,
        IOMessageScope scope = IOMessageScope.Network,
        float range = 0f,
        bool includeSelf = false)
    {
        if (string.IsNullOrWhiteSpace(channel) || !_entityManager.TryGet(senderEntityId, out var sender) || !sender.IsAlive)
            return false;

        string ch = channel.Trim();
        if (_silencedChannels.Contains(ch))
            return false;

        if (_stagedMessages.Count >= MaxStagedMessagesPerTick)
            return false;

        _stagedMessages.Add(new IOMessage(
            Channel: ch,
            Payload: payload ?? IOValue.Nil,
            SenderEntityId: sender.EntityId,
            Scope: scope,
            Range: MathF.Max(0f, range),
            IncludeSelf: includeSelf,
            SentOnTick: TickCount));
        return true;
    }

    internal static (IOMessageScope Scope, float Range, bool IncludeSelf) ParsePublishOptions(DynValue? opts)
    {
        var scope = IOMessageScope.Network;
        float range = 0f;
        bool includeSelf = false;

        if (opts is not null && opts.Type == DataType.Table && opts.Table is not null)
        {
            var t = opts.Table;
            var sv = t.Get("scope");
            if (sv.Type == DataType.String)
            {
                scope = sv.String.Trim().ToLowerInvariant() switch
                {
                    "global" or "world" => IOMessageScope.Global,
                    "radius" or "range" or "wireless" or "radio" => IOMessageScope.Radius,
                    _ => IOMessageScope.Network,
                };
            }
            var rv = t.Get("range");
            if (rv.Type == DataType.Number)
                range = (float)rv.Number;
            else
            {
                var radv = t.Get("radius");
                if (radv.Type == DataType.Number)
                    range = (float)radv.Number;
            }
            var incv = t.Get("includeSelf");
            if (!incv.IsNil())
                includeSelf = incv.CastToBool();
        }
        else if (opts is not null && opts.Type == DataType.String)
        {
            scope = opts.String.Trim().ToLowerInvariant() switch
            {
                "global" or "world" => IOMessageScope.Global,
                "radius" or "range" or "wireless" or "radio" => IOMessageScope.Radius,
                _ => IOMessageScope.Network,
            };
        }

        return (scope, range, includeSelf);
    }

    /// <summary>
    /// Fixed-rate accumulator stepping deterministic logic ticks at LogicTickHz.
    /// </summary>
    public int Advance(float dt) => Advance(dt, MaxCatchUpTicksPerFrame);

    /// <summary>
    /// Fixed-rate accumulator stepping deterministic logic ticks at LogicTickHz up to <paramref name="maxCatchUpTicks"/> steps.
    /// </summary>
    public int Advance(float dt, int maxCatchUpTicks)
    {
        if (dt <= 0f)
            return 0;

        int cap = Math.Max(1, maxCatchUpTicks);
        float stepInterval = 1f / _logicTickHz;
        _tickAccumulator += dt;

        int steps = 0;
        while (_tickAccumulator >= stepInterval && steps < cap)
        {
            _tickAccumulator -= stepInterval;
            StepTick();
            steps++;
        }

        // Prevent unbounded catch-up lag after pause/debugger break
        if (_tickAccumulator > stepInterval * cap)
            _tickAccumulator = 0f;

        return steps;
    }

    /// <summary>
    /// Executes one deterministic two-phase logic tick:
    /// Phase 1 (Commit): promotes all staged outputs and recomputes committed destination input buffers.
    /// Phase 2 (Evaluate): notifies affected entities in deterministic order; new outputs stage for the next tick.
    /// </summary>
    public int StepTick()
    {
        TickCount++;

        if (_stagedOutputKeys.Count == 0 && _dirtyInputKeys.Count == 0 && _stagedMessages.Count == 0)
            return 0;

        // Snapshot staged messages before Phase 2 so any replies published by handlers queue cleanly for the NEXT tick
        IOMessage[]? pendingMessages = null;
        if (_stagedMessages.Count > 0)
        {
            pendingMessages = _stagedMessages.ToArray();
            _stagedMessages.Clear();
        }

        // --- Phase 1: Commit staged outputs & collect affected destination input ports ---
        var affectedInputs = new HashSet<(string EntityId, string PortName)>(_dirtyInputKeys, PortKeyComparer.Instance);
        _dirtyInputKeys.Clear();

        if (_stagedOutputKeys.Count > 0)
        {
            var stagedSnapshot = _stagedOutputKeys.ToArray();
            _stagedOutputKeys.Clear();

            for (int i = 0; i < stagedSnapshot.Length; i++)
            {
                var (srcId, srcPort) = stagedSnapshot[i];
                if (!_entityManager.TryGet(srcId, out var src) || !src.IsAlive || src.IO is null)
                    continue;

                bool changed = src.IO.CommitStagedOutput(srcPort, out _);
                if (!changed)
                    continue;

                if (_outgoingByEntity.TryGetValue(srcId, out var outWires))
                {
                    for (int w = 0; w < outWires.Count; w++)
                    {
                        var wire = outWires[w];
                        if (string.Equals(wire.SourcePort, srcPort, StringComparison.OrdinalIgnoreCase))
                            affectedInputs.Add((wire.TargetEntityId, wire.TargetPort));
                    }
                }
            }
        }

        if (affectedInputs.Count == 0 && pendingMessages is null)
            return 0;

        var notifications = new List<(EntityNode Entity, string PortName, IOValue NewValue, IOValue OldValue)>(affectedInputs.Count);

        if (affectedInputs.Count > 0)
        {
            // Deterministic sort ensures identical circuit behavior regardless of dictionary hash order
            var orderedTargets = affectedInputs
                .OrderBy(static k => k.EntityId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static k => k.PortName, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            for (int i = 0; i < orderedTargets.Length; i++)
            {
                var (dstId, dstPort) = orderedTargets[i];
                if (!_entityManager.TryGet(dstId, out var dst) || !dst.IsAlive || dst.IO is null)
                    continue;
                if (!dst.IO.TryGetInputPort(dstPort, out var dstPortDef))
                    continue;

                var incomingWires = GetIncomingWires(dstId, dstPortDef.Name);
                var values = new List<IOValue>(incomingWires.Count);

                for (int w = 0; w < incomingWires.Count; w++)
                {
                    var wire = incomingWires[w];
                    if (!_entityManager.TryGet(wire.SourceEntityId, out var src) || !src.IsAlive || src.IO is null)
                        continue;

                    var rawVal = src.IO.GetCommittedOutput(wire.SourcePort);
                    if (!rawVal.TryCoerceTo(dstPortDef.Type, out var coerced))
                        coerced = dstPortDef.DefaultValue;

                    if (!wire.LastValue.Equals(coerced))
                        wire.SignalRevision++;
                    wire.LastValue = coerced;
                    values.Add(coerced);
                }

                IOValue aggregate = ComputeInputAggregate(dstPortDef, values);
                if (dst.IO.ApplyCommittedInput(dstPortDef.Name, aggregate, values, out var oldVal))
                    notifications.Add((dst, dstPortDef.Name, aggregate, oldVal));
            }
        }

        // --- Phase 2: Evaluate affected entities reading committed inputs ---
        int totalEvents = notifications.Count;
        for (int i = 0; i < notifications.Count; i++)
        {
            var (entity, portName, newVal, oldVal) = notifications[i];
            if (!entity.IsAlive)
                continue;

            OnInputChanged?.Invoke(entity, portName, newVal, oldVal);

            if (entity.PrefabScript is not null && entity.PrefabScript.HasEvent("on_input_changed"))
            {
                var script = _lua?.Global.Script;
                DynValue? luaNew = script is not null ? newVal.ToDynValue(script) : null;
                DynValue? luaOld = script is not null ? oldVal.ToDynValue(script) : null;
                var ctx = new EntityScriptContext(
                    "on_input_changed",
                    _entityManager.GetHandle(entity),
                    entity.StateTable,
                    port: portName,
                    value: luaNew,
                    oldValue: luaOld);
                entity.PrefabScript.TryInvoke("on_input_changed", ctx);
            }
        }

        // --- Phase 2B: Deliver staged channel pub/sub messages (replies stage for NEXT tick) ---
        if (pendingMessages is not null)
            totalEvents += DeliverPendingMessages(pendingMessages);

        return totalEvents;
    }

    private int DeliverPendingMessages(IOMessage[] messages)
    {
        int delivered = 0;
        var networkCache = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        for (int m = 0; m < messages.Length; m++)
        {
            var msg = messages[m];
            if (_silencedChannels.Contains(msg.Channel))
                continue;
            if (!_subscribersByChannel.TryGetValue(msg.Channel, out var subs) || subs.Count == 0)
                continue;

            HashSet<string>? eligibleIds = null;
            if (msg.Scope == IOMessageScope.Network)
            {
                if (!networkCache.TryGetValue(msg.SenderEntityId, out eligibleIds))
                {
                    var net = GetConnectedNetwork(msg.SenderEntityId, inspectActorId: null);
                    eligibleIds = new HashSet<string>(net.EntityIds, StringComparer.OrdinalIgnoreCase);
                    networkCache[msg.SenderEntityId] = eligibleIds;
                }
            }
            else if (msg.Scope == IOMessageScope.Radius)
            {
                if (!_entityManager.TryGet(msg.SenderEntityId, out var sender) || !sender.IsAlive)
                    continue;
                var nearby = _entityManager.QuerySphere(sender.WorldCenter, msg.Range);
                eligibleIds = new HashSet<string>(nearby.Select(static e => e.EntityId), StringComparer.OrdinalIgnoreCase);
            }

            var orderedSubs = subs.OrderBy(static id => id, StringComparer.OrdinalIgnoreCase).ToArray();
            for (int i = 0; i < orderedSubs.Length; i++)
            {
                string targetId = orderedSubs[i];
                if (!msg.IncludeSelf && string.Equals(targetId, msg.SenderEntityId, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (eligibleIds is not null && !eligibleIds.Contains(targetId))
                    continue;
                if (!_entityManager.TryGet(targetId, out var target) || !target.IsAlive)
                    continue;

                delivered++;
                OnMessageReceived?.Invoke(target, msg);

                if (target.PrefabScript is not null && target.PrefabScript.HasEvent("on_message"))
                {
                    var script = _lua?.Global.Script;
                    DynValue? luaPayload = script is not null ? msg.Payload.ToDynValue(script) : null;
                    var ctx = new EntityScriptContext(
                        "on_message",
                        _entityManager.GetHandle(target),
                        target.StateTable,
                        channel: msg.Channel,
                        payload: luaPayload,
                        senderId: msg.SenderEntityId);
                    target.PrefabScript.TryInvoke("on_message", ctx);
                }
            }
        }

        return delivered;
    }

    /// <summary>
    /// Policy-free BFS computing the connected IO network component containing seedEntityId.
    /// When inspectActorId is specified, skips any entity the actor lacks Inspect permission on.
    /// </summary>
    public IONetworkComponentResult GetConnectedNetwork(string seedEntityId, string? inspectActorId = null)
    {
        if (!_entityManager.TryGet(seedEntityId, out var seed) || !seed.IsAlive)
            return new IONetworkComponentResult([], []);

        bool CanInspect(EntityNode ent)
            => string.IsNullOrWhiteSpace(inspectActorId) || _accessManager.Can(inspectActorId, ent, ActorPermission.Inspect);

        if (!CanInspect(seed))
            return new IONetworkComponentResult([], []);

        var visitedEntities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var collectedWires = new HashSet<IOWire>();
        var queue = new Queue<EntityNode>();

        visitedEntities.Add(seed.EntityId);
        queue.Enqueue(seed);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();

            if (_outgoingByEntity.TryGetValue(cur.EntityId, out var outWires))
            {
                for (int i = 0; i < outWires.Count; i++)
                {
                    var wire = outWires[i];
                    if (!_entityManager.TryGet(wire.TargetEntityId, out var neighbor) || !neighbor.IsAlive)
                        continue;
                    if (!CanInspect(neighbor))
                        continue;
                    collectedWires.Add(wire);
                    if (visitedEntities.Add(neighbor.EntityId))
                        queue.Enqueue(neighbor);
                }
            }

            if (_incomingByEntity.TryGetValue(cur.EntityId, out var inWires))
            {
                for (int i = 0; i < inWires.Count; i++)
                {
                    var wire = inWires[i];
                    if (!_entityManager.TryGet(wire.SourceEntityId, out var neighbor) || !neighbor.IsAlive)
                        continue;
                    if (!CanInspect(neighbor))
                        continue;
                    collectedWires.Add(wire);
                    if (visitedEntities.Add(neighbor.EntityId))
                        queue.Enqueue(neighbor);
                }
            }
        }

        return new IONetworkComponentResult(
            visitedEntities.OrderBy(static id => id, StringComparer.OrdinalIgnoreCase).ToArray(),
            collectedWires.OrderBy(static w => w.WireId, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    /// <summary>
    /// Computes the minimum world distance from worldPos to any alive entity in entityIds.
    /// Useful for Lua contextual wire overlay auto-hide policies.
    /// </summary>
    public float GetMinDistanceToEntities(IEnumerable<string> entityIds, Vector3 worldPos)
    {
        if (entityIds is null)
            return float.PositiveInfinity;

        float bestSq = float.PositiveInfinity;
        foreach (var id in entityIds)
        {
            if (!_entityManager.TryGet(id, out var entity) || !entity.IsAlive)
                continue;

            var min = entity.WorldBoundsMin;
            var max = entity.WorldBoundsMax;
            float dx = worldPos.X < min.X ? min.X - worldPos.X : (worldPos.X > max.X ? worldPos.X - max.X : 0f);
            float dy = worldPos.Y < min.Y ? min.Y - worldPos.Y : (worldPos.Y > max.Y ? worldPos.Y - max.Y : 0f);
            float dz = worldPos.Z < min.Z ? min.Z - worldPos.Z : (worldPos.Z > max.Z ? worldPos.Z - max.Z : 0f);
            float dSq = (dx * dx) + (dy * dy) + (dz * dz);
            if (dSq < bestSq)
                bestSq = dSq;
        }

        return float.IsPositiveInfinity(bestSq) ? float.PositiveInfinity : MathF.Sqrt(bestSq);
    }

    [LuaBindingGroup("IO network")]
    [LuaBinding("IO.Connect", "srcOrId:any;srcPort:string;dstOrId:any;dstPort:string;actorId?:string|nil", "string|nil, string|nil", "connect.")]
    [LuaBinding("IO.Disconnect", "srcOrId:any;srcPort:string;dstOrId:any;dstPort:string;actorId?:string|nil", "boolean, string|nil", "disconnect.")]
    [LuaBinding("IO.DisconnectWire", "wireId:string;actorId?:string|nil", "boolean, string|nil", "disconnect wire.")]
    [LuaBinding("IO.GetWires", "entityOrId:any", "table", "get wires.")]
    [LuaBinding("IO.GetPorts", "entityOrId:any", "table", "get ports.")]
    [LuaBinding("IO.AddPort", "entityOrId:any;direction:string;specTbl:any", "void", "add port.")]
    [LuaBinding("IO.RemovePort", "entityOrId:any;direction:string;portName:string", "boolean", "remove port.")]
    [LuaBinding("IO.GetConnectedNetwork", "entityOrId:any;actorId?:string|nil", "table", "get connected network.")]
    [LuaBinding("IO.GetMinDistanceToNetwork", "entityIdList:any;x:number;y:number;z:number", "number", "get min distance to network.")]
    [LuaBinding("IO.GetTickCount", "", "integer", "get tick count.")]
    [LuaBinding("IO.StepTick", "", "integer", "step tick.")]
    [LuaBinding("IO.GetWireCount", "", "integer", "get wire count.")]
    [LuaBinding("IO.Subscribe", "entityOrId:any;channel:string", "boolean", "subscribe.")]
    [LuaBinding("IO.Unsubscribe", "entityOrId:any;channel:string", "boolean", "unsubscribe.")]
    [LuaBinding("IO.UnsubscribeAll", "entityOrId:any", "void", "unsubscribe all.")]
    [LuaBinding("IO.GetSubscriptions", "entityOrId:any", "string[]", "get subscriptions.")]
    [LuaBinding("IO.Publish", "entityOrId:any;channel:string;payload?:any|nil;opts?:any|nil", "boolean", "publish.")]
    [LuaBinding("IO.SilenceChannel", "ch:string", "void", "silence channel.")]
    [LuaBinding("IO.UnsilenceChannel", "arg1:string", "void", "unsilence channel.")]
    [LuaBinding("IO.IsChannelSilenced", "arg1:string", "boolean", "is channel silenced.")]
    public void BindLua(LuaState lua, WireOverlayRenderer? overlay = null)
    {
        ArgumentNullException.ThrowIfNull(lua);

        string ResolveEntityId(DynValue entityOrId)
        {
            var ent = _entityManager.ResolveLuaEntity(entityOrId);
            return ent is not null ? ent.EntityId : (entityOrId.Type == DataType.String ? entityOrId.String : string.Empty);
        }

        DynValue WireToTable(IOWire w)
        {
            var t = lua.CreateTable();
            t["id"] = w.WireId;
            t["sourceId"] = w.SourceEntityId;
            t["sourcePort"] = w.SourcePort;
            t["targetId"] = w.TargetEntityId;
            t["targetPort"] = w.TargetPort;
            t["value"] = w.LastValue.ToDynValue(lua.Global.Script);
            t["active"] = w.LastValue.IsActive;
            return DynValue.NewTable(t);
        }

        lua.RegisterFunction("IO.Connect", new Func<DynValue, string, DynValue, string, string?, DynValue>((srcOrId, srcPort, dstOrId, dstPort, actorId) =>
        {
            string srcId = ResolveEntityId(srcOrId);
            string dstId = ResolveEntityId(dstOrId);
            if (TryConnect(srcId, srcPort, dstId, dstPort, out var wireId, out var err, actorId))
                return DynValue.NewTuple(DynValue.NewString(wireId!), DynValue.Nil);
            return DynValue.NewTuple(DynValue.Nil, DynValue.NewString(err ?? "Failed to connect wire."));
        }));

        lua.RegisterFunction("IO.Disconnect", new Func<DynValue, string, DynValue, string, string?, DynValue>((srcOrId, srcPort, dstOrId, dstPort, actorId) =>
        {
            string srcId = ResolveEntityId(srcOrId);
            string dstId = ResolveEntityId(dstOrId);
            if (Disconnect(srcId, srcPort, dstId, dstPort, out var err, actorId))
                return DynValue.NewTuple(DynValue.True, DynValue.Nil);
            return DynValue.NewTuple(DynValue.False, DynValue.NewString(err ?? "Failed to disconnect wire."));
        }));

        lua.RegisterFunction("IO.DisconnectWire", new Func<string, string?, DynValue>((wireId, actorId) =>
        {
            if (DisconnectById(wireId, out var err, actorId))
                return DynValue.NewTuple(DynValue.True, DynValue.Nil);
            return DynValue.NewTuple(DynValue.False, DynValue.NewString(err ?? "Wire not found."));
        }));

        lua.RegisterFunction("IO.GetWires", new Func<DynValue, DynValue>(entityOrId =>
        {
            string id = ResolveEntityId(entityOrId);
            var root = lua.CreateTable();
            var inc = lua.CreateTable();
            var outg = lua.CreateTable();

            var inList = GetIncomingWires(id);
            for (int i = 0; i < inList.Count; i++) inc[i + 1] = WireToTable(inList[i]);

            var outList = GetOutgoingWires(id);
            for (int i = 0; i < outList.Count; i++) outg[i + 1] = WireToTable(outList[i]);

            root["incoming"] = inc;
            root["outgoing"] = outg;
            return DynValue.NewTable(root);
        }));

        lua.RegisterFunction("IO.GetPorts", new Func<DynValue, DynValue>(entityOrId =>
        {
            var ent = _entityManager.ResolveLuaEntity(entityOrId);
            return BuildPortsTable(lua, ent);
        }));

        lua.RegisterFunction("IO.AddPort", new Action<DynValue, string, DynValue>((entityOrId, direction, specTbl) =>
        {
            var ent = _entityManager.ResolveLuaEntity(entityOrId);
            if (ent is null || !ent.IsAlive)
                throw new ScriptRuntimeException("IO.AddPort expects a valid entity handle or ID.");

            IOPortDirection dir;
            try { dir = IOPortUtility.ParseDirection(direction); }
            catch (ArgumentException ex) { throw new ScriptRuntimeException(ex.Message); }

            if (specTbl is null || specTbl.Type != DataType.Table || specTbl.Table is null)
                throw new ScriptRuntimeException("IO.AddPort expects a port specification table { name, type?, mode?, default? }.");

            var t = specTbl.Table;
            var nameVal = t.Get("name");
            if (nameVal.Type != DataType.String || string.IsNullOrWhiteSpace(nameVal.String))
                throw new ScriptRuntimeException("IO.AddPort requires a non-empty string 'name'.");

            var type = IOPortUtility.ParseType(t.Get("type").Type == DataType.String ? t.Get("type").String : null);
            var mode = IOPortUtility.ParseMode(t.Get("mode").Type == DataType.String ? t.Get("mode").String : null);
            var defDv = t.Get("default");
            IOValue? defVal = !defDv.IsNil() ? IOValue.FromDynValue(defDv) : null;

            AddPort(ent, new IOPortDefinition(nameVal.String, dir, type, mode, defVal));
        }));

        lua.RegisterFunction("IO.RemovePort", new Func<DynValue, string, string, bool>((entityOrId, direction, portName) =>
        {
            var ent = _entityManager.ResolveLuaEntity(entityOrId);
            if (ent is null || !ent.IsAlive) return false;
            return RemovePort(ent, IOPortUtility.ParseDirection(direction), portName);
        }));

        lua.RegisterFunction("IO.GetConnectedNetwork", new Func<DynValue, string?, DynValue>((entityOrId, actorId) =>
        {
            string id = ResolveEntityId(entityOrId);
            var net = GetConnectedNetwork(id, actorId);
            var root = lua.CreateTable();
            var ents = lua.CreateTable();
            var wires = lua.CreateTable();
            for (int i = 0; i < net.EntityIds.Count; i++) ents[i + 1] = net.EntityIds[i];
            for (int i = 0; i < net.Wires.Count; i++) wires[i + 1] = WireToTable(net.Wires[i]);
            root["entities"] = ents;
            root["wires"] = wires;
            return DynValue.NewTable(root);
        }));

        lua.RegisterFunction("IO.GetMinDistanceToNetwork", new Func<DynValue, double, double, double, double>((entityIdList, x, y, z) =>
        {
            if (entityIdList is null || entityIdList.Type != DataType.Table || entityIdList.Table is null)
                return double.PositiveInfinity;

            var ids = new List<string>();
            foreach (var v in entityIdList.Table.Values)
            {
                if (v.Type == DataType.String && !string.IsNullOrWhiteSpace(v.String))
                    ids.Add(v.String);
                else if (v.Type == DataType.UserData && v.UserData?.Object is EntityLuaHandle h && h.IsValid())
                    ids.Add(h.GetId());
            }

            return GetMinDistanceToEntities(ids, new Vector3((float)x, (float)y, (float)z));
        }));

        lua.RegisterFunction("IO.GetTickCount", new Func<long>(() => TickCount));
        lua.RegisterFunction("IO.StepTick", new Func<int>(() => StepTick()));
        lua.RegisterFunction("IO.GetWireCount", new Func<int>(() => WireCount));

        // Channel pub/sub messaging Lua API
        lua.RegisterFunction("IO.Subscribe", new Func<DynValue, string, bool>((entityOrId, channel) =>
            Subscribe(ResolveEntityId(entityOrId), channel)));

        lua.RegisterFunction("IO.Unsubscribe", new Func<DynValue, string, bool>((entityOrId, channel) =>
            Unsubscribe(ResolveEntityId(entityOrId), channel)));

        lua.RegisterFunction("IO.UnsubscribeAll", new Action<DynValue>(entityOrId =>
            UnsubscribeAll(ResolveEntityId(entityOrId))));

        lua.RegisterFunction("IO.GetSubscriptions", new Func<DynValue, DynValue>(entityOrId =>
        {
            var list = GetSubscriptions(ResolveEntityId(entityOrId));
            var tbl = lua.CreateTable();
            for (int i = 0; i < list.Count; i++) tbl[i + 1] = list[i];
            return DynValue.NewTable(tbl);
        }));

        lua.RegisterFunction("IO.Publish", new Func<DynValue, string, DynValue?, DynValue?, bool>((entityOrId, channel, payload, opts) =>
        {
            var (scope, range, includeSelf) = ParsePublishOptions(opts);
            return Publish(ResolveEntityId(entityOrId), channel, IOValue.FromDynValue(payload), scope, range, includeSelf);
        }));

        lua.RegisterFunction("IO.SilenceChannel", new Action<string>(SilenceChannel));
        lua.RegisterFunction("IO.UnsilenceChannel", new Action<string>(UnsilenceChannel));
        lua.RegisterFunction("IO.IsChannelSilenced", new Func<string, bool>(IsChannelSilenced));

        if (overlay is not null)
            overlay.BindLua(lua, _entityManager);
    }

    internal static DynValue BuildPortsTable(LuaState lua, EntityNode? ent)
    {
        var root = lua.CreateTable();
        var inputs = lua.CreateTable();
        var outputs = lua.CreateTable();

        if (ent?.IO is not null)
        {
            int idx = 1;
            foreach (var p in ent.IO.Inputs.Values.OrderBy(static x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
                var pt = lua.CreateTable();
                pt["name"] = p.Name;
                pt["type"] = IOPortUtility.ToTypeName(p.Type);
                pt["mode"] = IOPortUtility.ToModeName(p.Mode);
                pt["value"] = ent.IO.GetCommittedInput(p.Name).ToDynValue(lua.Global.Script);
                inputs[idx++] = pt;
            }

            idx = 1;
            foreach (var p in ent.IO.Outputs.Values.OrderBy(static x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
                var pt = lua.CreateTable();
                pt["name"] = p.Name;
                pt["type"] = IOPortUtility.ToTypeName(p.Type);
                pt["value"] = ent.IO.GetLatestOutput(p.Name).ToDynValue(lua.Global.Script);
                outputs[idx++] = pt;
            }
        }

        root["inputs"] = inputs;
        root["outputs"] = outputs;
        return DynValue.NewTable(root);
    }

    private void HandleEntitySpawned(EntityNode entity, PrefabDefinition? prefab)
    {
        entity.IONetwork = this;
        if (prefab?.Io is not null)
            HydratePrefabPorts(entity, prefab.Io);
    }

    private void HandleEntityDestroying(EntityNode entity)
    {
        DisconnectAllForEntity(entity.EntityId);
        UnsubscribeAll(entity.EntityId);
    }

    private void HydratePrefabPorts(EntityNode entity, PrefabIOSpec ioSpec)
    {
        var io = EnsureIO(entity);
        if (ioSpec.Inputs is not null)
        {
            foreach (var kv in ioSpec.Inputs)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value is not null)
                    io.AddPort(IOPortDefinition.FromYamlSpec(kv.Key, IOPortDirection.Input, kv.Value));
            }
        }

        if (ioSpec.Outputs is not null)
        {
            foreach (var kv in ioSpec.Outputs)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value is not null)
                    io.AddPort(IOPortDefinition.FromYamlSpec(kv.Key, IOPortDirection.Output, kv.Value));
            }
        }
    }

    private void RemoveWireInternal(string wireId)
    {
        if (!_wiresById.Remove(wireId, out var wire))
            return;

        if (_outgoingByEntity.TryGetValue(wire.SourceEntityId, out var outList))
        {
            outList.Remove(wire);
            if (outList.Count == 0) _outgoingByEntity.Remove(wire.SourceEntityId);
        }

        if (_incomingByEntity.TryGetValue(wire.TargetEntityId, out var inList))
        {
            inList.Remove(wire);
            if (inList.Count == 0) _incomingByEntity.Remove(wire.TargetEntityId);
        }

        // Queue downstream target input to recompute back to remaining drivers or port default on next tick
        if (_entityManager.TryGet(wire.TargetEntityId, out var dst) && dst.IsAlive)
            _dirtyInputKeys.Add((wire.TargetEntityId, wire.TargetPort));
    }

    private static IOValue ComputeInputAggregate(IOPortDefinition port, List<IOValue> incomingValues)
    {
        if (incomingValues.Count == 0)
            return port.DefaultValue;

        if (port.Mode == IOInputMode.Single || incomingValues.Count == 1)
            return incomingValues[0];

        return port.Type switch
        {
            IOPortType.Boolean => IOValue.FromBool(incomingValues.Any(static v => v.BoolValue)),
            IOPortType.Number => IOValue.FromNumber(incomingValues.Sum(static v => v.NumberValue)),
            _ => incomingValues[0],
        };
    }

    private static List<IOWire> GetOrCreateList(Dictionary<string, List<IOWire>> map, string key)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = [];
            map[key] = list;
        }
        return list;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _entityManager.OnEntitySpawned -= HandleEntitySpawned;
        _entityManager.OnEntityDestroying -= HandleEntityDestroying;
        _wiresById.Clear();
        _outgoingByEntity.Clear();
        _incomingByEntity.Clear();
        _stagedOutputKeys.Clear();
        _dirtyInputKeys.Clear();
        _subscribersByChannel.Clear();
        _channelsByEntity.Clear();
        _silencedChannels.Clear();
        _stagedMessages.Clear();
    }

    private sealed class PortKeyComparer : IEqualityComparer<(string EntityId, string PortName)>
    {
        public static PortKeyComparer Instance { get; } = new();

        public bool Equals((string EntityId, string PortName) x, (string EntityId, string PortName) y)
            => string.Equals(x.EntityId, y.EntityId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.PortName, y.PortName, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string EntityId, string PortName) obj)
            => HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.EntityId),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.PortName));
    }
}
