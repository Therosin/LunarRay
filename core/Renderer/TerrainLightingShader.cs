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

using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using System.Numerics;
using Raylib_cs;
using LunarRay.Core.Materials;

namespace LunarRay.Core.Renderer;

/// <summary>
/// GLSL 330 terrain & voxel-entity shader supporting:
///   - Single-draw-call padded TerrainTextureAtlas sampling via textureGrad() (zero tile-wrap seams or mip bleed)
///   - Seamless world-space noise-perturbed spatial feathering between neighboring surface materials
///   - Directional sun with 3x3 PCF orthographic shadow map, hemisphere skylight, and baked corner AO (in vertexColor)
///   - Subtle multi-scale surface macro-variation and per-pass alpha cutoff (opaque / cutout / translucent)
///   - Bounded nearest-N dynamic local point lights (zero loop overhead when uLightCount == 0)
///   - Height + exponential distance atmospheric fog with sun forward-scattering
/// </summary>
public sealed class TerrainLightingShader : IDisposable
{
    public const float AtlasModeFlag = 2.0f;

    private const string VertexShaderGlsl330 = @"
#version 330

in vec3 vertexPosition;
in vec2 vertexTexCoord;
in vec2 vertexTexCoord2;
in vec3 vertexNormal;
in vec4 vertexColor;
in vec4 vertexTangent; // x = tileA, y = tileB, z = blendWeight [0..0.55], w = 2.0 when atlas-batched

#ifdef INSTANCED
layout(location = 8) in mat4 instanceTransform;
uniform mat4 matView;
uniform mat4 matProjection;
#else
uniform mat4 mvp;
uniform mat4 matModel;
uniform mat4 matNormal;
#endif

out vec2 fragTexCoord;
out vec2 fragVoxelLight;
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
    #ifdef BOX
    // rlgl has already applied the entity transform to immediate-mode vertices.
    vec4 worldPos = vec4(vertexPosition, 1.0);
    fragTiles = vec2(0.0);
    fragBlendMeta = vec2(0.0);
    fragVoxelLight = vec2(1.0, 0.0);
    gl_Position = mvp * worldPos;
    #elif defined(INSTANCED)
    fragVoxelLight = vertexTexCoord2;
    vec4 worldPos = instanceTransform * vec4(vertexPosition, 1.0);
    fragNormal = normalize(mat3(instanceTransform) * vertexNormal);
    gl_Position = (matProjection * (matView * instanceTransform)) * vec4(vertexPosition, 1.0);
    #else
    fragVoxelLight = vertexTexCoord2;
    vec4 worldPos = matModel * vec4(vertexPosition, 1.0);
    fragNormal = normalize(vec3(matNormal * vec4(vertexNormal, 0.0)));
    gl_Position = mvp * vec4(vertexPosition, 1.0);
    #endif
    fragPosition = worldPos.xyz;
}
";

    private const string FragmentShaderGlsl330 = @"
#version 330

in vec2 fragTexCoord;
in vec2 fragVoxelLight;
in vec4 fragColor;
in vec3 fragPosition;
in vec3 fragNormal;
flat in vec2 fragTiles;
in vec2 fragBlendMeta;

uniform sampler2D texture0;
#ifdef BOX
uniform vec4 normalUv;
uniform vec4 specularUv;
uniform vec4 emissiveUv;
#define CHANNEL_UV(uv, transform) ((uv) * transform.xy + transform.zw)
#else
#define CHANNEL_UV(uv, transform) (uv)
#endif
uniform vec4 colDiffuse;

uniform vec3 viewPos;
uniform vec3 sunDir;
uniform vec3 sunColor;
uniform float sunIntensity;
uniform vec3 skyAmbient;
uniform vec3 groundAmbient;
uniform float ambientIntensity;

uniform vec3 fogColor;
uniform vec3 fogSunScatter;
uniform float fogStart;
uniform float fogEnd;
uniform float fogDensity;
uniform float fogHeightFalloff;
uniform float fogBaseHeight;
uniform vec3 skyZenith;
uniform vec3 skyHorizon;
uniform float alphaCutoff;

uniform mat4 lightVP;
uniform sampler2D shadowMap;
uniform int shadowEnabled;
uniform float shadowStrength;
uniform float shadowTexelSize;
uniform vec3 shadowCenter;
uniform float shadowDistance;
uniform int terrainShadowTaps;
uniform int terrainMacroVariation;

uniform sampler2D normalAtlas;
uniform sampler2D specularAtlas;
uniform sampler2D emissiveAtlas;
uniform sampler2D normalMap;
uniform sampler2D specularMap;
uniform sampler2D emissiveMap;
uniform int uNormalMode;       // 0 none, 1 atlas tile, 2 standalone texture
uniform int uSpecularMode;
uniform int uEmissiveMode;
uniform float uNormalStrength;
uniform float uSpecularStrength;
uniform float uEmissiveStrength;

uniform float uFluidTime;
uniform int uFluidPass;

uniform int uLightCount;
uniform vec4 uLightPosRadius[16];
uniform vec4 uLightColorIntensity[16];

uniform int uVoxelLightEnabled;
uniform vec2 uFallbackVoxelLight;
uniform float uCameraSkyExposure;

out vec4 finalColor;

const float ATLAS_GRID = 16.0;
const float SLOT_STEP  = 1.0 / ATLAS_GRID;
const float PAD_UV     = 0.25 * SLOT_STEP;
const float TILE_UV    = 0.50 * SLOT_STEP;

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

vec4 sampleAtlasChannel(sampler2D atlas, float tileIndex, vec2 uv)
{
    float idx = clamp(floor(tileIndex + 0.5), 0.0, 255.0);
    float col = mod(idx, ATLAS_GRID);
    float row = floor(idx / ATLAS_GRID);
    vec2 origin = vec2(col, row) * SLOT_STEP + vec2(PAD_UV);
    vec2 local = fract(uv);

    vec2 ddx = dFdx(uv) * TILE_UV;
    vec2 ddy = dFdy(uv) * TILE_UV;
    float maxGrad = PAD_UV * 0.85;
    ddx = clamp(ddx, vec2(-maxGrad), vec2(maxGrad));
    ddy = clamp(ddy, vec2(-maxGrad), vec2(maxGrad));

    return textureGrad(atlas, origin + local * TILE_UV, ddx, ddy);
}

vec4 sampleAtlas(float tileIndex, vec2 uv)
{
    return sampleAtlasChannel(texture0, tileIndex, uv);
}

// All material channels follow the same perturbed biome blend as albedo.
vec4 sampleBlendedChannel(sampler2D atlas, vec2 uv, float blend)
{
    vec4 a = sampleAtlasChannel(atlas, fragTiles.x, uv);
    if (blend <= 0.0)
        return a;
    return mix(a, sampleAtlasChannel(atlas, fragTiles.y, uv), blend);
}

vec3 applyNormalMap(vec3 N, vec2 uv, float blend)
{
    if (uNormalMode == 0)
        return N;

    vec4 raw = (uNormalMode == 1)
        ? sampleBlendedChannel(normalAtlas, uv, blend)
        : texture(normalMap, CHANNEL_UV(uv, normalUv));
    vec3 n = raw.xyz * 2.0 - 1.0;
    n.xy *= uNormalStrength;

    vec3 dp1 = dFdx(fragPosition);
    vec3 dp2 = dFdy(fragPosition);
    vec2 duv1 = dFdx(uv);
    vec2 duv2 = dFdy(uv);
    // Recover increasing U and decreasing V (OpenGL green) even on mirrored faces.
    float det = duv1.x * duv2.y - duv1.y * duv2.x;
    vec3 T = (dp1 * duv2.y - dp2 * duv1.y) * sign(det);
    T -= N * dot(N, T);
    if (dot(T, T) < 1e-20)
        return N;
    T = normalize(T);
    vec3 B = cross(N, T) * -sign(det);
    return normalize(T * n.x + B * n.y + N * n.z);
}

float sampleSpecular(vec2 uv, float blend)
{
    if (uSpecularMode == 0)
        return 1.0;
    return (uSpecularMode == 1)
        ? sampleBlendedChannel(specularAtlas, uv, blend).r
        : texture(specularMap, CHANNEL_UV(uv, specularUv)).r;
}

vec3 sampleEmissive(vec2 uv, float blend)
{
    if (uEmissiveMode == 0)
        return vec3(0.0);
    vec3 c = (uEmissiveMode == 1)
        ? sampleBlendedChannel(emissiveAtlas, uv, blend).rgb
        : texture(emissiveMap, CHANNEL_UV(uv, emissiveUv)).rgb;
    return c * uEmissiveStrength;
}

float computeShadow(vec3 worldPos, vec3 N, vec3 L, float ndotl)
{
    if (shadowEnabled == 0 || ndotl <= 0.0)
        return 1.0;

    float camDist = length(worldPos - shadowCenter);
    float edgeFade = 1.0 - smoothstep(shadowDistance * 0.78, shadowDistance * 0.98, camDist);
    if (edgeFade <= 0.001)
        return 1.0;

    float slope = clamp(1.0 - ndotl, 0.0, 1.0);
    vec3 biasedPos = worldPos + N * (0.06 + slope * 0.16);
    vec4 lightClip = lightVP * vec4(biasedPos, 1.0);
    vec3 proj = lightClip.xyz / max(lightClip.w, 1e-5);
    proj = proj * 0.5 + 0.5;

    if (proj.x <= 0.002 || proj.x >= 0.998 || proj.y <= 0.002 || proj.y >= 0.998 || proj.z > 0.999)
        return 1.0;

    float bias = max(0.0018 * slope, 0.00075);
    float currentDepth = proj.z - bias;
    float occ = 0.0;
    if (terrainShadowTaps == 4)
    {
        for (int x = 0; x < 2; x++)
        for (int y = 0; y < 2; y++)
        {
            vec2 offset = vec2(float(x), float(y)) - vec2(0.5);
            float mapDepth = texture(shadowMap, proj.xy + offset * shadowTexelSize).r;
            occ += (currentDepth > mapDepth) ? 1.0 : 0.0;
        }
        return 1.0 - (occ * 0.25 * shadowStrength * edgeFade);
    }
    for (int x = -1; x <= 1; x++)
    {
        for (int y = -1; y <= 1; y++)
        {
            float mapDepth = texture(shadowMap, proj.xy + vec2(float(x), float(y)) * shadowTexelSize).r;
            occ += (currentDepth > mapDepth) ? 1.0 : 0.0;
        }
    }
    occ /= 9.0;
    return 1.0 - (occ * shadowStrength * edgeFade);
}

vec3 atmosphereSkyColor(vec3 dir)
{
    vec3 n = normalize(dir);
    vec3 Ln = normalize(sunDir);
    float h = clamp(n.y, 0.0, 1.0);
    float horizonCurve = pow(1.0 - h, 2.35);
    vec3 sky = mix(skyZenith, skyHorizon, horizonCurve);
    if (n.y < 0.0)
    {
        vec3 lower = mix(skyHorizon * 0.72, skyZenith * 0.45, clamp(-n.y * 2.5, 0.0, 1.0));
        sky = mix(skyHorizon, lower, smoothstep(0.0, -0.22, n.y));
    }
    float sunDot = dot(n, Ln);
    float dayVis = smoothstep(-0.08, 0.14, Ln.y);
    float wideHalo = pow(max(sunDot, 0.0), 6.0) * 0.34 * (0.35 + 0.65 * horizonCurve) * dayVis;
    float tightHalo = pow(max(sunDot, 0.0), 64.0) * 0.55 * dayVis;
    float sunDisc = smoothstep(0.9988, 0.99945, sunDot) * 1.45 * dayVis;
    sky += fogSunScatter * wideHalo;
    sky += sunColor * (tightHalo + sunDisc);
    return sky;
}

void main()
{
    vec2 sampleUv = fragTexCoord;
    if (uFluidPass != 0)
    {
        sampleUv += vec2(uFluidTime * 0.14, uFluidTime * 0.09)
                  + vec2(sin(fragPosition.z * 1.4 + uFluidTime * 2.1), cos(fragPosition.x * 1.4 + uFluidTime * 1.8)) * 0.025;
    }

    float blendT = 0.0;
    vec4 texelColor;
    if (fragBlendMeta.y > 1.5)
    {
        float tileA = fragTiles.x;
        float tileB = fragTiles.y;
        float bw = clamp(fragBlendMeta.x, 0.0, 1.0);

        vec4 colA = sampleAtlas(tileA, sampleUv);
        if (bw > 0.004 && abs(tileA - tileB) > 0.25)
        {
            vec4 colB = sampleAtlas(tileB, sampleUv);

            float n = 0.5;
            if (terrainMacroVariation != 0)
                n = valueNoise2D(fragPosition.xz * 0.16) * 0.35
                    + valueNoise2D(fragPosition.xz * 0.55) * 0.40
                    + valueNoise2D(fragPosition.xz * 1.85) * 0.25;
            float nSign = (tileA < tileB) ? 1.0 : -1.0;
            float perturb = (n - 0.5) * 0.46 * nSign * smoothstep(0.0, 0.22, bw);
            blendT = smoothstep(0.08, 0.92, clamp(bw + perturb, 0.0, 1.0));
            texelColor = mix(colA, colB, blendT);
        }
        else
        {
            texelColor = colA;
        }
    }
    else
    {
        texelColor = texture(texture0, sampleUv);
    }

    vec4 baseColor = texelColor * colDiffuse * fragColor;
    float cutoff = max(alphaCutoff, 0.02);
    if (baseColor.a < cutoff)
        discard;

    #ifdef BOX
    // Derive the outward face normal from the transformed quad, including yaw.
    vec3 geometricNormal = normalize(cross(dFdx(fragPosition), dFdy(fragPosition)));
    #else
    vec3 geometricNormal = normalize(fragNormal);
    #endif
    vec3 N = applyNormalMap(geometricNormal, sampleUv, blendT);
    if (uFluidPass != 0)
    {
        N = normalize(N + vec3(
            sin(fragPosition.x * 1.7 + uFluidTime * 2.4) * 0.07,
            0.0,
            cos(fragPosition.z * 1.7 + uFluidTime * 2.0) * 0.07));
    }
    vec3 L = normalize(sunDir);

    // Subtle multi-scale world-space macro variation to break tile repetition across wide landforms
    float macro = 0.5;
    if (terrainMacroVariation != 0)
        macro = valueNoise2D(fragPosition.xz * 0.065) * 0.60
                + valueNoise2D(fragPosition.xz * 0.24) * 0.40;
    float slopeContrast = mix(0.94, 1.02, clamp(N.y * 0.5 + 0.5, 0.0, 1.0));
    vec3 albedo = baseColor.rgb * mix(0.93, 1.07, macro) * slopeContrast;

    // Dual-channel voxel skylight + blocklight (terrain samples TexCoords2; entities/props use fallback)
    vec2 vLight = (uVoxelLightEnabled != 0) ? clamp(fragVoxelLight, 0.0, 1.0) : clamp(uFallbackVoxelLight, 0.0, 1.0);
    float skyLight = vLight.x;
    float blockLight = vLight.y;
    float skyCurve = mix(skyLight * skyLight, skyLight, 0.30);
    float blockCurve = pow(blockLight, 1.45);
    float directSunMask = smoothstep(0.45, 0.92, skyLight);

    // Directional sun + 3x3 PCF shadow map (masked by sky exposure so sun never leaks underground)
    float ndotl = dot(N, L);
    float sunDiff = clamp((ndotl + 0.08) / 1.08, 0.0, 1.0);
    float shadowVis = computeShadow(fragPosition, N, L, ndotl);

    // Sky-to-ground hemisphere skylight attenuated by voxel sky exposure + subtle cave minimum
    float hemi = clamp(N.y * 0.5 + 0.5, 0.0, 1.0);
    vec3 caveFloor = vec3(0.012, 0.014, 0.018);
    vec3 ambient = mix(groundAmbient, skyAmbient, hemi) * ambientIntensity * skyCurve;
    vec3 sunLight = sunColor * (sunIntensity * sunDiff * shadowVis * directSunMask);

    // Subtle grazing specular highlight suppressed inside shadows and caves
    vec3 V = normalize(viewPos - fragPosition);
    vec3 H = normalize(L + V);
    float specMask = sampleSpecular(sampleUv, blendT) * uSpecularStrength;
    float spec = pow(max(dot(N, H), 0.0), 28.0) * 0.07 * shadowVis * step(0.0, ndotl) * specMask;
    vec3 specColor = sunColor * (spec * sunIntensity * directSunMask);

    // Static voxel blocklight (warm orange-amber lava/torchlight, active day and night)
    vec3 blockLightCol = vec3(1.0, 0.72, 0.38) * (blockCurve * 1.35);

    // Bounded dynamic local point lights (skipped entirely when uLightCount == 0)
    vec3 localLights = vec3(0.0);
    if (uLightCount > 0)
    {
        for (int i = 0; i < 16; i++)
        {
            if (i >= uLightCount) break;
            vec3 lp = uLightPosRadius[i].xyz;
            float radius = max(uLightPosRadius[i].w, 0.1);
            vec3 toLight = lp - fragPosition;
            float dSq = dot(toLight, toLight);
            if (dSq >= radius * radius) continue;
            float d = sqrt(dSq);
            vec3 ld = toLight / max(d, 0.0001);
            float nDotL = max(dot(N, ld) * 0.78 + 0.22, 0.0);
            float falloff = clamp(1.0 - (dSq / (radius * radius)), 0.0, 1.0);
            float atten = (falloff * falloff) / (1.0 + 0.12 * dSq);
            localLights += uLightColorIntensity[i].rgb * (uLightColorIntensity[i].w * nDotL * atten);
        }
    }

    vec3 lit = albedo * (caveFloor + ambient + sunLight + blockLightCol + localLights) + specColor + sampleEmissive(sampleUv, blendT);

    // Environmental height/exponential fog (atmospheric scattering), attenuated underground so caves
    // fade into dark stone gloom rather than glowing bright sky-blue.
    vec3 toFrag = fragPosition - viewPos;
    float dist3 = length(toFrag);
    float distXZ = length(toFrag.xz);
    vec3 viewDir = normalize(toFrag);

    float heightAbove = max(fragPosition.y - fogBaseHeight, 0.0);
    float heightWeight = exp(-heightAbove * fogHeightFalloff);
    float heightFog = 1.0 - exp(-dist3 * fogDensity * heightWeight);
    heightFog *= smoothstep(6.0, 34.0, dist3) * step(fogStart, 50000.0);

    float fogSkyExposure = clamp(max(skyLight, uCameraSkyExposure * 0.65), 0.0, 1.0);
    vec3 caveFogColor = vec3(0.008, 0.010, 0.014);
    float sunScatter = pow(max(dot(viewDir, L), 0.0), 4.0) * smoothstep(-0.08, 0.20, L.y);
    vec3 skyEnvFog = mix(fogColor, fogSunScatter, clamp(sunScatter * 0.55, 0.0, 0.65));
    vec3 envFogColor = mix(caveFogColor, skyEnvFog, fogSkyExposure);

    vec3 outRgb = mix(lit, envFogColor, clamp(heightFog * mix(0.35, 0.78, fogSkyExposure), 0.0, 1.0));

    // Render-distance fog (horizontal): fade to sky outdoors, dark cave fog underground.
    float horizonT = clamp((distXZ - fogStart) / max(fogEnd - fogStart, 1.0), 0.0, 1.0);
    horizonT = horizonT * horizonT;
    vec3 horizonTarget = mix(caveFogColor, atmosphereSkyColor(viewDir), clamp(uCameraSkyExposure, 0.0, 1.0));
    outRgb = mix(outRgb, horizonTarget, horizonT);

    finalColor = vec4(outRgb, baseColor.a);
}
";

    private Shader _shader;
    private bool _loaded;
    private readonly bool _instanced;
    internal bool ImmediateBox { get; init; }
    private int _normalUv, _specularUv, _emissiveUv;
    private bool _instancingAttempted;
    private int _shadowTaps = 4;
    private bool _macroVariation = true;
    private float _alphaCutoff = float.NaN;
    private int _fluidPass = -1;

    public TerrainLightingShader(bool instanced = false) => _instanced = instanced;

    internal void ConfigureQuality(int shadowTaps, bool macroVariation)
    {
        _shadowTaps = shadowTaps;
        _macroVariation = macroVariation;
        if (IsReady) UpdateQualityUniforms();
    }

    private void UpdateQualityUniforms()
    {
        Raylib.SetShaderValue(_shader, Raylib.GetShaderLocation(_shader, "terrainShadowTaps"), _shadowTaps, ShaderUniformDataType.Int);
        Raylib.SetShaderValue(_shader, Raylib.GetShaderLocation(_shader, "terrainMacroVariation"), _macroVariation ? 1 : 0, ShaderUniformDataType.Int);
    }

    private int _locViewPos = -1;
    private int _locSunDir = -1;
    private int _locSunColor = -1;
    private int _locSunIntensity = -1;
    private int _locSkyAmbient = -1;
    private int _locGroundAmbient = -1;
    private int _locAmbientIntensity = -1;
    private int _locFogColor = -1;
    private int _locFogSunScatter = -1;
    private int _locFogStart = -1;
    private int _locFogEnd = -1;
    private int _locFogDensity = -1;
    private int _locFogHeightFalloff = -1;
    private int _locFogBaseHeight = -1;
    private int _locSkyZenith = -1;
    private int _locSkyHorizon = -1;
    private int _locAlphaCutoff = -1;

    private int _locLightVP = -1;
    private int _locShadowMap = -1;
    private int _locShadowEnabled = -1;
    private int _locShadowStrength = -1;
    private int _locShadowTexelSize = -1;
    private int _locShadowCenter = -1;
    private int _locShadowDistance = -1;

    private int _locLightCount = -1;
    private int _locLightPosRadius = -1;
    private int _locLightColorIntensity = -1;
    private int _locVoxelLightEnabled = -1;
    private int _locFallbackVoxelLight = -1;
    private int _locCameraSkyExposure = -1;
    private int _voxelLightEnabled = -1;
    private Vector2 _fallbackVoxelLight = new(float.NaN, float.NaN);
    private float _cameraSkyExposure = float.NaN;
    private int _locFluidTime = -1;
    private int _locFluidPass = -1;
    private int _locNormalAtlas = -1;
    private int _locSpecularAtlas = -1;
    private int _locEmissiveAtlas = -1;
    private int _locNormalMap = -1;
    private int _locSpecularMap = -1;
    private int _locEmissiveMap = -1;
    private int _locNormalMode = -1;
    private int _locSpecularMode = -1;
    private int _locEmissiveMode = -1;
    private int _locNormalStrength = -1;
    private int _locSpecularStrength = -1;
    private int _locEmissiveStrength = -1;
    private int _normalMode;
    private int _specularMode;
    private int _emissiveMode;
    private float _normalStrength = 1f;
    private float _specularStrength = 1f;
    private float _emissiveStrength = 1f;

    public bool IsReady => _loaded && _shader.Id > 0;
    public Shader Shader => _shader;

    public unsafe bool TryInitialize()
    {
        if (_loaded)
            return IsReady;

        if (!Raylib.IsWindowReady() || (_instanced && _instancingAttempted))
            return false;
        _instancingAttempted = _instanced;

        try
        {
            string vertexSource = _instanced
                ? VertexShaderGlsl330.Replace("#version 330", "#version 330\n#define INSTANCED")
                : VertexShaderGlsl330;
            string fragmentSource = FragmentShaderGlsl330;
            if (ImmediateBox)
            {
                vertexSource = vertexSource.Replace("#version 330", "#version 330\n#define BOX");
                fragmentSource = fragmentSource.Replace("#version 330", "#version 330\n#define BOX");
            }
            _shader = Raylib.LoadShaderFromMemory(vertexSource, fragmentSource);
            if (_shader.Id == 0 || _shader.Id == Rlgl.GetShaderIdDefault())
                return false;
            if (_instanced)
            {
                int location = Raylib.GetShaderLocationAttrib(_shader, "instanceTransform");
                if (location < 0)
                {
                    Raylib.UnloadShader(_shader);
                    _shader = default;
                    return false;
                }
                _shader.Locs[(int)ShaderLocationIndex.MatrixModel] = location;
            }

            int tangentLoc = Raylib.GetShaderLocationAttrib(_shader, "vertexTangent");
            if (tangentLoc >= 0 && _shader.Locs != null)
                _shader.Locs[(int)ShaderLocationIndex.VertexTangent] = tangentLoc;
            int tc2Loc = Raylib.GetShaderLocationAttrib(_shader, "vertexTexCoord2");
            if (tc2Loc >= 0 && _shader.Locs != null)
                _shader.Locs[(int)ShaderLocationIndex.VertexTexcoord02] = tc2Loc;

            _locViewPos = Raylib.GetShaderLocation(_shader, "viewPos");
            _locSunDir = Raylib.GetShaderLocation(_shader, "sunDir");
            _locSunColor = Raylib.GetShaderLocation(_shader, "sunColor");
            _locSunIntensity = Raylib.GetShaderLocation(_shader, "sunIntensity");
            _locSkyAmbient = Raylib.GetShaderLocation(_shader, "skyAmbient");
            _locGroundAmbient = Raylib.GetShaderLocation(_shader, "groundAmbient");
            _locAmbientIntensity = Raylib.GetShaderLocation(_shader, "ambientIntensity");
            _locFogColor = Raylib.GetShaderLocation(_shader, "fogColor");
            _locFogSunScatter = Raylib.GetShaderLocation(_shader, "fogSunScatter");
            _locFogStart = Raylib.GetShaderLocation(_shader, "fogStart");
            _locFogEnd = Raylib.GetShaderLocation(_shader, "fogEnd");
            _locFogDensity = Raylib.GetShaderLocation(_shader, "fogDensity");
            _locFogHeightFalloff = Raylib.GetShaderLocation(_shader, "fogHeightFalloff");
            _locFogBaseHeight = Raylib.GetShaderLocation(_shader, "fogBaseHeight");
            _locSkyZenith = Raylib.GetShaderLocation(_shader, "skyZenith");
            _locSkyHorizon = Raylib.GetShaderLocation(_shader, "skyHorizon");
            _locAlphaCutoff = Raylib.GetShaderLocation(_shader, "alphaCutoff");

            _locLightVP = Raylib.GetShaderLocation(_shader, "lightVP");
            _locShadowMap = Raylib.GetShaderLocation(_shader, "shadowMap");
            _locShadowEnabled = Raylib.GetShaderLocation(_shader, "shadowEnabled");
            _locShadowStrength = Raylib.GetShaderLocation(_shader, "shadowStrength");
            _locShadowTexelSize = Raylib.GetShaderLocation(_shader, "shadowTexelSize");
            _locShadowCenter = Raylib.GetShaderLocation(_shader, "shadowCenter");
            _locShadowDistance = Raylib.GetShaderLocation(_shader, "shadowDistance");

            _locLightCount = Raylib.GetShaderLocation(_shader, "uLightCount");
            _locLightPosRadius = Raylib.GetShaderLocation(_shader, "uLightPosRadius");
            _locLightColorIntensity = Raylib.GetShaderLocation(_shader, "uLightColorIntensity");
            _locVoxelLightEnabled = Raylib.GetShaderLocation(_shader, "uVoxelLightEnabled");
            _locFallbackVoxelLight = Raylib.GetShaderLocation(_shader, "uFallbackVoxelLight");
            _locCameraSkyExposure = Raylib.GetShaderLocation(_shader, "uCameraSkyExposure");
            _locFluidTime = Raylib.GetShaderLocation(_shader, "uFluidTime");
            _locFluidPass = Raylib.GetShaderLocation(_shader, "uFluidPass");
            _locNormalAtlas = Raylib.GetShaderLocation(_shader, "normalAtlas");
            _locSpecularAtlas = Raylib.GetShaderLocation(_shader, "specularAtlas");
            _locEmissiveAtlas = Raylib.GetShaderLocation(_shader, "emissiveAtlas");
            _locNormalMap = Raylib.GetShaderLocation(_shader, "normalMap");
            _locSpecularMap = Raylib.GetShaderLocation(_shader, "specularMap");
            _locEmissiveMap = Raylib.GetShaderLocation(_shader, "emissiveMap");
            _locNormalMode = Raylib.GetShaderLocation(_shader, "uNormalMode");
            _locSpecularMode = Raylib.GetShaderLocation(_shader, "uSpecularMode");
            _locEmissiveMode = Raylib.GetShaderLocation(_shader, "uEmissiveMode");
            _locNormalStrength = Raylib.GetShaderLocation(_shader, "uNormalStrength");
            _locSpecularStrength = Raylib.GetShaderLocation(_shader, "uSpecularStrength");
            _locEmissiveStrength = Raylib.GetShaderLocation(_shader, "uEmissiveStrength");

            if (ImmediateBox)
            {
                _normalUv = Raylib.GetShaderLocation(_shader, "normalUv");
                _specularUv = Raylib.GetShaderLocation(_shader, "specularUv");
                _emissiveUv = Raylib.GetShaderLocation(_shader, "emissiveUv");
                _macroVariation = false;
            }
            _loaded = true;
            SetSurfaceModes(0, 0, 0);
            SetSurfaceStrengths(1f, 1f, 1f);
            UpdateQualityUniforms();
            SetAlphaCutoff(0.0f);
            SetFluidPass(false, 0f);
            SetVoxelLightMode(false, Vector2.UnitX);
            SetCameraSkyExposure(1.0f);
            return true;
        }
        catch
        {
            _loaded = false;
            return false;
        }
    }

    public void SetAlphaCutoff(float cutoff)
    {
        if (!IsReady || _locAlphaCutoff < 0 || _alphaCutoff == cutoff)
            return;
        Raylib.SetShaderValue(_shader, _locAlphaCutoff, cutoff, ShaderUniformDataType.Float);
        _alphaCutoff = cutoff;
    }

    public void SetVoxelLightMode(bool enabled, Vector2? fallbackLight = null)
    {
        if (!IsReady)
            return;
        int flag = enabled ? 1 : 0;
        if (_locVoxelLightEnabled >= 0 && _voxelLightEnabled != flag)
        {
            Raylib.SetShaderValue(_shader, _locVoxelLightEnabled, flag, ShaderUniformDataType.Int);
            _voxelLightEnabled = flag;
        }
        if (fallbackLight.HasValue && _locFallbackVoxelLight >= 0 && _fallbackVoxelLight != fallbackLight.Value)
        {
            Raylib.SetShaderValue(_shader, _locFallbackVoxelLight, fallbackLight.Value, ShaderUniformDataType.Vec2);
            _fallbackVoxelLight = fallbackLight.Value;
        }
    }

    public void SetCameraSkyExposure(float exposure)
    {
        float clamped = Math.Clamp(exposure, 0f, 1f);
        if (!IsReady || _locCameraSkyExposure < 0 || _cameraSkyExposure == clamped)
            return;
        Raylib.SetShaderValue(_shader, _locCameraSkyExposure, clamped, ShaderUniformDataType.Float);
        _cameraSkyExposure = clamped;
    }

    public void SetFluidPass(bool enabled, float elapsedTime)
    {
        if (!IsReady)
            return;
        int flag = enabled ? 1 : 0;
        if (_locFluidPass >= 0 && _fluidPass != flag)
        {
            Raylib.SetShaderValue(_shader, _locFluidPass, flag, ShaderUniformDataType.Int);
            _fluidPass = flag;
        }
        if (enabled && _locFluidTime >= 0)
            Raylib.SetShaderValue(_shader, _locFluidTime, elapsedTime, ShaderUniformDataType.Float);
    }

    /// <summary>Binds optional atlas channel textures. Unused channels remain disabled and cost no sampling.</summary>
    public void SetAtlasChannels(Texture2D normal, Texture2D specular, Texture2D emissive)
    {
        if (!IsReady)
            return;
        MaterialChannelBinder.BindTexture(_shader, _locNormalAtlas, 1, normal);
        MaterialChannelBinder.BindTexture(_shader, _locSpecularAtlas, 2, specular);
        MaterialChannelBinder.BindTexture(_shader, _locEmissiveAtlas, 3, emissive);
        SetSurfaceModes(normal.Id > 0 ? 1 : 0, specular.Id > 0 ? 1 : 0, emissive.Id > 0 ? 1 : 0);
        // Full-strength atlas channels. Without this an atlas draw inherits the
        // strengths of whichever standalone material drew before it (or the 0
        // default when none has bound yet), silently killing atlas normal maps.
        SetSurfaceStrengths(1f, 1f, 1f);
    }

    /// <summary>Binds optional standalone material maps and their per-material strengths.</summary>
    public void BindSurfaceMaps(Texture2D normal, Texture2D specular, Texture2D emissive,
        float normalStrength = 1f, float specularStrength = 1f, float emissiveStrength = 1f)
    {
        if (!IsReady)
            return;
        MaterialChannelBinder.BindTexture(_shader, _locNormalMap, 1, normal);
        MaterialChannelBinder.BindTexture(_shader, _locSpecularMap, 2, specular);
        MaterialChannelBinder.BindTexture(_shader, _locEmissiveMap, 3, emissive);
        SetSurfaceModes(normal.Id > 0 ? 2 : 0, specular.Id > 0 ? 2 : 0, emissive.Id > 0 ? 2 : 0);
        SetSurfaceStrengths(normalStrength, specularStrength, emissiveStrength);
    }

    internal void BeginBox(CompositeMaterial material, Vector2? fallbackVoxelLight = null)
    {
        Raylib.BeginShaderMode(_shader);
        SetVoxelLightMode(false, fallbackVoxelLight ?? Vector2.UnitX);
        SetAlphaCutoff(material.Opacity == VoxelOpacity.Cutout ? 0.5f : 0f);
        BindSurfaceMaps(material.Normal.Texture, material.Specular.Texture, material.Emissive.Texture);
        SetUv(_normalUv, material.Normal);
        SetUv(_specularUv, material.Specular);
        SetUv(_emissiveUv, material.Emissive);

        void SetUv(int location, CompositeTexture channel)
        {
            if (!channel.HasTexture) return;
            var src = material.Albedo.UvRect;
            var dst = channel.UvRect;
            float x = dst.Width / src.Width, y = dst.Height / src.Height;
            var transform = new Vector4(x, y, dst.X - (src.X * x), dst.Y - (src.Y * y));
            Raylib.SetShaderValue(_shader, location, transform, ShaderUniformDataType.Vec4);
        }
    }

    public void ClearSurfaceMaps()
    {
        if (!IsReady)
            return;
        SetSurfaceModes(0, 0, 0);
    }

    private void SetSurfaceModes(int normalMode, int specularMode, int emissiveMode)
    {
        _normalMode = normalMode;
        _specularMode = specularMode;
        _emissiveMode = emissiveMode;
        if (_locNormalMode >= 0)
            Raylib.SetShaderValue(_shader, _locNormalMode, normalMode, ShaderUniformDataType.Int);
        if (_locSpecularMode >= 0)
            Raylib.SetShaderValue(_shader, _locSpecularMode, specularMode, ShaderUniformDataType.Int);
        if (_locEmissiveMode >= 0)
            Raylib.SetShaderValue(_shader, _locEmissiveMode, emissiveMode, ShaderUniformDataType.Int);
    }

    private void SetSurfaceStrengths(float normal, float specular, float emissive)
    {
        _normalStrength = normal;
        _specularStrength = specular;
        _emissiveStrength = emissive;
        if (_locNormalStrength >= 0)
            Raylib.SetShaderValue(_shader, _locNormalStrength, normal, ShaderUniformDataType.Float);
        if (_locSpecularStrength >= 0)
            Raylib.SetShaderValue(_shader, _locSpecularStrength, specular, ShaderUniformDataType.Float);
        if (_locEmissiveStrength >= 0)
            Raylib.SetShaderValue(_shader, _locEmissiveStrength, emissive, ShaderUniformDataType.Float);
    }

    public void UpdateUniforms(Vector3 viewPosition, Vector3 sunDirection, Color fogColor, float fogStart, float fogEnd)
    {
        var fallback = new AtmosphereManager().Evaluate() with
        {
            SunDirection = sunDirection.LengthSquared() > 1e-6f ? Vector3.Normalize(sunDirection) : Vector3.Normalize(new Vector3(0.45f, 0.78f, 0.42f)),
            FogColor = new Vector3(fogColor.R / 255f, fogColor.G / 255f, fogColor.B / 255f),
            ShadowsEnabled = false,
        };
        UpdateAtmosphereUniforms(viewPosition, fallback, fogStart, fogEnd, null, 0, default, default);
    }

    public void UpdateAtmosphereUniforms(
        Vector3 viewPosition,
        in AtmosphereSnapshot atmo,
        float fogStart,
        float fogEnd,
        ShadowMapRenderer? shadowMap,
        int pointLightCount,
        Span<Vector4> lightPosRadius,
        Span<Vector4> lightColorIntensity)
    {
        if (!IsReady)
            return;

        var sunDir = atmo.SunDirection.LengthSquared() > 1e-6f
            ? Vector3.Normalize(atmo.SunDirection)
            : Vector3.Normalize(new Vector3(0.45f, 0.78f, 0.42f));

        if (_locViewPos >= 0) Raylib.SetShaderValue(_shader, _locViewPos, viewPosition, ShaderUniformDataType.Vec3);
        if (_locSunDir >= 0) Raylib.SetShaderValue(_shader, _locSunDir, sunDir, ShaderUniformDataType.Vec3);
        if (_locSunColor >= 0) Raylib.SetShaderValue(_shader, _locSunColor, atmo.SunColor, ShaderUniformDataType.Vec3);
        if (_locSunIntensity >= 0) Raylib.SetShaderValue(_shader, _locSunIntensity, atmo.SunIntensity, ShaderUniformDataType.Float);
        if (_locSkyAmbient >= 0) Raylib.SetShaderValue(_shader, _locSkyAmbient, atmo.SkyAmbientColor, ShaderUniformDataType.Vec3);
        if (_locGroundAmbient >= 0) Raylib.SetShaderValue(_shader, _locGroundAmbient, atmo.GroundAmbientColor, ShaderUniformDataType.Vec3);
        if (_locAmbientIntensity >= 0) Raylib.SetShaderValue(_shader, _locAmbientIntensity, atmo.AmbientIntensity, ShaderUniformDataType.Float);

        if (_locFogColor >= 0) Raylib.SetShaderValue(_shader, _locFogColor, atmo.FogColor, ShaderUniformDataType.Vec3);
        if (_locFogSunScatter >= 0) Raylib.SetShaderValue(_shader, _locFogSunScatter, atmo.FogSunScatterColor, ShaderUniformDataType.Vec3);
        if (_locFogStart >= 0) Raylib.SetShaderValue(_shader, _locFogStart, fogStart, ShaderUniformDataType.Float);
        if (_locFogEnd >= 0) Raylib.SetShaderValue(_shader, _locFogEnd, fogEnd, ShaderUniformDataType.Float);
        if (_locFogDensity >= 0) Raylib.SetShaderValue(_shader, _locFogDensity, atmo.FogDensity, ShaderUniformDataType.Float);
        if (_locFogHeightFalloff >= 0) Raylib.SetShaderValue(_shader, _locFogHeightFalloff, atmo.FogHeightFalloff, ShaderUniformDataType.Float);
        if (_locFogBaseHeight >= 0) Raylib.SetShaderValue(_shader, _locFogBaseHeight, atmo.FogBaseHeight, ShaderUniformDataType.Float);
        if (_locSkyZenith >= 0) Raylib.SetShaderValue(_shader, _locSkyZenith, [atmo.SkyZenithColor.X, atmo.SkyZenithColor.Y, atmo.SkyZenithColor.Z], ShaderUniformDataType.Vec3);
        if (_locSkyHorizon >= 0) Raylib.SetShaderValue(_shader, _locSkyHorizon, [atmo.SkyHorizonColor.X, atmo.SkyHorizonColor.Y, atmo.SkyHorizonColor.Z], ShaderUniformDataType.Vec3);

        bool shadowActive = shadowMap is not null && shadowMap.HasActiveShadowMap && atmo.ShadowsEnabled;
        if (_locShadowEnabled >= 0)
            Raylib.SetShaderValue(_shader, _locShadowEnabled, shadowActive ? 1 : 0, ShaderUniformDataType.Int);
        if (shadowActive && shadowMap is not null)
        {
            shadowMap.BindShadowTexture(ShadowMapRenderer.DefaultShadowTextureSlot);
            if (_locShadowMap >= 0)
                Raylib.SetShaderValue(_shader, _locShadowMap, ShadowMapRenderer.DefaultShadowTextureSlot, ShaderUniformDataType.Int);
            if (_locLightVP >= 0)
                Raylib.SetShaderValueMatrix(_shader, _locLightVP, shadowMap.LightViewProjection);
            if (_locShadowStrength >= 0)
                Raylib.SetShaderValue(_shader, _locShadowStrength, atmo.ShadowStrength, ShaderUniformDataType.Float);
            if (_locShadowTexelSize >= 0)
                Raylib.SetShaderValue(_shader, _locShadowTexelSize, 1.0f / Math.Max(256, shadowMap.MapSize), ShaderUniformDataType.Float);
            if (_locShadowCenter >= 0)
                Raylib.SetShaderValue(_shader, _locShadowCenter, shadowMap.ShadowCenter, ShaderUniformDataType.Vec3);
            if (_locShadowDistance >= 0)
                Raylib.SetShaderValue(_shader, _locShadowDistance, shadowMap.ShadowDistance, ShaderUniformDataType.Float);
        }

        int clampedLights = Math.Clamp(pointLightCount, 0, AtmosphereManager.AbsoluteMaxPointLights);
        if (_locLightCount >= 0)
            Raylib.SetShaderValue(_shader, _locLightCount, clampedLights, ShaderUniformDataType.Int);
        if (clampedLights > 0)
        {
            if (_locLightPosRadius >= 0 && lightPosRadius.Length >= clampedLights)
                Raylib.SetShaderValueV(_shader, _locLightPosRadius, lightPosRadius[..clampedLights], ShaderUniformDataType.Vec4, clampedLights);
            if (_locLightColorIntensity >= 0 && lightColorIntensity.Length >= clampedLights)
                Raylib.SetShaderValueV(_shader, _locLightColorIntensity, lightColorIntensity[..clampedLights], ShaderUniformDataType.Vec4, clampedLights);
        }
    }

    public void Dispose()
    {
        if (_loaded && _shader.Id > 0 && Raylib.IsWindowReady())
        {
            Raylib.UnloadShader(_shader);
        }
        _shader = default;
        _loaded = false;
        _instancingAttempted = false;
        _alphaCutoff = float.NaN;
        _fluidPass = -1;
        _voxelLightEnabled = -1;
        _fallbackVoxelLight = new(float.NaN, float.NaN);
        _cameraSkyExposure = float.NaN;
    }
}
