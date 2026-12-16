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
using LunarRay.Lua;
using MoonSharp.Interpreter;
using Raylib_cs;

namespace LunarRay.Core.World;

/// <summary>
/// Resolved per-frame lighting, sky, fog, and shadow budget state consumed by shaders and renderers.
/// </summary>
public readonly record struct AtmosphereSnapshot(
    float TimeOfDay,
    Vector3 SunDirection,
    Vector3 SunColor,
    float SunIntensity,
    Vector3 SkyZenithColor,
    Vector3 SkyHorizonColor,
    Vector3 SkyAmbientColor,
    Vector3 GroundAmbientColor,
    float AmbientIntensity,
    bool FogEnabled,
    Vector3 FogColor,
    Vector3 FogSunScatterColor,
    float FogDensity,
    float FogHeightFalloff,
    float FogBaseHeight,
    float FogStartRatio,
    float FogEndRatio,
    bool ShadowsEnabled,
    int ShadowMapSize,
    float ShadowDistance,
    float ShadowStrength,
    int MaxPointLights,
    float PointLightDistance,
    float StarVisibility);

public sealed class SavedAtmosphereState
{
    public float TimeOfDay { get; set; } = 10.0f;
    public float TimeScale { get; set; }
    public bool? ShadowsEnabled { get; set; }
    public float? ShadowDistance { get; set; }
    public float? ShadowStrength { get; set; }
    public bool? FogEnabled { get; set; }
    public float? FogDensity { get; set; }
    public float? FogHeightFalloff { get; set; }
    public float? FogBaseHeight { get; set; }
}

/// <summary>
/// Game-agnostic atmosphere, time-of-day, directional sun, sky gradient, height-fog,
/// and independent shadow/point-light budget controller exposed to Lua via <c>Atmosphere.*</c>.
/// </summary>
public sealed class AtmosphereManager
{
    public const int AbsoluteMaxPointLights = 16;

    public float TimeOfDay { get; private set; } = 10.0f;
    public float TimeScale { get; set; }

    // Optional manual overrides (null = derived automatically from TimeOfDay)
    public Vector3? SunDirectionOverride { get; set; }
    public Vector3? SunColorOverride { get; set; }
    public float? SunIntensityOverride { get; set; }
    public Vector3? SkyZenithOverride { get; set; }
    public Vector3? SkyHorizonOverride { get; set; }
    public Vector3? SkyAmbientOverride { get; set; }
    public Vector3? GroundAmbientOverride { get; set; }
    public float? AmbientIntensityOverride { get; set; }
    public Vector3? FogColorOverride { get; set; }
    public Vector3? FogSunScatterOverride { get; set; }

    // Fog tuning (height + exponential + distance falloff)
    public bool FogEnabled { get; set; } = true;
    public float FogDensity { get; set; } = 0.0042f;
    public float FogHeightFalloff { get; set; } = 0.028f;
    public float FogBaseHeight { get; set; } = 18.0f;
    public float FogStartRatio { get; set; } = 0.25f;
    public float FogEndRatio { get; set; } = 0.98f;

    // Independent rendering performance budgets (decoupled from terrain load_radius)
    public bool ShadowsEnabled { get; set; } = true;
    public int ShadowMapSize { get; private set; } = 2048;
    public float ShadowDistance { get; private set; } = 110.0f;
    public float ShadowStrength { get; private set; } = 0.95f;
    public int MaxPointLights { get; private set; } = 12;
    public float PointLightDistance { get; private set; } = 96.0f;

    public AtmosphereManager(EngineSettings? settings = null)
    {
        if (settings is not null)
            ApplySettings(settings);
    }

    public void ApplySettings(EngineSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        SetTimeOfDay(settings.TimeOfDay);
        TimeScale = MathF.Max(0f, settings.TimeScale);
        FogEnabled = settings.FogEnabled;
        FogStartRatio = Math.Clamp(settings.FogStartRatio, 0.05f, 0.95f);
        FogEndRatio = Math.Clamp(settings.FogEndRatio, FogStartRatio + 0.05f, 1.5f);
        FogDensity = Math.Clamp(settings.FogDensity, 0f, 0.08f);
        FogHeightFalloff = Math.Clamp(settings.FogHeightFalloff, 0f, 0.25f);
        FogBaseHeight = settings.FogBaseHeight;

        ShadowsEnabled = settings.ShadowsEnabled;
        SetShadowMapSize(settings.EffectiveShadowMapSize);
        SetShadowDistance(settings.ShadowDistance);
        SetShadowStrength(settings.ShadowStrength);
        SetMaxPointLights(settings.MaxPointLights);
        SetPointLightDistance(settings.PointLightDistance);
    }

    public void SetTimeOfDay(float hours)
    {
        if (!float.IsFinite(hours))
            return;
        float wrapped = hours % 24f;
        if (wrapped < 0f) wrapped += 24f;
        TimeOfDay = wrapped;
    }

    public void SetShadowMapSize(int size)
    {
        // Clamp to clean power-of-two bounds [512..4096]
        int clamped = Math.Clamp(size, 512, 4096);
        int pot = 512;
        while (pot < clamped && pot < 4096)
            pot <<= 1;
        ShadowMapSize = pot;
    }

    public void SetShadowDistance(float dist)
    {
        if (float.IsFinite(dist))
            ShadowDistance = Math.Clamp(dist, 24f, 320f);
    }

    public void SetShadowStrength(float strength)
    {
        if (float.IsFinite(strength))
            ShadowStrength = Math.Clamp(strength, 0f, 1f);
    }

    public void SetMaxPointLights(int count)
        => MaxPointLights = Math.Clamp(count, 0, AbsoluteMaxPointLights);

    public void SetPointLightDistance(float dist)
    {
        if (float.IsFinite(dist))
            PointLightDistance = Math.Clamp(dist, 8f, 320f);
    }

    public void ResetOverrides()
    {
        SunDirectionOverride = null;
        SunColorOverride = null;
        SunIntensityOverride = null;
        SkyZenithOverride = null;
        SkyHorizonOverride = null;
        SkyAmbientOverride = null;
        GroundAmbientOverride = null;
        AmbientIntensityOverride = null;
        FogColorOverride = null;
        FogSunScatterOverride = null;
    }

    public void Update(float dt)
    {
        if (TimeScale > 0f && dt > 0f && float.IsFinite(dt))
            SetTimeOfDay(TimeOfDay + (dt * TimeScale));
    }

    public AtmosphereSnapshot Evaluate()
    {
        // Solar arc: 6:00 sunrise (east +X), 12:00 high south-east/north-west tilt, 18:00 sunset (west -X)
        float angle = ((TimeOfDay - 6.0f) / 24.0f) * MathF.Tau;
        float elev = MathF.Sin(angle);
        float horiz = MathF.Cos(angle);

        // Slight azimuth tilt so noon shadows still show readable directional relief
        var autoSunDir = Vector3.Normalize(new Vector3(horiz * 0.88f, elev, 0.36f + (MathF.Abs(elev) * 0.14f)));
        var sunDir = SunDirectionOverride.HasValue && SunDirectionOverride.Value.LengthSquared() > 1e-6f
            ? Vector3.Normalize(SunDirectionOverride.Value)
            : autoSunDir;

        float sunHeight = sunDir.Y; // [-1..+1]
        float dayT = SmoothStep(-0.08f, 0.24f, sunHeight);
        float duskBand = MathF.Exp(-MathF.Pow((sunHeight - 0.05f) / 0.16f, 2f));
        float nightT = 1f - dayT;

        // Sun light color: warm gold at dawn/dusk, crisp warm white at noon, cool pale moonlight at night
        var noonSun = new Vector3(1.00f, 0.96f, 0.88f);
        var goldenSun = new Vector3(1.00f, 0.60f, 0.30f);
        var moonLight = new Vector3(0.42f, 0.56f, 0.82f);

        var daySunCol = Vector3.Lerp(noonSun, goldenSun, Math.Clamp(duskBand * 0.92f, 0f, 1f));
        var autoSunColor = Vector3.Lerp(moonLight, daySunCol, dayT);
        float autoSunIntensity = MathHelperLerp(0.24f, 0.96f, dayT) + (duskBand * 0.08f);

        // Effective light direction: when sun dips below horizon, cast subtle moonlight from opposite arc
        var activeLightDir = sunHeight >= -0.02f
            ? sunDir
            : Vector3.Normalize(new Vector3(-sunDir.X, MathF.Max(0.18f, -sunDir.Y), -sunDir.Z));

        // Sky zenith & horizon gradients
        var dayZenith = new Vector3(0.20f, 0.45f, 0.82f);
        var duskZenith = new Vector3(0.18f, 0.22f, 0.44f);
        var nightZenith = new Vector3(0.03f, 0.05f, 0.11f);
        var autoZenith = Vector3.Lerp(nightZenith, Vector3.Lerp(dayZenith, duskZenith, duskBand * 0.78f), dayT);

        var dayHorizon = new Vector3(0.68f, 0.80f, 0.92f);
        var duskHorizon = new Vector3(0.95f, 0.54f, 0.34f);
        var nightHorizon = new Vector3(0.07f, 0.10f, 0.18f);
        var autoHorizon = Vector3.Lerp(nightHorizon, Vector3.Lerp(dayHorizon, duskHorizon, duskBand * 0.88f), dayT);

        // Hemisphere ambient: intentionally moderate so shadows and vertex AO carve strong depth
        var autoSkyAmb = Vector3.Lerp(new Vector3(0.14f, 0.19f, 0.32f), new Vector3(0.52f, 0.65f, 0.84f), dayT);
        var autoGroundAmb = Vector3.Lerp(new Vector3(0.06f, 0.07f, 0.10f), new Vector3(0.26f, 0.23f, 0.19f), dayT);
        float autoAmbIntensity = MathHelperLerp(0.40f, 0.48f, dayT);

        // Atmospheric fog colors (base horizon + warm sun forward-scattering tint)
        var autoFogColor = Vector3.Lerp(autoHorizon, autoZenith, 0.14f);
        var autoFogSun = Vector3.Lerp(new Vector3(0.25f, 0.34f, 0.52f), Vector3.Lerp(new Vector3(1.00f, 0.92f, 0.76f), new Vector3(1.00f, 0.58f, 0.28f), duskBand), dayT);

        float starVis = SmoothStep(0.04f, -0.18f, sunHeight);

        return new AtmosphereSnapshot(
            TimeOfDay: TimeOfDay,
            SunDirection: activeLightDir,
            SunColor: SunColorOverride ?? autoSunColor,
            SunIntensity: SunIntensityOverride ?? autoSunIntensity,
            SkyZenithColor: SkyZenithOverride ?? autoZenith,
            SkyHorizonColor: SkyHorizonOverride ?? autoHorizon,
            SkyAmbientColor: SkyAmbientOverride ?? autoSkyAmb,
            GroundAmbientColor: GroundAmbientOverride ?? autoGroundAmb,
            AmbientIntensity: AmbientIntensityOverride ?? autoAmbIntensity,
            FogEnabled: FogEnabled,
            FogColor: FogColorOverride ?? autoFogColor,
            FogSunScatterColor: FogSunScatterOverride ?? autoFogSun,
            FogDensity: FogDensity,
            FogHeightFalloff: FogHeightFalloff,
            FogBaseHeight: FogBaseHeight,
            FogStartRatio: FogStartRatio,
            FogEndRatio: FogEndRatio,
            ShadowsEnabled: ShadowsEnabled,
            ShadowMapSize: ShadowMapSize,
            ShadowDistance: ShadowDistance,
            ShadowStrength: ShadowStrength * MathHelperLerp(0.45f, 1.0f, dayT),
            MaxPointLights: MaxPointLights,
            PointLightDistance: PointLightDistance,
            StarVisibility: Math.Clamp(starVis * nightT, 0f, 1f));
    }

    public SavedAtmosphereState ExportState() => new()
    {
        TimeOfDay = TimeOfDay,
        TimeScale = TimeScale,
        ShadowsEnabled = ShadowsEnabled,
        ShadowDistance = ShadowDistance,
        ShadowStrength = ShadowStrength,
        FogEnabled = FogEnabled,
        FogDensity = FogDensity,
        FogHeightFalloff = FogHeightFalloff,
        FogBaseHeight = FogBaseHeight,
    };

    public void RestoreState(SavedAtmosphereState? state)
    {
        // Always clear transient manual overrides from any previously loaded world before restoring.
        ResetOverrides();
        if (state is null)
            return;
        SetTimeOfDay(state.TimeOfDay);
        TimeScale = MathF.Max(0f, state.TimeScale);
        if (state.ShadowsEnabled.HasValue) ShadowsEnabled = state.ShadowsEnabled.Value;
        if (state.ShadowDistance.HasValue) SetShadowDistance(state.ShadowDistance.Value);
        if (state.ShadowStrength.HasValue) SetShadowStrength(state.ShadowStrength.Value);
        if (state.FogEnabled.HasValue) FogEnabled = state.FogEnabled.Value;
        if (state.FogDensity.HasValue) FogDensity = Math.Clamp(state.FogDensity.Value, 0f, 0.08f);
        if (state.FogHeightFalloff.HasValue) FogHeightFalloff = Math.Clamp(state.FogHeightFalloff.Value, 0f, 0.25f);
        if (state.FogBaseHeight.HasValue) FogBaseHeight = state.FogBaseHeight.Value;
    }

    [LuaBindingGroup("Atmosphere")]
    [LuaBinding("Atmosphere.GetTimeOfDay", "", "number", "get time of day.")]
    [LuaBinding("Atmosphere.SetTimeOfDay", "h:number", "void", "set time of day.")]
    [LuaBinding("Atmosphere.GetTimeScale", "", "number", "get time scale.")]
    [LuaBinding("Atmosphere.SetTimeScale", "s:number", "void", "set time scale.")]
    [LuaBinding("Atmosphere.SetSun", "opts:any", "void", "set sun.")]
    [LuaBinding("Atmosphere.SetSky", "opts:any", "void", "set sky.")]
    [LuaBinding("Atmosphere.SetFog", "opts:any", "void", "set fog.")]
    [LuaBinding("Atmosphere.ResetOverrides", "", "void", "reset overrides.")]
    [LuaBinding("Atmosphere.IsShadowsEnabled", "", "boolean", "is shadows enabled.")]
    [LuaBinding("Atmosphere.SetShadowsEnabled", "v:boolean", "void", "set shadows enabled.")]
    [LuaBinding("Atmosphere.GetShadowMapSize", "", "integer", "get shadow map size.")]
    [LuaBinding("Atmosphere.SetShadowMapSize", "arg1:integer", "void", "set shadow map size.")]
    [LuaBinding("Atmosphere.GetShadowDistance", "", "number", "get shadow distance.")]
    [LuaBinding("Atmosphere.SetShadowDistance", "d:number", "void", "set shadow distance.")]
    [LuaBinding("Atmosphere.GetShadowStrength", "", "number", "get shadow strength.")]
    [LuaBinding("Atmosphere.SetShadowStrength", "s:number", "void", "set shadow strength.")]
    [LuaBinding("Atmosphere.GetMaxPointLights", "", "integer", "get max point lights.")]
    [LuaBinding("Atmosphere.SetMaxPointLights", "arg1:integer", "void", "set max point lights.")]
    [LuaBinding("Atmosphere.GetPointLightDistance", "", "number", "get point light distance.")]
    [LuaBinding("Atmosphere.SetPointLightDistance", "d:number", "void", "set point light distance.")]
    [LuaBinding("Atmosphere.GetState", "", "any", "get state.")]
    public void BindLua(LuaState lua)
    {
        ArgumentNullException.ThrowIfNull(lua);

        lua.RegisterFunction("Atmosphere.GetTimeOfDay", new Func<double>(() => TimeOfDay));
        lua.RegisterFunction("Atmosphere.SetTimeOfDay", new Action<double>(h => SetTimeOfDay((float)h)));
        lua.RegisterFunction("Atmosphere.GetTimeScale", new Func<double>(() => TimeScale));
        lua.RegisterFunction("Atmosphere.SetTimeScale", new Action<double>(s => TimeScale = MathF.Max(0f, (float)s)));

        lua.RegisterFunction("Atmosphere.SetSun", new Action<DynValue>(opts =>
        {
            if (opts.Type != DataType.Table || opts.Table is null) return;
            var t = opts.Table;
            if (TryReadVec3(t.Get("dir"), out var dir) && dir.LengthSquared() > 1e-6f)
                SunDirectionOverride = Vector3.Normalize(dir);
            if (TryReadRgb01(t.Get("color"), out var col))
                SunColorOverride = col;
            var inten = t.Get("intensity");
            if (inten.Type == DataType.Number)
                SunIntensityOverride = Math.Clamp((float)inten.Number, 0f, 4f);
            var ss = t.Get("shadowStrength");
            if (ss.Type == DataType.Number)
                SetShadowStrength((float)ss.Number);
        }));

        lua.RegisterFunction("Atmosphere.SetSky", new Action<DynValue>(opts =>
        {
            if (opts.Type != DataType.Table || opts.Table is null) return;
            var t = opts.Table;
            if (TryReadRgb01(t.Get("zenith"), out var z)) SkyZenithOverride = z;
            if (TryReadRgb01(t.Get("horizon"), out var h)) SkyHorizonOverride = h;
            if (TryReadRgb01(t.Get("skyAmbient"), out var sa)) SkyAmbientOverride = sa;
            if (TryReadRgb01(t.Get("groundAmbient"), out var ga)) GroundAmbientOverride = ga;
            var ai = t.Get("ambientIntensity");
            if (ai.Type == DataType.Number)
                AmbientIntensityOverride = Math.Clamp((float)ai.Number, 0f, 2f);
        }));

        lua.RegisterFunction("Atmosphere.SetFog", new Action<DynValue>(opts =>
        {
            if (opts.Type != DataType.Table || opts.Table is null) return;
            var t = opts.Table;
            var en = t.Get("enabled");
            if (!en.IsNil()) FogEnabled = en.CastToBool();
            if (TryReadRgb01(t.Get("color"), out var fc)) FogColorOverride = fc;
            if (TryReadRgb01(t.Get("sunTint"), out var sc)) FogSunScatterOverride = sc;
            var d = t.Get("density");
            if (d.Type == DataType.Number) FogDensity = Math.Clamp((float)d.Number, 0f, 0.08f);
            var hf = t.Get("heightFalloff");
            if (hf.Type == DataType.Number) FogHeightFalloff = Math.Clamp((float)hf.Number, 0f, 0.25f);
            var bh = t.Get("baseHeight");
            if (bh.Type == DataType.Number) FogBaseHeight = (float)bh.Number;
            var sr = t.Get("startRatio");
            if (sr.Type == DataType.Number) FogStartRatio = Math.Clamp((float)sr.Number, 0.05f, 0.95f);
            var er = t.Get("endRatio");
            if (er.Type == DataType.Number) FogEndRatio = Math.Clamp((float)er.Number, FogStartRatio + 0.05f, 1.5f);
        }));

        lua.RegisterFunction("Atmosphere.ResetOverrides", new Action(ResetOverrides));

        lua.RegisterFunction("Atmosphere.IsShadowsEnabled", new Func<bool>(() => ShadowsEnabled));
        lua.RegisterFunction("Atmosphere.SetShadowsEnabled", new Action<bool>(v => ShadowsEnabled = v));
        lua.RegisterFunction("Atmosphere.GetShadowMapSize", new Func<int>(() => ShadowMapSize));
        lua.RegisterFunction("Atmosphere.SetShadowMapSize", new Action<int>(SetShadowMapSize));
        lua.RegisterFunction("Atmosphere.GetShadowDistance", new Func<double>(() => ShadowDistance));
        lua.RegisterFunction("Atmosphere.SetShadowDistance", new Action<double>(d => SetShadowDistance((float)d)));
        lua.RegisterFunction("Atmosphere.GetShadowStrength", new Func<double>(() => ShadowStrength));
        lua.RegisterFunction("Atmosphere.SetShadowStrength", new Action<double>(s => SetShadowStrength((float)s)));

        lua.RegisterFunction("Atmosphere.GetMaxPointLights", new Func<int>(() => MaxPointLights));
        lua.RegisterFunction("Atmosphere.SetMaxPointLights", new Action<int>(SetMaxPointLights));
        lua.RegisterFunction("Atmosphere.GetPointLightDistance", new Func<double>(() => PointLightDistance));
        lua.RegisterFunction("Atmosphere.SetPointLightDistance", new Action<double>(d => SetPointLightDistance((float)d)));

        lua.RegisterFunction("Atmosphere.GetState", new Func<DynValue>(() =>
        {
            var s = Evaluate();
            var tbl = lua.CreateTable();
            tbl["timeOfDay"] = s.TimeOfDay;
            tbl["timeScale"] = TimeScale;
            tbl["sunX"] = s.SunDirection.X;
            tbl["sunY"] = s.SunDirection.Y;
            tbl["sunZ"] = s.SunDirection.Z;
            tbl["sunIntensity"] = s.SunIntensity;
            tbl["fogEnabled"] = s.FogEnabled;
            tbl["fogDensity"] = s.FogDensity;
            tbl["fogHeightFalloff"] = s.FogHeightFalloff;
            tbl["fogBaseHeight"] = s.FogBaseHeight;
            tbl["shadowsEnabled"] = s.ShadowsEnabled;
            tbl["shadowMapSize"] = s.ShadowMapSize;
            tbl["shadowDistance"] = s.ShadowDistance;
            tbl["shadowStrength"] = s.ShadowStrength;
            tbl["maxPointLights"] = s.MaxPointLights;
            tbl["pointLightDistance"] = s.PointLightDistance;
            tbl["starVisibility"] = s.StarVisibility;
            return DynValue.NewTable(tbl);
        }));
    }

    public static Color ToRaylibColor(Vector3 rgb01) => new(
        (byte)Math.Clamp((int)MathF.Round(rgb01.X * 255f), 0, 255),
        (byte)Math.Clamp((int)MathF.Round(rgb01.Y * 255f), 0, 255),
        (byte)Math.Clamp((int)MathF.Round(rgb01.Z * 255f), 0, 255),
        (byte)255);

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - (2f * t));
    }

    private static float MathHelperLerp(float a, float b, float t) => a + ((b - a) * Math.Clamp(t, 0f, 1f));

    private static bool TryReadVec3(DynValue val, out Vector3 v)
    {
        v = default;
        if (val.Type != DataType.Table || val.Table is null) return false;
        var t = val.Table;
        var x = t.Get("x"); var y = t.Get("y"); var z = t.Get("z");
        if (x.Type == DataType.Number && y.Type == DataType.Number && z.Type == DataType.Number)
        {
            v = new Vector3((float)x.Number, (float)y.Number, (float)z.Number);
            return true;
        }
        var a = t.Get(1); var b = t.Get(2); var c = t.Get(3);
        if (a.Type == DataType.Number && b.Type == DataType.Number && c.Type == DataType.Number)
        {
            v = new Vector3((float)a.Number, (float)b.Number, (float)c.Number);
            return true;
        }
        return false;
    }

    private static bool TryReadRgb01(DynValue val, out Vector3 rgb)
    {
        rgb = default;
        if (val.Type != DataType.Table || val.Table is null) return false;
        var t = val.Table;
        float r, g, b;
        var rv = t.Get("r"); var gv = t.Get("g"); var bv = t.Get("b");
        if (rv.Type == DataType.Number && gv.Type == DataType.Number && bv.Type == DataType.Number)
        {
            r = (float)rv.Number; g = (float)gv.Number; b = (float)bv.Number;
        }
        else
        {
            var a = t.Get(1); var c = t.Get(2); var d = t.Get(3);
            if (a.Type != DataType.Number || c.Type != DataType.Number || d.Type != DataType.Number)
                return false;
            r = (float)a.Number; g = (float)c.Number; b = (float)d.Number;
        }

        // Accept either [0..1] normalized floats or [0..255] byte RGB values seamlessly
        if (r > 1.001f || g > 1.001f || b > 1.001f)
        {
            r /= 255f; g /= 255f; b /= 255f;
        }
        rgb = new Vector3(Math.Clamp(r, 0f, 1f), Math.Clamp(g, 0f, 1f), Math.Clamp(b, 0f, 1f));
        return true;
    }
}
