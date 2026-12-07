using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using MoonSharp.Interpreter;
using LunarRay.FileSystem;
using LunarRay.Lua;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;
using Tomlyn;
using Tomlyn.Model;
using LunarRay.Core.World.Content;

namespace LunarRay.Assets;

/// <summary>
/// Generic asset loader with pluggable format handlers (by extension).
/// Defaults:
///  - .yml/.yaml: YamlDotNet deserializer into requested type T
///  - .txt/.json: UTF8 string
///  - fallback: byte[]
/// </summary>
public static class AssetLoader
{
    private static string _vfsName = "assets";
    private static readonly Dictionary<string, Func<string, byte[], Type, object?>> _loaders = new(StringComparer.OrdinalIgnoreCase);
    private static bool _initialized;

    private static VirtualFileSystem? VFS => LuaFSBinder.GetMountedVFS(_vfsName);
    internal static VirtualFileSystem? MountedFileSystem => VFS;

    public static void SetVFS(string name)
    {
        if (!string.IsNullOrWhiteSpace(name)) _vfsName = name;
    }

    // Register a loader for an extension (e.g., ".yml").
    public static void RegisterFormat(string extension, Func<string, byte[], Type, object?> loader)
    {
        if (string.IsNullOrWhiteSpace(extension)) throw new ArgumentException("extension");
        if (loader == null) throw new ArgumentNullException(nameof(loader));
        if (!extension.StartsWith('.')) extension = "." + extension;
        _loaders[extension] = loader;
    }

    public static bool Exists(string vpath) => VFS?.Exists(vpath) == true;
    public static IEnumerable<string> List(string? prefix = null) => VFS?.EnumerateFiles(prefix) ?? Enumerable.Empty<string>();
    public static string ReadAllText(string vpath) => VFS?.ReadAllText(vpath) ?? string.Empty;
    public static byte[] ReadAllBytes(string vpath) => VFS?.ReadAllBytes(vpath) ?? Array.Empty<byte>();

    public static T? Load<T>(string vpath)
    {
        EnsureInit();
        var vfs = VFS ?? throw new InvalidOperationException("Assets VFS not mounted");
        var data = vfs.ReadAllBytes(vpath);
        var ext = System.IO.Path.GetExtension(vpath);
        if (!string.IsNullOrEmpty(ext) && _loaders.TryGetValue(ext, out var loader))
        {
            var obj = loader(vpath, data, typeof(T));
            return (T?)obj;
        }
        // default fallbacks
        if (typeof(T) == typeof(string))
            return (T)(object)Encoding.UTF8.GetString(data);
        if (typeof(T) == typeof(byte[]))
            return (T)(object)data;
        throw new NotSupportedException($"No loader registered for extension '{ext}' and no fallback for type {typeof(T).Name}");
    }

    // --------- built-in YAML loader ---------
    private static readonly IDeserializer _yaml = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .WithTypeConverter(new TextureSourceSpecYamlConverter())
        .IgnoreUnmatchedProperties()
        .Build();

    private static void EnsureInit()
    {
        if (_initialized) return;
        // YAML: deserialize to requested type
        RegisterFormat(".yml", (path, bytes, type) => _yaml.Deserialize(new System.IO.StringReader(Encoding.UTF8.GetString(bytes)), type));
        RegisterFormat(".yaml", (path, bytes, type) => _yaml.Deserialize(new System.IO.StringReader(Encoding.UTF8.GetString(bytes)), type));
        // JSON: use System.Text.Json; when T is object, produce plain graph
        RegisterFormat(".json", (p, b, t) =>
        {
            var s = Encoding.UTF8.GetString(b);
            if (t == typeof(object))
            {
                using var doc = JsonDocument.Parse(s);
                return JsonToPlain(doc.RootElement);
            }
            return JsonSerializer.Deserialize(s, t);
        });
        // TOML: use Tomlyn; when T is object, produce plain graph
        RegisterFormat(".toml", (p, b, t) =>
        {
            var s = Encoding.UTF8.GetString(b);
            if (t == typeof(object))
            {
                var doc = Toml.Parse(s).ToModel();
                return TomlToPlain(doc);
            }
            var model = Toml.Parse(s).ToModel();
            var plain = TomlToPlain(model);
            return ConvertPlainToType(plain, t);
        });
        // Text defaults
        RegisterFormat(".txt", (p, b, t) => Encoding.UTF8.GetString(b));
        _initialized = true;
    }

    // ----- convenience typed loaders -----
    public static T? LoadYaml<T>(string vpath) => Load<T>(vpath);
    public static T? LoadJson<T>(string vpath) => Load<T>(vpath);
    public static T? LoadToml<T>(string vpath) => Load<T>(vpath);

    public static object? LoadYaml(string vpath) => Load<object>(vpath);
    public static object? LoadJson(string vpath) => Load<object>(vpath);
    public static object? LoadToml(string vpath) => Load<object>(vpath);

    // ----- converters to plain CLR graphs -----
    private static object? JsonToPlain(JsonElement el)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Null: return null;
            case JsonValueKind.False: return false;
            case JsonValueKind.True: return true;
            case JsonValueKind.String: return el.GetString();
            case JsonValueKind.Number:
                if (el.TryGetInt64(out var li)) return li;
                if (el.TryGetDouble(out var d)) return d;
                return el.GetRawText();
            case JsonValueKind.Array:
                var list = new List<object?>();
                foreach (var item in el.EnumerateArray()) list.Add(JsonToPlain(item));
                return list;
            case JsonValueKind.Object:
                var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in el.EnumerateObject()) dict[prop.Name] = JsonToPlain(prop.Value);
                return dict;
            default:
                return el.GetRawText();
        }
    }

    private static object? TomlToPlain(object? obj)
    {
        switch (obj)
        {
            case null: return null;
            case TomlTable table:
            {
                var d = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in table)
                    d[kv.Key] = TomlToPlain(kv.Value);
                return d;
            }
            case TomlTableArray tarray:
            {
                var list = new List<object?>();
                foreach (var t in tarray) list.Add(TomlToPlain(t));
                return list;
            }
            case TomlArray arr:
            {
                var list = new List<object?>();
                foreach (var v in arr) list.Add(TomlToPlain(v));
                return list;
            }
            default:
                return obj;
        }
    }

    private static object? ConvertPlainToType(object? plain, Type t)
    {
        if (t == typeof(object)) return plain;
        var json = JsonSerializer.Serialize(plain);
        return JsonSerializer.Deserialize(json, t);
    }

    // ---------------- Lua binder (generic) ----------------
    [LuaBindingGroup("Assets")]
    [LuaBinding("Assets.SetVFS", "name:string", "void", "set vfs.")]
    [LuaBinding("Assets.List", "prefix?:string|nil", "string[]", "list.")]
    [LuaBinding("Assets.ReadAllText", "path:string", "string", "read all text.")]
    [LuaBinding("Assets.LoadYaml", "path:string", "any", "load yaml.")]
    [LuaBinding("Assets.LoadJson", "path:string", "any", "load json.")]
    [LuaBinding("Assets.LoadToml", "path:string", "any", "load toml.")]
    [LuaBinding("Assets.LoadYamlInto", "path:string;target:string", "boolean", "load yaml into.")]
    [LuaBinding("Assets.LoadJsonInto", "path:string;target:string", "boolean", "load json into.")]
    [LuaBinding("Assets.LoadTomlInto", "path:string;target:string", "boolean", "load toml into.")]
    [LuaBinding("Assets.ToLua", "dv:any", "any", "to lua.")]
    public static bool BindLua(LuaState lua)
    {
        try
        {
            lua.RegisterFunction("Assets.SetVFS", new Action<string>(SetVFS));
            lua.RegisterFunction("Assets.List", new Func<string?, DynValue>(prefix =>
            {
                var tbl = lua.CreateTable();
                int idx = 1;
                foreach (var entry in List(prefix))
                    tbl[idx++] = entry;
                return DynValue.NewTable(tbl);
            }));
            lua.RegisterFunction("Assets.ReadAllText", new Func<string, string>(ReadAllText));
            // Return native Lua tables when possible
            lua.RegisterFunction("Assets.LoadYaml", new Func<string, DynValue>(path => ToLuaDyn(lua, LoadYaml(path))));
            lua.RegisterFunction("Assets.LoadJson", new Func<string, DynValue>(path => ToLuaDyn(lua, LoadJson(path))));
            lua.RegisterFunction("Assets.LoadToml", new Func<string, DynValue>(path => ToLuaDyn(lua, LoadToml(path))));
            // into-path helpers using LuaState.SetValue with native tables
            lua.RegisterFunction("Assets.LoadYamlInto", new Func<string, string, bool>((path, target) => { var dv = ToLuaDyn(lua, LoadYaml(path)); lua.SetValue(target, dv); return true; }));
            lua.RegisterFunction("Assets.LoadJsonInto", new Func<string, string, bool>((path, target) => { var dv = ToLuaDyn(lua, LoadJson(path)); lua.SetValue(target, dv); return true; }));
            lua.RegisterFunction("Assets.LoadTomlInto", new Func<string, string, bool>((path, target) => { var dv = ToLuaDyn(lua, LoadToml(path)); lua.SetValue(target, dv); return true; }));
            // Convert any CLR object (userdata/dictionary/list) to a Lua table/value
            lua.RegisterFunction("Assets.ToLua", new Func<DynValue, DynValue>(dv =>
            {
                var ns = lua.GetNamespace();
                var S = ns.Script;
                if (dv.Type == DataType.Table || dv.Type == DataType.String || dv.Type == DataType.Number || dv.Type == DataType.Boolean || dv.Type == DataType.Nil)
                    return dv;
                try
                {
                    var obj = dv.ToObject();
                    return ToLuaDyn(S, obj);
                }
                catch { return dv; }
            }));
            return true;
        }
        catch { return false; }
    }

    // Convert plain CLR graph (Dictionary/List/primitives) to Lua DynValue/Table
    private static DynValue ToLuaDyn(LuaState lua, object? obj)
    {
        var ns = lua.GetNamespace();
        var script = ns.Script;
        return ToLuaDyn(script, obj);
    }

    private static DynValue ToLuaDyn(Script script, object? obj)
    {
        if (obj == null) return DynValue.Nil;
        if (obj is DynValue dv) return dv;
        if (obj is Table tbl) return DynValue.NewTable(tbl);
        if (obj is IDictionary<string, object?> dict)
        {
            var t = new Table(script);
            foreach (var kv in dict)
            {
                var v = ToLuaDyn(script, kv.Value);
                t.Set(kv.Key, v);
            }
            return DynValue.NewTable(t);
        }
        if (obj is System.Collections.IDictionary ndict)
        {
            var t = new Table(script);
            foreach (System.Collections.DictionaryEntry kv in ndict)
            {
                var key = kv.Key?.ToString() ?? "";
                var v = ToLuaDyn(script, kv.Value);
                t.Set(key, v);
            }
            return DynValue.NewTable(t);
        }
        if (obj is System.Collections.IEnumerable en && obj is not string)
        {
            var t = new Table(script);
            int i = 1; // Lua-style 1-based arrays
            foreach (var it in en)
            {
                var v = ToLuaDyn(script, it);
                t.Set(i++, v);
            }
            return DynValue.NewTable(t);
        }
        return DynValue.FromObject(script, obj);
    }
}
