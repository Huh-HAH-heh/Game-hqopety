# Surface intermediate representation — technical specification

**Status:** design in progress; the authoritative source pitch is confirmed at 1 m isotropic.
**Branch:** `feature/terrain-source-resolution`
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
| Sampling resolution | **Confirmed: 1 m isotropic source grid (1 sample/m on X/Y/Z).** `SparseVoxelField.VoxelSizeMeters = 1`, `WorldMap.HeightUnitsPerMeter = 1`, default world height = 50 m / 50 vertical cells, and generated base anchors are 1 m apart. Surface Nets default step is one source cell (1 m). No sub-metre source grid is retained. Triangle intersections can be fractional inside a cell without increasing source resolution |
| Position/normal/index formats | Open |
| Material representation | Confirmed and implemented in the CPU packet: one `ushort MaterialId` per triangle; no baked vertex RGBA in the neutral packet |
| Material-only updates | Update affected packet attributes; reuse unchanged geometry |
| Surface flags | Confirmed and implemented in the CPU packet: one `ushort` bit field per triangle; current generated flags default to zero until flag semantics are defined |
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



## 7. Authoritative source resolution — under decision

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
- The active Raylib renderer currently fixes `MinimumDetailStep=4` and `FixedRenderStep=4`. With 0.1 m source cells this is a 0.4 m render sampling pitch. If source cells become 0.2 m and the renderer step remains 4, the physical render pitch becomes 0.8 m. To preserve the current 0.4 m render pitch, the corresponding renderer step must become 2.
- The 10 cm versus 20 cm comparison deliberately uses step 1 versus step 2 on the 10 cm reference field. It measures native feature preservation and full-resolution extraction cost; it is not a benchmark of the active fixed-step-4 renderer. Historical CI timings cannot be extrapolated to the active renderer.

Therefore, do not change the constant in isolation. A resolution change requires:
1. an explicit authoritative voxel-spacing definition used consistently by storage, generation, edits, queries, physics/support and meshing;
2. a decision whether legacy gameplay vertical layers remain 0.1 m or are also moved to the new terrain spacing;
3. a new save-format version that records the voxel spacing (or an explicit migration rule for old saves);
4. a render-step remapping rule that preserves the chosen physical render pitch (4 at 10 cm → 2 at 20 cm for a 0.4 m render pitch);
5. tests for CSG dimensions, ray hits, character support, navigation surfaces, cave/tunnel minimum size and save/load coordinate parity;
6. a second renderer benchmark using the actual render pitch and page size after a real 20 cm storage prototype exists.

**Status:** 20 cm remains a candidate, not approved. The active storage is still 10 cm. The neutral 10/20 cm test is migrated to the active Surface Nets builder and is pending local execution. Do not modify the source-grid constant or save format until the feature matrix and migration path are reviewed.

## 8. Architecture risks and failure modes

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



## Local validation commands

GitHub Actions are intentionally not used to run this branch's terrain tests. Run these commands from the repository root on the development PC:

```powershell
dotnet run --project Render.Terrain.Tests/Render.Terrain.Tests.csproj --configuration Release
dotnet run --project Render.Raylib.Tests/Render.Raylib.Tests.csproj --configuration Release
dotnet build App/App.csproj --configuration Release
```

The first project validates renderer-neutral packets, halo/seam behavior, material assignment and 16-bit MaterialId. The second validates the Raylib material-group adapter and compatibility path. The App build is a separate compile check; it does not replace a live target-GPU run.

## 10. Full implementation plan

**Execution branch:** `feature/terrain-render-data-baseline`. Do not implement this work directly on `main` or overwrite the preserved historical Stride branch. Reuse current Raylib code only after checking it against the new contracts; old renderer paths that violate them can be replaced rather than carried forward.

**Principle:** implement one working vertical slice at a time. Do not replace storage, mesher, scheduler and GPU allocator in one large change. Each phase must have a buildable commit, focused tests and a stop/go gate.

### Phase 0 — Finish the design contract

Before changing runtime code, close the decisions that affect data layout:
1. Confirm authoritative isotropic voxel pitch (20 cm is the current proposal; the active source is still 10 cm).
2. Confirm per-triangle `MaterialId` and per-triangle bit flags, or specify a different granularity.
3. Set the minimum world feature that must survive sampling (thin wall, tunnel diameter, protrusion).
4. Decide whether section caps are required in the first milestone; decide open-cut behaviour while a cap is being rebuilt and whether cut height snaps to the source grid.
5. Decide if fog-of-war is surface-only 2D or needs independent underground/floor visibility.
6. Define whether the surface mesh is also the collision/raycast mesh, and which volume queries remain against the source.
7. Define save migration behaviour for old 10 cm voxel saves.
8. Establish target PC and initial latency/memory acceptance targets.

**Gate:** no ambiguous choice is silently hard-coded into the storage or packet format.

### Phase 1 — Audit and isolate the authoritative source grid

Inspect all uses of the source spacing and logical world coordinates. The current code has hard-coded 10 cm assumptions in `SparseVoxelField`, `WorldMap`, world generation, edits/CSG, ray queries, surface queries, collision/support and save/load.

Tasks:
1. **First CI comparison: PASS.** A headless test builds the same 6.4 m physical region from the current 10 cm field at Step=1 (64³ cells) and Step=2 (32³ cells, equivalent 20 cm sampling). It records capture/mesh time, sample count, vertices, triangles, CPU payload/capacity and verifies a broad tunnel survives while a deliberately one-cell-thin air slot is lost at 20 cm. Initial result: sample count -85.7%, capture 4.665 → 0.400 ms, surface build 78.194 → 5.603 ms, triangles 442 → 114. A second independent CI run reproduced identical geometry counts (223/442 versus 59/114) and measured capture 2.784 → 0.405 ms and meshing 58.713 → 9.371 ms. The expanded 14-case tunnel matrix now detects 0.2–1.0 m square air channels at both tested grid phases; 0.1 m is detected only when aligned to the coarse lattice. This is still synthetic and tests presence/mesh generation, not geometric error or character clearance. No target-PC measurement yet. It does not change authoritative storage or validate save migration. See [source-resolution-comparison.md](performance-results/source-resolution-comparison.md) for methodology, commands, limitations and complete result.
2. The first expansion is implemented: square tunnel cross-sections 0.1–1.0 m are tested at aligned and half-step-offset Y/Z phases. Next expand to slopes, arches, wall thicknesses/orientations, small openings and deformation brushes. Quantify feature loss, surface triangle count, source capture cost, edit cost and memory.
2. Introduce one explicit source-grid spacing definition and central coordinate conversion helpers. Avoid scattered literal `0.1f` values.
3. Keep physical world bounds and gameplay metre coordinates stable while defining how logical vertical layers map to the selected source grid.
4. If 20 cm is approved, resample procedural base values and edited source data onto the new isotropic lattice. Do not merely divide indices or change one constant.
4. Add a new save format version that records source pitch and relevant coordinate metadata. Continue to read legacy versions through an explicit 10 cm migration path; reject incompatible world signatures rather than silently mis-scaling edits.
5. Verify density sign, interpolation, material lookup and world-bound behaviour after resampling.

**Gate:** old saves migrate to the same physical world within the agreed feature tolerance; CSG dimensions, ray hits, support surfaces and world bounds pass deterministic tests.

### Phase 2 — Establish a CPU-only surface extraction baseline

The existing Raylib code already has a density capture path, Surface Nets-related code, mesh packet splitting and seam tests. Reuse useful algorithms and tests, but separate CPU surface extraction from GPU upload and avoid carrying old renderer coupling into the new packet contract.

Tasks:
1. Benchmark the existing Surface Nets path against a small reference Marching Cubes implementation on the same fixed test fields; do not assume both are already production-ready in the repository. Evaluate Dual Contouring only if sharp-feature preservation is a demonstrated requirement.
2. Do not enable distance LOD, variable resolution or lossy QEM by default.
3. Generate every boundary between solid and air, including outer terrain, cave walls, tunnel interiors, overhang undersides and disconnected solid bodies.
4. Keep all extraction deterministic for identical source data and configuration.
5. Produce a headless CPU test harness before integrating the renderer.

**Gate:** correct geometry on planes, slopes, spheres, arches, caves, tunnels, thin walls, disconnected pieces and empty/full fields; finite positions/normals; no degenerate or out-of-range triangles; repeatable output.

### Phase 3 — Freeze the intermediate surface packet

**CPU packet implementation:** `Render.Terrain.SurfacePacket` is the renderer-neutral CPU output. It carries positions, normals, indices and per-triangle `ushort MaterialId`/`ushort Flags` arrays, including packet-combine and cut-cap paths. Legacy vertex RGBA and palette lookup have been removed from this layer.

**Raylib vertical path now connected:** `Render.Raylib/VoxelTerrainRenderer.ProcessBuildRequest` captures a `Render.Terrain.VoxelChunkBuildInput`, runs `Render.Terrain.VoxelChunkMesher.BuildSurfaceData`, then passes the packets through `Render.Raylib.VoxelChunkMesher.AdaptSurfacePackets`. The adapter sorts triangle indices into material groups and creates the current Raylib vertex-color pages. Vertices are shared within each material group; only vertices referenced by more than one material group are duplicated. The existing GPU page allocator, upload budget, hash cache, stale-result rejection and render-thread upload remain in place. The cut-cap build uses the same neutral CPU builder and the same cancellation-aware material adapter.

**Raylib CPU/GPU page contract:** `VoxelMeshData` stores one `ushort MaterialId` and one `ushort Flags` per triangle, plus a per-vertex `Vector2 TexCoords2` tag. The adapter groups triangles by the exact pair `(MaterialId, Flags)`, duplicates only vertices shared by different tag pairs, and writes the pair into every referenced vertex's second UV channel. This allows the existing Raylib `Mesh` layout to carry the exact 16-bit IDs as floats without introducing a separate GPU buffer. `CombineSurfaceData`, page views and all mesh update paths preserve TexCoords2. The vertex shader reads `vertexTexCoord2` and forwards the pair as flat fragment data; a debug visualization branch exists but is disabled in the normal renderer. The geometry hash includes both per-triangle arrays, so a material/flag-only change cannot hit an obsolete GPU cache entry. Source/base/request metadata is intentionally excluded from the geometry hash: a revision-only change with identical positions, normals, indices, materials and flags must reuse the same GPU mesh. Pooled-memory payload/capacity accounting includes TexCoords2 and triangle attributes.

**Build identity:** each ordinary `SurfacePacket` carries chunk coordinates, source-space origin, sampling step and cell span, `SourceVersion` (the authoritative field snapshot version), `BaseVersion`, per-chunk `RequestRevision`, and `MesherVersion`. Cut packets are tagged separately with their cut layer plus the same source/base/request versions. These versions are deliberately distinct: source version identifies the field snapshot, base version identifies its procedural base, and request revision identifies the chunk rebuild generation. Raylib compatibility pages preserve this metadata. When `CombineSurfaceData` merges material groups with identical metadata, the combined page retains that identity; if a page combines different chunk/source identities, it receives default/aggregate metadata and `VoxelRegionMeshRange` remains the map back to its owners.

**Current visual compatibility:** The current renderer still uses the legacy palette-derived vertex color for its normal appearance. However, `MaterialId` and `Flags` are no longer CPU-only: both are uploaded in `TexCoords2` and available in the fragment shader. The debug shader branch is present but currently forced off; material/flag-driven production shading and a user-facing debug toggle remain future work.

Proposed final CPU packet contents:
- page/world origin and bounds;
- vertex positions;
- vertex normals;
- triangle indices;
- one `ushort MaterialId` per triangle; IDs are opaque values, and zero is not rejected by the packet format;
- one compact `ushort` bit field of surface flags per triangle;
- source field version, base version, per-chunk request revision and mesher/configuration version;
- used counts and actual backing capacity/byte accounting.

**Implemented:** `SourceVersion`, `BaseVersion`, `RequestRevision`, chunk/step metadata and mesher version are carried by ordinary packets. The cut builder labels its output separately. The renderer accepts/rejects chunk results using the chunk-local `RequestRevision` plus `BaseVersion`; `SourceVersion` records the exact immutable snapshot but is not a global invalidation gate. This prevents an edit in an unrelated distant region from discarding otherwise valid chunk work. Page/world bounds can be derived from source origin, step and cell span; explicit AABB fields remain optional and are not duplicated in the packet.

The packet is the actual triangle boundary geometry consumed by the renderer, not a visual proxy. It must contain only the air-adjacent surface, not internal solid cells.

Tasks:
1. **Done:** per-triangle material and flags contract implemented in the neutral CPU packet.
2. **Done:** removed legacy per-vertex RGBA and palette coloring from neutral packets.
3. **Done for the first Raylib bridge:** triangle index groups are sorted by `MaterialId`; vertex data is reused within each material group.
4. **Done for data transport:** add native GPU-visible surface tags through Raylib `Mesh.TexCoords2`; production material/flag shading and debug-mode control remain future work.
5. Split packets before index format or byte limits are exceeded. Every index must address a vertex in its own packet.
6. Keep CPU data independent of Raylib `Mesh` and GPU handles.
7. Define ownership and disposal/pool-return rules explicitly to avoid leaks and double returns. `SurfacePacket.ReturnCpuArrays()` currently returns each rented array exactly once; packet-view offset handling includes triangle-aligned attribute offsets.

**Gate:** packet validation proves index safety, material-to-triangle correspondence, flag correspondence, bounds correctness and measured physical memory. Neutral tests cover shared chunk halos, duplicate triangles, index/normal validation, tunnel-preserving cut geometry, two-material boundaries, 16-bit IDs and source/cut metadata. Raylib local tests cover cancellation, material batching, per-triangle flags, metadata propagation and preservation through page combination. These tests are committed for local execution; they have not been run after the latest adapter/page metadata changes. Final target-PC memory/latency acceptance remains open.

### Phase 4 — Partition pages and make seams deterministic

Tasks:
1. Select surface page dimensions using measured triangle density, temporary working memory and upload size, not an arbitrary chunk constant.
2. Each page reads an overlapping input halo of source samples.
3. Page output ownership is disjoint: every surface cell/edge/triangle is emitted by exactly one page.
4. Use one global lattice, stable interpolation rules and stable normal sampling so adjacent pages agree.
5. Dirty-mark all page cores whose halo or output depends on edited source samples; include face, edge and corner neighbours where required.
6. Handle page boundaries for caves, overhangs and disconnected surfaces just like the outer terrain.

**Gate:** no cracks, duplicate faces, z-fighting or normal discontinuity across X/Y/Z page boundaries, including edits exactly on page faces, edges and corners.

### Phase 5 — Source revisions, dirty tracking and material-only changes

Tasks:
1. Every authoritative edit reports its changed bounds and the source revision.
2. Convert changed source bounds to affected surface-page keys, expanded by the mesher's verified halo.
3. Separate geometry dirtiness (density/shape/topology) from attribute dirtiness (material/flags).
4. A material-only edit should preserve vertex positions, normals and topology; update triangle attributes/material batches only.
5. Coalesce repeated edits to the same page before building, without losing the latest revision.
6. Compare the new effective packet payload/hash with the old one; if identical, preserve the existing CPU/GPU resources.

**Gate:** an edit rebuilds only dependent pages; unrelated pages retain identical revision/hash and produce zero GPU upload/unload operations.

### Phase 6 — Minimal-latency build scheduler

Tasks:
1. Start with the smallest scheduler that can meet the measured latency target. Benchmark one worker before adding more; compare 1/2/3 workers on the target CPU.
2. Build from immutable source snapshots or bounded density captures. Workers never read mutable chunk arrays while the world thread edits them.
3. Bound pending work by both request count and estimated bytes. A queue of small descriptors must not conceal unbounded snapshot/capture allocation.
4. Keep one latest requested generation per page; cancel or discard superseded work before large allocations where possible.
5. Reject stale completions at every stage (CPU completion, upload admission and final publication).
6. Prioritize the edit nearest the player/camera and visible urgent updates, without making camera movement invalidate valid cached geometry.
7. Use non-blocking signalling/queues; no `Thread.Sleep`, `Task.Delay` or blocking frame-loop locks.

**Gate:** queue and in-flight memory remain under their configured byte budgets during rapid brush-drag stress. No stale result can overwrite a newer edit; shutdown does not hang.

### Phase 7 — CPU cache and Raylib GPU cache

Tasks:
1. Separate packet validity, CPU residency, GPU residency and current visibility. These are four different states.
2. Keep unchanged GPU meshes resident; no upload/unload just because the camera moves or a frame passes.
3. Build and upload a replacement before publishing it. Keep the previous valid mesh until the replacement is fully ready, then atomically swap and release the old resource.
4. Keep GPU calls on the render thread. Workers return CPU packets only.
5. Enforce CPU and GPU byte budgets including actual array capacities, temporary replacement overlap, staging buffers and allocator free space.
6. Budget uploads by bytes per frame as well as time. Record actual upload bytes, upload time, cache hits, replacements and evictions.
7. Evict only clean, non-visible, low-priority pages. A page evicted from cache remains reproducible from the authoritative source.

**Gate:** repeated unchanged frames cause zero terrain uploads/unloads; forced allocation/upload failure retains the old visible mesh and leaks no GPU ranges; byte budgets are respected.

### Phase 8 — View effects and material display

Tasks:
1. Restore horizontal cutaway as a shader clip plane over the existing surface mesh; changing the cut height must not rebuild the ordinary terrain mesh.
2. If filled cross-sections are approved, create a separate cap cache. Preferred route: sample the horizontal source-density slice, extract 2D solid/air contours (for example Marching Squares), preserve holes/caves, triangulate and assign material IDs. Use the same world grid/interpolation as the 3D surface.
3. Cap requests are latest-wins and asynchronous. During fast movement, either show the last valid cap or temporarily show an open cut; never stall the frame waiting for it.
4. Add a simple material-ID palette first. Defer texture atlases/PBR until basic material identity and painting are correct.
5. Implement fog-of-war as a separate world-anchored mask/texture, not mesh flags. Select 2D or layered/3D visibility based on actual gameplay rules.

**Gate:** moving the cut never rebuilds/uploads unchanged outer surface geometry; caps have no gaps at page borders; material-only edits preserve geometry; fog updates never trigger surface meshing.

### Phase 9 — Gameplay and editor integration

Tasks:
1. Connect existing terrain tools (dig, fill, smooth, flatten, paint, CSG) to source revisions and dirty bounds.
2. Make ray picking hit the actual generated surface or the source field consistently; do not mix coordinate conventions.
3. Validate whether generated surface triangles can serve as the canonical surface collision/raycast representation. Keep volume operations on the authoritative field.
4. Preserve existing camera controls, RTS/orbit/top-down modes, settings menu and editing UX while replacing renderer internals.
5. Integrate cutaway controls independently from camera zoom and fog controls independently from camera position.

**Gate:** edit, undo/redo, save/load, picking, collision/support and surface rendering agree on the same world coordinates and physical geometry.

### Phase 10 — Final correctness and performance acceptance

Mandatory correctness tests:
- solid/air boundary extraction, internal caves/tunnels, overhangs and disconnected bodies;
- page halo and disjoint ownership across all three axes;
- edits at page faces/edges/corners;
- material boundaries and material-only updates;
- empty page creation/removal;
- cut plane with multiple disconnected regions and holes;
- save migration from existing 10 cm data if the new spacing is approved;
- stale job rejection and failed GPU replacement.

Mandatory performance measurements on the target PC:
- edit commit -> replacement surface visible latency: P50/P95/P99/max;
- source snapshot/capture time, meshing time, queue wait and GPU upload time separately;
- frame-time spikes and missed frames during edits;
- active worker count, queue depth, pending bytes and peak in-flight memory;
- CPU resident packet bytes and physical backing capacity;
- GPU live/reserved/physical bytes, upload bytes and evictions;
- repeated unchanged frames and camera motion: zero unnecessary terrain mesh uploads/unloads.

Do not claim latency/performance acceptance from CI timing alone. CI verifies deterministic correctness and build; target-PC runs establish the actual latency envelope. Numeric acceptance thresholds must be set before declaring the implementation complete.

### Phase 11 — Documentation, reports and cleanup

After every phase:
- update this specification and the relevant implementation docs;
- record the changed files and commit;
- state which tests ran and their exact outcome;
- list unresolved risks rather than silently assuming them away;
- remove obsolete renderer code only after the replacement path is demonstrably active;
- keep Stride disabled and its historical branch untouched.

## 11. Change history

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
| 2026-12-04 | Added a phased end-to-end implementation plan covering design closure, source resolution migration, CPU mesher validation, packet format, page seams, invalidation, scheduler, CPU/GPU caches, view effects, gameplay integration and final target-PC acceptance. |
| 2026-12-04 | Clarified that 10 cm versus 20 cm must be compared on identical geometry before changing the source grid; added reconciliation of older terrain roadmap/performance documents to Phase 0. |
| 2026-12-04 | Started Phase 1 with a CPU comparison test for equal 6.4 m regions at 10 cm and 20 cm sampling, including broad-tunnel preservation, deliberate thin-feature loss, mesh counts, capture/build timings and CPU memory metrics. The test is committed; CI execution is pending. |
| 2026-12-04 | Added a standalone resolution-comparison report with test methodology, exact commands, limitations and a results table. |
| 2026-12-04 | First CI comparison passed: sample count -85.7%, CPU capture 4.665→0.400 ms, surface build 78.194→5.603 ms, triangles 442→114 for one synthetic 6.4 m³ feature test. A second CI run reproduced all geometry counts and feature checks (capture 2.784→0.405 ms; meshing 58.713→9.371 ms). The 20 cm candidate also lost the deliberate 10 cm air slot. No source storage change has been made. |
| 2026-12-04 | Expanded the resolution harness with 14 tunnel cases: square cross-sections 0.1–1.0 m at even-aligned and half-step-offset Y/Z positions. CI run `47427032292` passed all 14; the 0.1 m offset tunnel is missed at 20 cm while all tested widths from 0.2 m are detected. This checks feature presence only; contour error and gameplay clearance remain open. |
| 2026-12-04 | Implemented renderer-neutral `SurfacePacket` with shared positions/normals/indices and per-triangle `ushort MaterialId`/`ushort Flags`; widened material sampling to 16 bits and preserved attributes through packet combine and cut-cap paths. Renderer-neutral tests verified the 2-material boundary (4,700 and 8,352 triangles); Raylib CPU regressions and App build also passed in run `47427993475`. |
| 2026-12-04 | Removed legacy vertex RGBA and CPU palette coloring from `Render.Terrain.SurfacePacket`, making material IDs/flags the sole discrete per-triangle surface attributes. Updated packet CPU byte accounting and test calls. CI rerun pending; Raylib renderer adapter is not yet wired to this packet. |
| 2026-12-04 | Wired Raylib worker builds to `Render.Terrain.VoxelChunkMesher` and added a material-group adapter for the existing Raylib GPU page path. Added a local-only Raylib test for two material groups, index validity and triangle-count preservation. GitHub test workflows are disabled for this branch; run the test projects locally. |
| 2026-12-04 | Added a renderer-neutral regression for a material ID above 255 (`513`) to prove the new packet does not truncate the 16-bit ID. No remote test execution performed. |
| 2026-12-04 | Made Raylib packet adaptation cancellation-aware and avoided scanning all source vertices for every material group. Extended Raylib CPU pages to retain per-triangle MaterialId and Flags; page combination, CPU memory accounting and the surface hash now include both arrays. Added local tests for distinct flags through adapter and page combination; no GitHub Actions tests run. |
| 2026-12-04 | Added `SurfacePacketMetadata` with chunk coordinates/origin, sampling step/cell span, authoritative `SourceVersion`, `BaseVersion`, per-chunk `RequestRevision` and `MesherVersion`. Cut packets carry a cut-layer tag and the same version identities; Raylib compatibility pages preserve metadata. Added local tests for chunk/cut metadata and adapter propagation; no remote test execution. |
| 2026-12-04 | Separated source snapshot identity from chunk-local rebuild generation. Acceptance uses `RequestRevision` and `BaseVersion` rather than globally invalidating all chunks on any field version change; this preserves work for chunks outside an edited region. Local packet validators treat `MaterialId` as an opaque `ushort` value (including zero). |
| 2026-12-04 | Raylib page combination now retains `SurfacePacketMetadata` when all merged groups share the same source identity and falls back to aggregate/default metadata for mixed sources. Added a local regression for same-source metadata retention alongside MaterialId/flags ordering. |
| 2026-12-04 | Raylib adapter now clears only touched vertex-map entries between material groups instead of filling the entire source vertex map for every group. Added a local 48-material grouping regression. Added neutral packet-view tests for shifted index base, triangle-attribute offsets, metadata preservation and non-owning disposal. No tests/build executed. |
| 2026-12-04 | Added per-vertex `TexCoords2` tags encoded as `(MaterialId, Flags)`; adapter groups by the combined 32-bit tag key, and all combine/view/upload/in-place update/indexed update/triangle-soup update paths preserve the tags. GPU page buffers allocate UV2 and the shader reads the pair through a flat varying; debug color mode remains disabled. Local tests now assert UV2 values through adapter, page combine and views. No runtime/build test executed. |
| 2026-12-04 | Added adapter timing/managed-allocation/pooled-capacity metrics to the local Raylib test, and a neutral test confirming `MaterialId=0` is preserved. No local execution or remote Actions run performed. |
| 2026-12-04 | Added a local regression for GPU hash semantics: per-triangle material/flag changes alter the hash, while metadata-only source revision changes leave identical geometry reusable. No test execution performed. |
| 2026-12-04 | Added neutral adjacent-chunk tests for two shared halo planes and duplicate triangles across neighbouring packets. Migrated the 10 cm/20 cm sampling comparison and tunnel phase matrix to the active `Render.Terrain` Surface Nets builder. The old Raylib comparator CI results are now historical only; current tests are for local execution. |
