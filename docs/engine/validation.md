---
title: Validation
description: The five deterministic CLI scenarios, preview tools, and what they prove.
---

# Validation

LunarRay has two verification layers: **MSTest tests** and **deterministic CLI scenarios**
that exercise the engine headlessly and print a report. The CLI scenarios are the fastest
way to prove a world-pipeline change did not break determinism.

## Running

```sh
dotnet test LunarRay.Tests/LunarRay.Tests.csproj

dotnet run --project LunarRay.csproj -- --phase1-validate
dotnet run --project LunarRay.csproj -- --phase2-validate
dotnet run --project LunarRay.csproj -- --phase3-validate
dotnet run --project LunarRay.csproj -- --phase4-validate
dotnet run --project LunarRay.csproj -- --phase5-validate
```

Each scenario also runs when its environment variable is `1`
(`LUNARRAY_PHASE1_VALIDATE`, …). Exit codes:

| Phase | Failure exit |
|---|---|
| 1 | 2 |
| 2 | 3 |
| 3 | 4 |
| 4 | 5 |
| 5 | 6 |
| success | 0 |

## Phase 1 — determinism round-trip

Scenario: `OctreePhase1Validation.RunDeterminismRoundTripScenario`.

Proves:

- editing an octree produces a stable state hash,
- applying inverses returns the initial hash,
- replaying the same command log produces the same hash.

Report keys:

```text
Phase1Validation.Success
Phase1Validation.InitialHash
Phase1Validation.PostEditHash
Phase1Validation.RoundTripHash
Phase1Validation.ReplayHash
Phase1Validation.FailureReason
```

## Phase 2 — deterministic generation

Scenario: `OctreePhase2Validation.RunDeterministicGenerationScenario` (biome catalog,
seed 1337, depth 4).

Proves two independent generation runs produce the same hash and command count.

```text
Phase2Validation.Success
Phase2Validation.HashA
Phase2Validation.HashB
Phase2Validation.CommandCountA
Phase2Validation.CommandCountB
```

Regenerate assets or change generation and these hashes will move. That is expected;
change them deliberately, not to make CI green.

## Phase 3 — meshing and cracks

Scenario: `OctreePhase3Validation.RunPhase3Checks` over a generated world.

Proves the mesher produces no cracks and sane mesh counts for the generated terrain.

```text
Phase3Validation.Success
Phase3Validation.CrackCount
Phase3Validation.MeshCount
```

Use this when changing subdivision, face visibility or neighbour sampling.

## Phase 4 — persistence and async streaming

Scenarios:

- `RunPersistenceReplayScenario` — journal snapshot + deltas replay to the same hash.
- `RunAsyncStreamingScenario` — chunk lifecycle transitions under async load.

```text
Phase4Validation.Persistence.Success
Phase4Validation.Persistence.ReplayHash
Phase4Validation.Persistence.TransitionCount
Phase4Validation.Streaming.Success
Phase4Validation.Streaming.TransitionCount
```

## Phase 5 — editor workflow

Scenario: `OctreePhase5Validation.RunEditorWorkflowScenario`.

Proves:

- initial hash,
- post-edit hash,
- undo returns to the initial hash,
- redo returns to the post-edit hash,
- multi-depth edits behave,
- undo/redo counters are correct.

```text
Phase5Validation.Success
Phase5Validation.InitialHash
Phase5Validation.PostEditHash
Phase5Validation.PostUndoHash
Phase5Validation.PostRedoHash
Phase5Validation.PostMultiDepthHash
Phase5Validation.UndoCount
Phase5Validation.RedoCount
```

## Preview CLI

Renders terrain to PNG without opening a window:

```sh
dotnet run --project LunarRay.csproj -- --preview-world --seed 1337 --size 512 --res 512
dotnet run --project LunarRay.csproj -- --preview-biome Plains --seed 1337
dotnet run --project LunarRay.csproj -- --preview-template "Highland Strip" --size 512
dotnet run --project LunarRay.csproj -- --preview-stamp "Alpine Peak" --size 512
```

| Option | Meaning |
|---|---|
| `--seed N` | Generation seed |
| `--size N` | World span in blocks |
| `--res N` | Output image resolution |
| `--world-height N` | Override world height |
| `--sea-level N` | Override sea level |
| `--slice-z N` | Slice at a Z coordinate |
| `--out DIR` | Output directory (default `previews/`) |

These use the same catalogs and providers as the game, so a preview is a faithful
sample of the pipeline.

## What the tests cover

`LunarRay.Tests` is an MSTest project covering:

- Lua runtime: namespaces, dotted names, containers, script folders,
  `GameKeys`/`Tokens` semantics and races.
- Engine runtime: settings parsing, boot config, scene construction, player movement,
  key chord parsing and input priority.
- World: template flags, biome macro generation, streaming lifecycle, journal replay,
  editor commands and multi-depth edits.
- File system: VFS loose-over-zip precedence and mount behaviour.

When changing public behaviour, prefer adding a focused test over expanding a scenario.
Do not weaken existing assertions to accommodate a regression.

## A practical change checklist

1. `dotnet build LunarRay.sln`
2. `dotnet test LunarRay.Tests/LunarRay.Tests.csproj`
3. The phase(s) touching your change.
4. For content: a preview render + a short in-game check.
5. For docs: `cd docs && bun run build`.
