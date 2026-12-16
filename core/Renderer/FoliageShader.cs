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
using System.Numerics;
using Raylib_cs;

namespace LunarRay.Core.Renderer;

/// <summary>
/// GLSL 330 alpha-cutout foliage shader with rolling wind sway, directional sun + PCF shadows,
/// root ambient occlusion, dynamic local point lights, height/sun-scatter fog, and distance fade.
/// </summary>
public sealed class FoliageShader : IDisposable
{
    private const string VertexShaderGlsl330 = @"
#version 330

in vec3 vertexPosition;
in vec2 vertexTexCoord;
in vec3 vertexNormal;
in vec4 vertexColor;

uniform mat4 mvp;
uniform mat4 matModel;
uniform vec3 viewPos;
uniform float uTime;
uniform float fadeStart;
uniform float fadeEnd;

out vec2 fragTexCoord;
out vec4 fragColor;
out vec3 fragPosition;
out vec3 fragNormal;
out float fragFade;

void main()
{
    fragTexCoord = vertexTexCoord;
    fragColor = vertexColor;
    fragNormal = vertexNormal;

    vec4 worldPos = matModel * vec4(vertexPosition, 1.0);

    float dist = length(viewPos - worldPos.xyz);
    float fade = clamp(1.0 - (dist - fadeStart) / max(fadeEnd - fadeStart, 1.0), 0.0, 1.0);
    fragFade = fade;

    float tipWeight = clamp(1.0 - vertexTexCoord.y, 0.0, 1.0);
    float swayWeight = tipWeight * tipWeight;

    float gust = sin(uTime * 1.85 + worldPos.x * 0.42 + worldPos.z * 0.34)
               + 0.45 * cos(uTime * 2.90 + worldPos.x * 0.85 - worldPos.z * 0.65);

    vec3 pos = vertexPosition;
    pos.x += gust * 0.075 * swayWeight * fade;
    pos.z += gust * 0.045 * swayWeight * fade;
    pos.y -= (1.0 - fade) * 0.55 * tipWeight;

    fragPosition = (matModel * vec4(pos, 1.0)).xyz;
    gl_Position = mvp * vec4(pos, 1.0);
}
";

    private const string FragmentShaderGlsl330 = @"
#version 330

in vec2 fragTexCoord;
in vec4 fragColor;
in vec3 fragPosition;
in vec3 fragNormal;
in float fragFade;

uniform sampler2D texture0;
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

uniform mat4 lightVP;
uniform sampler2D shadowMap;
uniform int shadowEnabled;
uniform float shadowStrength;
uniform float shadowTexelSize;
uniform vec3 shadowCenter;
uniform float shadowDistance;

uniform int uLightCount;
uniform vec4 uLightPosRadius[16];
uniform vec4 uLightColorIntensity[16];
uniform float uCameraSkyExposure;

out vec4 finalColor;

float computeShadow(vec3 worldPos, vec3 N)
{
    if (shadowEnabled == 0)
        return 1.0;

    float camDist = length(worldPos - shadowCenter);
    float edgeFade = 1.0 - smoothstep(shadowDistance * 0.78, shadowDistance * 0.98, camDist);
    if (edgeFade <= 0.001)
        return 1.0;

    vec4 lightClip = lightVP * vec4(worldPos + N * 0.12, 1.0);
    vec3 proj = lightClip.xyz / max(lightClip.w, 1e-5);
    proj = proj * 0.5 + 0.5;
    if (proj.x <= 0.002 || proj.x >= 0.998 || proj.y <= 0.002 || proj.y >= 0.998 || proj.z > 0.999)
        return 1.0;

    float currentDepth = proj.z - 0.0014;
    float mapDepth = texture(shadowMap, proj.xy).r;
    float occ = (currentDepth > mapDepth) ? 1.0 : 0.0;
    return 1.0 - (occ * shadowStrength * edgeFade * 0.85);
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
    if (fragFade <= 0.02) discard;

    vec4 texelColor = texture(texture0, fragTexCoord);
    if (texelColor.a < 0.45) discard;

    vec3 baseColor = texelColor.rgb * colDiffuse.rgb * fragColor.rgb;
    vec3 N = normalize(fragNormal);
    vec3 L = normalize(sunDir);

    float ndotl = dot(N, L);
    float sunDiff = clamp((ndotl + 0.18) / 1.18, 0.0, 1.0);
    float shadowVis = computeShadow(fragPosition, N);

    float skyExposure = clamp(uCameraSkyExposure, 0.0, 1.0);

    float hemi = clamp(N.y * 0.5 + 0.5, 0.0, 1.0);
    vec3 caveFloor = vec3(0.012, 0.014, 0.018);
    vec3 ambient = mix(groundAmbient, skyAmbient, hemi) * ambientIntensity;
    vec3 sunLight = sunColor * (sunIntensity * sunDiff * shadowVis);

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
            float falloff = clamp(1.0 - (dSq / (radius * radius)), 0.0, 1.0);
            float atten = (falloff * falloff) / (1.0 + 0.12 * dSq);
            localLights += uLightColorIntensity[i].rgb * (uLightColorIntensity[i].w * 0.85 * atten);
        }
    }

    float tipHeight = clamp(1.0 - fragTexCoord.y, 0.0, 1.0);
    float rootAo = mix(0.68, 1.05, tipHeight);

    vec3 lit = baseColor * (caveFloor + ambient + sunLight + localLights) * rootAo;

    // Environmental height/exponential fog (atmospheric scattering), independent of the
    // render-distance boundary fade.
    vec3 toFrag = fragPosition - viewPos;
    float dist3 = length(toFrag);
    float distXZ = length(toFrag.xz);
    vec3 viewDir = normalize(toFrag);

    float heightAbove = max(fragPosition.y - fogBaseHeight, 0.0);
    float heightWeight = exp(-heightAbove * fogHeightFalloff);
    float heightFog = 1.0 - exp(-dist3 * fogDensity * heightWeight);
    heightFog *= smoothstep(6.0, 34.0, dist3) * step(fogStart, 50000.0);

    vec3 caveFogColor = vec3(0.008, 0.010, 0.014);
    float sunScatter = pow(max(dot(viewDir, L), 0.0), 4.0) * smoothstep(-0.08, 0.20, L.y);
    vec3 skyEnvFog = mix(fogColor, fogSunScatter, clamp(sunScatter * 0.55, 0.0, 0.65));
    vec3 envFogColor = mix(caveFogColor, skyEnvFog, skyExposure);

    vec3 outRgb = mix(lit, envFogColor, clamp(heightFog * mix(0.35, 0.78, skyExposure), 0.0, 1.0));

    // Render-distance fog (horizontal): fade to the SAME sky colour the dome draws in this
    // exact direction, so fully fogged terrain equals the sky and dissolves into atmosphere.
    float horizonT = clamp((distXZ - fogStart) / max(fogEnd - fogStart, 1.0), 0.0, 1.0);
    horizonT = horizonT * horizonT;
    vec3 horizonTarget = mix(caveFogColor, atmosphereSkyColor(viewDir), skyExposure);
    outRgb = mix(outRgb, horizonTarget, horizonT);

    finalColor = vec4(outRgb, 1.0);
}
";

    private Shader _shader;
    private bool _loaded;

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
    private int _locTime = -1;
    private int _locFadeStart = -1;
    private int _locFadeEnd = -1;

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
    private int _locCameraSkyExposure = -1;
    private float _cameraSkyExposure = float.NaN;

    public bool IsReady => _loaded && _shader.Id > 0;
    public Shader Shader => _shader;

    public bool TryInitialize()
    {
        if (_loaded)
            return IsReady;

        if (!Raylib.IsWindowReady())
            return false;

        try
        {
            _shader = Raylib.LoadShaderFromMemory(VertexShaderGlsl330, FragmentShaderGlsl330);
            if (_shader.Id == 0 || _shader.Id == Rlgl.GetShaderIdDefault())
            {
                _shader = default;
                return false;
            }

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
            _locTime = Raylib.GetShaderLocation(_shader, "uTime");
            _locFadeStart = Raylib.GetShaderLocation(_shader, "fadeStart");
            _locFadeEnd = Raylib.GetShaderLocation(_shader, "fadeEnd");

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
            _locCameraSkyExposure = Raylib.GetShaderLocation(_shader, "uCameraSkyExposure");

            _loaded = true;
            SetCameraSkyExposure(1.0f);
            return true;
        }
        catch
        {
            _loaded = false;
            return false;
        }
    }

    public void UpdateUniforms(
        Vector3 viewPosition,
        Vector3 sunDirection,
        Color fogColor,
        float fogStart,
        float fogEnd,
        float timeSeconds,
        float fadeStart,
        float fadeEnd)
    {
        var fallback = new AtmosphereManager().Evaluate() with
        {
            SunDirection = sunDirection.LengthSquared() > 1e-6f ? Vector3.Normalize(sunDirection) : Vector3.Normalize(new Vector3(0.45f, 0.78f, 0.42f)),
            FogColor = new Vector3(fogColor.R / 255f, fogColor.G / 255f, fogColor.B / 255f),
            ShadowsEnabled = false,
        };
        UpdateAtmosphereUniforms(viewPosition, fallback, fogStart, fogEnd, timeSeconds, fadeStart, fadeEnd, null, 0, default, default);
    }

    public void UpdateAtmosphereUniforms(
        Vector3 viewPosition,
        in AtmosphereSnapshot atmo,
        float fogStart,
        float fogEnd,
        float timeSeconds,
        float fadeStart,
        float fadeEnd,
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

        if (_locTime >= 0) Raylib.SetShaderValue(_shader, _locTime, timeSeconds, ShaderUniformDataType.Float);
        if (_locFadeStart >= 0) Raylib.SetShaderValue(_shader, _locFadeStart, fadeStart, ShaderUniformDataType.Float);
        if (_locFadeEnd >= 0) Raylib.SetShaderValue(_shader, _locFadeEnd, fadeEnd, ShaderUniformDataType.Float);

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

    public void SetCameraSkyExposure(float exposure)
    {
        float clamped = Math.Clamp(exposure, 0f, 1f);
        if (!IsReady || _locCameraSkyExposure < 0 || _cameraSkyExposure == clamped)
            return;
        Raylib.SetShaderValue(_shader, _locCameraSkyExposure, clamped, ShaderUniformDataType.Float);
        _cameraSkyExposure = clamped;
    }

    public void Dispose()
    {
        if (_loaded && _shader.Id > 0 && Raylib.IsWindowReady())
        {
            Raylib.UnloadShader(_shader);
        }
        _shader = default;
        _loaded = false;
        _cameraSkyExposure = float.NaN;
    }
}
