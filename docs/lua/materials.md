---
title: Materials
description: Composite materials from Lua — Materials.Create, LayeredKey, immutable channel/tint copies, and applying them to entities.
---

# Materials

`Materials` builds **immutable composite materials**: an albedo texture plus
optional normal/specular/emissive companion textures, an opacity mode, and an
RGBA tint (`core/Materials/CompositeMaterialLuaBindings.cs`). Create one in Lua,
then hand it to an entity with `ent:SetVisualMaterial(...)`.

The generated host API describes `Materials.Create` with `CompositeMaterialOptions`
and `Materials.LayeredKey` with `LayeredMaterialOptions`. Both are available to
entity scripts through the shared `Materials` table.

## Creating a material

```lua
-- Paths are Assets-VFS-relative; this set ships in the package.
local mat = Materials.Create({
    albedo = "Textures/Atlas/SM0201/t000.png",   -- required
    normal = "Textures/Atlas/SM0201/t000_NRM.png",
    specular = "Textures/Atlas/SM0201/t000_SPC.png",
    emissive = "Textures/Atlas/SM0201/t000_EM.png",
    opacity = "opaque",                     -- opaque | cutout | translucent
    tint = { r = 255, g = 240, b = 220, a = 255 },
})

ctx.entity:SetVisualMaterial(mat)
```

| Option | Meaning |
|---|---|
| `albedo` (required) | Base colour texture asset. Missing/blank throws: a composite material requires an albedo asset |
| `normal`, `specular`, `emissive` | Optional companion texture paths (`nil` = none) |
| `opacity` | `"opaque"` (default), `"cutout"`, or `"translucent"` — anything else throws |
| `tint` | `{ r, g, b, a }`; any missing channel defaults to `255`. Channels must be integers 0–255 (validated by `WithTint`) |

Texture paths are resolved by the draw path (the material stores paths, not GPU
textures). Companion textures follow the shared suffix convention of
`MaterialChannels.cs`: given an albedo path, companions are found by inserting
`_NRM`, `_SPC`, or `_EM` before the extension — for authored atlas sets and
individual materials alike.

## The material object

Materials are immutable userdata. "Changing" one returns a copy:

| Member | Meaning |
|---|---|
| `:WithChannel(channel, asset?)` | Copy with one of `"albedo"`, `"normal"`, `"specular"`, `"emissive"` set to an asset path; `nil` clears an optional channel (clearing `albedo` throws) |
| `:WithTint(r, g, b, a?)` | Copy with the given RGBA tint (`a` defaults to `255`); channels must be integers 0–255 or it throws |
| `:WithOpacity(mode)` | Copy with opacity mode `"opaque"` / `"cutout"` / `"translucent"` |
| `.Albedo`, `.Normal`, `.Specular`, `.Emissive` | Asset paths (`nil` when unset) |
| `.Opacity` | `"opaque"` / `"cutout"` / `"translucent"` |
| `.Red`, `.Green`, `.Blue`, `.Alpha` | Tint channels, bytes 0–255 |

```lua
local lit = mat:WithChannel("emissive", "Textures/Atlas/SM0201/t000_EM.png")
local dim = mat:WithTint(180, 180, 190)
local ghost = mat:WithOpacity("translucent"):WithTint(255, 255, 255, 128)
```

## Applying to entities

`EntityLuaHandle` (`core/Entities/EntityLuaHandle.cs`):

| Call | Meaning |
|---|---|
| `ent:SetVisualMaterial(material?, activeMaterial?)` | Set the entity's visual material (and optionally a separate "active"/highlight material); `nil`s clear |
| `ent:GetVisualMaterial(active?)` | Read the current material (`active = true` reads the active override), or `nil` |

```lua
local mat = Materials.Create({ albedo = "Textures/Atlas/SM0201/t001.png" })
ent:SetVisualMaterial(mat)
local current = ent:GetVisualMaterial()   -- LuaCompositeMaterial or nil
ent:SetVisualMaterial(nil)                -- clear back to the prefab material
```

For plain surface tint/UV overrides without a full composite material, see
`ent:SetColor` / `ent:SetSurfaceOverride` on the [entities page](./entities).

## Layered block materials

Blocks compose layers (block + resource + cover + effect) into a compositor key.
Reproduce that key from Lua with:

```lua
Materials.LayeredKey({ block = "stone", resource = "copper", cover = "moss", effect = "glow" }, "top")
```

`Materials.LayeredKey(layers, face?)` requires `layers.block` (a block ID) and
accepts optional `resource`, `cover`, `effect` strings. `face` is `"top"`
(default), `"bottom"`, or a side (`"side"`, `"sides"`, `"left"`, `"right"`,
`"front"`, `"back"` — all map to the front orientation); anything else throws.
The same layer table shape is what `Brushes.Resolve`/`Register` entries carry —
see [Entities, Brushes & Access](./entities).
