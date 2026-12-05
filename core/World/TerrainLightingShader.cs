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

using System.Numerics;
using Raylib_cs;

namespace LunarRay.Core.World;

/// <summary>
/// GLSL 330 terrain shader supporting:
///   - Single-draw-call padded TerrainTextureAtlas sampling via textureGrad() (zero tile-wrap seams or mip bleed)
///   - Seamless world-space noise-perturbed spatial feathering between neighboring surface materials
///   - Directional sun + hemisphere ambient + distance atmospheric fog
///   - Automatic legacy texture0 fallback when vertexTangent.w <= 1.5 (OpenGL default attribute = 1.0)
/// </summary>
public sealed class TerrainLightingShader : IDisposable
{
    public const float AtlasModeFlag = 2.0f;

    private const string VertexShaderGlsl330 = @"
#version 330

in vec3 vertexPosition;
in vec2 vertexTexCoord;
in vec3 vertexNormal;
in vec4 vertexColor;
in vec4 vertexTangent; // x = tileA, y = tileB, z = blendWeight [0..0.55], w = 2.0 when atlas-batched

uniform mat4 mvp;
uniform mat4 matModel;
uniform mat4 matNormal;

out vec2 fragTexCoord;
out vec4 fragColor;
out vec3 fragPosition;
out vec3 fragNormal;
flat out vec2 fragTiles;      // x = tileA, y = tileB (flat: never interpolated across triangles)
out vec2 fragBlendMeta;       // x = blendWeight [0..0.55], y = 2.0 when atlas-batched

void main()
{
    fragTexCoord = vertexTexCoord;
    fragColor = vertexColor;
    fragTiles = vertexTangent.xy;
    fragBlendMeta = vertexTangent.zw;
    vec4 worldPos = matModel * vec4(vertexPosition, 1.0);
    fragPosition = worldPos.xyz;
    fragNormal = normalize(vec3(matNormal * vec4(vertexNormal, 0.0)));
    gl_Position = mvp * vec4(vertexPosition, 1.0);
}
";

    private const string FragmentShaderGlsl330 = @"
#version 330

in vec2 fragTexCoord;
in vec4 fragColor;
in vec3 fragPosition;
in vec3 fragNormal;
flat in vec2 fragTiles;
in vec2 fragBlendMeta;

uniform sampler2D texture0;
uniform vec4 colDiffuse;

uniform vec3 viewPos;
uniform vec3 sunDir;
uniform vec3 fogColor;
uniform float fogStart;
uniform float fogEnd;

out vec4 finalColor;

const float ATLAS_GRID = 16.0;
const float SLOT_STEP  = 1.0 / 16.0;     // 64 / 1024
const float PAD_UV     = 16.0 / 1024.0;  // 16px wrap padding
const float TILE_UV    = 32.0 / 1024.0;  // 32px active tile

float hash21(vec2 p)
{
    p = fract(p * vec2(123.34, 456.21));
    p += dot(p, p + 45.32);
    return fract(p.x * p.y);
}

float valueNoise2D(vec2 p)
{
    vec2 i = floor(p);
    vec2 f = fract(p);
    f = f * f * (3.0 - 2.0 * f);
    float a = hash21(i);
    float b = hash21(i + vec2(1.0, 0.0));
    float c = hash21(i + vec2(0.0, 1.0));
    float d = hash21(i + vec2(1.0, 1.0));
    return mix(mix(a, b, f.x), mix(c, d, f.x), f.y);
}

vec4 sampleAtlas(float tileIndex, vec2 uv)
{
    float idx = clamp(floor(tileIndex + 0.5), 0.0, 255.0);
    float col = mod(idx, ATLAS_GRID);
    float row = floor(idx / ATLAS_GRID);
    vec2 origin = vec2(col, row) * SLOT_STEP + vec2(PAD_UV);
    vec2 local = fract(uv);

    vec2 ddx = dFdx(uv) * TILE_UV;
    vec2 ddy = dFdy(uv) * TILE_UV;
    // Keep mipmap filter footprint strictly inside the 16px wrap-padded border
    float maxGrad = PAD_UV * 0.85;
    ddx = clamp(ddx, vec2(-maxGrad), vec2(maxGrad));
    ddy = clamp(ddy, vec2(-maxGrad), vec2(maxGrad));

    return textureGrad(texture0, origin + local * TILE_UV, ddx, ddy);
}

void main()
{
    vec4 texelColor;
    if (fragBlendMeta.y > 1.5)
    {
        float tileA = fragTiles.x;
        float tileB = fragTiles.y;
        float bw = clamp(fragBlendMeta.x, 0.0, 1.0);

        vec4 colA = sampleAtlas(tileA, fragTexCoord);
        if (bw > 0.004 && abs(tileA - tileB) > 0.25)
        {
            vec4 colB = sampleAtlas(tileB, fragTexCoord);

            // Continuous 3-octave world-space noise breaks up both local 1-4m edges and wide 20-35m biome borders
            // into natural sweeping patches and organic tufts.
            // Flipping perturbation sign by (tileA < tileB) guarantees pixel-exact symmetry across shared edges!
            float n = valueNoise2D(fragPosition.xz * 0.16) * 0.35
                    + valueNoise2D(fragPosition.xz * 0.55) * 0.40
                    + valueNoise2D(fragPosition.xz * 1.85) * 0.25;
            float nSign = (tileA < tileB) ? 1.0 : -1.0;
            float perturb = (n - 0.5) * 0.46 * nSign * smoothstep(0.0, 0.22, bw);
            float blendT = smoothstep(0.08, 0.92, clamp(bw + perturb, 0.0, 1.0));
            texelColor = mix(colA, colB, blendT);
        }
        else
        {
            texelColor = colA;
        }
    }
    else
    {
        texelColor = texture(texture0, fragTexCoord);
    }

    vec4 baseColor = texelColor * colDiffuse * fragColor;
    if (baseColor.a < 0.02)
        discard;

    vec3 N = normalize(fragNormal);
    vec3 L = normalize(sunDir);

    // Directional sun with soft wrap so steep slopes still read clearly
    float ndotl = dot(N, L);
    float sunDiff = clamp((ndotl + 0.12) / 1.12, 0.0, 1.0);

    // Sky-to-ground hemisphere ambient fill
    float hemi = clamp(N.y * 0.5 + 0.5, 0.0, 1.0);
    vec3 skyAmbient = vec3(0.56, 0.68, 0.84);
    vec3 groundAmbient = vec3(0.28, 0.25, 0.22);
    vec3 ambient = mix(groundAmbient, skyAmbient, hemi) * 0.62;

    // Warm sunlight contribution
    vec3 sunLight = vec3(1.00, 0.96, 0.86) * sunDiff * 0.82;

    // Subtle rim/specular lift on grazing sunlit angles
    vec3 V = normalize(viewPos - fragPosition);
    vec3 H = normalize(L + V);
    float spec = pow(max(dot(N, H), 0.0), 24.0) * 0.06 * step(0.0, ndotl);

    vec3 lit = baseColor.rgb * (ambient + sunLight) + vec3(spec);

    // Distance atmospheric fog for smooth chunk streaming horizon
    float dist = length(viewPos - fragPosition);
    float fogFactor = clamp((dist - fogStart) / max(fogEnd - fogStart, 1.0), 0.0, 1.0);
    fogFactor = fogFactor * fogFactor;

    vec3 outRgb = mix(lit, fogColor, fogFactor);
    finalColor = vec4(outRgb, baseColor.a);
}
";

    private Shader _shader;
    private bool _loaded;
    private int _locViewPos = -1;
    private int _locSunDir = -1;
    private int _locFogColor = -1;
    private int _locFogStart = -1;
    private int _locFogEnd = -1;

    public bool IsReady => _loaded && _shader.Id > 0;
    public Shader Shader => _shader;

    public unsafe bool TryInitialize()
    {
        if (_loaded)
            return IsReady;

        if (!Raylib.IsWindowReady())
            return false;

        try
        {
            _shader = Raylib.LoadShaderFromMemory(VertexShaderGlsl330, FragmentShaderGlsl330);
            if (_shader.Id == 0)
                return false;

            // Ensure Raylib explicitly maps Mesh.Tangents -> vertexTangent attribute
            int tangentLoc = Raylib.GetShaderLocationAttrib(_shader, "vertexTangent");
            if (tangentLoc >= 0 && _shader.Locs != null)
                _shader.Locs[(int)ShaderLocationIndex.VertexTangent] = tangentLoc;

            _locViewPos = Raylib.GetShaderLocation(_shader, "viewPos");
            _locSunDir = Raylib.GetShaderLocation(_shader, "sunDir");
            _locFogColor = Raylib.GetShaderLocation(_shader, "fogColor");
            _locFogStart = Raylib.GetShaderLocation(_shader, "fogStart");
            _locFogEnd = Raylib.GetShaderLocation(_shader, "fogEnd");
            _loaded = true;
            return true;
        }
        catch
        {
            _loaded = false;
            return false;
        }
    }

    public void UpdateUniforms(Vector3 viewPosition, Vector3 sunDirection, Color fogColor, float fogStart, float fogEnd)
    {
        if (!IsReady)
            return;

        if (sunDirection.LengthSquared() < 1e-6f)
            sunDirection = Vector3.Normalize(new Vector3(0.45f, 0.78f, 0.42f));
        else
            sunDirection = Vector3.Normalize(sunDirection);

        if (_locViewPos >= 0)
            Raylib.SetShaderValue(_shader, _locViewPos, viewPosition, ShaderUniformDataType.Vec3);
        if (_locSunDir >= 0)
            Raylib.SetShaderValue(_shader, _locSunDir, sunDirection, ShaderUniformDataType.Vec3);
        if (_locFogColor >= 0)
        {
            var fc = new Vector3(fogColor.R / 255f, fogColor.G / 255f, fogColor.B / 255f);
            Raylib.SetShaderValue(_shader, _locFogColor, fc, ShaderUniformDataType.Vec3);
        }
        if (_locFogStart >= 0)
            Raylib.SetShaderValue(_shader, _locFogStart, fogStart, ShaderUniformDataType.Float);
        if (_locFogEnd >= 0)
            Raylib.SetShaderValue(_shader, _locFogEnd, fogEnd, ShaderUniformDataType.Float);
    }

    public void Dispose()
    {
        if (_loaded && _shader.Id > 0 && Raylib.IsWindowReady())
        {
            Raylib.UnloadShader(_shader);
        }
        _shader = default;
        _loaded = false;
    }
}
