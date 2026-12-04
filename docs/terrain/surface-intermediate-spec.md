# Surface intermediate representation — technical specification

**Status:** design in progress; decisions are recorded only after confirmation.
**Branch:** `feature/terrain-render-data-baseline`
**Purpose:** define the boundary between authoritative terrain storage and the data consumed by the renderer. This document is the decision log for the implementation.

## 1. Confirmed direction

- The authoritative terrain remains the source of truth. The surface representation is derived data, not a second editable world.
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

Converts source data into a renderer-facing intermediate representation. It finds the boundary between solid material and air and emits renderable surface packets. It does not run every frame: a packet remains valid until a source dependency changes. Affected packets alone are rebuilt.

### 2.3 Renderer

Owns GPU buffers, mesh handles, materials/shaders and draw submission. It consumes the surface packets, not the complete density field. An unchanged packet must keep its GPU resource; the renderer must not upload it again just because the camera moved, zoomed or the cut plane moved.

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
| Sampling resolution | Open |
| Position/normal/index formats | Open |
| Material representation | Confirmed: material data is embedded in the intermediate surface packet |
| Material-only updates | Update affected packet attributes; reuse unchanged geometry |
| Surface flags | Required in packet; exact semantics and granularity open |
| CPU surface cache lifetime and memory budget | Open |
| GPU mesh cache, upload and replacement policy | Open |
| Worker model, queue bounds and cancellation | Open |
| Neighbour dependencies and seam handling | Open |
| Empty pages and page removal | Open |
| Camera visibility and prioritization | Confirmed architecture: view-only; camera movement/zoom does not invalidate valid surface geometry |
| Cutaway clipping and section caps | Proposed: shader clips the ordinary mesh; separate cap geometry is derived/cached independently |
| Fog of war | Proposed: separate world-anchored visibility mask, not a mesh rebuild trigger |
| Material visualization | Open; proposed initial material-ID-to-palette rendering, with full texturing deferred |
| Cutaway/section caps | Open |
| Collision/navigation consumers | Open; renderer packet is not automatically the authoritative collision representation |
| Persistence | Open; derived surface cache is presumed rebuildable unless explicitly decided otherwise |
| Validation and profiling acceptance criteria | Open |

## 5. Interview log

### Q1 — Where do material data and flags live?

**Decision:** the intermediate surface representation carries material data and surface flags together with its geometry. The renderer receives one self-contained surface packet rather than looking up materials from a separate terrain source.

**Consequences:**
- A paint/material edit updates the material attribute in the affected intermediate packet.
- If the shape and topology did not change, positions, normals and indices remain reusable; the geometry extraction stage should not need to run again merely because a material changed.
- The packet schema must define the scope and meaning of flags (per vertex, per triangle, per surface/page, or a combination). This detail remains open.

**Open detail:** define exact flag semantics and granularity later. Dynamic visibility states (fog of war, camera occlusion, temporary fade) should not be stored as immutable surface flags because they change independently of terrain geometry.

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

**Question:** When you say the terrain should be cut “during scrolling”, do you mean while moving/zooming the camera, or do you mean scrolling a dedicated section-height control? The recommended default is that camera zoom/pan does not change the cut; section height has its own explicit control.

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

## 7. Change history

| Date | Change |
|---|---|
| 2026-12-04 | Created the specification and recorded the initial source-of-truth, renderer-boundary and source-change-only reuse decisions. |
| 2026-12-04 | Confirmed that material data and flags belong in the intermediate surface representation; geometry can be reused for material-only edits. |
| 2026-12-04 | Added proposals for shader-based cutaway, separately generated section caps, world-anchored fog-of-war and palette-based material visualization. These proposals are awaiting user decisions. |
| 2026-12-04 | Clarified the architecture as three core terrain systems (storage, surface builder, renderer) plus independent view effects. Cutaway clipping is non-destructive shader state; a filled section cap is separate derived geometry. |
