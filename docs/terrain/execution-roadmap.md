> **Superseded for new work:** this roadmap predates the current design recorded in [surface-intermediate-spec.md](surface-intermediate-spec.md). It assumes a 10 cm source lattice and older renderer phases. Use the phased plan in the new specification as the active execution order. This file is retained as historical implementation context and as a source of test cases/resource-accounting ideas. Do not follow its old branch name or source-resolution requirement without reconciling them first.

# Terrain implementation roadmap

This is the execution order for the target terrain renderer. Work is deliberately split into independently buildable phases. Each phase has a stop/go gate so a broken storage, meshing or GPU-allocation assumption is caught before the next layer depends on it.

## Global rules

- Work on feature/raylib-terrain-renderer.
- Preserve SparseVoxelField as the single authoritative terrain field.
- Native source spacing remains 0.1 m.
- No distance LOD and no lossy QEM decimation.
- Build only exact visible/dirty geometry; camera culling never changes field data.
- Use small fixed worker count and bounded queues.
- Never upload from worker threads.
- Do not unload a valid old mesh before a replacement is fully uploaded and committed.
- No Thread.Sleep, Task.Delay or frame-synchronization locks.
- Do not upload an unchanged mesh.
- Every phase updates the documents and records measured results.

## Phase 0 — Context and baseline

**Status: documented in this change.**

Deliverables:
- current-baseline.md;
- target-architecture.md;
- performance-contract.md;
- execution-roadmap.md;
- README.md index.

Gate:
- current code path and resource limits are documented;
- earlier experiments are distinguished from the active runtime path;
- open issues and unsupported performance claims are explicit.

## Phase 1 — Reproducible performance harness

**Status: CPU geometry/packet, base-density and normal-direction parity suites pass CI; renderer-side GPU byte diagnostics compile. Live-GPU acceptance and sparse-edit rendering remain pending.**

**Purpose:** establish a trustworthy CPU and geometry baseline before replacing the mesher.

Implemented in Render.Raylib.Tests/Program.cs and Render.Raylib/VoxelChunkMesher.cs:

1. Existing flat plane, cut, empty/enclosed volume, tunnel, normal, interpolation and QEM-boundary cases are retained.
2. Added a deterministic 3D arch made from an implicit union of three box shapes. The test verifies the opening, the solid supports/lintel and non-flat 3D surface bounds.
3. Expanded shared one-sample halo checks to X, Y and Z adjacent render tiles.
4. Added a render-tile boundary case proving one shared block face is emitted once, not twice.
5. Added a 32³ checkerboard worst-case field. Expected result: 16,384 solid samples, 98,304 exposed quads, 393,216 vertices, 589,824 indices and 196,608 triangles.
6. Added per-object byte counters for used density/mesh payload and actual ArrayPool backing-array capacity.
7. Added capture-time, mesh-time and approximate managed allocation reporting to the worst-case CPU run.
8. Added pre-cancelled mesher coverage in addition to capture cancellation.

Remaining Phase-1 work:
- Inspect the final CI log and preserve exact terrain-test output.
- Run the viewer and capture the new gpuMiB, uploadMiB and pageBuffers fields. Measure upload time, draw time, physical page capacity and cache reuse. The console CPU test deliberately has no graphics context, so it cannot claim GPU acceptance.
- Add explicit allocation-failure injection for the GPU page replacement transaction before declaring the page allocator acceptance gate complete.
- Keep the headless tests deterministic; do not make time thresholds a pass/fail condition on shared CI runners.

Geometry/packet tests:
- shared halo equality on X/Y/Z;
- one-sided chunk-boundary face ownership;
- arbitrary arch field with a real opening;
- no NaN/Infinity positions or normals;
- finite unit normals;
- every packet within the vertex/index limits;
- every index references a vertex in its own packet;
- exact worst-case output counts;
- cancellation before capture or meshing.

Phase-1 gate:
- CI builds the solution;
- all Render.Raylib.Tests cases pass in CI;
- exact CPU payload/capacity and timing output is retained in performance-results/phase-1-ci-baseline.md;
- renderer logs distinguish live, reserved and physical GPU payload bytes;
- GPU upload/draw and failure-injection items remain clearly marked pending until tested on a live Raylib context.

Do not change the production mesher, scheduler or page allocator in the same phase-1 harness change.

## Phase 2 — Bounded streaming scheduler

**Purpose:** stop generating the entire world and prevent queue/memory growth.

Tasks:
1. Reduce render build tiles to an initial 32³ cells at Step=1.
2. Add a conservative macro-region AABB/surface-presence query.
3. Apply camera-frustum selection to render candidates. This does not alter source geometry or data resolution.
4. Keep vertical surface masks and edited-region summaries as broad-phase accelerators.
5. Admit only visible missing or dirty tiles.
6. Cap pending descriptors at 256 and active workers at 3 initially.
7. Prioritize visible dirty tiles over distant missing cache entries.
8. Cancel stale revisions before allocating large capture arrays.
9. Keep one immutable world snapshot per source revision, but avoid rebuilding all tile snapshots after unrelated local edits.

Gate:
- candidate count scales with the visible region, not total world area;
- worker count and queue length remain bounded;
- native Step=1 is used for every built tile;
- no LOD fallback is introduced;
- camera movement does not mutate or discard authoritative terrain data.

## Phase 3 — Surface extraction decision

**Purpose:** replace the active exposed-face debug mesher with a high-quality low-vertex surface extractor.

Candidates:
- existing Surface Nets builder with its QEM stage disabled;
- feature-aware Dual Contouring with a bounded QEF solver.

Tasks:
1. Run both candidates over identical synthetic fields and edit scenarios.
2. Compare geometry deviation against the sampled zero-isosurface, feature preservation, triangle count, output bytes and CPU time.
3. Inspect sharp ledges, narrow tunnels, caves, arches, overhangs and material transitions.
4. Verify cross-tile topology and normals.
5. Choose one production backend. Keep the losing implementation only as a test/reference path, not a parallel production renderer.
6. Keep naive exposed faces only as a debug mode.

Gate:
- selected mesher passes all geometry and seam tests;
- no QEM or sample-step reduction is used;
- per-tile CPU output remains below 8 MiB, or the same-resolution tile is subdivided;
- packet limits are never exceeded.

## Phase 4 — Byte-bounded GPU page allocator

**Purpose:** turn existing element-count limits into a strict memory contract.

Tasks:
1. Add exact byte accounting for vertex, normal, color and index capacities.
2. Add physical GPU terrain budget of 512 MiB, including free page capacity.
3. Add CPU mesh-cache budget of 256 MiB and in-flight build budget of 64 MiB.
4. Replace count-only cache eviction with byte-based LRU.
5. Keep each Mesh packet under 60,000 vertices and 270,000 ushort indices.
6. Make replacement reservation/upload/publication transactional.
7. Preserve old visible geometry when a replacement cannot reserve memory.
8. Coalesce and reuse free ranges; report largest free range and fragmentation.
9. Ensure a failed upload releases only temporary replacement allocations.
10. Keep the existing 3 ms frame upload budget and also cap bytes per frame.

Gate:
- physical terrain GPU bytes never exceed 512 MiB;
- physical CPU cache bytes never exceed 256 MiB;
- every packet validates before upload;
- repeated unchanged frames produce zero terrain uploads/unloads;
- artificial allocation failures do not create holes in visible terrain or corrupt page ranges.

## Phase 5 — Full 3D shape authoring

**Purpose:** make arbitrary geometry a first-class editable source, not a collection of a few hard-coded brushes.

Tasks:
1. Formalize signed-field units and the zero-isosurface contract.
2. Retain sphere, capsule, box, plane and ramp brushes.
3. Add arbitrary profile/curve-based brushes.
4. Add mesh-to-local-SDF baking for closed triangle meshes using a spatial acceleration structure.
5. Define explicit handling for open, self-intersecting and non-manifold source meshes.
6. Add local field operations: union, subtract, intersect and opt-in smooth union.
7. Preserve material identity separately from the scalar field.
8. Store committed edits in sparse 16³ bricks; do not replay the full edit history per density sample.
9. Extend save format only with a version bump and migration tests.

Gate:
- user-created arch, tunnel, overhang, disconnected rock and imported closed mesh are editable;
- all queries, rendering and collision use the same authoritative field;
- save/load reproduces the same field samples and geometry hash;
- features smaller than the 0.1 m source interval are explicitly outside the guaranteed contract.

## Phase 6 — Editing, cutaway and neighbouring systems

Tasks:
1. Restore horizontal cutaway from the authoritative field.
2. Build the cut surface from the same density samples and material IDs; do not create a second column-based truth.
3. Ensure cutaway changes only cut geometry/state and do not rebuild the outer terrain mesh.
4. Reconnect collision/support-surface queries and local navigation invalidation to field revisions.
5. Verify that moving the cut plane does not cause holes, stale caps, full-world rebuilds or repeated upload of unchanged outer chunks.

Gate:
- cut plane can pass through caves and both sides of an overhang;
- outer surface remains unchanged while only the cut surface is updated;
- physics and editing agree on the same zero-isosurface.

## Phase 7 — Target-PC profiling and tuning

Tasks:
1. Run Release build on the target PC.
2. Profile representative scenes: flat terrain, rugged surface, cave network, arch/overhang, dense edit area and large camera movement.
3. Capture average and p95 frame time, memory, geometry counts and edit latency.
4. Compare worker counts 2, 3 and 4.
5. Compare 32³ and 64³ build tiles only after all hard caps are enforced.
6. Tune byte budgets using measured driver allocation, not just managed estimates.
7. Save logs and a short report under docs/terrain/performance-results/.

Gate:
- agreed representative scene runs at the 60 FPS target where workload permits;
- no buffer overflow, allocation exception or unbounded growth;
- memory remains under configured caps;
- p95 and worst-case frame spikes are documented;
- visual tests show no lost features or seams.

## Stop conditions

Stop and redesign the current approach if any of these persists after two focused iterations:

- cross-tile cracks cannot be fixed with one shared sample/ownership rule;
- visible mesh replacement repeatedly destroys valid cached geometry;
- worker queue starvation or shutdown deadlocks;
- allocator fragmentation prevents reuse despite free bytes;
- the chosen extractor is slower and larger than the fallback without a measurable geometry-quality benefit.

Do not keep layering patches onto a failing assumption. Return to the last accepted phase and change the representation or ownership model.

## Immediate next implementation task

Finish Phase 1 acceptance:
1. Read the CI log for the current branch HEAD and confirm the new arch, X/Y/Z halo, boundary ownership, cancellation and worst-case packet tests.
2. Keep unrelated simulation/Behaviac test failures separate from the terrain-test result.
3. Add the live Raylib GPU metrics and page-allocation failure-injection path, or document the exact reason and machine requirement if they cannot run in CI.
4. Run a local normal-viewer test that proves unchanged meshes are not uploaded again and a failed replacement leaves the previous mesh visible.
5. Run the F10 base-raymarch experiment on the target GPU. Verify GLSL compilation, camera-ray orientation, surface/cave appearance, GPU frame time and physical allocation. Do not treat CPU submission time as GPU time.
6. Validate the F10 shader and edit atlas on the target GPU. The CPU atlas is limited to 3072 bricks (~60.05 MiB raw texture payload); startup must refuse larger snapshots. F10 renders existing density/material edits, but interactive editing and cutaway remain disabled until their GPU update paths are validated.

Only after these checks pass should Phase 2 change the scheduler and tile size. Do not combine a mesher rewrite, scheduler rewrite and GPU allocator rewrite into one commit.
