using LunarRay.Core.World;
using MoonSharp.Interpreter;

namespace LunarRay.Core.Materials;

/// <summary>Immutable appearance for scripts. Texture paths are resolved by the draw path.</summary>
public sealed class LuaCompositeMaterial
{
    public string Albedo { get; }
    public string? Normal { get; }
    public string? Specular { get; }
    public string? Emissive { get; }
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

    [LuaMember("Returns a copy with the named channel set to an asset path, or nil to clear an optional channel.")]
    public LuaCompositeMaterial WithChannel(string channel, string? asset = null) => channel?.Trim().ToLowerInvariant() switch
    {
        "albedo" => new(asset, Normal, Specular, Emissive, Opacity, Red, Green, Blue, Alpha),
        "normal" => new(Albedo, asset, Specular, Emissive, Opacity, Red, Green, Blue, Alpha),
        "specular" => new(Albedo, Normal, asset, Emissive, Opacity, Red, Green, Blue, Alpha),
        "emissive" => new(Albedo, Normal, Specular, asset, Opacity, Red, Green, Blue, Alpha),
        _ => throw new ScriptRuntimeException("Material channel must be albedo, normal, specular, or emissive."),
    };

    [LuaMember("Returns a copy with the given RGBA tint. Channels are integers from 0 through 255.")]
    public LuaCompositeMaterial WithTint(double r, double g, double b, double a = 255) =>
        new(Albedo, Normal, Specular, Emissive, Opacity, ColorByte(r), ColorByte(g), ColorByte(b), ColorByte(a));

    [LuaMember("Returns a copy with the given opacity mode.")]
    public LuaCompositeMaterial WithOpacity(string opacity) =>
        new(Albedo, Normal, Specular, Emissive, opacity ?? "", Red, Green, Blue, Alpha);

    internal static byte ColorByte(double value)
        => double.IsFinite(value) && value >= 0 && value <= 255 && value == Math.Truncate(value)
            ? (byte)value : throw new ScriptRuntimeException("Tint channels must be integers from 0 through 255.");

    private static string? PathOrNull(string? path) => string.IsNullOrWhiteSpace(path) ? null : path.Trim();
}

internal static class CompositeMaterialLuaBindings
{
    [LuaBindingGroup("Composite materials")]
    [LuaBinding("Materials.Create", "options:table", "LuaCompositeMaterial",
        "Creates a material from albedo, optional normal/specular/emissive assets, opacity, and a tint table.")]
    [LuaBinding("Materials.LayeredKey", "layers:table;face?:string", "string",
        "Builds the compositor key for a block/resource/cover/effect table such as a Brushes entry.")]
    [LuaBindingType(typeof(LuaCompositeMaterial))]
    internal static void Install(Table globals, Func<string, string?, string?, string?, OctreeFace, string> composeLayeredKey)
    {
        if (!UserData.IsTypeRegistered<LuaCompositeMaterial>())
            UserData.RegisterType<LuaCompositeMaterial>();
        var table = globals.Get("Materials") is { Type: DataType.Table } value ? value.Table : new Table(globals.OwnerScript);
        globals.Set("Materials", DynValue.NewTable(table));
        table.Set("Create", DynValue.NewCallback((_, args) =>
        {
            var options = RequireTable(args[0], "Materials.Create");
            var result = new LuaCompositeMaterial(ReadString(options, "albedo"), ReadString(options, "normal"),
                ReadString(options, "specular"), ReadString(options, "emissive"), ReadString(options, "opacity") ?? "opaque");
            var tint = options.Get("tint");
            if (!tint.IsNil())
            {
                var channels = RequireTable(tint, "Material tint");
                result = result.WithTint(ReadColor(channels, "r"), ReadColor(channels, "g"), ReadColor(channels, "b"), ReadColor(channels, "a"));
            }
            return UserData.Create(result);
        }));
        table.Set("LayeredKey", DynValue.NewCallback((_, args) =>
        {
            var layers = RequireTable(args[0], "Materials.LayeredKey");
            string? block = ReadString(layers, "block");
            if (string.IsNullOrWhiteSpace(block))
                throw new ScriptRuntimeException("A layered material requires a block ID.");
            var face = args[1].IsNil() ? "top" : args[1].String?.Trim().ToLowerInvariant();
            var orientation = face switch
            {
                "top" => OctreeFace.Top,
                "bottom" => OctreeFace.Bottom,
                "side" or "sides" or "left" or "right" or "front" or "back" => OctreeFace.Front,
                _ => throw new ScriptRuntimeException("Face must be top, bottom, or a side."),
            };
            return DynValue.NewString(composeLayeredKey(block, ReadString(layers, "resource"),
                ReadString(layers, "cover"), ReadString(layers, "effect"), orientation));
        }));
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
