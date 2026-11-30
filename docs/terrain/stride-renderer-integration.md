# Stride terrain renderer integration

Status: **Stride is wired as the default App renderer and consumes the real WorldMap.Voxels field; live GPU rendering and target-PC performance still require user-side verification**.
Branch: `feature/stride-terrain-renderer`.
Base: `feature/raylib-terrain-renderer`.
Engine: **Stride 4.4.3**, .NET 10 / C# 14.

## 1. Scope

This is a renderer-host migration, not a rewrite of the voxel world.

Stride owns the window/game loop, graphics device, cameras/input, materials, lighting, shadows, GPU buffers and draw submission.

RimClone Core remains responsible for the authoritative `SparseVoxelField`, sparse 16³ edits, materials, CSG, Undo/Redo, procedural base and persistence.

The renderer-neutral `Render.Terrain` project owns bounded density capture, halo sampling, Surface Nets extraction, cut-surface extraction and CPU packet validation.

Stride receives only derived mesh packets: positions, normals, colors, indices and bounds. It does not receive voxel density arrays, CSG operations, edit history or a full world snapshot.

## 2. Active App data path

```text
App/Program.cs
   | default launch (unless --raylib or --legacy-sfml)
   v
App/StrideGameBootstrap.cs
   | WorldMap(12, 12) + WorldGenerator.GenerateSmooth
   | load existing voxel edit save
   v
Core.WorldMap.Voxels  (authoritative SparseVoxelField)
   |
   | Core.GetPotentialVerticalChunkMask skips empty vertical pages
   | 16³ storage-brick mask -> 64³ render-page mask
   v
Render.Terrain.VoxelChunkMesher
   | bounded 16³ cells, Step=4, 1-sample halo
   | Surface Nets: only mixed solid/air cells and sign-changing edges
   v
Render.Stride mesh adapter
   | vertex/index buffers + page AABB
   v
Stride ModelComponent / camera frustum / GPU
```

Current files:
- `App/StrideGameBootstrap.cs`: creates the normal RimClone world, runs the existing world generator, restores the current voxel edit save and hands `worldMap.Voxels` to Stride.
- `App/Program.cs`: Stride is the default renderer. `--raylib` explicitly selects the preserved Raylib renderer; `--legacy-sfml` remains available.
- `Render.Stride/Program.cs`: public code-only Stride host; it no longer owns an unrelated demo field.
- `Render.Stride/SparseVoxelFieldFactory.cs`: selects potentially occupied pages from the Core vertical index, captures actual density from the supplied field, builds Surface Nets and uploads Stride indexed meshes.
- `Render.Stride/TerrainFlyCamera.cs`: WASD + vertical flight, mouse look, Shift speed multiplier and Escape cursor lock.
- `Render.Terrain/VoxelChunkMesher.cs`: renderer-independent Surface Nets and cut-surface CPU builders.
- `Render.Terrain.Tests`: headless tests for adjacent pages, tunnel seam, indices/normals and homogeneous solid/air rejection.

The renderer no longer generates a synthetic terrain field or its own test tunnel. It consumes the real field owned by the generated `WorldMap` and loads edits from the same `RIMCLONE_VOXEL_SAVE_PATH` / LocalAppData save location as the Raylib viewer.

## 3. Initial display window and geometry

The full logical world remains 2304 m × 2304 m × 50 m (23040 × 23040 × 500 samples at 0.1 m).

The first Stride run builds a bounded 13 × 13 page window around the map center, approximately 83.2 m × 83.2 m in XZ. This is an initial visual integration window, **not** the completed world streamer. The fly camera can move inside the built window; pages outside it are not streamed yet.

Page layout:
- Core storage/edit spacing: 0.1 m, unchanged.
- Render sampling: Step=4 (0.4 m).
- Render page: 16³ cells, spanning 64 source samples = 6.4 m per axis.
- Density capture per page: 19³ = 6,859 samples, including one-sample halo.
- The Core vertical occupancy mask uses 16-sample edit-brick Y bits; the renderer combines four adjacent Y bits to decide whether a 64-sample page may contain terrain.
- Each candidate page is captured and passed to Surface Nets. A page with no mixed-sign density never produces geometry.
- Each output packet is a separate Stride Mesh/ModelComponent with bounds derived from its generated vertices.

At the same physical page size, 16³ Step=4 has 64× fewer interior cells than 64³ Step=1. The density capture is 19³ instead of 67³ (about 44× fewer samples). The coarser render sampling can hide details narrower than 0.4 m, but it does not remove or quantize those details in Core.

Surface Nets creates vertices only in cells whose eight corners contain both solid and air values; it connects only sign-changing lattice edges. Fully solid and fully empty cells do not create surface geometry. This is the geometric distinction from the older Raylib path, whose current temporary acceptance code still calls `BuildNaiveSurfaceData` and emits exposed voxel faces.

## 4. Visibility

- Each output mesh has its own geometry-derived AABB.
- Stride's visibility system can reject mesh objects outside the camera frustum.
- GPU rasterization clips triangles against the view and depth buffer resolves occlusion. Back-face culling is handled by the graphics pipeline/material state, not by an application-side per-triangle visibility loop.
- There is no CPU scan of every triangle on every frame.
- The initial window has a fixed spatial boundary; a proper camera-driven page streamer is still required to add/remove pages as the camera travels beyond it.

## 5. GPU resource lifetime and caching

Current behavior:
1. Build and upload each selected page once during scene startup.
2. Camera motion does not rebuild or upload page geometry.
3. Each page remains a separate static ModelComponent for the life of this scene.
4. The initial implementation does not yet listen for field edits or replace just the affected page.

Not yet implemented:
- Stable page revision/hash cache across rebuilds.
- In-place GPU buffer updates or changed-page-only replacement.
- Streaming/eviction as camera moves outside the initial window.
- Byte-accounted CPU/GPU cache and bounded asynchronous meshing.
- Stride voxel editing, Undo/Redo integration and autosave.

Do not claim these as complete. The existing Raylib renderer has its own GPU page cache, but it is not used by the Stride path.

## 6. Memory budgets

Retain the terrain performance contract's initial ceilings:

| Resource | Initial target ceiling |
|---|---:|
| Physical terrain GPU buffers, including free page capacity | 512 MiB |
| CPU resident mesh cache, including retained page arrays | 256 MiB |
| In-flight capture + mesher scratch + output | 64 MiB |
| One CPU build result | 8 MiB |
| Pending build descriptors | 256 |
| Active CPU meshing workers | 3 initially |

These are documented targets, **not yet enforced by the Stride runtime**. The initial page build is sequential and synchronous during startup; no worker scheduler or memory backpressure is implemented yet.

## 7. Camera, caves and cutaway

The current camera supports WASD horizontal flight, Space/Left Ctrl vertical flight, mouse look, Shift fast movement and Escape cursor-lock toggle.

The initial scene uses a directional light and ambient fill. Production lighting/material tuning and Stride cutaway are not complete.

The cutaway design remains:
- outer-surface shader clipping against a world-space plane, without rebuilding outer geometry;
- a filled section cap generated from the same authoritative density field and material IDs using `BuildCutSurfaceData`.

A heightmap or separately sampled second terrain representation is not an acceptable cut surface.

## 8. Build and run

Requirements:
- .NET 10 SDK;
- NuGet access to Stride 4.4.3;
- Windows x64 for the first visible runtime test.

The code-only host references `Stride.Engine 4.4.3` and `Stride.UI 4.4.3`, plus the 4.4.3 asset compiler as build-only assets. The asset compiler is needed even in code-only applications so built-in Stride shaders are compiled for the graphics API.

The 4.4.3 asset-compiler dependency graph includes `SixLabors.ImageSharp 3.1.12`, which produces NuGet security warnings for known advisories. A direct pin to 3.2.1 was tested but its package build target requires a commercial SixLabors license key, so it was removed. Do not suppress these advisories: keep ImageSharp isolated to the build-only asset-compiler path and re-evaluate when a license-compatible patched dependency or upstream Stride package is available. `System.Security.Cryptography.Pkcs` is pinned to 8.0.2.

From the repository root:

```powershell
./scripts/build-stride.ps1
dotnet run --project App/App.csproj -c Release
```

To compare with the preserved Raylib renderer:

```powershell
dotnet run --project App/App.csproj -c Release -- --raylib
```

CI verifies Core compilation, CPU mesher tests, Stride compilation and App integration compilation. A headless CI build does not verify GPU rendering, material correctness, camera movement, frame time or VRAM. These require a live Windows run.

## 9. Migration phases

### S0 — Correct branch and design
Status: **done**.
- Created `feature/stride-terrain-renderer` from the Raylib baseline.
- Preserved the Raylib path as rollback/reference.
- Pinned Stride 4.4.3 and documented responsibility boundaries.

### S1 — Renderer-neutral CPU geometry
Status: **CPU tests pass**.
- `Render.Terrain` depends only on Core.
- Surface Nets and cut-surface CPU builders are reused.
- QEM is not called.
- Adjacent-page/tunnel/cut tests are included.

### S2 — Default App integration
Status: **wired in source; latest App build and live GPU run pending**.
- Normal App launch now selects Stride.
- Stride receives `WorldMap.Voxels`, not a synthetic field.
- Existing voxel edit save is loaded before rendering.
- Raylib remains accessible with `--raylib`.
- Initial 13 × 13 center window uses the Core vertical occupancy index.

Gate: App compiles and live Windows run displays the generated Core world under Stride.

### S3 — Page streaming, cache and edit invalidation
Status: **not started**.
- Camera-driven page discovery beyond the initial window.
- Stable page keys, field/halo revisions and geometry hashes.
- Reuse unchanged GPU resources.
- Local edit/Undo/Redo updates only intersecting pages.
- Byte-accounted cache and bounded build queue.

Gate: unchanged frames cause zero terrain uploads; moving camera streams only nearby pages; local edits update only affected pages; physical memory remains within budget.

### S4 — Cutaway and cap
Status: **not started**.
- Stride material shader clipping.
- Density-derived cap using the existing CPU cut-surface builder.
- Preserve tunnel/cave openings and material identity.

Gate: moving the cut plane does not rebuild outer terrain pages and does not fill tunnel openings.

### S5 — Target-PC comparison
Status: **not started**.
- Compare Raylib and Stride with identical fields, page size and camera paths.
- Measure frame time, CPU capture/mesh, draw calls, triangles, GPU page bytes, upload counts and working set.
- Keep Stride only if graphics infrastructure becomes simpler without geometry or memory regressions.

## 10. Explicit non-goals

- No rewrite of AI, simulation or save format.
- No second authoritative voxel store.
- No dense world-sized voxel array.
- No full-world mesh or upload.
- No LOD/QEM to hide overload.
- No visual editor requirement.
- No per-frame mesh rebuilds.
- No claim of visual/GPU acceptance based only on compilation.
