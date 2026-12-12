using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MoonSharp.Interpreter;

namespace LunarRay;

/// <summary>Identifies the Lua API installed by a host method.</summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Constructor)]
internal sealed class LuaBindingGroupAttribute(string title) : Attribute
{
    public string Title { get; } = title;
    public string Scope { get; set; } = "host";
}

/// <summary>Describes a registered Lua function. Parameters use name:type, separated by semicolons.</summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Constructor, AllowMultiple = true)]
internal sealed class LuaBindingAttribute(string name, string parameters, string returns, string description) : Attribute
{
    public string Name { get; } = name;
    public string Parameters { get; } = parameters;
    public string Returns { get; } = returns;
    public string Description { get; } = description;
}

/// <summary>Records a userdata type registered by a host method.</summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Constructor, AllowMultiple = true)]
internal sealed class LuaBindingTypeAttribute(Type type) : Attribute
{
    public Type Type { get; } = type;
}

/// <summary>Overrides inferred userdata member documentation for dynamic Lua values.</summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Property)]
internal sealed class LuaMemberAttribute(string description) : Attribute
{
    public string Description { get; } = description;
    public string? Returns { get; set; }
}

/// <summary>Declares a reusable, named structured Lua table independent of CLR userdata.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
internal sealed class LuaTableSchemaAttribute(string name, string? description = null) : Attribute
{
    public string Name { get; } = name;
    public string Description { get; } = description ?? "";
    public string Scope { get; set; } = "host";
}

/// <summary>Declares one field of a named Lua table schema using LuaLS type syntax.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = true)]
internal sealed class LuaTableFieldAttribute(string name, string type) : Attribute
{
    public string Name { get; } = name;
    public string Type { get; } = type;
    public bool Optional { get; set; }
    public bool Nullable { get; set; }
    public string? Description { get; set; }
}

internal static class Bindings
{
    internal sealed record Parameter(string Name, string Type, bool Optional);
    internal sealed record Entry(string Name, string Description, Parameter[] Parameters, string Returns);
    internal sealed record Member(string Name, string Kind, string Type, Parameter[] Parameters, bool Writable, string Description);
    internal sealed record UserType(string Name, string ClrType, Member[] Members);
    internal sealed record Group(string Title, string Scope, string Owner, Entry[] Functions, UserType[] Types);
    internal sealed record SchemaField(string Name, string Type, string Description, bool Optional);
    internal sealed record TableSchema(string Name, string Description, SchemaField[] Fields);
    internal sealed record Catalog(int SchemaVersion, string AssemblyVersion, Group[] Groups,
        TableSchema[] Schemas, string[] Diagnostics);

    internal static Catalog Collect(string scope) => Collect(typeof(Bindings).Assembly, scope);

    internal static Catalog Collect(Assembly assembly, string scope)
    {
        var groups = new List<Group>();
        foreach (var type in assembly.GetTypes())
        {
            var members = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly).Cast<MethodBase>()
                .Concat(type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static));
            foreach (var member in members)
            {
                var group = member.GetCustomAttribute<LuaBindingGroupAttribute>();
                if (group is null || (scope != "all" && group.Scope != scope)) continue;
                var entries = member.GetCustomAttributes<LuaBindingAttribute>()
                    .Select(a => new Entry(a.Name, a.Description, ParseParameters(a.Parameters), a.Returns))
                    .OrderBy(e => e.Name, StringComparer.Ordinal).ToArray();
                var types = member.GetCustomAttributes<LuaBindingTypeAttribute>()
                    .Select(a => DescribeType(a.Type)).OrderBy(t => t.Name, StringComparer.Ordinal).ToArray();
                groups.Add(new Group(group.Title, group.Scope, $"{type.FullName}.{member.Name}", entries, types));
            }
        }

        var schemas = new List<TableSchema>();
        foreach (var type in assembly.GetTypes())
        {
            var schema = type.GetCustomAttribute<LuaTableSchemaAttribute>();
            if (schema is null || (scope != "all" && schema.Scope != scope)) continue;
            var fields = type.GetCustomAttributes<LuaTableFieldAttribute>()
                .OrderBy(f => f.Name, StringComparer.Ordinal)
                .Select(f => new SchemaField(f.Name,
                    f.Nullable && !f.Type.Contains("|nil", StringComparison.Ordinal) ? f.Type + "|nil" : f.Type,
                    f.Description ?? "", f.Optional)).ToArray();
            schemas.Add(new TableSchema(schema.Name, schema.Description ?? "", fields));
        }

        var orderedGroups = groups.OrderBy(g => g.Title, StringComparer.Ordinal)
            .ThenBy(g => g.Owner, StringComparer.Ordinal).ToArray();
        var orderedSchemas = schemas.OrderBy(s => s.Name, StringComparer.Ordinal).ToArray();
        var diagnostics = Diagnose(orderedGroups, orderedSchemas);
        return new Catalog(2, assembly.GetName().Version?.ToString() ?? "unknown",
            orderedGroups, orderedSchemas, diagnostics);
    }

    private static string[] Diagnose(Group[] groups, TableSchema[] schemas)
    {
        var diagnostics = new List<string>();
        foreach (var duplicate in schemas.GroupBy(s => s.Name, StringComparer.Ordinal).Where(g => g.Count() > 1))
            diagnostics.Add($"Duplicate Lua table schema '{duplicate.Key}'.");
        foreach (var schema in schemas)
        {
            if (string.IsNullOrWhiteSpace(schema.Name))
                diagnostics.Add("Lua table schema has an empty name.");
            foreach (var duplicate in schema.Fields.GroupBy(f => f.Name, StringComparer.Ordinal).Where(g => g.Count() > 1))
                diagnostics.Add($"Duplicate field '{duplicate.Key}' in Lua table schema '{schema.Name}'.");
            foreach (var field in schema.Fields.Where(f => string.IsNullOrWhiteSpace(f.Name) || string.IsNullOrWhiteSpace(f.Type)))
                diagnostics.Add($"Field in Lua table schema '{schema.Name}' has an empty name or type.");
        }

        var known = new HashSet<string>(schemas.Select(s => s.Name), StringComparer.Ordinal);
        foreach (var type in groups.SelectMany(g => g.Types)) known.Add(type.Name);
        var referenced = schemas.SelectMany(s => s.Fields.SelectMany(f => TypeReferences(f.Type)))
            .Concat(groups.SelectMany(g => g.Functions.SelectMany(e =>
                TypeReferences(e.Returns).Concat(e.Parameters.SelectMany(p => TypeReferences(p.Type))))));
        foreach (var reference in referenced.Where(r => !known.Contains(r)).Distinct(StringComparer.Ordinal)
                     .OrderBy(r => r, StringComparer.Ordinal))
            diagnostics.Add($"Unresolved Lua type reference '{reference}'.");
        return diagnostics.OrderBy(d => d, StringComparer.Ordinal).ToArray();
    }

    private static IEnumerable<string> TypeReferences(string type)
    {
        // Quoted string-literal unions such as 'Top'|'Bottom' are values, not type names.
        string unquoted = Regex.Replace(type, @"'[^']*'|""[^""]*""", "");
        foreach (Match match in Regex.Matches(unquoted, @"\b[A-Z][A-Za-z0-9_]*\b"))
            yield return match.Value;
    }

    private static Parameter[] ParseParameters(string spec) => spec.Split(';', StringSplitOptions.RemoveEmptyEntries)
        .Select(part =>
        {
            var pair = part.Split(':', 2);
            string name = pair[0];
            bool optional = name.EndsWith('?');
            return new Parameter(name.TrimEnd('?'), pair.Length == 2 ? pair[1] : "any", optional);
        }).ToArray();

    private static UserType DescribeType(Type type)
    {
        var members = new List<Member>();
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            if (property.GetCustomAttribute<MoonSharpHiddenAttribute>() != null || property.GetIndexParameters().Length != 0) continue;
            var metadata = property.GetCustomAttribute<LuaMemberAttribute>();
            members.Add(new Member(property.Name, "property", metadata?.Returns ?? LuaType(property.PropertyType), [], property.SetMethod?.IsPublic == true, metadata?.Description ?? $"{type.Name} {property.Name}."));
        }
        foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
        {
            if (method.IsSpecialName || method.GetCustomAttribute<MoonSharpHiddenAttribute>() != null || method.Name == nameof(ToString)
                || method.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false)
                || method.GetParameters().Any(p => p.ParameterType.IsByRef)) continue;
            var pars = method.GetParameters()
                .Where(p => p.ParameterType != typeof(Script) && p.ParameterType != typeof(ScriptExecutionContext))
                .Select(p => new Parameter(p.ParameterType == typeof(CallbackArguments) || p.GetCustomAttribute<ParamArrayAttribute>() != null ? "..." : p.Name ?? "arg", p.GetCustomAttribute<ParamArrayAttribute>() != null ? LuaType(p.ParameterType.GetElementType()!) : LuaType(p.ParameterType), p.IsOptional)).ToArray();
            // MoonSharp passes these framework arguments implicitly; the callback receives the Lua arguments.
            if (type.Name == "LuaLeaseToken" && method.Name == "Use")
                pars = [new Parameter("fn", "function", false), new Parameter("...", "any", false)];
            var metadata = method.GetCustomAttribute<LuaMemberAttribute>();
            members.Add(new Member(method.Name, "method", metadata?.Returns ?? LuaType(method.ReturnType), pars, false, metadata?.Description ?? $"{method.Name} on {type.Name}."));
        }
        return new UserType(type.Name, type.FullName ?? type.Name, members.OrderBy(m => m.Name, StringComparer.Ordinal).ToArray());
    }

    private static string LuaType(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type);
        if (underlying != null) return LuaType(underlying) + "|nil";
        if (type == typeof(void)) return "void";
        if (type == typeof(bool)) return "boolean";
        if (type == typeof(string) || type.IsEnum) return "string";
        if (type.IsPrimitive || type == typeof(decimal)) return "number";
        if (type == typeof(DynValue) || type == typeof(object) || type == typeof(CallbackArguments)) return "any";
        if (type == typeof(Table)) return "table";
        if (type.IsArray) return LuaType(type.GetElementType()!) + "[]";
        return type.Name;
    }

    private static string Comment(string text) => text.Replace('\r', ' ').Replace('\n', ' ').Trim();

    internal static string LuaLs(Catalog catalog)
    {
        var b = new StringBuilder("---@meta\n-- Generated by LunarRay. Do not edit.\n\n");
        var entries = catalog.Groups.SelectMany(g => g.Functions).GroupBy(e => e.Name, StringComparer.Ordinal).Select(g => g.First()).ToArray();
        var namespaces = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            var parts = e.Name.Split('.');
            for (int i = 1; i < parts.Length; i++) namespaces.Add(string.Join('.', parts.Take(i)));
        }
        foreach (string ns in namespaces.OrderBy(n => n.Count(c => c == '.')).ThenBy(n => n, StringComparer.Ordinal))
            b.Append(ns).Append(" = ").Append(ns).Append(" or {}\n");
        b.AppendLine();
        foreach (var schema in catalog.Schemas)
        {
            if (schema.Description.Length > 0)
                b.Append("--- ").AppendLine(Comment(schema.Description));
            b.Append("---@class ").AppendLine(schema.Name);
            foreach (var field in schema.Fields)
            {
                b.Append("---@field ").Append(field.Name).Append(field.Optional ? "? " : " ").Append(field.Type);
                if (field.Description.Length > 0)
                    b.Append(' ').Append(Comment(field.Description));
                b.AppendLine();
            }
            b.AppendLine();
        }
        foreach (var e in entries.OrderBy(e => e.Name, StringComparer.Ordinal))
        {
            b.Append("--- ").AppendLine(e.Description);
            foreach (var p in e.Parameters) b.Append("---@param ").Append(p.Name).Append(p.Optional ? "? " : " ").AppendLine(p.Type);
            if (e.Returns != "void") b.Append("---@return ").AppendLine(e.Returns);
            b.Append("function ").Append(e.Name).Append('(').Append(string.Join(", ", e.Parameters.Select(p => p.Name))).AppendLine(") end\n");
        }
        foreach (var t in catalog.Groups.SelectMany(g => g.Types).GroupBy(t => t.ClrType).Select(g => g.First()).OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            b.Append("---@class ").AppendLine(t.Name);
            foreach (var p in t.Members.Where(m => m.Kind == "property")) b.Append("---@field ").Append(p.Name).Append(' ').AppendLine(p.Type);
            b.Append("local ").Append(t.Name).AppendLine(" = {}\n");
            foreach (var m in t.Members.Where(m => m.Kind == "method"))
            {
                b.Append("--- ").AppendLine(m.Description);
                foreach (var p in m.Parameters) b.Append("---@param ").Append(p.Name).Append(p.Optional ? "? " : " ").AppendLine(p.Type);
                if (m.Type != "void") b.Append("---@return ").AppendLine(m.Type);
                b.Append("function ").Append(t.Name).Append(':').Append(m.Name).Append('(').Append(string.Join(", ", m.Parameters.Select(p => p.Name))).AppendLine(") end\n");
            }
        }
        return b.ToString();
    }

    internal static string ToJson(Catalog catalog) => JsonSerializer.Serialize(catalog,
        new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

    /// <summary>Handles the headless export before engine settings, graphics or Lua are initialized.</summary>
    public static bool TryHandleCli(string[] args)
    {
        int i = Array.FindIndex(args, a => a.Equals("--lua-bindings", StringComparison.OrdinalIgnoreCase));
        if (i < 0) return false;
        try
        {
            if (i + 1 >= args.Length || (args[i + 1] != "json" && args[i + 1] != "luals"))
                throw new ArgumentException("Usage: --lua-bindings <json|luals> [--out <file>] [--binding-scope <host|sandbox|all>]");
            string format = args[i + 1], scope = "host";
            string output = format == "json" ? "LunarRay.bindings.json" : "LunarRay.d.lua";
            for (int n = 0; n < args.Length; n++)
            {
                if (args[n] == "--out" || args[n] == "--binding-scope")
                {
                    if (++n >= args.Length || args[n].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException("Missing option value.");
                    if (args[n - 1] == "--out") output = args[n]; else scope = args[n];
                }
            }
            if (scope is not ("host" or "sandbox" or "all")) throw new ArgumentException("Scope must be host, sandbox, or all.");
            var catalog = Collect(scope);
            if (catalog.Diagnostics.Length > 0)
                throw new ArgumentException("Invalid Lua binding metadata: " + string.Join(" ", catalog.Diagnostics));
            string text = format == "json" ? ToJson(catalog) : LuaLs(catalog);
            File.WriteAllText(output, text, new UTF8Encoding(false));
            Console.WriteLine($"Wrote {format} bindings to {Path.GetFullPath(output)} ({scope}).");
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(ex.Message);
            Environment.ExitCode = 1;
        }
        return true;
    }
}
