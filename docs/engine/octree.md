---
title: Octree world
description: The scene-graph-free octree data model — nodes, leaves, layers, paths and edit commands.
---

# Octree world

LunarRay's editable world is a sparse octree per chunk. Unlike a uniform voxel grid, a
region can be subdivided where detail is needed and collapse back when it is uniform.

## Data model

```text
EditableOctreeWorld
└─ Root : EditableOctreeNode
   ├─ Internal → 8 children (byte 0..7)
   └─ Leaf     → Solid or Empty + layers + deformation
```

`EditableOctreeNode`:

| Member | Meaning |
|---|---|
| `Kind` | `Internal` or `Solid`/`Empty` leaf |
| `BlockId`, `ResourceId`, `CoverId`, `EffectId` | Layer ids |
| `FluidLevel` | `0` source/non-fluid, `1..7` flowing |
| `SubmergedFluidId` | Fluid around a partial solid leaf |
| `FaceOffsets[6]` | Per-face push/pull displacement |
| `CornerDisplacements[8]` | Per-corner deformation |
| `FaceMaterials[6]` | Per-face material override |

Key operations: `Subdivide`, `TryMergeUniformChildren`, `CloneDeep`,
`OverwriteFrom`, `SetLayeredState`, `IsFullOpaqueCube`, `IsFaceFlushOpaque`,
`HasAnyGeometryDeformation`.

## Paths

`OctreeNodePath` is a sequence of child indices from the root:

```text
root            the whole chunk
0/3             child 0, then child 3
0/3/7/1/...     deeper
```

`Depth` is the number of segments. A path at the chunk's maximum depth is a cell of
size `chunkWorldSize / 2^depth`. Paths are used by edit commands, snapshots, the editor
selection, and the journal.

`OctreeNodePath.Parse("0/3/7")` and `ToString()` round-trip.

## Edit commands

Every mutation is an `IOctreeEditCommand` with an `Apply(world)` returning
`OctreeEditCommandResult(Success, Failure, Inverse, StateHashAfter)`.

| Command | Effect |
|---|---|
| `SubdivideNodeCommand` | Split a leaf into 8 children |
| `MergeNodeCommand` | Collapse uniform children |
| `SetLeafStateCommand` | Make a leaf solid or empty |
| `PushPullFaceCommand` | Offset one face by a delta |
| `CornerDisplacementCommand` | Move one corner |
| `SetFaceMaterialCommand` | Assign a per-face material |
| `SetBlockLayersCommand` | Set block/resource/cover/effect/fluid, plus face materials |
| `SetCoverCommand`, `SetResourceCommand`, `SetEffectCommand` | Change one layer |
| `RestoreNodeSnapshotCommand` | Restore a deep snapshot (the universal inverse) |

`Apply` snapshots the node before mutating and returns a `RestoreNodeSnapshotCommand`
as the inverse. That gives undo for free and lets validation replay and compare hashes.

```csharp
var result = world.Execute(new SetLeafStateCommand(path, OctreeCellState.Solid));
if (result.Success && result.Inverse is not null)
    undo.Push(result.Inverse);
```

## Determinism

`EditableOctreeWorld.ComputeDeterministicStateHash()` walks the tree and hashes the
canonical state (structure, layers, deformations, materials). Two worlds that received
the same commands in the same order produce the same hash, independent of chunk load
order.

This is the backbone of [validation](/engine/validation):

```text
initial hash → apply N commands → post hash → apply inverses → initial hash again
```

## Derived render snapshots

The renderer does not mutate the authoritative tree to obtain LOD. It derives a separate
snapshot with `OctreeQuantizer.Quantize(root, bounds, level)`:

- level 0 is an exact structural copy;
- levels > 0 are absolute error budgets, preserving topology/materials/fluids where they
  cannot be represented safely;
- the result is cached by `(chunk, revision, level)` in `QuantizedSurfaceCache`;
- it is only consumed by `AdaptiveSurfaceMesher`/`TerrainSurfaceRenderer`.

Collision, editing, simulation, persistence and replication always read the authoritative
tree. See [Octree quantization](/octree-quantization) and
[Meshing & rendering](/engine/rendering).

Generation-time terrain simplification is separate: `[generation] terrain_quantization_level`
(default `0.5`, `0` = full resolution) alters the authoritative generated shape before
collapse.

## Collision and raycasting

- `OctreeCollider.MoveAndSlide(...)` sweeps an AABB through the octree with slide
  response, step-up and fluid sensing. Returns a `MoveAndSlideResult` with position,
  velocity, grounded/wall/ceiling flags, total step-up and fluid info.
- `OctreeRaycaster` returns `OctreeRaycastHit` (chunk coord, path, cell min/size, face).
- `OctreeChunkStreamer.TryGetGridSelection(hit, targetDepth, stepOutward, out sel)`
  snaps a hit to the editor's current grid depth.
- `OctreeRaycaster.GetFaceCorners` / `GetCornerWorldPosition` / `GetFaceNormal` drive the
  selection gizmo.

The Lua player calls `move_and_slide`; all gameplay movement remains script-side.

## Editor integration

Two layers exist:

1. **Direct streamer helpers** — `TryCarveAtGrid`, `TryPlaceBlockAtGrid`,
   `TryPaintAtGrid`, `TryPushPullFaceAtGrid`, `TryPushPullCornerAtGrid`,
   `TryCycleCoverAtGrid`, `TryCycleEffectAtGrid`, plus undo/redo. They are implemented by
   `OctreeChunkStreamer` through `IWorldEditHost` and exposed to Lua as `World.Edit.*`.
   The optional `Core.WorldEditor` module is a client of these primitives.
2. **`OctreeEditorService`** — a selection + command history abstraction used by tests
   and available for future tools. It exposes `ApplySelectionLeafState`,
   `ApplyBrushFill`, `ApplySelectionSubdivide`, `Undo`, `Redo`, depth normalisation, etc.

See [Editor internals](/engine/editor) and the
[World editor module](/lua/world-editor).

## Important invariants

- A solid leaf's layer ids are nullable, but an opaque renderer expects a block id.
- Face offsets and corner displacements belong to leaves, not internal nodes.
- Merging is only legal when all eight children are leaves with equal `LeafState` and
  equal layered payloads — **and** their deformation is trilinear-compatible within
  `0.001` (0.1% of child size): `TryMergeUniformChildren` rejects differing
  `LeafState`/payloads, then `TryReconstructMergedDeformation` requires every child's
  face offsets and corner displacements to match the parent-space trilinear field
  reconstructed from the children (`EditableOctreeWorld.cs:274-389`). Mixed
  occupancy (solid+empty siblings) therefore never collapses, while uniformly-owned
  deformed children collapse only when that field matches.
- Paths address logical positions; a command must subdivide down to the target before
  mutating.
- Chunk-local paths are relative to the chunk; the chunk streamer translates them.
