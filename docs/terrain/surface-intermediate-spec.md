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

## 2. Working model (not yet fully approved)

```text
Authoritative terrain data
  procedural base + sparse 3D edits + material data
                 |
                 v
        dirty-region detection
                 |
                 v
       surface extraction / meshing
                 |
                 v
      intermediate surface packets
                 |
                 v
       CPU cache + GPU mesh cache
                 |
                 v
              renderer
```

The intermediate surface packet is expected to contain only the data required to draw the terrain, such as positions, normals, indices and material references. Exact layout, page size, index format, material representation and ownership are open decisions.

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
| Camera visibility and prioritization | Open; must not mutate source or force rebuild of valid cached geometry |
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

**Question:** Which flags do you expect to store? For example: per-face material/surface type, transparency, draw/collision behaviour, or something else?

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
