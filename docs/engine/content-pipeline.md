---
title: Content pipeline
description: How YAML becomes definitions, compiled scripts and composited materials at startup.
---

# Content pipeline

```text
Assets/*.yml
  → AssetLoader (YAML → models)
  → WorldContentRegistry / catalogs
  → CompiledScriptBinding
  → mesher + atlas + runtime
```

## Load order

At world startup (`DefaultWorldRuntimeFactory`):

1. `BiomeAssetCatalog.LoadFromAssetsVfs()` — every `World/Biomes/*.yml`.
2. Choose active biomes (explicit `init.lua` list or all).
3. `WorldContentRegistry.LoadFromAssetsVfs(lua)` — `Blocks`, `Resources`, `Covers`,
   `Effects`, `Prefabs` (plus `Characters/Prefabs` into the same prefab dictionary), then
   the AI catalogs (`AI/Situations`, `AI/Dialogue`) — `WorldContentRegistry.cs:628-639`.
4. `TemplateAssetCatalog.LoadFromAssetsVfs()` and `StampAssetCatalog.LoadFromAssetsVfs()`
   when the scaffold is enabled.
5. Build the `OctreeChunkStreamer` with provider, content registry and catalogs.

Everything is loaded once. Content changes require a restart.

## Definitions

`WorldContentRegistry` owns **seven** dictionaries, keyed case-insensitively by `id`
(`WorldContentRegistry.cs:612-626`):

| Type | Model | Notable fields |
|---|---|---|
| Block | `BlockDefinition` | id, name, baseMaterial, textures, opacity, collision, alpha, feather, biomeBlend, fluid, script |
| Resource | `ResourceDefinition` | overlay, allowedBlocks, dropItem, min/maxYield, script |
| Cover | `CoverDefinition` | overlay, foliage, foliageDensity, feather, biomeBlend, script |
| Effect | `EffectDefinition` | overlay, darkenFactor, script |
| Prefab | `PrefabDefinition` | kind, voxels, script |
| Situation | `SituationDefinition` (`core/AI/AiDefinitions.cs:170`) | id, name, priority, minDuration, cooldown, `when`/`exit` conditions, appraisal |
| Dialogue pool | `DialoguePoolDefinition` (`core/AI/AiDefinitions.cs:196`) | id, triggers, role, priority, weight, cooldowns, condition, lines (key/text/weight/tone/condition) |

The two AI catalogs load in `LoadAiCatalogs()` (`WorldContentRegistry.cs:940-987`):
`AI/Situations/*.yml` (catalog bundle with `situations`, or a single definition per file)
and `AI/Dialogue/*.yml` (bundle with `pools`, or a single pool), registered via
`RegisterSituation` / `RegisterDialoguePool`. Per-file failures log a warning and are
skipped. Prefabs from `Characters/Prefabs` share the `_prefabs` dictionary
(`WorldContentRegistry.cs:636`).

Model, animation and clothing content (entity/prefab models, animation banks,
equipment/clothing slots) follows the same registry pattern but is owned by the
entity/animation systems; see [Animation & clothing](/engine/animation-clothing).

It also answers render questions:

- `ResolveOpacity(blockId)`
- `ResolveSurfaceFeather(blockId, resourceId, coverId)`
- `AllowsBiomeBlend(...)`
- `DispatchVoxelEvent(eventName, context)`

## Script compilation

`ScriptSpec { File?, Source?, Events }` → `CompiledScriptBinding.TryCompile(lua, ownerKey, spec)`:

1. Reads the file from the scripts VFS (then assets VFS) or takes inline source.
2. Registers `ScriptEventContext` as userdata.
3. Executes the code in a namespace derived from the owner key (`block_dirt`,
   `resource_copper`, …).
4. Resolves each `events` entry to a function name, warning if missing.
5. Caches an event→function dictionary for O(1) dispatch.

If compilation throws, the error is logged and the binding is null; the content still
exists, just without scripts.

## Material composition

For each face of a solid leaf the mesher builds a key
`layer:b=…;r=…;c=…;e=…;f=top|bottom|sides`. At draw-time:

1. `TerrainTextureAtlas.TryGetOrAddTile(key, compositor, registry, out slot)`.
2. If absent, `LayeredTextureCompositor` composes the tile at **`TerrainTextureAtlas.TileSize`**
   — **64×64 by default** (`TerrainTextureAtlas.cs:36-42`; `LUNARRAY_TERRAIN_TILE_SIZE`
   accepts `32` or `128` at startup):
   - load the block's per-face texture,
   - resize nearest-neighbour to `TileSize × TileSize`,
   - composite resource overlay (alpha from the sprite sheet or texture),
   - composite cover overlay,
   - apply effect overlay or darken,
   - return RGBA bytes.
3. Upload into the padded atlas slot and mark the atlas dirty.

**Channel composition.** The same layered composition runs per material channel
(`LayeredTextureCompositor.ComposeChannelTexture` at `TileSize`,
`LayeredTextureCompositor.cs:309-332`; standalone tiles at `:348`): for
Emissive/Normal/Specular, each layer's companion texture (`_EM`/`_NRM`/`_SPC`,
resolved via `MaterialChannelPaths.CompanionPath`) is composited with the same
coverage semantics onto a neutral canvas (transparent black for emissive,
`(128,128,255,255)` for normal, white for specular); if no layer provides that
channel the tile for that channel is absent. Each present channel lands in its
own atlas page at the same slot (see
[Material channels](/engine/rendering#material-channels)).

The compositor caches source images and finished textures; the atlas caps at 256 slots.

## Biome and template loading

- `BiomeAssetCatalog` deserializes to `BiomeAssetDefinition`, normalises `symbolHeights`
  into a case-sensitive dictionary (symbols are literal), and keeps insertion order for
  rules/layers.
- `TemplateAssetCatalog` parses `template_grid`, validates `size × size` symbols, and
  indexes by name and category with weights.
- `StampAssetCatalog` loads PNG heightfields into normalized 16-bit arrays
  (`ParsedStampAsset`), with optional masks and blend/rotation config.

Failures are per-file: one bad YAML logs and is skipped; the rest load.

## Determinism

- Catalog iteration that affects generation is ordered (by name/category) rather than
  dictionary order.
- Template and stamp selection use seeded hashes, not `System.Random`.
- The same asset files + seed produce the same macro grids and heights.

## Adding a content type

1. Add a definition model and a loader folder in `WorldContentRegistry`.
2. Extend the relevant `Resolve*` methods used by the mesher.
3. Add a `ScriptSpec` if it should be scriptable.
4. Add it to the docs and to the sample content.
5. Add a deterministic test if it affects generation.

## Known gaps

- Biome prop rules scatter configured voxel models; see [Biomes](/world/biomes).
- `template.generator.overrides` supports `terrain_height` and `terrain_relief`; other
  types such as `tree_density` are parsed but unused.
- Asset hot-reload does not exist (by design: catalogs are immutable after startup).
