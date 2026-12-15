---
title: Chunk streaming
description: Authoritative chunk residency, generation, budgets, demand composition and the render handoff.
---

# Chunk streaming

`OctreeChunkStreamer` is the `Node` that owns authoritative streamed world data. It keeps
resident `EditableOctreeWorld` chunks, schedules generation on background workers, and
drives demand/retention. Terrain **rendering** is a separate pipeline:
`TerrainSurfaceRenderer` consumes snapshots from the streamer and owns quantization, meshing,
GPU upload and publication.

## Coordinates

```csharp
readonly record struct OctreeChunkCoord(int X, int Y, int Z)
```

- `ChunkResolution` cells per axis (default 16).
- `CellSize` world units per cell (default 1).
- `ChunkWorldSize = ChunkResolution * CellSize * ChunkWorldSizeMultiplier`.
- `FromWorldPosition(pos, chunkWorldSize)` and `ToWorldOrigin(...)` convert.

Streaming is horizontal around `FocusPosition` with vertical clamps
(`MinStreamChunkY`, `MaxStreamChunkY`, `ClampVerticalStreaming`) so an infinite world does not
stream infinite air.

## Lifecycle

`Streaming/OctreeChunkStreamingState.cs` records one `ChunkRecord` per coord:

```text
Unloaded → QueuedForLoad → Generating → Generated → Active
Active → QueuedForUnload → Unloading → Unloaded
                                  ↘ Failed
```

`Generated` means authoritative world data is published. There are no `Meshing` or
`PendingGpuUpload` states; render work is tracked by `TerrainRenderWork` and
`TerrainSurfaceRenderer`, independently of authoritative residency.

Each `ChunkRecord` stores its `State`, `LastError`, `LastTransitionUtc`, the last
`ChunkGenerationPayload` and a list of
`ChunkLifecycleTransition(Coord, From, To, Reason, UtcTimestamp)`. Generation payloads carry
a deterministic hash; stale jobs are discarded if the chunk was edited or unloaded while
work was in flight.

## Demand composition

Demand is the union of independent interests, never a bounding volume around them:

```text
demanded = surfaceDemand
        || playerLocalDemand
        || anchorDemand
        || multiplayerInterest
        || npcDemand
        || machineryDemand
        || luaChunkLoaderDemand;
```

Surface coverage follows each column's actual terrain extent; player-local demand is a
separate camera-Y band used for caves, overhangs and collision. Anchors, multiplayer
interest, NPCs, machinery and Lua chunk loaders declare their own sets. Overlaps are
deduplicated by the shared demand set. Two regions are never merged into one `min..max` span.

## Per-frame budgets

| Setting | Property |
|---|---|
| `performance.chunk_loads_per_tick` | `MaxChunkLoadsPerTick` |
| `performance.chunk_unloads_per_tick` | `MaxChunkUnloadsPerTick` |
| `performance.chunk_gpu_uploads_per_tick` | `MaxGpuUploadsPerTick` |
| `performance.chunk_gpu_unloads_per_tick` | `MaxGpuUnloadsPerTick` |
| `performance.chunk_background_schedules_per_tick` | `MaxBackgroundLoadSchedulesPerTick` |
| `world.unload_hysteresis_chunks` | `UnloadHysteresisChunks` |
| `performance.max_dirty_remeshes_per_frame` | `MaxDirtyRemeshesPerFrame` |

A frame typically:

1. Refreshes demand around focus/anchor/prediction points.
2. Queues generation work up to the prepared/in-flight budget.
3. Applies completed generation results to resident chunk worlds.
4. Evicts distant/retention-only worlds up to budget.
5. `TerrainSurfaceRenderer.Prepare` snapshots resident chunks, selects render quality,
   schedules/consumes mesh jobs and uploads replacements.

Budgets are caps, not targets. Raising them smooths pop-in at the cost of frame time;
lowering them reduces spikes but makes streaming lazier.

## Multi-chunk vs. scaffold mode

`WorldStartupOptions.EnableMultiChunkStreaming` (always true from the normal boot path)
creates one `EditableOctreeWorld` per chunk. When false, the streamer can fall back to a
single-octree scaffold used by early phases and some tests.

`EnableBiomeGenerationScaffold` controls whether biome macro generation is prepared at
startup. It can be disabled with `LUNARRAY_PHASE2_GENERATE_SCAFFOLD=0`.

## Generation

The streamer receives a `BiomeProvider`, `WorldContentRegistry` and the
biome/template/stamp catalogs. `BiomeMacroWorld` samples heights and symbols; the octree
generator turns columns into cells with surface layers and resources.

Generation-time terrain simplification is controlled by
`[generation] terrain_quantization_level`:

- default `0.5` — snaps generated heights to half-block steps;
- `0.0` — explicit full-resolution generation.

It is applied before octree construction/collapse and changes the authoritative generated
shape. It is unrelated to `[rendering.terrain] minimum_quantization_level` or LOD bands.
`SampleTerrainHeightAt(x, z)` is the Lua `World.GetTerrainHeight` source.

## Render handoff

The streamer exposes a main-thread observation set through `ReadTerrainChanges(reset)`:

```csharp
TerrainObservation(ReadChunks, Departures)
TerrainReadChunk(Coord, Region, World, Revision, ChangedFromRevision, ChangedPaths)
```

`reset` (or an epoch/size change) emits a full snapshot of all resident chunks; steady-state
observations contain only recorded changes and departures. `TerrainSurfaceRenderer.Prepare(epoch, observation, camera, …)`
passes those observations to `TerrainRenderWork`. For each wanted chunk the renderer:

1. captures a coherent `SurfaceOctree` snapshot (with incremental refresh when the edit delta
   matches the previous revision),
2. resolves `RenderQuality` from `LodManager`,
3. captures the published seam quality of face/edge neighbours,
4. quantizes on a worker when level > 0 (`QuantizedSurfaceCache`),
5. meshes with `AdaptiveSurfaceMesher.Build`, uploads, and publishes atomically.

Authoritative residency is never changed by render quality. A chunk can be `Active` while a
replacement render mesh is in flight; old geometry remains published until the replacement
uploads.

## Persistence and the journal

`Streaming/OctreeStreamingJournal.cs` defines:

```csharp
interface IWorldJournal
{
    string WorldId { get; }
    int CurrentSequence { get; }
    IReadOnlyList<WorldJournalChunkSnapshot> Snapshots { get; }
    IReadOnlyList<WorldJournalDelta> Deltas { get; }
    void AppendSnapshot(WorldJournalChunkSnapshot snapshot);
    void AppendDelta(WorldJournalDelta delta);
    WorldJournalReplayReport ReplayDeterministic(
        Func<WorldJournalDelta, bool> applyDelta,
        Func<string> computeFinalHash);
}
```

`DescribeState()` is **not** part of `IWorldJournal`
(`OctreeStreamingJournal.cs:43-53`); it exists only on the concrete
`InMemoryWorldJournalStub` (`OctreeStreamingJournal.cs:101-109`).

`InMemoryWorldJournalStub` records snapshots (`Coord`, `StateHash`, `SequenceId`,
`CapturedUtc`) and deltas (`Coord`, `CommandName`, `DeterministicHash`), and replays them in
sequence order while comparing hashes. On-disk persistence is handled separately by
`WorldPersistenceService`; see [Saves & InitialData](/guide/persistence).

## Stream requests

`OctreeStreamRequest(OctreeChunkCoord Coord, int Priority, string Reason)` is the unit used
when ordering work. Reasons are diagnostic strings such as `"focus"`, `"edit"` or
`"hysteresis"`.

## Testing

- `--phase4-validate` runs persistence replay and async streaming scenarios.
- `LunarRay.Meshing.Tests/TerrainRenderWorkTests.cs` covers render scheduling, stale
  rejection, neighbour quality changes, departure retention and bounded churn.
- `LunarRay.Meshing.Tests/LodPolicyTests.cs` covers band selection, hysteresis, the derived
  cache and mixed-LOD seams.

## Known gaps

- Terrain generation is still primarily depth-targeted rather than fully error-driven;
  `terrain_quantization_level` is a global simplification knob, not adaptive generation.
- Remote/distant visual terrain does not yet exist independently of authoritative residency.
