using LunarRay.Core.Mesher;
using LunarRay.Core.World;

namespace LunarRay.Core.Materials;

/// <summary>Shared key format for CPU surface materials and the texture compositor.</summary>
public static class LayeredMaterialKey
{
    public const string Prefix = "layer:";

    public static string Compose(SurfaceMaterial material) =>
        Compose(material.BaseId, material.ResourceId, material.CoverId, material.EffectId, material.Face);

    public static string Compose(string baseBlockId, string? resourceId, string? coverId, string? effectId, OctreeFace face)
    {
        string faceTag = face switch
        {
            OctreeFace.Top => "top",
            OctreeFace.Bottom => "bottom",
            _ => "sides",
        };
        return string.Concat(Prefix, "b=", baseBlockId.Trim(), ";r=", resourceId?.Trim() ?? string.Empty,
            ";c=", coverId?.Trim() ?? string.Empty, ";e=", effectId?.Trim() ?? string.Empty, ";f=", faceTag);
    }

    public static bool TryParse(string key, out string baseBlockId, out string resourceId, out string coverId,
        out string effectId, out OctreeFace face)
    {
        baseBlockId = resourceId = coverId = effectId = string.Empty;
        face = OctreeFace.Front;
        if (string.IsNullOrWhiteSpace(key) || !key.StartsWith(Prefix, StringComparison.Ordinal))
            return false;

        foreach (string part in key[Prefix.Length..].Split(';'))
        {
            int equals = part.IndexOf('=');
            if (equals <= 0)
                continue;
            string value = part[(equals + 1)..];
            switch (part[..equals])
            {
                case "b": baseBlockId = value; break;
                case "r": resourceId = value; break;
                case "c": coverId = value; break;
                case "e": effectId = value; break;
                case "f":
                    face = value switch
                    {
                        "top" => OctreeFace.Top,
                        "bottom" => OctreeFace.Bottom,
                        _ => OctreeFace.Front,
                    };
                    break;
            }
        }
        return !string.IsNullOrWhiteSpace(baseBlockId);
    }
}
