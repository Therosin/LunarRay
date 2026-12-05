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
/// GLSL 330 alpha-cutout foliage shader with rolling wind sway, terrain-normal lighting,
/// root ambient occlusion, atmospheric fog, and smooth distance fade/shrink.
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

    // Distance fade/shrink smoothly collapses grass tips into ground before foliage_distance
    float dist = length(viewPos - worldPos.xyz);
    float fade = clamp(1.0 - (dist - fadeStart) / max(fadeEnd - fadeStart, 1.0), 0.0, 1.0);
    fragFade = fade;

    // uv.y = 0 at tip, 1 at root -> pin roots cleanly to terrain surface, sway tips in rolling gusts
    float tipWeight = clamp(1.0 - vertexTexCoord.y, 0.0, 1.0);
    float swayWeight = tipWeight * tipWeight;

    float gust = sin(uTime * 1.85 + worldPos.x * 0.42 + worldPos.z * 0.34)
               + 0.45 * cos(uTime * 2.90 + worldPos.x * 0.85 - worldPos.z * 0.65);

    vec3 pos = vertexPosition;
    pos.x += gust * 0.075 * swayWeight * fade;
    pos.z += gust * 0.045 * swayWeight * fade;
    // Shrink gently downward as blade approaches fadeEnd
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
uniform vec3 fogColor;
uniform float fogStart;
uniform float fogEnd;

out vec4 finalColor;

void main()
{
    if (fragFade <= 0.02) discard;

    vec4 texelColor = texture(texture0, fragTexCoord);
    if (texelColor.a < 0.45) discard;

    vec3 baseColor = texelColor.rgb * colDiffuse.rgb * fragColor.rgb;

    vec3 N = normalize(fragNormal);
    vec3 L = normalize(sunDir);

    float ndotl = dot(N, L);
    float sunDiff = clamp((ndotl + 0.20) / 1.20, 0.0, 1.0);

    float hemi = clamp(N.y * 0.5 + 0.5, 0.0, 1.0);
    vec3 skyAmbient = vec3(0.58, 0.70, 0.84);
    vec3 groundAmbient = vec3(0.30, 0.28, 0.24);
    vec3 ambient = mix(groundAmbient, skyAmbient, hemi) * 0.64;
    vec3 sunLight = vec3(1.00, 0.96, 0.86) * sunDiff * 0.82;

    // Ground root AO blends grass base naturally into terrain surface
    float tipHeight = clamp(1.0 - fragTexCoord.y, 0.0, 1.0);
    float rootAo = mix(0.68, 1.05, tipHeight);

    vec3 lit = baseColor * (ambient + sunLight) * rootAo;

    float dist = length(viewPos - fragPosition);
    float fogFactor = clamp((dist - fogStart) / max(fogEnd - fogStart, 1.0), 0.0, 1.0);
    fogFactor = fogFactor * fogFactor;

    vec3 outRgb = mix(lit, fogColor, fogFactor);
    finalColor = vec4(outRgb, 1.0);
}
";

    private Shader _shader;
    private bool _loaded;
    private int _locViewPos = -1;
    private int _locSunDir = -1;
    private int _locFogColor = -1;
    private int _locFogStart = -1;
    private int _locFogEnd = -1;
    private int _locTime = -1;
    private int _locFadeStart = -1;
    private int _locFadeEnd = -1;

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
            if (_shader.Id == 0)
                return false;

            _locViewPos = Raylib.GetShaderLocation(_shader, "viewPos");
            _locSunDir = Raylib.GetShaderLocation(_shader, "sunDir");
            _locFogColor = Raylib.GetShaderLocation(_shader, "fogColor");
            _locFogStart = Raylib.GetShaderLocation(_shader, "fogStart");
            _locFogEnd = Raylib.GetShaderLocation(_shader, "fogEnd");
            _locTime = Raylib.GetShaderLocation(_shader, "uTime");
            _locFadeStart = Raylib.GetShaderLocation(_shader, "fadeStart");
            _locFadeEnd = Raylib.GetShaderLocation(_shader, "fadeEnd");
            _loaded = true;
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
        if (_locTime >= 0)
            Raylib.SetShaderValue(_shader, _locTime, timeSeconds, ShaderUniformDataType.Float);
        if (_locFadeStart >= 0)
            Raylib.SetShaderValue(_shader, _locFadeStart, fadeStart, ShaderUniformDataType.Float);
        if (_locFadeEnd >= 0)
            Raylib.SetShaderValue(_shader, _locFadeEnd, fadeEnd, ShaderUniformDataType.Float);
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
