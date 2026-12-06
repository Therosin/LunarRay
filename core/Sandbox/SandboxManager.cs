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

using LunarRay.Core.Entities;
using LunarRay.Core.IO;
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Core.Sandbox;

/// <summary>
/// Safe Lua-facing handle for a RestrictedLuaInstance managed by SandboxManager.
/// </summary>
[MoonSharpUserData]
public sealed class SandboxLuaHandle
{
    private readonly RestrictedLuaInstance _instance;
    private readonly SandboxManager _manager;
    private readonly LuaState _hostLua;

    [MoonSharpHidden]
    internal RestrictedLuaInstance Instance => _instance;

    public SandboxLuaHandle(RestrictedLuaInstance instance, SandboxManager manager, LuaState hostLua)
    {
        _instance = instance;
        _manager = manager;
        _hostLua = hostLua;
    }

    public bool IsValid() => !_instance.IsDisposed && _manager.Contains(_instance.Id);
    public string GetId() => _instance.Id;
    public string GetStatus() => _instance.Status.ToString().ToLowerInvariant();
    public string? GetLastError() => _instance.LastError;
    public string GetSource() => _instance.SourceCode;

    [LuaMember("Load sandbox source.", Returns = "boolean, string|nil, string")]
    public DynValue Load(string source, string? chunkName = null)
    {
        EnsureValid();
        var res = _instance.Load(source, chunkName ?? "program");
        return DynValue.NewTuple(
            DynValue.NewBoolean(res.Ok),
            res.ErrorMessage is not null ? DynValue.NewString(res.ErrorMessage) : DynValue.Nil,
            DynValue.NewString(res.Status.ToString().ToLowerInvariant()));
    }

    [LuaMember("Call a sandbox function.", Returns = "boolean, string|nil, string")]
    public DynValue Call(string functionName, params DynValue[] args)
    {
        EnsureValid();
        var ioArgs = new IOValue[args.Length];
        for (int i = 0; i < args.Length; i++)
            ioArgs[i] = IOValue.FromDynValue(args[i]);

        var res = _instance.Call(functionName, ioArgs);
        return DynValue.NewTuple(
            DynValue.NewBoolean(res.Ok),
            res.ErrorMessage is not null ? DynValue.NewString(res.ErrorMessage) : DynValue.Nil,
            DynValue.NewString(res.Status.ToString().ToLowerInvariant()));
    }

    [LuaMember("Resume sandbox execution.", Returns = "boolean, string|nil, string")]
    public DynValue Step()
    {
        EnsureValid();
        var res = _instance.Step();
        return DynValue.NewTuple(
            DynValue.NewBoolean(res.Ok),
            res.ErrorMessage is not null ? DynValue.NewString(res.ErrorMessage) : DynValue.Nil,
            DynValue.NewString(res.Status.ToString().ToLowerInvariant()));
    }

    public void Stop()
    {
        EnsureValid();
        _instance.Stop();
    }

    public void Reset()
    {
        EnsureValid();
        _instance.Reset();
    }

    public DynValue GetLogs()
    {
        var logs = _instance.GetLogs();
        var tbl = _hostLua.CreateTable();
        for (int i = 0; i < logs.Count; i++)
            tbl[i + 1] = logs[i];
        return DynValue.NewTable(tbl);
    }

    public void ClearLogs()
    {
        EnsureValid();
        _instance.ClearLogs();
    }

    public void ClearMemory()
    {
        EnsureValid();
        _instance.ClearMemory();
    }

    public DynValue GetMemoryKeys()
    {
        EnsureValid();
        var tbl = _hostLua.CreateTable();
        int idx = 1;
        foreach (var k in _instance.ExportMemory().Keys.OrderBy(static s => s, StringComparer.Ordinal))
            tbl[idx++] = k;
        return DynValue.NewTable(tbl);
    }

    public DynValue GetMemoryValue(string key)
    {
        EnsureValid();
        return _instance.GetMemoryValue(key).ToDynValue(_hostLua.Global.Script);
    }

    public void SetCapability(string name, DynValue value)
    {
        EnsureValid();
        _instance.SetHostLuaCapability(name, _hostLua, value);
    }

    public bool AttachEntityIO(DynValue entityOrId)
    {
        EnsureValid();
        return _manager.TryAttachEntityIO(_instance, entityOrId);
    }

    public bool Destroy() => _manager.Destroy(_instance.Id);

    private void EnsureValid()
    {
        if (!IsValid())
            throw new ScriptRuntimeException($"Sandbox '{_instance.Id}' has been destroyed.");
    }
}

/// <summary>
/// Registry and tick coordinator for generic RestrictedLuaInstance sandboxes.
/// Automatically cleans up sandboxes owned by destroyed entities.
/// </summary>
public sealed class SandboxManager : IDisposable
{
    private readonly EntityManager? _entityManager;
    private readonly IONetworkManager? _ioNetwork;
    private readonly Dictionary<string, RestrictedLuaInstance> _instances = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _byOwnerEntity = new(StringComparer.OrdinalIgnoreCase);
    private long _nextId;
    private bool _disposed;

    public int Count => _instances.Count;

    public SandboxManager(EntityManager? entityManager = null, IONetworkManager? ioNetwork = null)
    {
        _entityManager = entityManager;
        _ioNetwork = ioNetwork;
        if (_entityManager is not null)
            _entityManager.OnEntityDestroying += HandleEntityDestroying;
    }

    public RestrictedLuaInstance Create(string? id = null, SandboxBudget? budget = null, string? ownerEntityId = null)
    {
        string resolvedId;
        if (!string.IsNullOrWhiteSpace(id))
        {
            resolvedId = id.Trim();
            if (_instances.ContainsKey(resolvedId))
                throw new InvalidOperationException($"Sandbox ID '{resolvedId}' already exists.");
        }
        else
        {
            do
            {
                resolvedId = $"vm_{++_nextId:D6}";
            } while (_instances.ContainsKey(resolvedId));
        }

        var instance = new RestrictedLuaInstance(resolvedId, budget, ownerEntityId);
        _instances[resolvedId] = instance;

        if (!string.IsNullOrWhiteSpace(ownerEntityId))
        {
            string ownerKey = ownerEntityId.Trim();
            if (!_byOwnerEntity.TryGetValue(ownerKey, out var list))
            {
                list = [];
                _byOwnerEntity[ownerKey] = list;
            }
            list.Add(resolvedId);
        }

        return instance;
    }

    public bool Contains(string id)
        => !string.IsNullOrWhiteSpace(id) && _instances.ContainsKey(id.Trim());

    public bool TryGet(string? id, out RestrictedLuaInstance instance)
    {
        if (!string.IsNullOrWhiteSpace(id) && _instances.TryGetValue(id.Trim(), out instance!))
            return true;
        instance = null!;
        return false;
    }

    public RestrictedLuaInstance? Get(string? id)
        => TryGet(id, out var inst) ? inst : null;

    public IReadOnlyList<RestrictedLuaInstance> GetAll()
        => _instances.Values.OrderBy(static i => i.Id, StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>
    /// Restores a persisted sandbox VM (replacing any existing VM with the same ID),
    /// restores persistent memory before loading source, and re-attaches entity IO if owned.
    /// </summary>
    public RestrictedLuaInstance RestoreSandbox(
        string id,
        SandboxBudget budget,
        string? ownerEntityId,
        string sourceCode,
        IReadOnlyDictionary<string, IOValue>? memory,
        bool attachEntityIo,
        bool autoDispatchIoEvents)
    {
        if (Contains(id))
            Destroy(id);

        var vm = Create(id, budget, ownerEntityId);
        vm.AutoDispatchIOEvents = autoDispatchIoEvents;
        vm.RestoreMemory(memory);

        if (attachEntityIo && _entityManager is not null && _ioNetwork is not null &&
            !string.IsNullOrWhiteSpace(ownerEntityId) && _entityManager.TryGet(ownerEntityId, out var ownerEnt))
        {
            vm.AttachEntityIO(_ioNetwork, ownerEnt);
        }

        if (!string.IsNullOrWhiteSpace(sourceCode))
            vm.Load(sourceCode);

        // Advance auto-ID counter if restored ID matches vm_NNNNNN
        if (id.StartsWith("vm_", StringComparison.OrdinalIgnoreCase) &&
            long.TryParse(id.AsSpan(3), out long parsedNum) && parsedNum > _nextId)
        {
            _nextId = parsedNum;
        }

        return vm;
    }

    public bool Destroy(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || !_instances.Remove(id.Trim(), out var inst))
            return false;

        if (!string.IsNullOrWhiteSpace(inst.OwnerEntityId) &&
            _byOwnerEntity.TryGetValue(inst.OwnerEntityId, out var list))
        {
            list.Remove(inst.Id);
            if (list.Count == 0)
                _byOwnerEntity.Remove(inst.OwnerEntityId);
        }

        inst.Dispose();
        return true;
    }

    public void ClearAll()
    {
        var ids = _instances.Keys.ToArray();
        for (int i = 0; i < ids.Length; i++)
            Destroy(ids[i]);
    }

    /// <summary>Advances all cooperative sandboxes currently in Yielded state by one instruction slice.</summary>
    public int TickAll()
    {
        if (_instances.Count == 0)
            return 0;

        int stepped = 0;
        var snapshot = _instances.Values.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
        {
            var inst = snapshot[i];
            if (!inst.IsDisposed && inst.Budget.CooperativePreemption && (inst.Status == SandboxStatus.Yielded || inst.PendingCallCount > 0))
            {
                inst.Step();
                stepped++;
            }
        }
        return stepped;
    }

    internal bool TryAttachEntityIO(RestrictedLuaInstance instance, DynValue entityOrId)
    {
        if (_entityManager is null || _ioNetwork is null)
            return false;

        var ent = _entityManager.ResolveLuaEntity(entityOrId);
        if (ent is null || !ent.IsAlive)
            return false;

        instance.AttachEntityIO(_ioNetwork, ent);
        return true;
    }

    [LuaBindingGroup("Sandbox management")]
    [LuaBinding("Sandbox.Create", "opts?:any|nil", "SandboxLuaHandle", "create.")]
    [LuaBinding("Sandbox.Get", "id:string", "SandboxLuaHandle|nil", "get.")]
    [LuaBinding("Sandbox.Destroy", "id:string", "boolean", "destroy.")]
    [LuaBinding("Sandbox.Count", "", "integer", "count.")]
    [LuaBinding("Sandbox.TickAll", "", "integer", "tick all.")]
    [LuaBindingType(typeof(SandboxLuaHandle))]
    public void BindLua(LuaState lua)
    {
        ArgumentNullException.ThrowIfNull(lua);
        lua.RegisterType<SandboxLuaHandle>();

        lua.RegisterFunction("Sandbox.Create", new Func<DynValue?, SandboxLuaHandle>(opts =>
        {
            string? id = null;
            string? ownerEntityId = null;
            var budget = SandboxBudget.Default;

            if (opts is not null && opts.Type == DataType.Table && opts.Table is not null)
            {
                var t = opts.Table;
                if (t.Get("id").Type == DataType.String) id = t.Get("id").String;
                if (t.Get("ownerEntityId").Type == DataType.String) ownerEntityId = t.Get("ownerEntityId").String;

                long slice = t.Get("instructionsPerSlice").Type == DataType.Number
                    ? Math.Max(100, (long)t.Get("instructionsPerSlice").Number)
                    : budget.InstructionsPerSlice;
                long maxInst = t.Get("maxInstructions").Type == DataType.Number
                    ? Math.Max(0, (long)t.Get("maxInstructions").Number)
                    : budget.MaxInstructionsPerCall;
                int maxMs = t.Get("maxSliceMs").Type == DataType.Number
                    ? Math.Clamp((int)t.Get("maxSliceMs").Number, 5, 500)
                    : budget.MaxSliceMilliseconds;
                int maxMem = t.Get("maxMemoryEntries").Type == DataType.Number
                    ? Math.Clamp((int)t.Get("maxMemoryEntries").Number, 1, 4096)
                    : budget.MaxMemoryEntries;
                int maxBytes = t.Get("maxMemoryValueBytes").Type == DataType.Number
                    ? Math.Clamp((int)t.Get("maxMemoryValueBytes").Number, 64, 65536)
                    : budget.MaxMemoryValueBytes;
                int maxLogs = t.Get("maxLogLines").Type == DataType.Number
                    ? Math.Clamp((int)t.Get("maxLogLines").Number, 1, 2000)
                    : budget.MaxLogLines;
                bool coop = !t.Get("cooperative").IsNil()
                    ? t.Get("cooperative").CastToBool()
                    : budget.CooperativePreemption;

                budget = new SandboxBudget(
                    InstructionsPerSlice: slice,
                    MaxInstructionsPerCall: maxInst,
                    MaxSliceMilliseconds: maxMs,
                    MaxMemoryEntries: maxMem,
                    MaxMemoryValueBytes: maxBytes,
                    MaxLogLines: maxLogs,
                    CooperativePreemption: coop);
            }

            try
            {
                var inst = Create(id, budget, ownerEntityId);
                return new SandboxLuaHandle(inst, this, lua);
            }
            catch (Exception ex)
            {
                throw new ScriptRuntimeException(ex.Message);
            }
        }));

        lua.RegisterFunction("Sandbox.Get", new Func<string, SandboxLuaHandle?>(id =>
            TryGet(id, out var inst) ? new SandboxLuaHandle(inst, this, lua) : null));

        lua.RegisterFunction("Sandbox.Destroy", new Func<string, bool>(Destroy));
        lua.RegisterFunction("Sandbox.Count", new Func<int>(() => Count));
        lua.RegisterFunction("Sandbox.TickAll", new Func<int>(TickAll));
    }

    private void HandleEntityDestroying(EntityNode entity)
    {
        if (!_byOwnerEntity.TryGetValue(entity.EntityId, out var ids))
            return;

        var copy = ids.ToArray();
        for (int i = 0; i < copy.Length; i++)
            Destroy(copy[i]);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_entityManager is not null)
            _entityManager.OnEntityDestroying -= HandleEntityDestroying;
        ClearAll();
    }
}
