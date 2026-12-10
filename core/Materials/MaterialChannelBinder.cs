/**
 * Copyright (C) 2026 Theros <https://github.com/therosin>
 *
 * This file is part of LunarRay and is licensed under GPL-3.0-or-later.
 */

using Raylib_cs;

namespace LunarRay.Core.Materials;

/// <summary>
/// Binds optional authored material maps to the shared lighting shader. Shaders without the
/// companion uniforms are unaffected; unused channels are disabled by mode uniforms.
/// </summary>
public static class MaterialChannelBinder
{
    private sealed class Locations
    {
        public int NormalMap = -1;
        public int SpecularMap = -1;
        public int EmissiveMap = -1;
        public int NormalMode = -1;
        public int SpecularMode = -1;
        public int EmissiveMode = -1;
        public int NormalStrength = -1;
        public int SpecularStrength = -1;
        public int EmissiveStrength = -1;
    }

    private static readonly Dictionary<int, Locations> _locations = new();

    /// <summary>Binds a texture to an explicit unit so DrawMesh cannot overwrite the sampler.</summary>
    public static void BindTexture(Shader shader, int location, int unit, Texture2D texture)
    {
        if (location < 0 || texture.Id == 0)
            return;
        Raylib.SetShaderValue(shader, location, unit, ShaderUniformDataType.Int);
        Rlgl.ActiveTextureSlot(unit);
        Rlgl.EnableTexture(texture.Id);
        Rlgl.ActiveTextureSlot(0);
    }

    public static unsafe void Bind(ref Material material)
    {
        Shader shader = material.Shader;
        if ((int)shader.Id == 0 || (int)shader.Id == (int)Rlgl.GetShaderIdDefault() || material.Maps is null)
            return;

        if (!_locations.TryGetValue((int)shader.Id, out var locs))
        {
            locs = new Locations
            {
                NormalMap = Raylib.GetShaderLocation(shader, "normalMap"),
                SpecularMap = Raylib.GetShaderLocation(shader, "specularMap"),
                EmissiveMap = Raylib.GetShaderLocation(shader, "emissiveMap"),
                NormalMode = Raylib.GetShaderLocation(shader, "uNormalMode"),
                SpecularMode = Raylib.GetShaderLocation(shader, "uSpecularMode"),
                EmissiveMode = Raylib.GetShaderLocation(shader, "uEmissiveMode"),
                NormalStrength = Raylib.GetShaderLocation(shader, "uNormalStrength"),
                SpecularStrength = Raylib.GetShaderLocation(shader, "uSpecularStrength"),
                EmissiveStrength = Raylib.GetShaderLocation(shader, "uEmissiveStrength"),
            };
            _locations[(int)shader.Id] = locs;
        }

        Texture2D normal = material.Maps[(int)MaterialMapIndex.Normal].Texture;
        Texture2D specular = material.Maps[(int)MaterialMapIndex.Specular].Texture;
        Texture2D emissive = material.Maps[(int)MaterialMapIndex.Emission].Texture;

        if (locs.NormalMap >= 0)
            BindTexture(shader, locs.NormalMap, (int)MaterialMapIndex.Normal, normal);
        if (locs.SpecularMap >= 0)
            BindTexture(shader, locs.SpecularMap, (int)MaterialMapIndex.Specular, specular);
        if (locs.EmissiveMap >= 0)
            BindTexture(shader, locs.EmissiveMap, (int)MaterialMapIndex.Emission, emissive);

        int normalMode = normal.Id > 0 ? 2 : 0;
        int specularMode = specular.Id > 0 ? 2 : 0;
        int emissiveMode = emissive.Id > 0 ? 2 : 0;
        if (locs.NormalMode >= 0) Raylib.SetShaderValue(shader, locs.NormalMode, normalMode, ShaderUniformDataType.Int);
        if (locs.SpecularMode >= 0) Raylib.SetShaderValue(shader, locs.SpecularMode, specularMode, ShaderUniformDataType.Int);
        if (locs.EmissiveMode >= 0) Raylib.SetShaderValue(shader, locs.EmissiveMode, emissiveMode, ShaderUniformDataType.Int);

        if (locs.NormalStrength >= 0) Raylib.SetShaderValue(shader, locs.NormalStrength, 1f, ShaderUniformDataType.Float);
        if (locs.SpecularStrength >= 0) Raylib.SetShaderValue(shader, locs.SpecularStrength, 1f, ShaderUniformDataType.Float);
        if (locs.EmissiveStrength >= 0) Raylib.SetShaderValue(shader, locs.EmissiveStrength, 1f, ShaderUniformDataType.Float);
    }
}
