using LunarRay.Core.World;
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Core.Materials;

/// <summary>Immutable appearance for scripts. Texture paths are resolved by the draw path.</summary>
public sealed class LuaCompositeMaterial
{
    public string Albedo { get; }
    [LuaMember("Optional normal texture path.", Returns = "string|nil")]
    public string? Normal { get; }
    [LuaMember("Optional specular texture path.", Returns = "string|nil")]
    public string? Specular { get; }
    [LuaMember("Optional emissive texture path.", Returns = "string|nil")]
    public string? Emissive { get; }
    [LuaMember("Normalized opacity mode.", Returns = CompositeMaterialLuaBindings.OpacityModes)]
    public string Opacity { get; }
    public byte Red { get; }
    public byte Green { get; }
    public byte Blue { get; }
    public byte Alpha { get; }

    internal LuaCompositeMaterial(string? albedo, string? normal = null, string? specular = null,
        string? emissive = null, string opacity = "opaque", byte red = 255, byte green = 255, byte blue = 255, byte alpha = 255)
    {
        Albedo = PathOrNull(albedo) ?? throw new ScriptRuntimeException("A composite material requires an albedo asset.");
        Normal = PathOrNull(normal);
        Specular = PathOrNull(specular);
        Emissive = PathOrNull(emissive);
        Opacity = opacity.Trim().ToLowerInvariant() switch
        {
            "opaque" => "opaque",
            "cutout" => "cutout",
            "translucent" => "translucent",
            _ => throw new ScriptRuntimeException("Material opacity must be opaque, cutout, or translucent."),
        };
        Red = red;
        Green = green;
        Blue = blue;
        Alpha = alpha;
    }

    [LuaMember("Returns a copy with the named channel set to an asset path, or nil to clear an optional channel.",
        Parameters = "channel:'albedo'|'normal'|'specular'|'emissive';asset?:string|nil")]
    public LuaCompositeMaterial WithChannel(string channel, string? asset = null) => channel?.Trim().ToLowerInvariant() switch
    {
        "albedo" => new(asset, Normal, Specular, Emissive, Opacity, Red, Green, Blue, Alpha),
        "normal" => new(Albedo, asset, Specular, Emissive, Opacity, Red, Green, Blue, Alpha),
        "specular" => new(Albedo, Normal, asset, Emissive, Opacity, Red, Green, Blue, Alpha),
        "emissive" => new(Albedo, Normal, Specular, asset, Opacity, Red, Green, Blue, Alpha),
        _ => throw new ScriptRuntimeException("Material channel must be albedo, normal, specular, or emissive."),
    };

    [LuaMember("Returns a copy with the given RGBA tint. Channels are integers from 0 through 255. Alpha defaults to 255.",
        Parameters = "r:integer;g:integer;b:integer;a?:integer")]
    public LuaCompositeMaterial WithTint(double r, double g, double b, double a = 255) =>
        new(Albedo, Normal, Specular, Emissive, Opacity, ColorByte(r), ColorByte(g), ColorByte(b), ColorByte(a));

    [LuaMember("Returns a copy with the given opacity mode.", Parameters = "opacity:" + CompositeMaterialLuaBindings.OpacityModes)]
    public LuaCompositeMaterial WithOpacity(string opacity) =>
        new(Albedo, Normal, Specular, Emissive, opacity ?? "", Red, Green, Blue, Alpha);

    internal static byte ColorByte(double value)
        => double.IsFinite(value) && value >= 0 && value <= 255 && value == Math.Truncate(value)
            ? (byte)value : throw new ScriptRuntimeException("Tint channels must be integers from 0 through 255.");

    private static string? PathOrNull(string? path) => string.IsNullOrWhiteSpace(path) ? null : path.Trim();
}

[LuaTableSchema("CompositeMaterialTint", "Named integer channels from 0 to 255. Omitted channels default to 255.")]
[LuaTableField("r", "integer", Optional = true)]
[LuaTableField("g", "integer", Optional = true)]
[LuaTableField("b", "integer", Optional = true)]
[LuaTableField("a", "integer", Optional = true)]
internal static class CompositeMaterialTintSchema { }

[LuaTableSchema("CompositeMaterialOptions", "Texture paths and appearance for Materials.Create.")]
[LuaTableField("albedo", "string", Description = "Required non-blank texture path.")]
[LuaTableField("normal", "string", Optional = true)]
[LuaTableField("specular", "string", Optional = true)]
[LuaTableField("emissive", "string", Optional = true)]
[LuaTableField("opacity", CompositeMaterialLuaBindings.OpacityModes, Optional = true, Description = "Defaults to opaque.")]
[LuaTableField("tint", "CompositeMaterialTint", Optional = true)]
internal static class CompositeMaterialOptionsSchema { }

[LuaTableSchema("LayeredMaterialOptions", "Layer IDs for Materials.LayeredKey.")]
[LuaTableField("block", "string", Description = "Required non-blank block ID.")]
[LuaTableField("resource", "string", Optional = true)]
[LuaTableField("cover", "string", Optional = true)]
[LuaTableField("effect", "string", Optional = true)]
internal static class LayeredMaterialOptionsSchema { }

internal static class CompositeMaterialLuaBindings
{
    internal const string OpacityModes = "'opaque'|'cutout'|'translucent'";

    [LuaBindingGroup("Composite materials")]
    [LuaBinding("Materials.Create", "options:CompositeMaterialOptions", "LuaCompositeMaterial",
        "Create an immutable material from texture paths, opacity and tint.")]
    [LuaBinding("Materials.LayeredKey", "layers:LayeredMaterialOptions;face?:'top'|'bottom'|'side'|'sides'|'left'|'right'|'front'|'back'|nil", "string",
        "Build a compositor key for a layered block. The face defaults to top.")]
    [LuaBindingType(typeof(LuaCompositeMaterial))]
    internal static void BindLua(LuaState lua)
    {
        lua.RegisterType<LuaCompositeMaterial>();
        lua.RegisterFunction("Materials.Create", new Func<DynValue, LuaCompositeMaterial>(Create));
        lua.RegisterFunction("Materials.LayeredKey", new Func<DynValue, DynValue, string>(LayeredKey));
    }

    private static LuaCompositeMaterial Create(DynValue value)
    {
        var options = RequireTable(value, "Materials.Create");
        var result = new LuaCompositeMaterial(ReadString(options, "albedo"), ReadString(options, "normal"),
            ReadString(options, "specular"), ReadString(options, "emissive"), ReadString(options, "opacity") ?? "opaque");
        var tint = options.Get("tint");
        if (tint.IsNil())
            return result;

        var channels = RequireTable(tint, "Material tint");
        return result.WithTint(ReadColor(channels, "r"), ReadColor(channels, "g"), ReadColor(channels, "b"), ReadColor(channels, "a"));
    }

    private static string LayeredKey(DynValue value, DynValue face)
    {
        var layers = RequireTable(value, "Materials.LayeredKey");
        string? block = ReadString(layers, "block");
        if (string.IsNullOrWhiteSpace(block))
            throw new ScriptRuntimeException("A layered material requires a block ID.");
        var orientation = (face.IsNil() ? "top" : face.String?.Trim().ToLowerInvariant()) switch
        {
            "top" => OctreeFace.Top,
            "bottom" => OctreeFace.Bottom,
            "side" or "sides" or "left" or "right" or "front" or "back" => OctreeFace.Front,
            _ => throw new ScriptRuntimeException("Face must be top, bottom, or a side."),
        };
        return LayeredMaterialKey.Compose(block, ReadString(layers, "resource"),
            ReadString(layers, "cover"), ReadString(layers, "effect"), orientation);
    }

    private static Table RequireTable(DynValue value, string label)
        => value.Type == DataType.Table ? value.Table : throw new ScriptRuntimeException($"{label} requires a table.");

    private static string? ReadString(Table table, string key)
    {
        var value = table.Get(key);
        if (value.IsNil())
            return null;
        return value.Type == DataType.String ? value.String : throw new ScriptRuntimeException($"Material {key} must be a string.");
    }

    private static double ReadColor(Table table, string key)
    {
        var value = table.Get(key);
        if (value.IsNil())
            return 255;
        return value.Type == DataType.Number ? value.Number : throw new ScriptRuntimeException($"Material tint {key} must be a number.");
    }
}
