---
title: Glossary
description: The terms used across the engine, the content format and this documentation.
---

# Glossary

| Term | Meaning |
|---|---|
| **Chunk** | A cubic region of the world, streamed independently. At `chunk_depth = 4` it is 16×16×16 cells of 1 unit. |
| **Octree** | A tree where each node has eight children. A node can split to represent finer detail; a leaf stores one cell's layers. |
| **Leaf** | A terminal octree node. It holds block, resource, cover, effect and fluid data. |
| **Grid depth** | How many times a chunk has been subdivided. Depth 4 = 1-unit cells; depth 7 = 0.125-unit cells. |
| **Macro grid** | Per-biome grid of symbols (default 128×128) that drives large-scale terrain structure. |
| **Symbol** | A string like `.`, `0` or `4` in a template or macro grid. Biomes map symbols to heights. |
| **Template** | An authored square fragment of symbols, scattered into a biome region. |
| **Stamp** | A grayscale heightfield image blended into terrain at a world position. |
| **Biome** | A region type: material, symbols, templates, stamps, terrain shaping and surface layers. |
| **Surface layer** | A rule that paints block/cover/ore based on height, slope and noise. Evaluated top-to-bottom; first match wins. |
| **Feather** | How far a material blends at its edges (`none`, `short`, `medium`). |
| **Layer** | One of block, resource, cover, effect, fluid level within a cell. |
| **Material** | A render definition under `Assets/Materials/<id>/`, referenced by `baseMaterial`. |
| **Cover** | A thin overlay such as grass or snow, optionally scattering foliage billboards. |
| **Resource** | An embedded ore/vein overlay inside a block. |
| **Effect** | A non-geometric surface overlay such as cracks or wetness. |
| **Prefab** | An authored voxel structure or entity definition; biome prop rules can scatter configured voxel models. |
| **VFS** | Virtual file system. `scripts` and `assets` are read-only mounts; `FS` is writable disk. |
| **Scripts VFS** | The `Scripts/` folder as seen by `require`, `Script.*` and content scripts. |
| **Assets VFS** | The `Assets/` folder as seen by `Assets.*` and content loading. |
| **Namespace** | An isolated Lua environment for one script/container. Engine globals remain visible. |
| **GameKey** | A named persistent value with Normal/Burned/Consumed lifecycle. |
| **Token** | A named, reference-counted lease. A gate is active while any bound token is claimed. |
| **Gate** | A consumer switch driven by tokens, e.g. `Screen.Cursor`, `Input.Suppress`. |
| **Condition** | A sampled boolean predicate with `Enter`/`Exit` events. |
| **Claim** | One acquisition of a token. Releasing it is idempotent. |
| **Command** | A descriptor (`name`, `usage`, `run`) registered with `Core.Command.Manager`. |
| **Cheat** | A command flag; cheats can be globally disabled. |
| **Draw hook** | A Lua callback registered with `Screen.OnDraw`, run every frame. |
| **Retained UI** | LunarUI trees that persist and are laid out/drawn each frame by the host. |
| **Immediate UI** | `Screen.Draw.*` primitives issued fresh every frame. |
| **`dt`** | Delta time in seconds since the previous frame/tick. |
| **Seed** | Integer that deterministically selects generated terrain. |
| **Sea level** | Reference height for water and `relativeToSeaLevel` content. Defaults to `floor(height / 3)`. |
| **Scaffold** | Biome macro generation stage; disable with `LUNARRAY_PHASE2_GENERATE_SCAFFOLD=0`. |
| **Validation phase** | Deterministic scenario (1–5) run headlessly to verify engine invariants. |
| **Edit command** | A reversible world mutation with an inverse, stored for undo/redo. |
| **Journal** | Streaming/persistence primitives recording chunk snapshots and command deltas. |
| **Scene tree** | Node hierarchy (`Root`, `World`, `PlayerManager`, …) updated each frame. |
| **Node** | A scene-tree element with lifecycle hooks (ready/update/draw). |
| **Main thread** | The only thread allowed to touch Lua state, scene nodes and GPU resources. |
