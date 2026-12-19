/**
 * Copyright (C) 2026 Theros <https://github.com/therosin>
 *
 * This file is part of LunarRay.
 *
 * LunarRay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 */

using System.Numerics;
using LunarRay.Core.Entities;
using LunarRay.Core.Renderer;
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Core.Animation;

/// <summary>
/// Fluent MoonSharp-backed builder for reusable Animation() definitions.
/// Supports both direct helpers (:moveTo, :translate, :rotateX, :colorTo, :clip, :wait, :parallel, :loop, :reverse, :call)
/// and scoped tween chains (:tween { duration = 2, easing = "outQuad" }:translateZ(4):rotateY(90)),
/// plus direct invocation via Lua __call metamethod: anim(ctx) == anim:run(ctx).
/// </summary>
[MoonSharpUserData]
public sealed class LuaAnimationBuilder
{
    private readonly AnimationScheduler _scheduler;
    private readonly EntityManager? _entityManager;
    private readonly Script? _ownerScript;
    private readonly List<AnimationNode> _steps = [];

    private float _defaultDuration = 0.5f;
    private EasingKind _defaultEasing = EasingKind.Linear;

    internal LuaAnimationBuilder(AnimationScheduler scheduler, EntityManager? entityManager = null, Script? ownerScript = null)
    {
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _entityManager = entityManager;
        _ownerScript = ownerScript;
    }

    // --- Scoped tween options ---

    [LuaMember("Set default tween duration and easing.", Parameters = "opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder Tween(DynValue? opts = null)
    {
        ParseTweenOpts(opts, out float dur, out EasingKind easing);
        _defaultDuration = dur;
        _defaultEasing = easing;
        return this;
    }
    [LuaMember("Set default tween duration and easing.", Parameters = "opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder tween(DynValue? opts = null) => Tween(opts);

    // --- Translation / Position ---

    [LuaMember("Move by an XYZ offset.", Parameters = "x:number;y:number;z:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder Translate(double x, double y, double z, DynValue? opts = null)
    {
        ResolveOpts(opts, out float dur, out EasingKind easing);
        _steps.Add(new TweenNode("position", AnimationValue.FromVec3(new Vector3((float)x, (float)y, (float)z)), isRelative: true, dur, easing));
        return this;
    }
    [LuaMember("Move by an XYZ offset.", Parameters = "x:number;y:number;z:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder translate(double x, double y, double z, DynValue? opts = null) => Translate(x, y, z, opts);

    [LuaMember("Move by an X offset.", Parameters = "dx:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder TranslateX(double dx, DynValue? opts = null)
    {
        ResolveOpts(opts, out float dur, out EasingKind easing);
        _steps.Add(new TweenNode("x", AnimationValue.FromScalar((float)dx), isRelative: true, dur, easing));
        return this;
    }
    [LuaMember("Move by an X offset.", Parameters = "dx:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder translateX(double dx, DynValue? opts = null) => TranslateX(dx, opts);

    [LuaMember("Move by a Y offset.", Parameters = "dy:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder TranslateY(double dy, DynValue? opts = null)
    {
        ResolveOpts(opts, out float dur, out EasingKind easing);
        _steps.Add(new TweenNode("y", AnimationValue.FromScalar((float)dy), isRelative: true, dur, easing));
        return this;
    }
    [LuaMember("Move by a Y offset.", Parameters = "dy:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder translateY(double dy, DynValue? opts = null) => TranslateY(dy, opts);

    [LuaMember("Move by a Z offset.", Parameters = "dz:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder TranslateZ(double dz, DynValue? opts = null)
    {
        ResolveOpts(opts, out float dur, out EasingKind easing);
        _steps.Add(new TweenNode("z", AnimationValue.FromScalar((float)dz), isRelative: true, dur, easing));
        return this;
    }
    [LuaMember("Move by a Z offset.", Parameters = "dz:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder translateZ(double dz, DynValue? opts = null) => TranslateZ(dz, opts);

    [LuaMember("Move to an absolute XYZ position.", Parameters = "x:number;y:number;z:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder MoveTo(double x, double y, double z, DynValue? opts = null)
    {
        ResolveOpts(opts, out float dur, out EasingKind easing);
        _steps.Add(new TweenNode("position", AnimationValue.FromVec3(new Vector3((float)x, (float)y, (float)z)), isRelative: false, dur, easing));
        return this;
    }
    [LuaMember("Move to an absolute XYZ position.", Parameters = "x:number;y:number;z:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder moveTo(double x, double y, double z, DynValue? opts = null) => MoveTo(x, y, z, opts);

    [LuaMember("Set the visual offset over time.", Parameters = "x:number;y:number;z:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder VisualOffsetTo(double x, double y, double z, DynValue? opts = null)
    {
        ResolveOpts(opts, out float dur, out EasingKind easing);
        _steps.Add(new TweenNode("visualOffset", AnimationValue.FromVec3(new Vector3((float)x, (float)y, (float)z)), isRelative: false, dur, easing));
        return this;
    }
    [LuaMember("Set the visual offset over time.", Parameters = "x:number;y:number;z:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder visualOffsetTo(double x, double y, double z, DynValue? opts = null) => VisualOffsetTo(x, y, z, opts);

    // --- Rotation ---

    [LuaMember("Rotate around X by a relative number of degrees.", Parameters = "degrees:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder RotateX(double degrees, DynValue? opts = null)
    {
        ResolveOpts(opts, out float dur, out EasingKind easing);
        _steps.Add(new TweenNode("rotationX", AnimationValue.FromScalar((float)degrees), isRelative: true, dur, easing));
        return this;
    }
    [LuaMember("Rotate around X by a relative number of degrees.", Parameters = "degrees:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder rotateX(double degrees, DynValue? opts = null) => RotateX(degrees, opts);

    [LuaMember("Rotate around Y by a relative number of degrees.", Parameters = "degrees:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder RotateY(double degrees, DynValue? opts = null)
    {
        ResolveOpts(opts, out float dur, out EasingKind easing);
        _steps.Add(new TweenNode("rotationY", AnimationValue.FromScalar((float)degrees), isRelative: true, dur, easing));
        return this;
    }
    [LuaMember("Rotate around Y by a relative number of degrees.", Parameters = "degrees:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder rotateY(double degrees, DynValue? opts = null) => RotateY(degrees, opts);

    [LuaMember("Rotate around Z by a relative number of degrees.", Parameters = "degrees:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder RotateZ(double degrees, DynValue? opts = null)
    {
        ResolveOpts(opts, out float dur, out EasingKind easing);
        _steps.Add(new TweenNode("rotationZ", AnimationValue.FromScalar((float)degrees), isRelative: true, dur, easing));
        return this;
    }
    [LuaMember("Rotate around Z by a relative number of degrees.", Parameters = "degrees:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder rotateZ(double degrees, DynValue? opts = null) => RotateZ(degrees, opts);

    [LuaMember("Set the Euler rotation over time.", Parameters = "x:number;y:number;z:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder RotateTo(double x, double y, double z, DynValue? opts = null)
    {
        ResolveOpts(opts, out float dur, out EasingKind easing);
        _steps.Add(new TweenNode("rotation", AnimationValue.FromVec3(new Vector3((float)x, (float)y, (float)z)), isRelative: false, dur, easing));
        return this;
    }
    [LuaMember("Set the Euler rotation over time.", Parameters = "x:number;y:number;z:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder rotateTo(double x, double y, double z, DynValue? opts = null) => RotateTo(x, y, z, opts);

    // --- Scale ---

    [LuaMember("Set the scale over time.", Parameters = "x:number;y:number;z:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder ScaleTo(double x, double y, double z, DynValue? opts = null)
    {
        ResolveOpts(opts, out float dur, out EasingKind easing);
        _steps.Add(new TweenNode("scale", AnimationValue.FromVec3(new Vector3((float)x, (float)y, (float)z)), isRelative: false, dur, easing));
        return this;
    }
    [LuaMember("Set the scale over time.", Parameters = "x:number;y:number;z:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder scaleTo(double x, double y, double z, DynValue? opts = null) => ScaleTo(x, y, z, opts);

    [LuaMember("Set the visual scale over time.", Parameters = "x:number;y:number;z:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder VisualScaleTo(double x, double y, double z, DynValue? opts = null)
    {
        ResolveOpts(opts, out float dur, out EasingKind easing);
        _steps.Add(new TweenNode("visualScale", AnimationValue.FromVec3(new Vector3((float)x, (float)y, (float)z)), isRelative: false, dur, easing));
        return this;
    }
    [LuaMember("Set the visual scale over time.", Parameters = "x:number;y:number;z:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder visualScaleTo(double x, double y, double z, DynValue? opts = null) => VisualScaleTo(x, y, z, opts);

    // --- Color / Opacity / Emission / Light ---

    [LuaMember("Pass a color table and optional tween options, or RGB with optional alpha and options. A numeric fourth argument is alpha.", Parameters = "colorOrR:AnimationColor|number[]|number;gOrOpts?:AnimationTweenOptions|number|nil;b?:number|nil;a?:number|AnimationTweenOptions|nil;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder ColorTo(DynValue colorOrR, DynValue? gOrOpts = null, DynValue? b = null, DynValue? a = null, DynValue? opts = null)
    {
        AnimationValue colorVal;
        DynValue? resolvedOpts;

        if (colorOrR.Type == DataType.Table)
        {
            colorVal = ParseColorTable(colorOrR.Table);
            resolvedOpts = gOrOpts;
        }
        else if (colorOrR.Type == DataType.Number && gOrOpts is { Type: DataType.Number } && b is { Type: DataType.Number })
        {
            float alpha = 255f;
            if (a is { Type: DataType.Number })
            {
                alpha = (float)a.Number;
                resolvedOpts = opts;
            }
            else
            {
                resolvedOpts = a;
            }
            colorVal = AnimationValue.FromColor((float)colorOrR.Number, (float)gOrOpts.Number, (float)b.Number, alpha);
        }
        else
        {
            throw new ScriptRuntimeException("colorTo expects a color table {r,g,b,a} or (r, g, b [, a [, opts]]).");
        }

        ResolveOpts(resolvedOpts, out float dur, out EasingKind easing);
        _steps.Add(new TweenNode("color", colorVal, isRelative: false, dur, easing));
        return this;
    }
    [LuaMember("Pass a color table and optional tween options, or RGB with optional alpha and options. A numeric fourth argument is alpha.", Parameters = "colorOrR:AnimationColor|number[]|number;gOrOpts?:AnimationTweenOptions|number|nil;b?:number|nil;a?:number|AnimationTweenOptions|nil;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder colorTo(DynValue colorOrR, DynValue? gOrOpts = null, DynValue? b = null, DynValue? a = null, DynValue? opts = null)
        => ColorTo(colorOrR, gOrOpts, b, a, opts);

    [LuaMember("Tween opacity.", Parameters = "value:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder OpacityTo(double value, DynValue? opts = null)
    {
        ResolveOpts(opts, out float dur, out EasingKind easing);
        _steps.Add(new TweenNode("opacity", AnimationValue.FromScalar((float)value), isRelative: false, dur, easing));
        return this;
    }
    [LuaMember("Tween opacity.", Parameters = "value:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder opacityTo(double value, DynValue? opts = null) => OpacityTo(value, opts);

    [LuaMember("Tween emission intensity.", Parameters = "value:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder EmissionTo(double value, DynValue? opts = null)
    {
        ResolveOpts(opts, out float dur, out EasingKind easing);
        _steps.Add(new TweenNode("emission", AnimationValue.FromScalar((float)value), isRelative: false, dur, easing));
        return this;
    }
    [LuaMember("Tween emission intensity.", Parameters = "value:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder emissionTo(double value, DynValue? opts = null) => EmissionTo(value, opts);

    [LuaMember("Tween light intensity.", Parameters = "value:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder LightIntensityTo(double value, DynValue? opts = null)
    {
        ResolveOpts(opts, out float dur, out EasingKind easing);
        _steps.Add(new TweenNode("lightIntensity", AnimationValue.FromScalar((float)value), isRelative: false, dur, easing));
        return this;
    }
    [LuaMember("Tween light intensity.", Parameters = "value:number;opts?:AnimationTweenOptions|number|nil")]
    public LuaAnimationBuilder lightIntensityTo(double value, DynValue? opts = null) => LightIntensityTo(value, opts);

    // --- Generic property ---

    [LuaMember("Tween a scalar, complete XYZ vector or RGB color. Arrays require three numbers and always mean XYZ.", Parameters = "name:string;value:number|AnimationVector3|AnimationPropertyColor|number[];opts?:AnimationPropertyOptions|number|nil")]
    public LuaAnimationBuilder Property(string name, DynValue value, DynValue? opts = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ScriptRuntimeException("property() requires a non-empty property name.");

        bool relative = false;
        if (opts is { Type: DataType.Table, Table: var tbl })
        {
            var rel = tbl.Get("relative");
            if (!rel.IsNil()) relative = rel.CastToBool();
        }

        ResolveOpts(opts, out float dur, out EasingKind easing);
        _steps.Add(new TweenNode(name.Trim(), ParseValue(value), relative, dur, easing));
        return this;
    }
    [LuaMember("Tween a scalar, complete XYZ vector or RGB color. Arrays require three numbers and always mean XYZ.", Parameters = "name:string;value:number|AnimationVector3|AnimationPropertyColor|number[];opts?:AnimationPropertyOptions|number|nil")]
    public LuaAnimationBuilder property(string name, DynValue value, DynValue? opts = null) => Property(name, value, opts);

    // --- Skeletal clip ---

    [LuaMember("Play a skeletal state or clip in the timeline.", Parameters = "name:string;opts?:AnimationClipOptions|nil")]
    public LuaAnimationBuilder Clip(string name, DynValue? opts = null)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ScriptRuntimeException("clip() requires a clip or state name.");

        bool? loop = null;
        float? speed = null;
        float? blend = null;
        bool wait = false;

        if (opts is { Type: DataType.Table, Table: var tbl })
        {
            var lv = tbl.Get("loop"); if (!lv.IsNil()) loop = lv.CastToBool();
            var sv = tbl.Get("speed"); if (sv.Type == DataType.Number) speed = (float)sv.Number;
            var bv = tbl.Get("blend"); if (bv.Type == DataType.Number) blend = (float)bv.Number;
            var wv = tbl.Get("wait"); if (!wv.IsNil()) wait = wv.CastToBool();
        }

        _steps.Add(new ClipNode(name.Trim(), loop, speed, blend, wait));
        return this;
    }
    [LuaMember("Play a skeletal state or clip in the timeline.", Parameters = "name:string;opts?:AnimationClipOptions|nil")]
    public LuaAnimationBuilder clip(string name, DynValue? opts = null) => Clip(name, opts);

    // --- Timeline combinators ---

    [LuaMember("Append a delay.", Parameters = "seconds:number")]
    public LuaAnimationBuilder Wait(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0 || !float.IsFinite((float)seconds))
            throw new ScriptRuntimeException("wait() requires a finite non-negative duration.");
        _steps.Add(new WaitNode((float)seconds));
        return this;
    }
    [LuaMember("Append a delay.", Parameters = "seconds:number")]
    public LuaAnimationBuilder wait(double seconds) => Wait(seconds);

    [LuaMember("Build a group of steps that run in parallel.", Parameters = "fn:fun(builder:LuaAnimationBuilder)")]
    public LuaAnimationBuilder Parallel(DynValue fn)
    {
        if (fn.Type != DataType.Function && fn.Type != DataType.ClrFunction)
            throw new ScriptRuntimeException("parallel() requires a builder function: parallel(function(anim) ... end).");

        var childBuilder = new LuaAnimationBuilder(_scheduler, _entityManager, _ownerScript)
        {
            _defaultDuration = _defaultDuration,
            _defaultEasing = _defaultEasing,
        };
        InvokeLuaCallback(fn, UserData.Create(childBuilder));
        if (childBuilder._steps.Count > 0)
            _steps.Add(new ParallelNode(childBuilder._steps.ToArray()));
        return this;
    }
    [LuaMember("Build a group of steps that run in parallel.", Parameters = "fn:fun(builder:LuaAnimationBuilder)")]
    public LuaAnimationBuilder parallel(DynValue fn) => Parallel(fn);

    [LuaMember("Repeat the current timeline; zero or a negative count means indefinitely.", Parameters = "count?:number|nil")]
    public LuaAnimationBuilder Loop(int count = 0)
    {
        var body = BuildCurrentNode();
        _steps.Clear();
        _steps.Add(new LoopNode(body, count));
        return this;
    }
    [LuaMember("Repeat the current timeline; zero or a negative count means indefinitely.", Parameters = "count?:number|nil")]
    public LuaAnimationBuilder loop(int count = 0) => Loop(count);

    [LuaMember("Reverse the current timeline.", Parameters = "")]
    public LuaAnimationBuilder Reverse()
    {
        var body = BuildCurrentNode();
        _steps.Clear();
        _steps.Add(new ReverseNode(body));
        return this;
    }
    [LuaMember("Reverse the current timeline.", Parameters = "")]
    public LuaAnimationBuilder reverse() => Reverse();

    [LuaMember("Append a callback receiving the target context.", Parameters = "fn:fun(context:any)")]
    public LuaAnimationBuilder Call(DynValue fn)
    {
        if (fn.Type != DataType.Function && fn.Type != DataType.ClrFunction)
            throw new ScriptRuntimeException("call() requires a Lua function.");

        _steps.Add(new CallbackNode(ctx =>
        {
            if (ctx is DynValue dv)
                InvokeLuaCallback(fn, dv);
            else if (ctx is not null)
                InvokeLuaCallback(fn, UserData.Create(ctx));
            else
                InvokeLuaCallback(fn);
        }));
        return this;
    }

    private void InvokeLuaCallback(DynValue fn, params DynValue[] args)
    {
        if (fn.Type == DataType.Function)
        {
            fn.Function.Call(args);
            return;
        }

        if (fn.Type == DataType.ClrFunction)
        {
            if (_ownerScript is not null)
            {
                _ownerScript.Call(fn, args);
                return;
            }
            throw new ScriptRuntimeException("Native CLR animation callbacks require an owning Lua script.");
        }
    }
    [LuaMember("Append a callback receiving the target context.", Parameters = "fn:fun(context:any)")]
    public LuaAnimationBuilder call(DynValue fn) => Call(fn);

    // --- Compilation & Execution ---

    [LuaMember("Compile the CLR-only timeline definition.", OmitMethod = true)]
    public AnimationDefinition Build() => new(BuildCurrentNode());

    [LuaMember("Start an independent playback on a target.", Parameters = "targetOrCtx:EntityScriptContext|EntityLuaHandle|PointLightLuaHandle|table;opts?:AnimationRunOptions|nil")]
    public AnimationPlayback Run(DynValue targetOrCtx, DynValue? opts = null)
    {
        bool replace = false;
        if (opts is { Type: DataType.Table, Table: var tbl })
        {
            var r = tbl.Get("replace");
            if (!r.IsNil()) replace = r.CastToBool();
        }

        var (target, context) = ResolveTargetAndContext(targetOrCtx);
        var definition = Build();
        return _scheduler.Run(definition, target, context, replaceExistingForTarget: replace);
    }
    [LuaMember("Start an independent playback on a target.", Parameters = "targetOrCtx:EntityScriptContext|EntityLuaHandle|PointLightLuaHandle|table;opts?:AnimationRunOptions|nil")]
    public AnimationPlayback run(DynValue targetOrCtx, DynValue? opts = null) => Run(targetOrCtx, opts);

    [MoonSharpUserDataMetamethod("__call")]
    [LuaMember("Call the builder to start a playback.", OmitMethod = true, Parameters = "self:any;targetOrCtx:EntityScriptContext|EntityLuaHandle|PointLightLuaHandle|table;opts?:AnimationRunOptions|nil")]
    public AnimationPlayback Invoke(DynValue self, DynValue targetOrCtx, DynValue? opts = null) => Run(targetOrCtx, opts);

    private AnimationNode BuildCurrentNode() => _steps.Count switch
    {
        0 => new WaitNode(0f),
        1 => _steps[0],
        _ => new SequenceNode(_steps.ToArray()),
    };

    private (IAnimationTarget Target, object? Context) ResolveTargetAndContext(DynValue arg)
    {
        if (arg.IsNil())
            throw new ScriptRuntimeException("Animation:run(ctx) requires an EntityScriptContext, Entity, PointLight, or table target.");

        if (arg.Type == DataType.UserData && arg.UserData?.Object is { } obj)
        {
            if (obj is EntityScriptContext esc)
                return (new EntityAnimationTarget(esc.Entity.Node, _entityManager?.PointLights), arg);

            if (obj is EntityLuaHandle eh)
                return (new EntityAnimationTarget(eh.Node, _entityManager?.PointLights), arg);

            if (obj is PointLightLuaHandle lh)
                return (new PointLightAnimationTarget(lh.Node), arg);
        }

        if (arg.Type == DataType.Table && arg.Table is { } tbl)
        {
            var entField = tbl.Get("entity");
            if (entField.Type == DataType.UserData && entField.UserData?.Object is EntityLuaHandle eh)
                return (new EntityAnimationTarget(eh.Node, _entityManager?.PointLights), arg);

            var lightField = tbl.Get("light");
            if (lightField.Type == DataType.UserData && lightField.UserData?.Object is PointLightLuaHandle lh)
                return (new PointLightAnimationTarget(lh.Node), arg);

            return (new LuaTableAnimationTarget(tbl), arg);
        }

        throw new ScriptRuntimeException($"Unsupported animation target type: {arg.Type}.");
    }

    private void ResolveOpts(DynValue? opts, out float duration, out EasingKind easing)
    {
        duration = _defaultDuration;
        easing = _defaultEasing;
        if (opts is null || opts.IsNil())
            return;

        ParseTweenOpts(opts, out duration, out easing, duration, easing);
    }

    private static void ParseTweenOpts(
        DynValue? opts,
        out float duration,
        out EasingKind easing,
        float fallbackDuration = 0.5f,
        EasingKind fallbackEasing = EasingKind.Linear)
    {
        duration = fallbackDuration;
        easing = fallbackEasing;
        if (opts is null || opts.IsNil())
            return;

        if (opts.Type == DataType.Number)
        {
            if (!double.IsFinite(opts.Number) || opts.Number < 0 || !float.IsFinite((float)opts.Number))
                throw new ScriptRuntimeException("Animation duration must be a finite non-negative number.");
            duration = (float)opts.Number;
            return;
        }

        if (opts.Type == DataType.Table && opts.Table is { } tbl)
        {
            var dv = tbl.Get("duration");
            if (dv.Type == DataType.Number)
            {
                if (!double.IsFinite(dv.Number) || dv.Number < 0 || !float.IsFinite((float)dv.Number))
                    throw new ScriptRuntimeException("Animation duration must be a finite non-negative number.");
                duration = (float)dv.Number;
            }

            var ev = tbl.Get("easing");
            if (ev.Type == DataType.String)
                easing = EasingFunctions.Parse(ev.String, fallbackEasing);
        }
    }

    private static AnimationValue ParseColorTable(Table tbl)
    {
        float r = ReadColorChannel(tbl, "r", 1, 255f);
        float g = ReadColorChannel(tbl, "g", 2, 255f);
        float b = ReadColorChannel(tbl, "b", 3, 255f);
        float a = ReadColorChannel(tbl, "a", 4, 255f);
        return AnimationValue.FromColor(r, g, b, a);
    }

    private static float ReadColorChannel(Table tbl, string name, int index, float fallback)
    {
        var v = tbl.Get(name);
        if (v.Type == DataType.Number)
            return (float)v.Number;
        v = tbl.Get(index);
        if (v.Type == DataType.Number)
            return (float)v.Number;
        return fallback;
    }

    private static AnimationValue ParseValue(DynValue v)
    {
        if (v.Type == DataType.Number)
            return AnimationValue.FromScalar((float)v.Number);

        if (v.Type == DataType.Table && v.Table is { } tbl)
        {
            var r = tbl.Get("r");
            var g = tbl.Get("g");
            var b = tbl.Get("b");
            if (r.Type == DataType.Number && g.Type == DataType.Number && b.Type == DataType.Number)
                return ParseColorTable(tbl);

            var x = tbl.Get("x");
            var y = tbl.Get("y");
            var z = tbl.Get("z");
            if (x.Type == DataType.Number && y.Type == DataType.Number && z.Type == DataType.Number)
                return AnimationValue.FromVec3(new Vector3((float)x.Number, (float)y.Number, (float)z.Number));

            var v1 = tbl.Get(1);
            var v2 = tbl.Get(2);
            var v3 = tbl.Get(3);
            if (v1.Type == DataType.Number && v2.Type == DataType.Number && v3.Type == DataType.Number)
                return AnimationValue.FromVec3(new Vector3((float)v1.Number, (float)v2.Number, (float)v3.Number));
        }

        throw new ScriptRuntimeException("property() value must be a number, {x,y,z} vector, or {r,g,b,a} color table.");
    }
}

/// <summary>
/// Installs the global <c>Animation()</c> constructor and registers animation userdata types in MoonSharp.
/// </summary>
public static class AnimationLuaBindings
{
    [LuaBindingGroup("Animation and entity equipment")]
    [LuaBinding("Animation", "", "LuaAnimationBuilder", "Create a reusable, callable animation timeline builder.")]
    [LuaBindingType(typeof(LuaAnimationBuilder))]
    [LuaBindingType(typeof(AnimationPlayback))]
    [LuaBindingType(typeof(EntityAnimationHandle))]
    [LuaBindingType(typeof(EntityEquipmentLuaHandle))]
    public static void BindLua(LuaState lua, AnimationScheduler scheduler, EntityManager? entityManager = null)
    {
        ArgumentNullException.ThrowIfNull(lua);
        ArgumentNullException.ThrowIfNull(scheduler);

        lua.RegisterType<LuaAnimationBuilder>();
        lua.RegisterType<AnimationPlayback>();
        lua.RegisterType<EntityAnimationHandle>();
        lua.RegisterType<EntityEquipmentLuaHandle>();
        // RegisterFunction maps only positional arguments. Keep the calling VM for native callbacks.
        lua.Global.SetValue("Animation", DynValue.NewCallback((ctx, _) =>
            UserData.Create(new LuaAnimationBuilder(scheduler, entityManager, ctx.GetScript()))));
    }
}
