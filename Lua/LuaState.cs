// LuaState.cs - Namespace-aware manager
// Lost Moon - Community-Driven Lua Scripting API (MIT)

using System.Diagnostics;
using MoonSharp.Interpreter;
using MoonSharp.Interpreter.Loaders;
using LunarRay.Exceptions;
using LunarRay.FileSystem;
using LunarRay.Lua;

using Logger = LunarRay.Logger;

namespace LunarRay.Lua;

internal class LuaConfig { public required string pluginPath { get; set; } public required string[] modulePaths { get; set; } }

/// <summary>
/// Resolves Lua require() calls against the mounted 'scripts' VFS first,
/// falling back to the filesystem loader so game init.lua can cleanly require modules.
/// </summary>
internal sealed class VfsAwareScriptLoader : FileSystemScriptLoader
{
    public override bool ScriptFileExists(string name)
    {
        if (TryResolveVfsPath(name, out _))
            return true;
        return base.ScriptFileExists(name);
    }

    public override object LoadFile(string file, Table globalContext)
    {
        if (TryResolveVfsPath(file, out var resolved))
        {
            var vfs = LuaFSBinder.UseVFS("scripts");
            if (vfs is not null)
                return vfs.ReadAllText(resolved);
        }

        return base.LoadFile(file, globalContext);
    }

    private static bool TryResolveVfsPath(string rawName, out string vfsRelativePath)
    {
        vfsRelativePath = string.Empty;
        if (string.IsNullOrWhiteSpace(rawName))
            return false;

        var vfs = LuaFSBinder.UseVFS("scripts");
        if (vfs is null)
            return false;

        string normalized = rawName.Replace('\\', '/').TrimStart('/');
        if (normalized.StartsWith("scripts/", StringComparison.OrdinalIgnoreCase))
            normalized = normalized["scripts/".Length..];

        if (vfs.Exists(normalized))
        {
            vfsRelativePath = normalized;
            return true;
        }

        string dotted = normalized.Replace('.', '/');
        if (vfs.Exists(dotted + ".lua"))
        {
            vfsRelativePath = dotted + ".lua";
            return true;
        }

        if (vfs.Exists(dotted + "/init.lua"))
        {
            vfsRelativePath = dotted + "/init.lua";
            return true;
        }

        return false;
    }
}

public class LuaState : IDisposable
{
    private Script? _script;
    private readonly object _syncRoot = new();
    private readonly Logger _logger = new("LuaState");

    private readonly Dictionary<string, LuaNamespace> _namespaces = new();
    private readonly Dictionary<string, object?> _sharedContext = new(); // cross-namespace shared store
    private readonly Dictionary<string, DynValue> _loadedModules = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DynValue> _loadedScripts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<IDisposable> _disposables = new();
    private readonly Dictionary<string, List<IDisposable>> _namespaceDisposables = new();
    private string? _resourceNamespace;

    internal IDisposable OwnNamespaceResources(string name)
    {
        var previous = _resourceNamespace;
        _resourceNamespace = name;
        return new ResourceNamespaceScope(this, previous);
    }

    private sealed class ResourceNamespaceScope(LuaState state, string? previous) : IDisposable
    {
        public void Dispose() => state._resourceNamespace = previous;
    }
    private bool _disposed;
    private readonly LuaExecutionSide _baseExecutionSide;
    private readonly List<ExecutionSideLease> _executionSides = new();

    public LuaExecutionSide ExecutionSide => _executionSides.Count > 0 ? _executionSides[^1].Side : _baseExecutionSide;

    /// <summary>Scope a VM's execution side to a network runtime, restoring its prior context on teardown.</summary>
    public IDisposable UseExecutionSide(LuaExecutionSide side)
    {
        EnsureNotDisposed();
        EnsureLuaOnMainThread();
        if (!Enum.IsDefined(side)) throw new ArgumentOutOfRangeException(nameof(side));
        var lease = new ExecutionSideLease(this, side);
        _executionSides.Add(lease);
        return lease;
    }

    private sealed class ExecutionSideLease(LuaState state, LuaExecutionSide side) : IDisposable
    {
        public LuaExecutionSide Side { get; } = side;
        public void Dispose() => state._executionSides.Remove(this);
    }

    private const string DefaultNamespaceName = "global";
    public LuaNamespace Global => GetNamespace(DefaultNamespaceName);

    private readonly HashSet<Type> _registeredTypes = new();
    public IList<string> ModulePaths { get; }
    public string? FileSystemRoot { get; set; }
    public event Action<string>? OnScriptReloaded;

    [LuaBindingGroup("Lua runtime")]
    [LuaBinding("Script.LoadScript", "path:string", "any", "load script.")]
    [LuaBinding("Script.ReloadScript", "path:string", "any", "reload script.")]
    [LuaBinding("Script.LoadScriptFolder", "path:string;recursive?:boolean|nil", "any", "load script folder.")]
    [LuaBinding("Log.OnMessage", "fn:function", "function", "on message.")]
    [LuaBinding("LogWarning", "message:string", "void", "log warning.")]
    [LuaBinding("LogError", "message:string", "void", "log error.")]
    [LuaBinding("LogDebug", "message:string", "void", "log debug.")]
    [LuaBinding("print", "...:any", "void", "Write to the engine log.")]
    [LuaBinding("require", "module:string", "any", "require.")]
    [LuaBinding("ExpandString", "template:string;substitutions:table|function", "string", "Expand $name and ${name} placeholders from a table or resolver function; unresolved placeholders stay verbatim.")]
    [LuaBinding("ServerOnly", "fn:function", "function", "Wrap a local function to run only on the server side; skipped calls return no values and log at debug level.")]
    [LuaBinding("ClientOnly", "fn:function", "function", "Wrap a local function to run only on the client side; standalone worlds allow both sides.")]
    public LuaState(IEnumerable<string>? modulePaths = null, string? filesystemRoot = null, LuaExecutionSide executionSide = LuaExecutionSide.Standalone)
    {
        if (!Enum.IsDefined(executionSide)) throw new ArgumentOutOfRangeException(nameof(executionSide));
        _baseExecutionSide = executionSide;
        ModulePaths = modulePaths?.ToList() ?? new List<string> { "?/init.lua", "?.lua", "scripts/?/init.lua", "scripts/?.lua" };
        FileSystemRoot = filesystemRoot ?? Path.Combine(AppContext.BaseDirectory, "Scripts");

        _script = new Script(CoreModules.Preset_SoftSandbox | CoreModules.LoadMethods)
        {
            Options =
                {
                    DebugPrint = s => _logger.LogInfo("LuaState", s),
                    ScriptLoader = new VfsAwareScriptLoader { ModulePaths = ModulePaths.ToArray() }
                }
        };

        _script.Globals["LogWarning"] = (Action<string>)(s => _logger.LogWarning("LuaState", s));
        _script.Globals["LogError"] = (Action<string>)(s => _logger.LogError("LuaState", s));
        _script.Globals["LogDebug"] = (Action<string>)(s => _logger.LogDebug("LuaState", s));

        // Initialize default global namespace
        var globalNs = GetNamespace(DefaultNamespaceName);
        // Lua tail calls preserve varargs, nils, multiple results, errors and coroutine yields.
        var sideWrapperFactory = _script.DoString("return function(fn, allowed) return function(...) if allowed() then return fn(...) end end end");
        void BindSideWrapper(string name, LuaExecutionSide required)
        {
            _script.Globals.Set(name, DynValue.NewCallback((_, args) =>
            {
                if (args.Count != 1 || args[0].Type is not (DataType.Function or DataType.ClrFunction))
                    throw new ScriptRuntimeException($"{name} expects one function.");
                var allowed = DynValue.NewCallback((_, _) =>
                {
                    bool run = (ExecutionSide & required) != 0;
                    if (!run) _logger.LogDebug($"{name}: skipped call in {ExecutionSide} context.");
                    return DynValue.NewBoolean(run);
                });
                return _script.Call(sideWrapperFactory, args[0], allowed);
            }));
        }
        BindSideWrapper("ServerOnly", LuaExecutionSide.Server);
        BindSideWrapper("ClientOnly", LuaExecutionSide.Client);

        // VFS-aware require() executing modules inside Global.Env so required scripts see World/Tasks/FS/Assets
        _script.Globals["require"] = (Func<string, DynValue>)(moduleName =>
        {
            if (string.IsNullOrWhiteSpace(moduleName))
                throw new ScriptRuntimeException("require() expects a non-empty module name.");

            string key = moduleName.Trim();
            if (_loadedModules.TryGetValue(key, out var cached))
                return cached;

            if (_script.Options.ScriptLoader is not ScriptLoaderBase loader || !loader.ScriptFileExists(key))
                throw new ScriptRuntimeException($"module '{key}' not found in scripts VFS or module paths.");

            object loaded = loader.LoadFile(key, globalNs.Globals);
            string? source = loaded as string;
            if (source is null && loaded is Stream stream)
            {
                using var reader = new StreamReader(stream);
                source = reader.ReadToEnd();
            }

            if (source is null)
                throw new ScriptRuntimeException($"module '{key}' could not be read as Lua source.");

            var result = globalNs.DoString(source, $"require:{key}");
            var stored = result.IsNil() ? DynValue.True : result;
            _loadedModules[key] = stored;
            return stored;
        });

        // CryEngine-style Script.* VFS loader & hot-reload helpers
        RegisterFunction("Script.LoadScript", new Func<string, DynValue>(LoadScriptFromVfs));
        RegisterFunction("Script.ReloadScript", new Func<string, DynValue>(ReloadScriptFromVfs));
        RegisterFunction("Script.LoadScriptFolder", new Func<string, bool?, DynValue>(LoadScriptFolderFromVfs));

        RegisterFunction("ExpandString", new Func<DynValue, DynValue, DynValue>((template, substitutions) =>
        {
            string text = template.Type switch
            {
                DataType.String => template.String,
                DataType.Number => template.ToPrintString(),
                _ => throw new ScriptRuntimeException($"ExpandString expects a string template, got {template.Type}."),
            };
            return DynValue.NewString(LuaStringExpander.Expand(_script!, text, substitutions));
        }));

        // Live Log.OnMessage(fn) listener for in-game consoles and debug overlays
        RegisterFunction("Log.OnMessage", new Func<DynValue, DynValue>(fn =>
        {
            if (fn is null || fn.Type != DataType.Function)
                throw new ScriptRuntimeException("Log.OnMessage expects a function callback(level, source, message).");

            var closure = fn.Function;
            string? owner = _resourceNamespace;
            bool active = true;
            var sub = Logger.Subscribe((level, source, message) =>
            {
                if (_disposed || !active) return;
                void Deliver()
                {
                    if (_disposed || !active) return;
                    try
                    {
                        using var scope = owner is null ? null : OwnNamespaceResources(owner);
                        closure.Call(level.ToString().ToLowerInvariant(), source, message);
                    }
                    catch { /* Never recurse on log listener errors */ }
                }

                if (LuaMainThread.IsMainThread) Deliver();
                else LuaMainThread.Post(Deliver);
            });

            var owned = new SubscriptionLease(sub, () => active = false);
            var resources = owner is null ? _disposables : _namespaceDisposables.GetValueOrDefault(owner);
            if (resources is null)
                _namespaceDisposables[owner!] = resources = new List<IDisposable>();
            resources.Add(owned);
            return DynValue.NewCallback((_, _) =>
            {
                owned.Dispose();
                resources.Remove(owned);
                return DynValue.Nil;
            });
        }));
    }

    private sealed class SubscriptionLease(IDisposable subscription, Action deactivate) : IDisposable
    {
        public void Dispose() { deactivate(); subscription.Dispose(); }
    }

    /// <summary>Executes a Lua file from the 'scripts' VFS once (returns cached result if already loaded).</summary>
    public DynValue LoadScriptFromVfs(string scriptPath)
    {
        EnsureNotDisposed();
        if (string.IsNullOrWhiteSpace(scriptPath))
            throw new ScriptRuntimeException("Script.LoadScript expects a non-empty path.");

        string normalized = NormalizeScriptVfsPath(scriptPath);
        if (_loadedScripts.TryGetValue(normalized, out var cached))
            return cached;

        return ExecuteScriptFromVfs(normalized, isReload: false);
    }

    /// <summary>Re-reads and executes a Lua file from the 'scripts' VFS, invalidating matching require() caches.</summary>
    public DynValue ReloadScriptFromVfs(string scriptPath)
    {
        EnsureNotDisposed();
        if (string.IsNullOrWhiteSpace(scriptPath))
            throw new ScriptRuntimeException("Script.ReloadScript expects a non-empty path.");

        string normalized = NormalizeScriptVfsPath(scriptPath);
        InvalidateModuleCachesForPath(normalized);
        return ExecuteScriptFromVfs(normalized, isReload: true);
    }

    /// <summary>
    /// Deterministically loads/reloads every .lua script inside a folder of the 'scripts' VFS.
    /// Returns a Lua table { count = N, loaded = { ... }, errors = { ... } }.
    /// </summary>
    public DynValue LoadScriptFolderFromVfs(string folderPath, bool? recursive = true)
    {
        EnsureNotDisposed();
        var vfs = LuaFSBinder.UseVFS("scripts");
        var script = _script!;
        var resultTbl = new Table(script);
        var loadedTbl = new Table(script);
        var errorsTbl = new Table(script);
        resultTbl["count"] = 0;
        resultTbl["loaded"] = loadedTbl;
        resultTbl["errors"] = errorsTbl;

        if (vfs is null || string.IsNullOrWhiteSpace(folderPath))
            return DynValue.NewTable(resultTbl);

        string prefix = NormalizeScriptVfsPath(folderPath).TrimEnd('/');
        if (prefix.EndsWith(".lua", StringComparison.OrdinalIgnoreCase))
            prefix = prefix[..^4];

        bool includeSubfolders = recursive ?? true;
        var files = vfs.List(prefix)
            .Select(static p => p.Replace('\\', '/').TrimStart('/'))
            .Where(p => p.EndsWith(".lua", StringComparison.OrdinalIgnoreCase))
            .Where(p =>
            {
                if (includeSubfolders) return true;
                string rel = p.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase)
                    ? p[(prefix.Length + 1)..]
                    : p;
                return !rel.Contains('/');
            })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        int loadedIdx = 1;
        int errorIdx = 1;
        for (int i = 0; i < files.Length; i++)
        {
            string file = files[i];
            try
            {
                InvalidateModuleCachesForPath(file);
                ExecuteScriptFromVfs(file, isReload: true);
                loadedTbl[loadedIdx++] = file;
            }
            catch (Exception ex)
            {
                string msg = ex is ScriptRuntimeException sre ? sre.DecoratedMessage : ex.Message;
                _logger.LogError($"Script.LoadScriptFolder('{folderPath}') failed on '{file}': {msg}");
                var errEntry = new Table(script) { ["path"] = file, ["error"] = msg };
                errorsTbl[errorIdx++] = errEntry;
            }
        }

        resultTbl["count"] = loadedIdx - 1;
        return DynValue.NewTable(resultTbl);
    }

    private DynValue ExecuteScriptFromVfs(string normalizedPath, bool isReload)
    {
        var vfs = LuaFSBinder.UseVFS("scripts");
        string resolved = normalizedPath;
        if (vfs is null || !vfs.Exists(resolved))
        {
            if (vfs is not null && !resolved.EndsWith(".lua", StringComparison.OrdinalIgnoreCase))
            {
                if (vfs.Exists(resolved + ".lua"))
                    resolved += ".lua";
                else if (vfs.Exists(resolved + "/init.lua"))
                    resolved += "/init.lua";
            }
        }

        if (vfs is null || !vfs.Exists(resolved))
            throw new ScriptRuntimeException($"Script '{normalizedPath}' not found in 'scripts' VFS.");

        string source = vfs.ReadAllText(resolved);
        var result = Global.DoString(source, $"Scripts/{resolved}");
        var stored = result.IsNil() ? DynValue.True : result;
        _loadedScripts[normalizedPath] = stored;
        _loadedScripts[resolved] = stored;
        if (isReload)
            OnScriptReloaded?.Invoke(resolved);
        return result;
    }

    private void InvalidateModuleCachesForPath(string normalizedPath)
    {
        _loadedScripts.Remove(normalizedPath);
        string noExt = normalizedPath.EndsWith(".lua", StringComparison.OrdinalIgnoreCase)
            ? normalizedPath[..^4]
            : normalizedPath;
        string dotted = noExt.Replace('/', '.');
        _loadedModules.Remove(normalizedPath);
        _loadedModules.Remove(noExt);
        _loadedModules.Remove(dotted);
        if (noExt.EndsWith("/init", StringComparison.OrdinalIgnoreCase))
        {
            string dir = noExt[..^5];
            _loadedModules.Remove(dir);
            _loadedModules.Remove(dir.Replace('/', '.'));
        }
    }

    private static string NormalizeScriptVfsPath(string raw)
    {
        string p = raw.Trim().Replace('\\', '/').TrimStart('/');
        if (p.StartsWith("scripts/", StringComparison.OrdinalIgnoreCase))
            p = p["scripts/".Length..];
        return p;
    }

    // ---- Namespaces ---------------------------------------------------
    public LuaNamespace GetNamespace(string name = DefaultNamespaceName)
    {
        EnsureNotDisposed(); EnsureLuaOnMainThread();
        lock (_syncRoot)
        {
            if (_namespaces.TryGetValue(name, out var ns))
                return ns;

            var main = ScriptOrThrow();
            // Create a shared context table (metatable backed) once
            var shared = EnsureSharedContextTable(main);

            // Whitelist: expose all globals by __index to main.Globals (and Global.Globals for non-default namespaces
            // so isolated prefab/block/entity namespaces can read engine APIs registered via RegisterFunction).
            var container = LuaScriptContainer.FromString("return true", main, shared, name);
            var globals = container.Env;
            if (!string.Equals(name, DefaultNamespaceName, StringComparison.Ordinal))
            {
                var globalEnv = GetNamespace(DefaultNamespaceName).Globals;
                globals.MetaTable = new Table(main) { ["__index"] = globalEnv };
            }

            var sub = new LuaNamespace(name, main, globals, container);
            _namespaces[name] = sub;
            main.Globals[name] = DynValue.NewTable(globals);

            InjectSharedContext(sub); // provide `context` table
            return sub;
        }
    }

    public bool TryGetNamespace(string name, out LuaNamespace ns)
    {
        lock (_syncRoot)
            return _namespaces.TryGetValue(name, out ns!);
    }

    /// <summary>Number of live script namespaces currently registered on this VM.</summary>
    public int NamespaceCount
    {
        get { lock (_syncRoot) return _namespaces.Count; }
    }

    /// <summary>
    /// Unregisters a namespace and its global handle. Session-owned namespaces (such as player
    /// controller environments) call this when the session ends so script globals and callbacks do
    /// not accumulate for the lifetime of the world host. Safe to call for names that are not
    /// registered; the shared default namespace is never removed.
    /// </summary>
    public bool RemoveNamespace(string name)
    {
        EnsureNotDisposed();
        EnsureLuaOnMainThread();
        if (string.IsNullOrWhiteSpace(name)
            || string.Equals(name, DefaultNamespaceName, StringComparison.Ordinal))
            return false;

        lock (_syncRoot)
        {
            if (!_namespaces.Remove(name, out var ns))
                return false;

            if (_namespaceDisposables.Remove(name, out var resources))
                foreach (var resource in resources.ToArray()) resource.Dispose();

            var main = ScriptOrThrow();
            var registered = main.Globals.Get(name);
            if (registered.Type == DataType.Table && ReferenceEquals(registered.Table, ns.Globals))
                main.Globals.Set(name, DynValue.Nil);
            return true;
        }
    }

    public LuaNamespaceScope UseNamespace(string name, out LuaNamespace ns)
    {
        ns = GetNamespace(name);
        return new LuaNamespaceScope(ns);
    }

    // ---- State-level forwards for method helpers ---------------------
    public bool IsFunction(string name, string nsName = DefaultNamespaceName)
        => GetNamespace(nsName).IsFunction(name);

    public bool IsMethod(string name, string nsName = DefaultNamespaceName)
        => GetNamespace(nsName).IsMethod(name);

    public DynValue CallMethod(string name, string nsName = DefaultNamespaceName, params object[] args)
        => GetNamespace(nsName).CallMethod(name, args);

    public T CallMethod<T>(string name, string nsName = DefaultNamespaceName, params object[] args)
        => GetNamespace(nsName).CallMethod<T>(name, args);

    public bool TryCallMethod(string name, out DynValue result, string nsName = DefaultNamespaceName, params object[] args)
        => GetNamespace(nsName).TryCallMethod(name, out result, args);

    // --- Namespaced Get/Set (non-throwing Get) --------------------------

    /// <summary>
    /// Tries to get any namespaced value (function, table, number, etc) from Script.Globals.
    /// Dotted path is resolved from globals, e.g. "ns.player.health".
    /// Returns true if found and not nil.
    /// </summary>
    public bool TryGetValue(string name, out DynValue value)
    {
        EnsureNotDisposed();
        lock (_syncRoot)
        {
            value = DynValue.Nil;
            if (!TryResolveOwnerAndKey(name, out var owner, out var key)) return false;
            return TryGetWithMeta(owner!, key!, out value) && !value.IsNil();
        }
    }

    /// <summary>
    /// Tries to get any namespaced value and convert it to the specified type.
    /// Returns true if found and conversion succeeded.
    /// </summary>
    public bool TryGetValue<T>(string name, out T value)
    {
        value = default!;
        if (!TryGetValue(name, out var dv) || dv.IsNil()) return false;
        try { value = dv.ToObject<T>(); return true; } catch { return false; }
    }

    /// <summary>
    /// Gets any namespaced value. Returns DynValue.Nil if not found.
    /// </summary>
    public DynValue GetValue(string name)
    {
        EnsureNotDisposed();
        lock (_syncRoot)
        {
            return TryGetValue(name, out var dv) ? dv : DynValue.Nil;
        }
    }

    /// <summary>
    /// Gets any namespaced value and converts it to the specified type.
    /// Returns defaultValue if not found or conversion fails.
    /// </summary>
    public T GetValueOrDefault<T>(string name, T defaultValue = default!)
        => TryGetValue<T>(name, out var v) ? v : defaultValue;

    /// <summary>
    /// Sets any namespaced value, creating intermediate tables as needed.
    /// </summary>
    public void SetValue(string name, DynValue value)
    {
        EnsureNotDisposed();
        lock (_syncRoot)
        {
            SetInNamespace(name, value);
        }
    }

    /// <summary>
    /// Sets any namespaced value from a C# object, creating intermediate tables as needed.
    /// </summary>
    public void SetValue(string name, object? value)
    {
        EnsureNotDisposed();
        lock (_syncRoot)
        {
            var dyn = value == null ? DynValue.Nil : DynValue.FromObject(ScriptOrThrow(), value);
            SetInNamespace(name, dyn);
        }
    }

    // ---- Script/file execution ---------------------------------------
    public void LoadFile(string path, string nsName = DefaultNamespaceName)
    {
        EnsureNotDisposed(); EnsureLuaOnMainThread();
        if (!File.Exists(path)) throw new LuaScriptErrorException($"File '{path}' not found.");

        lock (_syncRoot)
        {
            try
            {
                var ns = GetNamespace(nsName);
                ns.DoFile(path);
                OnScriptReloaded?.Invoke(path);
            }
            catch (InterpreterException ex) { throw WrapException(ex, path); }
        }
    }

    public DynValue Execute(string code, string nsName = DefaultNamespaceName)
    {
        EnsureNotDisposed();
        lock (_syncRoot)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var ns = GetNamespace(nsName);
                return ns.DoString(code, moduleName: "LuaCode");
            }
            catch (InterpreterException ex) { throw WrapException(ex); }
            finally { sw.Stop(); _logger.LogDebug($"Lua exec ({nsName}) took {sw.ElapsedMilliseconds}ms"); }
        }
    }

    public T Execute<T>(string code, string nsName = DefaultNamespaceName) => ConvertDyn<T>(Execute(code, nsName));

    public DynValue CallFunction(string name, string nsName = DefaultNamespaceName, params object[] args)
    {
        EnsureNotDisposed();
        var ns = GetNamespace(nsName);
        lock (_syncRoot)
        {
            var fn = ns.GetValue(name);
            if (fn.Type != DataType.Function) throw new LuaFunctionNotFoundException(name);
            try { return ns.Script.Call(fn, args); }
            catch (ScriptRuntimeException ex) { throw new LuaScriptExecutionException(ex.DecoratedMessage, ex); }
        }
    }

    public T CallFunction<T>(string name, string nsName = DefaultNamespaceName, params object[] args)
        => ConvertDyn<T>(CallFunction(name, nsName, args));

    public void RegisterFunction(string name, Delegate del, string nsName = DefaultNamespaceName)
    {
        EnsureNotDisposed();
        var ns = GetNamespace(nsName);
        lock (_syncRoot)
        {
            ns.SetValue(name, DynValue.NewCallback((ctx, args) =>
            {
                try
                {
                    var paramInfos = del.Method.GetParameters();
                    var csArgs = new object?[paramInfos.Length];
                    for (int i = 0; i < paramInfos.Length; i++)
                    {
                        var pt = paramInfos[i].ParameterType;
                        if (i < args.Count)
                        {
                            var dv = args[i];
                            if (pt == typeof(DynValue)) csArgs[i] = dv;
                            else if (pt == typeof(Closure)) csArgs[i] = dv.Function ?? throw new ArgumentException($"Expected closure for param {i} of '{del.Method.Name}'.");
                            else if (dv.IsNil()) csArgs[i] = paramInfos[i].HasDefaultValue ? paramInfos[i].DefaultValue : null;
                            else csArgs[i] = dv.ToObject(pt);
                        }
                        else if (paramInfos[i].HasDefaultValue)
                        {
                            csArgs[i] = paramInfos[i].DefaultValue;
                        }
                        else if (pt == typeof(DynValue))
                        {
                            csArgs[i] = DynValue.Nil;
                        }
                        else if (!pt.IsValueType || Nullable.GetUnderlyingType(pt) is not null)
                        {
                            csArgs[i] = null;
                        }
                        else
                        {
                            csArgs[i] = Activator.CreateInstance(pt);
                        }
                    }
                    var result = del.DynamicInvoke(csArgs);
                    return result switch { DynValue dyn => dyn, null => DynValue.Nil, _ => DynValue.FromObject(ns.Script, result) };
                }
                catch (System.Reflection.TargetInvocationException tie) when (tie.InnerException is ScriptRuntimeException sre)
                {
                    throw sre;
                }
                catch (ScriptRuntimeException)
                {
                    throw;
                }
                catch (Exception ex) { _logger.LogError($"Lua callback '{name}' failed: {ex.Message}"); return DynValue.Nil; }
            }));
        }
    }

    public void RegisterType<T>()
    {
        EnsureNotDisposed();
        lock (_syncRoot)
        {
            if (_registeredTypes.Add(typeof(T)))
                UserData.RegisterType<T>();
        }
    }

    // ---- Shared context injection -----------------------------------
    private void InjectSharedContext(LuaNamespace ns)
    {
        var S = ns.Script;
        var ctx = EnsureSharedContextTable(S);
        var mt = ctx.MetaTable ?? new Table(S);

        // __index(owner, key)
        mt.Set("__index", DynValue.NewCallback((c, a) =>
        {
            if (a.Count < 2) return DynValue.Nil;
            var key = a[1].CastToString();
            lock (_sharedContext)
            {
                if (key == null || !_sharedContext.TryGetValue(key, out var obj) || obj == null)
                    return DynValue.Nil;
                return DynValue.FromObject(S, obj);
            }
        }));

        // __newindex(owner, key, value)
        mt.Set("__newindex", DynValue.NewCallback((c, a) =>
        {
            if (a.Count < 3) return DynValue.Nil;
            var key = a[1].CastToString();
            var val = a[2];
            lock (_sharedContext)
            {
                if (key != null) _sharedContext[key] = val.ToObject<object?>();
            }
            return DynValue.Nil;
        }));

        ctx.MetaTable = mt;
        S.Globals.Set("context", DynValue.NewTable(ctx));
    }

    private Table EnsureSharedContextTable(Script S)
    {
        var existing = S.Globals.Get("context");
        if (existing.Type == DataType.Table && existing.Table != null)
            return existing.Table;

        var ctx = new Table(S);
        var mt = new Table(S);

        mt.Set("__index", DynValue.NewCallback((c, a) =>
        {
            if (a.Count < 2) return DynValue.Nil;
            var key = a[1].CastToString();
            lock (_sharedContext)
            {
                if (key == null || !_sharedContext.TryGetValue(key, out var obj) || obj == null)
                    return DynValue.Nil;
                return DynValue.FromObject(S, obj);
            }
        }));

        mt.Set("__newindex", DynValue.NewCallback((c, a) =>
        {
            if (a.Count < 3) return DynValue.Nil;
            var key = a[1].CastToString();
            var val = a[2];
            lock (_sharedContext)
            {
                if (key != null) _sharedContext[key] = val.ToObject<object?>();
            }
            return DynValue.Nil;
        }));

        ctx.MetaTable = mt;
        S.Globals.Set("context", DynValue.NewTable(ctx));
        return ctx;
    }

    // ---- Utilities ----------------------------------------------------
    private static T ConvertDyn<T>(DynValue dv)
    {
        try { return dv.IsNil() ? default! : dv.ToObject<T>(); }
        catch { return default!; }
    }

    private static LuaException WrapException(InterpreterException ex, string? path = null)
    {
        var msg = path == null ? ex.DecoratedMessage : $"Error in '{path}': {ex.DecoratedMessage}";
        return ex switch
        {
            SyntaxErrorException => new LuaScriptSyntaxErrorException(msg, ex),
            ScriptRuntimeException => new LuaScriptRuntimeException(msg, ex),
            _ => new LuaScriptErrorException(msg, ex)
        };
    }

    private void EnsureNotDisposed() { if (_disposed || _script is null) throw new ObjectDisposedException(nameof(LuaState)); }
    private void EnsureLuaOnMainThread() { LuaMainThread.EnsureMainThread(); }
    private Script ScriptOrThrow() { EnsureLuaOnMainThread(); return _script ?? throw new ObjectDisposedException(nameof(LuaState)); }

    // ---------- Helpers for namespaced Get/Set ----------
    private bool TryResolveOwnerAndKey(string dotted, out Table? owner, out string? key)
    {
        owner = null; key = null;
        if (string.IsNullOrWhiteSpace(dotted)) return false;
        var parts = dotted.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;
        var tbl = ScriptOrThrow().Globals;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            var dv = tbl.Get(parts[i]);
            if (dv.Type != DataType.Table || dv.Table == null) return false;
            tbl = dv.Table;
        }
        owner = tbl;
        key = parts[^1];
        return true;
    }

    private static bool TryGetWithMeta(Table owner, string key, out DynValue value)
    {
        value = owner.Get(key);
        if (!value.IsNil()) return true;
        var mt = owner.MetaTable;
        if (mt != null)
        {
            var idx = mt.Get("__index");
            if (idx.Type == DataType.Table && idx.Table != null)
            {
                var v2 = idx.Table.Get(key);
                if (!v2.IsNil()) { value = v2; return true; }
            }
        }
        return false;
    }

    private void SetInNamespace(string dotted, DynValue value)
    {
        var parts = dotted.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return;
        var S = ScriptOrThrow();
        var tbl = S.Globals;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            var next = tbl.Get(parts[i]).Table;
            if (next == null)
            {
                next = new Table(S);
                tbl.Set(parts[i], DynValue.NewTable(next));
            }
            tbl = next;
        }
        tbl.Set(parts[^1], value);
    }

    /// <summary>Creates a fresh MoonSharp Lua table owned by this LuaState's underlying Script VM.</summary>
    public Table CreateTable()
    {
        var S = ScriptOrThrow();
        return new Table(S);
    }

    /// <summary>Invokes a Lua DynValue function safely with arbitrary arguments.</summary>
    public DynValue CallCallback(DynValue fn, params object?[] args)
    {
        if (fn is null || fn.Type != DataType.Function)
            return DynValue.Nil;
        var S = ScriptOrThrow();
        return S.Call(fn, args);
    }

    /// <summary>Attach a runtime resource to this VM's lifetime.</summary>
    public void OwnResource(IDisposable resource)
    {
        EnsureNotDisposed();
        EnsureLuaOnMainThread();
        ArgumentNullException.ThrowIfNull(resource);
        _disposables.Add(resource);
    }

    public void Dispose()
    {
        if (_disposed) return;
        List<Exception> errors = [];
        lock (_syncRoot)
        {
            for (int i = _disposables.Count - 1; i >= 0; i--)
            {
                try { _disposables[i].Dispose(); }
                catch (Exception ex) { errors.Add(ex); }
            }
            _disposables.Clear();
            foreach (var resources in _namespaceDisposables.Values)
                foreach (var resource in resources.ToArray())
                    try { resource.Dispose(); } catch (Exception ex) { errors.Add(ex); }
            _namespaceDisposables.Clear();
            _executionSides.Clear();
            _loadedModules.Clear();
            _loadedScripts.Clear();
            _script = null;
            _namespaces.Clear();
            _disposed = true;
            GC.SuppressFinalize(this);
        }
        if (errors.Count > 0) throw new AggregateException("Lua resource cleanup failed.", errors);
    }
}

public sealed class LuaNamespace
{
    public string Name { get; }
    public Script Script { get; }
    public Table Globals { get; }
    private readonly LuaScriptContainer _container;

    public LuaNamespace(string name, Script script, Table globals, LuaScriptContainer container)
    {
        Name = name;
        Script = script;
        Globals = globals;
        _container = container;
    }

    public DynValue DoString(string code, string? moduleName = null)
        => Script.DoString(code, Globals, moduleName ?? Name);

    public DynValue DoFile(string path)
        => Script.DoFile(path, Globals);

    public DynValue GetValue(string dotted)
    {
        if (string.IsNullOrWhiteSpace(dotted)) return DynValue.Nil;
        var parts = dotted.Split('.');
        var tbl = Globals;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            var dv = tbl.Get(parts[i]);
            if (dv.Type != DataType.Table || dv.Table == null) return DynValue.Nil;
            tbl = dv.Table;
        }
        return tbl.Get(parts[^1]);
    }

    public bool TryGetValue(string dotted, out DynValue value)
    {
        value = DynValue.Nil;
        if (string.IsNullOrWhiteSpace(dotted)) return false;
        var parts = dotted.Split('.');
        var tbl = Globals;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            var dv = tbl.Get(parts[i]);
            if (dv.Type != DataType.Table || dv.Table == null) return false;
            tbl = dv.Table;
        }
        // try direct and __index table
        value = tbl.Get(parts[^1]);
        if (!value.IsNil()) return true;
        var mt = tbl.MetaTable;
        if (mt != null)
        {
            var idx = mt.Get("__index");
            if (idx.Type == DataType.Table && idx.Table != null)
            {
                var v2 = idx.Table.Get(parts[^1]);
                if (!v2.IsNil()) { value = v2; return true; }
            }
        }
        return false;
    }

    public bool TryGetValue<T>(string dotted, out T value)
    {
        value = default!;
        return TryGetValue(dotted, out var dv) && !dv.IsNil() && TryToObject(dv, out value);
    }

    public T GetValueOrDefault<T>(string dotted, T defaultValue = default!)
        => TryGetValue<T>(dotted, out var v) ? v : defaultValue;

    private static bool TryToObject<T>(DynValue dv, out T value)
    {
        try { value = dv.ToObject<T>(); return true; } catch { value = default!; return false; }
    }

    public void SetValue(string dotted, object? value)
    {
        var parts = dotted.Split('.');
        var tbl = Globals;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            var nxt = tbl.Get(parts[i]).Table;
            if (nxt == null)
            {
                nxt = new Table(Script);
                tbl.Set(parts[i], DynValue.NewTable(nxt));
            }
            tbl = nxt;
        }
        var dyn = value is DynValue d ? d : DynValue.FromObject(Script, value);
        tbl.Set(parts[^1], dyn);
    }

    public bool IsFunction(string name) => GetValue(name).Type == DataType.Function;

    public bool IsMethod(string name)
    {
        var (self, fn) = ResolveMethod(name);
        return self != null && fn.Type == DataType.Function;
    }

    public DynValue CallMethod(string name, params object[] args)
    {
        var (self, fn) = ResolveMethod(name);
        if (self == null || fn.Type != DataType.Function) throw new LuaFunctionNotFoundException(name);
        var callArgs = new object[1 + args.Length];
        callArgs[0] = DynValue.NewTable(self);
        Array.Copy(args, 0, callArgs, 1, args.Length);
        return Script.Call(fn, callArgs);
    }

    public T CallMethod<T>(string name, params object[] args) => CallMethod(name, args).ToObject<T>();

    public bool TryCallMethod(string name, out DynValue result, params object[] args)
    {
        try { result = CallMethod(name, args); return true; }
        catch { result = DynValue.Nil; return false; }
    }

    private (Table? self, DynValue fn) ResolveMethod(string dotted)
    {
        if (string.IsNullOrWhiteSpace(dotted)) return (null, DynValue.Nil);
        var parts = dotted.Split('.');
        var tbl = Globals;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            var dv = tbl.Get(parts[i]);
            if (dv.Type != DataType.Table || dv.Table == null) return (null, DynValue.Nil);
            tbl = dv.Table;
        }
        return (tbl, tbl.Get(parts[^1]));
    }
}

public readonly struct LuaNamespaceScope : IDisposable
{
    public LuaNamespace Namespace { get; }
    public LuaNamespaceScope(LuaNamespace ns) { Namespace = ns; }
    public void Dispose() { }
}
