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

namespace LunarRay.Core.Renderer;

/// <summary>
/// GLSL 330 procedural animated fire shader for torch and campfire flame quads.
/// Computes upward-scrolling 2D FBM turbulence inside a tapered teardrop flame envelope
/// with a blackbody core-to-ember color ramp.
/// </summary>
public sealed class FireShader : IDisposable
{
    private const string VertexShaderGlsl330 = @"
#version 330

in vec3 vertexPosition;
in vec2 vertexTexCoord;
in vec4 vertexColor;

uniform mat4 mvp;

out vec2 fragTexCoord;
out vec4 fragColor;

void main()
{
    fragTexCoord = vertexTexCoord;
    fragColor = vertexColor;
    gl_Position = mvp * vec4(vertexPosition, 1.0);
}
";

    private const string FragmentShaderGlsl330 = @"
#version 330

in vec2 fragTexCoord;
in vec4 fragColor;

uniform float uTime;
uniform float uIntensity;
uniform vec3 uCoreColor;
uniform vec3 uMidColor;
uniform vec3 uTipColor;

out vec4 finalColor;

float hash21(vec2 p)
{
    p = fract(p * vec2(127.1, 311.7));
    p += dot(p, p + 34.23);
    return fract(p.x * p.y);
}

float noise2D(vec2 p)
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

float fbm(vec2 p)
{
    float v = 0.0;
    float amp = 0.5;
    for (int i = 0; i < 4; i++)
    {
        v += amp * noise2D(p);
        p = p * 2.07 + vec2(13.1, 7.7);
        amp *= 0.5;
    }
    return v;
}

void main()
{
    vec2 uv = clamp(fragTexCoord, 0.0, 1.0);
    float y = uv.y;

    // Gentle side-to-side flame sway growing toward the tip
    float sway = (sin(uTime * 7.2 + y * 4.5) * 0.06 + cos(uTime * 11.4 - y * 6.0) * 0.035) * y;
    float dx = (uv.x - 0.5) - sway;

    // Upward-scrolling multi-octave turbulence
    vec2 nUv = vec2(uv.x * 3.4, y * 2.8 - uTime * 3.1);
    float turb = fbm(nUv);
    float detail = fbm(vec2(uv.x * 7.2 + 4.1, y * 5.6 - uTime * 4.8));

    // Tapered teardrop width profile (bulges near y=0.22, tapers to tip near y=0.95)
    float baseRound = smoothstep(0.0, 0.16, y);
    float taper = pow(max(1.0 - y, 0.0), 0.72);
    float halfWidth = 0.34 * baseRound * taper + 0.025;

    // Warp distance from centerline with noise so tongues of fire lick upward
    float radial = abs(dx) / max(halfWidth, 0.01);
    float heightPulse = 0.86 + 0.14 * sin(uTime * 12.5 + turb * 3.0);
    float yFade = smoothstep(0.98 * heightPulse, 0.32, y);

    float shape = (1.0 - smoothstep(0.35, 1.05, radial + (turb - 0.45) * 0.75)) * baseRound;
    float wisps = smoothstep(0.38, 0.88, turb * 0.65 + detail * 0.35) * (1.0 - radial * 0.75);
    float flame = clamp(shape * yFade + wisps * yFade * 0.42, 0.0, 1.0);

    // Core heat factor: brightest at lower-center
    float coreMask = clamp(1.0 - radial * 1.35, 0.0, 1.0) * smoothstep(0.04, 0.20, y) * smoothstep(0.70, 0.16, y);
    float heat = clamp(flame * 0.80 + coreMask * 0.65, 0.0, 1.0);

    vec3 col = mix(uTipColor, uMidColor, smoothstep(0.10, 0.58, heat));
    col = mix(col, uCoreColor, smoothstep(0.55, 0.96, heat));

    float alpha = clamp(flame * 1.45, 0.0, 1.0) * clamp(uIntensity, 0.0, 1.5) * fragColor.a;
    if (alpha < 0.02)
        discard;

    finalColor = vec4(col * alpha, alpha);
}
";

    public static readonly Vector3 DefaultCoreColor = new(1.00f, 0.96f, 0.78f);
    public static readonly Vector3 DefaultMidColor = new(1.00f, 0.54f, 0.12f);
    public static readonly Vector3 DefaultTipColor = new(0.84f, 0.16f, 0.03f);

    private Shader _shader;
    private bool _loaded;
    private int _locTime = -1;
    private int _locIntensity = -1;
    private int _locCoreColor = -1;
    private int _locMidColor = -1;
    private int _locTipColor = -1;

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

            _locTime = Raylib.GetShaderLocation(_shader, "uTime");
            _locIntensity = Raylib.GetShaderLocation(_shader, "uIntensity");
            _locCoreColor = Raylib.GetShaderLocation(_shader, "uCoreColor");
            _locMidColor = Raylib.GetShaderLocation(_shader, "uMidColor");
            _locTipColor = Raylib.GetShaderLocation(_shader, "uTipColor");

            if (_locCoreColor >= 0)
                Raylib.SetShaderValue(_shader, _locCoreColor, DefaultCoreColor, ShaderUniformDataType.Vec3);
            if (_locMidColor >= 0)
                Raylib.SetShaderValue(_shader, _locMidColor, DefaultMidColor, ShaderUniformDataType.Vec3);
            if (_locTipColor >= 0)
                Raylib.SetShaderValue(_shader, _locTipColor, DefaultTipColor, ShaderUniformDataType.Vec3);

            _loaded = true;
            Update(0f, 1f);
            return true;
        }
        catch
        {
            _loaded = false;
            return false;
        }
    }

    public void Update(
        float elapsedTime,
        float intensity = 1f,
        Vector3? coreColor = null,
        Vector3? midColor = null,
        Vector3? tipColor = null)
    {
        if (!IsReady)
            return;

        if (_locTime >= 0)
            Raylib.SetShaderValue(_shader, _locTime, elapsedTime, ShaderUniformDataType.Float);
        if (_locIntensity >= 0)
            Raylib.SetShaderValue(_shader, _locIntensity, Math.Clamp(intensity, 0f, 1.5f), ShaderUniformDataType.Float);
        if (_locCoreColor >= 0)
            Raylib.SetShaderValue(_shader, _locCoreColor, coreColor ?? DefaultCoreColor, ShaderUniformDataType.Vec3);
        if (_locMidColor >= 0)
            Raylib.SetShaderValue(_shader, _locMidColor, midColor ?? DefaultMidColor, ShaderUniformDataType.Vec3);
        if (_locTipColor >= 0)
            Raylib.SetShaderValue(_shader, _locTipColor, tipColor ?? DefaultTipColor, ShaderUniformDataType.Vec3);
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
