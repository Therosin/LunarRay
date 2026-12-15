# Octree Quantization

`OctreeQuantizer` derives an independent, lower-detail octree from an existing adaptive
octree. It is the foundational data operation for renderer LOD; `LodManager` +
`QuantizedSurfaceCache` + `TerrainRenderWork` consume it on the render path, while
collision, editing, simulation, persistence and replication continue to use the
authoritative tree.

- Code: `core/World/OctreeQuantizer.cs`, `core/World/OctreeQuantizationTypes.cs`
- Tests: `LunarRay.Meshing.Tests/OctreeQuantizationTests.cs`
- Benchmark: `tools/QuantBench` (`--grid`, `--depth`, `--levels`, `--spacing`)

This is the deep spec for the quantizer itself and the single owner of QuantBench
measurements; [Engine settings](/engine-settings) links here instead of repeating them.
For the octree data model and merge invariants see [Octree world](/engine/octree);
for how derived snapshots are meshed, seamed and published see
[Meshing & rendering](/engine/rendering). (This page keeps its URL; it is a candidate
to move under `/engine/` in a future docs reorganisation.)

## Contract

- **Octree-domain operation.** It does not depend on the renderer, mesher, camera, view
  distance, frustum, terrain generation, streaming policy or GPU resources.
- **Read-only.** It never mutates the source tree. It must be given a coherent read
  snapshot (the same contract the mesher uses) and it is safe to run on a worker.
- **Independent output.** The result is a fresh tree of the existing `EditableOctreeNode`
  type, so existing consumers understand it unchanged. Render integration builds it with
  `SurfaceOctree.Adopt(result.Root, region, content)` (the derived tree is owned by the
  cache) followed by `AdaptiveSurfaceMesher.Build(...)`. The cache's input export clones
  leaves, so the quantizer never aliases a snapshot other workers may be reading.
- **Never authoritative.** A quantized snapshot must not replace data used for collision,
  editing, simulation, persistence or replication.
- **Not the generator setting.** This is unrelated to `terrain_quantization_level` (default
  `0.5`, `0` = full-resolution opt-in), which snaps/simplifies generated world geometry
  before collapse. Quantization here approximates geometry that already exists.

## Levels

- **Level 0 is exact.** It rebuilds a structurally faithful copy of the leaf structure and
  each leaf's payload, deformation and face materials. Internal-node payload is not copied;
  in practice it is never persisted (`OctreeBinaryCodec` stops at children for internal
  nodes), so this does not affect any stored or replicated data.
- **Supported range.** `OctreeQuantizer.MinSupportedLevel` and `MaxSupportedLevel` own the
  accepted level range (0..16). Settings and `RenderQuality` clamp to these values rather
  than carrying an independent maximum.
- **Level L ≥ 1** allows

  ```
  tolerance = bounds.Size * BaseErrorFraction * 2^(L - 1)
  per-candidate cap = RelativeErrorCap * candidateLeafSize
  accepted error  <= min(tolerance, cap)
  ```

  The budget is an **absolute world-space error**, not a maximum depth. A planar region
  collapses at any size; a curved region collapses only where its warp fits the budget, so
  the output leaf size adapts per region. Because the tolerance is derived from
  `bounds.Size`, levels are only comparable between trees of equal size.
- **Leaf count is monotone.** The fit does not depend on the level; the level only loosens
  the acceptance test, so a node accepted at level L stays accepted at L+1 and the output
  leaf count is non-increasing. Individual nodes may switch to a different axis/fit at a
  higher level, so the *geometry* is not guaranteed to be monotone even though the count is.

Default policy (`OctreeQuantizationOptions`):

| Option | Default | Meaning |
|---|---|---|
| `BaseErrorFraction` | `1/256` | Level-1 tolerance as a fraction of `bounds.Size` |
| `RelativeErrorCap` | `0.1` | Extra per-candidate cap as a fraction of leaf size |
| `MaterialDominanceThreshold` | `0.6` | Minimum exposed-surface share for a representative material at level ≥ 2 |
| `LateralResolution` | `4` | Envelope cells per lateral axis (must be even) |

## Algorithm

Two passes keep work bounded and avoid the prohibited patterns (dense voxel expansion,
rolling the mesh back into an octree, deep-cloning before simplifying, rescanning
descendants per ancestor):

1. **Bottom-up summaries.** Every node produces a compact summary from its original
   descendants. Summaries live only for the current recursion path.
2. **Per-node plan.** The node's summary is used to decide one candidate representation.
   Accepted plans are stored per node (small: kind, axis, eight surface values, full
   material, error).
3. **Top-down emit.** The output tree is built from the root. A node with an accepted plan
   becomes one leaf and its descendants are never materialised; otherwise children are
   rebuilt recursively.

### Summary contents

- occupancy flags (`AllEmpty`, `HasSolid`, `HasFluid`, `AllFullCubeSolid`),
- source node/leaf counts,
- per-axis **envelope**: for each lateral cell the minimum/maximum solid extent along the
  axis (conservative) plus exact values at lateral vertices (used for fitting) and a
  connectivity flag,
- a material tally keyed by the **full** `(layered payload, per-face overrides)` tuple,
  weighted by exposed surface area (the adjacency probe runs against the source tree).

The envelope is geometry-derived, not leaf-state-derived: a solid leaf with a warped top
contributes its actual solid extent, never "the whole cell". Along-axis connectivity is
evaluated per lateral sub-cell, so a tunnel (solid/empty/solid) is marked multi-interval
and can never be filled by a slab.

### Candidate family (v1)

- **All empty** → empty leaf.
- **All full-cube solid** (every descendant solid, undeformed, non-fluid) → nominal cube,
  which equals the union exactly.
- **Axis heightfield (X, Y or Z)** → one solid leaf whose solid is bounded along the chosen
  axis by two bilinear surfaces over the other two axes. This is the family that already
  models terrain tops, cave floors/ceilings, cliffs and vertical walls. It is fit by a
  closed-form 4×4 least-squares over the lateral vertex samples, then clamped and
  validated.
- Otherwise **retain subdivision**.

Validation is conservative at the envelope's lateral resolution:

- for every lateral cell, the fitted lower/upper surfaces are checked at every solid cell
  **corner** against that vertex's source minimum/maximum, and against the cell's min/max
  extrema. A residual at any corner counts, so material lost at one corner while another
  corner still matches the cell extremum is rejected;
- the thickness used to fill an empty cell is charged as error;
- the candidate must be non-folded and keep a single interval in every solid cell;
- the candidate must satisfy the mesher's own invariants (vertical cells: uncrossed
  heightfields; general prisms: star-shaped around their centre).

This is a conservative envelope bound, not a two-sided mesh Hausdorff: a feature finer than
a lateral sub-cell can still be missed (see limitations). If a candidate fails any check the
branch keeps its subdivision.

## Materials

- **Level 1** requires an identical full material across the branch, preserving layered
  payloads and per-face material boundaries.
- **Level ≥ 2** may choose the dominant complete material tuple by exposed surface
  contribution (volume is used only when nothing is exposed), subject to
  `MaterialDominanceThreshold`. A whole payload/face tuple is selected; fields are never
  combined into a material that no source leaf had.
- **Fluids are retained.** Fluid leaves are never collapsed in v1: a fluid top height is a
  function of leaf size, so payload equality alone is not enough. `SubmergedFluidId` and
  non-zero `FluidLevel` leaves are treated as fluid-involved and retained.

## Boundary information

Quantization is within-tree only; it never edits neighbours and does not stitch seams.
For future LOD transitions, `QuantizedOctree.Boundary` reports per face: leaf count,
whether solid leaves touch the face, maximum leaf size and maximum measured error. The
advisory information is intentionally not just an aggregate: `EnumerateBoundaryLeaves(face)`
walks the emitted snapshot and returns each boundary leaf with its nominal cell origin and
size. That includes empty leaves; filter by `LeafState` for solid geometry, and re-derive a
deformed leaf's actual surface from the leaf (the reported `Min`/`Size` is its cell, not its
warped surface).

## Errors and statistics

`OctreeQuantizationStats` reports elapsed time, allocated bytes, tolerance, source/result
node and leaf counts, leaf-size distributions, bounded-work counters, candidate acceptance,
per-reason rejection counts, and the maximum/mean error **of emitted leaves** (candidates
that an ancestor later replaced are excluded). Error is measured against the original
source envelope, never against a previously simplified intermediate. It is a conservative
envelope bound — per-vertex residuals, cell-extrema residuals and empty-cell fill are all
included — not a two-sided mesh Hausdorff. `Tolerance` is 0 at level 0. `CandidatesAccepted`
counts nodes with an accepted plan, including descendants an ancestor later replaced; use
`ResultLeaves` for the emitted count.

Rejection reasons: `FluidPresent`, `PayloadNotUniform`, `MaterialDominanceTooLow`,
`MultiInterval`, `LateralPartial`, `ToleranceExceeded`, `RelativeCapExceeded`,
`InvalidGeometry`, `FitSingular`, `NoSolidCells`.

### Geometry-derived rejection rules

- **`MultiInterval`**: the solid along the chosen axis is not a single interval in some
  cell (a tunnel, two stacked cavities), detected by comparing the lower/upper along-axis
  halves.
- **`LateralPartial`**: some of a cell's 2×2 lateral sub-cells have no solid at all. A
  single full-footprint leaf would fill that absent region, so subdivision is retained.
  This targets openings, cliff edges and narrow shafts; a **single-valued slope is not
  partial** — every lateral column has solid from the node bottom to its surface, so all
  lateral sub-cells are populated and the slope still coarsens. X/Z attempts on a
  Y-heightfield legitimately report `LateralPartial` because those axes cannot represent a
  Y-surface; the valid Y axis still collapses.

## Measured results

`dotnet run --project tools/QuantBench -c Release -- --grid 4 --spacing 16 --levels 4`

The harness generates real terrain chunks with the engine generator (16 m chunks, seed
1337, a 4×4 grid spaced 256 m), adds synthetic slope/hill/tunnel/edited cases, quantizes,
and meshes both source and result with the existing mesher. A representative run (machine
dependent):

| level | leaves% | tris% | quant ms | alloc MB | mesh ms | combined ms | mean emitted err | devMean* | topoChange* | withinTol* |
|---|---|---|---|---|---|---|---|---|---|---|
| 1 | 74.8% | 101.0% | 8.5 | 3.75 | 43.7 | 52.2 | 0.0289 | 0.000 | 0.1% | 99.6% |
| 2 | 46.5% | 97.9% | 7.0 | 3.72 | 36.9 | 43.8 | 0.0998 | 0.003 | 0.7% | 99.2% |
| 3 | 41.9% | 92.9% | 6.2 | 3.71 | 32.9 | 39.1 | 0.1687 | 0.009 | 2.3% | 97.7% |
| 4 | 39.2% | 85.5% | 6.6 | 3.70 | 29.7 | 36.3 | 0.2880 | 0.017 | 4.4% | 95.6% |

`mean emitted err` is the quantizer's conservative fit error against the original envelope
(tolerance 0.0625 / 0.125 / 0.25 / 0.5). The starred columns come from an independent
column sampler:

- **`topoChange`** is the fraction of sampled columns whose **number of solid/empty
  transitions changed**. This is a topology change (an opening or thin layer appeared or
  disappeared), reported separately and **never counted as a successful approximation**.
- **`devMean`** is the mean surface deviation on columns whose transition count was
  **preserved**; mismatched columns are excluded from the distance calculation, not
  treated as zero error.
- **`withinTol`** is the fraction of all columns that preserved topology **and** stayed
  within the level tolerance — the successful-approximation rate.

A per-vertex soundness fix (checking the fit at every solid cell corner against that vertex's
source extent, not only the cell minimum/maximum) removed the previous single-column
Wetlands outlier: the largest `devMax` in this run is 0.625, and the `topoChange` rate is
roughly halved at levels 3–4. The cost is modestly less aggressive coarsening (level 4 is
39.2% leaves instead of 34.7%), which is the correct trade. The sampler is exact for
cell-aligned heightfields and conservative (AABB) for general warps; the synthetic
fully-refined slope is excluded because its source geometry crosses cell boundaries, which
cell-descent sampling cannot resolve.

Per-biome level-4 snapshot (leaves% / tris% / withinTol): Plains 20.9 / 67.2 / 93.5;
Wetlands 35.4 / 74.4 / 98.5; Highlands 35.2 / 73.9 / 91.2; Mountains 56.3 / 85.7 / 99.0;
Canyonlands 66.5 / 95.9 / 96.0; Volcanic 65.0 / 96.5 / 97.0; Foothills 69.6 / 99.4 / 100.0.
Flat biomes coarsen most; cave/cliff-heavy biomes retain more detail (and report more
topology changes).

The envelope memory is transient (path-bounded); the persistent per-node plans are
roughly 50 bytes plus the plan dictionary entry. A behaviour-preserving performance pass
(cached leaf corners/top-bottom patches, single-entry tallies, stack-allocated validation
buffers) reduced quantize time by roughly 20–25% and allocations by roughly 11% with
identical leaves, plans and errors.

## Validation coverage

The test suite (`LunarRay.Meshing.Tests`) covers: level-0 exactness and source immutability,
determinism (sequential and concurrent), empty/homogeneous collapse, a planar slope
collapsing to one leaf with its height preserved, monotone leaf reduction on a curved
heightfield, a **steep single-valued heightfield that must still coarsen** (guarding the
`LateralPartial` rule against over-conservatism), a tunnel that must not be filled,
X/Z vertical walls and a Y cave ceiling mapping correctly, fluid retention, material
preservation at level 1 and dominant selection at level 2, meshing a quantized snapshot,
bounded work (no descendant rescans), boundary enumeration, and level-0 mesh equality.
See `LunarRay.Meshing.Tests/OctreeQuantizationTests.cs` for the current test list.

## Known limitations (v1)

- Candidate geometry is axis-heightfield only. Boulders, multi-axis warps and edited
  general warped leaves are treated conservatively and retain subdivision; they are not
  approximated by an unsafe cube.
- Multi-valued branches (tunnels, two stacked cavities, a wall with an opening) retain
  subdivision rather than being filled or erased.
- Laterally partial cells (some lateral sub-cells empty) retain subdivision. This is
  deliberately conservative for openings/cliff edges/narrow shafts; it is not a slope
  rejection, but it can reduce coarsening at highly fragmented edges.
- Fluids are retained, not coarsened.
- Level ≥ 2 collapses per-face material detail to the dominant complete material tuple.
- Topology changes are the main residual quality risk at aggressive levels and in
  cave-heavy biomes. They are measured and reported (`topoChange`) as failures, not
  silently counted as success.
- Independent chunks quantized at different levels can differ at their shared boundary;
  the quantizer's `Boundary` report is advisory only — shared-boundary continuity is
  handled downstream by the mesher's seam machinery, not by stitching in the quantizer
  (see [Seam continuity](/engine/rendering#seam-continuity)).
- Quantizing an already-quantized tree compounds error; always quantize from the original.
- Error is a conservative, original-geometry measurement; it is not a two-sided Hausdorff
  certificate. Along-axis extrema plus the per-lateral-cell multi-interval/partial flags are
  conservative at the envelope resolution; a feature finer than a lateral sub-cell can still
  be missed. That residual risk is exactly why `topoChange` is measured separately; raise
  `LateralResolution` if a finer guarantee is required.
