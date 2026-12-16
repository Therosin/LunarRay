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

namespace LunarRay.Core.IO;

/// <summary>
/// GLSL 330 continuous longitudinal illumination shader for fiber-optic IO wires.
/// Evaluates base emissive glow, traffic-scaled traveling wave modulation, and
/// smooth asymmetric data-packet pulses per fragment along <c>fragTexCoord.x</c> (<c>t in [0, 1]</c>).
/// </summary>
internal sealed class WireFiberShader : IDisposable
{
    public const int MaxPackets = 8;

    private const string VertexShaderGlsl330 = @"
#version 330

in vec3 vertexPosition;
in vec2 vertexTexCoord;
in vec3 vertexNormal;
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

uniform vec3 uSignalColor;
uniform float uActive;
uniform float uWavePhase;
uniform float uTraffic;
uniform float uWireSeed;
uniform int uPacketCount;
uniform vec4 uPackets[8];
uniform int uPass;

out vec4 finalColor;

void main()
{
    float t = clamp(fragTexCoord.x, 0.0, 1.0);

    float baseIllum = uActive * 0.68;

    float trafficMod = 0.0;
    if (uActive > 0.5)
    {
        float freq = mix(0.95, 1.85, clamp(uTraffic, 0.0, 1.0));
        float w1 = 0.5 + 0.5 * sin((t * freq - uWavePhase) * 6.2831853 + uWireSeed);
        float w2 = 0.5 + 0.5 * sin((t * (freq * 1.65) - uWavePhase * 1.35) * 6.2831853 + uWireSeed * 2.1);
        float wave = w1 * 0.72 + w2 * 0.28;
        float modAmp = mix(0.14, 0.34, clamp(uTraffic, 0.0, 1.0));
        trafficMod = wave * modAmp;
    }

    float packetSum = 0.0;
    for (int i = 0; i < 8; i++)
    {
        if (i >= uPacketCount) break;
        float headT = uPackets[i].x;
        float tailLen = max(uPackets[i].y, 0.04);
        float inten = uPackets[i].z;
        float d = headT - t;

        float profile;
        if (d < 0.0)
        {
            float lead = 0.028 * (0.85 + 0.15 * inten);
            profile = exp(-(d * d) / (lead * lead));
        }
        else
        {
            profile = exp(-d / (tailLen * 0.42)) * smoothstep(tailLen * 1.35, 0.0, d);
        }
        packetSum += profile * inten * 0.95;
    }

    float illum = baseIllum + trafficMod + packetSum;

    if (uPass == 0)
    {
        float alpha = clamp(0.92 * smoothstep(0.02, 0.22, illum), 0.0, 0.98) * fragColor.a;
        if (alpha < 0.01)
            discard;

        float whiteBlend = smoothstep(0.85, 2.25, illum) * 0.88;
        vec3 col = mix(uSignalColor * clamp(illum * 1.15, 0.0, 1.6), vec3(1.0), whiteBlend);
        finalColor = vec4(col, alpha);
    }
    else
    {
        vec3 idleCol = vec3(42.0, 58.0, 82.0) / 255.0;
        float litMix = clamp(illum * 0.75, 0.0, 1.0);
        vec3 litCol = uSignalColor * (0.48 + 0.32 * clamp(illum, 0.0, 1.5));
        float whiteBlend = smoothstep(1.05, 2.40, illum) * 0.55;
        litCol = mix(litCol, vec3(1.0), whiteBlend);
        vec3 col = mix(idleCol, litCol, litMix);
        float alpha = mix(0.34, 0.54, clamp(illum * 0.55, 0.0, 1.0)) * fragColor.a;
        finalColor = vec4(col, alpha);
    }
}
";

    private readonly Vector4[] _packetBuffer = new Vector4[MaxPackets];
    private Shader _shader;
    private bool _attempted;
    private bool _loaded;
    private int _locSignalColor = -1;
    private int _locActive = -1;
    private int _locWavePhase = -1;
    private int _locTraffic = -1;
    private int _locWireSeed = -1;
    private int _locPacketCount = -1;
    private int _locPackets = -1;
    private int _locPass = -1;

    public bool IsReady => _loaded && _shader.Id > 0;

    public bool TryInitialize()
    {
        if (_loaded)
            return IsReady;
        if (_attempted || !Raylib.IsWindowReady())
            return false;

        _attempted = true;
        try
        {
            _shader = Raylib.LoadShaderFromMemory(VertexShaderGlsl330, FragmentShaderGlsl330);
            if (_shader.Id == 0 || _shader.Id == Rlgl.GetShaderIdDefault())
            {
                _shader = default;
                return false;
            }

            _locSignalColor = Raylib.GetShaderLocation(_shader, "uSignalColor");
            _locActive = Raylib.GetShaderLocation(_shader, "uActive");
            _locWavePhase = Raylib.GetShaderLocation(_shader, "uWavePhase");
            _locTraffic = Raylib.GetShaderLocation(_shader, "uTraffic");
            _locWireSeed = Raylib.GetShaderLocation(_shader, "uWireSeed");
            _locPacketCount = Raylib.GetShaderLocation(_shader, "uPacketCount");
            _locPackets = Raylib.GetShaderLocation(_shader, "uPackets");
            _locPass = Raylib.GetShaderLocation(_shader, "uPass");

            _loaded = true;
            return true;
        }
        catch
        {
            _loaded = false;
            return false;
        }
    }

    public void Begin(
        Vector3 signalColor,
        bool active,
        float wavePhase,
        float traffic,
        float wireSeed,
        ReadOnlySpan<Vector4> packets,
        int packetCount,
        int pass)
    {
        if (!IsReady)
            return;

        Raylib.BeginShaderMode(_shader);
        if (_locSignalColor >= 0)
            Raylib.SetShaderValue(_shader, _locSignalColor, signalColor, ShaderUniformDataType.Vec3);
        if (_locActive >= 0)
            Raylib.SetShaderValue(_shader, _locActive, active ? 1.0f : 0.0f, ShaderUniformDataType.Float);
        if (_locWavePhase >= 0)
            Raylib.SetShaderValue(_shader, _locWavePhase, wavePhase, ShaderUniformDataType.Float);
        if (_locTraffic >= 0)
            Raylib.SetShaderValue(_shader, _locTraffic, Math.Clamp(traffic, 0f, 1f), ShaderUniformDataType.Float);
        if (_locWireSeed >= 0)
            Raylib.SetShaderValue(_shader, _locWireSeed, wireSeed, ShaderUniformDataType.Float);

        int count = Math.Clamp(packetCount, 0, MaxPackets);
        if (_locPacketCount >= 0)
            Raylib.SetShaderValue(_shader, _locPacketCount, count, ShaderUniformDataType.Int);
        if (_locPackets >= 0 && count > 0)
        {
            packets[..count].CopyTo(_packetBuffer);
            Raylib.SetShaderValueV(_shader, _locPackets, _packetBuffer, ShaderUniformDataType.Vec4, count);
        }
        if (_locPass >= 0)
            Raylib.SetShaderValue(_shader, _locPass, pass, ShaderUniformDataType.Int);
    }

    public void End()
    {
        if (!IsReady)
            return;
        Rlgl.DrawRenderBatchActive();
        Raylib.EndShaderMode();
    }

    public void Dispose()
    {
        if (_loaded && _shader.Id > 0 && Raylib.IsWindowReady())
        {
            Raylib.UnloadShader(_shader);
        }
        _shader = default;
        _loaded = false;
        _attempted = false;
    }
}
