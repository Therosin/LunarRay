---
title: Stamps
description: Blend grayscale heightfield images into terrain to make mountains, mesas, canyons and calderas.
---

# Stamps

A stamp is a **heightfield image** blended into the terrain. It is the tool for features
that are easier to draw than to describe: a volcano caldera, a tabletop mesa, a winding
canyon.

```text
alpine_peak.png  (grayscale heightfield)
        ↓ sampled in world space
world height  +  stamp * amplitude
```

Definitions live in `Assets/World/Stamps/*.yml`; the images usually sit next to them.

## A complete stamp

```yaml
name: Alpine Peak
description: Sharp pyramidal alpine mountain horn with radiating knife-edge aretes.
category: Alpine

stamp:
  source: World/Stamps/alpine_peak.png
  # mask: World/Stamps/alpine_peak_mask.png   # optional

  operation: add          # add | subtract | max | min | blend | replace
  strength: 1.0
  amplitude: 46.0         # vertical influence in blocks

  worldSize: 155          # width in world units
  cellSpacing: 185        # grid spacing between candidate placements
  spawnChance: 0.68
  edgeFade: 0.16
  warpStrength: 0.11

  rotation: random        # random | cardinal | none
  mirror: true
  horizontalScale: [0.85, 1.35]
  verticalScale: [0.85, 1.25]
  weight: 1.4
```

## Creating a stamp

1. **Paint the heightfield.** Make a square grayscale PNG (512×512 is plenty):
   white = highest, black = lowest. Keep the borders dark for raised features so
   the stamp fades into the terrain instead of ending in a wall (an explicit
   `mask` or `edgeFade` helps, but a painted falloff is better). Save it under
   `package/Assets/World/Stamps/`, next to the other stamp images.
2. **Write the definition.** Add a `.yml` beside the PNG with `name`,
   `description`, `category`, and a `stamp:` block whose `source` is the PNG path
   relative to `Assets/` (see [A complete stamp](#a-complete-stamp) above).
3. **Register it with a biome.** Either list its name under the biome's `stamps:`,
   its category under `stampCategories:`, or rely on the fallback in
   [Placement](#placement). A stamp no biome selects is never placed.
4. **Restart the engine.** Biome/stamp catalogs load at startup; there is no
   hot reload, so a running game will not see the new files.
5. **Verify with a preview** instead of walking the world:

```sh
dotnet run --project LunarRay.csproj -- --preview-stamp "Alpine Peak" --seed 1337 --size 512 --res 512
```

   Success prints `TerrainPreview.Success=True` with `TerrainPreview.Heightmap=`
   and `TerrainPreview.Slice=` paths (PNGs land in `previews/` by default, or the
   `--out` folder); failure prints a reason and exits **7** — see
   [Validation](/engine/validation#preview-cli). Iterate on the image/fields and
   re-run the preview until the shape looks right, then confirm in game.

## Fields

| Field | Default | Meaning |
|---|---|---|
| `source` | — | PNG path relative to `Assets/` |
| `mask` | auto | Optional mask; without one, an edge fade or the image alpha is used |
| `operation` | `add` | How the stamp combines with existing height |
| `strength` | `1.0` | Overall multiplier |
| `amplitude` | `24.0` | Vertical extent in blocks |
| `worldSize` | `96` | Width of one stamp in world units |
| `cellSpacing` | `180` | Spacing of placement candidates (clamped 32–1024) |
| `spawnChance` | `0.55` | Chance a candidate actually places (0.01–1) |
| `edgeFade` | `0.22` | Feathering at the stamp border |
| `warpStrength` | `0.12` | Domain warp; breaks up straight edges |
| `rotation` | `random` | `random`, `cardinal` (90°) or `none` |
| `mirror` | `true` | Allow mirroring |
| `horizontalScale` | `[0.85, 1.25]` | Random horizontal scale range |
| `verticalScale` | `[0.85, 1.20]` | Random vertical scale range |
| `weight` | `1.0` | Selection weight among a biome's stamps |

## Operations

| Operation | Effect | Use for |
|---|---|---|
| `add` | Adds the heightfield | Mountains, hills, ridges |
| `subtract` | Removes height | Canyons, basins, craters |
| `max` | Keeps the higher of the two | Guaranteed peaks |
| `min` | Keeps the lower | Guaranteed cuts |
| `blend` | Interpolates toward the stamp | Smooth domes |
| `replace` | Sets height outright | Plateaus |

`strength` scales the result after the operation; `amplitude` sets the vertical range of
the normalized image.

## Image guidelines

- **Grayscale.** Black is the lowest value, white the highest. The engine normalizes.
- **Square images** work best; they map to a `worldSize` × `worldSize` footprint.
- **Borders matter.** Keep the edges dark (for raised features) so stamps fade into the
  terrain instead of ending in a wall. `edgeFade` helps, but a painted falloff is better.
- **Resolution is cheap.** A 512×512 heightfield is plenty for a 155-unit feature.
- **Masks** are optional. A mask image limits where the stamp influences terrain; white
  = full influence.

## Placement

Stamps are selected by the biome:

```yaml
stampCategories:
  - Alpine
stamps:
  - Alpine Peak
```

For each biome region the generator walks a world-space candidate grid at
`cellSpacing`, rolls `spawnChance`, then blends the stamp with random rotation, mirror
and scale according to its options. Because placement is in **world space**, a stamp is
seamless across region and chunk boundaries.

Selection order:

1. Explicit `stamps` names.
2. `stampCategories`.
3. If neither resolves, the biome's category.
4. If still empty, no stamps.

## Previewing

```sh
dotnet run --project LunarRay.csproj -- --preview-stamp "Alpine Peak" --seed 1337 --size 512 --res 512
```

Add `--world-height` and `--sea-level` to test a specific world scale. Output goes to
`previews/` unless `--out <dir>` is given.

## Combining with templates

Stamps and templates are complementary:

- **Templates** decide local structure (where ridges and basins sit).
- **Stamps** impose large recognizable landmarks.

A biome can use both. Stamps are applied after the macro grid is sampled and before
biome `rules`, so a `canyon_cut` rule can carve through a stamp.

## Troubleshooting

| Symptom | Check |
|---|---|
| Nothing appears | `spawnChance`, `weight`, and whether the biome lists the stamp/category |
| A visible square seam | Image edges are not faded; paint a falloff or add `mask` |
| Peaks are too sharp | Lower `verticalScale`, `amplitude`, or use `blend` |
| Canyons flood | `subtract` stamps can cut below sea level; gate with a `clamp_min` rule |
| Stamp is mirrored differently | Set `mirror: false` for directional features |
