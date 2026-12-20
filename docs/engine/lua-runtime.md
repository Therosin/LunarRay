---
title: Lua runtime
description: Namespaces, environments, main-thread enforcement, node script binding and binding guidelines.
---

# Lua runtime

## Exporting binding metadata

The executable can export its compiled binding metadata without opening a window or
initializing the game. Run these commands from a directory where you can write files:

```sh
LunarRay --lua-bindings luals --out LunarRay.d.lua
LunarRay --lua-bindings json --out LunarRay.bindings.json
```

Put the LuaLS file in the Lua workspace, or add it to the language server's library
paths. JSON uses a versioned schema with groups, owners, functions, parameter types,
return types and registered userdata members. The default scope is `host`; use
`--binding-scope sandbox` for the restricted VM, or `all` for both. The two VMs have
different globals, so prefer separate LuaLS files when editing sandbox programs.

Maintain the repeatable `[LuaBinding]` attributes on the owning `[LuaBindingGroup]`
method when changing a Lua registration. Add `[LuaBindingType(typeof(...))]` for
registered userdata; its public members are reflected from the compiled type. The
parameter format is `name:type;optional?:type`, and return types use LuaLS syntax.
For example:

```csharp
[LuaBindingGroup("Example")]
[LuaBinding("Example.Ping", "name:string", "boolean", "Check a named target.")]
public void BindLua(LuaState lua) { /* register Example.Ping */ }
```

`DynValue` is recorded as `any` unless a narrower shape is specified. Attributes are
maintained alongside the registrations; adding a runtime binding without its metadata
will not automatically add it to either export. On userdata methods, use
`[LuaMember("description", Parameters = "opts?:MyOptions|nil")]` when a
`DynValue` parameter has a known Lua shape. Its parameter syntax is the same as
`LuaBinding`, and the exporter validates references to declared schemas.
Registered userdata methods marked with MoonSharp's `__call` metamethod also
produce a callable LuaLS `---@overload fun(...)` and a corresponding JSON operator entry.

Use `[LuaMember("...", OmitMethod = true)]` to leave the CLR method name out of
the JSON and LuaLS catalogs while preserving runtime access. For example,
`LuaAnimationBuilder.Invoke` implements `__call`. The catalogs describe
`anim(target, opts)` and omit the explicit `Invoke` method. Use
`[MoonSharpHidden]` when a member must also be inaccessible to Lua at runtime.

## Declaring structured table types

Structured Lua tables are declared with attributes on a marker class; no CLR userdata
type is required. Field types use LuaLS syntax, so unions, arrays, references to other
declared names and optional or nullable values all work:

```csharp
[LuaTableSchema("RaycastOptions", "Raycast filters; both are true when omitted.")]
[LuaTableField("includeTerrain", "boolean", Optional = true, Description = "Include terrain hits.")]
[LuaTableField("includeEntities", "boolean", Optional = true)]
internal static class RaycastOptionsSchema { }

[LuaTableSchema("RaycastHit", "A successful terrain or entity raycast hit.")]
[LuaTableField("kind", "'terrain'|'entity'")]
[LuaTableField("entity", "EntityLuaHandle", Optional = true, Nullable = true)]
[LuaTableField("path", "integer[]", Optional = true)]
internal static class RaycastHitSchema { }
```

Reference a schema from a binding by name, adding `|nil` for a nullable result:

```csharp
[LuaBinding("World.RaycastFromCamera",
    "maxDist?:number|nil;opts?:RaycastOptions|nil", "RaycastHit|nil", "raycast from camera.")]
```

Both exporters include the declarations: JSON gains a `schemas` array and LuaLS gains
`---@class` / `---@field` blocks. `Optional = true` adds `?` to the field name,
`Nullable = true` appends `|nil` to the type, and descriptions appear on the field.
Duplicate schema or field names, names that shadow an exported userdata type, and
unresolved type references fail the export with a diagnostic instead of silently
emitting a broken stub. References are checked in schema fields, `LuaBinding` parameters
and returns, and explicit `LuaMember(Returns = ...)` overrides; quoted literals such as
`'terrain'|'entity'` are treated as values, not type names. Schemas follow the same
`--binding-scope` filter as functions; set `Scope = "sandbox"` on `[LuaTableSchema]`
for restricted-VM tables. The attributes are not inherited, so subclassing a marker
class does not declare the schema twice. Keep `any` for values whose shape is
genuinely dynamic.

LunarRay uses a single **main-thread Lua VM** (`LuaState`) with **per-script /
per-system environments** (`LuaScriptContainer`, exposed as namespaces).

## Runtime model

- `LuaMainThread` is the safety gate for all Lua work.
- `LuaState` owns one MoonSharp `Script` and manages namespaces (`LuaNamespace`).
- Each namespace is backed by a `LuaScriptContainer.Env` table (`_ENV`-style isolation)
  with `__index -> vm.Globals`.
- A shared `context` table is injected through the container, so namespaces can exchange
  runtime state safely.
- `require()` is VFS-aware: it resolves against the `scripts` mount first, then the
  configured filesystem module paths, and executes the module inside the global
  namespace so it can see engine bindings.

```csharp
var ns = lua.GetNamespace("my_system");
ns.DoString("count = 1");
lua.RegisterFunction("MyApi.Ping", () => { /* ... */ }, "my_system");
```

Dotted names create intermediate tables on demand. Two namespaces can share a name and
see the same values; different names are isolated except through VM globals and the
injected context.

## Main-thread rules

- Lua must execute on the marked main thread (`LuaMainThread.MarkMainThread()`).
- Background systems must not call Lua directly.
- Background work posts callbacks with `LuaMainThread.Post(...)`.
- The loop drains queued work every frame with `LuaMainThread.RunQueued()` before node
  update.

```csharp
LuaMainThread.Post(() => ns.CallFunction("on_data", payload));
```

`TaskManager.BindLua` follows exactly this pattern: timers run on the scheduler, then
post the Lua call.

## Script containers

`LuaScriptContainer` wraps `(name, vm, env)` and provides dotted get/set/call:

```csharp
var c = LuaScriptContainer.FromString(code, vm, sharedCtx, "inline");
c.SetValue("this", node);
c.CallFunction("ready", node);
```

`FromFile` / `FromString` create an `_ENV` table whose `__index` is `vm.Globals`,
optionally restricted by a whitelist. This is how content scripts can use engine globals
but not leak their locals into other scripts.

## Namespace API

`LuaState`:

| Member | Purpose |
|---|---|
| `Global` | Default namespace |
| `GetNamespace(name)` / `TryGetNamespace` | Acquire a namespace |
| `UseNamespace(name, out ns)` | Scoped helper |
| `LoadFile(path, ns)` / `Execute(code, ns)` | Run code |
| `RegisterFunction(name, delegate, ns?)` | Bind a callable |
| `RegisterType<T>()` | Expose a CLR type as userdata |
| `IsFunction` / `IsMethod` / `CallMethod` / `CallFunction` | Dispatch |
| `TryGetValue` / `GetValue` / `SetValue` | Dotted state access |
| `LoadScriptFromVfs` / `ReloadScriptFromVfs` / `LoadScriptFolderFromVfs` | Script.* implementation |
| `Dispose` | Tear down subscriptions and the VM |

`LuaNamespace` exposes `DoString`, `DoFile`, `GetValue`, `SetValue`, `IsFunction`,
`CallMethod`, and typed variants.

## Node lifecycle binding

`Node.AttachLuaScript<T>(state, scriptPathOrCode, isFile, namespaceName)` wires Lua
callbacks by name:

| Hook | Signature |
|---|---|
| `ready` | `(this)` |
| `update` | `(this, dt)` |
| `fixed_update` | `(this, dt)` |
| `late_update` | `(this, dt)` |
| `draw` | `(this, dt)` |
| `on_enable` | `(this)` |
| `on_disable` | `(this)` |
| `exit_tree` | `(this)` |
| `shutdown` | `(this)` |

The node binds `this` into the namespace and caches whether each function exists at
attach time, so dispatch is cheap. Scene nodes (`Node`, `Node3D`) are
`[MoonSharpUserData]`; their properties and lifecycle methods are visible to scripts.

The **player controller is different**: `PlayerScriptHost` compiles a script into its own
namespace and calls `on_init(player)` once and `on_update(player, input, dt)` once per fixed
movement step (on the client for prediction and on the server for authority). Controllers
may also implement `on_capture_state` / `on_restore_state` for reconciliation replay.
See [Player API](/lua/player).

## Async / task integration

`Tasks.*` run timers on the scheduler thread and marshal calls back through
`LuaMainThread.Post`. Use the same pattern for any threaded subsystem:

1. Do heavy work off-thread.
2. Post Lua-facing callbacks/data application to the main thread.
3. Apply scene/Lua mutations only during the main-thread drain/update.

`TaskManager.EnqueueBackground(Action)` exists for deterministic generation/meshing work
and must not touch GPU or Lua state.

## Binding guidelines for moddability

- Bind stable, namespaced APIs (`World.*`, `Assets.*`, `FS.*`, `Tasks.*`).
- Prefer data DTOs or `[MoonSharpUserData]` types over exposing raw internals.
- Keep mod-facing contracts versioned and additive.
- Keep deterministic gameplay logic in C# core where it must not be broken; use Lua for
  orchestration, rules, content behaviour and tooling.
- Return values that Lua can consume: primitives, tables, handles with methods.
- Catch exceptions at the boundary; a bad handler must not crash the frame.

## Sandbox

`LuaState` creates the VM with:

```csharp
CoreModules.Preset_SoftSandbox | CoreModules.LoadMethods
```

`print` goes to `DebugPrint`; `load` is available; file/OS access is not. Expose files
through `FS` and `Assets` instead.

## Debugging

- `engine.toml`: `debug = true`, `log_level = "debug"`.
- `Log.OnMessage(fn)` mirrors engine logs into Lua (the console uses it).
- MoonSharp exceptions carry a decorated message with the script name and line.
- Lua errors in timers are swallowed by `Tasks` (see [Timers](/lua/tasks)) — wrap
  development code in `pcall` when in doubt.

