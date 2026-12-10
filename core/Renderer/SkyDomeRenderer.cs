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
/// Procedural GLSL 330 sky dome drawn first inside <c>BeginMode3D</c> (depth write/test off),
/// matching <see cref="AtmosphereSnapshot"/> zenith/horizon gradients, sun disc, Mie scatter halo,
/// and subtle night starfield so distant fogged terrain blends seamlessly into the sky.
/// </summary>
public sealed class SkyDomeRenderer : IDisposable
{
    private const string VertexShaderGlsl330 = @"
#version 330

in vec3 vertexPosition;

uniform mat4 mvp;

out vec3 fragDir;

void main()
{
    fragDir = vertexPosition;
    gl_Position = mvp * vec4(vertexPosition, 1.0);
}
";

    private const string FragmentShaderGlsl330 = @"
#version 330

in vec3 fragDir;

uniform vec3 sunDir;
uniform vec3 sunColor;
uniform vec3 skyZenith;
uniform vec3 skyHorizon;
uniform vec3 fogSunScatter;
uniform float starVisibility;

out vec4 finalColor;

float hash31(vec3 p)
{
    p = fract(p * vec3(443.8975, 397.2973, 491.1871));
    p += dot(p, p.yxz + 19.19);
    return fract((p.x + p.y) * p.z);
}

void main()
{
    vec3 dir = normalize(fragDir);
    vec3 L = normalize(sunDir);

    // Smooth atmospheric zenith-to-horizon Rayleigh gradient
    float h = clamp(dir.y, 0.0, 1.0);
    float horizonCurve = pow(1.0 - h, 2.35);
    vec3 sky = mix(skyZenith, skyHorizon, horizonCurve);

    // Subtle ground hemisphere tint below horizon
    if (dir.y < 0.0)
    {
        vec3 lower = mix(skyHorizon * 0.72, skyZenith * 0.45, clamp(-dir.y * 2.5, 0.0, 1.0));
        sky = mix(skyHorizon, lower, smoothstep(0.0, -0.22, dir.y));
    }

    // Mie forward-scattering glow + crisp sun disc (when sun is above/near horizon)
    float sunDot = dot(dir, L);
    float dayVis = smoothstep(-0.08, 0.14, L.y);
    float wideHalo = pow(max(sunDot, 0.0), 6.0) * 0.34 * (0.35 + 0.65 * horizonCurve) * dayVis;
    float tightHalo = pow(max(sunDot, 0.0), 64.0) * 0.55 * dayVis;
    float sunDisc = smoothstep(0.9988, 0.99945, sunDot) * 1.45 * dayVis;

    sky += fogSunScatter * wideHalo;
    sky += sunColor * (tightHalo + sunDisc);

    // Crisp night stars & subtle moon halo when sun drops below horizon
    if (starVisibility > 0.01 && dir.y > 0.02)
    {
        vec3 cell = floor(dir * 165.0);
        float rnd = hash31(cell);
        if (rnd > 0.9955)
        {
            float starB = (rnd - 0.9955) / 0.0045;
            float horizonFade = smoothstep(0.02, 0.25, dir.y);
            sky += vec3(0.84, 0.90, 1.0) * (starB * starB * 0.95 * starVisibility * horizonFade);
        }
    }

    finalColor = vec4(sky, 1.0);
}
";

    private Shader _shader;
    private Mesh _cubeMesh;
    private Material _material;
    private bool _initialized;

    private int _locSunDir = -1;
    private int _locSunColor = -1;
    private int _locSkyZenith = -1;
    private int _locSkyHorizon = -1;
    private int _locFogSunScatter = -1;
    private int _locStarVis = -1;

    public bool IsReady => _initialized && _shader.Id > 0 && _cubeMesh.VaoId > 0;

    public bool TryInitialize()
    {
        if (_initialized)
            return IsReady;
        if (!Raylib.IsWindowReady())
            return false;

        try
        {
            _shader = Raylib.LoadShaderFromMemory(VertexShaderGlsl330, FragmentShaderGlsl330);
            if (_shader.Id == 0)
                return false;

            _locSunDir = Raylib.GetShaderLocation(_shader, "sunDir");
            _locSunColor = Raylib.GetShaderLocation(_shader, "sunColor");
            _locSkyZenith = Raylib.GetShaderLocation(_shader, "skyZenith");
            _locSkyHorizon = Raylib.GetShaderLocation(_shader, "skyHorizon");
            _locFogSunScatter = Raylib.GetShaderLocation(_shader, "fogSunScatter");
            _locStarVis = Raylib.GetShaderLocation(_shader, "starVisibility");

            _cubeMesh = Raylib.GenMeshCube(2f, 2f, 2f);
            _material = Raylib.LoadMaterialDefault();
            _material.Shader = _shader;
            _initialized = true;
            return true;
        }
        catch
        {
            _initialized = false;
            return false;
        }
    }

    public void Draw3D(Vector3 cameraPosition, in AtmosphereSnapshot atmo)
    {
        if (!Raylib.IsWindowReady())
            return;
        if (!_initialized && !TryInitialize())
            return;
        if (!IsReady)
            return;

        // Upload sky uniforms
        if (_locSunDir >= 0)
            Raylib.SetShaderValue(_shader, _locSunDir, [atmo.SunDirection.X, atmo.SunDirection.Y, atmo.SunDirection.Z], ShaderUniformDataType.Vec3);
        if (_locSunColor >= 0)
            Raylib.SetShaderValue(_shader, _locSunColor, [atmo.SunColor.X, atmo.SunColor.Y, atmo.SunColor.Z], ShaderUniformDataType.Vec3);
        if (_locSkyZenith >= 0)
            Raylib.SetShaderValue(_shader, _locSkyZenith, [atmo.SkyZenithColor.X, atmo.SkyZenithColor.Y, atmo.SkyZenithColor.Z], ShaderUniformDataType.Vec3);
        if (_locSkyHorizon >= 0)
            Raylib.SetShaderValue(_shader, _locSkyHorizon, [atmo.SkyHorizonColor.X, atmo.SkyHorizonColor.Y, atmo.SkyHorizonColor.Z], ShaderUniformDataType.Vec3);
        if (_locFogSunScatter >= 0)
            Raylib.SetShaderValue(_shader, _locFogSunScatter, [atmo.FogSunScatterColor.X, atmo.FogSunScatterColor.Y, atmo.FogSunScatterColor.Z], ShaderUniformDataType.Vec3);
        if (_locStarVis >= 0)
            Raylib.SetShaderValue(_shader, _locStarVis, atmo.StarVisibility, ShaderUniformDataType.Float);

        // Draw centered on camera with depth test/mask off so terrain always draws cleanly over it
        var srt = Matrix4x4.CreateScale(32f) * Matrix4x4.CreateTranslation(cameraPosition);
        var transform = Matrix4x4.Transpose(srt);

        Rlgl.DisableBackfaceCulling();
        Rlgl.DisableDepthTest();
        Rlgl.DisableDepthMask();
        Raylib.DrawMesh(_cubeMesh, _material, transform);
        Rlgl.EnableDepthMask();
        Rlgl.EnableDepthTest();
        Rlgl.EnableBackfaceCulling();
    }

    public void Dispose()
    {
        if (_initialized && Raylib.IsWindowReady())
        {
            if (_cubeMesh.VaoId > 0)
                Raylib.UnloadMesh(_cubeMesh);
            _material.Shader = default;
            if (_shader.Id > 0)
                Raylib.UnloadShader(_shader);
        }
        _cubeMesh = default;
        _shader = default;
        _material = default;
        _initialized = false;
    }
}
