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

using System.Diagnostics;
using System.Globalization;
using System.Text;
using LunarRay.Core.Entities;
using LunarRay.Core.IO;
using LunarRay.Lua;
using MoonSharp.Interpreter;
using MoonSharp.Interpreter.Debugging;

namespace LunarRay.Core.Sandbox;

/// <summary>
/// Generic, isolated, resource-budgeted Lua execution environment built on MoonSharp's HardSandbox.
/// Combines Coroutine.AutoYieldCounter (for cooperative multi-tick preemption and normal slice budgets)
/// with an IDebugger watchdog that throws a non-pcall-catchable SandboxBudgetExceededException
/// to defeat infinite loops trapped inside non-yieldable pcall() / metamethod frames.
/// </summary>
public sealed class RestrictedLuaInstance : IDisposable
{
    private const int MaxPendingCalls = 64;

    private readonly record struct PendingCall(string FunctionName, IOValue[] Args);

    private readonly SandboxBudget _budget;
    private readonly WatchdogDebugger _watchdog;
    private readonly Queue<string> _logBuffer = new();
    private readonly Queue<PendingCall> _pendingCalls = new();
    private readonly Dictionary<string, IOValue> _memory = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Action<Script>> _capabilityInstallers = new(StringComparer.Ordinal);
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private Script _vm;
    private Coroutine? _activeCoroutine;
    private long _activeCallSlices;
    private IONetworkManager? _boundIoNetwork;
    private EntityNode? _boundEntity;
    private bool _disposed;

    public string Id { get; }
    public string? OwnerEntityId { get; }
    public SandboxBudget Budget => _budget;
    public SandboxStatus Status { get; private set; } = SandboxStatus.Idle;
    public string? LastError { get; private set; }
    public string SourceCode { get; private set; } = string.Empty;
    public bool AutoDispatchIOEvents { get; set; } = true;
    public int PendingCallCount => _pendingCalls.Count;
    public bool IsDisposed => _disposed;

    public event Action<string>? OnLogAdded;

    public RestrictedLuaInstance(string id, SandboxBudget? budget = null, string? ownerEntityId = null)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("Sandbox ID cannot be empty.", nameof(id));

        Id = id.Trim();
        OwnerEntityId = string.IsNullOrWhiteSpace(ownerEntityId) ? null : ownerEntityId.Trim();
        _budget = budget ?? SandboxBudget.Default;
        _watchdog = new WatchdogDebugger(_budget.MaxSliceMilliseconds, Math.Max(_budget.InstructionsPerSlice * 4, 20_000));
        _vm = CreateFreshVm();
    }

    public SandboxRunResult Load(string source, string chunkName = "program")
    {
        EnsureNotDisposed();

        SourceCode = source ?? string.Empty;
        _activeCoroutine = null;
        _activeCallSlices = 0;
        _pendingCalls.Clear();
        LastError = null;

        // Rebuild VM cleanly so stale globals/locals from previous scripts don't linger while keeping memory & capabilities
        _vm = CreateFreshVm();
        InstallAllCapabilities();

        if (string.IsNullOrWhiteSpace(SourceCode))
        {
            Status = SandboxStatus.Idle;
            return new SandboxRunResult(true, false, Status, 0);
        }

        DynValue chunk;
        try
        {
            chunk = _vm.LoadString(SourceCode, codeFriendlyName: string.IsNullOrWhiteSpace(chunkName) ? "program" : chunkName);
        }
        catch (Exception ex)
        {
            return RecordError($"Compile error: {ex.Message}");
        }

        var result = ExecuteChunkInCoroutine(chunk, []);
        return MaybeDrainPendingCalls(result);
    }

    public SandboxRunResult Call(string functionName, params IOValue[] args)
    {
        EnsureNotDisposed();
        if (string.IsNullOrWhiteSpace(functionName))
            return new SandboxRunResult(false, false, Status, 0, "Function name cannot be empty.");

        if (Status == SandboxStatus.Error)
            return new SandboxRunResult(false, false, Status, 0, LastError ?? "Sandbox is in error state.");

        string trimmedName = functionName.Trim();

        // Preserve any active/yielded cooperative coroutine by queueing incoming calls (e.g. IO callbacks)
        // instead of clobbering _activeCoroutine and abandoning suspended work.
        if (_activeCoroutine is not null && (Status == SandboxStatus.Yielded || Status == SandboxStatus.Running))
        {
            if (_pendingCalls.Count >= MaxPendingCalls)
                return new SandboxRunResult(false, Status == SandboxStatus.Yielded, Status, _activeCallSlices,
                    $"Pending callback queue is full (max {MaxPendingCalls}).");

            var copy = args.Length == 0 ? [] : (IOValue[])args.Clone();
            _pendingCalls.Enqueue(new PendingCall(trimmedName, copy));
            return new SandboxRunResult(true, Status == SandboxStatus.Yielded, Status, _activeCallSlices);
        }

        var fn = _vm.Globals.Get(trimmedName);
        if (fn.IsNil() || fn.Type != DataType.Function)
            return new SandboxRunResult(true, false, Status, 0);

        var luaArgs = new object[args.Length];
        for (int i = 0; i < args.Length; i++)
            luaArgs[i] = args[i].ToDynValue(_vm);

        var result = ExecuteChunkInCoroutine(fn, luaArgs);
        return MaybeDrainPendingCalls(result);
    }

    public bool HasFunction(string functionName)
    {
        if (_disposed || string.IsNullOrWhiteSpace(functionName))
            return false;
        var v = _vm.Globals.Get(functionName.Trim());
        return v.Type == DataType.Function;
    }

    public SandboxRunResult Step()
    {
        EnsureNotDisposed();
        if (!_budget.CooperativePreemption)
            return new SandboxRunResult(true, false, Status, 0);

        if (_activeCoroutine is not null && Status == SandboxStatus.Yielded)
        {
            var result = ResumeActiveCoroutine([]);
            return MaybeDrainPendingCalls(result);
        }

        if (_activeCoroutine is null && Status == SandboxStatus.Idle && _pendingCalls.Count > 0)
            return DrainPendingCalls();

        return new SandboxRunResult(true, false, Status, 0);
    }

    public void Stop()
    {
        if (_disposed) return;
        _activeCoroutine = null;
        _activeCallSlices = 0;
        _pendingCalls.Clear();
        if (Status == SandboxStatus.Running || Status == SandboxStatus.Yielded)
            Status = SandboxStatus.Halted;
    }

    public void Reset()
    {
        EnsureNotDisposed();
        _activeCoroutine = null;
        _activeCallSlices = 0;
        _pendingCalls.Clear();
        LastError = null;
        Status = SandboxStatus.Idle;
        _memory.Clear();
        _clock.Restart();
        _vm = CreateFreshVm();
        InstallAllCapabilities();
    }

    public IReadOnlyList<string> GetLogs() => _logBuffer.ToArray();

    public void ClearLogs() => _logBuffer.Clear();

    public void ClearMemory() => _memory.Clear();

    public IOValue GetMemoryValue(string key)
        => !string.IsNullOrWhiteSpace(key) && _memory.TryGetValue(key.Trim(), out var v) ? v : IOValue.Nil;

    public IReadOnlyDictionary<string, IOValue> ExportMemory()
        => new Dictionary<string, IOValue>(_memory, StringComparer.Ordinal);

    public void RestoreMemory(IReadOnlyDictionary<string, IOValue>? entries)
    {
        EnsureNotDisposed();
        _memory.Clear();
        if (entries is null)
            return;
        foreach (var kv in entries)
        {
            if (!string.IsNullOrWhiteSpace(kv.Key))
                _memory[kv.Key.Trim()] = kv.Value;
        }
    }

    internal bool HasAttachedEntityIO => _boundEntity is not null;

    /// <summary>
    /// Installs a safe capability value or bridged callback table into the sandbox globals.
    /// All arguments and return values crossing between the host Lua VM and the sandbox VM
    /// are marshaled through cycle-free IOValue to prevent cross-VM table/metatable leakage.
    /// </summary>
    public void SetHostLuaCapability(string name, LuaState hostLua, DynValue value)
    {
        EnsureNotDisposed();
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Capability name cannot be empty.", nameof(name));

        string key = name.Trim();
        if (value is null || value.IsNil())
        {
            _capabilityInstallers.Remove(key);
            _vm.Globals[key] = DynValue.Nil;
            return;
        }

        _capabilityInstallers[key] = vm => vm.Globals[key] = MarshalHostValueToSandbox(vm, hostLua, value, depth: 0);
        _capabilityInstallers[key](_vm);
    }

    public void SetNativeCapability(string name, Action<Script, Table> tableBuilder)
    {
        EnsureNotDisposed();
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Capability name cannot be empty.", nameof(name));
        ArgumentNullException.ThrowIfNull(tableBuilder);

        string key = name.Trim();
        _capabilityInstallers[key] = vm =>
        {
            var tbl = new Table(vm);
            tableBuilder(vm, tbl);
            vm.Globals[key] = DynValue.NewTable(tbl);
        };
        _capabilityInstallers[key](_vm);
    }

    /// <summary>
    /// Mounts the safe 'io' capability bound to a specific entity's ports & channel messaging,
    /// and optionally subscribes to OnInputChanged / OnMessageReceived for automatic callback dispatch.
    /// </summary>
    [LuaBindingGroup("Sandbox entity IO", Scope = "sandbox")]
    [LuaBinding("io.read", "port:string", "any", "Read an input.")]
    [LuaBinding("io.readAll", "port:string", "table", "Read all input values.")]
    [LuaBinding("io.write", "port:string;value:any", "boolean", "Set an output.")]
    [LuaBinding("io.ports", "", "table", "List input and output ports.")]
    [LuaBinding("io.subscribe", "channel:string", "boolean", "Subscribe to a channel.")]
    [LuaBinding("io.unsubscribe", "channel:string", "boolean", "Unsubscribe from a channel.")]
    [LuaBinding("io.publish", "channel:string;payload:any;opts:table", "boolean", "Publish a message.")]
    public void AttachEntityIO(IONetworkManager ioNetwork, EntityNode entity)
    {
        EnsureNotDisposed();
        ArgumentNullException.ThrowIfNull(ioNetwork);
        ArgumentNullException.ThrowIfNull(entity);

        DetachEntityIO();

        _boundIoNetwork = ioNetwork;
        _boundEntity = entity;
        _boundIoNetwork.OnInputChanged += HandleEntityInputChanged;
        _boundIoNetwork.OnMessageReceived += HandleEntityMessageReceived;

        SetNativeCapability("io", (vm, tbl) =>
        {
            tbl["read"] = (Func<string, DynValue>)(port =>
            {
                if (_boundIoNetwork is null || _boundEntity is null || !_boundEntity.IsAlive)
                    return DynValue.Nil;
                return _boundIoNetwork.GetInput(_boundEntity.EntityId, port).ToDynValue(vm);
            });

            tbl["readAll"] = (Func<string, DynValue>)(port =>
            {
                var arr = new Table(vm);
                if (_boundIoNetwork is not null && _boundEntity is not null && _boundEntity.IsAlive)
                {
                    var vals = _boundIoNetwork.GetInputValues(_boundEntity.EntityId, port);
                    for (int i = 0; i < vals.Count; i++)
                        arr[i + 1] = vals[i].ToDynValue(vm);
                }
                return DynValue.NewTable(arr);
            });

            tbl["write"] = (Func<string, DynValue, bool>)((port, val) =>
            {
                if (_boundIoNetwork is null || _boundEntity is null || !_boundEntity.IsAlive)
                    return false;
                return _boundIoNetwork.SetOutput(_boundEntity.EntityId, port, IOValue.FromDynValue(val));
            });

            tbl["ports"] = (Func<DynValue>)(() =>
            {
                var root = new Table(vm);
                var inputs = new Table(vm);
                var outputs = new Table(vm);
                if (_boundEntity?.IO is not null)
                {
                    int idx = 1;
                    foreach (var p in _boundEntity.IO.Inputs.Values.OrderBy(static x => x.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        var pt = new Table(vm);
                        pt["name"] = p.Name;
                        pt["type"] = IOPortUtility.ToTypeName(p.Type);
                        pt["mode"] = IOPortUtility.ToModeName(p.Mode);
                        inputs[idx++] = pt;
                    }
                    idx = 1;
                    foreach (var p in _boundEntity.IO.Outputs.Values.OrderBy(static x => x.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        var pt = new Table(vm);
                        pt["name"] = p.Name;
                        pt["type"] = IOPortUtility.ToTypeName(p.Type);
                        outputs[idx++] = pt;
                    }
                }
                root["inputs"] = inputs;
                root["outputs"] = outputs;
                return DynValue.NewTable(root);
            });

            tbl["subscribe"] = (Func<string, bool>)(channel =>
                _boundIoNetwork is not null && _boundEntity is not null && _boundEntity.IsAlive &&
                _boundIoNetwork.Subscribe(_boundEntity.EntityId, channel));

            tbl["unsubscribe"] = (Func<string, bool>)(channel =>
                _boundIoNetwork is not null && _boundEntity is not null && _boundEntity.IsAlive &&
                _boundIoNetwork.Unsubscribe(_boundEntity.EntityId, channel));

            tbl["publish"] = (Func<string, DynValue, DynValue, bool>)((channel, payload, opts) =>
            {
                if (_boundIoNetwork is null || _boundEntity is null || !_boundEntity.IsAlive)
                    return false;
                var (scope, range, includeSelf) = IONetworkManager.ParsePublishOptions(opts);
                // Sandboxed programs default to network scope; cap wireless range defensively if used
                return _boundIoNetwork.Publish(_boundEntity.EntityId, channel, IOValue.FromDynValue(payload), scope, MathF.Min(range, 128f), includeSelf);
            });
        });
    }

    public void DetachEntityIO()
    {
        if (_boundIoNetwork is not null)
        {
            _boundIoNetwork.OnInputChanged -= HandleEntityInputChanged;
            _boundIoNetwork.OnMessageReceived -= HandleEntityMessageReceived;
        }
        _boundIoNetwork = null;
        _boundEntity = null;
    }

    private void HandleEntityInputChanged(EntityNode entity, string portName, IOValue newValue, IOValue oldValue)
    {
        if (_disposed || !AutoDispatchIOEvents || !ReferenceEquals(entity, _boundEntity))
            return;
        if (Status == SandboxStatus.Error)
            return;
        if (HasFunction("on_input") || (_activeCoroutine is not null && Status == SandboxStatus.Yielded))
            Call("on_input", IOValue.FromString(portName), newValue, oldValue);
    }

    private void HandleEntityMessageReceived(EntityNode entity, IOMessage message)
    {
        if (_disposed || !AutoDispatchIOEvents || !ReferenceEquals(entity, _boundEntity))
            return;
        if (Status == SandboxStatus.Error)
            return;
        if (HasFunction("on_message") || (_activeCoroutine is not null && Status == SandboxStatus.Yielded))
            Call("on_message", IOValue.FromString(message.Channel), message.Payload, IOValue.FromString(message.SenderEntityId));
    }

    private SandboxRunResult MaybeDrainPendingCalls(SandboxRunResult result)
    {
        if (!result.Ok || result.Yielded || _activeCoroutine is not null || Status != SandboxStatus.Idle || _pendingCalls.Count == 0)
            return result;

        return DrainPendingCalls();
    }

    private SandboxRunResult DrainPendingCalls()
    {
        SandboxRunResult last = new(true, false, Status, 0);
        while (_activeCoroutine is null && Status == SandboxStatus.Idle && _pendingCalls.Count > 0)
        {
            var next = _pendingCalls.Dequeue();
            var fn = _vm.Globals.Get(next.FunctionName);
            if (fn.IsNil() || fn.Type != DataType.Function)
                continue;

            var luaArgs = new object[next.Args.Length];
            for (int i = 0; i < next.Args.Length; i++)
                luaArgs[i] = next.Args[i].ToDynValue(_vm);

            last = ExecuteChunkInCoroutine(fn, luaArgs);
            if (!last.Ok || last.Yielded)
                return last;
        }
        return last;
    }

    private SandboxRunResult ExecuteChunkInCoroutine(DynValue func, object[] args)
    {
        _activeCoroutine = _vm.CreateCoroutine(func).Coroutine;
        _activeCoroutine.AutoYieldCounter = Math.Max(100, _budget.InstructionsPerSlice);
        _activeCallSlices = 0;
        return ResumeActiveCoroutine(args);
    }

    private SandboxRunResult ResumeActiveCoroutine(object[] args)
    {
        if (_activeCoroutine is null)
            return new SandboxRunResult(true, false, Status, 0);

        Status = SandboxStatus.Running;
        long maxSlices = _budget.MaxInstructionsPerCall > 0
            ? Math.Max(1, (_budget.MaxInstructionsPerCall + _budget.InstructionsPerSlice - 1) / Math.Max(1, _budget.InstructionsPerSlice))
            : long.MaxValue;

        while (true)
        {
            _activeCallSlices++;
            _watchdog.BeginSlice();
            try
            {
                var result = args.Length > 0
                    ? _activeCoroutine.Resume(args)
                    : _activeCoroutine.Resume();
                args = [];
                _watchdog.EndSlice();

                if (_activeCoroutine.State == CoroutineState.ForceSuspended || result.Type == DataType.YieldRequest)
                {
                    if (_budget.CooperativePreemption)
                    {
                        if (_activeCallSlices >= maxSlices)
                        {
                            _activeCoroutine = null;
                            return RecordError($"Execution budget exceeded ({_budget.MaxInstructionsPerCall} instructions).");
                        }

                        Status = SandboxStatus.Yielded;
                        return new SandboxRunResult(true, true, Status, _activeCallSlices);
                    }

                    // Single-shot mode: allow up to maxSlices within one call, otherwise abort cleanly
                    if (_activeCallSlices >= maxSlices)
                    {
                        _activeCoroutine = null;
                        return RecordError($"Execution budget exceeded ({_budget.MaxInstructionsPerCall} instructions).");
                    }

                    continue;
                }

                if (_activeCoroutine.State == CoroutineState.Suspended)
                {
                    // Explicit coroutine.yield() inside cooperative script
                    if (_budget.CooperativePreemption)
                    {
                        Status = SandboxStatus.Yielded;
                        return new SandboxRunResult(true, true, Status, _activeCallSlices);
                    }
                    _activeCoroutine = null;
                    Status = SandboxStatus.Idle;
                    return new SandboxRunResult(true, false, Status, _activeCallSlices);
                }

                // Completed normally (Dead)
                _activeCoroutine = null;
                Status = SandboxStatus.Idle;
                return new SandboxRunResult(true, false, Status, _activeCallSlices);
            }
            catch (SandboxBudgetExceededException ex)
            {
                _watchdog.EndSlice();
                _activeCoroutine = null;
                return RecordError(ex.Message);
            }
            catch (ScriptRuntimeException ex)
            {
                _watchdog.EndSlice();
                _activeCoroutine = null;
                return RecordError(ex.DecoratedMessage ?? ex.Message);
            }
            catch (Exception ex)
            {
                _watchdog.EndSlice();
                _activeCoroutine = null;
                return RecordError(ex.Message);
            }
        }
    }

    private SandboxRunResult RecordError(string message)
    {
        _pendingCalls.Clear();
        Status = SandboxStatus.Error;
        LastError = message;
        AppendLog($"[ERROR] {message}");
        return new SandboxRunResult(false, false, Status, _activeCallSlices, message);
    }

    [LuaBindingGroup("Sandbox runtime", Scope = "sandbox")]
    [LuaBinding("print", "...:any", "void", "Write to sandbox log.")]
    [LuaBinding("clock", "", "number", "Get elapsed sandbox time in seconds.")]
    [LuaBinding("memory.get", "key:string", "any", "Get stored memory.")]
    [LuaBinding("memory.set", "key:string;value:any", "void", "Set or delete stored memory.")]
    [LuaBinding("memory.delete", "key:string", "boolean", "Delete stored memory.")]
    [LuaBinding("memory.clear", "", "void", "Clear stored memory.")]
    [LuaBinding("memory.count", "", "integer", "Count memory entries.")]
    [LuaBinding("memory.keys", "", "string[]", "List memory keys.")]
    private Script CreateFreshVm()
    {
        var vm = new Script(
            CoreModules.Preset_HardSandbox
            | CoreModules.ErrorHandling
            | CoreModules.Math
            | CoreModules.Bit32);
        vm.Options.DebugPrint = AppendLog;

        // Explicitly strip any dynamic loader / escape vectors if present
        vm.Globals["dofile"] = DynValue.Nil;
        vm.Globals["loadfile"] = DynValue.Nil;
        vm.Globals["load"] = DynValue.Nil;
        vm.Globals["loadstring"] = DynValue.Nil;
        vm.Globals["require"] = DynValue.Nil;
        vm.Globals["io"] = DynValue.Nil;
        vm.Globals["os"] = DynValue.Nil;
        vm.Globals["debug"] = DynValue.Nil;

        // Safe bounded print(...) routed to per-instance log ring buffer
        vm.Globals["print"] = (Action<CallbackArguments>)(cbArgs =>
        {
            var sb = new StringBuilder();
            for (int i = 0; i < cbArgs.Count; i++)
            {
                if (i > 0) sb.Append('\t');
                sb.Append(FormatLuaValue(cbArgs[i]));
                if (sb.Length > _budget.MaxLineLength)
                    break;
            }
            AppendLog(sb.ToString());
        });

        // Safe monotonic sandbox clock
        vm.Globals["clock"] = (Func<double>)(() => _clock.Elapsed.TotalSeconds);

        // Safe bounded persistent key-value memory store
        var mem = new Table(vm);
        mem["get"] = (Func<string, DynValue>)(key =>
        {
            if (string.IsNullOrWhiteSpace(key)) return DynValue.Nil;
            return _memory.TryGetValue(key.Trim(), out var v) ? v.ToDynValue(vm) : DynValue.Nil;
        });
        mem["set"] = (Action<string, DynValue>)((key, val) =>
        {
            if (string.IsNullOrWhiteSpace(key))
                throw new ScriptRuntimeException("memory.set requires a non-empty string key.");
            string k = key.Trim();
            if (k.Length > 64)
                throw new ScriptRuntimeException("memory.set key length exceeds limit (64).");

            if (val is null || val.IsNil())
            {
                _memory.Remove(k);
                return;
            }

            if (!_memory.ContainsKey(k) && _memory.Count >= _budget.MaxMemoryEntries)
                throw new ScriptRuntimeException($"memory entry limit exceeded ({_budget.MaxMemoryEntries}).");

            var ioVal = IOValue.FromDynValue(val, maxNodes: 512, maxBytes: _budget.MaxMemoryValueBytes);
            int estimatedBytes = EstimateIOValueBytes(ioVal);
            if (estimatedBytes > _budget.MaxMemoryValueBytes)
                throw new ScriptRuntimeException($"memory value size ({estimatedBytes} B) exceeds limit ({_budget.MaxMemoryValueBytes} B).");

            _memory[k] = ioVal;
        });
        mem["delete"] = (Func<string, bool>)(key => !string.IsNullOrWhiteSpace(key) && _memory.Remove(key.Trim()));
        mem["clear"] = (Action)(() => _memory.Clear());
        mem["count"] = (Func<int>)(() => _memory.Count);
        mem["keys"] = (Func<DynValue>)(() =>
        {
            var tbl = new Table(vm);
            int i = 1;
            foreach (var k in _memory.Keys.OrderBy(static s => s, StringComparer.Ordinal))
                tbl[i++] = k;
            return DynValue.NewTable(tbl);
        });
        vm.Globals["memory"] = DynValue.NewTable(mem);

        // Attach hard watchdog debugger to terminate non-yieldable infinite loops (e.g. inside pcall)
        vm.AttachDebugger(_watchdog);
        return vm;
    }

    private void InstallAllCapabilities()
    {
        foreach (var installer in _capabilityInstallers.Values)
            installer(_vm);
    }

    private static DynValue MarshalHostValueToSandbox(Script sandboxVm, LuaState hostLua, DynValue hostVal, int depth)
    {
        if (depth > 8 || hostVal is null || hostVal.IsNil())
            return DynValue.Nil;

        if (hostVal.Type == DataType.Function)
        {
            return DynValue.NewCallback((_, cbArgs) =>
            {
                var safeArgs = new object?[cbArgs.Count];
                for (int i = 0; i < cbArgs.Count; i++)
                    safeArgs[i] = IOValue.FromDynValue(cbArgs[i]).ToDynValue(hostLua.Global.Script);

                var hostRes = hostLua.CallCallback(hostVal, safeArgs);
                return IOValue.FromDynValue(hostRes).ToDynValue(sandboxVm);
            });
        }

        if (hostVal.Type == DataType.Table && hostVal.Table is not null)
        {
            var copy = new Table(sandboxVm);
            foreach (var pair in hostVal.Table.Pairs)
            {
                if (pair.Key.Type == DataType.String && !pair.Value.IsNil())
                    copy[pair.Key.String] = MarshalHostValueToSandbox(sandboxVm, hostLua, pair.Value, depth + 1);
            }
            return DynValue.NewTable(copy);
        }

        return IOValue.FromDynValue(hostVal).ToDynValue(sandboxVm);
    }

    private void AppendLog(string line)
    {
        string clean = line ?? string.Empty;
        if (clean.Length > _budget.MaxLineLength)
            clean = clean[.._budget.MaxLineLength] + "...";

        _logBuffer.Enqueue(clean);
        while (_logBuffer.Count > Math.Max(1, _budget.MaxLogLines))
            _logBuffer.Dequeue();

        OnLogAdded?.Invoke(clean);
    }

    private static string FormatLuaValue(DynValue v) => v.Type switch
    {
        DataType.Nil or DataType.Void => "nil",
        DataType.Boolean => v.Boolean ? "true" : "false",
        DataType.Number => v.Number.ToString("G", CultureInfo.InvariantCulture),
        DataType.String => v.String,
        DataType.Table => $"table({v.Table?.Length ?? 0})",
        DataType.Function => "function",
        _ => v.ToPrintString(),
    };

    private static int EstimateIOValueBytes(IOValue val) => val.Kind switch
    {
        IOValueKind.Nil => 4,
        IOValueKind.Boolean => 4,
        IOValueKind.Number => 8,
        IOValueKind.String => 16 + (val.StringValue.Length * 2),
        IOValueKind.Table => 32 + (val.TableEntries?.Sum(static kv => kv.Key.EstimatedByteSize + EstimateIOValueBytes(kv.Value)) ?? 0),
        _ => 16,
    };

    private void EnsureNotDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(RestrictedLuaInstance), $"Sandbox '{Id}' has been destroyed.");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        DetachEntityIO();
        _activeCoroutine = null;
        _pendingCalls.Clear();
        _memory.Clear();
        _logBuffer.Clear();
        _capabilityInstallers.Clear();
    }

    /// <summary>
    /// Minimal zero-overhead MoonSharp IDebugger watchdog.
    /// MoonSharp polls IsPauseRequested() inside its bytecode loop even across non-yieldable pcall() frames.
    /// When wall-clock time or hard step budget exceeds the slice guard, GetAction() throws
    /// SandboxBudgetExceededException (which pcall cannot catch), guaranteeing zero engine freezes.
    /// </summary>
    private sealed class WatchdogDebugger : IDebugger
    {
        private readonly int _maxSliceMs;
        private readonly long _maxHardChecks;
        private readonly Stopwatch _sw = new();
        private long _checks;
        private bool _active;

        public WatchdogDebugger(int maxSliceMs, long maxHardChecks)
        {
            _maxSliceMs = Math.Max(5, maxSliceMs);
            _maxHardChecks = Math.Max(10_000, maxHardChecks);
        }

        public void BeginSlice()
        {
            _checks = 0;
            _active = true;
            _sw.Restart();
        }

        public void EndSlice()
        {
            _active = false;
            _sw.Stop();
        }

        public DebuggerCaps GetDebuggerCaps() => 0;
        public void SetDebugService(DebugService debugService) { }
        public void SetSourceCode(SourceCode sourceCode) { }
        public void SetByteCode(string[] byteCode) { }

        public bool IsPauseRequested()
        {
            if (!_active)
                return false;

            _checks++;
            if (_checks > _maxHardChecks)
                return true;

            // Check wall clock periodically to keep hot-loop overhead minimal
            if ((_checks & 0xFF) == 0 && _sw.ElapsedMilliseconds >= _maxSliceMs)
                return true;

            return false;
        }

        public bool SignalRuntimeException(ScriptRuntimeException ex) => false;

        public DebuggerAction GetAction(int ip, SourceRef sourceref)
        {
            if (_active && (_checks > _maxHardChecks || _sw.ElapsedMilliseconds >= _maxSliceMs))
                throw new SandboxBudgetExceededException($"Execution budget exceeded (watchdog halted runaway script after {_sw.ElapsedMilliseconds}ms).");

            return new DebuggerAction { Action = DebuggerAction.ActionType.Run };
        }

        public void SignalExecutionEnded() { }
        public void Update(WatchType watchType, IEnumerable<WatchItem> items) { }
        public List<DynamicExpression> GetWatchItems() => [];
        public void RefreshBreakpoints(IEnumerable<SourceRef> refs) { }
    }
}
