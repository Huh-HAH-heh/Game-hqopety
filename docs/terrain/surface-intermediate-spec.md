# Surface intermediate representation — technical specification

**Status:** design in progress; decisions are recorded only after confirmation.
**Branch:** `feature/terrain-render-data-baseline`
**Purpose:** define the boundary between authoritative terrain storage and the data consumed by the renderer. This document is the decision log for the implementation.

## 1. Confirmed direction

- The authoritative volumetric field remains the source for occupancy and edits. The extracted triangle surface is not a low-detail proxy: it is the actual renderable boundary geometry at the chosen source resolution and meshing rules. It may also be used as factual surface geometry for surface collision/queries once that contract is validated; it does not describe the hidden interior volume.
- The renderer receives surface geometry, not the complete density field or voxel-storage internals.
- A generated surface remains valid and is reused. It is not regenerated every frame or because the camera moved.
- A surface region is eligible for rebuilding only when source data on which that region depends has changed, for example after deformation or another terrain edit.
- Unaffected surface regions and their GPU resources must remain resident and must not be needlessly uploaded again.
- Stride is out of scope. The current runtime renderer is Raylib.

## 2. Proposed system boundaries

The architecture has three core systems and a separate view-effects layer. The view-effects layer is not a fourth terrain representation and must not mutate the authoritative field or rebuild the ordinary surface mesh just because the camera moved.

```text
1. TERRAIN STORAGE — authoritative world
   procedural base + sparse 3D edits + density + materials
                 |
                 | source revisions / dirty bounds
                 v
2. SURFACE BUILDER — derived render representation
   sample source -> find solid/air boundary -> mesh
   positions + normals + indices + MaterialId + flags
                 |
                 | persistent CPU packets / revisions
                 v
3. RENDERER — GPU resources and draw submission
   upload changed packets -> cache GPU meshes -> draw
                 |
                 v
4. VIEW EFFECTS — visibility rules applied during drawing
   shader cut plane + fog-of-war mask + other overlays
```

### 2.1 Terrain Storage

Stores the actual terrain and remains the only source of truth. It answers questions about density, material, editing and world shape. It does not contain GPU resources.

### 2.2 Surface Builder

Converts source data into the actual triangle boundary between solid material and air. The emitted mesh is the geometry the renderer draws, not a temporary preview or deliberately simplified proxy. It does not run every frame: a packet remains valid until a source dependency changes. Affected packets alone are rebuilt. Surface mesh is a valid candidate for collision against the visible boundary; volumetric operations still use the source field.

### 2.3 Renderer

Owns GPU buffers, mesh handles, materials/shaders and draw submission. It consumes the surface packets, not the complete density field. An unchanged packet must keep its GPU resource; the renderer must not upload it again just because the camera moved, zoomed or the cut plane moved. The renderer treats the generated triangles as the actual terrain surface.

### 2.4 View effects: clipping is not destructive mesh editing

A cutaway should normally be a render-time clipping operation, not a rebuild of the ordinary surface geometry:
- The renderer passes a world-space cut plane/height to the terrain shader.
- The shader discards fragments on the hidden side while the ordinary surface mesh remains unchanged in its cache.
- A filled cut requires a separate cap/section surface. That cap is derived from the authoritative field (or an explicitly validated equivalent), is cached separately, and is rebuilt only when the section plane or relevant source data changes.
- The cut plane does not rewrite the source field and does not delete the hidden triangles from the main mesh.

Fog of war is a separate world-anchored visibility mask/texture. It changes as gameplay visibility changes, not when the camera pans/zooms, and does not invalidate the terrain surface packet.

Therefore, there are three core terrain stages (storage -> surface preparation -> rendering) and independent view effects. The cutaway shader is part of the rendering path; cap generation is a small derived-geometry path; fog of war is a separate visibility data path.

The intermediate surface packet carries geometry together with material IDs and surface flags. It is self-contained for static surface attributes; dynamic camera visibility and fog-of-war state are not baked into it. Exact layout, page size, index format and attribute granularity remain open.

## 3. Invalidation principle

The default rule is **reuse until source dependency changes**.

A source edit must identify which surface regions may have become stale. Rebuild only those regions, including any neighbour/halo regions required by the chosen meshing algorithm. Compare rebuilt output with the existing output before replacing GPU data; if the effective render payload is identical, retain the existing GPU resource.

Exact invalidation granularity, dependency tracking and hash/revision strategy are not yet decided.

Potential source changes to account for:
- density/shape edits: dig, fill, smooth, flatten, CSG and other deformations;
- material-only edits: paint or material replacement;
- initial procedural-world generation;
- save/load or world replacement;
- changes to meshing configuration or surface sampling resolution.

## 4. Decisions and open questions

This section is updated after each answer. “Proposed” is not a confirmed requirement.

| Topic | Current state |
|---|---|
| Source of truth | Confirmed: existing authoritative terrain data, not the surface cache |
| Renderer input | Confirmed direction: derived surface data only |
| Rebuild frequency | Confirmed: only after relevant source-data changes; never every frame |
| Dirty-region granularity | Open |
| Surface page dimensions | Open |
| Meshing algorithm | Open |
| Sampling resolution | Open; proposed to reduce authoritative field pitch from 10 cm to 20 cm (isotropic), pending confirmation |
| Position/normal/index formats | Open |
| Material representation | Confirmed: material data is embedded in the intermediate surface packet; per-triangle ID is recommended, awaiting confirmation |
| Material-only updates | Update affected packet attributes; reuse unchanged geometry |
| Surface flags | Required in packet; per-triangle bit flags are recommended for discrete triangle properties, awaiting confirmation |
| CPU surface cache lifetime and memory budget | Open |
| GPU mesh cache, upload and replacement policy | Open |
| Worker model, queue bounds and cancellation | Open |
| Neighbour dependencies and seam handling | Recommended: overlapping input halo with disjoint output ownership; exact halo/mesher open |
| Empty pages and page removal | Open |
| Camera visibility and prioritization | Confirmed architecture: view-only; camera movement/zoom does not invalidate valid surface geometry |
| Cutaway clipping and section caps | Proposed: shader clips the ordinary mesh; optional cap is separately derived/cached; cap requirements open |
| Fog of war | Proposed: separate world-anchored visibility mask, not a mesh rebuild trigger |
| Material visualization | Open; proposed initial material-ID-to-palette rendering, with full texturing deferred |
| Surface collision/raycasting | Surface triangles are intended as factual boundary geometry; collision integration and tests remain open |
| Interior occupancy / volumetric queries | Continue using authoritative volumetric source |
| Persistence | Open; derived surface cache is presumed rebuildable unless explicitly decided otherwise |
| Validation and profiling acceptance criteria | Confirmed: final tests must measure edit-to-visible latency; numeric target thresholds and scenario set to be established |

## 5. Interview log

### Q1 — Where do material data and flags live?

**Decision:** the intermediate surface representation carries material data and surface flags together with its geometry. The renderer receives one self-contained surface packet rather than looking up materials from a separate terrain source.

**Consequences:**
- A paint/material edit updates the material attribute in the affected intermediate packet.
- If the shape and topology did not change, positions, normals and indices remain reusable; the geometry extraction stage should not need to run again merely because a material changed.
- The packet schema must define the scope and meaning of flags (per vertex, per triangle, per surface/page, or a combination). This detail remains open.

**Recommended refinement:** store one `ushort MaterialId` per triangle in the CPU intermediate packet, plus a compact per-triangle bit field for discrete surface flags. A triangle has one material; vertices can be shared by triangles with different materials. For the first GPU implementation, group triangle indices into material ranges while sharing the vertex buffer; if material counts make draw calls too expensive, evaluate a GPU primitive-lookup buffer later. This avoids duplicating `MaterialId` across every vertex.

Dynamic visibility states (fog of war, camera occlusion, temporary fade) should not be stored as immutable surface flags because they change independently of terrain geometry. Awaiting user confirmation of per-triangle granularity.

### Q2 — Cutaway, camera scroll and fog of war

**Current source audit:** the Raylib renderer contains a fragment-shader clip plane (`uCutEnabled`, `uCutHeight`) and a separate cut-surface builder (`BuildCutSurfaceData`). The active Draw path currently forces cutaway off. Therefore, there is a prior implementation direction to reuse as reference, but it is not currently active or accepted as final.

**Proposed cutaway design (not yet approved):**
- Keep the ordinary surface mesh unchanged and cached.
- For a horizontal section, pass a cut-height uniform to the terrain shader; fragments on the removed side are discarded.
- Draw a separately generated cap mesh at the cut plane so the interior is closed rather than an open slice.
- Rebuild the cap only when the cut layer changes or density/shape data affecting that plane changes. Moving/zooming the camera alone does not rebuild the terrain surface or cap.
- Keep manual section height controls separate from the ordinary mouse-wheel zoom. An automatic camera/focus cutaway can be a later, separate mode.

**Proposed fog-of-war design (not yet approved):**
- Fog is a world/faction visibility state, not a property of terrain geometry.
- Maintain visibility states such as unexplored, explored-but-not-currently-visible, and currently visible.
- Anchor the fog map to world coordinates. Camera pan/zoom only changes the view; it does not reset or regenerate fog.
- Render fog as a separate low-resolution mask/texture sampled by world position, so visibility updates do not require remeshing terrain.
- Start with a 2D XZ mask for surface strategy gameplay if that meets the game rules. True multi-level underground visibility may require per-floor/3D visibility data and remains a separate design decision.

**Proposed material display policy (not yet approved):**
- Always preserve `MaterialId` in the intermediate surface packet, even if full material rendering is deferred.
- Implement a lightweight material palette early (different IDs map to readable base colors). This validates painting and material propagation without committing to a full texture/PBR system.
- Defer texture atlases, complex shaders and high-end material effects until needed.
- Material visualization is a renderer feature; a material-only change should update the relevant packet attribute/palette lookup without rebuilding unchanged positions, normals or indices where possible.

**Clarification:** a horizontal section is not the same as camera zoom. Camera zoom changes the view only. Section-height input moves a mathematical plane through the world. The shader clips the old surface against that plane; an optional cap is new 2D-derived geometry for the cross-section. The main terrain surface does not rebuild when the plane moves.

## 6. Implementation constraints to preserve

- No per-frame surface regeneration.
- Do not rebuild or upload an unchanged mesh.
- Rebuild only dirty source-dependent regions, with correct neighbour handling.
- Keep source terrain data independent from renderer-specific GPU objects.
- Keep GPU resource creation, replacement and destruction on the graphics/render thread.
- Bound temporary build memory and pending work; reject stale build results when newer source revisions supersede them.
- Do not introduce distance LOD or lossy geometry decimation by assumption. Those require a separate explicit decision.
- Avoid unnecessary allocations in the hot path; reuse buffers/pools where appropriate.
- Worker synchronization must not use frame-loop sleeps or blocking locks.



## 8. Authoritative source resolution — under decision

**User direction:** consider reducing precision in the authoritative terrain data itself, rather than storing a 10 cm field and only simplifying the derived surface.

**Candidate for the first implementation:** isotropic 20 cm spacing on X/Y/Z.

For the same physical world volume, changing from 10 cm to 20 cm spacing produces 1/8 as many 3D cells/samples:
- X/Z: 23040 -> 11520 samples for 2304 m.
- Y: 500 -> 250 samples for 50 m.
- Theoretical lattice count: approximately 265.4 billion -> 33.2 billion.
- A 16³ storage brick would span 3.2 m per side instead of 1.6 m.

These are coordinate-space counts, not a proposal to allocate a dense array. The sparse procedural/edit storage remains sparse; the reduction applies to edited/captured sample counts and work over equal physical volumes.

**Expected trade-off:** features only one or two cells thick become unreliable. At 20 cm, thin walls, narrow tunnels and small protrusions around 0.2–0.4 m may disappear, change shape or become unstable depending on their alignment to the grid. A safer minimum feature size may need to be around 0.4–0.6 m; tests must establish the actual limit.

### Existing implementation coupling

The current code is not resolution-agnostic:
- `SparseVoxelField.VoxelSizeMeters` is a hard-coded 0.1 m constant.
- Cell-to-world conversion, CSG brushes, ray queries, surface queries and collision/support queries repeatedly use this constant.
- `WorldMap` compatibility APIs describe vertical layers in 0.1 m increments and translate them into the 0.1 m voxel lattice.
- Storage uses 16³ bricks; changing the spacing also changes each brick's physical dimensions.
- The current save header stores format version, dimensions and world signature, but does not explicitly serialize the physical voxel spacing. The current loader accepts formats 2 and 3. Simply changing 0.1 to 0.2 would risk interpreting old saves with the wrong physical scale.

Therefore, do not change the constant in isolation. A resolution change requires:
1. an explicit authoritative voxel-spacing definition used consistently by storage, generation, edits, queries, physics/support and meshing;
2. a decision whether legacy gameplay vertical layers remain 0.1 m or are also moved to the new terrain spacing;
3. a new save-format version that records the voxel spacing (or an explicit migration rule for old saves);
4. tests for CSG dimensions, ray hits, character support, navigation surfaces, cave/tunnel minimum size and save/load coordinate parity.

**Status:** 20 cm is a proposed starting value, not yet approved. Keep 10 cm as the current implementation until the resolution and compatibility decisions are confirmed.

## 9. Architecture risks and failure modes

The following are risks to investigate and design around. They are not proof that the architecture is unsuitable. Mitigations listed here are proposals until explicitly accepted.

### R1. Duplicate memory: source field + CPU surface cache + GPU cache

**Failure mode:** the same terrain exists in the authoritative sparse field, as CPU mesh packets, and again in GPU buffers. Retaining all three copies for the whole world can consume more memory than the source field itself.

**Mitigation proposals:**
- Keep CPU packets only while needed for cache reuse, device/resource recreation, or near-term edit operations; use an explicit byte budget and eviction policy.
- Keep GPU mesh residency bounded separately from CPU cache residency.
- Make surface pages independently evictable and rebuildable from the source of truth.
- Do not treat a mesh-count limit as a memory budget; account actual bytes, temporary build buffers and replacement overlap.

**Open question:** should CPU surface packets remain cached for the whole loaded world, or may cold packets be discarded and rebuilt from source when needed?

### R2. Rebuild latency and visible holes after deformation

**Requirement:** rebuild latency after deformation must be minimized and must be measured in final acceptance tests. The goal is not simply eventual correctness; the updated surface should appear with the smallest practical delay and without avoidable frame stalls.

**Proposed behaviour:**
- Build a replacement off-thread from an immutable source snapshot.
- Keep the old GPU mesh visible until the new one is ready, then swap atomically. This avoids a temporary hole but means old geometry can remain visible briefly; this trade-off must be visibly tested.
- Tag every build with source revision/generation; discard a completion if a newer edit superseded it.
- Bound pending work and temporary memory. Coalesce repeat edits to one page and prioritize changes close to the camera/player.
- Keep GPU upload/swap/destruction on the render thread and spread large uploads over a byte budget if required.

**Final acceptance tests (mandatory):**
- Measure edit-to-visible-surface latency from the moment the authoritative edit is committed until the replacement surface is drawn.
- Report P50/P95/P99 and worst observed latency, not only average FPS.
- Test one small edit, a large brush, continuous drag/painting, multiple rapidly repeated edits to the same page, edits across page borders and several simultaneous dirty pages.
- Record CPU build time, queue wait, snapshot/capture time, GPU upload time, frame-time spikes, stale-result count, pending bytes and temporary peak memory.
- Run on the target PC and a representative worst-case scene. Set numeric latency thresholds before final acceptance.

**Open question:** what maximum edit-to-visible latency is acceptable on the target PC? The threshold is not set yet.

### R3. Page seams and neighbour invalidation

**Recommended design:** overlap only the *input sampling window*, not the output triangles. Each surface page reads a small halo of neighbouring source samples, but emits triangles only for cells/faces owned by its non-overlapping core bounds.

**Why:** the halo gives the mesher enough information to calculate boundary vertices/normals consistently. Disjoint output ownership prevents duplicate triangles, z-fighting and competing copies of the same surface.

**Mitigation proposals:**
- Use a deterministic world-space lattice and identical interpolation/edge rules on every page.
- Assign every cell/edge/triangle to exactly one page using a fixed ownership rule.
- Dirty-mark every page whose core or halo depends on the edited source region.
- Include at least the neighbour samples required by the selected mesher and normal calculation. The exact halo width is algorithm-dependent and must be measured/verified rather than guessed.
- Add seam tests for flat planes, diagonal surfaces, tunnels crossing page borders, and edits exactly on faces/edges/corners.

**Decision status:** input halo + disjoint output ownership is the recommended solution; exact mesher and halo width remain open.

### R4. Material ID granularity

**Recommended design:** store `MaterialId` and discrete surface flags per triangle in the CPU intermediate packet. A triangle belongs to one surface material; a shared vertex may be used by triangles with different materials, so per-vertex IDs would either be ambiguous or force unnecessary vertex duplication.

**GPU implementation proposal:** initially group triangle indices into material batches/ranges while retaining one shared position/normal vertex array. The renderer draws each material range with its material. This avoids duplicating vertex payload. If the material count/draw-call cost becomes too high, evaluate a per-primitive material lookup buffer/texture. Do not bake a material ID into every shared vertex.

**Material-only edit:** recompute the material assignment for affected surface triangles, retain positions/normals, and update material batches/lookup data. Topology/indices need only change if the surface topology itself changes.

**Flags:** discrete flags should also be per triangle when they describe the triangle (for example, surface class, section-cap marker, special rendering mode). Dynamic visibility/fog state remains outside the immutable surface packet.

**Awaiting confirmation:** per-triangle `MaterialId` + per-triangle flags as the CPU packet contract. Smoothly blended multi-material boundaries would require a separate design.

### R5. Surface mesh versus volumetric source

**Clarification:** the extracted triangles are the actual surface geometry and can be treated as factual geometry for rendering and potentially surface collision/raycasting. They are not merely a cheap visual approximation.

**Boundary:** triangles describe the boundary between solid and air, not the full interior volume. They can answer surface intersection questions, but by themselves cannot reliably answer whether an arbitrary point deep inside the terrain is solid, perform volumetric CSG, or reconstruct the material/density behind the surface.

**Mitigation:** keep the volumetric source for digging/filling/CSG and occupancy queries. Use the generated surface mesh for rendering and, after validation, surface collision/ray queries. Do not mutate the world by editing the render mesh.

### R6. Sampling resolution can erase small features

**Failure mode:** a mesher that samples more coarsely than the authoritative 0.1 m field can miss thin walls, narrow openings, small protrusions or tunnels. This can make the render geometry contradict the stored world.

**Mitigation proposals:**
- State the minimum feature size that must be visible and preserve it in the surface sampling contract.
- Test thin walls and tunnels at, above and below the chosen sampling interval.
- Do not silently decimate geometry or change sample step based on camera distance.
- Make render resolution an explicit quality/correctness decision, not an accidental mesher constant.

**Open question:** is exact 0.1 m surface extraction required everywhere, or is a larger fixed render interval acceptable if a minimum visible feature size is specified?

### R7. What exactly happens when terrain is cut?

A cutaway has two separate visual operations:

1. **Hide the unwanted side of the existing surface.** The terrain shader receives a world-space plane/height. For every rendered fragment it checks the fragment's world position. Fragments on the hidden side are discarded. No triangle is deleted, no main surface mesh is rebuilt, and the GPU cache stays intact. This exposes the interior visually, but the cut opening is initially hollow: you can see into the terrain and may see the far interior/background.
2. **Optionally close the opening with a cap.** A filled section needs new triangles representing the cross-section of solid terrain exactly at the cut plane. This is not the old outer mesh and not a wall texture; it is a separate flat mesh placed on the plane, with material IDs sampled from the solid side.

**Recommended cap method:** sample the authoritative field on the 2D cut plane (for a horizontal cut, an XZ density slice), extract solid/air contours with a 2D contouring method such as Marching Squares, then triangulate the solid regions including holes/caves. Keep the cap in a separate cache. This naturally handles multiple disconnected solid regions and tunnels when contour/hole triangulation is correct. It must use the same density interpolation and world grid as the 3D surface, otherwise visible gaps can appear.

An alternative is to intersect the existing 3D surface triangles with the cut plane, join the resulting line segments into closed contours and triangulate those contours. This avoids re-sampling the field but makes contour stitching, page-border joining and holes more complex. It is not the preferred first implementation.

**Performance implication:** moving the cut plane changes only the shader parameter for the main mesh, but the cap is different at each height. Therefore only the cap cache needs a rebuild. To keep interaction responsive, cap builds should be asynchronous, latest-request-wins, revision-checked, and optionally snapped to the source voxel pitch (for example, 20 cm if that spacing is later approved). During fast scrolling, keep the last valid cap or temporarily show an unfilled cut; do not stall the frame waiting for a cap. Cap work can be limited to pages intersecting the active view/section region, but that scope must be chosen consistently to avoid visible cap gaps.

**Open questions:**
- Is an open cut acceptable while moving the control, with the filled cap appearing when ready?
- Must the cut height be continuous, or can it snap to the source grid?
- Is a closed cap mandatory in the first renderer milestone or a later feature?

### R8. Fog-of-war dimensionality and scale

**Failure mode:** a single 2D XZ visibility texture cannot distinguish two rooms directly above/below each other or separate underground floors. A high-resolution full-world mask can also become large and expensive to update.

**Mitigation proposals:**
- Decide whether strategy-game visibility is fundamentally 2D surface visibility or 3D visibility by floor/volume.
- If 2D is sufficient for surface play, store it separately from terrain geometry.
- Add per-floor/region layers only when underground gameplay rules require them.
- Update visibility from unit vision events, not camera movement.

**Open question:** can two different underground levels have different visibility states at the same XZ coordinate?

### R9. Async build scheduling and stale results

**Failure mode:** workers can finish out of order. Rapid repeated edits can flood the queue with obsolete work or retain many large snapshots. A slow old build might overwrite a newer result unless revisions are checked.

**Mitigation proposals:**
- Use immutable source snapshots or bounded captures for workers.
- Bound the queue by both job count and estimated bytes.
- Coalesce multiple edits affecting the same page into its latest requested revision.
- Check generation/revision before accepting or uploading a result.
- Keep all GPU resource creation, swap and destruction on the render thread.
- Use non-blocking signalling/queues and avoid frame-loop sleeps or blocking locks.

**Open question:** how many concurrent builders and what pending-byte ceiling fit the target PC?

### R10. GPU upload and allocator fragmentation

**Failure mode:** even when only one surface page changes, uploading a replacement can spike frame time. Repeated replacement can fragment large GPU arenas or temporarily require old and new buffers to coexist.

**Mitigation proposals:**
- Make replacement transactional: allocate/upload the new resource, then swap, then release the old resource.
- Budget uploads by bytes per frame, not only by page count or elapsed time.
- Track live, reserved and physical GPU bytes, including temporary overlap.
- Do not upload when the effective packet payload is unchanged.
- Keep immutable pages resident and untouched.

**Open question:** should GPU storage use independent per-page buffers or a shared suballocator with free-range management?

### R11. Too many architectural boundaries

**Failure mode:** three core systems plus separate cap/fog/material components can become excessive abstraction, duplicate metadata and complicated ownership for a small team.

**Mitigation proposals:**
- Keep boundaries as simple data contracts and plain C# components, not a hierarchy of factories/interfaces.
- Give each piece one clear owner: source owns truth, builder owns CPU packet production, renderer owns GPU resources, view systems own transient visibility state.
- Implement a vertical slice first: one source page -> one packet -> one cached GPU mesh -> one local edit replacement.

**Open question:** what should be the first demonstrator: static terrain, local deformation, or cutaway?

### R12. Camera visibility versus geometry generation

**Failure mode:** if camera visibility is allowed to invalidate geometry, pan/zoom can cause rebuild thrashing. If every page is built eagerly, startup and memory consumption can become excessive.

**Mitigation proposals:**
- Distinguish cache validity from residency and visibility.
- Camera movement may request missing pages or change draw/priority state, but it must not invalidate an already valid packet.
- Build only the spatial set required for the active view plus a prefetch margin; evict by a byte budget when memory pressure requires it.
- Moving out and back to a region should reuse cached data when still resident.

**Open question:** what should be the initial visible/prefetch radius and memory budget?


## 10. Change history

| Date | Change |
|---|---|
| 2026-12-04 | Created the specification and recorded the initial source-of-truth, renderer-boundary and source-change-only reuse decisions. |
| 2026-12-04 | Confirmed that material data and flags belong in the intermediate surface representation; geometry can be reused for material-only edits. |
| 2026-12-04 | Added proposals for shader-based cutaway, separately generated section caps, world-anchored fog-of-war and palette-based material visualization. These proposals are awaiting user decisions. |
| 2026-12-04 | Clarified the architecture as three core terrain systems (storage, surface builder, renderer) plus independent view effects. Cutaway clipping is non-destructive shader state; a filled section cap is separate derived geometry. |
| 2026-12-04 | Added an architecture risk register covering memory duplication, rebuild latency, page seams, material attribute granularity, feature loss from sampling, cap generation, fog dimensionality, asynchronous work, GPU uploads, over-abstraction and visibility-driven streaming. Mitigations are proposals, not approved decisions. |
| 2026-12-04 | Recorded the proposal to lower the authoritative terrain grid itself from 10 cm to 20 cm. Documented estimated 8x fewer 3D cells and the current hard-coded 10 cm dependencies and save compatibility risks. 20 cm remains unapproved. |
| 2026-12-04 | Confirmed the design goal that extracted triangles are the actual renderable surface geometry at the chosen source resolution, not a visual proxy. Clarified that the volumetric source remains necessary for interior occupancy and edits. |
| 2026-12-04 | Recorded mandatory final latency profiling for deformation-to-visible-surface updates, including P50/P95/P99 and stress scenarios. |
| 2026-12-04 | Recommended seam handling: neighbouring source samples overlap via a halo, while output triangle ownership remains disjoint to prevent duplicate geometry. |
| 2026-12-04 | Recommended per-triangle MaterialId and per-triangle discrete flags; proposed GPU material ranges over a shared vertex buffer as the initial implementation. Awaiting confirmation. |
| 2026-12-04 | Expanded the cutaway explanation: shader clipping exposes the cut but leaves an opening; an optional independent cap mesh closes the cross-section, preferably generated from a 2D density slice. |
| 2026-12-04 | Clarified that the surface mesh is the actual triangle boundary geometry for rendering/surface queries, while the volumetric source remains responsible for the hidden interior and CSG. Clarified that page halos overlap input samples only; output triangles must have disjoint ownership. |
