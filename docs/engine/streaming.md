---
title: Chunk streaming
description: The asynchronous load/generate/mesh/upload pipeline, budgets, coordinate system and journal.
---

# Chunk streaming

`OctreeChunkStreamer` is the `Node` that owns the streamed world. It keeps a dictionary
of loaded chunk worlds, schedules work to background workers, uploads meshes on the main
thread and renders visible buckets.

## Coordinates

```csharp
readonly record struct OctreeChunkCoord(int X, int Y, int Z)
```

- `ChunkResolution` cells per axis (default 16).
- `CellSize` world units per cell (default 1).
- `ChunkWorldSize = ChunkResolution * CellSize * ChunkWorldSizeMultiplier`.
- `FromWorldPosition(pos, chunkWorldSize)` and `ToWorldOrigin(...)` convert.

Streaming is horizontal around `FocusPosition` with vertical clamps
(`MinStreamChunkY`, `MaxStreamChunkY`, `ClampVerticalStreaming`) so an infinite world
does not stream infinite air.

## Lifecycle

The streaming state (`Streaming/OctreeChunkStreamingState.cs`) records one
`ChunkRecord` per coord:

```text
Unloaded → QueuedForLoad → Generating → Meshing
        → PendingGpuUpload → Active
        → QueuedForUnload → Unloading
                    ↘ Failed
```

Each `ChunkRecord` stores its `State`, `LastError`, `LastTransitionUtc`, the last
`ChunkGenerationPayload` / `ChunkMeshPayload` and a list of
`ChunkLifecycleTransition(Coord, From, To, Reason, UtcTimestamp)`.

Payloads carry a deterministic hash. The streamer uses it to detect a stale job whose
chunk was edited or unloaded while work was in flight.

## Per-frame budgets

Settings map to `OctreeChunkStreamer` properties:

| Setting | Property |
|---|---|
| `chunk_loads_per_tick` | `MaxChunkLoadsPerTick` |
| `chunk_unloads_per_tick` | `MaxChunkUnloadsPerTick` |
| `chunk_gpu_uploads_per_tick` | `MaxGpuUploadsPerTick` |
| `chunk_gpu_unloads_per_tick` | `MaxGpuUnloadsPerTick` |
| `chunk_background_schedules_per_tick` | `MaxBackgroundLoadSchedulesPerTick` |
| `unload_hysteresis_chunks` | `UnloadHysteresisChunks` |
| `max_dirty_remeshes_per_frame` | `MaxDirtyRemeshesPerFrame` |

A frame typically:

1. Computes the desired chunk set around the focus (plus hysteresis).
2. Queues new loads and distant unloads up to budget.
3. Schedules generation/meshing jobs on background workers.
4. Consumes completed payloads, applies them to the state.
5. Uploads a bounded number of meshes to GPU.
6. Frees a bounded number of GPU buffers.
7. Remeshes dirty (edited) chunks, up to budget.
8. Updates visibility and draws.

This is why editing a large area can take several frames to appear: remeshing is
deliberately rate-limited.

## Multi-chunk vs. scaffold mode

`WorldStartupOptions.EnableMultiChunkStreaming` (always true from the normal boot path)
creates one `EditableOctreeWorld` per chunk. When false, the streamer can fall back to a
single-octree scaffold used by early phases and some tests.

`EnableBiomeGenerationScaffold` controls whether biome macro generation is prepared at
startup. It can be disabled with `LUNARRAY_PHASE2_GENERATE_SCAFFOLD=0`.

## Generation

The streamer receives a `BiomeProvider`, `WorldContentRegistry` and the biome/template/
stamp catalogs. `BiomeMacroWorld` samples heights and symbols; the octree generator turns
columns into cells with surface layers and resources.

`SampleTerrainHeightAt(x, z)` is the Lua `World.GetTerrainHeight` source.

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
    string DescribeState();
}
```

`InMemoryWorldJournalStub` records snapshots (`Coord`, `StateHash`, `SequenceId`,
`CapturedUtc`) and deltas (`Coord`, `CommandName`, `DeterministicHash`), and replays them
in sequence order while comparing hashes.

This journal supports deterministic replay validation. On-disk world persistence is
handled separately: modified chunks and other state are written by the persistence
service. See [Saves & InitialData](/guide/persistence).

## Stream requests

`OctreeStreamRequest(OctreeChunkCoord Coord, int Priority, string Reason)` is the unit
used when ordering work. Reasons are diagnostic strings that surface in transition
records; keep them meaningful (`"focus"`, `"edit"`, `"hysteresis"`, …).

## Testing

`--phase4-validate` runs:

- a persistence replay scenario (snapshot + deltas + hash), and
- an async streaming scenario (lifecycle transitions and payload application).

Both must pass before touching streaming invariants.

## Known gaps

- Near-surface subdivision is conservative for visual correctness; very fine detail is
  expensive.
- Chunk generation payloads in some early paths are hash-only placeholders; the live
  path uses real chunk worlds.
- There is no cross-chunk neighbour cache; meshing uses external samplers instead.
