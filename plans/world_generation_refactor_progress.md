# World Generation Refactor Progress (Template -> Biome -> World)

Date: 2026-02-11

## Scope
- Replace direct noise/profile-driven biome height evaluation with hierarchical macro-symbol generation.
- Introduce template loading, biome macro-grid generation, deterministic region cache, and octree sampling from macro symbols.
- Rewrite biome YAML files to support macro-symbol interpretation.
- Update plans/docs to reflect new architecture.

## Progress
- [x] Added expanded generation data models in `core/World/BiomeGenerationDefinitions.cs`.
- [x] Implement template catalog loader (`World/Templates/*.yaml`).
- [x] Implement deterministic biome-region provider (world layer).
- [x] Implement biome macro-grid generation with template scatter + rotate/mirror + symbolic fill.
- [x] Implement deterministic macro-grid cache independent of chunk load order.
- [x] Replace octree terrain height sampling to use macro-symbol -> numeric mapping.
- [x] Remove direct per-(x,z) terrain profile noise evaluation from octree generation.
- [x] Integrate new runtime wiring in world startup/streamer.
- [x] Rewrite biome YAML assets for macro-symbol configuration.
- [x] Update validation/tests for new architecture.
- [x] Update plan/documentation files.

## Gap Closure (Post-Refactor)
- [x] Make template `generator.force_ocean_generation` behavior effective in macro generation.
- [x] Add regression tests for force-ocean template placement semantics.
- [x] Make assets path resolution robust across run contexts (`bin/*`, repo root, package layout).
- [x] Enable biome generation scaffold by default at runtime startup (opt-out via `LUNARRAY_PHASE2_GENERATE_SCAFFOLD=0`).

## Project Audit (2026-02-11)
Completed and verified:
- [x] Phase2 deterministic generation CLI path works (`--phase2-validate`).
- [x] Phase3 meshing/crack validation CLI path works (`--phase3-validate`).
- [x] Runtime startup now finds mounted biome/template assets without relying on current directory shape.

Outstanding implementation gaps:
- [ ] Chunk streaming pipeline still uses placeholder generation payloads (`ChunkGenerationPayload` hash only) rather than real per-chunk terrain data generation.
- [ ] Biome `rules` are loaded but not applied in macro generation or octree generation stages.
- [ ] Template override types beyond terrain shaping (for example `tree_density`) are parsed but not consumed by any runtime systems.
- [ ] Biome transition blending remains intentionally deferred (hard biome boundaries).

## Notes
- Conservative near-surface subdivision remains intentionally unchanged for visual correctness.
- Material top/side/bottom variant handling remains implicit in meshing.
- Runtime/tests validation:
  - `dotnet build LunarRay.sln` passed.
  - `dotnet test LunarRay.Tests/LunarRay.Tests.csproj` passed (`63/63`) after gap-closure changes.
  - `dotnet run --project LunarRay.csproj -- --phase2-validate` passed.
  - `dotnet run --project LunarRay.csproj -- --phase3-validate` passed.
