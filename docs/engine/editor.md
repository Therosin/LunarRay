---
title: Editor internals
description: How terrain edit commands are built, applied and undone, and how the optional Lua editor uses them.
---

# Editor internals

The editor is not a separate mode of the data model. The engine exposes terrain editing
as a capability (`IWorldEditHost`, implemented by `OctreeChunkStreamer`), and the bundled
editor is an **optional Lua gameplay module** built on top of it. A game can omit the
module, replace it, or call the same primitives from its own tools.

`World.Edit.*` bindings expose the capability; `Program.cs` no longer contains editor
input handling, selection rendering or editor HUD content.

## Runtime editor module

`package/Scripts/Core/WorldEditor/` is the bundled reference editor:

| File | Responsibility |
|---|---|
| `init.lua` | Lifecycle (`Init`/`Enable`/`Disable`/`Shutdown`), mode toggle, per-frame input, brush/depth/tool state, UI state |
| `Selection.lua` | Selection formatting/validation on top of `World.Edit.Select` |
| `Tools.lua` | Tool precedence (`selectedTool` + held modifiers → `effectiveTool`) and operation dispatch |
| `GUI/WorldEditor/init.lua` | Compact bottom-center LunarUI panel |

Full module API, tool-state model and custom-editor examples:
[World editor module](/lua/world-editor).

Games opt in from `Scripts/main.lua`:

```lua
local WorldEditor = require("Core.WorldEditor")
WorldEditor.Init()          -- in OnInitAllLoaded
WorldEditor.Shutdown()      -- in OnWorldUnloading
```

`Enable()` calls `World.SetEditMode(true)`; `Disable()` clears it and clears the shared
preview channel. The engine flag still gates builder/texture modes and editor flight.

## Input pipeline

```text
Lua editor (Core.WorldEditor)
  → World.RaycastFromCamera(reach, { includeTerrain = true })
  → World.Edit.Select(hit, depth)
  → World.Edit.Carve / Place / Paint / PushFace / PushCorner / CycleCover / CycleEffect
    (or Net.EditTerrainOp on a remote client)
  → C# streams the hit into the existing command batch:
      streamer.TryGetGridSelection(...)
      → command batch
      → ExecuteChunkCommandBatch(coord, commands, editMin, editSize)
      → forward + inverse pushed to undo stack
```

The bindings accept the terrain decode fields returned by `World.RaycastFromCamera`
(`chunkX/Y/Z`, `path`, `leafX/Y/Z`, `leafSize`), so custom editors can pass the hit table
straight through. `World.Edit.Select` returns a table that also carries the grid cell,
face, nearest corner and face normal for previews.

`GridEditSelection` carries:

```csharp
(OctreeChunkCoord ChunkCoord,
 OctreeNodePath Path,
 OctreeFace Face,
 Vector3 CellMin,
 float CellSize,
 int Depth,
 OctreeCorner NearestCorner,
 Vector3 NearestCornerWorldPos)
```

`stepOutward` is the difference between carving (the hit cell) and placing (the adjacent
cell along the face normal).

## Operations

| Editor action | `World.Edit` | Streamer entry point | Commands |
|---|---|---|---|
| Carve | `Carve` | `TryCarveAtGrid` | ensure depth → `SetLeafStateCommand(Empty)` |
| Place | `Place` | `TryPlaceBlockAtGrid` | ensure depth → `SetLeafStateCommand(Solid)` → `SetBlockLayersCommand` |
| Paint face | `Paint(..., true)` | `TryPaintAtGrid(singleFaceOnly: true)` | `SetFaceMaterialCommand` |
| Paint block | `Paint(..., false)` | `TryPaintAtGrid(singleFaceOnly: false)` | `SetBlockLayersCommand` |
| Push/pull face | `PushFace` | `TryPushPullFaceAtGrid` | ensure leaf → `PushPullFaceCommand` |
| Push/pull corner | `PushCorner` | `TryPushPullCornerAtGrid` | ensure leaf → `CornerDisplacementCommand` |
| Cycle cover | `CycleCover` | `TryCycleCoverAtGrid` | `SetCoverCommand` |
| Cycle effect | `CycleEffect` | `TryCycleEffectAtGrid` | `SetEffectCommand` |
| Undo / redo | `Undo` / `Redo` | `UndoEdit` / `RedoEdit` | inverse batches |

Face offsets are clamped to `[-0.875, 0.875]` of the cell; a delta under `1e-4` is a
no-op. Corner displacement is applied to the nearest corner under the cursor.

## Batching and undo

`ExecuteChunkCommandBatch`:

1. Applies commands in order to the chunk's `EditableOctreeWorld`.
2. Collects each command's inverse.
3. On success, pushes a `ChunkEditHistoryEntry(coord, forward, inverses, editMin,
   editSize)` and marks the chunk dirty.
4. Caps history at **256** entries; older entries are discarded.
5. Invalidates the chunk's pending mesh work and schedules a remesh.

Undo applies the inverses in reverse order; redo re-applies the forward batch. Because
inverses are deep snapshots, undo restores layers, deformations and face materials
exactly.

## `OctreeEditorService`

A higher-level, headlessable editor model used by tests (and available for tooling).
It is **not** used by the bundled Lua editor; it exists alongside the direct streamer
helpers for deterministic replay and future tools.

- holds an `OctreeEditorSelection(Path, TargetDepth)`
- applies selection operations (`ApplySelectionLeafState`, `ApplySelectionFacePushPull`,
  `ApplySelectionFaceMaterial`, `ApplySelectionCornerDisplacement`,
  `ApplySelectionSubdivide`, `ApplySelectionMerge`, `ApplyBrushFill`,
  `ApplyBrushSetMaterial`)
- owns an `OctreeEditorCommandHistory(capacity = 256)` with `CanUndo`, `CanRedo`,
  `TryUndo`, `TryRedo`
- normalises selection depth (`EnsureSelectionDepth`, `SubdivideSelectionToDepth`,
  `MergeSelectionIfUniform`)

`OctreeEditorServiceBindings.CreateForRuntime(streamer, historyCapacity, targetDepth)`
constructs one for the live streamer.

## Content events

Carving and placing dispatch content scripts *around* the command:

```text
on_before_destroy (block → resource → cover → effect)   cancel?
  apply commands
on_destroy
```

Placement is symmetrical (`on_before_place`, `on_place`). Event contexts carry the
pre-edit layer ids and the cell centre. See [Block events](/lua/block-events).

## Remeshing

An edit marks the chunk dirty and the streamer schedules remesh work through its
render-revision/budget pipeline; edits near chunk borders wake neighbours through
the external neighbour sampler — there is no global remesh.

::: warning `max_dirty_remeshes_per_frame` is currently parsed but unused
`performance.max_dirty_remeshes_per_frame` (default 4, range 1–16) is parsed from
`engine.toml` into `EngineSettings` and copied onto
`OctreeChunkStreamer.MaxDirtyRemeshesPerFrame`, but no consumer reads that value
today (verified by searching `core/` for `MaxDirtyRemeshesPerFrame` — only the
declaration, the settings plumbing and the assignment exist). Do not rely on it as
a per-frame remesh cap; dirty-chunk pacing is governed by the streamer's render
revisions and budgets instead.
:::

## Failure modes

| Symptom | Cause |
|---|---|
| Command succeeds but nothing changes | Selection depth mismatch; the batch did not reach the target path |
| Edit "flickers" back | Undo/redo replayed against a chunk that unloaded; check hysteresis |
| Fine edit is ignored | Face offset clamped at ±0.875 or delta below 1e-4 |
| Layers disappear | A `SetBlockLayersCommand` with null ids overwrote them; that is the carve path |

## Testing

`--phase5-validate` runs `RunEditorWorkflowScenario`, which asserts:

- initial hash
- post-edit hash
- post-undo hash equals initial
- post-redo hash equals post-edit
- multi-depth edits
- undo/redo counts

`LunarRay.Editor.Tests` covers the Lua-facing surface without a window: selection/hit
round-tripping, every `World.Edit` operation and its arguments, remote read-only guards,
history detach on world dispose, `Input.GetBinding` hints, `Tools`/`Selection` logic, the
editor module lifecycle, and backwards-compatible `TerrainEditRequest` JSON.

If you change command semantics, update both the scenario and the hash expectations
deliberately — never re-pin a hash without understanding the diff.
