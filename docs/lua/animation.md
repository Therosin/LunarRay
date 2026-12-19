---
title: Animation
description: The fluent Animation() timeline DSL for entities, lights and tables, playback control, and skeletal clip states from prefab YAML.
---

# Animation

Two different things share this page:

1. **Timeline tweens** — a fluent builder, `Animation()`, that moves/scales/colours a
   target over time (`core/Animation/AnimationLuaBindings.cs`). This is for doors,
   lamps, lifts, UI-like entity motion, and any property list a target understands.
2. **Skeletal clips** — model animations (`Walk_Loop`, `Idle_Loop`, …) declared in a
   prefab's `animation:` block and played through `ctx.entity.Animation`
   (`core/Animation/SkeletalAnimationState.cs`).

They compose: a timeline step can also trigger a skeletal clip with `:clip(...)`.

## The timeline builder

`Animation()` is a global registered through `LuaState` when the entity manager
binds its Lua API. The generated binding catalog includes the builder, playback
and entity animation/equipment handles, including callable-builder and option
types.
Every builder method returns the builder, so calls chain. Methods exist in both
camelCase (`:moveTo`) and PascalCase (`:MoveTo`); examples use camelCase.

```lua
local openAnim = Animation()
    :parallel(function(anim)
        anim:tween { duration = 0.35, easing = "outCubic" }
            :visualScaleTo(1.0, 0.14, 1.0)
        anim:tween { duration = 0.35, easing = "outCubic" }
            :visualOffsetTo(0.0, 0.86, 0.0)
        anim:tween { duration = 0.25, easing = "outQuad" }
            :colorTo(78, 178, 162, 150)
    end)
```

This is the real `AutoDoor` device prefab
(`Scripts/Core/Devices/Prefabs/AutoDoor.lua`): opening slides the panel up and
tints it, in parallel.

### Options

Most tween helpers take an optional trailing `opts`:

| Form | Meaning |
|---|---|
| omitted | current defaults (initially `duration = 0.5`, `easing = "linear"`) |
| number | duration in seconds |
| `{ duration = seconds, easing = "name" }` | explicit duration and easing |

`:tween(opts)` sets those defaults for subsequent steps. Durations must be finite
and `>= 0`; a zero duration applies instantly.

### Tween helpers

| Method | Target property | Notes |
|---|---|---|
| `:moveTo(x, y, z, opts?)` | `position` | Absolute |
| `:translate(x, y, z, opts?)` | `position` | Relative offset |
| `:translateX(dx, opts?)` / `:translateY` / `:translateZ` | `x` / `y` / `z` | Relative, single axis |
| `:rotateTo(x, y, z, opts?)` | `rotation` | Absolute degrees |
| `:rotateX(deg, opts?)` / `:rotateY` / `:rotateZ` | `rotationX/Y/Z` | Relative degrees |
| `:scaleTo(x, y, z, opts?)` | `scale` | Absolute |
| `:visualScaleTo(x, y, z, opts?)` | `visualScale` | Render-only scale (does not change collision) |
| `:visualOffsetTo(x, y, z, opts?)` | `visualOffset` | Render-only offset |
| `:colorTo(r, g, b, a?, opts?)` or `:colorTo({ r=, g=, b=, a= }, opts?)` | `color` | Channels 0–255; either form |
| `:opacityTo(v, opts?)` | `opacity` | 0–1 |
| `:emissionTo(v, opts?)` | `emission` | Scalar |
| `:lightIntensityTo(v, opts?)` | `lightIntensity` | For point-light targets |
| `:property(name, value, opts?)` | any named property | `value`: number, `{x,y,z}` vector, or `{r,g,b,a}` colour; `opts.relative = true` makes it relative |

### Combinators

| Method | Meaning |
|---|---|
| `:tween(opts?)` | Set default duration/easing for the following steps |
| `:parallel(fn)` | Run `fn(anim)` building a child timeline; all children run together |
| `:wait(seconds)` | Pause this sequence (finite, `>= 0`) |
| `:loop(count?)` | Wrap everything built so far in a loop; `0`/omitted = forever |
| `:reverse()` | Wrap everything built so far and play it backwards |
| `:call(fn)` | Call `fn(ctx)` when reached |
| `:clip(name, opts?)` | Play a skeletal clip/state; opts `{ loop?, speed?, blend?, wait? }` — `wait = true` makes the timeline block until a non-looping clip finishes |

### Easing names

Parsed case-insensitively, ignoring `_`, `-` and spaces, with an optional `ease`
prefix (`EasingFunctions.cs`). Unknown names fall back to the current default
(`linear` unless `:tween` set another).

`linear`, `inQuad`, `outQuad`, `inOutQuad`, `inCubic`, `outCubic`, `inOutCubic`,
`inQuart`, `outQuart`, `inOutQuart`, `inSine`, `outSine`, `inOutSine`, `inExpo`,
`outExpo`, `inOutExpo`, `inBack`, `outBack`, `inOutBack`, `outBounce` (alias
`bounce`), `step` (alias `instant`).

## Running a timeline

```lua
local playback = openAnim:run(ctx, { replace = true })
-- or equivalently:
local playback2 = openAnim(ctx, { replace = true })
```

`:run(target, opts?)` (also as `__call`, so `anim(ctx)` works) returns an
`AnimationPlayback`. `opts.replace = true` cancels any playback already running
on the same target first.

**Targets** (`AnimationLuaBindings.ResolveTargetAndContext`):

- an entity script context (`ctx`) or an entity handle — tweens entity properties
  (`position`, `visualScale`, `color`, …);
- a point-light handle (e.g. from `Lighting.CreatePointLight`);
- a table with an `entity` or `light` field holding one of the above;
- any other plain Lua table — tweens named fields on the table itself
  (numbers, `{x,y,z}`, and `{r,g,b,a}` tables), handy for UI state.

### Playback control

`AnimationPlayback` (`core/Animation/AnimationPlayback.cs`) methods exist in both
cases (`:pause()` / `:Pause()`, etc.):

| Call | Meaning |
|---|---|
| `:IsPlaying()` / `:isPlaying()` | Not paused, finished, or cancelled (and target alive) |
| `:Pause()` / `:Resume()` | Freeze / continue |
| `:SetSpeed(n)` / `:GetSpeed()` | Playback speed multiplier (negative/non-finite becomes `0`) |
| `:GetElapsed()` | Seconds consumed so far |
| `:GetDuration()` | Estimated total seconds (`-1` if not finite) |
| `:Seek(seconds)` | Jump to a time; restores the starting baseline first, does not fire `:call` callbacks while seeking |
| `:Cancel()` | Stop permanently |

Properties are also readable: `Id`, `TargetKey`, `Elapsed`, `Duration`, `Speed`,
`IsPaused`, `IsFinished`, `IsCancelled`.

```lua
local pb = swing:run(ctx)
pb:SetSpeed(1.5)
if pb:IsPlaying() then pb:Pause() end
pb:Seek(0)          -- restart cleanly from the captured baseline
```

Cancelling a playback does **not** rewind properties it already changed — capture
your own reset (or use `:reverse()` timelines) if you need the target restored.
The bundled `AutoDoor` instead applies an instant closed-state helper
(`applyInstant`) on spawn.

## Skeletal animation (prefab `animation:` block)

Declare states in the prefab YAML. From
`Assets/Characters/Prefabs/ranger.yml` (in the packaged `Assets/`):

```yaml
animation:
  model: Characters/Models/SuperheroBase/Superhero_Male_FullBody.gltf
  sources:
    - Animations/Characters/UAL1_Standard.glb
    - Animations/Characters/UAL2_Standard.glb
  default: idle
  fps: 60
  states:
    idle:
      clip: Idle_Loop
      loop: true
      blend: 0.2
    walking:
      clip: Walk_Loop
      loop: true
      blend: 0.2
    interact:
      clip: Yes
      loop: false
      blend: 0.1
```

| Field | Meaning |
|---|---|
| `model` | Primary skeletal model |
| `sources` | Additional animation source files (e.g. UAL packs) |
| `default` | State played on configure (if no clip is active yet) |
| `fps` | Clip frame rate for time maths (default `60`) |
| `boneMap` | Optional `{ modelBone = animBone }` remapping (`PrefabAnimationSpec.BoneMap`, case-insensitive) |
| `states.<name>.clip` | Clip inside the sources (falls back to the state name if empty) |
| `states.<name>.loop` | Loop the clip (default `true`) |
| `states.<name>.blend` | Crossfade seconds to this state (default `0.15`) |
| `states.<name>.speed` | Speed multiplier (default `1`) |

### Playing clips from Lua

`ctx.entity.Animation` is an `EntityAnimationHandle`. Both cases work
(`:play` / `:Play`, …):

| Call | Meaning |
|---|---|
| `:Play(stateOrClip, opts?) -> bool` | Play a declared state if it exists, else a raw clip name. `opts`: `{ loop?, speed?, blend? }` |
| `:PlayClip(clipName, opts?)` | Play a raw clip directly (same opts) |
| `:Stop()` | Stop the skeletal clip **and** cancel running timelines on this entity |
| `:StopTimelines()` | Cancel only this entity's timelines |
| `:SetSpeed(n)` | Set skeletal playback speed |
| `:SetBoneMap(tableOrNil)` | Runtime bone remap `{ modelBone = animBone }`; `nil` clears it |
| `:GetState()` | Active state name or `nil` |
| `:GetClip()` | Active clip name or `nil` |
| `:IsPlaying()` | Whether a clip is playing |

```lua
function on_spawn(ctx)
    ctx.entity.Animation:play("idle")
end

function on_ai_decision(ctx)
    local task = tostring(ctx.action.task or ""):lower()
    if task == "wander" or task == "patrol" then
        ctx.entity.Animation:play("walking")
    elseif task == "interactentity" then
        ctx.entity.Animation:play("interact")
    else
        ctx.entity.Animation:play("idle")
    end
end
```

(Verbatim from `ranger.yml`'s embedded script.) Re-playing the same looping state
does not restart it — it only updates speed — but a non-looping ("one-shot")
state always restarts (`SkeletalAnimationState.TryPlayState`).

Inside a timeline, `:clip(name, { wait = true })` blocks until that clip
finishes; without `wait`, the clip node completes immediately and the timeline
moves on. See [Equipment](./equipment) for clothing that follows the same
skeleton, and the [entity reference](./entities) for the rest of the handle.
