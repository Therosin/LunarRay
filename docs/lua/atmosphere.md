---
title: Atmosphere, Shadows & Dynamic Lighting
description: Control time-of-day, procedural sky, height/sun-scatter fog, directional shadow maps, and dynamic local point lights from Lua.
---

# Atmosphere, Shadows & Dynamic Lighting

LunarRay exposes its directional sun, procedural sky dome, height/sun-scatter atmospheric fog,
orthographic shadow map, and dynamic local point lights to Lua via **`Atmosphere.*`** and
**`Lighting.*`**, with startup defaults and independent performance budgets configured under
`[atmosphere]` in `engine.toml`.

## Time of day & sky (`Atmosphere.*`)

By default, sun elevation, skylight colors, horizon haze, and night stars are derived
automatically from `timeOfDay` (`0..24` hours), and persisted in `world.json`:

```lua
Atmosphere.SetTimeOfDay(17.75)     -- golden sunset
Atmosphere.SetTimeScale(0.02)      -- advance 0.02 hours per real second (0 = paused)

-- Or override individual lighting/sky/fog knobs for alien/underground moods:
Atmosphere.SetSun({ color = { 255, 190, 140 }, intensity = 1.1, shadowStrength = 0.72 })
Atmosphere.SetSky({ zenith = { 28, 42, 92 }, horizon = { 215, 130, 95 } })
Atmosphere.SetFog({ enabled = true, density = 0.008, heightFalloff = 0.03, baseHeight = 16 })

Atmosphere.ResetOverrides()        -- return to automatic time-of-day curves
```

### Independent shadow & point-light budgets

Shadow rendering and per-fragment point lighting are budgeted **independently** of terrain
`render_distance` so large worlds stay fast:

| Call | Purpose |
|---|---|
| `Atmosphere.SetShadowsEnabled(bool)` / `IsShadowsEnabled()` | Toggle directional shadow map pass |
| `Atmosphere.SetShadowMapSize(512..4096)` / `GetShadowMapSize()` | Depth texture resolution (snapped to power of two) |
| `Atmosphere.SetShadowDistance(units)` / `GetShadowDistance()` | Independent shadow frustum radius (only chunks inside this radius render into the depth pass) |
| `Atmosphere.SetShadowStrength(0..1)` / `GetShadowStrength()` | Shadow darkening strength |
| `Atmosphere.SetMaxPointLights(0..16)` / `GetMaxPointLights()` | Max nearest dynamic lights uploaded to shaders (`0` skips the fragment loop entirely) |
| `Atmosphere.SetPointLightDistance(units)` / `GetPointLightDistance()` | Max camera distance to evaluate local point lights |
| `Atmosphere.GetState()` | Returns a snapshot table of all active atmosphere & budget values |

## Dynamic local point lights (`Lighting.*` & `ent:SetLight`)

Create standalone lights or bind lights directly to entities (e.g. lamps, torches, beacons):

```lua
-- Standalone point light
local beacon = Lighting.CreatePointLight({
  x = 12, y = 66, z = 14,
  color = { r = 255, g = 210, b = 120 }, -- accepts [0..1] or [0..255]
  intensity = 2.0,
  radius = 14.0,
})
beacon:SetIntensity(2.4)
beacon:Destroy()

-- Entity-attached light (follows entity position & cleans up on Destroy)
lamp:SetLight({ color = { 255, 220, 130 }, intensity = 2.0, radius = 12.0, offsetY = 0.55 })
lamp:ClearLight()
```

The bundled Indicator Lamp prefab (`package/Scripts/Core/Devices/Prefabs/Lamp.lua`) automatically
casts a warm local point light when powered via IO and clears it when turned off.

## Blank-base cutout materials & multi-pass voxel entities

Blocks with `opacity: cutout` (such as foliage canopies, metal grates, or lattice fences) may
omit a `base` texture and rely purely on `resource`, `cover`, or `effect` alpha overlays — the
texture compositor preserves transparent regions cleanly into the `RGBA8` atlas, and both
terrain chunks and AssetStudio voxel entities route **Opaque**, **Cutout** (double-sided crisp
alpha cutoff), and **Translucent** geometry through separate passes with baked corner ambient
occlusion.

Console helpers: `time`, `shadows`, `fog` — see [Console & commands](/guide/console).
