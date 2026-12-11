---
title: Contributing
description: Build, test, coding conventions and the checklist for engine changes.
---

# Contributing

LunarRay is GPL-3.0. Source files carry the copyright header; keep it intact.

## Prerequisites

- .NET 10 SDK
- A GPU with OpenGL 3.3+ (Raylib)
- Optional: bun, for the documentation site

## Build and test

```sh
dotnet build LunarRay.sln
dotnet test LunarRay.sln --configuration Release --no-build --no-restore
dotnet run --project LunarRay.csproj
```

Testing the solution runs every active test project. The retired legacy suite is not part of
the solution. CI builds once per platform and reuses that output for tests and release
packaging; see [CI, packaging & rolling releases](/engine/ci).

The post-build target copies the output into `package/`. If you only changed Lua or YAML,
you do not need to rebuild the engine — but content assets are loaded from the same
`package/` tree at startup.

## Code conventions

- Match the surrounding style; the codebase uses explicit types, `static` lambdas and
  file-scoped namespaces.
- Nullable is enabled. Avoid `!` unless the invariant is immediately obvious.
- Keep gameplay-tunable numbers in `EngineSettings` or YAML, not buried in code.
- Keep the main thread sacred: no Lua, scene or GPU mutation from workers.
- Prefer immutable payloads across thread boundaries.
- Log actionable messages with the owning subsystem as the source name.
- Avoid new dependencies unless they replace a meaningful amount of code.

## Adding a Lua binding

1. Implement the C# behaviour.
2. Bind it in the owning class with `lua.RegisterFunction("Namespace.Method", del)`.
3. Use a DTO or `[MoonSharpUserData]` handle rather than exposing internals.
4. Clamp/validate inputs at the boundary.
5. Handle exceptions so a bad script cannot crash the frame.
6. Add it to [the Lua API index](/reference/lua-api) and the relevant page under
   `docs/lua/`.
7. Add a test in the relevant active test project (`LunarRay.Settings.Tests`,
   `LunarRay.Meshing.Tests` or `LunarRay.Editor.Tests`; new test projects in the solution
   join CI automatically).

Prefer additive names. If you must rename, keep the old name as an alias for one release
cycle and document the migration.

## Adding a world edit

1. Add an `IOctreeEditCommand` beside the existing ones.
2. Snapshot the node in `Apply` and return a `RestoreNodeSnapshotCommand` as the inverse.
3. Ensure it works at any path depth (subdivide on the way down).
4. Dispatch content events if the edit changes layers.
5. Mark the chunk dirty and let the streamer budget the remesh.
6. Extend `OctreePhase5Validation` and the editor docs. If the edit is exposed to Lua,
   add a `World.Edit.*` binding and cover it in `LunarRay.Editor.Tests`.

## Determinism

If a change can affect generated terrain or edit results:

- Use the seeded hash helpers, never `System.Random` or time.
- Order any dictionary iteration that feeds generation.
- Run Phase 2 and Phase 5.
- Only update expected hashes when you can explain the diff.

## Assets and content

- A new content type needs: loader model, registry wiring, consumption in the mesher or
  generator, sample content, and docs.
- Keep IDs stable; they are referenced by YAML and scripts.
- Missing textures should warn and fall back, not throw.
- Do not silently change the meaning of an existing field. Add a new one or document a
  deliberate migration.

## Documentation

The site is VitePress (in `docs/`):

```sh
cd docs
bun install
bun run dev       # http://localhost:5173
bun run build
```

Guidelines:

- **User-facing pages** (Guide, World, Lua) are example-first and avoid C#.
- **Engine pages** are for contributors and may assume .NET knowledge.
- Keep one source of truth: link to the reference instead of copying a signature table.
- Every code block should be runnable or clearly partial (`-- ...`).
- Document current limits honestly; do not promise unimplemented behaviour.

## Pull request checklist

- [ ] Builds cleanly (no new warnings).
- [ ] Tests pass; new behaviour has a focused test.
- [ ] Phase validation passes for touched subsystems.
- [ ] Lua API docs updated if bindings changed.
- [ ] Content docs updated if YAML schema changed.
- [ ] No unrelated formatting churn.
- [ ] Determinism preserved or the change explained.

## Known areas that need work

- Biome `rules` authoring coverage and template override consumption.
- More render batching / atlas capacity beyond 256 tiles.
- Multiplayer: server Lua controls, authoritative action requests, terrain/entity snapshots, `Net.Expose`, and player transform/avatar sync are available. Custom rigged player models and broader multiplayer authoring-tool support remain follow-ups. See the networking reference for current bounds.
