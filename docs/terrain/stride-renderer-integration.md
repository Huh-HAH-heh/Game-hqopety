# Stride terrain renderer integration

Status: **migration started; Core CPU geometry is connected to a code-only Stride host, runtime build/visual verification pending**.
Branch: `feature/stride-terrain-renderer`.
Base: `feature/raylib-terrain-renderer`.
Engine: **Stride 4.4.3**, .NET 10 / C# 14.

## 1. Scope

This is a renderer-host migration, not a rewrite of the voxel world.

Stride owns the window/game loop, graphics device, cameras/input, materials, lighting, shadows, GPU buffers and draw submission.

RimClone Core remains responsible for the authoritative `SparseVoxelField`, sparse 16³ edits, materials, CSG, Undo/Redo, procedural base and persistence.

The renderer-neutral `Render.Terrain` project owns bounded density capture, halo sampling, Surface Nets extraction, cut-surface extraction and CPU packet validation.

Stride receives only derived mesh packets: positions, normals, colors, indices and bounds. It does not receive voxel density arrays, CSG operations, edit history or a full world snapshot.

## 2. Current data path

```text
Core.SparseVoxelField
        |
        | bounded N³ density capture + 1-sample halo
        v
Render.Terrain.VoxelChunkMesher
        |
        | Step=4 (0.4 m) Surface Nets packets; QEM disabled
        v
Stride mesh adapter
        |
        | VertexPositionNormalColor + indexed MeshDraw
        v
Stride ModelComponent / render graph / GPU
```

Current files:
- `Render.Terrain/VoxelChunkMesher.cs`: renderer-independent CPU mesher extracted from the existing Raylib implementation. No Raylib, Stride or GPU dependencies.
- `Render.Terrain.Tests`: headless regression suite for two adjacent tiles, a tunnel crossing their shared boundary, packet/index/normal invariants and density-derived cut geometry.
- `Render.Stride/Program.cs`: code-only Stride game host.
- `Render.Stride/SparseVoxelFieldFactory.cs`: creates a real sparse field, carves an open tunnel through two neighbouring render tiles and converts CPU packets into Stride models.
- `Render.Stride/TerrainFlyCamera.cs`: unrestricted WASD + vertical flight, mouse look and Shift speed multiplier.

The current runtime keeps Core storage at native 0.1 m, but samples it for rendering at Step=4 (0.4 m) in two adjacent 16³ render tiles. Their physical extent remains 6.4 m per tile, matching the previous 64³ Step=1 page. Each page captures only 19³ = 6,859 density samples including its halo, instead of 67³ = 300,763: about 44x fewer captured samples and 49x fewer halo-inclusive mesher cell iterations (the interior cell volume itself is 64x smaller). An open 0.8 m-radius tunnel crosses the shared page boundary. The CPU mesher uses Surface Nets; QEM remains disabled.

## 3. Geometry and packet rules

- Authoritative Core field spacing remains 0.1 m. This is the edit/save resolution and is not changed by render sampling.
- Initial runtime render sampling is Step=4 (0.4 m) with 16³ cells per 6.4 m page and a one-sample halo. The capture is 19³ samples per page.
- Render details narrower than the 0.4 m sampling interval can disappear from the preview mesh; they remain in Core storage and are not deleted or quantized there.
- No distance LOD and no QEM.
- Packet caps remain 60,000 vertices and 270,000 index elements while the existing regression suite is used.
- Each CPU packet maps to its own bounded Stride Mesh / ModelComponent with a geometry-derived AABB. Stride's VisibilityGroup performs camera-frustum culling on these render objects; the RenderView default is `CameraCullingMode.Frustum`.
- Triangle visibility is not scanned one triangle at a time on the CPU. The GPU pipeline performs triangle clipping, depth testing and back-face culling (`CullMode.Back` by default). CPU per-triangle visibility tests would duplicate rasterizer work and add a new bottleneck.
- Surface Nets adds a vertex only for a mixed-sign cell (solid and air among its 8 samples), and connects only sign-changing lattice edges. Fully solid and fully empty cells produce no triangles. Regression tests cover both homogeneous cases.
- Current test map is small. Before kilometre-scale world streaming, page vertices must become tile-local with an entity transform to protect floating-point precision.

Stride's documented custom-model API exposes vertex/index buffers and a `MeshDraw`, so existing mesher output can be used directly instead of rebuilding terrain with engine primitives.

## 4. GPU resource lifetime and caching

Initial page rules:
1. Build and upload a page when its field/geometry revision is first requested.
2. Camera movement, visibility changes and lighting changes must not regenerate CPU geometry.
3. An unchanged geometry hash must not create a new Model, vertex buffer or index buffer.
4. Each page has explicit vertex/index counts, conservative bounds and byte estimates.
5. A local field edit may replace only intersecting pages; other page resources remain intact.

The current vertical slice creates its pages once at startup. Edit-driven hash invalidation and multi-page replacement are not yet implemented. Do not claim them as complete.

Stride exposes `Buffer<T>.SetData(CommandList, ReadOnlySpan<T>, offsetInBytes)`, which can update an existing allocation. Before using it for edit-driven replacement, verify command-list scheduling and buffer usage in the pinned 4.4.3 runtime. Until then, do not assume arbitrary offset uploads are free or thread-safe.

## 5. Memory budgets

Retain the terrain performance contract's initial ceilings:

| Resource | Initial hard cap |
|---|---:|
| Physical terrain GPU buffers, including free page capacity | 512 MiB |
| CPU resident mesh cache, including retained page arrays | 256 MiB |
| In-flight capture + mesher scratch + output | 64 MiB |
| One CPU build result | 8 MiB |
| Pending build descriptors | 256 |
| Active CPU meshing workers | 3 initially |

Count bytes, not only element totals. Include actual allocated page capacity, CPU array capacity, staging copies and pending replacement memory where measurable.

When memory is unavailable:
- preserve the last valid page;
- defer the replacement;
- cancel stale builds;
- never truncate triangles, raise Step or silently simplify geometry.

Do not build every tile in the 2304 m world at startup. The next scheduler stage selects visible dirty/missing pages while bounding queue and capture memory.

## 6. Camera, caves and cutaway

The current camera supports WASD horizontal flight, Space/Left Ctrl vertical flight, mouse look, Shift fast movement and Escape cursor-lock toggle. Each page is a separate ModelComponent with an AABB, so Stride can skip pages outside the camera frustum; triangles inside a visible page are culled/clipped on the GPU.

The first code-only scene uses a directional light and ambient fill. Production lighting/material tuning and cutaway are not complete.

The cutaway design has two independent outputs:
- outer-surface shader clipping against a world-space plane, without rebuilding outer geometry;
- a filled section cap generated from the same authoritative density field and material IDs using `BuildCutSurfaceData`.

A heightmap or separately sampled second terrain representation is not an acceptable cut surface.

## 7. Build and run

Requirements:
- .NET 10 SDK;
- NuGet access to Stride 4.4.3;
- Windows x64 for the first visible runtime test.

The code-only host references `Stride.Engine 4.4.3` and includes `Stride.AssetCompiler 4.4.3` as build-only assets. The asset compiler is needed even in code-only applications so built-in Stride shaders are compiled for the graphics API.

The 4.4.3 asset-compiler dependency graph includes `SixLabors.ImageSharp 3.1.12`, which produces NuGet security warnings for known image-decoding/encoding advisories. A direct pin to 3.2.1 was tested but its package build target requires a commercial SixLabors license key, so it was removed. Do not suppress these advisories: keep ImageSharp isolated to the build-only asset-compiler path and re-evaluate when a license-compatible patched dependency or upstream Stride package is available. `System.Security.Cryptography.Pkcs` is pinned to patched 8.0.2.

From the repository root:

```powershell
./scripts/build-stride.ps1
dotnet run --project Render.Stride/Render.Stride.csproj --configuration Release
```

CI verifies Core compilation, CPU mesher tests and Stride project compilation. A headless CI build does not verify GPU rendering, material correctness, tunnel visibility or camera navigation. These require a live Windows run.

## 8. Migration phases

### S0 — Correct branch and design
Status: **done**.
- Created `feature/stride-terrain-renderer` from the Raylib baseline.
- Preserved the Raylib branch as rollback/reference.
- Pinned Stride 4.4.3 and documented responsibility boundaries.

### S1 — Renderer-neutral CPU geometry
Status: **source copied; coarse-step surface tests pass in the latest CI**.
- `Render.Terrain` depends only on Core.
- Existing Surface Nets and cut-surface CPU builders are reused.
- QEM is not called.
- Adjacent-tile/tunnel/cut tests are included.

Gate: CPU library and tests compile and pass without Raylib.

### S2 — Stride code-only host
Status: **code-only host builds; latest 0.4 m render-sampling change awaits CI**.
- Create runtime without a visual editor workflow.
- Render the actual Core field through two adjacent 64³ Step=1 tiles.
- Add free-flight camera.

Gate: pinned Stride build succeeds and a live Windows run displays the actual Core terrain and open tunnel.

### S3 — Page cache and edit invalidation
Status: **not started**.
- Stable page keys and field/halo revisions.
- Geometry hash before conversion/upload.
- Reuse unchanged GPU resources.
- Local edit/Undo/Redo updates only intersecting pages.
- Byte-accounted cache and bounded streaming.

Gate: unchanged frames cause zero terrain uploads; local edits update only affected pages; physical memory remains within budget.

### S4 — Cutaway and cap
Status: **not started**.
- Stride material shader clipping.
- Density-derived cap using the existing CPU cut-surface builder.
- Preserve tunnel/cave openings and material identity.

Gate: moving the cut plane does not rebuild outer terrain pages and does not fill tunnel openings.

### S5 — Target-PC comparison
Status: **not started**.
- Compare Raylib and Stride with identical fields, tile sizes and camera paths.
- Measure frame time, CPU capture/mesh, draw calls, triangles, GPU page bytes, upload counts and working set.
- Adopt Stride only if graphics infrastructure becomes simpler without geometry or memory regressions.

## 9. Explicit non-goals

- No rewrite of AI, simulation, world generation or save format.
- No second authoritative voxel store.
- No dense world-sized voxel array.
- No full-world mesh or upload.
- No LOD/QEM to hide overload.
- No visual editor requirement for the initial runtime.
- No per-frame mesh rebuilds.
- No claim of visual/GPU acceptance based only on compilation.
