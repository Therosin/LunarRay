# LunarRay Engine: Adaptive Octree and Material System Specification

IMPORTANT:

Before reading this, understand the following:

    The octree must never dictate the implementation of the meshing
    or rendering systems, and neither the mesher nor the renderer
    must dictate the authoritative octree representation.

    The octree is the source of truth for world geometry, occupancy
    and content.

    The mesher is a consumer of that truth and the producer of a
    derived geometric representation.

    The renderer is a consumer of that derived representation,
    responsible for its efficient visual presentation.

    Each system may exploit information provided by another system,
    but its implementation limitations must not impose unnecessary
    constraints on the others.

    Octree subdivision does not inherently require mesh subdivision.

    Mesh subdivision does not inherently require octree subdivision.

    Rendering LOD does not require changes to authoritative world data.

---

**Status marking (added during documentation audit).** This document is the
design specification. Where a section describes behaviour that the engine does
not yet implement, it is labelled **Aspirational — not implemented**; behaviour
verified against the current source is labelled **Implemented**. Aspirational
material is kept deliberately: it records intent, not current behaviour. Do not
read an unlabelled normative "must/should" below as a claim about the shipped
engine — check its label.

Implemented here, in brief: adaptive octree with deformation; subdivision and
uniform/deformation-compatible collapse (but **not** mixed-occupancy collapse);
layered Block/Resource/Cover/Effect content; material channels
(Albedo/Emissive/Normal/Specular) with per-channel atlases; the derived
render-quality/LOD pipeline (§1, "Implemented render-quality pipeline");
generation-time terrain quantization; demand-as-union-of-interests streaming;
scripted movement authority (§4). Model/animation/clothing systems are
specified separately (see §2 note and `/engine/animation-clothing`).

## 1. Adaptive Octree

### Purpose

The octree is the authoritative spatial representation of the world.

It describes world occupancy, geometry and content at an adaptive
resolution, allowing large homogeneous regions to be represented
efficiently while retaining fine detail wherever it is required.

It is not a rendering mesh, heightmap, uniform voxel grid or
distance-based LOD structure.

It provides the authoritative data consumed by:

- Terrain generation
- World editing and construction
- Surface extraction and meshing
- Collision detection and raycasting
- World simulation
- Persistence and network replication
- Entity and prefab construction where applicable


### Spatial representation

Every octree node represents a cubic spatial region.

A node may be:

- An empty leaf.
- An occupied leaf containing geometry and layered content.
- An internal node containing eight child octants.

Subdivision is hierarchical, with each child representing half
the parent's dimensions along each axis.

The intended invariant is:

    Represent every region using the largest valid octree cells
    that faithfully describe its geometry and content.

A large uniform stone region should occupy large cells.

A small feature within that region should require subdivision
only around the feature, while the surrounding homogeneous
regions remain coarse.

Fine detail must not unnecessarily propagate throughout a chunk
or the surrounding world.


### Deformable geometry

Occupied leaves are not restricted to axis-aligned, undeformed cubes.

Their geometry can be described through:

- Face offsets.
- Individual corner displacements.
- Combinations of face and corner deformation.

This allows the octree to represent:

- Flat surfaces.
- Sloped surfaces.
- Angled walls.
- Faceted terrain.
- Irregular geological formations.
- Player-created and edited geometry.

A large planar slope should be representable by large deformed
cells wherever its geometry permits.

The existence of a displaced corner does not inherently require
every surrounding cell or face to remain at maximum resolution.


### Subdivision and collapse

Subdivision and collapse are complementary spatial operations.

Subdivision must preserve the represented world geometry and
content when introducing additional resolution.

Corner displacements and face offsets must be correctly transformed
between parent and child coordinate systems.

Collapse must determine whether the geometry and content represented
by a subtree can be faithfully represented by its parent.

Uniform undeformed children are the simplest collapsible case,
but not the only valid case.

Compatible deformed geometry should also be collapsible.

**Implemented:** deformation-compatible collapse. `TryMergeUniformChildren`
(`EditableOctreeWorld.cs:274-389`) collapses eight leaf children only when they
share `LeafState` and layered payload **and** their deformation matches the
parent-space trilinear field within `0.001` (0.1% of child size); the parent's
face offsets/corner displacements are reconstructed from the children.

**Aspirational — not implemented:** mixed-occupancy collapse. Where the
existing deformation model can faithfully represent a boundary between
occupied and empty space, mixed occupancy should not automatically
disqualify a candidate from collapse. Today `TryMergeUniformChildren` rejects
any subtree whose children differ in `LeafState` or payload, so a
solid+empty (or solid+differently-layered) subtree never collapses to one
leaf, however faithfully a deformed parent could represent it. The following
requirements are therefore the target for that future case, not current
behaviour:

The resulting parent must preserve:

- Represented solid and empty space.
- External surface geometry.
- Layered content.
- Material boundaries.
- Fluid boundaries.
- Collision and raycasting semantics.

A failed collapse must leave the original subtree unchanged.

Subdivision and subsequent lossless collapse should recover
the original representation wherever no incompatible edits
have occurred.


### Localised content and subdivision

The spatial extent of a feature determines the resolution required
to represent it.

For example:

    A large stone region contains a small copper deposit.

    The copper-bearing region is represented by appropriately
    sized cells containing:

        Block: stone
        Resource: copper

    The surrounding stone is represented by the largest valid
    homogeneous cells containing:

        Block: stone
        Resource: none

The copper deposit must not disappear, expand or change location
as a consequence of the chosen representation.

The presence of a resource must not prevent unrelated surrounding
regions from collapsing.

Resource evaluation must only consider the represented occupied
body to which the resource can actually belong.

Resources sampled in air, cave voids or incompatible materials
must not veto a valid coarse representation.

The same localised subdivision principle applies to:

- Caves and cavities.
- Material transitions.
- Covers and effects.
- Fluids.
- Geometric deformation.
- Player edits.
- Generated structures.


### Terrain generation and quantisation

Terrain generation determines the intended world geometry and content.

Octree construction determines how that world is represented.

These are distinct responsibilities.

The generator should produce coarse cells directly wherever their
geometry and content can be established without unnecessary
fine-resolution evaluation.

Subdivision is required only where a coarse representation is
insufficient.

Terrain quantisation is a separate, configurable generation
capability that intentionally reduces geometric complexity.

It may approximate generated terrain using larger planar facets
before octree construction and collapse.

Its purpose is to provide a controllable balance between:

- Terrain fidelity.
- Geometric complexity.
- Octree memory consumption.
- Mesh complexity.
- Generation and streaming cost.

The current implementation exposes this as
`[generation] terrain_quantization_level` (world units). It defaults to
`0.5` (half-block vertical snapping); `0.0` is the explicit full-resolution
opt-in. It changes the authoritative generated shape and therefore collision
and editing. It is distinct from render-time octree quantisation
(`OctreeQuantizer`/`LodManager`), which derives non-authoritative render
snapshots and never changes world data.

Quantisation must not silently replace or compensate for defective
octree subdivision or collapse logic.

Future adaptive quantisation may vary approximation according to
actual geometric complexity, biome characteristics and local
feature preservation. The current generation knob is global, not
per-biome or error-driven.

Authoritative geometry alignment and micro-snapping are separate
mechanisms intended to eliminate insignificant geometric
differences and facilitate precise player editing.


### Relationship to meshing and rendering

The octree describes the world.

The mesher extracts its exposed surfaces.

The renderer displays those surfaces.

These are separate responsibilities.

A coarse cell does not require its exposed faces to be tessellated
to the resolution of the smallest neighbouring cell.

Surface extraction should produce the largest valid exposed
geometric regions, introducing additional triangles only where
required by geometry, boundaries or appearance.

Internal solid-to-solid surfaces should not be rendered.

Rendering LOD is a derived visual representation.

Camera position, view distance and rendering LOD must not alter
authoritative octree geometry, content or simulation state.

Distant visual terrain may exist independently of authoritative
chunk residency. **Aspirational — not implemented:** today distant visual
terrain does not yet exist independently of authoritative residency; render
LOD derives snapshots only from resident chunks (see the implemented
pipeline below).

### Implemented render-quality pipeline

The current engine implements render LOD as a derived representation:

```text
authoritative chunk snapshot
    → RenderQuality (LodManager)
    → OctreeQuantizer (level > 0; Q0 bypasses)
    → QuantizedSurfaceCache
    → AdaptiveSurfaceMesher.Build
    → GPU upload
    → atomic publication
```

- `LodManager` selects `[rendering.lod]` bands by distance to chunk
  bounds, applies per-chunk hysteresis, and composes the performance
  profile exactly once. LOD is disabled by default; **F8** enables it.
- `RenderQuality(QuantizationLevel, TessellationScale)` is immutable
  and captured per mesh job. There is no global tessellation state.
- `OctreeQuantizer` owns levels 0..16. Level 0 is exact; higher levels
  are absolute error budgets. Derived snapshots are never authoritative
  and never feed collision, editing, simulation, persistence or
  replication.
- `QuantizedSurfaceCache` caches derived snapshots by
  `(chunk, source revision, level)`, bounded and revision-pruned.
- `TerrainRenderWork` captures requested quality, source revision and
  the **published** seam quality of face/edge neighbours. Stale results
  are rejected; old geometry remains published until the replacement
  uploads.
- Neighbour seams use each side's actual representation and tessellated
  boundary points. Same-level/different-tessellation, different-level
  and raw↔quantized boundaries converge on the same T-junction set.
- Departed chunk graphics are retained for a bounded window so a shared
  wall is not exposed before adjacent replacements publish.
- Foliage billboards are derived from exposed top-surface regions,
  built on a worker per chunk, uploaded with the terrain publication,
  and drawn with the foliage shader under `[rendering.foliage]` gating.
- Requested quality, published quality and seam compatibility are
  distinct; a requested neighbour change alone does not rebuild
  dependants, avoiding cyclic invalidation.

Deliberately not implemented in this pipeline: FPS-driven adaptive
quality, hierarchical/occlusion culling, extended horizon terrain,
transition meshes/skirts, or changes to authoritative generation and
residency. `[performance] adaptive` is parsed but unused.


## 2. Layered Material System

### Purpose

The material system describes the content and visual properties
of occupied world cells, entities, prefabs and other renderable
objects.

Material capabilities are independent of the renderer's particular
implementation.

The renderer consumes resolved materials rather than defining
the rules governing their composition.


### Layered cell content

An occupied octree cell can contain several independent content
layers.

BLOCK

    The primary material forming the body of the cell.

    Examples:
        stone
        dirt
        wood
        metal

RESOURCE

    A resource contained within the primary block material.

    Examples:
        copper
        iron
        coal
        crystals

    A resource is not necessarily an independent block.
    Copper-bearing stone remains stone with a copper resource
    layer.

COVER

    A surface treatment or covering applied to the block.

    Examples:
        grass
        snow
        moss
        sand

EFFECT

    An additional material condition, treatment or visual overlay.

    Examples:
        cracks
        damage
        scorching
        contamination

These layers retain their independent identities and gameplay
semantics.

Rendering composition does not replace or discard the underlying
layered content.


### Material resolution

Materials are resolved from the applicable content layers and
face information.

An example existing composite material key:

    layer:b=stone;r=copper;c=;e=crack;f=top

Where:

    b = block identifier
    r = resource identifier
    c = cover identifier
    e = effect identifier
    f = face or face category

Materials support face-dependent textures, including top,
bottom and side textures.

The material system determines:

- Applicable textures and texture channels.
- Layer ordering and composition.
- Surface coverage and transparency.
- Face-specific appearance.
- Material blending behaviour.
- Emissive and lighting properties.

Content is defined through the engine's existing content
definitions and registries.


### Texture channels

A material may provide multiple corresponding texture maps.

ALBEDO / DIFFUSE

    The primary colour and appearance of the material.

EMISSIVE (EM)

    Defines the colour and distribution of self-illumination.

    Emissive regions remain illuminated independently of ordinary
    incident lighting.

    Emissive materials do not inherently create dynamic world
    light sources. Actual light emission into the environment
    is a separate lighting capability.

NORMAL (NRM)

    Defines per-pixel surface orientation for lighting calculations,
    allowing geometric detail to be represented visually without
    additional mesh geometry.

    Normal mapping must respect the actual orientation and UV
    mapping of the rendered surface, including deformed octree
    faces.

SPECULAR (SPC)

    Defines the spatial distribution and strength of specular
    reflections, and potentially reflection colour where supported
    by the existing lighting model.

All supplementary channels are optional.

Missing channels must preserve appropriate default behaviour:

    No emissive map:
        No additional texture-driven emission.

    No normal map:
        Use the existing geometric or interpolated surface normal.

    No specular map:
        Use the existing material's default specular behaviour.

Supporting these channels does not require replacing the engine's
material system with an unrelated PBR workflow.

**Implemented:** `MaterialTextureChannel` (`Albedo`, `Emissive`, `Normal`,
`Specular`) with `_EM`/`_NRM`/`_SPC` companion suffixes
(`MaterialChannels.cs:12-53`), a shared `MaterialChannelCache` for authored
materials (`MaterialChannels.cs:56-93`), per-channel runtime atlas pages
(`TerrainTextureAtlas`), channel-aware layered composition
(`LayeredTextureCompositor`), and normal/specular/emissive shader uniforms
with none/atlas/standalone modes (`TerrainLightingShader.cs:142-153`). Missing
companions fall back as described above. See
`/engine/rendering` § "Material channels".


### Authored textures and atlas sets

The engine must support externally authored textures and
pre-authored texture atlases.

Example existing atlas asset sets (verified in `package/Assets/Textures/Atlas/`):

    DirtySpaceRedux/t000.png
    DirtySpaceRedux/t000_NRM.png

    LunarRay/*_EM.png        (e.g. automation_EM.png, indicator-lamps_EM.png)
    LunarRay/*_NRM.png       (e.g. alpine_NRM.png, automation_NRM.png)

    SM0201/t000_SPC.png      (also t001_SPC.png, t002_SPC.png)

Not every set ships every channel; all supplementary channels are optional.
There is no `*.webp` atlas set in the shipped assets — the companion
convention is suffix-plus-same-extension (`_EM`/`_NRM`/`_SPC` before the
extension), per `MaterialChannelPaths`.

These textures share an authored spatial layout.

A given atlas UV region refers to the corresponding region in
each available companion texture map.

The material system must preserve:

- Existing authored atlas layouts.
- Existing content atlas references.
- Existing UV and tile selection semantics.
- Corresponding companion texture channels.
- Existing asset loading capabilities.

Authored atlases must not require repacking into a generated
terrain atlas.

Individual standalone textures and companion texture sets must
also remain supported.


### Runtime-generated textures and atlases

**Implemented** (albedo and available companion channels): the runtime
compositor builds each layered tile at `TerrainTextureAtlas.TileSize`
(64×64 by default) and the atlas packs it with per-channel companion pages.
The normative requirements below describe the semantics that composition
follows; treat any mechanism not exercised by the compositor/shader as
aspirational.

The engine additionally supports runtime composition of layered
materials.

For example:

    Stone base texture
      + Copper resource overlay
      + Moss cover overlay
      + Crack effect overlay

These layers are composited according to their coverage,
transparency and material rules.

Resolved composite textures may be cached and packed into
runtime-generated atlases for efficient rendering.

Additional texture channels should follow the same material
coverage semantics.

For example, an opaque cover should mask the emissive,
normal and specular properties of the underlying material
where appropriate.

Normal maps must be combined using valid normal-map composition,
rather than blindly treating normal vectors as ordinary colours.

Runtime atlas management should support:

- Cached material combinations.
- Corresponding optional texture channels.
- Correct UV allocation.
- Texture repetition across large surfaces.
- Mipmapping and appropriate filtering.
- Padding or equivalent protection against texture bleeding.
- Scalable capacity.
- Appropriate fallback handling.

The internal GPU storage and batching strategy is an
implementation decision, not a restriction on supported
content formats.


### Material blending

The engine supports distinct material blending mechanisms.

SURFACE FEATHERING

    Localised blending across compatible surface material
    boundaries, controlled by material definitions.

BIOME BLENDING

    Broader organic transitions between biome appearances,
    driven by biome weights.

These blending systems must preserve intentionally sharp
boundaries.

Examples include resource deposits, constructed walls,
cliffs and materials explicitly configured not to blend.

Appearance variation must not inherently require additional
authoritative octree subdivision where the content and
geometry can otherwise be represented correctly.


### Shared material capabilities

Terrain, constructed geometry, entities and prefabs should
consume a common material subsystem wherever applicable.

Different renderable types may require different:

- Mesh producers.
- Shader variants.
- Render passes.
- Batching strategies.
- Animation and instancing mechanisms.
- LOD representations.

They should not require independent, incompatible material
architectures.

The material subsystem owns material definitions, resolution,
layered composition and texture-source semantics.

The rendering backend owns GPU resource management, texture
bindings, shader execution, batching and drawing.

**Status:** terrain materials fully consume this model (layered registry →
compositor → per-channel atlas → lighting shader). Entity/prefab models,
animation banks and clothing/equipment are implemented as separate systems
that reference the same material/channel conventions where applicable —
`AnimationLuaBindings` (`core/Animation/AnimationLuaBindings.cs:507`) and
`EntityEquipmentComponent`
(`core/Animation/EntityEquipmentComponent.cs:60`) — and are specified in
`/engine/animation-clothing`. Unifying every renderable type behind one
material subsystem (§2, "should consume a common material subsystem wherever
applicable") is the direction of travel, not a completed refactor.


## 3. Fundamental Architectural Principles

The octree represents the world.
The material system describes its content and appearance.
The mesher extracts renderable geometry.
The renderer presents that geometry.
The streaming system delivers relevant world and render data.

Each subsystem has a distinct responsibility.

Authoritative world detail is determined by actual content and
geometric requirements.

Rendered detail is determined by visual requirements.

Neither should be unnecessarily constrained by the implementation
limitations of another subsystem.

Preserve established engine capabilities and intended semantics.

Replace incorrect or inefficient implementation decisions
where necessary.

### Demand composition: union of interests

Streaming demand is the union of independent consumer interests — never the
bounding volume around those interests:

```
demanded = surfaceDemand
        || playerLocalDemand
        || anchorDemand
        || multiplayerInterest
        || npcDemand
        || machineryDemand
        || luaChunkLoaderDemand;
```

Each consumer independently declares the exact set of chunks it needs:
surface coverage states the column's actual terrain extent; player-local
residency states the band around the player's altitude (collision, caves,
overhangs); anchors, multiplayer interest regions, NPCs, machinery and
Lua-controlled chunk loaders each state their own. Overlapping declarations
are deduplicated by the shared demand set; they are never merged into a single
contiguous region.

Consequences that must hold across every consumer:

- Never collapse two spatial regions into one `min..max` span. A player flying
  above a mountain must not demand every chunk between their altitude and the
  terrain surface below — that is a bounding box, not a union.
- Never infer one consumer's needs from another consumer's extent. Widening one
  consumer's radius must multiply only that consumer's contribution; it must not
  silently inflate the others.
- Surface coverage and player-local coverage are OR‑ed, not merged: surface
  demand follows the terrain extent across the full streaming radius;
  player-local demand is a separate band around the player.
- Cost is proportional to the size of the union of what is actually required.

Union of interests, not bounding boxes around interests.

## 4. Scripted Movement and Authority

C# provides simulation infrastructure: collision sweeps, fluid sensors,
networking and authoritative execution.

Lua defines gameplay movement. `[controls] player_script` names a controller
that owns acceleration, friction, air-strafe, hop momentum, swimming and flight.

The server executes the **same controller implementation** as the client against
its own player node; it does not substitute a native movement model. Each
connected player gets an isolated controller namespace, and the server loads the
controller from its own trusted `Scripts` VFS, never from a connecting client.

Movement simulation runs at a fixed rate (`[runtime] movement_tick_hz`, carried
to clients in the join response). Client prediction and server authority use the
same step dt; rendering and camera presentation remain frame-driven and
interpolated separately. Clients may submit input frames but never the
authoritative simulation dt.

The authoritative clock is independent of packet arrival. Every fixed movement
step runs the controller — gravity, momentum, collision, fluids and controller
timers continue even when no fresh command is available. A step consumes at most
one queued command; if none is queued it continues the last held input while
input is fresh, or neutral input once it is stale. Each step carries a monotonic
server step id, so state published after inputless steps is still adopted by
clients whose last acknowledged input sequence has not changed.

The world tick accumulates elapsed time and drains it in fixed movement steps
(bounded per tick to avoid catch-up spirals); the two rates are independent, so
a 30 Hz world tick normally performs two 60 Hz movement steps.

Movement inputs are sequence-numbered. Inputs carry held state (`jump_down`,
axes, modifiers) and edge state (`jump_pressed`, `fly_toggle_pressed`), which
survive until a simulation step consumes them. The input queue is bounded; a
burst is consumed at the fixed step rate and excess commands beyond the bound
are dropped oldest-first. Privileged modes are gated by server authority
(`[controls] allow_client_flight`), not by client-side flags.

Reconciliation is sequence-numbered. The server publishes position, velocity,
movement flags, controller-defined collider height and eye height, and the last
processed input sequence. The client restores that engine state plus the
controller's internal snapshot, then replays every unacknowledged input through
the controller. The published dimensions are applied verbatim rather than
inferred from standing/crouching, because custom controllers may use arbitrary
values. Controllers expose
`on_capture_state` / `on_restore_state` for this replay. If a controller does not
implement them, the client snaps to authority without replaying and logs the
limitation rather than silently pretending to reconcile. Visual smoothing is a
separate presentation offset and never feeds back into simulation.

If the controller script cannot be loaded on the server, an identifiable engine
fallback steps a simplified model and logs a warning at join. It is a degraded
mode, not a second supported movement model.
