---
title: Validation
description: The five deterministic CLI scenarios, preview tools, and what they prove.
---

# Validation

LunarRay has two verification layers: **MSTest tests** and **deterministic CLI scenarios**
that exercise the engine headlessly and print a report. The CLI scenarios are the fastest
way to prove a world-pipeline change did not break determinism.

## Running

Prerequisites: .NET 10 SDK, and Lua 5.1 on `PATH` for the `tests/lua/` suites
(CI installs it with `leafo/gh-actions-lua`). Build once in Release, then reuse
`--no-build` — a Debug build followed by a Release test would fail because there
are no Release outputs to reuse:

```sh
dotnet restore LunarRay.sln
dotnet build LunarRay.sln -c Release --no-restore
dotnet test LunarRay.sln -c Release --no-build --no-restore

(for suite in tests/lua/*.lua; do lua "$suite" || exit; done)

dotnet run --project LunarRay.csproj -c Release --no-build -- --phase1-validate
dotnet run --project LunarRay.csproj -c Release --no-build -- --phase2-validate
dotnet run --project LunarRay.csproj -c Release --no-build -- --phase3-validate
dotnet run --project LunarRay.csproj -c Release --no-build -- --phase4-validate
dotnet run --project LunarRay.csproj -c Release --no-build -- --phase5-validate
```

Expected result: the build succeeds, all solution tests pass, every Lua suite
exits 0, and each phase prints `PhaseNValidation.Success=True` with exit code 0.

The Lua suites are plain Lua 5.1 scripts that stub the engine surface and assert the contracts
of the optional inventory/build systems; run them from the repository root. CI runs the same
loop in the `Lua System Tests` job.

Each scenario also runs when its environment variable is `1`
(`LUNARRAY_PHASE1_VALIDATE`, …). Exit codes:

| Phase | Failure exit |
|---|---|
| 1 | 2 |
| 2 | 3 |
| 3 | 4 |
| 4 | 5 |
| 5 | 6 |
| preview CLI failure (`TerrainPreview.Success=False`) | 7 |
| success | 0 |

The preview codes above are set by `TryHandlePreviewCli` in `Program.cs`
(`Environment.ExitCode = 7` on failure, `0` on success).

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

This scenario validates the engine command/hash path. The Lua-facing surface
(`World.Edit.*`, `Net.EditTerrainOp`, the optional module and panel) is covered by
`LunarRay.Editor.Tests`.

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
| `--out DIR` | Output directory (default `previews/` under the working directory) |

Each run writes two PNGs into the output directory — `<prefix>_heightmap.png`
(top-down heightmap) and `<prefix>_slice.png` (vertical cross-section) — where
the prefix is `world_s<seed>`, `biome_<name>_s<seed>`, `template_<name>` or
`stamp_<name>_s<seed>`. The console report prints the full paths as
`TerrainPreview.Heightmap=…` and `TerrainPreview.Slice=…`; on failure it prints
`TerrainPreview.FailureReason=…` and exits **7**.

These use the same catalogs and providers as the game, so a preview is a faithful
sample of the pipeline.

## What the tests cover

The active test projects (the five registered in `LunarRay.sln`) and script suites are:

- `LunarRay.Settings.Tests` — defaults, legacy migration, precedence, user overlays,
  performance profiles, LOD bands, generation quantization and engine.toml values.
- `LunarRay.Meshing.Tests` — octree data/quantization, adaptive meshing, render quality,
  derived-snapshot cache, LOD policy, mixed-LOD seams, render-work scheduling and foliage
  billboard generation.
- `LunarRay.Editor.Tests` — editor bindings/module/UI, server movement/networking,
  animation, input bindings and regression suites (the largest project; just run
  the project rather than quoting a case count).
- `Persistence.Tests` (`LunarRay.Meshing.Tests/Persistence/`) — persistence codec
  and world save/load coverage.
- `QuantizedPersistence.Tests` — quantized persistence identity/codec coverage.
- `tests/lua/*.lua` — Lua-level contract suites (glob the folder; do not hardcode a
  count): inventory/build independence, shared hotbar ownership, window leases and
  suppression, console input, progression, stats and UI dismiss contracts, among others.

When changing public behaviour, prefer adding a focused test to the relevant project over
expanding a scenario. New test projects referenced by `LunarRay.sln` join CI automatically.

## A practical change checklist

1. `dotnet restore LunarRay.sln && dotnet build LunarRay.sln -c Release --no-restore`
2. `dotnet test LunarRay.sln -c Release --no-build --no-restore` (same configuration as the build)
3. The phase(s) touching your change.
4. For content: a preview render + a short in-game check.
5. For docs: `cd docs && bun install && bun run build`.
