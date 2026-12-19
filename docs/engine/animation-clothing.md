---
title: Animation, clothing & equipment
description: Contributor architecture for timeline animations, skeletal blending, modular clothing and bone-socket equipment.
---

# Animation, clothing & equipment

LunarRay has two animation systems that share the `core/Animation/` folder but solve
different problems, plus a per-entity equipment component that dresses skeletal models:

| System | Question it answers | Primary types |
|---|---|---|
| **Timeline DSL** | "Move/rotate/fade this target over time" | `LuaAnimationBuilder`, `AnimationScheduler`, `AnimationPlayback`, `AnimationDefinition` |
| **Skeletal animation** | "Which clip/state is this character in, and how does it blend to the next?" | `SkeletalAnimationState`, `PrefabAnimationSpec`, `EntityAnimationHandle` |
| **Clothing & equipment** | "What is this entity wearing, and what is attached to which bone?" | `EntityEquipmentComponent`, `PrefabEquipmentSlotSpec` |

Script-facing usage lives in [Animation](/lua/animation) and
[Equipment](/lua/equipment); this page is the contributor architecture behind them.

## Source map

| File | Role |
|---|---|
| `core/Animation/AnimationLuaBindings.cs` | Lua `Animation()` constructor and fluent builder (`LuaAnimationBuilder`); registers animation and equipment userdata through `LuaState` |
| `core/Animation/AnimationScheduler.cs` | Frame-rate-independent playback scheduler, owned by `EntityManager` and usable standalone |
| `core/Animation/AnimationPlayback.cs`, `AnimationDefinition.cs`, `EasingFunctions.cs`, `IAnimationTarget.cs` | Playback nodes, value unions (scalar/Vec3/color), easing curves and the target abstraction |
| `core/Animation/SkeletalAnimationState.cs` | Per-entity skeletal state machine: `PrefabAnimationSpec`/`PrefabAnimationStateSpec`, `TryPlayState`/`PlayClip`/`Stop`/`Tick`, crossfade blending, replication (`ApplyReplicated`), and the Lua `EntityAnimationHandle` |
| `core/Animation/EntityEquipmentComponent.cs` | `EntityEquipmentComponent`, `SkinnedClothingPart`, `SocketEquipmentItem`, `PrefabEquipmentSlotSpec`, plus the Lua equipment handle |
| `core/Rendering/ModelAssetCache.cs` | Shared model/clip cache (`.obj`, `.gltf`, `.glb`, `.iqm`, `.m3d`), external animation clip banks, `TryGetBoneTransform` |
| `core/Rendering/ObjModelLoader.cs` | OBJ parsing used by the model cache |
| `core/World/Content/WorldContentRegistry.cs` | Prefab fields `Clothing` / `Equipment` / `Animation` on the prefab record |

## Timeline DSL (`Animation()`)

`AnimationLuaBindings.BindLua` registers a global `Animation()` constructor that returns a
fluent `LuaAnimationBuilder`. Steps are recorded as nodes (`TweenNode` and friends)
and only executed when the builder is run:

```lua
local anim = Animation()
  :tween({ duration = 2, easing = "outQuad" })
  :translateZ(4):rotateY(90)
anim(ctx)                -- __call == :run(ctx)
```

Builder surface (each method has a PascalCase and a camelCase spelling):

- **Scoped options** — `:tween { duration = ..., easing = ... }` sets the default
  duration/easing for subsequent steps. Defaults are `0.5s` / linear.
- **Transforms** — `:translate`/`:translateX/Y/Z` (relative), `:moveTo` (absolute),
  `:visualOffsetTo`, `:rotateX/Y/Z`, `:rotateTo`, `:scaleTo`, `:visualScaleTo`.
- **Appearance** — `:colorTo`, `:opacityTo`, `:emissionTo`, `:lightIntensityTo`,
  and the generic `:property(name, value, opts)`.
- **Clips and flow** — `:clip(name)` (plays a skeletal clip on the target), `:wait(s)`,
  `:parallel(fn)`, `:loop(count)` (`0` = infinite), `:reverse()`, `:call(fn)`.

`:run(ctx)` (or calling the builder) hands the recorded steps to the entity manager's
`AnimationScheduler`, which ticks active playbacks without re-entering Lua every
frame. `AnimationPlayback` evaluates nodes against an `IAnimationTarget`; the usual
target is the script context (`ctx.entity`, `ctx.self`, UI handles), resolved by
`AnimationScheduler.Run` with an optional `replaceExistingForTarget` flag. See
[Animation](/lua/animation) for the script-level reference.

## Skeletal animation and blending

Skeletal playback is declarative: a prefab's `animation:` block becomes a
`PrefabAnimationSpec` (`Model`, `Sources`, `Default`, `Fps`, `BoneMap`, `States`),
where each state is a `PrefabAnimationStateSpec` (`Clip`, `Loop`, `Blend`, `Speed`):

```yaml
animation:
  model: Characters/Models/SuperheroBase/Superhero_Male_FullBody.gltf
  sources:
    - Animations/Characters/UAL1_Standard.glb
  default: idle
  fps: 60
  states:
    idle:    { clip: Idle_Loop,  loop: true,  blend: 0.2 }
    walking: { clip: Walk_Loop,  loop: true,  blend: 0.2 }
    running: { clip: Sprint_Loop, loop: true, blend: 0.15 }
```

Per entity, `SkeletalAnimationState` holds the active clip/state and ticks it:

- `TryPlayState(name, loop?, speed?, blend?)` resolves a named state from the spec;
  if the name is not a state, `EntityAnimationHandle.Play` falls back to
  `PlayClip(name, ...)`.
- `TransitionTo` remembers the previous clip and, when the requested blend duration
  is positive, `Tick` advances a crossfade and the pose evaluation blends the two
  clips (`TryApplyBlendedExternalPose`) with `blendWeight = elapsed / duration`.
  A blend of `0` is a hard cut and is also how initial/replicated sync is applied.
- `Stop` clears the active state; `SetSpeed` scales frame advance; `SetBoneMap`
  remaps model bone names to animation bone names (also settable from YAML `boneMap:`).
- `ApplyReplicated(state, clip, loop, speed, blend, revision, playing, time)` applies
  authoritative server state (used by remote avatars) without restarting a clip that
  is already in sync.

Poses are per-entity even when entities share one cached `LoadedModelAsset`, and
`Tick` makes no GPU calls, so a headless dedicated server can tick skeletal state
safely. The Lua handle is `ctx.entity.Animation` (`Play`/`play`, `PlayClip`/`playClip`,
`Stop`/`stop`, `StopTimelines`, `SetSpeed`, `SetBoneMap`, `GetState`, `GetClip`,
`IsPlaying` — see [Animation](/lua/animation)).

## Clothing and bone-socket equipment

`EntityEquipmentComponent` is the per-entity wardrobe. Two attachment kinds:

- **Clothing** (`SkinnedClothingPart { Slot, ModelPath, Tint?, Visible }`) — skinned
  meshes that share the base model's skeleton and evaluated pose, so they deform with
  the animation. Managed with `Wear(slot, modelPath, tint?, visible?)`,
  `RemoveClothing(slot)` and `ClearClothing()`.
- **Equipment** (`SocketEquipmentItem { Slot, BoneName, ModelPath, LocalOffset,
  LocalRotationDeg, LocalScale, Tint?, Visible }`) — a rigid (or animated) model
  locked to a named bone. Managed with `Equip(slot, boneName, modelPath, opts)`
  (`opts`: `offset`, `rotation`, `scale`, `tint`, `visible`), `Unequip`/`ClearEquipment`
  family methods. At draw time the component resolves the bone through
  `LoadedModelAsset.TryGetBoneTransform(boneName, ...)` and composes
  `local * bone * entityWorld` transforms; a missing bone is skipped, not fatal.

Both kinds validate model paths via `ModelAssetCache.TryValidateAssetPath(...,
requireSupportedModelExtension: true)` and throw on invalid paths at the API boundary.

In prefab YAML the two maps are sibling fields on the prefab record
(`WorldContentRegistry.cs`: `Dictionary<string,string>? Clothing` — slot to model
path — and `Dictionary<string, PrefabEquipmentSlotSpec>? Equipment`):

```yaml
clothing:
  body: Clothing/Modular Parts/Male_Ranger_Body.gltf
  hood: Clothing/Modular Parts/Male_Ranger_Head_Hood.gltf
equipment:
  offhand:
    bone: hand_l
    model: Objects/Equipment/bow_withString.obj
    offset: [0.0, 0.06, 0.03]
    rotation: [90.0, 0.0, 0.0]
    scale: [0.55, 0.55, 0.55]
  back:
    bone: spine_03
    model: Objects/Equipment/quiver.obj
    offset: [0.0, 0.05, -0.18]
    rotation: [0.0, 0.0, 18.0]
    scale: [0.55, 0.55, 0.55]
```

(from `package/Assets/Characters/Prefabs/ranger.yml`, which also declares the
`animation:` block shown above.) Lua equivalents (`ctx.entity.Equipment:Wear/Equip/…`)
are documented in [Equipment](/lua/equipment).

## Model loading

`ModelAssetCache` (`core/Rendering/ModelAssetCache.cs`) is the shared cache behind
all of the above:

- Loads `.obj` (via `ObjModelLoader`), `.gltf`, `.glb`, `.iqm` and `.m3d` models,
  including VFS-resident files (extracted to a deterministic temp location when the
  backend cannot load from memory), with CPU bounds and GPU buffers populated.
- Parses external skeletal animation banks (`.glb`/`.gltf`/`.iqm`) into named clips,
  e.g. shared-rig packs, so a prefab can list several `sources:` and play any clip by
  name. Skinned/clothing parts resolve against the base model's bones.
- Exposes bone transforms (`TryGetBoneTransform`) used by equipment sockets.

Because poses live in `SkeletalAnimationState`, not in the cached asset, many
entities can share one loaded model with independent playback — the cache must stay
stateless with respect to playback.

## Asset folders

Content lives under `package/Assets/`:

| Folder | Contents |
|---|---|
| `Animations/Characters/` | Shared clip banks, e.g. `UAL1_Standard.glb`, `UAL2_Standard.glb` |
| `Characters/Models/SuperheroBase/` | Base rigged bodies (`.gltf` + `.bin`) |
| `Characters/Prefabs/` | Character/entity prefabs such as `ranger.yml` |
| `Clothing/Modular Parts/`, `Clothing/Outfits/` | Skinned clothing pieces and whole outfits |
| `Objects/Equipment/` | Bone-socket props (`.obj` bows, quivers, …) |
| `Objects/` | Other 3D props/visual prefabs |

## Tests

`LunarRay.Editor.Tests/AnimationSystemTests.cs` covers the timeline builder,
scheduler/playback and skeletal state behaviour headlessly. When you change blending
or bone resolution, add a focused case there rather than a new harness.
