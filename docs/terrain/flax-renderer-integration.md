# Flax terrain renderer integration

Status: **migration started; runtime integration is not yet validated**.
Branch: `feature/flax-terrain-renderer`.
Base: `feature/raylib-terrain-renderer` at the branch point.
Engine target: **Flax 1.13.7015.2 (release label 1.13.2)**, C# 14 / .NET 10.

This document is the implementation contract for the Flax experiment. It supersedes no existing storage or geometry requirements. The Raylib renderer remains available as a reference and rollback path until the Flax acceptance gates pass.

## 1. Scope

The required product is a runtime renderer for RimClone's editable three-dimensional terrain. It is not a terrain editor, scene-authoring workflow or a new voxel database.

Flax is responsible for:
- the game/render loop and graphics device lifecycle;
- cameras and input plumbing;
- material and shader execution;
- lighting, shadows and post-processing;
- model/mesh lifetime, GPU resources and draw submission;
- renderer-level visibility and occlusion features where they apply to our dynamic meshes;
- runtime packaging and platform integration.

RimClone remains responsible for:
- the authoritative terrain field and its save format;
- procedural base terrain and sparse local overrides;
- all volume edits and material decisions;
- density sampling and surface extraction;
- dirty bounds, geometry revisions and stable geometry hashes;
- the cut-plane query and cap geometry data;
- bounded scheduling, byte accounting and deciding which exact geometry must exist.

Flax must never become a second voxel store. No density volume, edit history, world snapshot or full world-sized array is uploaded to or retained by Flax.

## 2. Source-grounded current baseline

The starting branch contains:
- `Core/Map/SparseVoxelField.cs`: editable signed-density field, 0.1 m native spacing, procedural unmodified terrain and sparse editable 16^3 bricks;
- `Core/Map/IVoxelFieldSource.cs`: renderer-neutral density/material query contracts;
- `Render.Raylib/VoxelChunkMesher.cs`: density capture and CPU surface/cut mesh generation, but also Raylib upload helpers and Raylib `Color` / `TerrainPalette` dependencies in the same file;
- `Render.Raylib/VoxelTerrainRenderer.cs`: Raylib GPU page cache and draw path;
- `Render.Raylib.Tests`: CPU geometry and packet regression tests.

The active Raylib path is not the intended final architecture: its current build input uses 128 cells per axis and a fixed sampling step of 4 (0.4 m), while the target field spacing is 0.1 m. The active viewer currently forces cutaway off. These are baseline facts, not features silently inherited by the Flax host.

The first migration task is therefore separation of renderer-neutral CPU geometry from Raylib-specific upload/draw code. Do not rewrite `SparseVoxelField` or its save format as part of this step.

## 3. Data flow

```text
SparseVoxelField (authoritative, CPU)
    |
    | density/material reads for one bounded build tile
    v
CPU capture + surface mesher (renderer-neutral C#)
    |
    | indexed packets + bounds + revision/hash
    v
TerrainRenderCache (CPU metadata and byte budgets)
    |
    | changed page only; on the Flax main/render thread
    v
Flax virtual Model / Mesh resources
    |
    v
Flax renderer, materials, camera, lights, culling, shadows
```

The renderer receives only:
- local-space vertex positions;
- normals;
- vertex color or compact material-slot data;
- indices;
- conservative page bounds;
- field revision, palette/shader revision and a stable geometry hash.

It does not receive density samples, voxel IDs for the full volume, CSG operations or edit history.

All world-space coordinates are converted to page-local coordinates before upload. Page transforms carry their world origin. This keeps vertex values numerically small in a 2.3 km-wide world and makes cache entries relocatable.

## 4. Render pages are not world storage chunks

A `TerrainRenderPage` is only a bounded unit of GPU resource ownership. It is not an authoritative world partition and must not dictate how the voxel field is stored or edited.

The 16^3 sparse storage bricks remain unchanged. Build-tile size and render-page capacity are independently tunable.

Initial geometry target remains the existing terrain specification:
- source spacing: 0.1 m;
- initial CPU build tile: 32^3 cells at Step=1, with a one-sample halo;
- no distance LOD and no lossy decimation in the initial acceptance path;
- packets remain below 60,000 vertices and 270,000 index elements during the initial migration, even though Flax supports wider index types. This preserves a proven bounded packet contract while the path is validated.

The current 128^3 / Step=4 Raylib configuration must not be copied into Flax by default. Changing the production sampling policy requires its own measured acceptance decision.

## 5. Flax mesh update contract

Flax's documented high-level `Mesh.UpdateMesh(...)` API is available for virtual model assets and uploads the complete vertex/index payload of that Mesh. The engine caches update data and performs GPU upload with a delay. This API does **not** expose a public arbitrary byte-range update parameter.

Therefore the first implementation will not claim sub-mesh byte-range uploads.

Instead:
1. Each GPU page owns one bounded Flax Mesh (or one bounded mesh entry within a grouped Model).
2. A page stores its field revision, palette/shader revision, geometry hash, counts and physical CPU/GPU byte estimates.
3. If the hash and all relevant revisions are unchanged, do not call `UpdateMesh`, recreate the Model, destroy the Mesh or issue any upload.
4. If one page changes, update only that page's Mesh. Other page objects and buffers remain untouched.
5. If a page exceeds its configured capacity, split its CPU build result at the same 0.1 m sampling step or create another bounded page. Never silently increase sample step, truncate triangles or decimate geometry.
6. If resource budget is full, preserve the last valid visible page and defer the replacement. Do not release old visible geometry before replacement memory has been reserved and the new page can be published safely.

The high-level Flax API's asynchronous upload timing and failure/visibility semantics must be measured in a live runtime. Until that test passes, transactional replacement is an acceptance gate, not a proven guarantee.

A direct GPU-buffer/range-update implementation is explicitly a later optional investigation. It may be used only if the supported C# API can safely expose the actual buffers owned by the Flax Mesh and keep them in the standard renderer. No assumption is made from C++ API documentation alone.

## 6. Memory and backpressure contract

The initial caps reuse the terrain performance contract. They are engineering limits to validate, not claims that the Flax integration already meets them.

| Resource | Initial hard cap |
|---|---:|
| Physical terrain GPU buffers, including free page capacity | 512 MiB |
| Resident CPU mesh cache, including retained page arrays | 256 MiB |
| In-flight density capture + mesher scratch + output | 64 MiB |
| One CPU build result | 8 MiB |
| Pending build descriptors (metadata only) | 256 |
| Active CPU meshing workers | 3 initially |
| Upload submissions | one bounded page update at a time initially |

Rules:
- All budgets are byte-based. Element counts alone are not memory accounting.
- Count used bytes, allocated capacity, free ranges, staging copies and pending replacement memory separately where measurable.
- `ArrayPool.Shared` is reuse, not a hard memory limit; retained capacity is included in CPU accounting.
- A worker queue contains descriptors, not pre-captured density arrays.
- Do not capture the full world or enqueue every world tile just because it exists.
- Prefer visible dirty/missing geometry; frustum/visibility selection may skip work but may never alter source field data or reduce resolution.
- Cancel stale builds and reject results whose revision has been superseded.
- Do not exceed the hard memory caps to hide an overload. Emit a diagnostic with requested/available bytes and defer work.
- The renderer may report visible-demand saturation. It must not silently switch to a coarser Step or remove geometry.

The 512/256/64 MiB limits may be tuned only after collecting live measurements. Until target-PC profiling is available, keep a safety margin and expose all limits in one settings object rather than scattering constants.

## 7. Cache identity and invalidation

Each page is keyed by its spatial render-page coordinate and records:
- source field/base revision;
- neighbour/halo revision required by the mesher;
- palette/material revision;
- cut-cap revision where applicable;
- geometry hash;
- live and allocated byte counts;
- Flax Model/Mesh handle.

A field edit reports a changed AABB in field coordinates. Expand it by the mesher halo, invalidate only intersecting build tiles/pages, and keep all other pages intact.

Hash equality is a final guard against unnecessary updates. A change to camera position alone must never invalidate geometry. A change to lighting alone must never rebuild geometry. A change to material data invalidates only pages whose emitted material/color data actually changed.

## 8. Camera, lighting and cutaway

Flax supplies the runtime camera, input, lighting, shadows and material/shader execution. The initial host must work without manual scene editing: scene and script assets are source-controlled text, and runtime setup is performed by C# scripts.

Free-flight camera requirements:
- unrestricted XYZ movement, including moving vertically inside tunnels;
- mouse look;
- speed multiplier;
- no terrain rebuild caused by camera movement.

Cutaway requirements:
- the main terrain surface is clipped by a world-space plane in the terrain material/shader;
- changing the plane must not rebuild the outer surface pages;
- the filled cut cap is separately generated from the same authoritative density field and material IDs;
- only the cap geometry changes when the plane changes, unless the field edit intersects affected pages;
- tunnels and air pockets must remain open in the cap; no heightmap-only reconstruction.

Shader source, material creation and headless asset compilation must be validated in the first runtime milestone. If a Flax material cannot receive the plane parameters through a stable C# path without manual editor interaction, record that as a blocker rather than quietly replacing the requirement with CPU-wide remeshing.

## 9. Project automation

The project is controlled through source files and command-line scripts:
- `Render.Flax/Render.Flax.flaxproj` is version-controlled JSON;
- game scripts and build scripts live under `Render.Flax/Source`;
- scene/bootstrap assets are version-controlled under `Render.Flax/Content`;
- project generation and Windows development build run through `FlaxEditor.exe` command-line flags;
- headless build uses `-headless -mute -null -std -build Development.Windows`;
- no manual scene editing is part of the required workflow.

Headless build proves project compilation/package steps only. It cannot prove GPU rendering, actual upload cost, camera navigation, shader correctness or visual tunnel continuity. Those require a real GPU runtime run and logs.

The Flax executable path is supplied by the local build script/CI variable, not hardcoded to one developer's install directory. Pin the engine version to 1.13.2 for this experiment; do not silently build against arbitrary engine versions.

## 10. Migration phases and stop/go gates

### F0 — Contract and isolated branch
Status: **documented; branch created**.
- Preserve the Raylib branch.
- Pin Flax 1.13.2.
- Record current code path and unverified assumptions.

### F1 — Command-line Flax host
Status: **project and source added; structural CI passes; Flax SDK compile and runtime are not yet verified**.
- Created source-controlled `.flaxproj`, scene and input settings.
- Added C# bootstrap, free-flight camera, bounded `FlaxTerrainPage`, and PowerShell build script.
- Added GitHub Actions JSON/scene/source structure validation.
- The build script first builds `Core/Core.csproj` to `Content/Assemblies`, then registers every resulting DLL as a Flax C# file reference and editor external dependency, then generates projects and invokes the headless build.
- The actual Flax editor/runtime is not installed in this execution environment. Structural CI success is not an engine compile or GPU-rendering result.

Gate: Flax 1.13.2 project builds with the pinned SDK without GUI authoring; a real Windows run displays the generated Core field mesh.

### F2 — Renderer-neutral CPU geometry
Status: **CPU mesher extracted; build verification pending**.
- Added `Render.Terrain`, a .NET 10 assembly referencing Core only.
- Extracted `VoxelMeshData`, `VoxelChunkBuildInput`, Surface Nets, cut-surface builder and CPU packet utilities from the Raylib source.
- Replaced Raylib `Color`/palette dependencies with `TerrainColor` and `TerrainMeshPalette`.
- Removed GPU upload/draw methods and the QEM call from the extracted implementation. Full-resolution raw packets are returned.
- Added the project to `RimClone.slnx` and to the Flax build dependency bundle.
- Added CI source checks that reject Raylib, QEM and GPU buffer calls in the renderer-neutral mesher.
- Added `Render.Terrain.Tests`: builds two adjacent 32³ tiles with a carved tunnel crossing their shared boundary, checks packet/index/normal invariants, and builds a density-derived cut cap at native Step=1.

Gate: `Render.Terrain` and its adjacency/cut tests pass in CI, with bounded packets and no renderer dependency.

### F3 — Real Core field into Flax
Status: **Flax now consumes the extracted CPU mesher; compile/runtime and visual validation pending**.
- `scripts/build-flax.ps1` builds the existing Core assembly and its DLL dependencies into an ignored output folder.
- `Game.Build.cs` registers those assemblies using Flax's documented C# file-reference and external-module APIs.
- `TerrainDemoWorld` creates a real `SparseVoxelField` and carves an open capsule tunnel.
- `FlaxTerrainTile` calls the extracted `Render.Terrain.VoxelChunkMesher` over a bounded 64³ page and receives CPU packets without depending on Raylib.
- CPU mesh packets are mapped one-to-one to Flax Mesh pages. The hash is computed from positions, normals, colors and indices; matching pages are not converted or uploaded again.
- Runtime keys: `G` carves a sphere, `Z` undoes and `Y` redoes. Only page packets whose geometry hash changed are submitted to Flax. Camera movement does not rebuild geometry.
- No voxel density arrays are handed to Flax. Only the resulting positions, normals, colors and 16-bit indices go to `FlaxTerrainPage`.
- The original Raylib implementation remains intact as a reference/rollback copy. Flax now uses the extracted renderer-neutral implementation; QEM is omitted.

Gate: Flax compiles against the Core assembly and a real generated/edited tunnel is visible in a live Windows runtime, with no density volume copied into Flax.

### F4 — Page cache and byte-bounded uploads
Status: **one-page hash gate and edit/undo/redo probe added; production multi-page cache/budget contract not implemented or measured**.
- Add page revisions/hash gate.
- Add strict CPU/GPU byte accounting and backpressure.
- Prove unchanged pages generate zero Flax mesh updates.
- Prove one local edit updates only intersecting page(s). The current one-page smoke test exercises only one page.
- Move rebuild work off the frame path with a bounded queue and measured cancellation/backpressure (no frame-thread sleeps or blocking waits).
- Measure Flax delayed upload behaviour and memory peaks.

Gate: counters and runtime tests prove cache stability and no budget overshoot.

### F5 — Camera and cutaway
Status: **fly-camera script added; shader cutaway and cap not started**.
- Free XYZ flight through the actual tunnel.
- Shader clipping.
- Density-derived cap preserving caves and openings.

Gate: camera and cut-plane changes do not rebuild unchanged outer terrain pages.

### F6 — Target-PC profiling and migration decision
Status: **not started**.
- Profile Release runtime on the user's target GPU.
- Record frame time, CPU capture/mesh time, upload time, draw calls, triangle counts, GPU allocation, CPU working set, cache hit rate and update counts.
- Compare with the preserved Raylib baseline on identical geometry and settings.

Gate: adopt Flax only if it materially simplifies graphics infrastructure without violating geometric correctness or memory/update budgets. Otherwise stop the migration and retain the Raylib renderer.

## 11. Explicit non-goals

- No Flax visual editor workflow.
- No GUI terrain authoring tools.
- No rewrite of AI, simulation, world generation or voxel save format.
- No dense world-sized voxel arrays.
- No automatic LOD, QEM or geometry deletion to hide overload.
- No one-object world-sized mesh.
- No full terrain upload on camera movement.
- No repeated upload/unload for unchanged geometry.
- No claim of GPU performance based solely on CPU tests or headless CI.

## 12. Required diagnostics

Every Flax profiling run must report:
- CPU field capture, meshing and packaging milliseconds;
- queued/active/completed/stale build counts;
- tile/page counts: visible, dirty, cached, newly created and evicted;
- vertices, indices and triangles per page and in total;
- CPU live/physical/pooled/in-flight bytes;
- GPU live/reserved/physical/pending bytes;
- number of `Mesh.UpdateMesh` calls and bytes submitted;
- unchanged-page update skips;
- GPU upload completion latency where observable;
- frame CPU/GPU time, draw calls and visible triangles;
- budget saturation and deferred page replacements.

A successful compile is not a renderer acceptance test. A successful screenshot is not a memory acceptance test. Both code correctness and resource measurements are required.
