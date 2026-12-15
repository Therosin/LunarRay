---
title: Equipment & modular clothing
description: Skinned modular clothing and rigid bone-socket equipment fitted to a character skeleton, from prefab YAML or Lua via ent.Equipment.
---

# Equipment & modular clothing

An entity with a skeleton can wear two kinds of attachments
(`core/Animation/EntityEquipmentComponent.cs`):

- **Clothing** — skinned meshes that share the entity's skeleton and follow the
  animated pose (a ranger jacket, boots, hood). Slots are free-form names.
- **Equipment** — rigid models socketed to a named bone (`hand_l`, `spine_03`, …)
  with a local offset/rotation/scale — a bow in the hand, a quiver on the back.

Both are declared in prefab YAML and/or changed at runtime through
`ctx.entity.Equipment`. Ships with the sample assets:
`Assets/Characters/Models/SuperheroBase/`,
`Assets/Clothing/Modular Parts/` and `Assets/Clothing/Outfits/`, animated by
`Assets/Animations/Characters/UAL1_Standard.glb` / `UAL2_Standard.glb`.

## Prefab declaration

From `Assets/Characters/Prefabs/ranger.yml`:

```yaml
clothing:
  body: Clothing/Modular Parts/Male_Ranger_Body.gltf
  belts: Clothing/Modular Parts/Male_Ranger_Body_Belts.gltf
  legs: Clothing/Modular Parts/Male_Ranger_Legs.gltf
  boots: Clothing/Modular Parts/Male_Ranger_Feet_Boots.gltf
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

`clothing` maps slot → model path. Each `equipment` slot takes `bone` and
`model` (required), plus optional `offset`, `rotation` (degrees), `scale`,
`tint` and `visible` (`PrefabEquipmentSlotSpec`).

## Lua handle: `ent.Equipment`

`ctx.entity.Equipment` is an `EntityEquipmentLuaHandle`. Every method exists in
camelCase and PascalCase.

### Clothing (skinned)

| Call | Meaning |
|---|---|
| `:Wear(slot, modelPath, opts?)` | Wear/ replace a clothing slot. `opts`: `{ tint?, visible? }` (`tint` is `{r,g,b,a}` or `{r,g,b,a}` array, 0–255; `visible` default `true`) |
| `:RemoveClothing(slot) -> bool` | Remove one slot |
| `:ClearClothing()` | Remove all clothing |
| `:GetClothing(slot) -> string?` | Model path for a slot, or `nil` |

```lua
ctx.entity.Equipment:Wear("hood", "Clothing/Modular Parts/Male_Ranger_Head_Hood.gltf")
ctx.entity.Equipment:Wear("body", "Clothing/Modular Parts/Male_Ranger_Body.gltf", {
    tint = { r = 120, g = 90, b = 60, a = 255 },
})
```

### Bone-socket equipment (rigid)

| Call | Meaning |
|---|---|
| `:Equip(slot, boneName, modelPath, opts?)` | Attach a model to a bone socket. `opts`: `{ offset?, rotation?, scale?, tint?, visible? }` — vectors are `{x,y,z}` or `{1,2,3}` tables; `scale` may also be a single number (uniform); defaults offset/rotation `0`, scale `1` |
| `:Unequip(slot) -> bool` | Remove one equipment slot |
| `:ClearEquipment()` | Remove all socketed equipment |
| `:GetEquipped(slot) -> string?` | Model path for a slot, or `nil` |

```lua
ctx.entity.Equipment:Equip("offhand", "hand_l", "Objects/Equipment/bow_withString.obj", {
    offset = { x = 0.0, y = 0.06, z = 0.03 },
    rotation = { x = 90, y = 0, z = 0 },
    scale = 0.55,
})
```

Notes from the implementation:

- Slot and bone names are case-insensitive keys; model paths are validated
  (`ModelAssetCache.TryValidateAssetPath` — invalid paths raise a Lua error) and
  normalised.
- Equipment scale components are clamped to a minimum of `0.001`; non-finite
  offset/rotation/scale values raise.
- Tints are clamped to 0–255 per channel.

## Persistence & replication caveats

Clothing/equipment **declared in the prefab** is part of the entity definition.
Runtime changes made through `ent.Equipment` are stored per entity by
`WorldPersistenceService` (saved clothing/equipment dictionaries are written with
the entity and restored on load — `SavedClothingPart` / `SavedSocketEquipment`),
and entity snapshots carry animation/equipment state for replication
(`ReplicatedEntity.Animation` / `.Equipment`).

Be careful about *whose* authority makes the change: in multiplayer, mutate
equipment from the authoritative side (dedicated server or standalone host) so
the change replicates and persists; a pure client's local `Wear`/`Equip` call is
only a local view until the authority sends its snapshot. See
[Gameplay systems](./gameplay-systems) for the authority split, and
[Animation](./animation) for the skeletal states these attachments follow.
